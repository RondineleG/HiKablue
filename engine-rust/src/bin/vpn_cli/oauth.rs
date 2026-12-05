use anyhow::{anyhow, bail, Context, Result};
use clap::Parser;
use reqwest::{header::HeaderValue, Client, StatusCode, Url};
use serde::{Deserialize, Serialize};
use std::{
    fs::{self, File, OpenOptions},
    io::Read,
    os::unix::fs::{MetadataExt, OpenOptionsExt},
    path::{Path, PathBuf},
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use tokio::sync::Mutex;
use tokio::time::{sleep, Instant};
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};

const MAX_CREDENTIAL_BYTES: usize = 64 * 1024;
const DEVICE_GRANT: &str = "urn:ietf:params:oauth:grant-type:device_code";
const LOCK_PREFIX: &str = ".oauth-lock-";

#[derive(Parser)]
#[command(
    name = "vpn-cli login",
    about = "Authorize this client with OAuth device login"
)]
pub(super) struct LoginArgs {
    #[arg(long)]
    issuer: Url,
    #[arg(long)]
    client_id: String,
    #[arg(long)]
    scope: String,
    #[arg(long)]
    control_url: Url,
    #[arg(long)]
    oidc_token_file: PathBuf,
    #[arg(long)]
    issuer_ca_cert: Option<PathBuf>,
}

#[derive(Deserialize)]
struct Metadata {
    #[serde(deserialize_with = "deserialize_url")]
    issuer: Url,
    #[serde(deserialize_with = "deserialize_url")]
    device_authorization_endpoint: Url,
    #[serde(deserialize_with = "deserialize_url")]
    token_endpoint: Url,
}

#[derive(Deserialize)]
struct DeviceAuthorization {
    device_code: String,
    user_code: String,
    #[serde(deserialize_with = "deserialize_url")]
    verification_uri: Url,
    expires_in: u64,
    interval: Option<u64>,
}

impl Drop for DeviceAuthorization {
    fn drop(&mut self) {
        self.device_code.zeroize();
        self.user_code.zeroize();
    }
}

#[derive(Deserialize, ZeroizeOnDrop)]
struct TokenResponse {
    access_token: String,
    refresh_token: Option<String>,
    token_type: String,
    expires_in: u64,
}

#[derive(Deserialize)]
struct OAuthFailure {
    error: String,
}

#[derive(Serialize, Deserialize, ZeroizeOnDrop)]
struct Tokens {
    control_origin: String,
    token_endpoint: String,
    client_id: String,
    access_token: String,
    refresh_token: String,
    expires_at: u64,
    refresh_at: u64,
}

pub(super) struct Store {
    path: PathBuf,
    control_origin: String,
    client: Client,
    retry_after: Mutex<Option<(HeaderValue, Instant)>>,
}

pub(super) enum CredentialError {
    Temporary(anyhow::Error),
    Permanent(anyhow::Error),
}

fn deserialize_url<'de, D: serde::Deserializer<'de>>(decoder: D) -> Result<Url, D::Error> {
    let text = String::deserialize(decoder)?;
    Url::parse(&text).map_err(serde::de::Error::custom)
}

impl CredentialError {
    fn permanent(error: impl Into<anyhow::Error>) -> Self {
        Self::Permanent(error.into())
    }
}

fn https_url(url: &Url) -> Result<()> {
    if url.scheme() != "https"
        || url.host().is_none()
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
    {
        bail!("OAuth requires HTTPS URLs without user information or fragments");
    }
    Ok(())
}

fn wall_time() -> Result<u64> {
    Ok(SystemTime::now().duration_since(UNIX_EPOCH)?.as_secs())
}

fn protected_parent(path: &Path) -> Result<&Path> {
    let parent = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .context("use a credential path inside an owner-only directory")?;
    let metadata = fs::symlink_metadata(parent).context("inspect OAuth credential directory")?;
    if !metadata.is_dir()
        || metadata.uid() != unsafe { libc::geteuid() }
        || metadata.mode() & 0o077 != 0
    {
        bail!("OAuth credential directory must be owned by the caller and private");
    }
    Ok(parent)
}

fn private_file(file: &File) -> Result<()> {
    let metadata = file.metadata()?;
    if !metadata.is_file()
        || metadata.uid() != unsafe { libc::geteuid() }
        || metadata.mode() & 0o077 != 0
    {
        bail!("OAuth credential and lock must be regular, owner-only files");
    }
    Ok(())
}

async fn lock_credentials(path: &Path) -> Result<File> {
    let parent = protected_parent(path)?;
    let name = path
        .file_name()
        .context("missing OAuth credential filename")?;
    let mut lock_name = std::ffi::OsString::from(LOCK_PREFIX);
    lock_name.push(name);
    let file = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .mode(0o600)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(parent.join(lock_name))
        .context("open OAuth credential lock")?;
    private_file(&file)?;
    let until = Instant::now() + Duration::from_secs(15);
    loop {
        match file.try_lock() {
            Ok(()) => return Ok(file),
            Err(std::fs::TryLockError::WouldBlock) if Instant::now() < until => {
                sleep(Duration::from_millis(100)).await;
            }
            Err(error) => return Err(error).context("lock OAuth credential store"),
        }
    }
}

fn load_tokens(path: &Path) -> Result<Tokens> {
    let file = OpenOptions::new()
        .read(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(path)
        .context("open OAuth credentials; run vpn-cli login first")?;
    private_file(&file)?;
    let mut bytes = Zeroizing::new(Vec::new());
    file.take((MAX_CREDENTIAL_BYTES + 1) as u64)
        .read_to_end(&mut bytes)?;
    if bytes.len() > MAX_CREDENTIAL_BYTES {
        bail!("OAuth credential file exceeds the size limit");
    }
    serde_json::from_slice(&bytes).context("read OAuth credential format")
}

fn save_tokens(path: &Path, tokens: &Tokens) -> Result<()> {
    protected_parent(path)?;
    let payload = Zeroizing::new(serde_json::to_vec(tokens)?);
    super::replace_private_file(path, &payload)
}

fn issuer_client(ca: Option<&Path>) -> Result<Client> {
    let mut client = Client::builder()
        .https_only(true)
        .redirect(reqwest::redirect::Policy::none())
        .timeout(Duration::from_secs(8));
    if let Some(path) = ca {
        client = client.add_root_certificate(reqwest::Certificate::from_pem(
            &fs::read(path).context("read issuer CA certificate")?,
        )?);
    }
    client.build().context("build OAuth HTTPS client")
}

impl Tokens {
    fn update(&mut self, mut token: TokenResponse, now: u64) -> Result<()> {
        if !token.token_type.eq_ignore_ascii_case("bearer")
            || token.expires_in == 0
            || token.expires_in > 7 * 24 * 60 * 60
        {
            bail!("issuer returned an unsupported OAuth token type or lifetime");
        }
        super::bearer_header(&token.access_token)?;
        if let Some(refresh) = token.refresh_token.take() {
            if refresh.is_empty() || refresh.len() > 16 * 1024 {
                bail!("issuer returned an invalid refresh token");
            }
            self.refresh_token.zeroize();
            self.refresh_token = refresh;
        }
        if self.refresh_token.is_empty() {
            bail!("issuer did not return a refresh token; allow offline access for this client");
        }
        self.expires_at = now + token.expires_in;
        self.refresh_at = self.expires_at - (token.expires_in / 5).clamp(1, 30);
        self.access_token.zeroize();
        self.access_token = std::mem::take(&mut token.access_token);
        Ok(())
    }
}

impl Store {
    pub(super) fn open(path: PathBuf, control: &Url, ca: Option<&Path>) -> Result<Self> {
        https_url(control)?;
        protected_parent(&path)?;
        if path
            .file_name()
            .is_none_or(|name| name.as_encoded_bytes().starts_with(LOCK_PREFIX.as_bytes()))
        {
            bail!("invalid OAuth credential filename");
        }
        Ok(Self {
            path,
            control_origin: control.origin().ascii_serialization(),
            client: issuer_client(ca)?,
            retry_after: Mutex::new(None),
        })
    }

    pub(super) async fn bearer(
        &self,
        rejected: Option<&HeaderValue>,
    ) -> Result<HeaderValue, CredentialError> {
        use CredentialError::{Permanent, Temporary};
        let _lock = lock_credentials(&self.path).await.map_err(Temporary)?;
        let mut tokens = load_tokens(&self.path).map_err(Permanent)?;
        if tokens.control_origin != self.control_origin {
            return Err(Permanent(anyhow!(
                "OAuth credentials belong to a different control API origin"
            )));
        }
        let current = super::bearer_header(&tokens.access_token).map_err(Permanent)?;
        let now = wall_time().map_err(Permanent)?;
        let forced = rejected.is_some_and(|previous| previous == current);
        if !forced && tokens.refresh_at > now {
            return Ok(current);
        }
        let mut retry_after = self.retry_after.lock().await;
        if retry_after
            .as_ref()
            .is_some_and(|(token, expiry)| token == current && *expiry > Instant::now())
        {
            return if !forced && tokens.expires_at > now {
                Ok(current)
            } else {
                Err(Temporary(anyhow!("waiting to retry OAuth refresh")))
            };
        }
        let endpoint = Url::parse(&tokens.token_endpoint).map_err(CredentialError::permanent)?;
        https_url(&endpoint).map_err(Permanent)?;
        match self.refresh(endpoint, &tokens).await {
            Ok(token) => {
                *retry_after = None;
                tokens
                    .update(token, wall_time().map_err(Permanent)?)
                    .map_err(Permanent)?;
                save_tokens(&self.path, &tokens).map_err(Permanent)?;
                super::bearer_header(&tokens.access_token).map_err(Permanent)
            }
            Err(Temporary(error)) => {
                *retry_after = Some((current.clone(), Instant::now() + Duration::from_secs(5)));
                if !forced && tokens.expires_at > wall_time().map_err(Permanent)? {
                    Ok(current)
                } else {
                    Err(Temporary(error))
                }
            }
            Err(error) => Err(error),
        }
    }

    async fn refresh(
        &self,
        endpoint: Url,
        tokens: &Tokens,
    ) -> Result<TokenResponse, CredentialError> {
        use CredentialError::{Permanent, Temporary};
        let response = self
            .client
            .post(endpoint)
            .form(&[
                ("grant_type", "refresh_token"),
                ("client_id", tokens.client_id.as_str()),
                ("refresh_token", tokens.refresh_token.as_str()),
            ])
            .send()
            .await
            .map_err(|_| Temporary(anyhow!("OAuth refresh endpoint is unreachable")))?;
        let status = response.status();
        if status.is_server_error()
            || status == StatusCode::TOO_MANY_REQUESTS
            || status == StatusCode::REQUEST_TIMEOUT
        {
            return Err(Temporary(anyhow!(
                "OAuth refresh temporarily unavailable (HTTP {status})"
            )));
        }
        if !status.is_success() {
            return Err(Permanent(anyhow!(
                "OAuth refresh was rejected (HTTP {status}); run vpn-cli login"
            )));
        }
        response
            .json()
            .await
            .map_err(|_| Permanent(anyhow!("invalid OAuth refresh response")))
    }
}

pub(super) async fn login(args: LoginArgs) -> Result<()> {
    let store = Store::open(
        args.oidc_token_file,
        &args.control_url,
        args.issuer_ca_cert.as_deref(),
    )?;
    https_url(&args.issuer)?;
    if args.issuer.query().is_some()
        || args.client_id.trim().is_empty()
        || args.scope.trim().is_empty()
    {
        bail!("configure an issuer without a query, a client ID and an access-token scope");
    }
    let discovery = format!(
        "{}/.well-known/openid-configuration",
        args.issuer.as_str().trim_end_matches('/')
    );
    let metadata: Metadata = store
        .client
        .get(discovery)
        .send()
        .await?
        .error_for_status()?
        .json()
        .await
        .context("read OAuth issuer discovery")?;
    if metadata.issuer != args.issuer {
        bail!("OAuth discovery issuer does not match the configured issuer");
    }
    https_url(&metadata.device_authorization_endpoint)?;
    https_url(&metadata.token_endpoint)?;
    let device: DeviceAuthorization = store
        .client
        .post(metadata.device_authorization_endpoint)
        .form(&[
            ("client_id", args.client_id.as_str()),
            ("scope", args.scope.as_str()),
        ])
        .send()
        .await?
        .error_for_status()?
        .json()
        .await
        .context("read device authorization")?;
    https_url(&device.verification_uri)?;
    if device.expires_in == 0
        || device.expires_in > 3600
        || device.user_code.is_empty()
        || device.user_code.len() > 128
        || device.user_code.chars().any(char::is_control)
        || device.device_code.is_empty()
    {
        bail!("issuer returned invalid device authorization");
    }
    println!(
        "Open {} in your browser and enter code {}",
        device.verification_uri, device.user_code
    );
    let response = poll_device(
        &store.client,
        &metadata.token_endpoint,
        &args.client_id,
        &device,
    )
    .await?;
    let mut tokens = Tokens {
        control_origin: store.control_origin.clone(),
        token_endpoint: metadata.token_endpoint.to_string(),
        client_id: args.client_id,
        access_token: String::new(),
        refresh_token: String::new(),
        expires_at: 0,
        refresh_at: 0,
    };
    tokens.update(response, wall_time()?)?;
    let _lock = lock_credentials(&store.path).await?;
    save_tokens(&store.path, &tokens)?;
    println!("OAuth login saved to the private credential file");
    Ok(())
}

async fn poll_device(
    client: &Client,
    endpoint: &Url,
    client_id: &str,
    device: &DeviceAuthorization,
) -> Result<TokenResponse> {
    let until = Instant::now() + Duration::from_secs(device.expires_in);
    let mut interval = Duration::from_secs(device.interval.unwrap_or(5).max(1));
    loop {
        if interval >= until.saturating_duration_since(Instant::now()) {
            bail!("OAuth device authorization expired");
        }
        sleep(interval).await;
        let response = match client
            .post(endpoint.clone())
            .form(&[
                ("grant_type", DEVICE_GRANT),
                ("client_id", client_id),
                ("device_code", &device.device_code),
            ])
            .send()
            .await
        {
            Ok(response) => response,
            Err(error) if error.is_timeout() || error.is_connect() => {
                interval = interval.saturating_mul(2);
                continue;
            }
            Err(_) => bail!("OAuth device token request failed"),
        };
        if response.status().is_success() {
            return response.json().await.context("read device token response");
        }
        if response.status().is_server_error() || response.status() == StatusCode::TOO_MANY_REQUESTS
        {
            interval = interval.saturating_mul(2);
            continue;
        }
        match response.json::<OAuthFailure>().await?.error.as_str() {
            "authorization_pending" => {}
            "slow_down" => interval = interval.saturating_add(Duration::from_secs(5)),
            "access_denied" => bail!("OAuth device authorization was denied"),
            "expired_token" => bail!("OAuth device authorization expired"),
            _ => bail!("issuer rejected the OAuth device grant"),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        os::unix::fs::PermissionsExt,
        process::{Child, Command, Stdio},
    };
    use uuid::Uuid;

    const SESSION: &str = "00000000-0000-4000-8000-000000000001";

    struct Fixture {
        directory: PathBuf,
        child: Child,
    }

    impl Fixture {
        fn start() -> Self {
            let directory = std::env::temp_dir().join(format!("hikablue-oauth-{}", Uuid::new_v4()));
            super::super::create_private_directory(&directory).unwrap();
            let lab = Path::new(env!("CARGO_MANIFEST_DIR")).join("../tests/lab");
            for command in ["init", "issue-server"] {
                assert!(Command::new("bash")
                    .arg(lab.join("gen-lab-pki.sh"))
                    .arg(command)
                    .arg(directory.join("pki"))
                    .stdout(Stdio::null())
                    .stderr(Stdio::null())
                    .status()
                    .unwrap()
                    .success());
            }
            let child = Command::new("python3")
                .arg(lab.join("oauth-fixture.py"))
                .arg(&directory)
                .spawn()
                .unwrap();
            Self { directory, child }
        }

        async fn origin(&mut self) -> Url {
            for _ in 0..100 {
                if let Ok(origin) = fs::read_to_string(self.directory.join("origin")) {
                    if let Ok(url) = Url::parse(&origin) {
                        return url;
                    }
                }
                assert!(self.child.try_wait().unwrap().is_none());
                sleep(Duration::from_millis(20)).await;
            }
            panic!("OAuth fixture did not start");
        }
    }

    impl Drop for Fixture {
        fn drop(&mut self) {
            let _ = self.child.kill();
            let _ = self.child.wait();
            let _ = fs::remove_dir_all(&self.directory);
        }
    }

    #[tokio::test]
    async fn refresh_preserves_the_session_and_rotates_the_cached_credential() {
        let mut fixture = Fixture::start();
        let url = fixture.origin().await;
        let path = fixture.directory.join("oauth.json");
        let ca = fixture.directory.join("pki/ca/ca.crt");
        login(LoginArgs {
            issuer: url.clone(),
            control_url: url.clone(),
            client_id: "cli-test".into(),
            scope: "vpn.sessions offline_access".into(),
            oidc_token_file: path.clone(),
            issuer_ca_cert: Some(ca.clone()),
        })
        .await
        .unwrap();
        assert_eq!(fs::metadata(&path).unwrap().mode() & 0o777, 0o600);
        assert_eq!(load_tokens(&path).unwrap().access_token, "access-one");

        let control = super::super::SessionApi {
            client: issuer_client(Some(&ca)).unwrap(),
            credentials: Some(Store::open(path.clone(), &url, Some(&ca)).unwrap()),
        };
        let request = || {
            control
                .client
                .get(url.join(&format!("v1/sessions/{SESSION}")).unwrap())
                .header("X-Session-Token", "synthetic-session-capability")
        };
        let (first, concurrent) = tokio::join!(control.send(request()), control.send(request()));
        for result in [first, concurrent] {
            let response = result.map_err(super::super::PollError::into_error).unwrap();
            assert_eq!(response.status(), StatusCode::OK);
            let view: serde_json::Value = response.json().await.unwrap();
            assert_eq!(view["data"]["sessionId"], SESSION);
            assert_eq!(view["data"]["status"], "active");
        }
        let mut tokens = load_tokens(&path).unwrap();
        assert_eq!(tokens.refresh_token, "refresh-two");
        let store = control.credentials.as_ref().unwrap();
        tokens.refresh_at = 0;
        save_tokens(&path, &tokens).unwrap();
        for _ in 0..2 {
            assert!(matches!(store.bearer(None).await, Ok(value) if value == "Bearer access-two"));
        }
        tokens.expires_at = 0;
        save_tokens(&path, &tokens).unwrap();
        assert!(matches!(
            store.bearer(None).await,
            Err(CredentialError::Temporary(_))
        ));
        // End the backoff without delaying the test suite.
        *store.retry_after.lock().await = None;
        assert!(matches!(store.bearer(None).await, Ok(value) if value == "Bearer access-three"));
        assert_eq!(load_tokens(&path).unwrap().refresh_token, "refresh-two");
        let response = control
            .send(request())
            .await
            .map_err(super::super::PollError::into_error)
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);

        let other = Url::parse("https://different.invalid/").unwrap();
        let mismatched = Store::open(path.clone(), &other, Some(&ca)).unwrap();
        assert!(
            matches!(mismatched.bearer(None).await, Err(CredentialError::Permanent(error)) if error.to_string().contains("different control API"))
        );
        let mut tokens = load_tokens(&path).unwrap();
        tokens.refresh_token = Uuid::new_v4().to_string();
        tokens.refresh_at = 0;
        save_tokens(&path, &tokens).unwrap();
        assert!(
            matches!(store.bearer(None).await, Err(CredentialError::Permanent(error)) if error.to_string().contains("refresh was rejected"))
        );
        fs::set_permissions(&path, fs::Permissions::from_mode(0o644)).unwrap();
        assert!(load_tokens(&path).is_err());
        fs::set_permissions(&fixture.directory, fs::Permissions::from_mode(0o755)).unwrap();
        assert!(Store::open(path, &url, Some(&ca)).is_err());
    }

    #[tokio::test]
    async fn device_denial_expiration_and_slow_down_stop_polling() {
        let mut fixture = Fixture::start();
        let url = fixture.origin().await;
        let client = issuer_client(Some(&fixture.directory.join("pki/ca/ca.crt"))).unwrap();
        for (code, expires_in, expected) in [
            ("denied", 4, "denied"),
            ("slow", 3, "expired"),
            ("unused", 0, "expired"),
        ] {
            let device = DeviceAuthorization {
                device_code: code.into(),
                user_code: "synthetic".into(),
                verification_uri: url.clone(),
                expires_in,
                interval: Some(1),
            };
            let result =
                poll_device(&client, &url.join("token").unwrap(), "cli-test", &device).await;
            assert!(matches!(result, Err(error) if error.to_string().contains(expected)));
        }
    }

    #[test]
    fn requires_https_and_supported_token_responses() {
        for url in [
            "http://127.0.0.1/",
            "https://user:pass@127.0.0.1/",
            "https://127.0.0.1/#fragment",
        ] {
            assert!(https_url(&Url::parse(url).unwrap()).is_err());
        }
        let mut tokens = Tokens {
            control_origin: "https://127.0.0.1".into(),
            token_endpoint: String::new(),
            client_id: "cli-test".into(),
            access_token: String::new(),
            refresh_token: String::new(),
            expires_at: 0,
            refresh_at: 0,
        };
        let token = |token_type: &str, refresh_token: Option<&str>, expires_in| TokenResponse {
            access_token: "synthetic".into(),
            refresh_token: refresh_token.map(ToOwned::to_owned),
            token_type: token_type.into(),
            expires_in,
        };
        for response in [
            token("Bearer", None, 60),
            token("Bearer", Some(""), 60),
            token("Bearer", Some("refresh"), 0),
            token("Other", Some("refresh"), 50),
        ] {
            assert!(tokens.update(response, 1000).is_err());
        }
        assert!(tokens
            .update(token("bearer", Some("refresh"), 10), 1000)
            .is_ok());
        assert_eq!((tokens.refresh_at, tokens.expires_at), (1008, 1010));
    }
}
