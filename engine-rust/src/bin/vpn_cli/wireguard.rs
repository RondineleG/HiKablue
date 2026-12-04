use anyhow::{bail, Context, Result};
use base64::{engine::general_purpose::STANDARD, Engine as _};
use serde::{Deserialize, Serialize};
use std::{
    ffi::OsStr,
    fmt,
    fs::{self, File, OpenOptions},
    io::Write,
    net::{Ipv4Addr, SocketAddr},
    os::unix::fs::OpenOptionsExt,
    path::{Path, PathBuf},
    process::{Command, Stdio},
    str::FromStr,
    sync::Arc,
};
use uuid::Uuid;
use zeroize::Zeroizing;

#[path = "wireguard_full.rs"]
mod full;
pub(super) use full::Profile as FullProfile;

#[derive(Clone, Copy, Debug)]
pub(super) struct SplitRoute {
    address: Ipv4Addr,
    prefix: u8,
}

impl SplitRoute {
    pub(super) fn contains(self, address: Ipv4Addr) -> bool {
        let shift = 32 - self.prefix;
        u32::from(self.address) >> shift == u32::from(address) >> shift
    }
}

impl FromStr for SplitRoute {
    type Err = anyhow::Error;

    fn from_str(input: &str) -> Result<Self> {
        let (address, prefix) = input.split_once('/').context("expected an IPv4 CIDR")?;
        let address = address.parse::<Ipv4Addr>()?;
        let prefix = prefix.parse::<u8>()?;
        if !(8..=32).contains(&prefix) {
            bail!("WireGuard route must be inside a private IPv4 network");
        }
        let host_bits = u32::MAX.checked_shr(prefix.into()).unwrap_or(0);
        let numeric = u32::from(address);
        if numeric & host_bits != 0
            || !address.is_private()
            || !Ipv4Addr::from(numeric | host_bits).is_private()
        {
            bail!("WireGuard route must be a canonical private IPv4 network");
        }
        Ok(Self { address, prefix })
    }
}

impl fmt::Display for SplitRoute {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(formatter, "{}/{}", self.address, self.prefix)
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Peer {
    pub(super) public_key: String,
    pub(super) endpoint: SocketAddr,
}

pub(super) struct KeyPair {
    private: Zeroizing<Vec<u8>>,
    pub(super) public: String,
}

fn valid_public_key(key: &str) -> bool {
    STANDARD.decode(key).is_ok_and(|bytes| {
        bytes.len() == 32 && bytes.iter().any(|byte| *byte != 0) && STANDARD.encode(bytes) == key
    })
}

impl KeyPair {
    pub(super) fn generate() -> Result<Self> {
        Self::generate_using(OsStr::new("wg"))
    }

    fn generate_using(program: &OsStr) -> Result<Self> {
        let private = Zeroizing::new(run(Command::new(program).arg("genkey"), None)?);
        let public = run(Command::new(program).arg("pubkey"), Some(&private))?;
        let public = String::from_utf8(public)?.trim().to_owned();
        if !valid_public_key(&public) {
            bail!("wg pubkey returned invalid key material");
        }
        Ok(Self { private, public })
    }
}

fn run(command: &mut Command, input: Option<&[u8]>) -> Result<Vec<u8>> {
    let program = command.get_program().to_string_lossy().into_owned();
    command
        .stdin(if input.is_some() {
            Stdio::piped()
        } else {
            Stdio::null()
        })
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    let mut child = command
        .spawn()
        .with_context(|| format!("start {program}"))?;
    let write = match input {
        Some(bytes) => child
            .stdin
            .take()
            .context("missing command stdin")?
            .write_all(bytes),
        None => Ok(()),
    };
    let output = child.wait_with_output()?;
    write?;
    if !output.status.success() {
        bail!(
            "{program} failed: {}",
            String::from_utf8_lossy(&output.stderr).trim()
        );
    }
    Ok(output.stdout)
}

pub(super) fn validate_interface(name: &str) -> Result<()> {
    if name.is_empty()
        || name.len() > 15
        || !name.as_bytes()[0].is_ascii_alphabetic()
        || !name
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'_' | b'-'))
    {
        bail!("invalid WireGuard interface name");
    }
    Ok(())
}

pub(super) fn validate_peer(peer: &Peer, expected: SocketAddr) -> Result<()> {
    if peer.endpoint != expected || !peer.endpoint.is_ipv4() || !valid_public_key(&peer.public_key)
    {
        bail!("the WireGuard peer key or endpoint differs from the expected configuration");
    }
    Ok(())
}

// coverage: lab-only begin — kernel interface creation and cleanup require
// CAP_NET_ADMIN and are exercised by the isolated WireGuard session lab.
pub(super) struct Ownership {
    name: String,
    namespace: Option<String>,
    state: PathBuf,
    _lock: File,
}

impl Ownership {
    pub(super) fn acquire(
        state_dir: &Path,
        name: &str,
        namespace: Option<&str>,
    ) -> Result<Arc<Self>> {
        super::ensure_private_directory(state_dir)?;
        let namespace_label = namespace
            .map(|value| format!("netns-{value}"))
            .unwrap_or_else(|| "current".to_owned());
        let state = state_dir.join(format!("wireguard-{namespace_label}@{name}.owner"));
        let lock = OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .mode(0o600)
            .custom_flags(libc::O_NOFOLLOW)
            .open(state.with_extension("lock"))?;
        lock.try_lock()
            .context("another vpn-cli owns this WireGuard interface")?;
        let ownership = Arc::new(Self {
            name: name.into(),
            namespace: namespace.map(str::to_owned),
            state,
            _lock: lock,
        });
        let previous = match fs::read_to_string(&ownership.state) {
            Ok(value) => Some(serde_json::from_str::<Record>(&value)?),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => None,
            Err(error) => return Err(error).context("read WireGuard ownership record"),
        };
        if let Some(record) = previous {
            ownership.restore(&record)?;
            fs::remove_file(&ownership.state)?;
        } else if ownership.link_state(&ownership.name)?.is_some() {
            bail!("WireGuard interface already belongs to another owner");
        }
        Ok(ownership)
    }

    fn command(&self, program: &str) -> Command {
        if let Some(namespace) = &self.namespace {
            let mut command = Command::new("ip");
            command.args(["netns", "exec", namespace, program]);
            command
        } else {
            Command::new(program)
        }
    }

    fn link_state(&self, name: &str) -> Result<Option<LinkState>> {
        let links: Vec<LinkState> = serde_json::from_slice(&run(
            self.command("ip").args(["-j", "-d", "link", "show"]),
            None,
        )?)?;
        Ok(links.into_iter().find(|link| link.ifname == name))
    }

    fn delete_interface(&self, name: &str) -> Result<()> {
        run(
            self.command("ip").args(["link", "delete", "dev", name]),
            None,
        )?;
        Ok(())
    }

    fn remove_interfaces(&self, alias: &str) -> Result<()> {
        let staging = staging_name(alias)?;
        if let Some(link) = self.link_state(&staging)? {
            if link.linkinfo.as_ref().map(|info| info.info_kind.as_str()) != Some("wireguard")
                || link.ifalias.as_deref().is_some_and(|value| value != alias)
            {
                bail!("WireGuard staging interface ownership changed");
            }
            self.delete_interface(&staging)?;
        }
        if let Some(link) = self.link_state(&self.name)? {
            if link.ifalias.as_deref() != Some(alias) {
                bail!("WireGuard interface ownership changed");
            }
            self.delete_interface(&self.name)?;
        }
        Ok(())
    }
    fn restore(&self, record: &Record) -> Result<()> {
        if let Some(profile) = &record.full {
            full::restore(self, &record.alias, profile)
        } else {
            self.remove_interfaces(&record.alias)
        }
    }
}

#[derive(Deserialize, Serialize)]
struct Record {
    alias: String,
    full: Option<FullProfile>,
}

#[derive(Deserialize)]
struct LinkState {
    ifname: String,
    ifalias: Option<String>,
    linkinfo: Option<LinkInfo>,
}

#[derive(Deserialize)]
struct LinkInfo {
    info_kind: String,
}

fn staging_name(value: &str) -> Result<String> {
    let id = value
        .strip_prefix("hikablue-wireguard-client:")
        .context("invalid WireGuard ownership record")?;
    let token = Uuid::parse_str(id)?.simple().to_string();
    Ok(format!("hks{}", &token[..12]))
}

pub(super) struct Link {
    ownership: Arc<Ownership>,
    record: Record,
    peer_key: Option<String>,
    keepalive_seconds: u16,
    installed: bool,
}

pub(super) enum Routing<'a> {
    Split(SplitRoute),
    Full(&'a FullProfile),
}

impl Link {
    pub(super) fn start(
        ownership: &Arc<Ownership>,
        routing: Routing<'_>,
        virtual_ip: Ipv4Addr,
        mtu: u16,
        pair: &KeyPair,
        peer: &Peer,
        keepalive_seconds: u16,
    ) -> Result<Self> {
        let name = ownership.name.as_str();
        let alias = format!("hikablue-wireguard-client:{}", Uuid::new_v4());
        let (allowed_ips, full_profile) = match routing {
            Routing::Split(route) => (route.to_string(), None),
            Routing::Full(profile) => {
                full::preflight(ownership, &alias)?;
                ("0.0.0.0/0".into(), Some(profile.clone()))
            }
        };
        let mut link = Self {
            ownership: Arc::clone(ownership),
            record: Record {
                alias,
                full: full_profile,
            },
            peer_key: None,
            keepalive_seconds,
            installed: false,
        };
        let staging = staging_name(&link.record.alias)?;
        super::write_private_new_file(&ownership.state, &serde_json::to_vec(&link.record)?)?;
        run(
            ownership
                .command("ip")
                .args(["link", "add", "name", &staging, "type", "wireguard"]),
            None,
        )?;
        link.installed = true;
        run(
            ownership.command("ip").args([
                "link",
                "set",
                "dev",
                &staging,
                "alias",
                &link.record.alias,
                "name",
                name,
            ]),
            None,
        )?;
        link.configure_peer(pair, peer, &allowed_ips)?;
        run(
            ownership.command("ip").args([
                "address",
                "add",
                &format!("{virtual_ip}/32"),
                "dev",
                name,
            ]),
            None,
        )?;
        run(
            ownership.command("ip").args([
                "link",
                "set",
                "dev",
                name,
                "mtu",
                &mtu.to_string(),
                "up",
            ]),
            None,
        )?;
        if let Some(profile) = &link.record.full {
            full::install(ownership, &link.record.alias, profile)?;
        } else {
            run(
                ownership
                    .command("ip")
                    .args(["route", "add", &allowed_ips, "dev", name]),
                None,
            )?;
        }
        Ok(link)
    }

    fn configure_peer(&mut self, pair: &KeyPair, peer: &Peer, allowed_ips: &str) -> Result<()> {
        let mut command = self.ownership.command("wg");
        command.args(["set", &self.ownership.name, "private-key", "/dev/stdin"]);
        if let Some(previous) = &self.peer_key {
            if previous != &peer.public_key {
                command.args(["peer", previous, "remove"]);
            }
        }
        command.args([
            "peer",
            &peer.public_key,
            "endpoint",
            &peer.endpoint.to_string(),
            "allowed-ips",
            allowed_ips,
            "persistent-keepalive",
            &self.keepalive_seconds.to_string(),
        ]);
        run(&mut command, Some(&pair.private))?;
        self.peer_key = Some(peer.public_key.clone());
        Ok(())
    }

    pub(super) fn refresh_full_peer(&mut self, pair: &KeyPair, peer: &Peer) -> Result<()> {
        self.configure_peer(pair, peer, "0.0.0.0/0")
    }

    pub(super) fn stop(&mut self) -> Result<()> {
        if !self.installed {
            return Ok(());
        }
        self.ownership.restore(&self.record)?;
        fs::remove_file(&self.ownership.state)?;
        self.installed = false;
        Ok(())
    }
}

impl Drop for Link {
    fn drop(&mut self) {
        if let Err(error) = self.stop() {
            eprintln!("vpn-cli: WireGuard cleanup failed: {error:#}");
        }
    }
}
// coverage: lab-only end

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn split_route_requires_a_canonical_private_prefix() {
        let route: SplitRoute = "10.80.1.100/32".parse().unwrap();
        assert!(route.contains("10.80.1.100".parse().unwrap()));
        assert!(!route.contains("10.80.1.101".parse().unwrap()));
        assert_eq!(route.to_string(), "10.80.1.100/32");
        for invalid in [
            "0.0.0.0/0",
            "10.80.1.129/25",
            "192.0.2.0/24",
            "172.16.0.0/11",
            "abcd::/64",
            "10.0.0.0",
            "10.0.0.0/fail",
        ] {
            assert!(invalid.parse::<SplitRoute>().is_err(), "{invalid}");
        }
    }

    #[test]
    fn interface_and_peer_validation_reject_unsafe_inputs() {
        for invalid in ["", "-wg", "wg!", "wg/other", "wg-very-long-interface"] {
            assert!(validate_interface(invalid).is_err());
        }
        validate_interface("wg-lab").unwrap();
        let mut peer = Peer {
            public_key: STANDARD.encode([1u8; 32]),
            endpoint: "192.168.50.1:51820".parse().unwrap(),
        };
        validate_peer(&peer, peer.endpoint).unwrap();
        assert!(validate_peer(&peer, "192.168.50.2:51820".parse().unwrap()).is_err());
        peer.public_key = STANDARD.encode([0u8; 32]);
        assert!(validate_peer(&peer, peer.endpoint).is_err());
    }

    #[cfg(unix)]
    #[test]
    fn key_generation_pipes_the_private_key_and_checks_the_public_key() {
        use std::os::unix::fs::PermissionsExt;
        let directory = std::env::temp_dir().join(format!("hikablue-key-test-{}", Uuid::new_v4()));
        std::fs::create_dir(&directory).unwrap();
        let _cleanup = super::super::DirectoryCleanup::new(directory.clone());
        let tool = directory.join("fixture-wg");
        let public_key = STANDARD.encode([2u8; 32]);
        let write_fixture = |result: &str| {
            std::fs::write(&tool, format!(
                "#!/bin/sh\ncase \"$1\" in\ngenkey) printf 'private-fixture\\n';;\npubkey) read -r input; [ \"$input\" = private-fixture ] || exit 1; printf '%s\\n' '{result}';;\n*) exit 1;;\nesac\n"
            )).unwrap();
            std::fs::set_permissions(&tool, std::fs::Permissions::from_mode(0o700)).unwrap();
        };
        write_fixture(&public_key);
        let pair = KeyPair::generate_using(tool.as_os_str()).unwrap();
        assert_eq!(pair.public, public_key);
        assert_eq!(pair.private.as_slice(), b"private-fixture\n");
        write_fixture("bad-public-key");
        assert!(KeyPair::generate_using(tool.as_os_str()).is_err());
        assert!(run(Command::new(&tool).arg("unsupported"), None).is_err());
        assert!(KeyPair::generate_using(directory.join("missing").as_os_str()).is_err());
    }
}
