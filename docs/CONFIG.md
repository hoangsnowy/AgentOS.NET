# AgentOS.NET — Configuration Reference

AgentOS.NET splits configuration in two (ADR-0011 — UI-first configuration):

1. **Set at deploy** — the few keys a host needs *before anyone can sign in*: where the database is,
   how sign-in works, logging, secrets, and operator locks. These live in `appsettings*.json`,
   environment variables (`Section__Key`), user-secrets (Development) or Aspire/azd injection.
2. **Set in the desktop** — every product setting (LLM providers, agent profiles, pipeline, safety
   switches, build sandbox). Each one is a `SettingDescriptor` declared by its module, has its default
   **in code**, and is changed in **Settings** without a restart.

`appsettings.json` contains bootstrap keys only — a unit test (`BootstrapConfigTests`) fails the build if
a product section creeps back in. There is no shared seed file: code is the single source of defaults,
so the Web and Api hosts cannot drift apart.

## How a setting value is resolved

For a key read through the settings registry, first match wins:

| # | Tier | Where it comes from | Who sets it |
|---|---|---|---|
| 1 | **Lock** | `Settings:Locks:<key>` in deployment config | Operator — the UI shows it read-only with the reason |
| 2 | **Tenant** | Settings UI, stored encrypted in `config.app_config` | Tenant admin (tenant-scope keys only) |
| 3 | **Platform** | Settings UI (`@platform/` rows) | Platform admin (`platform-admin` realm role) |
| 4 | **Seed** | Any configuration source at the same key (env var, user-secrets, appsettings) | Operator — optional; e.g. `Agents__Coding__Model` |
| 5 | **Default** | The descriptor's default, in code | — |

Every write is validated by the descriptor (kind, range, choices, custom validator) and audited
(who, when, scope, before/after; secrets masked). Readers resolve per call, so a saved change applies
to the next request.

## Set at deploy (bootstrap)

| Key | Default | Notes |
|---|---|---|
| `ConnectionStrings:DefaultConnection` | — | Postgres. Absent → modules fall back to no-op repositories (stateless boot) unless `RequireDatabase` is true. Aspire injects it on the full stack. |
| `Persistence:RequireDatabase` | `true` (code); Web base `false` for the standalone run, `true` in Web Production | Fail-loud guard: refuse to boot stateless when a DB is expected. |
| `Persistence:RowLevelSecurity` | `true` | Postgres RLS on the tenant tables ([ADR-0012](adr/0012-postgres-row-level-security.md)); a connection with no tenant sees nothing. The DB user needs `CREATEROLE`. A failed bootstrap **stops the host outside Development** (Development logs an error and runs on application filters). `false` = escape hatch (application filters only; logged as a warning every boot, `/health` reports `row-level-security` Degraded). |
| `Auth:Keycloak:Authority` | empty | **Required outside Development.** Dev fallback `http://localhost:8080/realms/agentic` applies in Development only. |
| `Auth:Keycloak:Audience` | `agentic-api` | JWT audience (Api). |
| `Auth:Keycloak:ClientId` / `ClientSecret` | `agentic-web` / empty | Web OIDC client. Secret required outside Development; the dev default secret is rejected by `DevSecretGuard`. |
| `Auth:Keycloak:RequireHttpsMetadata` | `true` | Unset: true, except an `http://localhost` authority in Development. |
| `Auth:Keycloak:Admin:BaseUrl` | empty | Keycloak admin API for member lifecycle. Empty → no-op client. |
| `Auth:Keycloak:Admin:{Realm,Username,Password,ClientId}` | `agentic`/`admin`/`admin`/`admin-cli` | Master-realm password grant (the Aspire dev stack). |
| `Auth:Keycloak:Admin:ClientSecret` | empty | Set → `client_credentials` with the confidential service-account client `ClientId` in `Realm` instead of a master-realm user (on-prem/prod: `agentos-admin`, created by `configure-realm.sh` with only `manage-users`, `view-users`, `query-users`, `view-realm` — [ONPREM.md](ONPREM.md#keycloak-admin-access)). |
| `Auth:DevAutoLogin` | `true` in Development only | Fixed-user auth for the standalone Web. Hard-throws outside Development; AppHost forces it off. |
| `DataProtection:KeyVaultKeyId` | empty | Wrap the DataProtection key ring (which encrypts every tenant secret) with an Azure Key Vault key — `https://<vault>.vault.azure.net/keys/<key>`, via managed identity. |
| `DataProtection:CertificatePath` / `CertificatePassword` / `CertificateThumbprint` | empty | Wrap it with a certificate instead (on-prem / k8s secret mount, or the Windows cert store). The on-prem compose file and Helm chart wire it by default — [ONPREM.md](ONPREM.md). |
| `DataProtection:RequireKeyWrapping` | `false` | Refuse to start with an unwrapped ring outside Development. System → About shows the key ring's protection either way. |
| `Api:BaseUrl` | empty | Empty = Web runs the engine in-process. Set = Web is a thin client of the Api host. System → About probes the Api at Aspire's `services:api:*` address first (the AppHost references the Api from the Web for that card only), then this. |
| `Settings:Locks:<key>` | Production pins 4 keys (below) | Operator locks. Change with an env var, e.g. `Settings__Locks__RemoteAgent__AutoApprove=true` — a deployment decision, not a click. |
| `Hosting:PublicBaseUrl` | empty | **Required outside Development** (the host refuses to start without it). The desktop's public URL, e.g. `https://agentos.example.com` — set on **both** hosts. Every link the server hands out is built from it, never from the request's `Host` header: invitation URLs, the VS Code pairing hand-off, the hub URL a runner trusts, Board › Computers' pair command. `https://` unless the host is loopback; no query/fragment. Development without it: the request's own origin. |
| `Hosting:TrustedNetworks` | empty | CIDR ranges (`;`-separated or an array) whose `X-Forwarded-For` / `X-Forwarded-Proto` are honoured, **in addition to loopback** — your ingress / reverse proxy. Any other peer's forwarded headers are ignored (client IP and scheme stay the socket's). azd: the private ranges; compose: `TRUSTED_NETWORKS` (`172.16.0.0/12`); Helm: `forwardedHeaders.trustedNetworks`. Narrow to your ingress subnet. `ASPNETCORE_FORWARDEDHEADERS_ENABLED` can no longer widen it. |
| `Hosting:TrustedProxies` | empty | Single proxy IPs, same effect as `TrustedNetworks`. |
| `AllowedHosts` | empty → the host of `Hosting:PublicBaseUrl` | Host names the host answers to (`;`-separated, `*.domain` wildcards); anything else is a 400. Loopback names are always allowed and `/health` + `/alive` are exempt (probes send the pod IP). Unset or `*` = derived from the public base URL; no filter in Development without one. Set it on the **Api** to its own names (the templates do). |
| `Logging:*` | ASP.NET defaults | |
| `OTEL_EXPORTER_OTLP_ENDPOINT` / `APPLICATIONINSIGHTS_CONNECTION_STRING` | — | Enable OTLP / App Insights export. Set `OTEL_SERVICE_NAME` (`api` / `web`) too — dashboards and alerts group by it. See [OPERATIONS.md](OPERATIONS.md). |
| `Email:*` | `SmtpHost` empty → logs instead of sending | `SmtpHost`, `SmtpPort` (1025), `From`, `FromName`, `User`, `Password`, `UseStartTls`. Validated at startup. Aspire injects MailHog in dev. |
| `Mcp:Servers[]`, `Mcp:CallTimeoutSeconds` | empty / 60 | Upstream MCP servers. Validated at startup. Moves to a per-tenant registry in Phase 4. |
| `Plugins:Path` | `plugins` | Folder scanned for `IAgentOsPlugin` assemblies. |
| `Plugins:AllowedSha256` | empty (nothing loads) | SHA-256 (hex, optional `sha256:` prefix; `;`-separated or an array) of every plugin assembly the host may load. Any other `*.dll` in `Plugins:Path` is **refused before any of its code is loaded**: a startup warning names the file and its hash, and **Plugins** in the desktop lists it as *Refused* with that hash. Deploy-time on purpose — loading code into the host is an operator decision, never a tenant setting. `scripts/build-plugins.ps1` prints the sample's hash. |

**Secrets** (`Llm:Claude:ApiKey`, `Llm:AzureOpenAi:ApiKey`, …) can be seeded at deploy
(`azd env set Llm__Claude__ApiKey …`, user-secrets) *or* entered in Settings → LLM providers, where a
tenant key wins over the platform seed. Never commit them.

**Azure OpenAI endpoint.** If you set it in Settings (tenant or platform admin), it must be an Azure OpenAI
resource host: `https://<resource>.openai.azure.com`, `.cognitiveservices.azure.com` or `.services.ai.azure.com`
(or the US Gov / China equivalents), on the default port. The server calls it through `SsrfGuard`. Any other host,
such as a Private Link name, an APIM gateway or a custom domain, can only be configured by the operator in bootstrap
configuration (`Llm__AzureOpenAi__Endpoint`, user-secrets or Key Vault), which is trusted as-is. An endpoint set in
Settings also needs an Azure OpenAI key set in Settings: the platform's seeded key is only ever sent to the platform's
own endpoint, so without a key of its own the workspace's Azure calls are refused (Azure OpenAI and MAF alike).

### Production locks (`appsettings.Production.json`, Api + Web)

| Locked key | Value | Why |
|---|---|---|
| `RemoteAgent:AutoApprove` | `false` | Remote execution on a paired machine always needs a human approval. |
| `Tools:EnforceByDefault` | `true` | Tool policy fails closed: a tool runs only if the tenant allowlists it. |
| `Llm:OfflineFallback` | `false` | A missing key fails loudly instead of serving canned output. |
| `Integration:BuildVerifier:Sandbox` | `Container` | Generated code never builds in the host process. |

## Set in the desktop (Settings)

Defaults below are the code defaults (tier 5). **Scope**: *Tenant* = each tenant admin sets their own;
*Platform* = one value for every tenant, platform admin only.

### Settings → LLM providers

| Key | Default | Scope | Notes |
|---|---|---|---|
| `Llm:Provider` | `Claude` | Tenant | Used by any agent whose profile names no provider. `Anthropic` is an alias of `Claude`. |
| `Llm:ForceProvider` | empty | Tenant | Route every agent to one provider. |
| `Tools:MaxOutputTokens` | `4000` (500–50000) | Tenant | Budget for one tool result sent back to the model (≈ chars / 4), on the **Routing** page. See *Tool-output shaping* below. |
| `Llm:OfflineFallback` | **`true` in Development, else `false`** | Platform | Keyless provider → canned, schema-valid output, labelled Offline everywhere (runs, Workflow chip, PR refusal). Lets a fresh checkout run with no secrets. Locked off in Production. Never applies to Board agent runs (New idea, Coding, Reviewer, Testing, the Autopilot lead, Retrospective): those act on a real project, so they fail with the real reason (e.g. a plan limit) instead of getting canned text. |
| `Llm:Claude:ApiKey` / `ApiKeys` | empty | Tenant | Secret, write-only in the UI. Pool = round-robin with 429 failover. |
| `Llm:AzureOpenAi:Endpoint` / `ApiKey` / `ApiKeys` | empty | Tenant | Endpoint must be absolute `https://`. |
| `Llm:AzureOpenAi:Model` | `gpt-4.1` | Tenant | Default deployment. |
| `Llm:AzureOpenAi:PricingModel` | empty | Tenant | Canonical price-table id for an aliased deployment (`gpt41-prod` → `gpt-4.1`). |
| `Llm:OpenAi:ApiKey` / `Llm:OpenAi:Model` | empty / `gpt-5.4` | Tenant | Bring-your-own-key **OpenAI** (`https://api.openai.com/v1`, fixed). Provider name `OpenAI` — **no longer an alias of `AzureOpenAI`** (use `Azure`/`AzureOpenAI` for Azure). |
| `Llm:Gemini:ApiKey` / `Llm:Gemini:Model` | empty / `gemini-3.8-flash` | Tenant | **Google Gemini** via its OpenAI-compatible endpoint (fixed). Provider `Gemini` (alias `Google`). |
| `Llm:Xai:ApiKey` / `Llm:Xai:Model` | empty / `grok-4.7` | Tenant | **xAI Grok** (`https://api.x.ai/v1`, fixed). Provider `xAI` (alias `Grok`). Grok bills the whole request at the long-context rate above 200k prompt tokens; the price table models it. |
| `Llm:OpenAiCompatible:Endpoint` | empty | Platform | Any `/v1/chat/completions` server — vLLM, Ollama (`http://host:11434/v1`), LM Studio, Azure AI Foundry, a gateway. Platform-only because the server calls it (no tenant-set SSRF). Provider name `OpenAICompatible` (aliases `Ollama`, `vLLM`, `Local`). |
| `Llm:OpenAiCompatible:ApiKey` | empty | Platform | Secret; leave empty for keyless servers. |
| `Llm:OpenAiCompatible:Model` | `llama3.1` | Platform | Served when an agent profile names a vendor model (Claude/GPT) the server doesn't host; any other model id in a profile is sent as-is. |
| `Llm:OpenAiCompatible:InputPricePerMTok` / `OutputPricePerMTok` | `0` / `0` | Platform | Your own $/1M rates — metrics and the budget use them (0 on your own hardware), never the unknown-model ceiling. |

Code-only (no UI yet; seed via env if you must): `Llm:Claude:Endpoint` (`https://api.anthropic.com`),
`Llm:Claude:ApiVersion` (`2023-06-01`), `Llm:*:TimeoutSeconds` (60), `Llm:Fallbacks`
(inter-provider failover map). Resilience today is key-pool cooldown + failover; `Llm:*:MaxRetries`
exists on the options type but is not honoured yet.

**Tool-output shaping** — a tool result headed back to the **model** (the LLM tool loop: `AIToolFunction` builds a
model-facing `DefaultToolGateway`) is shaped there; data consumers such as a workflow Tool node (whose result feeds
`${…}`, ExtractJson, Transform) always get the full output (`ToolGatewayResult.Output`; the shaped text is
`ModelOutput`). A result within `Tools:MaxOutputTokens` × 4 chars is passed through **unchanged**. A larger one:
build/test logs (MSBuild, `dotnet build`/`test`, VSTest, xUnit / Microsoft.Testing.Platform — recognised by lines
only a build/test tool prints, not by a keyword anywhere; LF, CRLF or mixed line endings) keep their
`error`/`warning` lines (`error CS…`, analyzer ids), failed-test blocks with their first 5 stack frames, summary lines
and a short head/tail window; restore/progress noise is dropped and repeated lines collapse to one with a `(×N)`
count. JSON results (objects or arrays, at any depth — `build_verifier`'s `output`, MCP `content[].text`) are shaped
in place and stay valid JSON: long string values get the log pass and a share of the budget, over-long arrays keep
their first elements plus a `"[… N more items omitted …]"` marker element. Whatever is still over the budget is cut
as text, head + tail around an explicit `[… N lines omitted …]` marker (never inside a surrogate pair) — so errors
are kept by the log pass, but this final cut may still drop some (it says so), and JSON that could not be fitted
structurally (e.g. an object with thousands of keys) is then no longer valid JSON. A shaping failure never fails the
call: it falls back to that plain cut. The evidence log (`tools.tool_invocations`) still stores the **full** output
plus `OutputChars`, `ShapedOutputChars` (= `OutputChars` when nothing was shaped) and the `MaxOutputTokens` budget
used (null for non-model callers), and the `AgentOs.Tools` meter counts the difference as
`agentos.tools.output.saved_chars` (tag `kind` = `builtin` | `mcp` | `remote`; ≈ chars / 4 tokens — an estimate,
not billed usage).

### Settings → Agent profiles

One agent registry (`AgentRoles`): every agent AgentOS.NET runs has one stable **role key**, used for its
profile (`Agents:<Key>:Provider` / `Model` / `Temperature` / `MaxTokens`, tenant scope), its prompt in
**Settings → Prompts** (`prompt/<Key>/system`), the `AgentRole` of its LLM calls (what **Insights → By agent**
groups and names by) and the label of its stored runs. The page shows two tables — the **Board agents** and the
legacy 5-agent **Workflow pipeline** — so a change to one never silently touches the other. Every profile is read
per call (no restart). The model field lists priced models for the chosen provider (plus *Custom…* for deployment
aliases); `Temperature` is hidden for models that reject sampling params; `MaxTokens` ≤ 128 000.

| Shown as | Key | Provider | Model | Temp | Max output |
|---|---|---|---|---|---|
| Discovery (New idea: requirement + ticket split) | `Discovery` | Anthropic | *Computer's default* | 0.2 | 4000 |
| Coding (tickets) | `IssueWork` | Anthropic | *Computer's default* | 0.2 | 32768 |
| Reviewer | `Reviewer` | RemoteAgent | *Computer's default* | 0 | 32768 |
| Testing (tickets) | `Acceptance` | RemoteAgent | *Computer's default* | 0 | 32768 |
| Designer (the Design gate) | `Designer` | RemoteAgent | *Computer's default* | 0 | 8192 |
| Autopilot lead | `AutopilotOrchestrator` | RemoteAgent | *Computer's default* | 0 | 4096 |
| Retrospective | `Retrospective` | RemoteAgent | *Computer's default* | 0 | 4096 |
| Orchestrator (Workflow pipeline) | `Orchestrator` | Anthropic | `claude-haiku-4-5` | 0.3 | 2000 |
| Requirement (Workflow pipeline) | `Requirement` | Anthropic | `claude-sonnet-4-6` | 0.1 | 2000 |
| Coding (Workflow pipeline) | `Coding` | AzureOpenAI | `gpt-4.1` | 0.2 | 4000 |
| Testing (Workflow pipeline) | `Testing` | AzureOpenAI | `gpt-4o-mini` | 0.2 | 3000 |
| QA (Workflow pipeline) | `Qa` | Anthropic | `claude-haiku-4-5` | 0.1 | 1500 |

- **Computer's default (Board agents).** A Board agent chooses **no model** unless someone picks one. On a member's
  paired computer (`RemoteAgent`) the request carries no model and the runner passes no flag, so the CLI runs its
  own default — the member's choice, usually newer than any id AgentOS.NET would pin. On our servers the LLM gateway
  fills in the provider's configured model (`Llm:Claude:Model`, the Azure default deployment, the vendor's / the
  OpenAI-compatible server's model from **Settings → Model keys**) before the request is validated. A model picked
  in the profile is always passed: `claude --model <id>`, `codex -m <id>` (only when that CLI can serve it). The
  Workflow-pipeline agents always name a model. Reviewer and Testing (tickets) need a checkout, so keep them on a
  paired computer unless the chosen provider can reach one.
- **Budget gate.** Every Board agent passes the tenant's enforced monthly cap before its call, decided from the
  *effective* provider (after `Llm:ForceProvider`); only a call that really runs on a member's computer (0 server
  tokens) is exempt.
- **Discovery** covers both calls of New idea: the requirement step uses the Discovery profile (and is filed under
  Discovery in Insights) with the Requirement agent's prompt and spec contract; the ticket split uses the Discovery
  prompt. It replaces the former `Decomposer` keys, which **keep working**: while a Discovery field has no stored
  value, the tenant's (then the platform's, then the appsettings) `Agents:Decomposer:<Field>` applies, and the
  Decomposer prompt override applies while no Discovery override is saved. Agent profiles marks the row *Saved as
  "Decomposer" — still applies*; saving a field stores it under Discovery, and **Reset** (profile or prompt) clears
  the tenant's Decomposer values too.
- **Prompts.** Board prompts are templates: `{owner}`, `{repo}`, `{branch}`, `{defaultBranch}` (Reviewer, Testing
  (tickets)) and `{issue}`, `{branchStep}`, `{commitType}`… (Coding (tickets), which has one prompt for a member's
  computer and one — `IssueWork.Server` — for the server runner) are filled on every run. The untrusted-text rule is
  appended by code and cannot be overridden; workspace rules follow it.
- **Practices.** Coding, Reviewer, Testing (tickets) and the Autopilot lead read the project's practices (Board →
  Knowledge) before they work.

`Pipeline:MaxIterations` (QA-loop cap when a story sets no `NMax`) — default 3, range 1–10.
`Agents:AnswerTimeoutMinutes` (*Answer time limit* in Agent profiles) — how long one specialist answer (a spec, a
Workflow code step, a review, an Autopilot decision, a ticket split, a retrospective) may take on a member's computer
before it is stopped — default 15, range 1–60, read per call. It was a hard-coded 5 minutes until a thinking model's
Workflow Coding answers ran past it and were killed (lab, 2026-11-04). Board runs (Coding, Review, Testing) keep their
own `Autopilot:*RunMinutes` limits.
An unpriced model is charged at the fail-closed $15/$75 per 1M rate until added to `CostCalculator`.

### Settings → Autopilot

How Autopilot runs a project once a person turns it on in **Board › Autopilot**. Tenant scope (admins); read on every
pass / call, so a change applies within a minute, no restart. The Board's Autopilot tab shows the live values.

| Key | Default | Range | Notes |
|---|---|---|---|
| `Autopilot:DecidedBy` | `Orchestrator agent` | `Orchestrator agent` / `Rules` | Who picks the next moves. The agent works within the rules; `Rules` = the fixed rules alone (saves the member's plan). |
| `Autopilot:TicketEngine` | `MAF workflow` | `MAF workflow` / `Step by step` | How each started ticket runs: one Microsoft Agent Framework graph per ticket, or Autopilot driving each step every minute. |
| `Autopilot:MaxParallel` | `2` | 1–6 | Tasks running at once on a board (coding, fixing, reviewing, testing). |
| `Autopilot:MaxParallelTests` | `1` | 1–3 | Acceptance runs at once **per member's computer** (each brings the app up on its fixed ports). |
| `Autopilot:MaxFixRounds` | `3` | 0–10 | Times a change goes back to the Coding agent (red checks, conflicts, review / acceptance findings) before a person is asked. Counted **per task in total** from the persisted `FixRounds` — the same count in both engines and across restarts. |
| `Autopilot:MaxAgentRetries` | `2` | 0–5 | Extra guided retries the Orchestrator agent may give a stuck task after the fix rounds are used up. |
| `Autopilot:ChecksTimeoutMinutes` | `60` | 5–240 | How long a ticket's MAF workflow waits for a pull request's checks before handing it back to the step-by-step passes. |
| `Autopilot:ChecksPollSeconds` | `60` | 15–600 | How often it looks at them. |
| `Autopilot:CodingRunMinutes` | `60` | 10–240 | The longest one Coding (tickets) run may take on a computer — clone, change, build, test, push (was a fixed 20 minutes). |
| `Autopilot:ReviewRunMinutes` | `30` | 5–120 | The longest one Reviewer run may take (was a fixed 20). The Designer (Design gate) runs under the same limit. |
| `Autopilot:TestingRunMinutes` | `45` | 10–180 | The longest one Testing (tickets) run may take (was a fixed 30). |
| `Autopilot:TestWhileTrying` | *(empty)* | project names or ids, comma-separated | *Try the app* panel. Projects whose acceptance testing keeps running while someone tries the app — only safe when the app keeps its data separately for each copy (e.g. a database volume per checkout). Empty = every project holds testing while a preview runs, as before. |
| `Preview:IdleMinutes` | `120` | 10–1440 | *Try the app* panel. A preview nobody has had open (no connection to its port) for this long is stopped by the computer. Sent with each start; a preview keeps its value across a runner restart. |
| `Autopilot:RecoverMissingReply` | `true` | on / off | *Ask again for a missing reply* — a Coding, Reviewer or Testing run that ends without its JSON reply is asked once for it instead of discarded (below). |
| `Autopilot:TicketDiscussionComments` | `20` | 0–50 | *The ticket's discussion* panel. How many of a ticket's newest comments written by people the Coding, Reviewer, Testing and Designer agents read with its description (below). `0` = the description only. |
| `Autopilot:ResumeOnTicketAnswer` | `true` | on / off | *The ticket's discussion* panel. A task waiting for a person (Blocked) resumes when a maintainer answers on its ticket (below). |
| `TicketFiles:MaxFileMegabytes` | `10` | 1–100 | *Files for the AI* — the largest single file a person can attach to a ticket ([ADR-0015](adr/0015-ticket-files.md)). |
| `TicketFiles:MaxTotalMegabytes` | `50` | 1–500 | All files of one ticket together. They are copied to the computer for every run of the ticket. |
| `TicketFiles:MaxFiles` | `500` | 1–2000 | Files per ticket (an uploaded folder counts each file in it). |

The three `TicketFiles:*` limits are declared by the Sessions module (`TicketFileSettings`) and shown in their own
*Files for the AI* panel on this page; they are read on every upload (desktop and `PUT /workspaces/{boardId}/tickets/{n}/files/{path}`),
so lowering one never deletes stored files — a run still carries at most 512 MB, whatever the limits say.

Checks are GitHub check runs **and commit statuses** on the change's latest commit, so any tool that reports either way counts
(a CI server, or a script on your own computer when GitHub Actions is off — see [LAB.md](LAB.md)). With nothing reported,
Autopilot waits.

Fixed rules (not settings): *Build and merge* merges a change only when its checks are green and its ticket flow's
gates passed — by default the Reviewer agent approved it and the Testing agent passed it, which needs the member's
computer connected. When that computer's
Claude / Codex **plan hits its limit** (e.g. `You've hit your session limit · resets 11:50pm (Asia/Ho_Chi_Minh)`), the
RemoteAgent provider raises a typed `PlanLimitException` and records the member's wait (`IPlanLimits`); Autopilot
then starts nothing, retries nothing and spends no fix round until the reset (+1 minute; 30 minutes when the CLI gives
no time), logs one line in the Autopilot activity, shows it on Board › Autopilot and Board › Computers, and picks the
cut-short work up again afterwards. The wait is in memory: after a restart the next run meets the limit again (an
immediate answer) and the wait is back.

**The ticket's discussion** (`Autopilot:TicketDiscussionComments`, 20 by default). Product owners decide in a ticket's
comments as often as in its body (VNChess: "default theme is Tối" on #122, a scope change on #108). Every Board agent run
reads the ticket's current body **and** its newest comments in one GitHub GraphQL call (`comments(last: 3×N)`, at most
100, so AgentOS.NET's own comments can't crowd people out) and keeps the newest *N* written by people:
AgentOS.NET's own comments (recognised by their `<sub>Run/Asked/Posted/Closed by the AgentOS.NET …` signature line or
`### ✅/🔁/❌/👀/❓ AgentOS.NET review/acceptance/design check/needs you` heading — never by author, since they are posted
with the board's token) and `[bot]`/app authors are left out; an Orchestrator question stays only when a person
answered it, as context for the answer. Comments by the repository's `OWNER`, `MEMBER` or `COLLABORATOR`
(`authorAssociation`) are **maintainer decisions**: the prompt tells the agent they are part of the ticket, to follow
them like acceptance criteria, and that the newest one wins over the body where they conflict — the Reviewer and
Testing agents judge against body + maintainer comments. Anyone else's comment is **discussion** (context only).
Each comment is fenced on its own as `<untrusted kind="ticket-discussion">` with its author and authority stated
outside the fence; each is clipped at 3,000 characters and all of them at ≈12,000 (oldest discussion dropped first,
then oldest decisions). The task's feed says what was read (`… 3 comment(s) … (2 by maintainers …; ≈840 tokens)`, an
estimate) or why comments couldn't be read. The Thorough engine's story and the
Orchestrator agent's epics get the maintainer decisions only. ([threat model](security/threat-model.md))

**A maintainer's answer resumes a blocked task** (`Autopilot:ResumeOnTicketAnswer`, on by default). When Autopilot
uses up a task's automatic fix rounds (`… after 3 automatic fixes — needs a person.`) the task is *Blocked*, and Board ›
Tasks shows *The AI needs your decision* with **Tell the AI what to do** (it opens the task's *Ask for changes* box)
instead of a generic "Try again". A product owner usually answers on the ticket instead, so on every pass, for each
Blocked task of a board in *Build* / *Build and merge* whose ticket is open, that isn't running, has a pull request to
continue and fits a free task slot, Autopilot reads the ticket's newest comments (one GraphQL call per such task — no
other ticket is read). A comment counts as an **answer** when it is a maintainer's (`OWNER` / `MEMBER` / `COLLABORATOR`;
AgentOS.NET's own signed comments and bots never — the same rules as above) and was written after the task became
Blocked (`sessions.sessions.BlockedAtUtc`, stamped by the status roll-up on the transition; a task already blocked when
that column appeared counts answers only from the first pass that sees it) and after the last answer acted on (`TicketAnswerAtUtc`). The task is then sent
back to the Coding agent exactly as *Ask for changes* does — same branch and pull request (a new branch when a person closed that pull request), one more fix round counted,
no new automatic rounds granted — with *"The project's maintainer answered on the ticket: …"* (the comments newest last,
≈8k characters at most, fenced as untrusted text like any requested change), and the Autopilot activity says so. The
answer's time is stored **before** the run starts, so each answer resumes a task at most once, across restarts. Nothing
is posted to GitHub — except when the answer replies to a question the Orchestrator agent asked: while that agent
decides, it acts on such a reply itself (it may close the ticket instead); with the fixed rules the reply resumes the task
and gets the same signed acknowledgement the agent posts, so it is never read as a fresh answer again.

**The Orchestrator agent asks when only a person can help.** A finding sometimes needs something no agent can supply: a
decision, data, an account. The agent then doesn't send the task back to the Coding agent, it asks. The task becomes *Blocked*
with the question, no fix round is used, Board › Tasks shows *The AI has a question for you* with the question and **Answer**,
and the ticket gets the same question as a comment. (A ticket that a MAF workflow runs spends its automatic fix rounds first;
the agent decides about it once they are used up, or when the task goes on step by step after a restart.) Until there is an
answer the agent isn't offered that task again.

An answer on the ticket counts from the same people as any decision there (the repository's owner, members and collaborators,
or the tracker project's administrators and members) and is read from wherever the board keeps its tickets (GitHub, Jira, Azure
DevOps); what anybody else writes under the question changes nothing. Where a tracker's roles can't be read, no comment counts
and the Autopilot activity says so. The agent then has the task tried again with the answer, or closes the ticket when the answer
says so; the Coding agent gets the answer in the person's own words, the question and what was found. An answer on Board › Tasks
goes straight to the Coding agent, and the ticket gets a line that says it was answered there (not the answer: a ticket may be
public). When the answer's run is cut short (a plan limit, a computer that went away, a restart), it starts again with the same
answer once it can. A task somebody stopped is theirs: neither the agent nor the rules start it again.

What the maintainers wrote on the ticket is shown to the agent with the findings, and it is asked again when they write more,
so it doesn't ask what is settled. It is asked only when there is something to choose: with every work slot taken and only new
tickets, reviews or tests waiting, Autopilot doesn't spend the member's plan. When the same step was started three times and
nothing came of it, Autopilot says so and waits until something changes on the board.

**A run that ends without its reply** (`Autopilot:RecoverMissingReply`, on by default). A Board agent run on a member's
computer sometimes ends without the JSON its prompt asks for — the CLI ran out of turns or context after doing real
work (VNChess #102 lost a 20-minute migration that way). Instead of failing the run, the agent asks **once**, with its
own 2-minute deadline, for the reply: the Coding agent for its summary (`branch`, `pushed`, `summary`, `description`),
the Reviewer and Testing agents for their verdict. The runner keeps the folder of a scoped run whose reply holds no
JSON (or that stopped at its turn / context limit) for 15 minutes, and the follow-up works in it — for Claude Code it
resumes the same session (`claude -p --resume <session id>`) unless the context was full; otherwise the follow-up is
a fresh short prompt with the scrubbed tail (1,500 characters, credentials masked) of what the run said, asking it
to inspect the checkout (`git branch --show-current`, `git status -sb`, `git log`). If the Coding run's commits never
reached origin, the follow-up pushes that one branch (`git push -u origin <branch>`, never forced, never another
branch; work the stopped run never committed goes in first as one `wip:` commit, gitignored secrets excluded,
so the next round continues from it — VNChess #144 lost a finished fix at the time limit) — the kept folder is
deleted afterwards, and VNChess #124 lost two finished fix runs
because the follow-up was told not to push. If the follow-up gives no summary either (it timed out, or still no JSON)
but the run was a revision whose pull-request branch head moved since it started, the pushed work carries on to the
checks, review and acceptance with the summary *"The run pushed its work but sent no summary"* and the pull request's
own description kept (VNChess #124 was blocked with its work pushed and CI green). The follow-up never carries the
ticket, its files or the original instructions again. Only a run on a member's computer is asked (a server-side
provider's run has no folder or session left to look at); a Testing run's screenshot target (Design gate) carries
over, so the screenshots the run already saved in the kept folder are sent back with the recovered verdict.

What a recovered reply may decide is limited by what the model answering can know:

- **Approve / pass only from the run's own session.** A Reviewer approval or a Testing pass counts only when the
  follow-up really resumed the run's Claude Code session (the runner reports `Resumed`). A fresh conversation — the
  context was full, the CLI was Codex, the 15 minutes had passed, another computer took it — may report changes /
  a failure, never vouch for the work: its approval or pass is set aside and the step stays *not run*.
- **A recovered pass checks every criterion.** It names at least one criterion, each with evidence, none
  `not-checked`; otherwise the step stays *not run* (never a pass).
- **A recovered Coding summary is checked against the remote.** Its branch must be there
  (`IPrCreationService.BranchExistsAsync`); for a revision of an existing pull request — whose branch is always
  there — the branch head must have moved since before the run (`GetBranchHeadAsync`). Otherwise the run fails with
  *"The work was done but not pushed — …"*, so the Orchestrator agent's retry tells the next run to push. When the
  remote can't tell — **on Azure DevOps it never can** (no branch or head lookup there yet) — the agent's word stands
  only if the follow-up resumed the run's own session; from a fresh conversation the summary is rejected.

The follow-up is metered like any call (the agent's run, tagged `reply-recovery`), each attempt shows in the task's
live feed, and Insights › Delivery counts them (*Replies asked again*). On the computer, a follow-up runs in its own
lane (one at a time) so its 2 minutes aren't spent queued behind long coding runs; a kept folder that is never asked
for is deleted within a minute of its 15 minutes, every kept folder is deleted when the runner stops, and the next
start deletes those a crashed runner left. `REMOTE_AGENT_KEEP_RUNS` (keep every run folder, for debugging) turns
keeping-for-a-follow-up off: a follow-up then starts in a fresh folder. `REMOTE_AGENT_KEEP_CONTAINERS=1` keeps the
containers, networks and volumes a run's Aspire AppHost created (by default the runner removes them when the run ends —
named volumes only when they were created during the run); `REMOTE_AGENT_KEEP_VOLUMES=1` keeps just the volumes
([ADR-0018](adr/0018-runs-leave-nothing-behind.md)). A scoped run may reach only this computer over the network
(localhost) plus its own tooling — git to GitHub / GitLab / Bitbucket / Azure DevOps or the cloned repository's own
remotes, gh, the package managers. A self-hosted git server is added on the runner's computer with
`REMOTE_AGENT_GIT_HOSTS=git.corp.local,gitea.lan` (an environment variable of the runner, like the others here — not a
product setting); project skills may not pre-approve tools (`allowed-tools` / `hooks` frontmatter)
([ADR-0019](adr/0019-skills-cannot-widen-a-runs-permissions.md)).

### Settings → Autopilot → Approvals (E1.5)

Approval policies: which steps a person must approve before AgentOS.NET takes them, per tenant and per project. Declared by
the Integration module (`ApprovalSettings`), shown in their own *Approvals* panel on Settings › Autopilot, read on every
pass / call. Approvers are people with the **Approver** or **Admin** role (Settings › Users; the `approver` realm role —
under RBAC v2 an approver reads everything but does not run agents; see
[Roles and permissions](#roles-and-permissions-rbac-v2)). They decide on **Board › Tasks › Approvals** — *Approve*, or *Reject* with a reason — and
every decision is stored with who and when (`sessions.approvals`) and audited (`approval.decided`).

| Key | Default | Values | What it holds |
|---|---|---|---|
| `Approvals:Plan` | `false` | on / off | Autopilot creates the task for a ticket, but the Coding agent starts only once the **plan** is approved. A person who clicks *Run* on the Board already decided. |
| `Approvals:PullRequest` | `false` | on / off | The Coding agent's pushed branch becomes a **pull request** only once approved — the approver reads the branch comparison. Every Board task (Autopilot or a person's click). The Thorough engine can't hold its change for this, so it stops with that reason. |
| `Approvals:Diff` | `false` | on / off | After the pull request is open (and its checks are green), nothing reviews, tests or merges the **change** until it is approved. |
| `Approvals:Merge` | `false` | on / off | *Build and merge* merges only once the **merge** is approved — asked when checks, review and testing passed. |
| `Approvals:DraftPullRequests` | `false` | on / off | Pull requests open as **drafts**; Autopilot marks a draft ready for review only right before a merge it may make. |
| `Approvals:Projects` | *(empty)* | lines `project: gates` | Per-project policy replacing the four switches and drafts for that project: `web-shop: plan, pr, diff, merge, draft`, `docs: none`. The project is a name (any case) or its id; `#` starts a comment. Refused on save when a line doesn't parse. |

Rules (not settings), all **fail closed** — an approval is never assumed:

- A step that needs an approval asks once (one request per task, gate and change) and then waits. *Diff*, *Pull request*
  and *Merge* approvals stand for the change they were given on: a fix round (red checks, review or acceptance findings)
  needs a new one. *Plan* is asked once per task.
- **Nobody can approve** (the tenant has no enabled user with the approver or admin role, read through the Keycloak admin
  API, cached a minute): the step stops — the task is blocked with that reason — instead of waiting forever or going
  ahead. Without a Keycloak admin API (standalone Development) the count is unknown: the step still asks and waits.
- **Rejected:** the task stops with the approver's reason (its open changes read *Blocked*); the Orchestrator agent never
  retries around a rejected or held plan. A person decides what next (*Try again*, *Ask for changes*, *Close*).
- The per-ticket MAF workflow holds at the same gates (Review / Test / Design wait for *Diff*, Merge for *Merge*), hands
  the task back while it waits, and the step-by-step passes continue once it is approved.
- The Workflow app's *Human* node is unchanged: it pauses for the operator and fails closed with no operator attached
  (E0.4, `GraphExecutor.RunHumanAsync`).

**Repository safety** (always on, GitHub): AgentOS.NET never opens a pull request from — or merges one whose branch is —
the repository's default branch (a pushed default branch fails the change with that reason; the runner also refuses
`git push origin main|master|HEAD`). Before **every** merge it reads the base branch's protection through the API —
classic branch protection *and* active rulesets (`GET /rules/branches/{branch}`) — plus the reviews, the head commit's
checks and statuses, the changed files and `CODEOWNERS` (`.github/`, root, `docs/`), and refuses a merge the protection
would refuse: too few approving reviews (the author's own never counts), a review requesting changes, a changed file
without a code owner's approval (a team counts when an approving reviewer is an active member — needs `read:org`), a
required check that hasn't passed, or GitHub reporting the merge `blocked` — also when the token's owner could bypass the
protection. Protection the token can't read (no admin rights) counts as "protected, details unknown": GitHub's verdict
and `CODEOWNERS` still apply. A refused merge is logged in the Autopilot activity with every reason and tried again on
the next pass.

### Workflow › Ticket flow

The steps each ticket runs ([ADR-0014](adr/0014-ticket-flow-is-data.md)) are **data, not a setting key**: versioned
rows in `workspaces.ticket_flows` (per tenant; `BoardId` = a project's own flow, which wins over the tenant's), edited
by admins in Workflow › Ticket flow (members read-only) and read when a ticket starts. Nothing in `appsettings.json`.

| Step | Agent role | Can be off / filtered | On fail |
|---|---|---|---|
| Code | `IssueWork` — Coding (tickets) | no | handed back to Autopilot |
| Checks | — (CI + merge state) | no | back to Code (fix round) |
| Review | `Reviewer` | yes — *skip tickets labelled* / *only tickets labelled* | back to Code (fix round) |
| Test | `Acceptance` — Testing (tickets) | yes — same filters | back to Code (fix round) |
| Design | `Designer` | yes — **off by default**; once on, *only tickets labelled* `area:ui` | back to Code (fix round); needs-person waits for the owner |
| Merge | — (source control) | no | handed back to Autopilot |

**Design gate** ([ADR-0016](adr/0016-design-gate.md)) — no setting keys either. With Design on for a ticket, its Testing
run also takes Playwright screenshots (390 / 1280 px, light / dark) that the runner sends back to the tenant's file store
under `design:{board}:{issue}:{fix round}` (one folder per repo of the task) — fixed caps: 16 files, 5 MB each, 40 MB a
run, png / jpg / webp only, and at most 8 runs' worth (320 MB) in flight on the server at once. The Designer agent's
verdict and the owner's *Approve design* / *Ask for changes* are rows in `sessions.design_reviews` (RLS), written by
separate narrow updates so neither can erase the other. A decision on a review without screenshots is refused (the panel
shows *Waiting for screenshots* instead of the buttons), an approval counts only with screenshots behind it, and a test
run that sends new screenshots clears an earlier approval (audited as `design.approval_cleared`; decisions as
`design.decided`). On a server provider the screenshots go as images within fixed
limits (≤ 16, ≤ 3.75 MB and ≤ 8000 px each, ≤ 32 MB together — from Anthropic's vision docs); an image over them is left
out and the prompt says why. The Designer reads `.claude/skills/*design*/SKILL.md` from the repo's default branch.
Autopilot merges the ticket only after a pass or an owner approval; changes count on the task's fix rounds; a check
that couldn't run is re-run automatically up to 2 times once a computer is connected (*Check again* runs it by hand).

Refused on save **and** at run time (the run then uses the built-in flow and the Autopilot activity says why): a flow
that doesn't start at Code / end at Merge, turns Checks off or limits it, lets any ticket reach Merge with neither
Review nor Test (every combination of the filter labels is checked), runs Design for a ticket that doesn't run Test,
loops other than *fail → Code*, leaves a step
unreachable, puts steps out of order, or names an agent that can't run the step. Fix rounds stay
`Autopilot:MaxFixRounds` on the task's persisted count. Every change is audited (`ticketflow.changed`) and can be
reverted; a task records the version it started with (`sessions.sessions.TicketFlowVersion`) and keeps it.

### Settings → Platform (platform admins)

**Run limits (per tenant)** — `Pipeline:Limits:MaxConcurrentRuns` (default `4`) and `Pipeline:Limits:RunsPerMinute`
(default `30`): admission for every Pipeline, Workflow and Quick run, so one tenant's burst or parallel load can't
starve the others. Separate from the monthly budget cap, which still applies.

**Request limits (per server)** — HTTP requests per minute, counted separately by the Web and the Api (in memory, per
replica). Over a limit the host answers `429 Too Many Requests` with `Retry-After`, and the metric
`agentos.http.rate_limited` counts it. Health / liveness, `/version`, static files and a desktop's live circuit
(SignalR transport on an open connection, plus Blazor's `/_blazor/initializers` and `/_blazor/disconnect`
housekeeping) never count; the page document and opening a circuit (`/_blazor/negotiate`) do — two per desktop load. A change applies
on the next request (the limit is part of the bucket key), at the latest 30 s later on another host. In
**Development** the built-in defaults are 10× higher (6000 / 2400 / 1200): the standalone desktop signs every browser in
as one fixed dev user, so production-sized per-user buckets would throttle a UI E2E run.

| Key | Default | Range | Notes |
|---|---|---|---|
| `Security:RateLimit:TenantRequestsPerMinute` | `600` | 10 – 1 000 000 | One workspace, all its users together. |
| `Security:RateLimit:UserRequestsPerMinute` | `240` | 10 – 1 000 000 | One signed-in person or API token. |
| `Security:RateLimit:AnonymousRequestsPerMinute` | `120` | 5 – 1 000 000 | One client IP that isn't signed in (sign-in, sign-up, invitation pages). |


| Key | Default | Notes |
|---|---|---|
| `RemoteAgent:AutoApprove` | `false` (Production locked) | Unattended remote execution. |
| `Tenants:ApiTokens:MaxLifetimeDays` | `366` (platform, 1–1825) | Longest expiry a new personal token or service-account token may get (Settings → Platform → Safety). Existing tokens keep their expiry. See [API.md](API.md#api-tokens). |
| `Tenants:OpenSignup` | `true` in Development, else `false` | Lets anyone create a new workspace (and become its admin) from `/signup` / `POST /tenants/register`. Invitations always work. Pin it with `Settings:Locks:Tenants:OpenSignup`. |
| `Tools:EnforceByDefault` | `true` in Production, else `false` | Fail-closed tool policy. |
| `Workspaces:AllowedHosts` | empty | Self-hosted GitHub Enterprise / Azure DevOps Server hosts, comma-separated (atop `SsrfGuard`; public provider hosts always allowed). |
| `Integration:BuildVerifier:Enabled` | `false` in Production | Lets agents compile generated code. |
| `Integration:BuildVerifier:Sandbox` | `InProcess` (Dev) | `Container` = ephemeral no-network `docker run`. Locked to `Container` in Production. |
| `Integration:BuildVerifier:ContainerImage` | `mcr.microsoft.com/dotnet/sdk:11.0` | Allow-listed image reference — never a docker flag. |
| `Integration:BuildVerifier:CpuLimit` / `MemoryLimit` / `PidsLimit` | `2.0` / `1g` / `256` | Container quotas. |
| `Integration:BuildVerifier:TimeoutSeconds` | `90` | Process tree killed on overrun. |

### Other per-tenant settings

- **Tool allowlist** — Policy app (`tools/allowlist`).
- **GitHub** (`Github:Pat`, `RepoOwner`, `RepoName`, `BaseBranch`) — Settings, encrypted per tenant.
  PAT must start `ghp_`/`github_pat_`/`gho_`.
- **Per-viewer preferences** (theme, wallpaper, glass, clock, *Animations*) — System → Appearance,
  stored in the browser only.

## Roles and permissions (RBAC v2)

Who may do what is **not a setting**: it is one permission matrix in code
([`PermissionMatrix`](../src/AgentOs.SharedKernel/Identity/PermissionMatrix.cs)), enforced on every Api/Web endpoint
(`perm:<Permission>` authorization policies) **and** in the desktop (apps, Settings pages, Activities search and
buttons are hidden or disabled; every handler re-checks). Roles are Keycloak realm roles, assigned in
**Settings → People & data → Users** (or `PATCH /tenants/{tenantId}/members/{userId}`); they are additive.

| Permission | viewer | developer | approver | auditor | admin |
|---|:-:|:-:|:-:|:-:|:-:|
| `ViewWork` — boards, tasks, runs, insights, files | ✓ | ✓ | ✓ | ✓ | ✓ |
| `RunAgents` — run/stop agents, work tickets, pair a computer, ticket files | | ✓ | | | ✓ |
| `ApproveWork` — approval-policy gates (E1.5: plan, diff, PR, merge) and design checks on anyone's task. A task's owner (with `RunAgents`) still decides their own design check (ADR-0016) | | | ✓ | | ✓ |
| `ViewAudit` — audit log, tool-call evidence, audit CSV | | | | ✓ | ✓ |
| `ManageWorkspaces` — connect/remove boards + repos, Autopilot | | | | | ✓ |
| `ManageMembers` — invite, roles, board memberships | | | | | ✓ |
| `ManageSettings` — model keys, agents, prompts, tool policy, MCP | | | | | ✓ |
| `ManageApiTokens` — service accounts, admin-scoped tokens, every member's tokens (personal tokens need no permission) | | | | | ✓ |
| `ExportData` — tenant export, cost CSV | | | | | ✓ |

**Existing users keep working — role mapping.** No migration is needed:

| Before E1.2 | Now |
|---|---|
| `admin` | `admin` (same name, every permission) |
| `member` | kept as a legacy alias = `developer` + `ManageWorkspaces` — exactly what a member could do before (run agents, decide design checks on their own tasks, connect boards — including an Azure DevOps / Jira tracker, E1.8). E1.5's approval gates never accepted a member, so the alias approves nothing. Choosing one of the five roles for that user in Users replaces it. |
| `approver` (E1.5) | `approver` (same realm role). E1.5 assigned `approver` + `member` together; such a user keeps both until an admin picks one role in Users. New approvers get `approver` alone. |
| `platform-admin` | unchanged, orthogonal (platform-wide settings only; grants nothing tenant-scoped) |

API tokens (Settings → API tokens, [API.md](API.md#api-tokens)) carry one of these roles, and the matrix applies to
them exactly as to a person — on `/v1` and on the deprecated unversioned routes — on top of the token's scope (HTTP
method). A **personal** token carries its owner's role at creation, never more (an admin's token is `admin` only with
the admin scope); changing a member's roles revokes their personal tokens. A **service account** gets `admin` with the
admin scope, otherwise the legacy `member` alias. Existing tokens keep their stored role.

**Per-board (workspace) membership.** **Users → Board access** (or
`PUT /tenants/{tenantId}/boards/{boardId}/members/{userId}` with `{ "role": "viewer|developer|approver" }`) gives a
member a role on one board, stored in `workspaces.workspace_members` (RLS-bound). A board with no memberships is
**open**: tenant roles apply. Its first membership makes it **restricted**: only its members (with their board
role, which replaces their viewer/developer/approver realm role there — it may raise or lower it) plus tenant-wide
`admin` and `auditor` see it; it is 404 to everyone else (board list, `/workspaces/{id}`, its sessions and ticket
files). Every change is audited (`member.board_role_set`, `member.board_role_removed`).

**IdP groups (E1.1 hook).** `IRoleClaimMapper` (SharedKernel) maps claims onto roles on every request
(`RoleClaimsTransformation`); register one to turn Entra ID / Okta groups into AgentOS.NET roles. The built-in one
maps the legacy `member` role. Unknown role names grant nothing.

**Keycloak.** The realm import carries the five roles; an existing realm (never re-imported) gets them from the
azd `postdeploy` hook, the Helm/compose `configure-realm.sh`, `lab.ps1`, or — on first assignment — from the hosts
themselves (`KeycloakAdminClient` creates a missing managed role).

## Legacy `/settings` endpoint

`POST /settings` (admin) still accepts exactly `Llm:ForceProvider`, `Llm:Claude:ApiKey`,
`Llm:AzureOpenAi:ApiKey`, `Llm:AzureOpenAi:Endpoint`, `Github:Pat`, `Github:RepoOwner`,
`Github:RepoName`, `Github:BaseBranch` (`SettingsKeyRegistry`); anything else → 400. It writes the same
tenant rows the registry reads. New settings are added as descriptors, not to this allowlist.
`DELETE /settings/{key}` clears one of those keys (Settings › GitHub › *Remove saved token* uses it for the PAT).
`GET /settings/{Llm|Github}` returns a value in clear only when its key is known to be non-secret (a non-secret
descriptor, or the GitHub/LLM coordinates above); everything else comes back masked (`••••` + last four).
`POST /settings/Github/test` (admin) probes GitHub with the typed token or, when blank, the **saved** one —
server-side, so the browser never sees it — and returns `{ ok, message }`.

## Notes

- Environment detection for Development-only defaults reads `ASPNETCORE_ENVIRONMENT`, then
  `DOTNET_ENVIRONMENT`.
- **Removed (C.6):** the `Llm`, `Agents` and `Pipeline` sections of both hosts' `appsettings.json`
  (they duplicated the code defaults and disagreed on provider casing). An existing deployment that set
  them via env vars keeps working — those values are now the *seed* tier.
- **Removed (0.6.0):** `Auth:Bearer` and `Pipeline:EnableHumanInTheLoop` (never read).
