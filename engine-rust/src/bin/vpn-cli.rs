use anyhow::{anyhow, bail, Context, Result};
use base64::{engine::general_purpose::STANDARD, Engine as _};
use clap::Parser;
use reqwest::{
    header::{HeaderMap, HeaderValue, AUTHORIZATION},
    Certificate, Client, RequestBuilder, Response, StatusCode, Url,
};
use serde::{Deserialize, Serialize};
use std::{
    fs::{self, OpenOptions},
    io::{Read, Write},
    net::{Ipv4Addr, SocketAddr, SocketAddrV4},
    path::{Path, PathBuf},
    process::Stdio,
    sync::Arc,
    time::Duration,
};
use tokio::{
    net::TcpSocket,
    process::{Child, Command},
    time::{sleep, timeout, Instant},
};
use uuid::Uuid;
use zeroize::{Zeroize, Zeroizing};

#[path = "vpn_cli/oauth.rs"]
mod oauth;
#[path = "vpn_cli/wireguard.rs"]
mod wireguard;

#[derive(Parser)]
#[command(
    name = "vpn-cli",
    about = "Provision and supervise one HiKablue lab client session"
)]
struct Args {
    #[arg(long)]
    control_url: Url,
    #[arg(long)]
    node_id: String,
    #[arg(long, default_value = "")]
    subject: String,
    #[arg(long)]
    access_token_file: Option<PathBuf>,
    #[arg(long, conflicts_with = "access_token_file")]
    oidc_token_file: Option<PathBuf>,
    #[arg(long, requires = "oidc_token_file")]
    issuer_ca_cert: Option<PathBuf>,
    #[arg(long)]
    ca_cert: PathBuf,
    #[arg(long)]
    remote: SocketAddr,
    #[arg(long)]
    peer: Option<Ipv4Addr>,
    #[arg(long)]
    wireguard_route: Option<wireguard::SplitRoute>,
    #[arg(long, conflicts_with = "wireguard_route", requires_all = ["wireguard_dns", "wireguard_probe"])]
    wireguard_full: bool,
    #[arg(long, requires = "wireguard_full")]
    wireguard_dns: Option<Ipv4Addr>,
    #[arg(long)]
    wireguard_probe: Option<SocketAddrV4>,
    #[arg(long)]
    wireguard_keepalive_seconds: Option<u16>,
    #[arg(long, default_value_t = 24)]
    tun_prefix: u8,
    #[arg(long, default_value_t = 180)]
    ttl_seconds: u64,
    #[arg(long, default_value = "tun0")]
    tun_name: String,
    #[arg(long)]
    netns: Option<String>,
    #[arg(long)]
    engine: Option<PathBuf>,
    #[arg(long, default_value = "/run/hikablue/client")]
    state_dir: PathBuf,
    #[arg(long)]
    session_info: Option<PathBuf>,
    #[arg(long)]
    recover_session: bool,
    #[arg(long)]
    metrics_sock: Option<PathBuf>,
    #[arg(long, default_value_t = 250)]
    poll_interval_ms: u64,
}

#[derive(Deserialize)]
struct ApiResponse<T> {
    data: T,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SessionView {
    session_id: String,
    status: String,
    virtual_ip: Option<String>,
    expires_at: Option<String>,
    key_epoch: Option<u64>,
    backend_instance_id: Option<String>,
    egress_key: Option<String>,
    ingress_key: Option<String>,
    sender_index: Option<u32>,
    peer_index: Option<u32>,
    session_token: Option<String>,
    transport: Option<String>,
    wire_guard: Option<wireguard::Peer>,
}

impl Drop for SessionView {
    fn drop(&mut self) {
        self.egress_key.zeroize();
        self.ingress_key.zeroize();
        self.session_token.zeroize();
    }
}

struct SessionInfo {
    session_id: String,
    session_token: Zeroizing<String>,
    subject: String,
    virtual_ip: Ipv4Addr,
    expires_at: String,
    initial_status: String,
    initial_key_epoch: u64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SessionInfoFile<'a> {
    session_id: &'a str,
    session_token: &'a str,
    subject: &'a str,
    virtual_ip: Ipv4Addr,
    expires_at: &'a str,
    status: &'a str,
    key_epoch: u64,
}

#[derive(Serialize, Deserialize)]
struct ManagedSession {
    control_origin: String,
    node_id: String,
    subject: String,
    #[serde(flatten)]
    state: ManagedSessionState,
}

#[derive(Serialize, Deserialize)]
#[serde(untagged)]
enum ManagedSessionState {
    Created {
        session_id: String,
        session_token: String,
    },
    Creating {
        idempotency_key: String,
        public_key: String,
        ttl_seconds: u64,
    },
}

impl Drop for ManagedSessionState {
    fn drop(&mut self) {
        if let Self::Created { session_token, .. } = self {
            session_token.zeroize();
        }
    }
}

struct ClientKeys {
    tx: Zeroizing<[u8; 32]>,
    rx: Zeroizing<[u8; 32]>,
    sender_index: u32,
    peer_index: u32,
}

struct EngineRun {
    child: Child,
    key_dir: Option<PathBuf>,
    pid_file: PathBuf,
}

enum ClientTunnel {
    Lab(EngineRun),
    WireGuard(wireguard::Link),
}

struct WireGuardClient {
    keys: wireguard::KeyPair,
    owner: Arc<wireguard::Ownership>,
    full: Option<wireguard::FullProfile>,
}

struct DirectoryCleanup(Option<PathBuf>);

impl DirectoryCleanup {
    fn new(path: PathBuf) -> Self {
        Self(Some(path))
    }

    fn disarm(&mut self) {
        self.0 = None;
    }
}

impl Drop for DirectoryCleanup {
    fn drop(&mut self) {
        if let Some(path) = self.0.take() {
            if let Err(error) = fs::remove_dir_all(&path) {
                if error.kind() != std::io::ErrorKind::NotFound {
                    eprintln!(
                        "vpn-cli: failed to remove temporary protected directory {}: {error}",
                        path.display()
                    );
                }
            }
        }
    }
}

impl Drop for EngineRun {
    fn drop(&mut self) {
        if let Err(error) = self.remove_files() {
            eprintln!("vpn-cli: failed to remove protected engine files: {error}");
        }
    }
}

impl EngineRun {
    fn remove_files(&mut self) -> Result<()> {
        let pid_result = remove_file_if_exists(&self.pid_file).context("remove engine PID file");
        let key_result = match self.key_dir.take() {
            Some(key_dir) => match fs::remove_dir_all(key_dir) {
                Ok(()) => Ok(()),
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(()),
                Err(error) => Err(error).context("remove protected key files"),
            },
            None => Ok(()),
        };

        match (pid_result, key_result) {
            (Ok(()), Ok(())) => Ok(()),
            (Err(error), Ok(())) | (Ok(()), Err(error)) => Err(error),
            (Err(pid_error), Err(key_error)) => {
                Err(key_error.context(format!("engine PID cleanup also failed: {pid_error:#}")))
            }
        }
    }
}

enum PollError {
    Temporary(anyhow::Error),
    Permanent(anyhow::Error),
}

#[derive(Debug, PartialEq, Eq)]
enum EpochDecision {
    Stale(u64),
    Unchanged,
    New,
}

fn compare_epoch(current_epoch: Option<u64>, candidate_epoch: u64) -> EpochDecision {
    match current_epoch {
        Some(current) if candidate_epoch < current => EpochDecision::Stale(current),
        Some(current) if candidate_epoch == current => EpochDecision::Unchanged,
        _ => EpochDecision::New,
    }
}

// coverage: lab-only begin — the end-to-end CLI entrypoint provisions a session
// and supervises the privileged TUN process in the isolated control-plane lab.
#[tokio::main]
async fn main() {
    if let Err(error) = run().await {
        eprintln!("vpn-cli: {error:#}");
        std::process::exit(1);
    }
}

async fn run() -> Result<()> {
    if std::env::args_os().nth(1).as_deref() == Some(std::ffi::OsStr::new("login")) {
        let options = oauth::LoginArgs::parse_from(std::env::args_os().skip(1));
        let shutdown = shutdown_signal();
        tokio::select! {
            result = oauth::login(options) => return result,
            result = shutdown => return result.context("wait for login cancellation"),
        }
    }
    let args = Args::parse();
    validate_args(&args)?;

    let wireguard = prepare_wireguard(&args).await?;
    let pinned_control = wireguard
        .as_ref()
        .and_then(|client| client.full.as_ref())
        .map(|profile| {
            (
                args.control_url.host_str().expect("validated control host"),
                profile.control,
            )
        });
    let credentials = args
        .oidc_token_file
        .as_ref()
        .map(|path| {
            oauth::Store::open(
                path.clone(),
                &args.control_url,
                args.issuer_ca_cert.as_deref(),
            )
        })
        .transpose()?;
    let client = SessionApi {
        client: build_client_with_control(
            &args.ca_cert,
            pinned_control,
            args.access_token_file.as_deref(),
        )?,
        credentials,
    };
    let sessions_url = args
        .control_url
        .join("/v1/sessions")
        .context("invalid control URL")?;
    let recovery_path = args.recover_session.then(|| {
        args.state_dir
            .join(format!("managed-session-{}.json", args.tun_name))
    });
    if let Some(path) = recovery_path.as_deref() {
        recover_prior_session(&client, &args, path).await?;
    }
    let session_idempotency_key = Uuid::new_v4().to_string();
    let public_key = wireguard.as_ref().map(|client| client.keys.public.as_str());
    if let Some(path) = recovery_path.as_deref() {
        save_managed_session(
            &args,
            path,
            ManagedSessionState::Creating {
                idempotency_key: session_idempotency_key.clone(),
                public_key: public_key
                    .context("managed sessions require a WireGuard key")?
                    .to_owned(),
                ttl_seconds: args.ttl_seconds,
            },
        )?;
    }
    let mut created = create_session(
        &client,
        sessions_url,
        &args,
        &session_idempotency_key,
        public_key,
        args.ttl_seconds,
    )
    .await?;

    let session_id = created.session_id.clone();
    Uuid::parse_str(&session_id).context("control plane returned an invalid session ID")?;
    let session_token = Zeroizing::new(
        created
            .session_token
            .take()
            .context("session response did not contain a session token")?,
    );
    let virtual_ip = created
        .virtual_ip
        .as_deref()
        .context("session response did not contain a virtual IP")?
        .parse::<Ipv4Addr>()
        .context("session response contained an invalid virtual IP")?;
    let expires_at = created
        .expires_at
        .take()
        .context("session response did not contain an expiration time")?;
    let initial_key_epoch = required_epoch(&created)?;
    created.egress_key.zeroize();
    created.ingress_key.zeroize();
    let info = SessionInfo {
        session_id,
        session_token,
        subject: args.subject.clone(),
        virtual_ip,
        expires_at,
        initial_status: created.status.clone(),
        initial_key_epoch,
    };

    let run_result = async {
        if let Some(path) = recovery_path.as_deref() {
            save_managed_session(
                &args,
                path,
                ManagedSessionState::Created {
                    session_id: info.session_id.clone(),
                    session_token: info.session_token.to_string(),
                },
            )?;
        }
        if let Some(path) = &args.session_info {
            write_session_info(path, &info)?;
        }
        println!(
            "vpn-cli: session {} created at epoch {}",
            info.session_id, info.initial_key_epoch
        );

        supervise(&client, &args, &info, wireguard.as_ref()).await
    }
    .await;
    let revocation_result = revoke_session(&client, &args, &info).await;
    match (run_result, revocation_result) {
        (Ok(()), Ok(status)) => {
            println!(
                "vpn-cli: session {} revocation requested ({status})",
                info.session_id
            );
            Ok(())
        }
        (Err(error), Ok(status)) => {
            eprintln!("vpn-cli: session revocation requested ({status})");
            Err(error)
        }
        (Ok(()), Err(error)) => Err(error)
            .context("vpn-cli stopped but could not request control-plane session revocation"),
        (Err(error), Err(revocation_error)) => Err(error.context(format!(
            "session revocation also failed: {revocation_error:#}"
        ))),
    }
}

async fn prepare_wireguard(args: &Args) -> Result<Option<WireGuardClient>> {
    if args.wireguard_route.is_none() && !args.wireguard_full {
        return Ok(None);
    }
    let owner =
        wireguard::Ownership::acquire(&args.state_dir, &args.tun_name, args.netns.as_deref())?;
    let host = args
        .control_url
        .host_str()
        .context("missing control host")?;
    let port = args
        .control_url
        .port_or_known_default()
        .context("missing control port")?;
    let mut addresses = tokio::net::lookup_host((host, port)).await?;
    let full = if let Some(dns) = args.wireguard_dns {
        let control = addresses
            .find_map(|address| match address {
                SocketAddr::V4(address) => Some(address),
                _ => None,
            })
            .context("WireGuard full tunneling requires an IPv4 control API")?;
        let SocketAddr::V4(endpoint) = args.remote else {
            bail!("WireGuard full tunneling requires an IPv4 UDP endpoint");
        };
        if dns == *endpoint.ip() || dns == *control.ip() {
            bail!(
                "the full-tunnel resolver must use an address distinct from the underlay endpoints"
            );
        }
        Some(wireguard::FullProfile {
            dns,
            endpoint,
            control,
        })
    } else {
        if let Some(route) = args.wireguard_route {
            for address in addresses {
                if matches!(address, SocketAddr::V4(address) if route.contains(*address.ip())) {
                    bail!("WireGuard route would capture control traffic");
                }
            }
        }
        None
    };
    Ok(Some(WireGuardClient {
        keys: wireguard::KeyPair::generate()?,
        owner,
        full,
    }))
}

// coverage: lab-only end

fn validate_args(args: &Args) -> Result<()> {
    if args.control_url.scheme() != "https" {
        bail!("--control-url must use HTTPS");
    }
    if args.node_id.trim().is_empty()
        || (args.subject.trim().is_empty()
            && args.access_token_file.is_none()
            && args.oidc_token_file.is_none())
    {
        bail!("provide a node ID and either an access-token file or a lab subject");
    }
    if !(30..=86_400).contains(&args.ttl_seconds) {
        bail!("--ttl-seconds must be between 30 and 86400");
    }
    if !(16..=30).contains(&args.tun_prefix) {
        bail!("--tun-prefix must be between 16 and 30");
    }
    if !(100..=30_000).contains(&args.poll_interval_ms) {
        bail!("--poll-interval-ms must be between 100 and 30000");
    }
    if args.recover_session
        && (args.netns.is_some() || (!args.wireguard_full && args.wireguard_route.is_none()))
    {
        bail!("managed session recovery requires WireGuard in the service network namespace");
    }
    if args.wireguard_keepalive_seconds.is_some()
        && !args.wireguard_full
        && args.wireguard_route.is_none()
    {
        bail!("--wireguard-keepalive-seconds requires WireGuard");
    }
    if args.wireguard_full
        && (args.netns.is_some()
            || args.wireguard_dns.is_none()
            || args.wireguard_probe.is_none()
            || args.wireguard_route.is_some())
    {
        bail!("full tunneling requires DNS and a probe in the client's own network namespace");
    }
    if let Some(dns) = args.wireguard_dns {
        if !args.wireguard_full
            || dns.is_loopback()
            || dns.is_unspecified()
            || dns.is_multicast()
            || dns.is_broadcast()
        {
            bail!("--wireguard-dns requires full tunneling and a unicast resolver reached through the tunnel");
        }
    }
    if let Some(address) = args.wireguard_probe {
        if args.netns.is_some()
            || address.port() == 0
            || address.ip().is_loopback()
            || (!args.wireguard_full
                && !args
                    .wireguard_route
                    .is_some_and(|route| route.contains(*address.ip())))
        {
            bail!("--wireguard-probe requires a nonlocal address routed through WireGuard in the client's namespace");
        }
    }
    if args.wireguard_route.is_some() || args.wireguard_full {
        wireguard::validate_interface(&args.tun_name)?;
        let SocketAddr::V4(endpoint) = args.remote else {
            bail!("WireGuard requires an IPv4 endpoint");
        };
        if args
            .wireguard_route
            .is_some_and(|route| route.contains(*endpoint.ip()))
            || endpoint.port() == 0
        {
            bail!("WireGuard route would capture the endpoint or the port is missing");
        }
        if args.engine.is_some() || args.metrics_sock.is_some() {
            bail!("WireGuard does not use the lab engine or its metrics socket");
        }
    } else if args.peer.is_none() {
        bail!("--peer is required for the lab transport");
    }
    if let Some(netns) = &args.netns {
        if netns.is_empty()
            || !netns
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.'))
        {
            bail!("--netns contains unsupported characters");
        }
    }
    Ok(())
}

fn build_client_with_control(
    ca_path: &Path,
    control: Option<(&str, SocketAddrV4)>,
    access_token_file: Option<&Path>,
) -> Result<Client> {
    let pem = fs::read(ca_path)
        .with_context(|| format!("read control-plane CA certificate {}", ca_path.display()))?;
    let ca = Certificate::from_pem(&pem).context("parse control-plane CA certificate")?;
    let mut client = Client::builder()
        .https_only(true)
        .add_root_certificate(ca)
        .redirect(reqwest::redirect::Policy::none())
        .timeout(Duration::from_secs(5));
    if let Some((host, address)) = control {
        client = client.no_proxy().resolve(host, SocketAddr::V4(address));
    }
    if let Some(path) = access_token_file {
        let mut headers = HeaderMap::new();
        headers.insert(AUTHORIZATION, read_access_token(path)?);
        client = client.default_headers(headers);
    }
    client.build().context("build HTTPS client")
}

fn read_access_token(path: &Path) -> Result<HeaderValue> {
    use std::os::unix::fs::{OpenOptionsExt, PermissionsExt};
    const MAX_TOKEN_SIZE: usize = 16 * 1024;
    let mut file = OpenOptions::new()
        .read(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(path)
        .context("open access-token file")?;
    let metadata = file.metadata()?;
    if !metadata.is_file() || metadata.permissions().mode() & 0o077 != 0 {
        bail!("access-token file must be an owner-only regular file");
    }
    let mut text = Zeroizing::new(String::new());
    (&mut file)
        .take((MAX_TOKEN_SIZE + 1) as u64)
        .read_to_string(&mut text)?;
    let token = text.trim();
    if text.len() > MAX_TOKEN_SIZE
        || token.is_empty()
        || token.bytes().any(|byte| byte.is_ascii_whitespace())
    {
        bail!("access-token file must contain one nonempty bearer token");
    }
    bearer_header(token)
}

fn bearer_header(token: &str) -> Result<HeaderValue> {
    if token.is_empty()
        || token.len() > 16 * 1024
        || token.bytes().any(|byte| byte.is_ascii_whitespace())
    {
        bail!("invalid bearer token");
    }
    let value = Zeroizing::new(format!("Bearer {token}"));
    let mut header = HeaderValue::from_str(&value).context("invalid bearer header")?;
    header.set_sensitive(true);
    Ok(header)
}

struct SessionApi {
    client: Client,
    credentials: Option<oauth::Store>,
}

impl SessionApi {
    async fn send(&self, request: RequestBuilder) -> std::result::Result<Response, PollError> {
        if let Some(credentials) = &self.credentials {
            let repeated = request
                .try_clone()
                .context("copy session HTTP request")
                .map_err(PollError::Permanent)?;
            let bearer = credentials.bearer(None).await.map_err(PollError::from)?;
            let response = request
                .header(AUTHORIZATION, bearer.clone())
                .send()
                .await
                .map_err(PollError::network)?;
            if response.status() == StatusCode::UNAUTHORIZED {
                let refreshed = credentials
                    .bearer(Some(&bearer))
                    .await
                    .map_err(PollError::from)?;
                return repeated
                    .header(AUTHORIZATION, refreshed)
                    .send()
                    .await
                    .map_err(PollError::network);
            }
            Ok(response)
        } else {
            request.send().await.map_err(PollError::network)
        }
    }
}

impl PollError {
    fn network(error: reqwest::Error) -> Self {
        if error.is_connect() || error.is_timeout() {
            Self::Temporary(error.into())
        } else {
            Self::Permanent(error.into())
        }
    }

    fn into_error(self) -> anyhow::Error {
        match self {
            Self::Temporary(error) | Self::Permanent(error) => error,
        }
    }
}

impl From<oauth::CredentialError> for PollError {
    fn from(error: oauth::CredentialError) -> Self {
        match error {
            oauth::CredentialError::Temporary(error) => Self::Temporary(error),
            oauth::CredentialError::Permanent(error) => Self::Permanent(error),
        }
    }
}

async fn create_session(
    client: &SessionApi,
    url: Url,
    args: &Args,
    idempotency_key: &str,
    wireguard_public_key: Option<&str>,
    ttl_seconds: u64,
) -> Result<SessionView> {
    let mut payload = serde_json::json!({
        "nodeId": args.node_id,
        "ttlSeconds": ttl_seconds
    });
    if let Some(public_key) = wireguard_public_key {
        payload["transport"] = "wireguard".into();
        payload["peerPublicKey"] = public_key.into();
    }

    for attempt in 0..3 {
        let request = client
            .client
            .post(url.clone())
            .header("X-Subject", &args.subject)
            .header("Idempotency-Key", idempotency_key)
            .json(&payload);
        let response = client.send(request).await;

        match response {
            Ok(response) if response.status().is_server_error() && attempt < 2 => {
                sleep(Duration::from_millis(250 * (attempt + 1))).await;
            }
            Ok(response) => {
                let response = response
                    .error_for_status()
                    .context("control plane rejected session creation")?;
                let envelope = response
                    .json::<ApiResponse<SessionView>>()
                    .await
                    .context("decode control-plane session response")?;
                return Ok(envelope.data);
            }
            Err(PollError::Temporary(_)) if attempt < 2 => {
                sleep(Duration::from_millis(250 * (attempt + 1))).await;
            }
            Err(error) => return Err(error.into_error()).context("create control-plane session"),
        }
    }

    Err(anyhow!("session creation did not complete after retries"))
}

fn write_session_info(path: &Path, info: &SessionInfo) -> Result<()> {
    let content = Zeroizing::new(serde_json::to_vec(&SessionInfoFile {
        session_id: &info.session_id,
        session_token: info.session_token.as_str(),
        subject: &info.subject,
        virtual_ip: info.virtual_ip,
        expires_at: &info.expires_at,
        status: &info.initial_status,
        key_epoch: info.initial_key_epoch,
    })?);
    write_private_new_file(path, &content)
}

// coverage: lab-only begin — supervises the privileged TUN engine and polls
// session state in the isolated control-plane lab.
async fn supervise(
    client: &SessionApi,
    args: &Args,
    info: &SessionInfo,
    wireguard: Option<&WireGuardClient>,
) -> Result<()> {
    ensure_private_directory(&args.state_dir)?;
    let state_dir = args.state_dir.join(&info.session_id);
    create_private_directory(&state_dir)?;
    let manager_pid_file = state_dir.join("manager.pid");
    write_private_new_file(&manager_pid_file, std::process::id().to_string().as_bytes())?;
    let session_url = args
        .control_url
        .join(&format!("/v1/sessions/{}", info.session_id))
        .context("invalid session URL")?;
    let poll_interval = Duration::from_millis(args.poll_interval_ms);
    let mut running: Option<ClientTunnel> = None;
    let mut installed_generation: Option<(String, u64)> = None;
    let mut first_poll = true;
    let mut probe_state = None;
    let mut probe_after = Instant::now();
    let shutdown = shutdown_signal();
    tokio::pin!(shutdown);

    let loop_result: Result<()> = loop {
        if let Some(ClientTunnel::Lab(engine)) = running.as_mut() {
            match engine.child.try_wait() {
                Ok(Some(status)) => {
                    break Err(anyhow!("vpn-engine exited unexpectedly with {status}"));
                }
                Ok(None) => {}
                Err(error) => break Err(error).context("check vpn-engine process"),
            }
        }

        if !first_poll {
            let delay = if running.is_some() {
                poll_interval
            } else {
                poll_interval.min(Duration::from_millis(250))
            };
            tokio::select! {
                signal = &mut shutdown => {
                    match signal {
                        Ok(()) => break Ok(()),
                        Err(error) => break Err(error).context("wait for shutdown signal"),
                    }
                }
                _ = sleep(delay) => {}
            }
        }
        first_poll = false;
        if let (Some(ClientTunnel::WireGuard(_)), Some(address)) =
            (running.as_ref(), args.wireguard_probe)
        {
            if Instant::now() >= probe_after {
                let connected = probe_tunnel(&args.tun_name, address).await;
                if probe_state != Some(connected) {
                    let state = if connected {
                        "connected"
                    } else {
                        "provisioned; probe unavailable"
                    };
                    println!("vpn-cli: session {} {state}", info.session_id);
                    probe_state = Some(connected);
                }
                probe_after = Instant::now() + Duration::from_secs(5);
            }
        }

        let mut view =
            match fetch_session(client, &session_url, &info.subject, &info.session_token).await {
                Ok(view) => view,
                Err(PollError::Temporary(error)) => {
                    eprintln!("vpn-cli: session poll temporarily failed; retrying: {error}");
                    continue;
                }
                Err(PollError::Permanent(error)) => break Err(error),
            };
        if view.session_id != info.session_id {
            break Err(anyhow!("control plane returned a different session ID"));
        }
        let expected_ip = info.virtual_ip.to_string();
        if view.virtual_ip.as_deref() != Some(expected_ip.as_str()) {
            break Err(anyhow!("control plane changed the session virtual IP"));
        }

        let epoch = match required_epoch(&view) {
            Ok(epoch) => epoch,
            Err(error) => break Err(error),
        };
        let is_active = view.status == "active";
        if !is_active {
            if view.status == "pending" && args.wireguard_full && running.is_some() {
                // Keep the firewall, routing and DNS in place during
                // reprovisioning. A pending session cannot become a bypass.
                continue;
            }
            if let Some(engine) = running.take() {
                if let Err(error) = stop_tunnel(engine).await {
                    break Err(error);
                }
            }
            match view.status.as_str() {
                "pending" => continue,
                "revoking" | "revoked" if args.recover_session => break Ok(()),
                "revoking" | "revoked" | "failed" => {
                    break Err(anyhow!("session {} is {}", info.session_id, view.status));
                }
                state => break Err(anyhow!("unknown session state '{state}'")),
            }
        }

        let Some(backend_instance_id) = view.backend_instance_id.take().filter(|id| !id.is_empty())
        else {
            eprintln!("vpn-cli: waiting for a confirmed backend identity");
            continue;
        };
        // A restored database can rewind the counter. A newly registered backend
        // still has fresh keys. Retain the last installed generation even if the
        // engine stopped on pending, so its counters can never start over.
        let installed_epoch = installed_generation
            .as_ref()
            .filter(|(backend, _)| backend == &backend_instance_id)
            .map(|(_, epoch)| *epoch);
        match compare_epoch(installed_epoch, epoch) {
            EpochDecision::Stale(current_epoch) => {
                eprintln!(
                    "vpn-cli: ignoring stale key epoch {epoch}; waiting for epoch {current_epoch}"
                );
                continue;
            }
            EpochDecision::Unchanged => continue,
            EpochDecision::New => {
                if let (true, Some(ClientTunnel::WireGuard(link)), Some(runtime)) =
                    (args.wireguard_full, running.as_mut(), wireguard)
                {
                    let updated = (|| {
                        let peer = view
                            .wire_guard
                            .as_ref()
                            .filter(|_| view.transport.as_deref() == Some("wireguard"))
                            .context("session omitted WireGuard details during reprovisioning")?;
                        wireguard::validate_peer(peer, args.remote)?;
                        link.refresh_full_peer(&runtime.keys, peer)
                    })();
                    if let Err(error) = updated {
                        break Err(error);
                    }
                    println!(
                        "vpn-cli: session {} provisioned at epoch {epoch} (WireGuard interface {})",
                        info.session_id, args.tun_name
                    );
                    probe_state = None;
                    probe_after = Instant::now();
                    installed_generation = Some((backend_instance_id, epoch));
                    continue;
                }
                if let Some(engine) = running.take() {
                    if let Err(error) = stop_tunnel(engine).await {
                        break Err(error);
                    }
                }
            }
        }

        let tunnel_result: Result<ClientTunnel> = async {
            match (args.wireguard_route, wireguard, view.transport.as_deref()) {
                (route, Some(wireguard), Some("wireguard")) => {
                    let peer = view
                        .wire_guard
                        .as_ref()
                        .context("session omitted WireGuard details")?;
                    wireguard::validate_peer(peer, args.remote)?;
                    let routing = if let Some(profile) = &wireguard.full {
                        wireguard::Routing::Full(profile)
                    } else {
                        wireguard::Routing::Split(route.context("missing private split route")?)
                    };
                    let link = wireguard::Link::start(
                        &wireguard.owner,
                        routing,
                        info.virtual_ip,
                        1400,
                        &wireguard.keys,
                        peer,
                        args.wireguard_keepalive_seconds.unwrap_or(25),
                    )?;
                    println!(
                        "vpn-cli: session {} provisioned at epoch {} (WireGuard interface {})",
                        info.session_id, epoch, args.tun_name
                    );
                    Ok(ClientTunnel::WireGuard(link))
                }
                (None, None, None | Some("lab")) => {
                    let keys = client_keys(&mut view)?;
                    let engine =
                        spawn_engine(args, &state_dir, epoch, info.virtual_ip, keys).await?;
                    let pid = engine.child.id().unwrap_or_default();
                    println!(
                        "vpn-cli: session {} active at epoch {} (engine PID {})",
                        info.session_id, epoch, pid
                    );
                    Ok(ClientTunnel::Lab(engine))
                }
                _ => bail!("control plane returned an unexpected tunnel transport"),
            }
        }
        .await;
        running = match tunnel_result {
            Ok(tunnel) => Some(tunnel),
            Err(error) => break Err(error),
        };
        probe_state = None;
        probe_after = Instant::now();
        installed_generation = Some((backend_instance_id, epoch));
    };

    if let Some(engine) = running.take() {
        if let Err(cleanup_error) = stop_tunnel(engine).await {
            let manager_cleanup = remove_file_if_exists(&manager_pid_file);
            return match (loop_result, manager_cleanup) {
                (Ok(()), Ok(())) => Err(cleanup_error),
                (Ok(()), Err(manager_error)) => Err(cleanup_error.context(format!(
                    "manager PID cleanup also failed: {manager_error:#}"
                ))),
                (Err(error), Ok(())) => {
                    Err(error.context(format!("engine cleanup also failed: {cleanup_error:#}")))
                }
                (Err(error), Err(manager_error)) => Err(error.context(format!(
                    "engine cleanup also failed: {cleanup_error:#}; manager PID cleanup also failed: {manager_error:#}"
                ))),
            };
        }
    }
    remove_file_if_exists(&manager_pid_file)?;
    loop_result
}

async fn probe_tunnel(interface: &str, address: SocketAddrV4) -> bool {
    let Ok(socket) = TcpSocket::new_v4() else {
        return false;
    };
    if socket.bind_device(Some(interface.as_bytes())).is_err() {
        return false;
    }
    matches!(
        timeout(Duration::from_secs(2), socket.connect(address.into())).await,
        Ok(Ok(_))
    )
}

async fn stop_tunnel(tunnel: ClientTunnel) -> Result<()> {
    match tunnel {
        ClientTunnel::Lab(engine) => stop_engine(engine).await,
        ClientTunnel::WireGuard(mut link) => link.stop(),
    }
}

// coverage: lab-only end

async fn fetch_session(
    client: &SessionApi,
    url: &Url,
    subject: &str,
    token: &str,
) -> std::result::Result<SessionView, PollError> {
    let mut token_header =
        HeaderValue::from_str(token).map_err(|error| PollError::Permanent(error.into()))?;
    token_header.set_sensitive(true);
    let request = client
        .client
        .get(url.clone())
        .header("X-Subject", subject)
        .header("X-Session-Token", token_header);
    let response = client.send(request).await?;

    let status = response.status();
    if status.is_server_error()
        || status == reqwest::StatusCode::REQUEST_TIMEOUT
        || status == reqwest::StatusCode::TOO_MANY_REQUESTS
    {
        return Err(PollError::Temporary(anyhow!(
            "control API returned HTTP {status}"
        )));
    }
    if !status.is_success() {
        return Err(PollError::Permanent(anyhow!(
            "control API returned HTTP {status}"
        )));
    }

    response
        .json::<ApiResponse<SessionView>>()
        .await
        .map(|envelope| envelope.data)
        .map_err(|error| PollError::Temporary(error.into()))
}

fn save_managed_session(args: &Args, path: &Path, state: ManagedSessionState) -> Result<()> {
    let record = ManagedSession {
        control_origin: args.control_url.origin().ascii_serialization(),
        node_id: args.node_id.clone(),
        subject: args.subject.clone(),
        state,
    };
    replace_private_file(path, &Zeroizing::new(serde_json::to_vec(&record)?))
}

async fn recover_prior_session(client: &SessionApi, args: &Args, path: &Path) -> Result<()> {
    use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
    let file = match OpenOptions::new()
        .read(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(path)
    {
        Ok(file) => file,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(error) => return Err(error).context("open previous WireGuard session record"),
    };
    let metadata = file.metadata()?;
    if !metadata.is_file()
        || metadata.uid() != unsafe { libc::geteuid() }
        || metadata.mode() & 0o077 != 0
    {
        bail!("previous WireGuard session record is not private");
    }
    let mut bytes = Zeroizing::new(Vec::new());
    file.take(32 * 1024 + 1).read_to_end(&mut bytes)?;
    if bytes.len() > 32 * 1024 {
        bail!("previous WireGuard session record exceeds the size limit");
    }
    let prior: ManagedSession = serde_json::from_slice(&bytes)?;
    if prior.control_origin != args.control_url.origin().ascii_serialization()
        || prior.node_id != args.node_id
        || prior.subject != args.subject
    {
        bail!("previous WireGuard session belongs to a different control API, node or lab subject");
    }
    let (id, token) = match &prior.state {
        ManagedSessionState::Created {
            session_id,
            session_token,
        } => (
            Uuid::parse_str(session_id)?.to_string(),
            Zeroizing::new(session_token.clone()),
        ),
        ManagedSessionState::Creating {
            idempotency_key,
            public_key,
            ttl_seconds,
        } => {
            // The process may have exited after the API committed but before
            // the client saved its capability. Repeat the exact request to
            // recover that capability, then use the normal revocation path.
            let mut replay = create_session(
                client,
                args.control_url.join("/v1/sessions")?,
                args,
                idempotency_key,
                Some(public_key),
                *ttl_seconds,
            )
            .await
            .context("resolve interrupted WireGuard session creation")?;
            let id = Uuid::parse_str(&replay.session_id)?.to_string();
            let token = Zeroizing::new(
                replay
                    .session_token
                    .take()
                    .context("session replay omitted the session token")?,
            );
            (id, token)
        }
    };
    let url = args.control_url.join(&format!("/v1/sessions/{id}"))?;
    let initial = fetch_session(client, &url, &args.subject, &token)
        .await
        .map_err(PollError::into_error)?;
    if initial.session_id != id {
        bail!("control plane returned a different previous session");
    }
    if !matches!(initial.status.as_str(), "revoked" | "failed") {
        revoke_session_id(client, args, &id, &token).await?;
        let until = Instant::now() + Duration::from_secs(30);
        loop {
            if Instant::now() >= until {
                bail!("previous WireGuard lease still awaits revocation");
            }
            let view = fetch_session(client, &url, &args.subject, &token).await;
            match view {
                Ok(view)
                    if view.session_id == id
                        && matches!(view.status.as_str(), "revoked" | "failed") =>
                {
                    break
                }
                Err(PollError::Permanent(error)) => return Err(error),
                _ => sleep(Duration::from_millis(500)).await,
            }
        }
    }
    fs::remove_file(path).context("remove confirmed previous session record")
}

async fn revoke_session(client: &SessionApi, args: &Args, info: &SessionInfo) -> Result<String> {
    revoke_session_id(client, args, &info.session_id, &info.session_token).await
}

async fn revoke_session_id(
    client: &SessionApi,
    args: &Args,
    id: &str,
    token: &str,
) -> Result<String> {
    let url = args
        .control_url
        .join(&format!("/v1/sessions/{id}"))
        .context("invalid session URL")?;
    let mut token_header =
        HeaderValue::from_str(token).context("session token cannot be used as an HTTP header")?;
    token_header.set_sensitive(true);
    let request = client
        .client
        .delete(url)
        .header("X-Subject", &args.subject)
        .header("X-Session-Token", token_header);
    let response = client
        .send(request)
        .await
        .map_err(PollError::into_error)
        .context("request control-plane session revocation")?
        .error_for_status()
        .context("control plane rejected session revocation")?;
    let envelope = response
        .json::<ApiResponse<SessionView>>()
        .await
        .context("decode control-plane session revocation response")?;
    if envelope.data.session_id != id {
        bail!("control plane revoked a different session");
    }
    if !matches!(envelope.data.status.as_str(), "revoking" | "revoked") {
        bail!(
            "control plane returned invalid session state after revocation: {}",
            envelope.data.status
        );
    }

    Ok(envelope.data.status.clone())
}

fn required_epoch(view: &SessionView) -> Result<u64> {
    let epoch = view
        .key_epoch
        .context("control-plane session response omitted keyEpoch")?;
    if epoch == 0 {
        bail!("control-plane session response contains an invalid keyEpoch");
    }
    Ok(epoch)
}

fn client_keys(view: &mut SessionView) -> Result<ClientKeys> {
    let egress = decode_key("egressKey", view.egress_key.take())?;
    let ingress = decode_key("ingressKey", view.ingress_key.take())?;
    let server_sender = view
        .sender_index
        .context("control-plane session response omitted senderIndex")?;
    let server_peer = view
        .peer_index
        .context("control-plane session response omitted peerIndex")?;
    if server_sender == 0 || server_peer == 0 || server_sender == server_peer {
        bail!("control-plane session response contains invalid wire indexes");
    }

    Ok(ClientKeys {
        tx: ingress,
        rx: egress,
        sender_index: server_peer,
        peer_index: server_sender,
    })
}

fn decode_key(name: &str, encoded: Option<String>) -> Result<Zeroizing<[u8; 32]>> {
    let encoded = Zeroizing::new(
        encoded.ok_or_else(|| anyhow!("control-plane session response omitted {name}"))?,
    );
    let decoded = Zeroizing::new(
        STANDARD
            .decode(encoded.as_bytes())
            .with_context(|| format!("decode control-plane {name}"))?,
    );
    if decoded.len() != 32 {
        bail!("control-plane {name} must decode to 32 bytes");
    }
    let mut key = Zeroizing::new([0u8; 32]);
    key.copy_from_slice(&decoded);
    Ok(key)
}

// coverage: lab-only begin — creates protected key files and starts vpn-engine,
// which creates the client TUN interface in the isolated lab.
async fn spawn_engine(
    args: &Args,
    state_dir: &Path,
    epoch: u64,
    virtual_ip: Ipv4Addr,
    keys: ClientKeys,
) -> Result<EngineRun> {
    let key_dir = state_dir.join(format!("keys-{epoch}-{}", Uuid::new_v4()));
    create_private_directory(&key_dir)?;
    let mut key_dir_cleanup = DirectoryCleanup::new(key_dir.clone());
    let tx_key_path = key_dir.join("tx.key");
    let rx_key_path = key_dir.join("rx.key");
    let tx_hex = encode_hex(&keys.tx);
    let rx_hex = encode_hex(&keys.rx);
    write_private_new_file(&tx_key_path, tx_hex.as_bytes())?;
    write_private_new_file(&rx_key_path, rx_hex.as_bytes())?;

    let engine_path = resolve_engine_path(args.engine.as_deref())?;
    let metrics_sock = args
        .metrics_sock
        .clone()
        .unwrap_or_else(|| state_dir.join("engine.sock"));
    let mut command = if let Some(netns) = &args.netns {
        let mut command = Command::new("ip");
        command.args(["netns", "exec", netns]);
        command.arg(&engine_path);
        command
    } else {
        Command::new(&engine_path)
    };
    bind_engine_to_manager(command.as_std_mut());
    command
        .args([
            "client",
            "--remote",
            &args.remote.to_string(),
            "--tun-cidr",
            &format!("{virtual_ip}/{}", args.tun_prefix),
            "--peer",
            &args.peer.context("missing lab peer address")?.to_string(),
            "--tun-name",
            &args.tun_name,
            "--metrics-sock",
            metrics_sock
                .to_str()
                .context("metrics socket path is not valid UTF-8")?,
            "--tx-key-file",
            tx_key_path
                .to_str()
                .context("transmit key path is not valid UTF-8")?,
            "--rx-key-file",
            rx_key_path
                .to_str()
                .context("receive key path is not valid UTF-8")?,
            "--sender-index",
            &keys.sender_index.to_string(),
            "--peer-index",
            &keys.peer_index.to_string(),
        ])
        .stdin(Stdio::null())
        .stdout(Stdio::inherit())
        .stderr(Stdio::inherit())
        .kill_on_drop(true);

    let mut child = command.spawn().context("start vpn-engine client")?;
    let pid = child
        .id()
        .context("vpn-engine did not expose a process ID")?;
    let pid_file = state_dir.join("engine.pid");
    if let Err(error) = write_private_new_file(&pid_file, pid.to_string().as_bytes()) {
        let error = error.context("write vpn-engine PID file");
        let process_cleanup = stop_child(&mut child).await;
        let pid_cleanup = remove_file_if_exists(&pid_file);
        return match (process_cleanup, pid_cleanup) {
            (Ok(()), Ok(())) => Err(error),
            (Err(process_error), Ok(())) => Err(error.context(format!(
                "vpn-engine cleanup also failed: {process_error:#}"
            ))),
            (Ok(()), Err(pid_error)) => Err(error.context(format!(
                "PID-file cleanup also failed: {pid_error:#}"
            ))),
            (Err(process_error), Err(pid_error)) => Err(error.context(format!(
                "vpn-engine cleanup also failed: {process_error:#}; PID-file cleanup also failed: {pid_error:#}"
            ))),
        };
    }

    let engine = EngineRun {
        child,
        key_dir: Some(key_dir),
        pid_file,
    };
    key_dir_cleanup.disarm();
    Ok(engine)
}

// coverage: lab-only end

fn bind_engine_to_manager(command: &mut std::process::Command) {
    #[cfg(target_os = "linux")]
    {
        use std::os::unix::process::CommandExt;

        let manager_pid = std::process::id() as libc::pid_t;
        // Keep the transient TUN owned by the manager even after SIGKILL.
        unsafe {
            command.pre_exec(move || {
                if libc::prctl(libc::PR_SET_PDEATHSIG, libc::SIGKILL as libc::c_ulong) != 0 {
                    return Err(std::io::Error::last_os_error());
                }
                if libc::getppid() != manager_pid {
                    return Err(std::io::Error::from_raw_os_error(libc::ESRCH));
                }
                Ok(())
            });
        }
    }
    #[cfg(not(target_os = "linux"))]
    let _ = command;
}

fn resolve_engine_path(explicit: Option<&Path>) -> Result<PathBuf> {
    let path = if let Some(path) = explicit {
        path.to_path_buf()
    } else {
        let executable = std::env::current_exe().context("locate vpn-cli executable")?;
        executable
            .parent()
            .context("vpn-cli executable has no parent directory")?
            .join(if cfg!(windows) {
                "vpn-engine.exe"
            } else {
                "vpn-engine"
            })
    };
    if !path.is_file() {
        bail!("vpn-engine binary not found: {}", path.display());
    }
    Ok(path)
}

fn ensure_private_directory(path: &Path) -> Result<()> {
    match fs::symlink_metadata(path) {
        Ok(metadata) => {
            if metadata.file_type().is_symlink() || !metadata.is_dir() {
                bail!("state path is not a real directory: {}", path.display());
            }
            check_directory_permissions(path, &metadata)?;
        }
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            create_private_directory_all(path)?;
        }
        Err(error) => return Err(error).with_context(|| format!("inspect {}", path.display())),
    }
    Ok(())
}

fn create_private_directory(path: &Path) -> Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::DirBuilderExt;
        let mut builder = fs::DirBuilder::new();
        builder.mode(0o700);
        builder
            .create(path)
            .with_context(|| format!("create protected directory {}", path.display()))?;
    }
    #[cfg(not(unix))]
    {
        fs::create_dir(path)
            .with_context(|| format!("create protected directory {}", path.display()))?;
    }
    Ok(())
}

fn create_private_directory_all(path: &Path) -> Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::DirBuilderExt;
        let mut builder = fs::DirBuilder::new();
        builder.recursive(true).mode(0o700);
        builder
            .create(path)
            .with_context(|| format!("create protected state directory {}", path.display()))?;
    }
    #[cfg(not(unix))]
    {
        fs::create_dir_all(path)
            .with_context(|| format!("create state directory {}", path.display()))?;
    }
    Ok(())
}

#[cfg(unix)]
fn check_directory_permissions(path: &Path, metadata: &fs::Metadata) -> Result<()> {
    use std::os::unix::fs::PermissionsExt;
    if metadata.permissions().mode() & 0o077 != 0 {
        bail!(
            "state directory must not be accessible by group or other: {}",
            path.display()
        );
    }
    Ok(())
}

#[cfg(not(unix))]
fn check_directory_permissions(_path: &Path, _metadata: &fs::Metadata) -> Result<()> {
    Ok(())
}

fn write_private_new_file(path: &Path, contents: &[u8]) -> Result<()> {
    let parent = path
        .parent()
        .filter(|parent| !parent.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    if !parent.is_dir() {
        bail!("parent directory does not exist: {}", parent.display());
    }
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut file = options
        .open(path)
        .with_context(|| format!("create protected file {}", path.display()))?;
    let write_result = file.write_all(contents).and_then(|_| file.sync_all());
    if let Err(error) = write_result {
        drop(file);
        let error = anyhow!(error).context(format!("write protected file {}", path.display()));
        return match remove_file_if_exists(path) {
            Ok(()) => Err(error),
            Err(cleanup_error) => Err(error.context(format!(
                "partial protected file cleanup also failed: {cleanup_error:#}"
            ))),
        };
    }
    Ok(())
}

fn replace_private_file(path: &Path, contents: &[u8]) -> Result<()> {
    let parent = path.parent().context("missing private file parent")?;
    let temporary = parent.join(format!(".pending-{}", Uuid::new_v4()));
    write_private_new_file(&temporary, contents)?;
    if let Err(error) = fs::rename(&temporary, path) {
        let _ = fs::remove_file(&temporary);
        return Err(error).context("replace private state file");
    }
    fs::File::open(parent)?
        .sync_all()
        .context("persist private state update")
}

fn remove_file_if_exists(path: &Path) -> Result<()> {
    match fs::remove_file(path) {
        Ok(()) => Ok(()),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(error) => Err(error).with_context(|| format!("remove {}", path.display())),
    }
}

fn encode_hex(key: &[u8; 32]) -> Zeroizing<String> {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut encoded = Zeroizing::new(String::with_capacity(64));
    for byte in key {
        encoded.push(HEX[(byte >> 4) as usize] as char);
        encoded.push(HEX[(byte & 0x0f) as usize] as char);
    }
    encoded
}

async fn stop_engine(mut engine: EngineRun) -> Result<()> {
    stop_child(&mut engine.child).await?;
    engine.remove_files()?;
    Ok(())
}

async fn stop_child(child: &mut Child) -> Result<()> {
    if child
        .try_wait()
        .context("check vpn-engine before stopping")?
        .is_none()
    {
        match child.kill().await {
            Ok(()) => {}
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(error) => return Err(error).context("stop vpn-engine"),
        }
    }
    child.wait().await.context("wait for vpn-engine")?;
    Ok(())
}

async fn shutdown_signal() -> std::io::Result<()> {
    #[cfg(unix)]
    {
        let mut terminate =
            tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate())?;
        tokio::select! {
            result = tokio::signal::ctrl_c() => result,
            _ = terminate.recv() => Ok(()),
        }
    }
    #[cfg(not(unix))]
    {
        tokio::signal::ctrl_c().await
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::{
        io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader},
        net::{TcpListener, TcpStream},
        time::timeout,
    };

    async fn accept_request(
        listener: &TcpListener,
        method: &str,
        path: &str,
    ) -> (TcpStream, String, Vec<u8>) {
        let (stream, _) = listener.accept().await.unwrap();
        let mut reader = BufReader::new(stream);
        let mut request_line = String::new();
        reader.read_line(&mut request_line).await.unwrap();
        assert_eq!(request_line, format!("{method} {path} HTTP/1.1\r\n"));
        let mut headers = String::new();
        let mut content_length = 0;
        loop {
            let mut header = String::new();
            assert_ne!(reader.read_line(&mut header).await.unwrap(), 0);
            if header == "\r\n" {
                break;
            }
            let header = header.to_ascii_lowercase();
            if let Some(value) = header.strip_prefix("content-length:") {
                content_length = value.trim().parse().unwrap();
            }
            headers.push_str(&header);
        }
        let mut body = vec![0; content_length];
        reader.read_exact(&mut body).await.unwrap();
        (reader.into_inner(), headers, body)
    }

    async fn send_response(mut stream: TcpStream, status: &str, body: &str) {
        let response = format!(
            "HTTP/1.1 {status}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
            body.len()
        );
        stream.write_all(response.as_bytes()).await.unwrap();
    }

    fn sample_info() -> SessionInfo {
        SessionInfo {
            session_id: "00000000-0000-4000-8000-000000000001".to_owned(),
            session_token: Zeroizing::new("test-session-token".to_owned()),
            subject: "alice".to_owned(),
            virtual_ip: Ipv4Addr::new(10, 80, 1, 129),
            expires_at: "2030-01-01T00:00:00+00:00".to_owned(),
            initial_status: "pending".to_owned(),
            initial_key_epoch: 7,
        }
    }

    fn sample_view() -> SessionView {
        SessionView {
            session_id: Uuid::new_v4().to_string(),
            status: "active".to_owned(),
            virtual_ip: Some("10.80.1.129".to_owned()),
            expires_at: Some("2030-01-01T00:00:00+00:00".to_owned()),
            key_epoch: Some(3),
            backend_instance_id: Some("test-backend".to_owned()),
            egress_key: Some(STANDARD.encode([1u8; 32])),
            ingress_key: Some(STANDARD.encode([2u8; 32])),
            sender_index: Some(11),
            peer_index: Some(22),
            session_token: Some("secret-token".to_owned()),
            transport: None,
            wire_guard: None,
        }
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn parent_death_signal_terminates_engine_child() {
        const PID_FILE_ENV: &str = "HIKABLUE_TEST_ENGINE_CHILD_PID_FILE";
        if let Ok(pid_file) = std::env::var(PID_FILE_ENV) {
            let mut command = std::process::Command::new("/bin/sleep");
            command.arg("60");
            bind_engine_to_manager(&mut command);
            let child = command
                .spawn()
                .expect("start child with parent-death signal");
            fs::write(&pid_file, child.id().to_string()).expect("write child PID");
            std::mem::forget(child);
            std::process::exit(0);
        }

        let pid_file =
            std::env::temp_dir().join(format!("hikablue-engine-child-{}.pid", Uuid::new_v4()));
        let status = std::process::Command::new(
            std::env::current_exe().expect("locate current test executable"),
        )
        .args([
            "--exact",
            "tests::parent_death_signal_terminates_engine_child",
            "--nocapture",
        ])
        .env(PID_FILE_ENV, &pid_file)
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status()
        .expect("start parent helper");
        assert!(status.success(), "parent helper failed: {status}");

        let child_pid = fs::read_to_string(&pid_file)
            .expect("read child PID")
            .parse::<libc::pid_t>()
            .expect("parse child PID");
        let deadline = std::time::Instant::now() + Duration::from_secs(2);
        let mut terminated = false;
        while std::time::Instant::now() < deadline {
            if unsafe { libc::kill(child_pid, 0) } != 0 {
                terminated = std::io::Error::last_os_error().raw_os_error() == Some(libc::ESRCH);
                if terminated {
                    break;
                }
            } else if fs::read_to_string(format!("/proc/{child_pid}/stat"))
                .ok()
                .and_then(|stat| {
                    stat.rsplit_once(") ")
                        .map(|(_, fields)| fields.starts_with('Z'))
                })
                .unwrap_or(false)
            {
                terminated = true;
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        if !terminated {
            unsafe {
                libc::kill(child_pid, libc::SIGKILL);
            }
        }
        let _ = fs::remove_file(pid_file);
        assert!(terminated, "engine child survived manager termination");
    }

    #[test]
    fn client_key_material_reverses_server_directions() {
        let mut view = sample_view();

        let keys = client_keys(&mut view).expect("valid server key material");

        assert_eq!(&*keys.tx, &[2u8; 32]);
        assert_eq!(&*keys.rx, &[1u8; 32]);
        assert_eq!(keys.sender_index, 22);
        assert_eq!(keys.peer_index, 11);
        assert!(view.egress_key.is_none());
        assert!(view.ingress_key.is_none());
    }

    #[test]
    fn malformed_key_length_is_rejected() {
        let encoded = STANDARD.encode([1u8; 31]);

        let error = decode_key("egressKey", Some(encoded)).expect_err("31-byte key must fail");

        assert!(error.to_string().contains("32 bytes"));
    }

    #[test]
    fn full_tunnel_prefixes_are_not_supported() {
        let mut args = test_args();
        args.tun_prefix = 0;
        assert!(validate_args(&args).is_err());
        args.tun_prefix = 24;
        assert!(validate_args(&args).is_ok());
    }

    #[test]
    fn rejects_invalid_client_options() {
        let mut args = test_args();
        args.control_url.set_scheme("http").unwrap();
        assert!(validate_args(&args)
            .unwrap_err()
            .to_string()
            .contains("HTTPS"));

        let mut args = test_args();
        args.subject.clear();
        assert!(validate_args(&args).is_err());
        args.subject = "alice".to_owned();
        args.ttl_seconds = 29;
        assert!(validate_args(&args).is_err());
        args.ttl_seconds = 30;
        args.poll_interval_ms = 99;
        assert!(validate_args(&args).is_err());
        args.poll_interval_ms = 100;
        args.netns = Some("invalid/netns".to_owned());
        assert!(validate_args(&args).is_err());
        args.netns = Some("client-test_1".to_owned());
        assert!(validate_args(&args).is_ok());
    }

    #[tokio::test]
    async fn session_api_retries_creation_and_revokes_using_the_owner_token() {
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
        let mut args = test_args();
        args.control_url = format!("http://{}", listener.local_addr().unwrap())
            .parse()
            .unwrap();
        let info = sample_info();
        let session_path = format!("/v1/sessions/{}", info.session_id);
        let client = Client::builder().no_proxy().build().unwrap();

        let api = async {
            for (http_status, body) in [
                ("503 Service Unavailable", String::new()),
                (
                    "202 Accepted",
                    serde_json::json!({"data": {
                        "sessionId": info.session_id, "status": "pending", "keyEpoch": 7
                    }})
                    .to_string(),
                ),
            ] {
                let (stream, headers, request) =
                    accept_request(&listener, "POST", "/v1/sessions").await;
                assert!(headers.contains("idempotency-key: same-key\r\n"));
                assert!(headers.contains("x-subject: alice\r\n"));
                assert_eq!(
                    serde_json::from_slice::<serde_json::Value>(&request).unwrap(),
                    serde_json::json!({"nodeId": "edge-1", "ttlSeconds": 180})
                );
                send_response(stream, http_status, &body).await;
            }

            let (stream, _, request) = accept_request(&listener, "POST", "/v1/sessions").await;
            assert_eq!(
                serde_json::from_slice::<serde_json::Value>(&request).unwrap(),
                serde_json::json!({
                    "nodeId": "edge-1", "ttlSeconds": 180,
                    "transport": "wireguard", "peerPublicKey": "public-fixture"
                })
            );
            let body = serde_json::json!({"data": {
                "sessionId": info.session_id, "status": "pending", "keyEpoch": 7,
                "transport": "wireguard"
            }});
            send_response(stream, "202 Accepted", &body.to_string()).await;

            for status in ["revoking", "active"] {
                let (stream, headers, _) = accept_request(&listener, "DELETE", &session_path).await;
                assert!(headers.contains("x-session-token: test-session-token\r\n"));
                assert!(headers.contains("x-subject: alice\r\n"));
                let body =
                    serde_json::json!({"data": {"sessionId": info.session_id, "status": status}});
                send_response(stream, "200 OK", &body.to_string()).await;
            }

            for status in ["503 Service Unavailable", "403 Forbidden"] {
                let (stream, _, _) = accept_request(&listener, "GET", &session_path).await;
                send_response(stream, status, "").await;
            }
        };

        let client_calls = async {
            let client = SessionApi {
                client,
                credentials: None,
            };
            let url = args.control_url.join("/v1/sessions").unwrap();
            let created = create_session(&client, url, &args, "same-key", None, args.ttl_seconds)
                .await
                .unwrap();
            let wireguard = create_session(
                &client,
                args.control_url.join("/v1/sessions").unwrap(),
                &args,
                "wireguard-key",
                Some("public-fixture"),
                args.ttl_seconds,
            )
            .await
            .unwrap();
            assert_eq!(wireguard.transport.as_deref(), Some("wireguard"));
            assert_eq!(created.session_id, info.session_id);
            assert_eq!(
                revoke_session(&client, &args, &info).await.unwrap(),
                "revoking"
            );
            assert!(revoke_session(&client, &args, &info)
                .await
                .unwrap_err()
                .to_string()
                .contains("invalid session state"));

            let url = args.control_url.join(&session_path).unwrap();
            assert!(matches!(
                fetch_session(&client, &url, &info.subject, &info.session_token).await,
                Err(PollError::Temporary(_))
            ));
            assert!(matches!(
                fetch_session(&client, &url, &info.subject, &info.session_token).await,
                Err(PollError::Permanent(_))
            ));
        };

        timeout(Duration::from_secs(10), async {
            tokio::join!(api, client_calls)
        })
        .await
        .expect("complete API test exchanges");
    }

    #[tokio::test]
    async fn managed_recovery_replays_the_interrupted_request_then_waits_for_release() {
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
        let mut args = test_args();
        args.control_url = format!("http://{}", listener.local_addr().unwrap())
            .parse()
            .unwrap();
        args.state_dir = std::env::temp_dir().join(format!("hikablue-recovery-{}", Uuid::new_v4()));
        create_private_directory(&args.state_dir).unwrap();
        let record = args.state_dir.join("managed-session-tun0.json");
        save_managed_session(
            &args,
            &record,
            ManagedSessionState::Creating {
                idempotency_key: "interrupted-request".to_owned(),
                public_key: "original-public-key".to_owned(),
                ttl_seconds: 3600,
            },
        )
        .unwrap();
        let info = sample_info();
        let session_path = format!("/v1/sessions/{}", info.session_id);
        let client = SessionApi {
            client: Client::builder().no_proxy().build().unwrap(),
            credentials: None,
        };

        let api = async {
            let (stream, headers, body) = accept_request(&listener, "POST", "/v1/sessions").await;
            assert!(headers.contains("idempotency-key: interrupted-request\r\n"));
            assert_eq!(
                serde_json::from_slice::<serde_json::Value>(&body).unwrap(),
                serde_json::json!({
                    "nodeId": "edge-1", "ttlSeconds": 3600, "transport": "wireguard", "peerPublicKey": "original-public-key",
                })
            );
            send_response(stream, "202 Accepted", &serde_json::json!({"data": {
                "sessionId": info.session_id, "status": "active", "sessionToken": info.session_token.as_str(),
            }}).to_string()).await;
            for (method, state) in [
                ("GET", "active"),
                ("DELETE", "revoking"),
                ("GET", "revoking"),
                ("GET", "revoked"),
                ("GET", "revoked"),
            ] {
                let (stream, headers, _) = accept_request(&listener, method, &session_path).await;
                assert!(headers.contains("x-session-token: test-session-token\r\n"));
                assert!(record.exists());
                send_response(
                    stream,
                    "200 OK",
                    &serde_json::json!({"data": {
                        "sessionId": info.session_id, "status": state,
                    }})
                    .to_string(),
                )
                .await;
            }
        };
        let recover = async {
            recover_prior_session(&client, &args, &record)
                .await
                .unwrap();
            assert!(!record.exists());
            save_managed_session(
                &args,
                &record,
                ManagedSessionState::Created {
                    session_id: info.session_id.clone(),
                    session_token: info.session_token.to_string(),
                },
            )
            .unwrap();
            recover_prior_session(&client, &args, &record)
                .await
                .unwrap();
            assert!(!record.exists());
        };
        timeout(Duration::from_secs(10), async {
            tokio::join!(api, recover)
        })
        .await
        .unwrap();
        fs::remove_dir_all(&args.state_dir).unwrap();
    }

    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn supervisor_keeps_engine_on_stale_epoch_and_stops_on_sigterm() {
        use std::os::unix::fs::PermissionsExt;

        const TEST_STATE_DIR: &str = "HIKABLUE_TEST_SUPERVISOR_STATE_DIR";
        const TEST_CONTROL_URL: &str = "HIKABLUE_TEST_SUPERVISOR_CONTROL_URL";
        let info = sample_info();

        if let Some(state_dir) = std::env::var_os(TEST_STATE_DIR) {
            let mut args = test_args();
            args.state_dir = state_dir.into();
            args.engine = Some(args.state_dir.join("fake-engine"));
            args.control_url = std::env::var(TEST_CONTROL_URL).unwrap().parse().unwrap();
            args.poll_interval_ms = 10;
            supervise(
                &SessionApi {
                    client: Client::builder().no_proxy().build().unwrap(),
                    credentials: None,
                },
                &args,
                &info,
                None,
            )
            .await
            .expect("supervisor stops cleanly");
            return;
        }

        async fn accept_poll(listener: &TcpListener, path: &str) -> TcpStream {
            let (stream, _, _) = accept_request(listener, "GET", path).await;
            stream
        }

        async fn respond(
            stream: TcpStream,
            info: &SessionInfo,
            backend: Option<&str>,
            epoch: u64,
            status: &str,
        ) {
            let mut data = serde_json::json!({
                "sessionId": info.session_id,
                "status": status,
                "virtualIp": info.virtual_ip,
                "keyEpoch": epoch,
                "backendInstanceId": backend,
            });
            if epoch != 6 {
                data["egressKey"] = STANDARD.encode([1u8; 32]).into();
                data["ingressKey"] = STANDARD.encode([2u8; 32]).into();
                data["senderIndex"] = 11.into();
                data["peerIndex"] = 22.into();
            }
            let body = serde_json::json!({"data": data}).to_string();
            send_response(stream, "200 OK", &body).await;
        }

        let state_dir =
            std::env::temp_dir().join(format!("hikablue-supervisor-{}", Uuid::new_v4()));
        create_private_directory(&state_dir).unwrap();
        let _cleanup = DirectoryCleanup::new(state_dir.clone());
        let fake_engine = state_dir.join("fake-engine");
        fs::write(&fake_engine, "#!/bin/sh\nexec /bin/sleep 60\n").unwrap();
        fs::set_permissions(&fake_engine, fs::Permissions::from_mode(0o700)).unwrap();
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
        let mut supervisor = Command::new(std::env::current_exe().unwrap())
            .args([
                "--exact",
                "tests::supervisor_keeps_engine_on_stale_epoch_and_stops_on_sigterm",
                "--nocapture",
            ])
            .env(TEST_STATE_DIR, &state_dir)
            .env(
                TEST_CONTROL_URL,
                format!("http://{}", listener.local_addr().unwrap()),
            )
            .kill_on_drop(true)
            .spawn()
            .unwrap();
        let session_dir = state_dir.join(&info.session_id);
        let engine_pid_file = session_dir.join("engine.pid");
        let session_path = format!("/v1/sessions/{}", info.session_id);

        timeout(Duration::from_secs(10), async {
            respond(
                accept_poll(&listener, &session_path).await,
                &info,
                Some("before-restore"),
                7,
                "active",
            )
            .await;
            let poll = accept_poll(&listener, &session_path).await;
            let original_pid = fs::read_to_string(&engine_pid_file).unwrap();
            respond(poll, &info, Some("before-restore"), 6, "active").await;

            let poll = accept_poll(&listener, &session_path).await;
            assert_eq!(fs::read_to_string(&engine_pid_file).unwrap(), original_pid);
            respond(poll, &info, None, 4, "active").await;

            let poll = accept_poll(&listener, &session_path).await;
            assert_eq!(fs::read_to_string(&engine_pid_file).unwrap(), original_pid);
            send_response(poll, "503 Service Unavailable", "").await;

            let poll = accept_poll(&listener, &session_path).await;
            assert_eq!(fs::read_to_string(&engine_pid_file).unwrap(), original_pid);
            // The entire pending period can pass between two polls after restore.
            respond(poll, &info, Some("after-restore"), 5, "active").await;

            let poll = accept_poll(&listener, &session_path).await;
            assert_ne!(fs::read_to_string(&engine_pid_file).unwrap(), original_pid);
            respond(poll, &info, Some("after-restore"), 5, "pending").await;

            let poll = accept_poll(&listener, &session_path).await;
            assert!(!engine_pid_file.exists());
            respond(poll, &info, Some("after-restore"), 5, "active").await;

            let poll = accept_poll(&listener, &session_path).await;
            assert!(
                !engine_pid_file.exists(),
                "reused a previously installed epoch"
            );
            let supervisor_pid = supervisor.id().unwrap() as libc::pid_t;
            assert_eq!(unsafe { libc::kill(supervisor_pid, libc::SIGTERM) }, 0);
            respond(poll, &info, Some("after-restore"), 5, "active").await;
            assert!(supervisor.wait().await.unwrap().success());
        })
        .await
        .expect("supervisor continues polling after the stale epoch and handles SIGTERM");

        assert_eq!(fs::read_dir(session_dir).unwrap().count(), 0);
    }

    #[test]
    fn session_info_file_does_not_contain_key_material() {
        let info = sample_info();
        let dir = std::env::temp_dir().join(format!("hikablue-session-info-{}", Uuid::new_v4()));
        create_private_directory(&dir).unwrap();
        let _cleanup = DirectoryCleanup::new(dir.clone());
        let path = dir.join("session.json");
        write_session_info(&path, &info).unwrap();
        let content = fs::read_to_string(path).unwrap();
        let view: SessionView = serde_json::from_str(&content).unwrap();
        assert_eq!(view.session_id, info.session_id);
        assert_eq!(view.key_epoch, Some(info.initial_key_epoch));

        assert!(!content.contains("egressKey"));
        assert!(!content.contains("ingressKey"));
        assert!(!content.contains(&STANDARD.encode([1u8; 32])));
    }

    #[test]
    fn uncommitted_key_directory_is_removed() {
        let path = std::env::temp_dir().join(format!("hikablue-key-dir-{}", Uuid::new_v4()));
        fs::create_dir(&path).expect("temporary key directory is created");
        let file = path.join("tx.key");
        fs::write(&file, "test-only").expect("temporary key file is created");

        drop(DirectoryCleanup::new(path.clone()));

        assert!(!path.exists());
    }

    #[cfg(unix)]
    #[test]
    fn created_state_directory_is_private_from_the_start() {
        use std::os::unix::fs::PermissionsExt;

        let path = std::env::temp_dir().join(format!("hikablue-state-{}", Uuid::new_v4()));

        ensure_private_directory(&path).expect("private state directory is created");

        let mode = fs::metadata(&path)
            .expect("state directory metadata exists")
            .permissions()
            .mode();
        assert_eq!(mode & 0o077, 0);
        fs::remove_dir(&path).expect("state directory is cleaned up");
    }

    #[cfg(unix)]
    #[test]
    fn protected_file_is_created_with_owner_only_permissions() {
        use std::os::unix::fs::PermissionsExt;

        let path = std::env::temp_dir().join(format!("hikablue-secret-{}", Uuid::new_v4()));

        write_private_new_file(&path, b"test-only").expect("protected file is created");

        let mode = fs::metadata(&path)
            .expect("protected file metadata exists")
            .permissions()
            .mode();
        assert_eq!(mode & 0o777, 0o600);
        fs::remove_file(&path).expect("protected file is cleaned up");
    }

    fn test_args() -> Args {
        Args {
            control_url: Url::parse("https://127.0.0.1:7443").expect("valid URL"),
            node_id: "edge-1".to_owned(),
            subject: "alice".to_owned(),
            access_token_file: None,
            oidc_token_file: None,
            issuer_ca_cert: None,
            ca_cert: PathBuf::from("ca.crt"),
            remote: "192.168.50.1:51820".parse().expect("valid endpoint"),
            peer: Some(Ipv4Addr::new(10, 80, 1, 1)),
            wireguard_route: None,
            wireguard_full: false,
            wireguard_dns: None,
            wireguard_probe: None,
            wireguard_keepalive_seconds: None,
            tun_prefix: 24,
            ttl_seconds: 180,
            tun_name: "tun0".to_owned(),
            netns: None,
            engine: None,
            state_dir: PathBuf::from("/tmp/vpn-cli-test"),
            session_info: None,
            recover_session: false,
            metrics_sock: None,
            poll_interval_ms: 250,
        }
    }

    #[test]
    fn wireguard_cli_keeps_the_endpoint_on_the_underlay() {
        let mut args = test_args();
        args.peer = None;
        assert!(validate_args(&args).is_err());
        args.wireguard_route = Some("10.80.1.100/32".parse().unwrap());
        validate_args(&args).unwrap();
        args.engine = Some("lab-engine".into());
        assert!(validate_args(&args).is_err());
        args.engine = None;
        args.remote = "[::1]:51820".parse().unwrap();
        assert!(validate_args(&args).is_err());
        args.remote = "10.80.1.100:51820".parse().unwrap();
        assert!(validate_args(&args).is_err());
    }

    #[test]
    fn full_tunnel_requires_dns_and_an_in_namespace_probe() {
        let mut args = test_args();
        args.wireguard_full = true;
        assert!(validate_args(&args).is_err());
        args.wireguard_dns = Some("10.80.1.53".parse().unwrap());
        args.wireguard_probe = Some("10.80.1.100:8080".parse().unwrap());
        validate_args(&args).unwrap();
        args.netns = Some("another-namespace".into());
        assert!(validate_args(&args).is_err());
        args.netns = None;
        args.wireguard_dns = Some(Ipv4Addr::LOCALHOST);
        assert!(validate_args(&args).is_err());
    }

    #[test]
    fn reads_bearer_from_an_owner_only_file_and_redacts_header() {
        use std::os::unix::fs::PermissionsExt;
        let dir = std::env::temp_dir().join(format!("vpn-cli-bearer-{}", Uuid::new_v4()));
        let _cleanup = DirectoryCleanup(Some(dir.clone()));
        create_private_directory(&dir).unwrap();
        let path = dir.join("fixture");
        write_private_new_file(&path, b"test.identity.signature\n").unwrap();
        let value = read_access_token(&path).unwrap();
        assert_eq!(value, "Bearer test.identity.signature");
        assert!(value.is_sensitive());
        fs::set_permissions(&path, fs::Permissions::from_mode(0o644)).unwrap();
        assert!(read_access_token(&path).is_err());
        let symlink = dir.join("another-path");
        std::os::unix::fs::symlink(&path, &symlink).unwrap();
        assert!(read_access_token(&symlink).is_err());
    }
}
