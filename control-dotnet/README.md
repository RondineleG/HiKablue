# control-dotnet — vpn-control

`vpn-control` (C#/.NET) owns authentication, IPAM, session lifecycle and
auditing backed by PostgreSQL. Today it delivers:

- `POST /internal/heartbeats` — records a heartbeat for the loopback telemetry
  demo (`{nodeId, engineHealthy, metrics?}`). The orchestrating agent uses
  the gRPC `NodeChannel` for its own heartbeats and command acknowledgements.
- `GET /v1/nodes` — requires `X-Admin-Token` and lists nodes with `lastSeen` and `engineHealthy` tracked
  separately: a quiet node is stale, a beating node with a dead engine is
  degraded — different failures, different fields.
- `POST /v1/sessions` — allocates a session: picks an eligible (healthy,
  beating) node, reserves a virtual IP and writes the `ProvisionPeer`
  outbox command **in one transaction** (ADR-0001). Answers 202 with the
  session view and its `statusUrl`. Honors `Idempotency-Key`: same key +
  same payload replays the original session, same key + a different
  payload answers 409. The create/replay response carries a one-time
  `sessionToken` bootstrap capability.
- `GET /v1/sessions/{id}` — session view for the owner presenting that
  token as `X-Session-Token`, or for an admin. For an active session, the
  response carries the registered backend identity. The API returns `503`
  while the current control-plane process awaits that backend's registration.
- `DELETE /v1/sessions/{id}` — with the same owner token or admin token,
  moves the session to `revoking` and writes
  the `RevokePeer` outbox command; the IP lease is released only after the
  backend confirms removal.
- `GET /health/live`, `GET /health/ready` — liveness, and readiness that
  additionally proves PostgreSQL answers (`SELECT 1`).

In the isolated lab, `X-Subject` names the owner. Session-level access control comes from the
bootstrap `sessionToken`: owner GET/DELETE require `X-Session-Token`
unless `X-Admin-Token` matches `VpnControl:AdminToken`. Only the SHA-256
digest of the token is stored; idempotent replay derives the same token
from an independent session secret without persisting the token. Session responses carry
`Cache-Control: no-store`. Persistence lives in `Data/` (EF Core +
Npgsql, schema in `initial-control-plane` migration per ADR-0001); the
pool comes from `VpnControl:IpPoolCidr` (default `10.42.0.0/22`). With no
`VpnControl:ConnectionString` configured the process still boots — the
heartbeat slice stays usable and only DB-backed routes fail.
- `VpnControl.Tests` — xunit tests: registry, HTTP contracts, and the
  session service on real PostgreSQL via Testcontainers (last-IP
  contention, idempotency replay/conflict, revoke lifecycle, owner/admin
  reads).

## Authenticated WireGuard sessions

Configure the control-plane service with a trusted OpenID Connect issuer and
its API audience. The issuer must serve discovery metadata and signing keys
over HTTPS. Use an audience for the API and issue access tokens with the
configured scope.

```dotenv
VpnControl__UserAuthentication__Enabled=true
VpnControl__UserAuthentication__Authority=https://identity.example.test
VpnControl__UserAuthentication__Audience=hikablue-api
VpnControl__UserAuthentication__RequiredScope=vpn.sessions
VpnControl__NodePools__exit_east=10.80.1.0/24
VpnControl__NodePools__exit_west=10.80.2.0/24
```

Use `vpn-cli login` with an identity provider that supports device authorization
and refresh grants. Supply `--oidc-token-file` to the session command to use
the cached login and renew the bearer. `--access-token-file` also accepts a
token issued externally. The API uses the validated token's `sub` claim as
session owner and requires the session capability for owner reads and revocations. The
authenticated profile accepts WireGuard sessions only. Node certificates
still authenticate gRPC registration.

Node pools must be canonical, non-overlapping IPv4 prefixes. The first
usable address is the gateway. For example, `exit_east` configures
`10.80.1.1/24` on its WireGuard interface and registers that exact address
and prefix over mTLS. Drain conflicting leases before changing its pool.
Loopback remains the application listener. Expose only the intended REST
routes through a TLS entry point, and preserve client certificates on
the node's gRPC connection.

The operations page and per-owner quota are optional. Enable the page at
`/operations` with `VpnControl__OperationsDashboardEnabled=true`. Set
`VpnControl__MaxConcurrentSessionsPerOwner` to a positive limit across all
nodes. See the [Debian settings](../deploy/debian/README.md#operations-dashboard-and-owner-quota).

**Security:** the heartbeat endpoint is **lab-only** and answers only to a
**shared secret**: every request must carry `X-Heartbeat-Token`, configured
via `VpnControl:HeartbeatToken` (or the `VpnControl__HeartbeatToken`
environment variable). With the route enabled (the default), startup requires
the token and requests with missing or incorrect tokens receive HTTP 401.
With `VpnControl__LegacyHeartbeatEnabled=false`, the service skips the
legacy credential and omits the route. Requests to it return HTTP 404.
Follow the [migration and rollback procedure](../docs/heartbeat-migration.md)
before changing systemd credentials. In both modes the service checks its
URLs at startup and **refuses to start on a
non-loopback bind** (wildcard, LAN, `0.0.0.0`), whatever the configuration
source (`urls`, `ASPNETCORE_URLS`, appsettings).

The shared HTTP heartbeat token is scoped to the isolated telemetry demo.
The gRPC `NodeChannel` authenticates each node through a client certificate
with a SPIFFE identity. See "Limitações conhecidas" for payload limits and
node expiry.

Run: `dotnet run --project VpnControl` (binds `http://127.0.0.1:5080` by
default; `urls` config or `ASPNETCORE_URLS` may override but must stay
loopback) · Test: `dotnet test
VpnControl.Tests`

Layout (single project, separation by folders):

```
VpnControl/
  Program.cs                        bootstrap + loopback guard
  Endpoints/Base/                   BaseEndPoint<TEntity> (UseCase → HTTP mapping)
  Endpoints/Internal/               lab-only intake (heartbeat)
  Endpoints/V1/Nodes/               public node list
  Endpoints/V1/Sessions/            session create/read/revoke
  Endpoints/HealthEndpoint.cs       /health/live + /health/ready
  Data/                             ControlDbContext + rows + migrations (ADR-0001)
  UseCases/{Nodes,Sessions}/        IUseCase<TRequest, TResponse> implementations
  Services/                         NodeService over NodeRegistry (in-memory),
                                    SessionService (IPAM + lifecycle on PostgreSQL)
  Entities/                         Node (+ Base/BaseEntity)
  Interfaces/                       IEndpointAsync, IUseCase, INodeService
  Requests/                         RequestResult / EResultStatus (OnForkHub result pattern)
  Extensions/                       MapRegisteredEndpointsAsync + AddVpnControl (convention DI)
  Models/                           Heartbeat, NodeView, ApiResponse records
  Security/                         LoopbackGuard, HeartbeatAuth
```

## Limitações conhecidas

Proteções ativas no Marco 1 (laboratório isolado):

- `/internal/heartbeats` exige o segredo compartilhado `X-Heartbeat-Token`
  (config `VpnControl:HeartbeatToken` / env `VpnControl__HeartbeatToken`);
  por padrão, a rota está ativa e o serviço exige o token para iniciar.
  Uma requisição sem o token correto recebe HTTP 401. Com
  `VpnControl__LegacyHeartbeatEnabled=false`, a rota fica ausente (HTTP 404)
  e a aplicação dispensa essa credencial. O vínculo local continua obrigatório.
- O payload do heartbeat é limitado — `node_id` ≤ 128 caracteres, ≤ 64
  chaves de métrica com ≤ 64 caracteres cada; violações respondem 422.
- O registro em memória é limitado a 1024 nós (`maxNodes`) — um `nodeId`
  novo com a tabela cheia responde 429; nós conhecidos continuam
  atualizando.
- Nós que param de enviar heartbeat expiram do registro após 10 minutos
  sem `LastSeen` novo.
- O documento OpenAPI é servido em `/openapi/v1.json` (loopback apenas).
- O acesso do dono usa `X-Session-Token`, devolvido na criação da sessão.
  Apenas o resumo SHA-256 desse token é persistido. O perfil autenticado
  exige também um token do emissor configurado.
  `X-Admin-Token` (`VpnControl:AdminToken`) permite leitura/revogação
  administrativa.

O token HTTP é compartilhado pelo laboratório de telemetria. No `NodeChannel`,
a identidade de cada nó vem do certificado mTLS. `GET /v1/nodes` exige
`X-Admin-Token` e permanece em loopback, conforme o `LoopbackGuard`.

### Administrative authorization

Set `VpnControl:AdminAuthentication:Mode=Oidc` and configure the existing user
OIDC authority and API audience. Set `VpnControl:AdminAuthentication:Scope`
to the dedicated administrative scope and `VpnControl:AdminAuthentication:RoleClaim`
to the issuer's role claim (for example `roles`). The issuer must emit
literal allowlisted role values. Keep the user-session scope separate.

| Role | Capability |
| --- | --- |
| `vpn-operations-reader` | Read node and session inventory, inspect a session without its keys, and inspect snapshot metadata |
| `vpn-session-operator` | Administrative revocation with a transactional audit record |
| `vpn-snapshot-approver` | Approve an exact snapshot with a transactional audit record |

Unconfigured administration is disabled. An existing lab or dashboard
deployment must explicitly choose `Legacy` and set
`VpnControl:AdminAuthentication:LegacyUntilUtc` to its approved time in
`YYYY-MM-DDTHH:MM:SSZ` format. Keep the shared credential in its encrypted
credential store during that window. Legacy authorization rejects requests
that also supply Authorization. In OIDC mode the shared token has no effect.
Preserve the prior settings and cutoff in the timed rollback plan, and
schedule dashboard and administrative mutation rollout after their follow-up
changes. Session owners still require their identity and session capability.

The [audit migration and operator runbook](../docs/admin-audit.md)
describe transactional failure behavior, database access, retention,
and rollback. Deploy the migration before enabling administrative mutations.
