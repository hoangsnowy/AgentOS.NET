# Competitive parity & positioning (2026-10-18)

Sources: a GitHub-API scan of every "AgentOS / Agent OS / AIOS" project, the vendor docs of the main AI coding
agents, Gartner's first Magic Quadrant for Enterprise AI Coding Agents (2026-05-20) and the OWASP Top 10 for
Agentic Applications 2026. Star counts were pulled 2026-10-17/18. Cells marked ❓ were not found in the sources
reviewed and are not guessed.

## 1 — The name collision

| Project | ★ | What it is | Overlap |
|---|---|---|---|
| Agno AgentOS (agno-agi/agno) | 42.8k | Python agent runtime + control plane: RBAC, service accounts, tracing, approvals, self-host; launched 2025-09 | **High**: same category |
| buildermethods/agent-os | 5.5k | Spec / standards injection for Claude Code + Cursor | Medium: same audience |
| rivet-dev/agentOS | 4.8k | WASM / V8 sandboxes for agents | Low; a possible sandbox backend |
| AgentVerse-OS | 1.0k | Browser windowed desktop running Claude Code / Codex | Medium: same desktop metaphor |
| SapienXai/AgentOS (agentos.sapienx.app) | 121 | Control plane for OpenClaw | Medium; feature list drove §3 |
| **hoangsnowy/AgentOS.NET** (AgentOS.NET) | 3 | This repo, created 2026-05-17 | — |

Agno has used the name for the same category since 2025-09, eight months before this repo existed. A USPTO
"AGENTOS" mark could not be verified. **Decision (owner, 2026-10-18): the product is renamed AgentOS.NET** —
qualified everywhere (UI, docs, login, mail, repo), so it no longer reads as Agno's product. Code namespaces
stay `AgentOs.*`.

## 2 — Feature matrix vs. the AI coding agents

✅ yes · 🟡 partial · ❌ not offered · ❓ not found

| Capability | AgentOS.NET | OpenHands | Devin | Copilot agent | Cursor agents | Claude Code Action | Codex | Agno |
|---|---|---|---|---|---|---|---|---|
| Self-host the full stack | ✅ | ✅ | 🟡 vendor-run VPC | ❌ | 🟡 workers only | 🟡 your runners | ❌ | ✅ |
| Air-gapped / local models | ✅ | 🟡 | ❌ | ❌ | ❌ | ❌ | ❓ | ❓ |
| Bring your own model / key | ✅ (Claude, Azure, OpenAI, Gemini, xAI, OpenAI-compatible) | ✅ | ❓ | 🟡 | 🟡 | 🟡 Claude only | ❓ | ❓ |
| Many tenants in one install (RLS, export/purge) | ✅ | 🟡 | ❌ | ❌ | ❌ | ❌ | ❌ | 🟡 |
| QA-gated multi-agent loop | ✅ | ❓ | ❓ | ❓ | ❓ | 🟡 | ❓ | ❌ |
| Ticket → PR | ✅ GitHub, ADO | ✅ GitHub/GitLab/Jira/Linear | ✅ Jira/Linear | ✅ Issues/Jira | ✅ GitHub/Linear/Slack | ✅ | ✅ Linear | ❌ |
| Azure DevOps Boards + Repos | ✅ | ❓ | 🟡 | ✅ | 🟡 | ❓ | ❓ | ❌ |
| Visual workflow editor | ✅ | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | 🟡 |
| Budgets + cache-token metrics | ✅ | ✅ | 🟡 | 🟡 | ✅ | ✅ | 🟡 | 🟡 |
| Audit log | ✅ | 🟡 | ✅ | ✅ | ❓ | ✅ | ✅ | 🟡 |
| SSO / SCIM / RBAC | 🟡 OIDC, 2 roles | ✅ | ✅ | ✅ | ✅ | ❓ | ✅ | ✅ |
| Container sandbox for code | 🟡 build verifier only | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ❌ |

**Differentiated:** self-hosted multi-tenant (RLS + export/purge) — no competitor found offers this
combination · an explicit Requirement→Code→Test→QA convergence gate (others stop at "open a PR for review") ·
.NET-native + Azure DevOps Boards/Repos · a visual workflow editor · a paired dev machine on a subscription
(zero server API tokens).

**Behind:** traction · no container/VM sandbox for agent code (OWASP code-execution risk) · 2 roles, no
SCIM · no published benchmark · no Jira / Linear / GitLab / Slack · no compliance attestations.

**What enterprises now require** (Gartner MQ criteria + vendor table stakes): iterative verification, human
oversight, traceability, native MCP; SAML SSO + SCIM, RBAC, audit API/streaming, no training on customer code,
spend limits, VPC/on-prem, admin-managed model + MCP allow-lists.

## 3 — Parity track (agentos.sapienx.app feature list + the matrix above)

Every item must fit the simplified information architecture (see the UX review) — **no new top-level app
unless the IA plan says so.** Items ship one PR each, verified in the running app.

| # | Item | Status |
|---|---|---|
| 1 | ~~Installable PWA~~ | Dropped by the owner (2026-10-18) |
| 2 | BYOK OpenAI · Gemini · xAI | ✅ [#214](https://github.com/hoangsnowy/AgentOS.NET/pull/214) |
| 3 | Scheduled runs (cron / interval / one-off) | ✅ [#226](https://github.com/hoangsnowy/AgentOS.NET/pull/226) — Home → Schedule…; UTC cron presets, ≥ 15-min cadence, atomic claim per occurrence |
| 4 | Mission Control — one live screen of every running agent / run | Next |
| 5 | Notifications to Slack / Discord / Telegram / Teams, then start runs from chat | Planned |
| 6 | Chat with an agent (ask / steer a run) | Planned |
| 7 | Custom agents + SDLC templates | Planned (E2 "tenant-defined custom agents") |
| 8 | One-click deploy (docker compose; Railway / Render templates) | Planned (with E1.9 Helm + compose) |
| 9 | Plans / quotas / history retention | Planned (with E1 retention + E2 metering) |

## 4 — Highest-leverage moves beyond parity

1. **Govern the coders enterprises already bought.** Wrap Claude Code, Codex and OpenHands as pluggable
   *Coding agent* providers behind `IToolGateway`, so budgets, the QA gate, audit and RLS apply to them —
   AgentOS.NET becomes the governance layer instead of a Cursor competitor.
2. **Prove the QA loop with numbers.** A SWE-bench-Verified-style run plus a .NET task set, QA gate off vs.
   on: resolve rate, cost per resolved ticket, iterations, cache-token split.
3. **Close the sandbox gap.** Coding/Testing tools in ephemeral containers (Docker, ACA dynamic sessions)
   behind `IToolGateway`; a threat model mapped to OWASP ASI01–10.
4. **Enterprise pack.** SCIM + custom roles via Keycloak, audit streaming to a SIEM via OTel GenAI
   conventions, per-tenant model + MCP allow-lists, a SOC 2-style control map for self-hosters.
5. **Own the Microsoft shop.** One-command `azd up` / Helm, Azure Marketplace listing, Jira + GitLab next, ADO
   Boards → PR as the hero demo.

## Sources

Agno: github.com/agno-agi/agno, docs.agno.com/agent-os/introduction, agno.com/pricing,
agno.com/changelog/introducing-agentos · OpenHands: openhands.dev/enterprise, openhands.dev/pricing · Devin:
docs.devin.ai/enterprise/vpc/overview, docs.devin.ai/enterprise/integrations/azure-devops · GitHub Copilot:
docs.github.com/en/copilot/concepts/agents/coding-agent/about-coding-agent,
docs.github.com/en/copilot/concepts/models/bring-your-own-key · Cursor: cursor.com/enterprise,
cursor.com/docs/cloud-agent · Claude Code: code.claude.com/docs/en/github-actions,
code.claude.com/docs/en/monitoring-usage · Codex: developers.openai.com/codex/integrations/linear · Gartner MQ
coverage: virtualizationreview.com/articles/2026/06/05/… (secondary) · OWASP:
genai.owasp.org/resource/owasp-top-10-for-agentic-applications-for-2026 · Microsoft Agent Framework 1.0:
devblogs.microsoft.com/agent-framework/microsoft-agent-framework-version-1-0/

## Update — competitive gap review (2026-12-06)

Re-checked against the code on `main` (a833caa, .NET 11) and 2026 vendor sources (Devin, Copilot coding agent /
Agent HQ / Mission Control, Cursor background agents + self-hosted pools, Claude Code cloud sessions, Codex, Jules,
Factory, Kiro, Augment, OpenHands, Agno, Microsoft Foundry Agent Service, AWS Bedrock AgentCore, LangSmith, CrewAI).
Cells not confirmed by a 2026 source were left out rather than guessed.

**Where AgentOS.NET is ahead (verified in code).** One self-hosted install serving many tenants with Postgres RLS,
export and purge; verification gates before merge (checks → review → acceptance → **design gate from screenshots**,
ADR-0016 — no competitor gates merges on visual review); repo safety (draft PRs, never the default branch, branch
protection / rulesets / CODEOWNERS checked before every merge, fail-closed approvals); every tool call governed and
recorded, including on a member's computer (ADR-0017) + a tamper-evident audit chain; zero server API tokens (the
member's own Claude / Codex plan); token split fresh / cache read / cache write / output with budgets, OTel and
dashboards; on-prem / air-gapped; a .NET + Azure DevOps + Jira fit.

**Top gaps (buyer impact × feasibility).**

| # | Gap | Who has it | Effort | Where it fits |
|---|---|---|---|---|
| 1 | Headless runner pool in containers (no member's computer needed; always-on Autopilot) | everyone; Cursor self-hosted pools, OpenHands pod per sandbox | M→L | RemoteAgent image + pool registration (Sessions), Helm / ACA jobs |
| 2 | Corporate SSO (OIDC/SAML brokering) + SCIM deprovisioning | everyone | S + M | Keycloak brokering (E1.1), SCIM in Identity/Tenants (E2.1) |
| 3 | PR review bot on any PR (inline review, auto-fix CI / review comments) | Bugbot, Copilot code review, Devin Review | M | ReviewAgent + Octokit `CreateReview` / ADO threads |
| 4 | Slack / Teams chat-ops (start, approve, steer, notify) | Devin, Copilot, Codex, Cursor | M | new Notifications module → `ApprovalGateService` |
| 5 | Inbound webhooks instead of polling; Linear, GitLab, Bitbucket | Devin | M | Integration (HMAC-verified endpoints) + new `ISourceProvider`s |
| 6 | Eval harness + published benchmark (QA gate on vs off, $ per merged ticket) | Agno, Foundry, AgentCore, LangSmith | M | `tests/AgentOs.Evals` on Microsoft.Extensions.AI.Evaluation |
| 7 | Semantic codebase index / repo map | Augment, Devin, Cursor | M | pgvector behind `IMemoryStore`, exposed as a tool + `/mcp` |
| 8 | Mission control with live steering of running agents | Copilot, Devin, Agno | M | Board/Home + `ISessionRunFeed` + hub message into the live CLI |
| 9 | RBAC v2 (PR #333) + SIEM audit streaming | Devin, Agno | M | Identity matrix; exporter in Tenants/Tools (E1.2, E2.2) |
| 10 | Tenant-defined custom agents + admin-governed skills catalogue | Devin marketplace, Copilot custom agents | M | `AgentRoles` rows + per-agent `IToolPolicy` (E1.7, E2.5) |

Just outside: HA / multi-replica (E2.3), a cross-platform runner (the VS Code extension ships win-x64 only), the
budget gate failing open on store errors (GAP-09), runner hardening (GAP-07), SOC 2 mapping + pen test (E2.6), and the
VS Code `runOnMyMachine` option appending `--dangerously-skip-permissions` / `--full-auto`, which contradicts the
scoped-autonomy story — remove it or gate it behind an explicit, warned opt-in.

**Deliberately not copied:** an IDE / editor fork; vendor-run SaaS VMs with opaque per-unit pricing as the main model;
a breadth-first connector marketplace (MCP covers the long tail); a security scanner; a horizontal no-code agent
builder; desktop computer-use agents; ungated autonomous merge as a selling point.

**Bets to leapfrog.** (1) The self-hosted governance layer over *every* coding agent (Claude Code, Codex, Copilot CLI,
OpenHands) on GitHub, ADO and Jira; (2) a signed "proof of done" check on every PR — QA score, acceptance results,
design screenshots, evidence trail, exact cost — plus a published cost-per-merged-ticket benchmark; (3) the open,
sovereign Microsoft-shop option (.NET, Entra, ADO, Ollama/vLLM, MSP multi-tenancy); (4) pooled team subscriptions —
containerised runners on the org's Claude/Codex seats with plan-limit-aware scheduling; (5) org memory as a measured
asset (recurrence of a finding class drops, proven by the A/B arm).

**Priority (owner, 2026-12-06):** build Thư viện cờ (VNChess) first and improve AgentOS.NET step by step from what that
dogfooding shows — gaps above are picked up when the VNChess work needs them, not as a separate roadmap push.

## Update — the second half of the SDLC: release, operate, close the loop (2026-12-06)

AgentOS.NET goes ticket → verified, merged PR and stops at merge. Compared against coding agents (Devin, Copilot +
Agentic Workflows, Cursor Bugbot/Automations, Claude Code, Codex, Jules, Factory, OpenHands) and SRE/ops agents (Azure
SRE Agent, AWS Ops Agent, Datadog Bits, Sentry Seer, PagerDuty, New Relic Autopilot, Resolve.ai, Cleric, incident.io,
Harness, GitLab Duo, Rovo Dev, Vercel Agent) from 2026 vendor sources (vendor claims, not benchmarks).

**Nobody closes the whole loop.** Coding agents end at an open PR (an alert comes in via webhook/MCP, a fix PR comes
out). SRE agents read production and triage well but hand the fix to a separate coding agent. The pieces that are
unclaimed or weakest: **release preparation** (only Rovo Dev's Agentic Pipelines writes release notes), **verification
on the deployed environment** at ticket granularity (Harness AI Verification during rollout, AWS sandbox tests
pre-deploy), and **confirming the fix in production** then closing or reopening the ticket (no one ships it as an
agent step; New Relic only claims it). Every SRE agent is SaaS-only (Azure SRE Agent in 3 regions, AWS in Agent Spaces),
and the evidence chain from signal → ticket → PR → deploy → confirmation spans 2–3 vendors.

**Open ground for AgentOS.NET:** self-hosted / on-prem; one per-tenant evidence chain through the whole loop; .NET +
App Insights/OTel + Azure DevOps Environments; and fix-verified rate / change-failure rate / MTTR as metrics.

**Build in this order (each reuses what exists):**
1. **Release agent after merge** — merged tickets/PRs since the last tag → semver, changelog, release notes, tag /
   GitHub Release (or ADO tag + release note), behind approval, recorded as evidence.
2. **Deploy verification with the Testing agent** — trigger the project's own pipeline (GitHub `workflow_dispatch` /
   Environments, ADO pipelines / Environments), wait for the deployment, run smoke/E2E (Playwright) against the deployed
   URL, gate promotion through our approvals + the platform's environment approvals; rollback = redeploy the previous
   release (we trigger CD, we don't become a CD engine).
3. **Operate module — read-only signal connectors as `ITool`s behind `IToolGateway`**: App Insights / Log Analytics
   (KQL), Sentry, an OTel backend (Grafana Tempo/Loki/Prometheus); Datadog / New Relic through their MCP servers.
   Per-tenant credentials, every query logged as evidence, signals tied to the release/deploy markers from step 2.
4. **Production issue → ticket with evidence → the existing Coding flow** — dedupe on the error fingerprint; attach
   stack trace, release, suspect commits, affected users; approvals → Coding/Reviewer/Testing → PR.
5. **Confirm in production + learn** — after the fix release deploys, watch the fingerprint for a window / N releases;
   close the ticket with evidence or reopen on regression; record the outcome in project memory and DORA-style metrics.

**Integrate, don't build:** observability storage/alerting/dashboards; paging, on-call and status pages (take their
webhooks); the CD engine, canaries and feature flags (trigger and observe only); autonomous infrastructure mitigation
(consume Azure SRE Agent / AWS Ops Agent output — they already file ADO work items / GitHub issues we can ingest);
error grouping and RCA-grade correlation (use Sentry's / Datadog's).

**Natural first dogfood:** Thư viện cờ's VPS deployment (#129 merged) — release + deploy verification + its real
production errors drive steps 1–5 on a live app.
