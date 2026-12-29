# Changelog

All notable changes to AgentOS.NET are recorded here. The format follows
[Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/) and the project uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html) — see [docs/RELEASE.md](docs/RELEASE.md) for the
version policy, how a release is cut, and how to verify the published images.

Sections map to Conventional Commit types: `feat` → **Added**, `perf` / `refactor` / behaviour changes →
**Changed**, `fix` → **Fixed**, `fix(security)` / `security` → **Security**; anything that needs an operator
action on upgrade also gets a **Migration notes** entry.

## [Unreleased]

Everything on `main` before the first tagged release. AgentOS.NET has not shipped a tagged release yet;
`<Version>` in `Directory.Build.props` is 0.6.0.

### Added

- **Ticket trackers (E1.8).** A board's tickets can come from **Azure DevOps Boards** (WIQL by area / iteration /
  state / tags) or **Jira Cloud** (REST v3, JQL) while its code stays on GitHub / Azure Repos. Comments are the
  ticket's discussion with the maintainer rule mapped to project roles; a run moves the ticket on start and merge,
  links its pull request and asks its questions there. API tokens are stored encrypted. See docs/INTEGRATIONS.md.

- **Board + Autopilot.** A Projects-style board that spans many repositories: tickets with dependencies,
  file attachments, live plain-language progress, Stop / Try again / Ask for changes / Fix the failing
  checks. Autopilot runs each ticket as a Microsoft Agent Framework workflow (drawn as a graph in the Workflow
  app), driven by an Orchestrator agent that decides while rules only guard; it resumes interrupted work
  after a restart, updates behind branches, sends conflicts back to the Coding agent and closes superseded
  pull requests and delivered epics.
- **More agents.** Reviewer (reviews every change before testing), Testing (accepts a change against its
  criteria; failures already on the base branch get their own ticket), Discovery (New idea) and
  Retrospective (turns lessons into project practices every agent follows), alongside the original
  Requirement → Coding → Testing → QA pipeline. The Coding agent writes and updates the PR description.
- **Design gate** ([ADR-0016](docs/adr/0016-design-gate.md)). An optional Autopilot step between Test and
  Merge for UI tickets (`area:ui` by default once on): the Testing agent takes screenshots of the changed
  screens at phone and desktop width, light and dark, and a Designer agent checks them before merge; requested
  changes go back as a fix round, and the owner can approve or ask for changes on the task's Design panel.
- **Run on your own computer.** Pair a developer machine with a one-time code or the VS Code extension; Board
  sessions run on the local Claude / Codex CLI with scoped autonomy (no API tokens on the server), keep the
  machine awake while working, can use local test data, and *Try the app* runs a project's latest version
  locally.
- **Knowledge graph** shared by the three phases of a ticket (slice 1).
- **Insights.** Tokens per agent split into fresh input · cache read · cache write · output, cost per class,
  delivery metrics (first-try rate, fix rounds, time to merge), real usage reported from members' computers: the
  models that really ran, with every helper agent's tokens counted under its own model. Delivery is compared by coding
  model: tasks merged, first-try rate, fix rounds, tokens and time.
- **LLM providers.** Claude, Azure OpenAI, Microsoft Agent Framework, bring-your-own-key OpenAI, Google
  Gemini and xAI Grok, plus an OpenAI-compatible provider for self-hosted / air-gapped models (vLLM, Ollama,
  LM Studio). Price table with exact-id lookup, prompt-cache rates and long-context tiers.
- **UI-first configuration** ([ADR-0011](docs/adr/0011-ui-first-configuration.md)): one flat Settings rail
  with search, Agent profiles (pick a model, the provider follows), Model keys per provider with Test,
  Platform settings for platform admins, Autopilot settings and agent run time limits.
- **RBAC v2** (E1.2): roles viewer · developer · approver · auditor · admin over one permission matrix in code,
  enforced on every endpoint and in the desktop; per-board memberships (Users → Board access) restrict a board
  to its members; an `IRoleClaimMapper` hook for IdP groups (E1.1). The matrix gates the `/v1` routes and their
  deprecated twins alike, and composes with API-token scopes: a personal token carries its owner's role (never more)
  and is revoked when that member's roles change.
- **Enterprise basics.** API tokens / service accounts, tenant export + purge (Settings → Data), audit log of
  every settings and config write, workspace rules + versioned agent prompts, per-tenant run admission
  (concurrency + burst), scheduled runs (once or cron).
- **Desktop.** GNOME / Adwaita desktop with Dash, Activities, virtual workspaces, Ctrl/⌘+K search,
  System → About with every service probed live, animated agent characters and living icons (with an
  opt-out).
- **Release pipeline**: signed Api / Web images on GHCR with CycloneDX SBOMs and SLSA provenance
  ([docs/RELEASE.md](docs/RELEASE.md)), and this changelog.
- **Operations**: Grafana + Azure Monitor dashboards, Prometheus alert rules with promtool tests and runbooks,
  SLOs, and run / budget / health metrics (`deploy/observability`,
  [docs/OPERATIONS.md](docs/OPERATIONS.md)).
- **On-prem install** ([docs/ONPREM.md](docs/ONPREM.md)): docker compose for one host, a Helm chart for
  Kubernetes and an offline image bundle for air-gapped sites — Postgres, Keycloak with the AgentOS.NET realm
  and theme, Api, Web and optional Ollama, with the key ring certificate-wrapped and row-level security on by
  default. CI lints and templates the chart and runs a cold install plus an upgrade on kind.

- **API tokens v2 + `/v1` (E1.3).** Personal API tokens for every member and service accounts for admins, scoped
  `read` / `run` / `admin`, salted-HMAC storage, a platform max-lifetime setting
  (`Tenants:ApiTokens:MaxLifetimeDays`), use + refusal auditing. The Api serves every route under `/v1` with a
  published OpenAPI document ([docs/api/openapi-v1.json](docs/api/openapi-v1.json)) and a
  [deprecation policy](docs/API.md#deprecation-policy). The VS Code extension can store a token and start a run.
- **Approval policies** (E1.5). Per tenant and per project (Settings › Autopilot › Approvals): a person with the
  new **Approver** role (or an admin) approves the plan, opening the pull request, the change and/or the merge on
  **Board › Tasks › Approvals** — Approve, or Reject with a reason; who and when are recorded and audited
  (`approval.decided`). Autopilot and the per-ticket MAF workflow wait at each gate and resume once approved;
  optional draft pull requests.

### Changed

- The dock is the MVP: Home · Board · Insights · Settings; Terminal and Files are Board tabs, and one
  Activity log holds changes, sign-ins and tool calls.
- Agents follow the target repository's own instruction files (`AGENTS.md`, `CLAUDE.md`,
  `.github/copilot-instructions.md`, `.cursor/rules`).
- 60 fps desktop: no idle animation loops, no always-on backdrop filter, fingerprinted and cached static
  assets.

### Fixed

- **Member management on Keycloak 26.8.** The setup script of the compose and Helm installs gives the `agentos-admin` service
  account the client scope that newer Keycloak versions ask for. The shipped version is still 26.6, which has no such scope.
- **Claude with your own API key works again.** Every call failed at run time, because the SDK in use no longer matched the AI
  libraries it runs on. The gateway uses Anthropic's official SDK now. Runs on a paired computer were not affected.
- **An answer that breaks off is no result.** When a model stops at its output limit, declines, or can't meet the asked-for form,
  the run says so in plain words and what to change, instead of "not parseable JSON". Its tokens still count toward the budget.
- **A run keeps the answer it gave.** When a helper agent finished in the background after the answer, the CLI's closing
  small talk replaced it, and the run was asked for its answer again.
- **A closed pull request ends the work on it.** After a person closed a task's pull request, the next request to the AI
  still pushed to its branch, and the Reviewer and Testing agents commented there. Now that request starts over on a new
  branch with a new pull request, and Autopilot stops a finished task whose pull request was closed and says why.
- **Autopilot reads commit statuses as well as check runs.** A project whose checks report only as statuses (Jenkins, a
  script on your own computer) looked like it had no checks, so its changes were never reviewed, tested or merged.
- **Agents can open the test data a computer offers them** (`REMOTE_AGENT_DATA`). Newer Claude Code versions refuse
  reads outside the run folder, so the runner now adds a read-only rule for exactly those folders and files.
- **Prices for Claude Opus 5.6, Sonnet 5.6 and Fable 5.2.** They were missing from the price table, so a run on them
  was costed at the unknown-model rate ($15 / $75), almost four times the real price of Opus 5.6.
- Autopilot: a failed fix round keeps its pull request; a task out of fix rounds is blocked once; the retry
  budget survives restarts; a fresh attempt never reuses a branch an interrupted one left behind.
- Board agent runs never fall back to the offline demo in place of the real model; offline canned output is
  labelled and never shipped as a pull request.
- Paired runners: a run's whole process tree ends with it; answers never queue behind coding runs; UTF-8
  pipes to and from the CLI; re-connecting a computer replaces its old offline entries.
- Sign-in cookies are isolated per instance and a failed OIDC callback restarts sign-in instead of erroring.
- Code-scanning (CodeQL) alerts are cleared as they land, with compiler-enforced twins for their classes.

### Deprecated

- The unversioned Api routes (`/pipeline`, `/runs`, `/tenants/…`, …) — use the same path under `/v1`. They keep
  working until at least **2027-05-03** and answer with `Deprecation`, `Sunset` and `Link: rel="successor-version"`
  headers ([docs/API.md](docs/API.md#deprecation-policy)).

### Security

- **API tokens are under row-level security** like every other tenant table; no table is exempt any more (#337).
- **Revoking an invitation also holds while somebody is using it** (#337): the account just made is taken back. So is one that
  could not be recorded. When Keycloak's answer to "create this account" gets lost, the account is looked up instead of being
  taken for not made; if that settles nothing, the audit trail names the account an administrator should look for.
- **An invitation link no longer tells the invited address** (#337). The sign-up page asks for it, ten wrong addresses
  close the link for an hour, and `email` is gone from the answer of `GET /v1/tenants/invitations/preview` (the security
  exception of the [deprecation policy](docs/API.md#deprecation-policy)); clients ask the invitee.
- Refused uses of an invitation leave one audit row per reason and hour, with a count, instead of one each (#337).
- **A board id from a client must be the tenant's own.** Creating a session, and every route with a board id in its path,
  now answers 404 for another tenant's board; before, such an id read as a board nobody had restricted. No data of the
  other tenant was ever returned (row-level security hides its rows).
- Postgres row-level security on every tenant table ([ADR-0012](docs/adr/0012-postgres-row-level-security.md)).
- DataProtection key ring wrapped with Azure Key Vault or a certificate.
- Governance evidence is never dropped silently; a Human checkpoint with no operator fails closed.
- Paired runners: command allowlist, per-session approval, kill on timeout, pairing token in a header
  instead of the URL.
- Tenant-listing / provisioning endpoints are platform-admin only; a QA gate runs before every pull request;
  third-party ticket text is fenced as untrusted data; `Path.Combine` is banned at build time.
- Keycloak member admin can use a least-privilege service-account client (`client_credentials`, only the
  user-management roles) instead of a master-realm admin password; outside Development the host refuses to
  start while any setting still holds the on-prem `CHANGE_ME` placeholder.
- Repository safety (E1.5, threat-model GAP-18): approval gates fail closed (rejected, or nobody can approve, stops
  the task — never assumed); no pull request from and no merge of the default branch (server + runner deny rules);
  every merge reads the base branch's classic protection and rulesets, reviews, required checks and `CODEOWNERS`
  through the GitHub API and refuses what the protection would refuse — also when the token could bypass it.
- VS Code runner extension: `@vscode/vsce` 4.1.0 brings `@azure/msal-node` to 7.1.2, past the advisory on
  authorization-code-flow parameter disclosure (< 7.1.0; dev-only dependency).
- Edge hardening (threat model GAP-05): forwarded headers are trusted only from loopback and the configured
  ingress (`Hosting:TrustedNetworks` / `Hosting:TrustedProxies`); every link the server hands out — invitations,
  VS Code pairing, the runner's hub URL — comes from `Hosting:PublicBaseUrl`, never the request `Host`; the hosts
  answer only to that host name (or `AllowedHosts`); the runner refuses plain `http://` servers except localhost in
  Development.
- Authorization in the service, not only the UI (GAP-17): tenant purge checks platform-admin itself; a sign-in
  without a tenant claim is refused instead of falling back to the `default` tenant.
- Sign-out is a POST with an antiforgery token, the VS Code approve form is antiforgery-protected, and plugins load
  only when their SHA-256 is listed in `Plugins:AllowedSha256` (GAP-19).
- Invitations are single-use, bound to the invited address and revocable from Settings › Users (GAP-11); the
  audit trail is append-only for the application's database role and hash-chained per tenant, with **Verify
  chain** in Settings › Activity log (GAP-11b).
- Row-level security stage 2 (GAP-14): a connection with no tenant sees nothing; settings, the audit trail and
  invitations are under RLS; cross-tenant platform work runs in explicit, counted platform scopes; a failed RLS
  bootstrap stops the host outside Development and `/health` reports `row-level-security`.

### Migration notes

- API tokens (#337): while an instance of an earlier version still runs beside the new one, it answers every API token with
  401. Going back to an earlier version needs two SQL lines: [docs/ONPREM.md §4](docs/ONPREM.md#4-upgrade).
- No tagged release to upgrade from, but existing deployments built from `main` need, before upgrading:
  `Hosting__PublicBaseUrl` set to the desktop's `https://` URL on both hosts (outside Development they refuse to
  start without it — the azd, compose and Helm templates now set it), the ingress ranges in
  `Hosting__TrustedNetworks` if they are not the template defaults, `AllowedHosts` on the Api for any custom Api host
  name, and the SHA-256 of every plugin in `Plugins__AllowedSha256` (an unlisted plugin is refused). See
  [docs/CONFIG.md](docs/CONFIG.md#set-at-deploy-bootstrap).
- The `approver` realm role (E1.5) is created by the azd post-deploy hook and the Helm realm job; a local realm
  imported before it needs the role added through the Keycloak admin API, or its volume dropped.
- RBAC v2: the `workspaces.workspace_members` table is added by the Workspaces module's migration at startup.
  Existing `member` users keep their access (alias = developer + manage boards); new invitations default
  to `developer`. Existing Keycloak realms get the new roles (incl. E1.5's `approver`) from the azd post-deploy hook, the Helm realm job, `lab.ps1`, or on first assignment.
- Existing API tokens keep working — the `AddApiTokenScopesAndSalt` migration gives them scopes from their old
  role and they stay service accounts; scripts calling the unversioned Api routes should move to `/v1`.
- Invitation links minted before invitations became single-use rows stop working — send new ones.
- Audit events recorded before the hash chain stay readable but are reported as "not chained"; the chain starts
  with the next event.
- **Row-level security stage 2 is not a rolling upgrade.** The first new replica rewrites the database policies when
  it boots; a replica of the previous version still running then reads platform settings, model keys and scheduled
  work as nothing, and the audit rows it writes have no chain link (**Verify chain** reports a break there). Stop
  every old Api / Web replica before the first new one starts — a stop-then-start cut-over: compose recreates
  single containers that way already; on Helm scale the `api` / `web` Deployments to 0 before `helm upgrade`; on
  Azure Container Apps deactivate the active revisions before `azd deploy`. Steps in
  [docs/ONPREM.md](docs/ONPREM.md#upgrading-to-row-level-security-stage-2--stop-the-old-version-first) and
  [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md#a4--subsequent-deploys).
- Outside Development the hosts now refuse to start when the row-level-security bootstrap fails (the database user
  needs `CREATEROLE`). Tests or scripts that delete audit rows will make **Verify chain** report a break — that is
  the point; don't clean audit rows up.

[Unreleased]: https://github.com/hoangsnowy/AgentOS.NET/commits/main
