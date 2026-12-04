use super::{run, staging_name, Ownership};
use anyhow::{bail, Context, Result};
use serde::{Deserialize, Serialize};
use std::{
    fs,
    net::{Ipv4Addr, SocketAddrV4},
};

const TABLE: &str = "hikablue_client_full";
const ROUTES: &str = "51820";
const BYPASS_PRIORITY: &str = "1100";
const TUNNEL_PRIORITY: &str = "1101";
const PROTOCOL: &str = "211";

#[derive(Clone, Debug, Deserialize, Serialize)]
pub(crate) struct Profile {
    pub(crate) dns: Ipv4Addr,
    pub(crate) endpoint: SocketAddrV4,
    pub(crate) control: SocketAddrV4,
}

impl Profile {
    fn bypass(&self) -> Vec<Ipv4Addr> {
        let mut addresses = vec![*self.endpoint.ip()];
        if self.control.ip() != self.endpoint.ip() {
            addresses.push(*self.control.ip());
        }
        addresses
    }

    fn rules(&self, interface: &str, owner: &str) -> String {
        let output = format!("add rule inet {TABLE} output");
        [
            format!("create table inet {TABLE}"),
            format!("add chain inet {TABLE} owner_{owner}"),
            format!("add chain inet {TABLE} output {{ type filter hook output priority filter; policy drop; }}"),
            format!("{output} oifname \"lo\" accept"),
            format!("{output} meta nfproto ipv6 drop"),
            format!("{output} oifname {interface:?} ip daddr {} udp dport 53 accept", self.dns),
            format!("{output} oifname {interface:?} ip daddr {} tcp dport 53 accept", self.dns),
            format!("{output} udp dport 53 drop"),
            format!("{output} tcp dport 53 drop"),
            format!("{output} oifname {interface:?} accept"),
            format!("{output} ip daddr {} udp dport {} accept", self.endpoint.ip(), self.endpoint.port()),
            format!("{output} ip daddr {} tcp dport {} accept", self.control.ip(), self.control.port()),
            format!("{output} ip daddr 255.255.255.255 udp sport 68 udp dport 67 accept"),
        ]
        .join("; ")
    }
}

fn resolver_routes(output: &[u8]) -> Result<Vec<String>> {
    let status = std::str::from_utf8(output).context("read current DNS domains")?;
    let mut routes = vec!["~.".to_owned()];
    for domain in status
        .lines()
        .filter_map(|line| line.split_once(':').map(|(_, fields)| fields))
        .flat_map(str::split_whitespace)
    {
        let domain = domain.trim_start_matches('~');
        if domain != "."
            && !domain.is_empty()
            && !domain.starts_with('-')
            && domain
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'-'))
        {
            routes.push(format!("~{domain}"));
        }
    }
    routes.sort_unstable();
    routes.dedup();
    Ok(routes)
}

// coverage: lab-only begin — touches kernel policy tables and per-link systemd
// DNS. The isolated --wireguard-full scenario exercises these operations.
#[derive(Deserialize)]
struct Rule {
    priority: u32,
    dst: Option<String>,
    table: Option<String>,
    protocol: Option<String>,
}

#[derive(Deserialize)]
struct NamedObject {
    family: String,
    table: Option<String>,
    name: String,
}

#[derive(Deserialize)]
struct NftState {
    nftables: Vec<NftEntry>,
}

#[derive(Deserialize)]
struct NftEntry {
    table: Option<NamedObject>,
    chain: Option<NamedObject>,
}

fn read_rules(ownership: &Ownership) -> Result<Vec<Rule>> {
    // Foreign rules can use prefixes rather than individual hosts.
    let raw = run(
        ownership.command("ip").args(["-4", "-j", "rule", "show"]),
        None,
    )?;
    let entries: Vec<serde_json::Value> = serde_json::from_slice(&raw)?;
    entries
        .into_iter()
        .filter(|item| matches!(item["priority"].as_u64(), Some(1100 | 1101)))
        .map(|item| serde_json::from_value(item).context("inspect reserved WireGuard routing rule"))
        .collect()
}

fn firewall_owner(ownership: &Ownership, alias: &str) -> Result<Option<bool>> {
    let tables: NftState = serde_json::from_slice(&run(
        ownership.command("nft").args(["-j", "list", "tables"]),
        None,
    )?)?;
    if !tables
        .nftables
        .iter()
        .filter_map(|entry| entry.table.as_ref())
        .any(|table| table.family == "inet" && table.name == TABLE)
    {
        return Ok(None);
    }
    let contents: NftState = serde_json::from_slice(&run(
        ownership
            .command("nft")
            .args(["-j", "list", "table", "inet", TABLE]),
        None,
    )?)?;
    let marker = format!("owner_{}", staging_name(alias)?);
    Ok(Some(
        contents
            .nftables
            .iter()
            .filter_map(|entry| entry.chain.as_ref())
            .any(|chain| {
                chain.family == "inet"
                    && chain.table.as_deref() == Some(TABLE)
                    && chain.name == marker
            }),
    ))
}

fn read_path(ownership: &Ownership, address: Ipv4Addr) -> Result<Path> {
    let routes: Vec<Path> = serde_json::from_slice(&run(
        ownership
            .command("ip")
            .args(["-4", "-j", "route", "get", &address.to_string()]),
        None,
    )?)?;
    routes.into_iter().next().context("no IPv4 underlay route")
}

#[derive(Deserialize, PartialEq)]
struct Path {
    dev: String,
    gateway: Option<Ipv4Addr>,
    prefsrc: Option<Ipv4Addr>,
    table: Option<String>,
}

pub(super) fn preflight(ownership: &Ownership, alias: &str) -> Result<()> {
    if firewall_owner(ownership, alias)?.is_some() || !read_rules(ownership)?.is_empty() {
        bail!("another full-tunnel profile or routing rule owns the reserved resources");
    }
    let routes: Vec<serde_json::Value> = serde_json::from_slice(&run(
        ownership
            .command("ip")
            .args(["-4", "-j", "route", "show", "table", "all"]),
        None,
    )?)?;
    if routes.iter().any(|route| route["table"] == ROUTES) {
        bail!("the reserved WireGuard routing table is already in use");
    }
    let resolv = fs::read_to_string("/etc/resolv.conf").context("inspect the system DNS stub")?;
    let servers: Vec<_> = resolv
        .lines()
        .filter_map(|line| {
            let mut words = line.split_whitespace();
            (words.next()? == "nameserver")
                .then(|| words.next())
                .flatten()
        })
        .collect();
    if servers.as_slice() != ["127.0.0.53"] {
        bail!("full tunneling requires /etc/resolv.conf to use only the systemd-resolved DNS stub");
    }
    run(ownership.command("resolvectl").arg("status"), None)?;
    Ok(())
}

pub(super) fn install(ownership: &Ownership, alias: &str, profile: &Profile) -> Result<()> {
    let bypass = profile.bypass();
    let original: Vec<Path> = bypass
        .iter()
        .map(|&address| read_path(ownership, address))
        .collect::<Result<_>>()?;
    if original.iter().any(|path| {
        path.table
            .as_deref()
            .is_some_and(|table| !matches!(table, "local" | "main"))
    }) {
        bail!("the full-tunnel endpoints require routes in the original main or local table");
    }
    run(
        ownership
            .command("nft")
            .arg(profile.rules(&ownership.name, &staging_name(alias)?)),
        None,
    )?;
    run(
        ownership.command("ip").args([
            "-4",
            "route",
            "add",
            "default",
            "dev",
            &ownership.name,
            "table",
            ROUTES,
        ]),
        None,
    )?;
    for address in &bypass {
        run(
            ownership.command("ip").args([
                "-4",
                "rule",
                "add",
                "pref",
                BYPASS_PRIORITY,
                "protocol",
                PROTOCOL,
                "to",
                &address.to_string(),
                "lookup",
                "main",
            ]),
            None,
        )?;
    }
    run(
        ownership.command("ip").args([
            "-4",
            "rule",
            "add",
            "pref",
            TUNNEL_PRIORITY,
            "protocol",
            PROTOCOL,
            "lookup",
            ROUTES,
        ]),
        None,
    )?;
    for (&address, path) in bypass.iter().zip(original) {
        if read_path(ownership, address)? != path {
            bail!("the full tunnel changed the underlay path to {address}");
        }
    }
    // Copy the prior domain matches as routes on the tunnel. This covers
    // lookup suffixes longer than ~. while the firewall blocks underlay DNS.
    let domains = resolver_routes(&run(ownership.command("resolvectl").arg("domain"), None)?)?;
    run(
        ownership
            .command("resolvectl")
            .args(["dns", &ownership.name, &profile.dns.to_string()]),
        None,
    )?;
    run(
        ownership
            .command("resolvectl")
            .args(["domain", &ownership.name])
            .args(domains),
        None,
    )?;
    Ok(())
}

pub(super) fn restore(ownership: &Ownership, alias: &str, profile: &Profile) -> Result<()> {
    match firewall_owner(ownership, alias)? {
        None => return ownership.remove_interfaces(alias),
        Some(false) => {
            ownership.remove_interfaces(alias)?;
            bail!("WireGuard full-tunnel firewall ownership changed");
        }
        Some(true) => {}
    }
    if let Some(link) = ownership.link_state(&ownership.name)? {
        if link.ifalias.as_deref() != Some(alias) {
            bail!("WireGuard interface ownership changed before restoring DNS");
        }
        if let Err(error) = run(
            ownership
                .command("resolvectl")
                .args(["revert", &ownership.name]),
            None,
        ) {
            // Deleting the link discards its resolver state even if the
            // resolver has stopped or already forgotten the link.
            eprintln!("vpn-cli: could not revert link DNS before removing the interface: {error}");
        }
    }
    let bypass = profile.bypass();
    for rule in read_rules(ownership)? {
        if rule.protocol.as_deref() != Some(PROTOCOL) {
            continue;
        }
        let address = rule
            .dst
            .as_deref()
            .and_then(|value| value.parse::<Ipv4Addr>().ok());
        match (rule.priority, address, rule.table.as_deref()) {
            (1101, None, Some(ROUTES)) if rule.dst.is_none() => {
                run(
                    ownership.command("ip").args([
                        "-4",
                        "rule",
                        "del",
                        "pref",
                        TUNNEL_PRIORITY,
                        "protocol",
                        PROTOCOL,
                        "lookup",
                        ROUTES,
                    ]),
                    None,
                )?;
            }
            (1100, Some(address), Some("main")) if bypass.contains(&address) => {
                run(
                    ownership.command("ip").args([
                        "-4",
                        "rule",
                        "del",
                        "pref",
                        BYPASS_PRIORITY,
                        "protocol",
                        PROTOCOL,
                        "to",
                        &address.to_string(),
                        "lookup",
                        "main",
                    ]),
                    None,
                )?;
            }
            _ => {}
        }
    }
    ownership.remove_interfaces(alias)?;
    run(
        ownership
            .command("nft")
            .args(["delete", "table", "inet", TABLE]),
        None,
    )?;
    Ok(())
}

// coverage: lab-only end

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn full_tunnel_filter_scopes_dns_and_underlay_exceptions() {
        let profile = Profile {
            dns: "10.80.1.53".parse().unwrap(),
            endpoint: "192.0.2.4:51820".parse().unwrap(),
            control: "192.0.2.4:7443".parse().unwrap(),
        };
        let rules = profile.rules("wg0", "test");
        assert_eq!(
            profile.bypass(),
            vec!["192.0.2.4".parse::<Ipv4Addr>().unwrap()]
        );
        assert!(rules.contains("policy drop"));
        assert!(rules.contains("meta nfproto ipv6 drop"));
        assert!(rules.contains("oifname \"wg0\" ip daddr 10.80.1.53 tcp dport 53 accept"));
        assert!(rules.contains("ip daddr 192.0.2.4 udp dport 51820 accept"));
        assert!(rules.contains("ip daddr 192.0.2.4 tcp dport 7443 accept"));
        assert!(
            rules.find("tcp dport 53 drop").unwrap()
                < rules.find("oifname \"wg0\" accept").unwrap()
        );
    }

    #[test]
    fn copies_specific_resolver_domains_as_tunnel_routes() {
        let routes = resolver_routes(
            b"Global: search.test\nLink 2 (eth0): ~private.test search.test\nLink 3 (tun0): ~.\n",
        )
        .unwrap();
        assert_eq!(routes, ["~.", "~private.test", "~search.test"]);
        assert!(resolver_routes(&[0xff]).is_err());
    }
}
