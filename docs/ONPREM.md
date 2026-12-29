# On-prem install — docker compose, Helm, air-gapped

Run AgentOS.NET on your own hardware: a single host with **docker compose**, or a Kubernetes cluster with the
**Helm chart** — online or fully **air-gapped**. (The Azure path is [DEPLOYMENT.md](DEPLOYMENT.md).)

| Path | Use it for | Lives in |
|---|---|---|
| docker compose | one server / a workstation / an evaluation | [`deploy/compose`](../deploy/compose) |
| Helm chart | Kubernetes (kind, k3s, OpenShift-style, managed) | [`deploy/helm/agentos-net`](../deploy/helm/agentos-net) |
| Offline bundle | air-gapped sites (no registry or internet access) | [`deploy/bundle.sh`](../deploy/bundle.sh) |

Both installs run the same topology as the Aspire app model (`infra/AgentOs.AppHost/Program.cs`, the source of
truth):

```
browser ──► Web (Blazor desktop, :8080) ──┐                      ┌──► Postgres 18
        └─► Keycloak (realm `agentic`) ───┼── back channel ──────┤     db `agentos`  (app, every module schema)
            Api (REST, /mcp, runner hub) ─┘   (in-network http)  └──  db `keycloak` (Keycloak's own store)
            Ollama (optional, OpenAI-compatible /v1)
```

- **Keycloak** is the AgentOS.NET image built from `infra/keycloak` — Keycloak 26.6 with the Postgres driver,
  health endpoints, the `agentic` realm and the AgentOS.NET login theme baked in. The realm is imported on the
  first start only; a one-shot step ([`configure-realm.sh`](../deploy/helm/agentos-net/files/configure-realm.sh))
  then points it at your install on every start/upgrade: redirect URIs, client secrets, the `agentos-admin`
  service account the hosts use for member management, and — on the first run only — the seed passwords.
- **Api + Web** run in `Production`, apply every module's EF migrations at boot (serialised by a Postgres
  advisory lock), and bootstrap row-level security (the `agentos_rls` role + policies, [ADR-0012](adr/0012-postgres-row-level-security.md)).
- **DataProtection** keys (they encrypt every tenant secret) are stored in Postgres and **wrapped with a
  certificate** the database never holds ([dataprotection-dr-runbook.md](dataprotection-dr-runbook.md)).
- Health: `/alive` (liveness) and `/health` (readiness — Postgres + Keycloak) on both hosts; Keycloak
  `/health/{started,live,ready}` on its management port 9000.

> Configuration here is **deploy-time only**. LLM providers and keys, agent profiles, budgets and every other
> product setting are set in the desktop (**Settings**) per [ADR-0011](adr/0011-ui-first-configuration.md).

---

## 1. docker compose — cold install

**Needs:** Docker Engine 24+ with the compose plugin, `openssl`, bash ≥ 4.4 and GNU coreutils/sed (any Linux;
on macOS install `bash` + `gnu-sed` or run the scripts in a container), 4 vCPU / 8 GB RAM / 20 GB disk (more
with Ollama). From a clone of the repository (or an extracted [offline bundle](#3-air-gapped-install)):

```bash
cd deploy/compose
cp .env.example .env
./init-secrets.sh                 # random secrets into .env + the DataProtection certificate
docker compose build              # skip when the images were loaded from a bundle
docker compose up -d --wait       # Postgres → Keycloak → realm config → Api + Web, all healthy
```

`init-secrets.sh` replaces every `CHANGE_ME` in `.env` (mode 600) with a random value and writes
`dataprotection/dataprotection.pfx`. Both are git-ignored. **Back them up** — see [Backup](#5-backup--restore).
A value left at `CHANGE_ME` is refused, never applied: `keycloak-config` exits with an error, and the Api/Web
refuse to start in Production while any setting still contains it.

Open **http://localhost:8080** and [sign in as the first admin](#first-admin-login).

What `up` does, in order: Postgres creates the `agentos` and `keycloak` databases on first boot → Keycloak
imports the realm → `keycloak-config` (one-shot) rotates the client secret to `KEYCLOAK_WEB_CLIENT_SECRET`,
sets the redirect URIs to `WEB_PUBLIC_URL`, creates/updates the `agentos-admin` service account
(`KEYCLOAK_ADMIN_CLIENT_SECRET`, see [Keycloak admin access](#keycloak-admin-access)), turns email verification
off unless `SMTP_HOST` is set and — **on the first run only** — sets `operator`'s password and disables the
demo `member` (unless `MEMBER_PASSWORD` is set) → Api + Web migrate the database and turn healthy. Later runs
never touch the seed users again: change their passwords in Keycloak, not in `.env`. `docker compose ps` shows the state; `docker compose logs -f web` the details.

### On a server: TLS in front

Outside `localhost` the browser needs **https** — the auth cookies are `Secure` in Production and Keycloak
requires TLS for non-local clients. Keep the default `BIND_ADDRESS=127.0.0.1` and put a TLS reverse proxy in
front that forwards `X-Forwarded-For`/`X-Forwarded-Proto` and WebSockets (the desktop is Blazor Server). For
example with Caddy (automatic certificates; use `tls internal` or your PKI on a closed network):

```caddyfile
agentos.corp.example { reverse_proxy 127.0.0.1:8080 }
sso.agentos.corp.example { reverse_proxy 127.0.0.1:8081 }
```

Then in `.env`: `WEB_PUBLIC_URL=https://agentos.corp.example`,
`KEYCLOAK_PUBLIC_URL=https://sso.agentos.corp.example`, and `docker compose up -d --wait` again (the realm
step re-runs and rewrites the redirect URIs).

**Public URL, trusted proxies, host names (GAP-05).** `WEB_PUBLIC_URL` is also `Hosting__PublicBaseUrl` on both
hosts: every invitation, pairing and hub link is built from it — never from the request's `Host` header — and the
desktop answers only to its host name (plus `localhost`; `/health` and `/alive` are exempt). It must be `https://`
unless it is `localhost`; a host refuses to start without a valid one. The hosts honour `X-Forwarded-For/Proto` only
from loopback and `TRUSTED_NETWORKS` (default `172.16.0.0/12` — Docker's bridge networks, where a proxy on the host
appears to come from). Narrow it to your compose network's subnet (`docker network inspect agentos-net_default`), and
keep `BIND_ADDRESS=127.0.0.1` so nothing but the proxy reaches the published ports. The Api answers to
`API_ALLOWED_HOSTS` (default `api`, the Web's in-network calls) + `localhost`; add the name your proxy publishes it
under, if any.

**Proxy headers.** Keycloak runs with `KC_PROXY_HEADERS=xforwarded`: it **trusts** `X-Forwarded-Proto`,
`-Host`, `-Port` and `-For` to build its URLs and record client IPs. So (1) keep Keycloak reachable only through
the proxy (`BIND_ADDRESS=127.0.0.1`, or a firewall) — anyone who can reach port 8081 directly can spoof those
headers; (2) the proxy must **set/overwrite** them, never pass client-supplied values through (Caddy does by
default; nginx: `proxy_set_header X-Forwarded-For $remote_addr; proxy_set_header X-Forwarded-Proto $scheme;
proxy_set_header X-Forwarded-Host $host;`); (3) a proxy that speaks the RFC 7239 `Forwarded` header instead
needs `KC_PROXY_HEADERS=forwarded`. On Kubernetes the same applies to the ingress controller (ingress-nginx
sets them; with `use-forwarded-headers: "true"` only behind another trusted L7 hop).

### Local LLMs with Ollama (optional)

```bash
docker compose --profile ollama up -d --wait
docker compose exec ollama ollama pull llama3.1
```

As a **platform admin**, open **Settings → LLM providers** and set **OpenAI-compatible endpoint** to
`http://ollama:11434/v1` (and its model) — then pick provider `Ollama` in an agent profile. On a GPU host,
uncomment the `deploy.resources` block of the `ollama` service.

### Mail (optional)

Set `SMTP_HOST`/`SMTP_PORT`/`SMTP_FROM` (+ `SMTP_STARTTLS`, and `SMTP_AUTH`/`SMTP_USER`/`SMTP_PASSWORD` for
Keycloak) in `.env`. Keycloak reads them at realm import; for a realm that already exists, set them in the
Keycloak admin console (**Realm settings → Email**). The hosts send invitations through an unauthenticated
relay (`Email:*`).

---

## 2. Kubernetes with Helm

**Needs:** Kubernetes ≥ 1.29, Helm 3.14+ or 4, a default StorageClass (bundled Postgres), and for a real
deploy an ingress controller + TLS certificates. Api/Web pods run non-root on a read-only root filesystem
(writable `/tmp` emptyDir) without a service-account token; Ollama runs as uid 1000 with its models on the
volume. The chart deploys Api, Web, Keycloak (bundled or yours),
Postgres (bundled or yours) and optionally Ollama.

### Try it on kind

```bash
kind create cluster --name agentos

# Images: build them (deploy/bundle.sh build), then load them into the node
deploy/bundle.sh build --version 0.6.0
for i in api web keycloak; do kind load docker-image agentos-net/$i:0.6.0 --name agentos; done

# DataProtection wrapping certificate → a Secret (keep the .pfx + password somewhere safe)
openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -subj "/CN=AgentOS.NET DataProtection" \
  -keyout dp.key -out dp.crt
DP_PASSWORD=$(openssl rand -hex 24)
openssl pkcs12 -export -inkey dp.key -in dp.crt -out dataprotection.pfx -passout "pass:$DP_PASSWORD"
kubectl create namespace agentos
kubectl -n agentos create secret generic agentos-dataprotection --from-file=dataprotection.pfx

helm install agentos deploy/helm/agentos-net -n agentos \
  -f deploy/helm/agentos-net/ci/kind-values.yaml \
  --set secrets.dataProtectionCertificatePassword="$DP_PASSWORD" \
  --wait --timeout 15m

kubectl -n agentos port-forward svc/agentos-agentos-net-web 8080:80 &
kubectl -n agentos port-forward svc/agentos-agentos-net-keycloak 8081:8080 &
```

Open **http://localhost:8080**. `ci/kind-values.yaml` disables the ingress and sets both public URLs to
`localhost` (a secure context, so plain http works there). The chart generates the other credentials — `helm
install` prints how to read them (NOTES).

### Production install

1. **Images** — push them to your registry (`deploy/bundle.sh push registry.corp:5000`, see
   [air-gapped](#3-air-gapped-install)) and set `global.imageRegistry` (+ `global.imagePullSecrets`).
2. **Secrets** — create them yourself instead of letting the chart generate them:

   ```bash
   kubectl -n agentos create secret generic agentos-secrets \
     --from-literal=postgres-password="$(openssl rand -hex 24)" \
     --from-literal=keycloak-admin-password="$(openssl rand -hex 24)" \
     --from-literal=keycloak-web-client-secret="$(openssl rand -hex 32)" \
     --from-literal=keycloak-admin-client-secret="$(openssl rand -hex 32)" \
     --from-literal=operator-password='<first admin password>' \
     --from-literal=dataprotection-certificate-password="$DP_PASSWORD"
     # optional: member-password, smtp-password
   kubectl -n agentos create secret generic agentos-dataprotection --from-file=dataprotection.pfx
   ```

3. **TLS** — `kubernetes.io/tls` secrets named in `ingress.tls.secretNames` (or cert-manager annotations under
   `ingress.annotations`).
4. **Values** (`my-values.yaml`):

   ```yaml
   global: { imageRegistry: registry.corp:5000 }
   secrets: { existingSecret: agentos-secrets }
   ingress:
     className: nginx            # your controller
     hosts: { web: agentos.corp.example, keycloak: sso.agentos.corp.example }
   postgresql:
     persistence: { size: 50Gi, storageClass: fast-ssd }
   # GAP-05: trust X-Forwarded-* only from your ingress controller's pods — the default is every private range.
   forwardedHeaders:
     trustedNetworks: "10.42.0.0/16"   # your pod CIDR (or trustedProxies: "<controller IPs>")
   ```

   The chart sets `Hosting__PublicBaseUrl` to `web.publicUrl` (default `https://<ingress.hosts.web>`) on both hosts:
   every invitation, pairing and hub link is built from it, never from the request's `Host`, and the desktop answers
   only to that host name (+ `localhost`; the probe paths are exempt). The Api answers to its Service name and
   `ingress.hosts.api`. A plain `http://` public URL is refused unless it is `localhost` (the kind values).

5. `helm install agentos deploy/helm/agentos-net -n agentos -f my-values.yaml --wait --timeout 15m`

### GitOps (Argo CD, Flux) and `helm template`

Without `secrets.existingSecret` the chart generates missing credentials and reads them back on upgrade with
Helm's `lookup` — which returns nothing when there is no live cluster to ask: `helm template`, Argo CD and
Flux renders, `--dry-run=client`, helm-diff. Such a render would mint **new** random passwords on every sync
(Postgres keeps the one from its first boot, so the app breaks). Therefore:

- **GitOps installs must use `secrets.existingSecret`** (created out of band — Sealed Secrets, External
  Secrets, SOPS — with the keys listed above), and should set `secrets.generate=false` so a missing secret
  fails the sync instead of generating one.
- An **upgrade** whose release Secret cannot be found fails at render time rather than rotating credentials.

Every value is documented in [`values.yaml`](../deploy/helm/agentos-net/values.yaml). The chart fails at render
time — not at runtime — on configurations that cannot work (key wrapping required but unconfigured, an
external Keycloak without its URL, several Web replicas without sticky sessions).

### Your own Postgres or Keycloak

- **External Postgres** — `postgresql.enabled=false` and `externalDatabase.{host,port,database,username,sslMode}`
  (password: `postgres-password` in the secret). Create the `agentos` and `keycloak` databases first. The user
  must **own** them and hold **`CREATEROLE`**: the hosts create the `agentos_rls` role, its grants and the
  row-level-security policies at every boot. Without it the hosts **refuse to start** with "Row-level security
  could not be set up, so AgentOS.NET will not start" (`Persistence:RowLevelSecurity=false` runs without it, on
  application filters only — on purpose, and reported Degraded by `/health`).
- **External Keycloak** — `keycloak.enabled=false`, `keycloak.publicUrl=https://sso.corp.example`. Import
  [`infra/keycloak/agentic-realm.json`](../infra/keycloak/agentic-realm.json) and copy
  [`infra/keycloak/themes/agentos`](../infra/keycloak/themes/agentos) into its themes directory first; the realm
  Job then configures the clients against `keycloak.internalUrl` (default: the public URL) with the master-realm
  admin from the secret. Set `keycloak.configureRealm=false` to manage the realm yourself: `agentic-web`
  redirect URI `<web>/*` with client secret = `keycloak-web-client-secret`, and a confidential client
  `agentos-admin` (service accounts on, every login flow off, secret = `keycloak-admin-client-secret`) whose
  service account holds the `realm-management` roles `manage-users`, `view-users`, `query-users`, `view-realm`.
  On Keycloak 26.8 or newer it also needs the default client scope `kc-admin-api`; without it the admin API answers
  every call with 401 and members can't be invited, listed or removed.
- **Azure Key Vault** wrapping instead of a certificate: `dataProtection.keyVaultKeyId` (pods need a workload
  identity with *Key Vault Crypto User*). When it is set the certificate Secret is neither mounted nor
  required.

### Scaling

Keep `web.replicaCount: 1` unless your ingress has **cookie affinity** (Blazor Server keeps a live circuit
per tab; the DataProtection ring is shared through Postgres, so cookies survive across replicas). The bundled
Keycloak and Postgres are single instances — for HA use your own clustered Keycloak and a managed/HA Postgres.

---

## 3. Air-gapped install

On a connected machine with the repository, Docker, Helm and bash ≥ 4.4 + GNU sed (Linux):

```bash
deploy/bundle.sh build                      # agentos-net/{api,web,keycloak}:<version>
deploy/bundle.sh save [--with-ollama]       # → dist/agentos-net-<version>.tar.gz + .sha256
```

The bundle holds every image (`docker save`: Api, Web, Keycloak, Postgres[, Ollama]) with a `SHA256SUMS`, the
compose files, the packaged Helm chart (`helm/agentos-net-<version>.tgz` — chart version = app version, so
`<version>` must be semver), these docs and `bundle.sh` itself. Behind a registry mirror, build
Keycloak from it: `deploy/bundle.sh build --keycloak-image registry.corp/keycloak/keycloak:26.6`.

Carry it over, verify and load:

```bash
sha256sum -c agentos-net-<version>.tar.gz.sha256
tar -xzf agentos-net-<version>.tar.gz && cd agentos-net-<version>
./bundle.sh load                            # checks SHA256SUMS (refuses without it), then docker load
```

- **compose:** `cd compose && cp .env.example .env && ./init-secrets.sh && docker compose up -d --wait --no-build`
  (`.env.example` in the bundle already pins `AGENTOS_VERSION`).
- **Kubernetes:** `./bundle.sh push registry.corp:5000`, then
  `helm install agentos helm/agentos-net-<version>.tgz --set global.imageRegistry=registry.corp:5000 …`
  as in [Production install](#production-install).
- **Ollama models:** copy a model store from a connected host (`~/.ollama/models`, or the `ollama-data`
  volume) into the target's volume — nothing is pulled at runtime.

Nothing in the stack calls the internet at runtime except the LLM providers you configure.

---

## 4. Upgrade

1. Read the release notes (breaking changes, Postgres/Keycloak version moves). **Back up first** (§5).
2. Get the new images (`git pull && docker compose build`, or load the new bundle).
3. Roll:
   - compose: set `AGENTOS_VERSION` in `.env` (bundle installs) → `docker compose up -d --wait`
   - Helm: `helm upgrade agentos <chart> -n agentos -f my-values.yaml --wait --timeout 15m`
4. Database migrations run at boot, per module, serialised by an advisory lock — rolling several replicas is
   safe **between versions on the same row-level-security stage**; the one upgrade that is not rolling-safe is
   below. The realm step re-runs (idempotent; seed passwords are never re-applied). Verify with `/health` and a
   sign-in.

### Upgrading to row-level security stage 2 — stop the old version first

The release that brings RLS stage 2 ([ADR-0012](adr/0012-postgres-row-level-security.md): a connection with no
tenant sees **nothing**; settings, the audit trail and invitations under RLS; the audit hash chain) rewrites the
database policies when its **first** replica boots. From that moment an Api or Web replica still running the
previous version reads through the new policies with its old assumptions: its tenant-less reads (platform settings
and model keys resolved off a request, the scheduler, the Autopilot scan, the runner handshake) come back empty, and
the audit rows it writes carry no chain link, so **Verify chain** reports the trail broken from there. Do this
upgrade as a stop-then-start cut-over, never side by side:

- **compose:** `docker compose up -d --wait` recreates each container (the old one stops before the new one starts),
  which is enough with one `api` and one `web`. If you scaled them, run `docker compose stop api web` first.
- **Helm:** a Deployment rolls new pods up before the old ones go. Scale the old version to zero first, then
  upgrade (the chart puts `replicaCount` back):

  ```bash
  kubectl -n agentos scale deployment -l app.kubernetes.io/component=api --replicas=0
  kubectl -n agentos scale deployment -l app.kubernetes.io/component=web --replicas=0
  kubectl -n agentos wait --for=delete pod -l 'app.kubernetes.io/component in (api,web)' --timeout=5m
  helm upgrade agentos <chart> -n agentos -f my-values.yaml --wait --timeout 15m
  ```

Expect a few minutes without the desktop and the Api. Later upgrades on stage 2 roll as usual, with one exception:

**The release that puts `tenants.api_tokens` under row-level security (#337).** From its first boot on, a replica of an
earlier version no longer finds any API token and answers scripts, CI and the VS Code extension with 401; the desktop
is not affected. While replicas roll this lasts until the last old one is gone; the cut-over above avoids it. **Going
back** to an earlier version leaves the policy in place, so take it off by hand:

```sql
ALTER TABLE tenants.api_tokens NO FORCE ROW LEVEL SECURITY;
ALTER TABLE tenants.api_tokens DISABLE ROW LEVEL SECURITY;
```

The next start of the newer version puts it back.

Notes:

- **Keycloak never re-imports an existing realm.** Realm changes shipped in a release (a new role, client
  setting) are applied by `configure-realm.sh` or listed in the release notes for the admin console.
- **Postgres major upgrades** (e.g. 18 → 19) need `pg_upgrade` or dump/restore — a new image tag alone will
  refuse the old data directory. Minor upgrades (18.x) are a tag bump.
- **Rollback** = restore the pre-upgrade backup and redeploy the previous version (migrations are forward-only).
- Never rotate the DataProtection certificate by replacing it: add the new one and keep the old until every
  key it wrapped has expired (90 days by default) — see the [DR runbook](dataprotection-dr-runbook.md).

---

## 5. Backup & restore

Back up **three things, kept apart**: the `agentos` database (holds the DataProtection key ring *and* the
encrypted tenant secrets — one dump, same point in time), the `keycloak` database (users, credentials), and the
**DataProtection certificate + its password** (`deploy/compose/dataprotection/` + `.env`, or the
`agentos-dataprotection` and main Secrets). A database without its certificate cannot decrypt a single tenant
secret.

**compose:**

```bash
cd deploy/compose
docker compose exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -Fc "$POSTGRES_DB"' > agentos-$(date +%F).dump
docker compose exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -Fc keycloak'      > keycloak-$(date +%F).dump
```

**Kubernetes (bundled Postgres):**

```bash
kubectl -n agentos exec agentos-agentos-net-postgres-0 -- sh -c 'pg_dump -U "$POSTGRES_USER" -Fc "$POSTGRES_DB"' > agentos.dump
kubectl -n agentos exec agentos-agentos-net-postgres-0 -- sh -c 'pg_dump -U "$POSTGRES_USER" -Fc keycloak'      > keycloak.dump
```

**Restore** (compose shown; on Kubernetes scale `web`, `api` and `keycloak` to 0 and use `kubectl exec -i`):

```bash
docker compose down                              # add -v to start from empty volumes
docker compose up -d --wait postgres
for db in agentos keycloak; do
  docker compose exec -T postgres sh -c "pg_restore -U \"\$POSTGRES_USER\" -d $db --clean --if-exists --no-owner --no-privileges" < $db-<date>.dump
done
docker compose up -d --wait
```

`--no-owner --no-privileges` matters: the dump carries grants to the `agentos_rls` role, which a fresh server
does not have yet — the hosts re-create the role, its grants and the policies when they boot. Then **verify
decryption** before declaring recovery: sign in as a tenant admin → Settings → saved API keys must show as
set (DR drill steps: [dataprotection-dr-runbook.md](dataprotection-dr-runbook.md#drill-do-this-once-before-go-live)).

---

## First admin login

The realm ships one administrator, **`operator`** — tenant admin of the `default` tenant **and**
`platform-admin` (platform-wide settings). Its password is the one you set:

- compose: `OPERATOR_PASSWORD` in `deploy/compose/.env`
- Helm: `kubectl -n agentos get secret <secret> -o jsonpath='{.data.operator-password}' | base64 -d`

After the first sign-in:

1. **Settings → LLM providers** — add your provider key (or the Ollama endpoint). Keys are per tenant and
   encrypted with the wrapped key ring.
2. **System → About** — every service Up, and **Key ring: Certificate** (Degraded = unwrapped).
3. Invite people (**Settings → Users**) or let them sign up; give admins the `admin` role and only platform
   operators `platform-admin` in the Keycloak admin console (`<keycloak>/admin`, master-realm user
   `KEYCLOAK_ADMIN_USERNAME`).
4. Retire the bootstrap admin — see [Keycloak admin access](#keycloak-admin-access).

### Keycloak admin access

Two different identities talk to Keycloak's admin API:

| Who | Identity | Rights | Used for |
|---|---|---|---|
| Api + Web | `agentos-admin` client in realm `agentic` (client_credentials, `KEYCLOAK_ADMIN_CLIENT_SECRET` / `keycloak-admin-client-secret`) | `realm-management`: `manage-users`, `view-users`, `query-users`, `view-realm` — nothing in other realms, no client or realm settings | member lifecycle: invite/create users, role mappings, password-reset / invitation e-mails, tenant lookups |
| `configure-realm.sh` (`keycloak-config` / the Helm realm Job) | master-realm bootstrap admin (`KEYCLOAK_ADMIN_USERNAME` / `KEYCLOAK_ADMIN_PASSWORD`) | full | creating the clients and the service account, realm settings |

Keycloak 26 flags the bootstrap admin as **temporary**. After the first successful `up` / install, create a
permanent admin of your own in the master realm (ideally bound to your corporate IdP) and **disable or delete
the bootstrap admin** (or at least rotate its password in Keycloak). The hosts keep working — they never use
it. From then on the realm step finds the bootstrap admin unusable but the service account working, logs
*"the realm was configured before. Nothing changed."* and exits 0, so `docker compose up` and `helm upgrade`
keep working. To re-apply a changed `WEB_PUBLIC_URL` or rotate a client secret later, put a working
master-realm admin into `KEYCLOAK_ADMIN_USERNAME`/`KEYCLOAK_ADMIN_PASSWORD` (compose `.env`; Helm
`keycloak.adminUsername` + `keycloak-admin-password`) for that run.
Keycloak shows its server version only to master-realm admins, so **System → About** lists the Keycloak
card without a version under the service account.

---

## Troubleshooting

| Symptom | Cause → fix |
|---|---|
| `docker compose config`: *required variable … is missing* | `.env` missing a secret — run `./init-secrets.sh` (it fills new `CHANGE_ME` keys added by an upgrade too; copy them from `.env.example` first). |
| `keycloak-config` / realm Job: *still holds the CHANGE_ME placeholder*; Api/Web: *Refusing to start … CHANGE_ME* | A secret was never filled in. Run `./init-secrets.sh` or set the value. |
| Settings → Users: *Keycloak admin token request failed (401)* | `KEYCLOAK_ADMIN_CLIENT_SECRET` / `keycloak-admin-client-secret` differs from the `agentos-admin` client's secret — re-run the realm step with a working master admin, or copy the secret from the client's *Credentials* tab. |
| Keycloak: *HTTPS required* / browser drops the session | Plain http on a non-localhost name. Put TLS in front ([§1](#on-a-server-tls-in-front)) and use https public URLs. |
| *invalid redirect_uri* at sign-in | `WEB_PUBLIC_URL` / `web.publicUrl` differs from the URL in the browser. Fix it and re-run `docker compose up -d` / `helm upgrade` (the realm step rewrites the redirect URIs). |
| Sign-in loops, *IDX10205 issuer invalid* | `KEYCLOAK_PUBLIC_URL` differs from how browsers reach Keycloak — the issuer is fixed to it. |
| Api/Web exit: *RequireKeyWrapping is on but the key ring is unwrapped* | The certificate is not mounted or its path/password is wrong. Check `dataprotection/` and `DATAPROTECTION_CERTIFICATE_*`, or the Helm Secret. |
| HTTP 431 on Keycloak | Oversized cookie jar on a shared host name — compose/Helm raise Keycloak's limit to 128K; use dedicated host names per install (and `COOKIE_PREFIX` / `web.cookiePrefix`). |
| Host exits: `Row-level security could not be set up` (log: `Row-level security bootstrap FAILED`) | The database user lacks `CREATEROLE`/ownership (external Postgres). Grant it (or have a DBA create `agentos_rls` and grant it), restart. |
| Log: `libgssapi_krb5.so.2: cannot open shared object file` | Harmless — Npgsql probing Kerberos; the app uses password auth. |
| Api/Web exit: *Hosting:PublicBaseUrl is required outside Development* / *must use https://* | Set `WEB_PUBLIC_URL` / `web.publicUrl` to the desktop's `https://` URL (`http://` only for `localhost`). |
| HTTP 400 with an empty body on every page | The browser's host name is not the public URL's (nor `localhost`) — fix `WEB_PUBLIC_URL` / `web.publicUrl`, or add the extra name to `AllowedHosts`. |
| Audit / rate limits show the proxy's IP, sign-in builds `http://` redirect URIs | The proxy is not a trusted peer — add its network to `TRUSTED_NETWORKS` / `forwardedHeaders.trustedNetworks`. |
| Log: *Plugin … refused: its SHA-256 … is not in Plugins:AllowedSha256* | Unapproved plugin assembly (GAP-19). If you trust it, add the logged hash to `Plugins__AllowedSha256` and restart. |

Related: [DEPLOYMENT.md](DEPLOYMENT.md) (Azure), [CONFIG.md](CONFIG.md) (settings),
[keycloak-prod-runbook.md](keycloak-prod-runbook.md), [dataprotection-dr-runbook.md](dataprotection-dr-runbook.md).
