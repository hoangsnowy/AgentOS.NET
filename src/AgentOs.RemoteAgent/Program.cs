// AgentOs.RemoteAgent — the dev-side agent for the "remote dev-IDE agent" runtime.
// Connects to the API's SignalR hub, receives requests, and executes them locally.
//
// M3 — "Execute": receives a full LLM prompt, runs it through a local CLI (e.g. claude -p),
//       returns the text result.
// M4 — "ExecuteToolCall": receives a single tool-execution request from the server's agentic
//       loop, executes the shell command locally, returns stdout/stderr. The LLM reasoning stays
//       on the server; the runner only provides the execution environment.
//
// Configure via environment variables:
//   (none needed)       after `AgentOs.RemoteAgent pair <server> <code>` (Board › Computers › Connect this computer):
//                       the credentials are saved for this OS user (RunnerCredentials.cs); the variables below override them
//   REMOTE_AGENT_HUB    hub URL      (default https://localhost:5080/hubs/remote-agent). Must be https:// — plain http:// is
//                       refused (the token would travel unencrypted) except a loopback address with DOTNET_ENVIRONMENT=Development
//   REMOTE_AGENT_ID     runner id    (the Guid returned by POST /runners)
//   REMOTE_AGENT_TOKEN  pairing token (the plaintext returned ONCE by POST /runners)
//   REMOTE_AGENT_CLI    default CLI-agent profile: "claude" | "codex" (default "claude"). The server can
//                       override this per session; Claude reads the prompt on stdin (`claude -p`), Codex
//                       takes it as an arg (`codex exec "<prompt>"`) — both leverage a flat subscription.
//   REMOTE_AGENT_YOLO   "1" to append the profile's autonomous flags (claude --dangerously-skip-permissions,
//                       codex --full-auto) — the "Run on my machine" opt-in for non-interactive tool use.
//   REMOTE_AGENT_CMD    override the profile's command (advanced)
//   REMOTE_AGENT_AUTONOMY  what a session may ask for. Default: honour "scoped" requests — the server asks for
//                       them only for a Board "Run on my machine" session (the member's own click): the CLI gets
//                       its own empty working directory, edits are auto-approved only inside it, and the shell is
//                       limited to build / test / VCS commands (no force-push, no git config/remote, no gh auth).
//                       Every other request stays answer-only. "off" refuses scoped runs on this machine. See
//                       ScopedAutonomy.cs. REMOTE_AGENT_WORKROOT / REMOTE_AGENT_KEEP_RUNS tune where runs live. A scoped
//                       run whose reply holds no JSON keeps its folder 15 minutes for one follow-up (RunContinuation.cs);
//                       REMOTE_AGENT_KEEP_RUNS (keep every run folder) turns that off — a follow-up then starts fresh.
//   REMOTE_AGENT_ARGS   override the profile's args entirely (advanced; wins over the profile + YOLO + scoped)
//   REMOTE_AGENT_ALLOW  shell allowlist for server-driven tool calls (see RunnerCommandPolicy): a comma list
//                       replaces the defaults, "+name" adds, "*" allows everything (explicit opt-out)
//   REMOTE_AGENT_TIMEOUT_SECONDS  per shell command (default 600); on expiry the whole process tree is killed
//   REMOTE_AGENT_MAX_PARALLEL     work runs (scoped: clone, build, push) at once on this machine (default 2); more wait
//   REMOTE_AGENT_MAX_ANSWERS      answer-only runs (a spec, a ticket split — someone is waiting on screen) at once
//                                 (default 2); their own lane, so they never queue behind a long work run
//   REMOTE_AGENT_DATA   test data the agents may read: "NAME=C:\path;OTHER=/data/x" → env vars of each scoped run,
//                       names (not paths) told to the agent, read-only to it (see TestData in ScopedAutonomy.cs)
//   REMOTE_AGENT_KEEP_CONTAINERS  "1" keeps the containers, networks and volumes a run's Aspire AppHost created (default:
//                       when a run ends, its processes are stopped and its app's containers + session network removed, and
//                       the named volumes they mounted that were created during the run; see RunCleanup.cs).
//   REMOTE_AGENT_KEEP_VOLUMES     "1" keeps just the volumes. A scoped claude run can't write outside its folder either: a
//                       PreToolUse hook checks every shell command and file edit (`AgentOs.RemoteAgent guard`,
//                       ScopedWriteGuard.cs; a guard rail — it fails open) — ADR-0018. The same command, as a
//                       PermissionRequest hook, lets the run edit the project's skills (.claude/skills/**, a path claude
//                       protects) and nothing else under .claude/ or .git/. The guard also refuses a skill that pre-approves
//                       tools (allowed-tools / hooks frontmatter) and any shell command that sends data to another computer
//                       (curl / wget / iwr to a non-loopback host, ssh, scp, nc, DNS lookups …) — ADR-0019.
//   REMOTE_AGENT_GIT_HOSTS  git hosts a run may reach besides GitHub / GitLab / Bitbucket / Azure DevOps and the cloned
//                       repository's own remotes (a self-hosted git server): "git.corp.local,gitea.lan" — ADR-0019.
//   REMOTE_AGENT_KEEP_AWAKE  "off" lets the computer idle-sleep mid-run (default: while a run or preview is in flight,
//                       the idle timer is reset so the machine doesn't sleep under the agent — see KeepAwake.cs)
//   REMOTE_AGENT_PREVIEWS  "off" refuses "Try the app" previews on this machine (default: allowed — the member clicks
//                       Try the app after seeing the project's command); REMOTE_AGENT_PREVIEWROOT moves their folder.
//                       A preview keeps running when this runner exits or restarts: the next runner re-attaches it
//                       (state in <previews folder>/running) and the Board keeps showing it — see PreviewProcess.cs
//                       (on macOS, without setsid, a Ctrl+C or closing the runner's terminal stops it too).
//                       `AgentOs.RemoteAgent stop-previews` stops them all; `AgentOs.RemoteAgent unpair` does that and
//                       forgets the saved pairing (run it before removing the runner from a computer).
//
// Governance: every tool call a streaming CLI run makes (Bash, Edit, Write, Read…) is reported to the server
// (ReportToolCalls, in batches during the run and once more before CompleteRequest) and recorded there as evidence —
// Settings › Activity log › On a member's computer. Only a bounded, redacted summary of each call leaves this machine
// (the command, the file's path — never file contents or output; see CliToolCalls.cs and SecretRedactor.cs).
//
// A shell command outside the allowlist needs approval at THIS console ([y]es / [a]lways this session / [N]o,
// 60 s, default no); a runner with no interactive console denies it. The pairing token travels in a header,
// never in the URL (URLs end up in proxy and server logs).
//
// "Run on my machine" (issue-work routed to the local CLI): the server sends a full agentic prompt
// that expects the CLI to clone, edit, build, and `git push` on its own. For that the CLI must
//   (a) be allowed to run tools non-interactively — the session asks for scoped autonomy (a per-run directory
//       + an allowlist; on by default, REMOTE_AGENT_AUTONOMY=off refuses it), or REMOTE_AGENT_YOLO / a permission
//       flag in REMOTE_AGENT_ARGS (this lets the agent run arbitrary shell on THIS machine), and
//   (b) already have git/gh authenticated to push the target repo — the clone URL carries no token.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;

const int MaxOutputBytes = 32 * 1024; // 32 KB cap on tool output

// `AgentOs.RemoteAgent guard` — the PreToolUse hook of a scoped claude run (ScopedWriteGuard.cs): one tool call as JSON on
// stdin; exit 2 blocks it (the reason on stderr goes back to the agent). Runs before anything else: no hub, no pairing.
if (args.Length > 0 && string.Equals(args[0], "guard", StringComparison.Ordinal))
{
    using var hookInput = new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8);
    // UTF-8 back to claude whatever the console code page ("—" and "…" in the reason reached the agent as "-" and ".").
    using var hookError = new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
    // A PermissionRequest answer (approving a write to the project's skills — the only one it gives) goes on stdout.
    using var hookOutput = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
    Environment.Exit(AgentOs.RemoteAgent.ScopedWriteGuard.Run(hookInput, hookError,
        Environment.GetEnvironmentVariable(AgentOs.RemoteAgent.ScopedWriteGuard.RunDirVariable),
        Environment.GetEnvironmentVariable(AgentOs.RemoteAgent.ScopedWriteGuard.RunTempVariable),
        Environment.GetEnvironmentVariable(AgentOs.RemoteAgent.ScopedWriteGuard.LedgerVariable),
        hookOutput));
}

var policy = AgentOs.RemoteAgent.RunnerCommandPolicy.FromSetting(Environment.GetEnvironmentVariable("REMOTE_AGENT_ALLOW"));
var commandTimeout = TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("REMOTE_AGENT_TIMEOUT_SECONDS"), out var t) && t > 0 ? t : 600);
var approvedForSession = new HashSet<string>(StringComparer.Ordinal);
var approvalGate = new SemaphoreSlim(1, 1);

// `AgentOs.RemoteAgent pair <server> <code>` — the Board › Computers flow: trade the one-time code for this runner's
// credentials, remember them for this OS user, and connect. Later starts need no arguments and no environment.
var credentialsPath = AgentOs.RemoteAgent.RunnerCredentials.DefaultPath();
var previewRoot = Environment.GetEnvironmentVariable("REMOTE_AGENT_PREVIEWROOT") ?? AgentOs.RemoteAgent.PreviewHost.DefaultRoot();

// `AgentOs.RemoteAgent stop-previews` / `unpair` — the runner is going away for good (lab.ps1 unpair / down, before
// removing it): a "Try the app" preview outlives a runner restart on purpose, so these stop every preview this computer
// still runs (only processes that are still the previews' own). `unpair` also forgets the saved credentials.
if (args.Length > 0 && (string.Equals(args[0], "stop-previews", StringComparison.OrdinalIgnoreCase)
    || string.Equals(args[0], "unpair", StringComparison.OrdinalIgnoreCase)))
{
    var stoppedApps = AgentOs.RemoteAgent.PreviewHost.StopAll(previewRoot);
    Console.WriteLine($"[agent] Stopped {stoppedApps} app(s) started by Try the app on this computer.");
    if (string.Equals(args[0], "unpair", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine(AgentOs.RemoteAgent.RunnerCredentials.Delete(credentialsPath)
            ? $"[agent] Forgot this computer's pairing ({credentialsPath}). Disconnect it on Board › Computers to retire its token."
            : "[agent] This computer had no saved pairing.");
    }
    Environment.Exit(0);
}
if (args.Length > 0 && string.Equals(args[0], "pair", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 3)
    {
        Console.WriteLine("Usage: AgentOs.RemoteAgent pair <server address> <code>   (both are shown on Board › Computers)");
        Environment.Exit(2);
    }
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    AgentOs.RemoteAgent.RunnerCredentials? paired;
    try
    {
        paired = await AgentOs.RemoteAgent.RunnerCredentials.ExchangeAsync(
            http, args[1], args[2], AgentOs.RemoteAgent.RunnerCredentials.IsDevelopment()).ConfigureAwait(false);
    }
    catch (InvalidOperationException ex)
    {
        Console.WriteLine($"[agent] Not pairing: {ex.Message}");
        Environment.Exit(1);
        return;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
    {
        Console.WriteLine($"[agent] Could not reach {args[1]}: {ex.Message}");
        Environment.Exit(1);
        return;
    }
    if (paired is null)
    {
        Console.WriteLine("[agent] That code didn't work — it is used once and lasts 10 minutes. Make a new one on Board › Computers.");
        Environment.Exit(1);
        return;
    }
    paired.Save(credentialsPath);
    Console.WriteLine($"[agent] Paired and remembered ({credentialsPath}). Next time just run AgentOs.RemoteAgent.");
}
var saved = AgentOs.RemoteAgent.RunnerCredentials.Load(credentialsPath);

var hubUrl = Environment.GetEnvironmentVariable("REMOTE_AGENT_HUB") ?? saved?.HubUrl ?? "https://localhost:5080/hubs/remote-agent";
var runnerId = Environment.GetEnvironmentVariable("REMOTE_AGENT_ID") ?? saved?.RunnerId ?? "";
var token = Environment.GetEnvironmentVariable("REMOTE_AGENT_TOKEN") ?? saved?.Token ?? "";
// GAP-05: never send the token over plain http:// (loopback in Development excepted) — see RunnerCredentials.InsecureReason.
if (AgentOs.RemoteAgent.RunnerCredentials.InsecureReason(hubUrl, AgentOs.RemoteAgent.RunnerCredentials.IsDevelopment()) is { } insecureHub)
{
    Console.WriteLine($"[agent] Not connecting: {insecureHub}");
    Environment.Exit(2);
}

var connection = new HubConnectionBuilder()
    .WithUrl(hubUrl, options =>
    {
        // Credentials in headers, not the query string (E0.5): the hub reads these first.
        options.Headers["X-AgentOS-Runner-Id"] = runnerId;
        options.Headers["X-AgentOS-Runner-Token"] = token;
    })
    .WithAutomaticReconnect()
    .Build();

// The SignalR client runs server→client handlers ONE AT A TIME: a handler that awaited a 15-minute CLI run held back
// the next task's Execute (whose server-side timeout kept ticking) and every Cancel (Stop never reached the CLI).
// So handlers only enqueue; the work runs off the receive loop, at most REMOTE_AGENT_MAX_PARALLEL CLI runs at once.
var maxParallel = int.TryParse(Environment.GetEnvironmentVariable("REMOTE_AGENT_MAX_PARALLEL"), out var mp) && mp > 0 ? mp : 2;
var cliSlots = new SemaphoreSlim(maxParallel, maxParallel);
// Answer-only requests (no tools on this machine) are short and usually have a person waiting on them. Behind two
// 15-minute coding runs they outlived the server's deadline — the ticket split fell back to the raw draft list.
var maxAnswers = int.TryParse(Environment.GetEnvironmentVariable("REMOTE_AGENT_MAX_ANSWERS"), out var ma) && ma > 0 ? ma : 2;
var answerSlots = new SemaphoreSlim(maxAnswers, maxAnswers);
// A follow-up asking a run for its missing reply (RunContinuation.cs) has a 2-minute deadline on the server: queued
// behind two long coding runs it would spend that deadline waiting. It gets its own lane — one at a time.
var followUpSlots = new SemaphoreSlim(1, 1);
using var keepAwake = new AgentOs.RemoteAgent.KeepAwake(AgentOs.RemoteAgent.KeepAwake.Allowed(Environment.GetEnvironmentVariable("REMOTE_AGENT_KEEP_AWAKE")));

// M3 — full-prompt LLM dispatch
connection.On<RemoteExecRequest>("Execute", request =>
{
    Console.WriteLine($"[agent] Execute {request.Id} (model={request.Model})");
    var hands = AgentOs.RemoteAgent.ScopedAutonomy.Grants(request.Autonomy, Environment.GetEnvironmentVariable("REMOTE_AGENT_AUTONOMY"));
    var lane = hands && !string.IsNullOrWhiteSpace(request.ResumeOf) ? followUpSlots
        : hands ? cliSlots : answerSlots;
    _ = Task.Run(async () =>
    {
        await lane.WaitAsync().ConfigureAwait(false);
        using var awake = keepAwake.Hold();
        try
        {
            // Stopped while it waited for a slot: never start it.
            var result = CancelledBeforeStart.TryRemove(request.Id, out _)
                ? new RemoteExecResult(request.Id, false, string.Empty, "Stopped before it started.")
                : await RunLlmAsync(request, ReportProgressAsync, ReadRunFileAsync, UploadRunFileAsync, ReportToolCallsAsync).ConfigureAwait(false);
            await connection.SendAsync("CompleteRequest", result).ConfigureAwait(false);
            // Print WHY on failure. Logging only ok=False made every distinct failure — CLI not on PATH, CLI not
            // logged in, non-zero exit — look identical from the runner console, which is the one place an
            // operator watches while pairing a machine.
            Console.WriteLine(result.Ok
                ? $"[agent] -> {request.Id} ok=True"
                : $"[agent] -> {request.Id} ok=False: {result.Error}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException)
        {
            Console.WriteLine($"[agent] -> {request.Id} could not report back: {ex.Message}");
        }
        finally
        {
            lane.Release();
        }
    });
    return Task.CompletedTask;
});

// Stop — the server abandoned a request (the member pressed Stop, or it timed out): kill that CLI run's whole
// process tree (git, dotnet, npm children included). Unknown id = already finished; nothing to do.
connection.On<string>("Cancel", requestId =>
{
    if (RunningCli.TryRemove(requestId, out var process))
    {
        try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* exited meanwhile */ }
        Console.WriteLine($"[agent] -> {requestId} stopped by the server");
    }
    else
    {
        // Still waiting for a free slot (or already done — then the entry is never read; bounded by requests sent).
        CancelledBeforeStart[requestId] = 0;
    }
});

// "Try the app" — run a project's preview on this computer (PreviewHost.cs). The member saw the command first; the
// host re-checks it against its own checkout before running it.
var previewsOff = string.Equals(Environment.GetEnvironmentVariable("REMOTE_AGENT_PREVIEWS"), "off", StringComparison.OrdinalIgnoreCase);
AgentOs.RemoteAgent.PreviewHost.KillLeftovers(previewRoot); // previews of a runner from before re-attaching existed
var previews = new AgentOs.RemoteAgent.PreviewHost(previewRoot, ReportPreviewAsync, keepAwake);
// The apps an earlier runner started are still running (their own process group): take them back, and tell the server
// on every (re)connect — after a restart, an update or a re-pairing the Board keeps showing them with the same URL.
previews.Restore();
// Exiting (Ctrl+C, an update, a crash handler) lets go of the previews without stopping them; Stop on the Board, or
// their idle time, still ends them.
AppDomain.CurrentDomain.ProcessExit += (_, _) => previews.Detach();
connection.Reconnected += _ => AnnouncePreviewsAsync();

connection.On<AgentOs.RemoteAgent.PreviewStart>("StartPreview", start =>
{
    Console.WriteLine($"[agent] StartPreview {start.PreviewId} ({start.Owner}/{start.Repo})");
    if (previewsOff) { _ = ReportPreviewAsync(start.PreviewId, "Failed", "This computer doesn't run previews (REMOTE_AGENT_PREVIEWS=off)."); }
    else { previews.Start(start); }
    return Task.CompletedTask;
});

connection.On<string>("StopPreview", previewId =>
{
    previews.Stop(previewId);
    return Task.CompletedTask;
});

// M4 — server-driven tool execution
connection.On<RunnerToolCall>("ExecuteToolCall", call =>
{
    Console.WriteLine($"[agent] ExecuteToolCall {call.ToolCallId} ({call.ToolName})");
    _ = Task.Run(async () =>
    {
        try
        {
            // Ticket files ahead of a server-driven run (ADR-0015): written, never run — no shell, no approval prompt.
            var result = string.Equals(call.ToolName, "write_files", StringComparison.Ordinal)
                ? await WriteFilesToolAsync(call, ReadRunFileAsync).ConfigureAwait(false)
                : await ExecuteToolAsync(call, policy, commandTimeout, ApproveAsync).ConfigureAwait(false);
            await connection.SendAsync("CompleteToolCall", result).ConfigureAwait(false);
            Console.WriteLine($"[agent] -> {call.ToolCallId} ok={result.Ok}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException)
        {
            Console.WriteLine($"[agent] -> {call.ToolCallId} could not report back: {ex.Message}");
        }
    });
    return Task.CompletedTask;
});

// Folders of earlier server-driven ticket-file deliveries (a CLI run's go with its run directory).
AgentOs.RemoteAgent.RunFiles.CleanupDeliveries(
    Environment.GetEnvironmentVariable("REMOTE_AGENT_WORKROOT") ?? AgentOs.RemoteAgent.ScopedAutonomy.DefaultRoot(), TimeSpan.FromDays(3));

// Run folders kept for a follow-up (RunContinuation.cs): a crashed runner's leftovers go now, the ones whose follow-up
// never came go within a minute of their keep window, and every kept one goes when this runner stops.
var kept = AgentOs.RemoteAgent.RunContinuation.Shared;
AgentOs.RemoteAgent.RunContinuation.SweepLeftovers(
    Environment.GetEnvironmentVariable("REMOTE_AGENT_WORKROOT") ?? AgentOs.RemoteAgent.ScopedAutonomy.DefaultRoot(), DateTimeOffset.UtcNow);
// The runs' own temp folders (<run>.tmp) a crashed runner left — no run is in flight yet.
AgentOs.RemoteAgent.RunsRootWatch.SweepTempLeftovers(
    Environment.GetEnvironmentVariable("REMOTE_AGENT_WORKROOT") ?? AgentOs.RemoteAgent.ScopedAutonomy.DefaultRoot());
using var keptSweep = new Timer(_ =>
{
    foreach (var stale in kept.Expired(DateTimeOffset.UtcNow)) { AgentOs.RemoteAgent.RunContinuation.Discard(stale); }
}, null, AgentOs.RemoteAgent.RunContinuation.SweepEvery, AgentOs.RemoteAgent.RunContinuation.SweepEvery);
void DiscardKept()
{
    foreach (var folder in kept.TakeAll()) { AgentOs.RemoteAgent.RunContinuation.Discard(folder); }
}
AppDomain.CurrentDomain.ProcessExit += (_, _) => DiscardKept();
Console.CancelKeyPress += (_, _) => DiscardKept();

await connection.StartAsync().ConfigureAwait(false);
Console.WriteLine($"[agent] connected to {hubUrl}; runner id={runnerId}. Ctrl+C to exit.");
await AnnouncePreviewsAsync().ConfigureAwait(false);
await Task.Delay(Timeout.Infinite).ConfigureAwait(false);

// ── M3: run the LLM CLI with the prompt piped to stdin ──────────────────────────────────────────

static async Task<RemoteExecResult> RunLlmAsync(RemoteExecRequest request, Func<string, string, Task> report,
    Func<string, int, long, Task<AgentOs.RemoteAgent.RunFiles.Chunk?>> readFile,
    Func<string, AgentOs.Domain.Files.RunUploadChunk, Task<string?>> upload,
    Func<string, string, IReadOnlyList<AgentOs.RemoteAgent.RunnerToolEvent>, Task> reportTools)
{
    // Pick the CLI-agent profile: per-request hint (server-chosen), else REMOTE_AGENT_CLI, else claude.
    var cli = (request.Cli ?? Environment.GetEnvironmentVariable("REMOTE_AGENT_CLI") ?? "claude").Trim();
    var profile = ResolveProfile(cli);

    var cmd = Environment.GetEnvironmentVariable("REMOTE_AGENT_CMD") ?? profile.Command;
    var argsEnv = Environment.GetEnvironmentVariable("REMOTE_AGENT_ARGS");
    var yolo = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REMOTE_AGENT_YOLO"));
    var scoped = AgentOs.RemoteAgent.ScopedAutonomy.Grants(request.Autonomy, Environment.GetEnvironmentVariable("REMOTE_AGENT_AUTONOMY"));
    // Test data this computer offers (REMOTE_AGENT_DATA): readable by the run, env vars of it, named — never pathed — in the
    // prompt.
    var data = scoped ? AgentOs.RemoteAgent.TestData.Parse(Environment.GetEnvironmentVariable("REMOTE_AGENT_DATA")) : [];
    // REMOTE_AGENT_ARGS overrides everything; otherwise the profile's flags + (when opted in) its auto flags
    // (YOLO) or the scoped allowlist.
    var args = argsEnv is not null
        ? argsEnv.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        : yolo ? [.. profile.DefaultArgs, .. profile.AutoArgs]
        : scoped ? [.. profile.DefaultArgs, .. AgentOs.RemoteAgent.ScopedAutonomy.ArgsFor(cmd, data)]
        : profile.DefaultArgs;
    // The model the agent's profile picked (Settings → Agent profiles) — `--model` for claude, `-m` for codex (CliModel.cs).
    var modelFlags = AgentOs.RemoteAgent.CliModel.Flags(cmd, request.Model, args,
        Environment.GetEnvironmentVariable(AgentOs.RemoteAgent.CliModel.ClaudeFallbackVariable) ?? AgentOs.RemoteAgent.CliModel.DefaultClaudeFallback);
    args = [.. args, .. modelFlags];
    // Claude with the runner's own flags streams its events, so the Board can show what it is doing (CliProgress.cs).
    // A custom REMOTE_AGENT_ARGS keeps exactly what the operator asked for.
    var streaming = argsEnv is null && string.Equals(profile.Command, "claude", StringComparison.OrdinalIgnoreCase);
    if (streaming) { args = [.. args, "--output-format", "stream-json", "--verbose"]; }
    // What decided which tools the CLI could use — recorded with every tool call as the evidence's policy source.
    var permissions = argsEnv is not null ? "custom" : yolo ? "yolo" : scoped ? "scoped" : "prompt";

    // Only a run the server asked to have hands may be kept for a follow-up or reported as "stopped short" — the
    // per-request value: on a machine with REMOTE_AGENT_AUTONOMY=scoped every request gets hands, answer-only ones too.
    var continuations = AgentOs.RemoteAgent.RunContinuation.Shared;
    var keepable = scoped && AgentOs.RemoteAgent.RunContinuation.AskedForHands(request.Autonomy);
    // A follow-up asking an earlier run for the reply it never gave: that run's folder (and Claude Code session), when kept.
    var resumed = keepable ? continuations.Take(request.ResumeOf, DateTimeOffset.UtcNow) : null;
    // Resumed = the CLI really continues that run's conversation (the server trusts a recovered approval only then).
    string[] resumeArgs = argsEnv is null ? AgentOs.RemoteAgent.RunContinuation.ResumeArgs(cmd, resumed) : [];
    args = [.. args, .. resumeArgs];

    // Every CLI run starts in its OWN empty directory — never the runner's current directory, which is usually
    // a checkout of something else (the agent once saw "file access limited to D:\Github\AgentOs").
    var customWorkRoot = Environment.GetEnvironmentVariable("REMOTE_AGENT_WORKROOT");
    var workRoot = customWorkRoot ?? AgentOs.RemoteAgent.ScopedAutonomy.DefaultRoot();
    var runDir = resumed?.Folder ?? AgentOs.RemoteAgent.ScopedAutonomy.CreateRunDirectory(workRoot, request.Id);
    var keepRun = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REMOTE_AGENT_KEEP_RUNS"));
    // A scoped claude run's writes stay in its folder: a PreToolUse hook checks every shell / file-tool call (ScopedWriteGuard.cs).
    // The same hook also approves writes to the project's skills (.claude/skills — a protected path claude -p can't ask about).
    var guarded = AgentOs.RemoteAgent.ScopedWriteGuard.Guards(scoped, yolo, argsEnv is not null, cmd);
    string? guardSettings = null;
    string? guardLedger = null;
    // The run's own temp folder (TEMP / TMP / TMPDIR of the CLI): beside the run folder — the agent clones into the run
    // folder, which must start empty — and removed with it.
    var runTemp = guarded ? AgentOs.RemoteAgent.ScopedWriteGuard.TempFolderFor(runDir) : null;
    var runStartedUtc = DateTime.UtcNow;
    // What the run leaves behind goes when it ends (RunCleanup.cs): its processes, its Aspire app's containers, and
    // anything it put next to the run folders.
    var cleanup = AgentOs.RemoteAgent.CleanupOptions.FromSetting(
        Environment.GetEnvironmentVariable("REMOTE_AGENT_KEEP_CONTAINERS"), Environment.GetEnvironmentVariable("REMOTE_AGENT_KEEP_VOLUMES"));
    void Log(string line) => Console.WriteLine($"[agent] {request.Id}: {line}");
    AgentOs.RemoteAgent.ProcessJob? job = null;
    // Set when this run's reply looked unfinished: its folder is kept for one follow-up instead of deleted. A follow-up
    // itself is never kept — one attempt.
    var park = false;
    string? parkSession = null;
    var parkContextFull = false;
    IReadOnlyList<AgentOs.RemoteAgent.CliModelTokens>? parkUsed = null;

    var prompt = (string.IsNullOrEmpty(request.SystemPrompt)
        ? request.UserPrompt
        : request.SystemPrompt + "\n\n" + request.UserPrompt) + AgentOs.RemoteAgent.TestData.PromptNote(data);

    AgentOs.RemoteAgent.RunsRootWatch.Shared.Begin(DateTime.UtcNow);
    try
    {
        // Ticket files (ADR-0015) land in <run dir>/.agentos/files BEFORE the CLI starts; a refused one fails the run.
        if (request.Files is { Count: > 0 } files)
        {
            Console.WriteLine($"[agent] {request.Id}: {AgentOs.RemoteAgent.RunFiles.Describe(files)}");
            if (await AgentOs.RemoteAgent.RunFiles.WriteAllAsync(runDir, files, (i, offset) => readFile(request.Id, i, offset)).ConfigureAwait(false) is { } refused)
            {
                return new RemoteExecResult(request.Id, false, string.Empty, "Couldn't receive the files attached to this ticket: " + refused);
            }
            // The one way the agent may copy them into its checkout (the scoped rules allow exactly this script).
            AgentOs.RemoteAgent.RunFiles.WriteCopyHelper(runDir);
        }

        if (guarded)
        {
            var settingsFolder = AgentOs.RemoteAgent.ScopedWriteGuard.SettingsFolder();
            guardSettings = AgentOs.RemoteAgent.ScopedWriteGuard.WriteSettings(
                settingsFolder, runDir, AgentOs.RemoteAgent.ScopedWriteGuard.CurrentGuardCommand());
            guardLedger = AgentOs.RemoteAgent.ScopedWriteGuard.LedgerPath(settingsFolder, runDir);
            Directory.CreateDirectory(runTemp!);
            args = [.. args, "--settings", guardSettings];
        }

        var psi = new ProcessStartInfo(ResolveExecutable(cmd))
        {
            RedirectStandardInput = profile.PromptViaStdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = runDir,
            // UTF-8 both ways. The default is the console code page (cp437/1252 on Windows): a Vietnamese ticket reached
            // the agent garbled and its answer came back as "Ä^PÄƒng kÃ½" instead of "Đăng ký" in the pull request.
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        foreach (var (name, path) in data)
        {
            psi.Environment[name] = path;
        }
        if (guarded)
        {
            psi.Environment[AgentOs.RemoteAgent.ScopedWriteGuard.RunDirVariable] = runDir;
            psi.Environment[AgentOs.RemoteAgent.ScopedWriteGuard.RunTempVariable] = runTemp;
            psi.Environment[AgentOs.RemoteAgent.ScopedWriteGuard.LedgerVariable] = guardLedger;
            // Temp files of the run (a test log, Git Bash's /tmp) land in the run's own temp folder and go with it.
            psi.Environment["TEMP"] = runTemp;
            psi.Environment["TMP"] = runTemp;
            psi.Environment["TMPDIR"] = runTemp;
        }
        // Claude reads the prompt from stdin (`claude -p`); Codex takes it as a positional arg (`codex exec "<prompt>"`).
        if (!profile.PromptViaStdin)
        {
            psi.ArgumentList.Add(prompt);
        }

        Console.WriteLine($"[agent] cli={cli} cmd={cmd} prompt={(profile.PromptViaStdin ? "stdin" : "arg")} autonomy={permissions} model={(modelFlags.Length > 0 ? modelFlags[^1] : "cli default")} dir={runDir}");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{cmd}'. Is the {cli} CLI installed and on PATH?");
        // Whatever the run starts in the background (dev servers, test hosts, an Aspire AppHost) ends with it — see
        // ProcessJob.cs; sampled every few seconds so the cleanup knows which containers this run's AppHost created.
        var runJob = job = AgentOs.RemoteAgent.ProcessJob.Create();
        runJob.Add(process);
        // DisposeAsync waits for a tick in progress, so no sample races the cleanup.
        await using var sampler = new Timer(_ => runJob.Sample(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
        RunningCli[request.Id] = process;

        if (profile.PromptViaStdin)
        {
            await process.StandardInput.WriteAsync(prompt).ConfigureAwait(false);
            process.StandardInput.Close();
        }

        // stderr drains concurrently: reading it only after stdout ends can deadlock a chatty CLI on a full pipe.
        var stderrTask = process.StandardError.ReadToEndAsync();
        string stdout;
        if (streaming)
        {
            // One JSON event per line: report each new plain step as it happens, ship the tool calls in batches (evidence),
            // keep the closing result.
            AgentOs.RemoteAgent.CliProgress.Result? final = null;
            string? lastStep = null;
            var mainModels = new List<string>();
            var raw = new System.Text.StringBuilder();
            var toolCalls = new AgentOs.RemoteAgent.CliToolCalls(DateTimeOffset.UtcNow);
            try
            {
                while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    var ev = AgentOs.RemoteAgent.CliProgress.Read(line);
                    var now = DateTimeOffset.UtcNow;
                    toolCalls.Observe(ev, now);
                    if (ev.Model is { } model && (mainModels.Count == 0 || mainModels[^1] != model)) { mainModels.Add(model); }
                    if (ev.Final is { } result) { final = result; }
                    else if (raw.Length < 64 * 1024) { raw.AppendLine(line); }
                    if (ev.Step is { } step && step != lastStep)
                    {
                        lastStep = step;
                        await report(request.Id, step).ConfigureAwait(false);
                    }
                    if (toolCalls.ShouldFlush(now))
                    {
                        await reportTools(request.Id, permissions, toolCalls.Take(now)).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                // Before CompleteRequest — and after a Stop, which ends the stream: whatever the CLI did is reported.
                if (toolCalls.Complete(DateTimeOffset.UtcNow) is { Count: > 0 } last)
                {
                    await reportTools(request.Id, permissions, last).ConfigureAwait(false);
                }
            }
            var streamErr = await stderrTask.ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (final is not null)
            {
                // Metrics first: the CLI's own usage travels back, so the server shows real tokens and the models that really
                // ran, not an estimate and the model it asked for.
                var sessionModels = AgentOs.RemoteAgent.CliModelUsage.Read(final.ModelUsage, mainModels);
                var models = AgentOs.RemoteAgent.CliModelUsage.Since(sessionModels, resumeArgs.Length > 0 ? resumed?.Used : null);
                var used = AgentOs.RemoteAgent.CliModelUsage.Total(models) ?? final.Tokens();
                if (models.Count > 0) { Console.WriteLine($"[agent] {request.Id}: ran on {string.Join(", ", models.Select(m => m.Model))}"); }
                // A run with hands that stopped short (turn or context limit) may have done real work: it is reported as
                // a reply without its answer, so the server asks for the answer instead of discarding the work.
                var stoppedShort = keepable && AgentOs.RemoteAgent.RunContinuation.StoppedShort(final);
                if (keepable && resumed is null && (stoppedShort || (!final.IsError && AgentOs.RemoteAgent.RunContinuation.LooksUnfinished(final.Text))))
                {
                    park = true;
                    parkSession = final.SessionId;
                    parkContextFull = AgentOs.RemoteAgent.RunContinuation.ContextFull(final);
                    parkUsed = sessionModels;
                }
                return await WithUploadsAsync((stoppedShort
                    ? new RemoteExecResult(request.Id, true,
                        (final.IsError ? AgentOs.RemoteAgent.RunContinuation.StoppedNote(final)
                            : (final.Text.Trim() + "\n\n" + AgentOs.RemoteAgent.RunContinuation.StoppedNote(final)).Trim()), null)
                    : final.IsError
                    ? new RemoteExecResult(request.Id, false, string.Empty, final.Text.Length > 0 ? final.Text : streamErr.Trim())
                    : new RemoteExecResult(request.Id, true, final.Text.Trim(), null)) with
                {
                    InputTokens = used?.Input,
                    OutputTokens = used?.Output,
                    CacheReadTokens = used?.CacheRead,
                    CacheWriteTokens = used?.CacheWrite,
                    ReasoningTokens = used?.Reasoning,
                    Models = models.Count > 0 ? models : null,
                }).ConfigureAwait(false);
            }
            // No result event (killed by Stop, crashed, not logged in): fall through to the exit-code report.
            stdout = raw.ToString();
        }
        else
        {
            stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode == 0)
        {
            park = keepable && resumed is null && AgentOs.RemoteAgent.RunContinuation.LooksUnfinished(stdout);
            return await WithUploadsAsync(new RemoteExecResult(request.Id, true, stdout.Trim(), null)).ConfigureAwait(false);
        }

        // CLI agents routinely print the reason on STDOUT and exit non-zero (claude's
        // "Not logged in · Please run /login" is the case that matters most here), so reporting only
        // stderr produced a bare "exit 1: " and hid the one line that says what to do about it.
        var detail = stderr.Trim();
        if (detail.Length == 0) { detail = stdout.Trim(); }
        return new RemoteExecResult(request.Id, false, string.Empty, $"exit {process.ExitCode}: {detail}");
    }
    catch (System.ComponentModel.Win32Exception ex) { return new RemoteExecResult(request.Id, false, string.Empty, ex.Message); }
    catch (System.IO.IOException ex) { return new RemoteExecResult(request.Id, false, string.Empty, ex.Message); }
    catch (InvalidOperationException ex) { return new RemoteExecResult(request.Id, false, string.Empty, ex.Message); }
    catch (TimeoutException ex) { return new RemoteExecResult(request.Id, false, string.Empty, ex.Message); }
    catch (Microsoft.AspNetCore.SignalR.HubException ex) { return new RemoteExecResult(request.Id, false, string.Empty, ex.Message); }
    catch (UnauthorizedAccessException ex) { return new RemoteExecResult(request.Id, false, string.Empty, ex.Message); }
    finally
    {
        RunningCli.TryRemove(request.Id, out _);
        // Ok, failed, stopped or timed out: the run's processes and its app's containers go before its folder does.
        if (job is not null)
        {
            try { await AgentOs.RemoteAgent.RunCleanup.EndAsync(job, Docker, cleanup, Log, runStartedUtc).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log("cleanup failed: " + ex.Message); }
        }
        foreach (var file in (string?[])[guardSettings, guardLedger])
        {
            if (file is null) { continue; }
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _ = ex; } // the temp folder's own cleanup
        }
        if (runTemp is not null) { AgentOs.RemoteAgent.ScopedAutonomy.TryDelete(runTemp); }
        if (park && !keepRun)
        {
            AgentOs.RemoteAgent.RunContinuation.Mark(runDir);
            continuations.Park(request.Id, runDir, parkSession, parkContextFull, DateTimeOffset.UtcNow, parkUsed);
        }
        else if (!keepRun) { AgentOs.RemoteAgent.ScopedAutonomy.TryDelete(runDir); }
        // Defence in depth: what a run put next to the run folders goes when the last run in flight ends.
        AgentOs.RemoteAgent.RunsRootWatch.Shared.End(workRoot, remove: customWorkRoot is null, Log);
    }

    // Design gate (ADR-0016): a run asked for screenshots sends the images its agent listed back to the server — checked
    // here (RunUploads) and again piece by piece there — before the run folder goes. Never fails the run itself. Every
    // successful reply passes through here — a "stopped short" one and a follow-up's too — so it also carries whether
    // this run continued an earlier one's session.
    async Task<RemoteExecResult> WithUploadsAsync(RemoteExecResult result)
    {
        result = result with { Resumed = resumeArgs.Length > 0 };
        if (!result.Ok || request.Collect is not { } collect) { return result; }
        try
        {
            var candidates = AgentOs.RemoteAgent.RunUploads.Candidates(runDir, AgentOs.RemoteAgent.RunUploads.ListedPaths(result.Content));
            var outcome = await AgentOs.RemoteAgent.RunUploads.SendAsync(runDir, candidates, collect, chunk => upload(request.Id, chunk)).ConfigureAwait(false);
            foreach (var why in outcome.Problems) { Console.WriteLine($"[agent] {request.Id}: not sent back — {why}"); }
            Console.WriteLine($"[agent] {request.Id}: sent back {outcome.Sent.Count} screenshot(s)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.AspNetCore.SignalR.HubException)
        {
            Console.WriteLine($"[agent] {request.Id}: couldn't send the screenshots back: {ex.Message}");
        }
        return result;
    }
}

// Resolve a bare command name to something CreateProcess can actually launch.
//
// Windows only: with UseShellExecute = false, .NET does NOT apply PATHEXT, so ProcessStartInfo("claude")
// throws Win32Exception "The system cannot find the file specified" — npm installs the CLI as
// claude.cmd / claude.ps1 (plus an extensionless shell script for Git Bash), never claude.exe. That made
// the default profile unusable on Windows: the runner connected, received Execute, and failed on every
// dispatch. Probing PATH with PATHEXT reproduces what a shell would have done. A rooted or already-
// extensioned path is returned untouched, and an unresolved name is returned as-is so the original
// Win32Exception still surfaces with its normal message.
static string ResolveExecutable(string command)
{
    if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || Path.IsPathRooted(command))
    {
        return command;
    }

    var extensions = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                 .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        foreach (var ext in extensions)
        {
            var candidate = Path.Join(dir, command + ext);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    return command;
}

// Built-in CLI-agent profiles. REMOTE_AGENT_CMD / REMOTE_AGENT_ARGS still override command + flags.
static CliProfile ResolveProfile(string cli) => cli.ToUpperInvariant() switch
{
    "CODEX" => new CliProfile("codex", PromptViaStdin: false, DefaultArgs: ["exec"], AutoArgs: ["--full-auto"]),
    "CLAUDE" or "CLAUDE-CODE" or "" => new CliProfile("claude", PromptViaStdin: true, DefaultArgs: ["-p"], AutoArgs: ["--dangerously-skip-permissions"]),
    // Unknown name: treat it as the command, claude-style (prompt on stdin).
    _ => new CliProfile(cli, PromptViaStdin: true, DefaultArgs: ["-p"], AutoArgs: ["--dangerously-skip-permissions"]),
};

// ── M4: execute a single tool call (shell command) ──────────────────────────────────────────────

// Ask the person at the console. Serialized (one prompt at a time); 60 s, default deny; "a" approves the exact
// command for the rest of this runner session. No interactive console → deny.
async Task<bool> ApproveAsync(string command, string reason)
{
    if (approvedForSession.Contains(command)) { return true; }
    if (Console.IsInputRedirected || !Environment.UserInteractive)
    {
        Console.WriteLine($"[agent] DENIED (no console to approve; {reason}): {command}");
        return false;
    }
    await approvalGate.WaitAsync().ConfigureAwait(false);
    try
    {
        Console.WriteLine($"[agent] The server asks to run a command that needs approval ({reason}):");
        Console.WriteLine($"          {command}");
        Console.Write("[agent] Allow? [y]es / [a]lways this session / [N]o (60 s): ");
        var read = Task.Run(Console.ReadLine);
        // WaitAsync (not WhenAny + Task.Delay) so no timer outlives an early answer (CA2027).
        string? answer;
        try
        {
            answer = (await read.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false))?.Trim().ToLowerInvariant();
        }
        catch (TimeoutException)
        {
            answer = null;
        }
        Console.WriteLine();
        if (answer == "a") { approvedForSession.Add(command); return true; }
        return answer == "y";
    }
    finally
    {
        approvalGate.Release();
    }
}

static async Task<RunnerToolResult> ExecuteToolAsync(
    RunnerToolCall call, AgentOs.RemoteAgent.RunnerCommandPolicy policy, TimeSpan timeout, Func<string, string, Task<bool>> approve)
{
    AgentOs.RemoteAgent.ProcessJob? job = null;
    var startedUtc = DateTime.UtcNow;
    try
    {
        if (!string.Equals(call.ToolName, "shell", StringComparison.OrdinalIgnoreCase))
        {
            return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty,
                $"Unknown tool '{call.ToolName}'. Supported: shell.");
        }

        using var doc = JsonDocument.Parse(call.JsonInput);
        var root = doc.RootElement;

        var command = root.GetProperty("command").GetString()
            ?? throw new InvalidOperationException("Missing 'command' in tool input.");

        if (policy.Check(command) is { } needsApproval && !await approve(command, needsApproval).ConfigureAwait(false))
        {
            return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty,
                $"Refused by the runner: {needsApproval}. Approve it at the runner console, or add it to REMOTE_AGENT_ALLOW.");
        }

        string? workingDir = null;
        if (root.TryGetProperty("working_dir", out var wdProp))
        {
            workingDir = wdProp.GetString();
        }

        // Use the OS shell to handle quoting, pipes, and redirections correctly.
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var shell = isWindows ? "cmd.exe" : "sh";
        var shellFlag = isWindows ? "/c" : "-c";

        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(shellFlag);
        psi.ArgumentList.Add(command);
        if (!string.IsNullOrEmpty(workingDir))
        {
            psi.WorkingDirectory = workingDir;
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start shell process.");
        var toolJob = job = AgentOs.RemoteAgent.ProcessJob.Create();
        toolJob.Add(process);
        // DisposeAsync waits for a tick in progress, so no sample races the cleanup.
        await using var sampler = new Timer(_ => toolJob.Sample(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using (var deadline = new CancellationTokenSource(timeout))
        {
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Runaway command: kill the whole tree (a shell's children too), report, never hang the session.
                process.Kill(entireProcessTree: true);
                return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty,
                    $"Timed out after {timeout.TotalSeconds:0} s — the process tree was killed.");
            }
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        // Cap output to avoid flooding the server with huge build logs.
        var combined = string.IsNullOrEmpty(stderr)
            ? stdout
            : stdout + "\n[stderr]\n" + stderr;

        if (combined.Length > MaxOutputBytes)
        {
            combined = combined[..MaxOutputBytes] + $"\n[output truncated at {MaxOutputBytes / 1024} KB]";
        }

        var ok = process.ExitCode == 0;
        return new RunnerToolResult(
            call.RequestId,
            call.ToolCallId,
            ok,
            combined.Trim(),
            ok ? null : $"exit {process.ExitCode}");
    }
    catch (System.ComponentModel.Win32Exception ex) { return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty, ex.Message); }
    catch (System.IO.IOException ex) { return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty, ex.Message); }
    catch (InvalidOperationException ex) { return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty, ex.Message); }
    catch (TimeoutException ex) { return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty, ex.Message); }
    catch (JsonException ex) { return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty, ex.Message); }
    finally
    {
        // Like a CLI run: what the command left running, and its Aspire app's containers, go (RunCleanup.cs).
        if (job is not null)
        {
            try
            {
                await AgentOs.RemoteAgent.RunCleanup.EndAsync(job, Docker,
                    AgentOs.RemoteAgent.CleanupOptions.FromSetting(
                        Environment.GetEnvironmentVariable("REMOTE_AGENT_KEEP_CONTAINERS"), Environment.GetEnvironmentVariable("REMOTE_AGENT_KEEP_VOLUMES")),
                    line => Console.WriteLine($"[agent] {call.ToolCallId}: {line}"), startedUtc).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Console.WriteLine($"[agent] {call.ToolCallId}: cleanup failed: {ex.Message}"); }
        }
    }
}

// Ticket files (ADR-0015): one piece of a file of the request this computer is running. The server answers only the
// connection the request was sent to.
async Task<AgentOs.RemoteAgent.RunFiles.Chunk?> ReadRunFileAsync(string requestId, int index, long offset) =>
    await connection.InvokeAsync<AgentOs.RemoteAgent.RunFiles.Chunk?>("ReadRunFile", requestId, index, offset).ConfigureAwait(false);

// Design gate (ADR-0016): one piece of a screenshot sent back for the request this computer ran. The server hears only
// the connection the request was sent to; null = accepted, else why it was refused.
async Task<string?> UploadRunFileAsync(string requestId, AgentOs.Domain.Files.RunUploadChunk chunk) =>
    await connection.InvokeAsync<string?>("UploadRunFile", requestId, chunk).ConfigureAwait(false);

// "write_files" — the server-driven path: put the ticket's files in a fresh folder under the work root and say where.
static async Task<RunnerToolResult> WriteFilesToolAsync(RunnerToolCall call, Func<string, int, long, Task<AgentOs.RemoteAgent.RunFiles.Chunk?>> readFile)
{
    string? dir = null;
    try
    {
        var input = JsonSerializer.Deserialize<WriteFilesInput>(call.JsonInput, ToolJson);
        var files = input?.Files ?? [];
        dir = AgentOs.RemoteAgent.ScopedAutonomy.CreateRunDirectory(
            Environment.GetEnvironmentVariable("REMOTE_AGENT_WORKROOT") ?? AgentOs.RemoteAgent.ScopedAutonomy.DefaultRoot(),
            "files-" + call.ToolCallId);
        Console.WriteLine($"[agent] {call.ToolCallId}: {AgentOs.RemoteAgent.RunFiles.Describe(files)} in {dir}");
        if (await AgentOs.RemoteAgent.RunFiles.WriteAllAsync(dir, files, (i, offset) => readFile(call.RequestId, i, offset)).ConfigureAwait(false) is { } refused)
        {
            AgentOs.RemoteAgent.ScopedAutonomy.TryDelete(dir);
            return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty, refused);
        }
        return new RunnerToolResult(call.RequestId, call.ToolCallId, true, dir, null);
    }
    catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException
                               or Microsoft.AspNetCore.SignalR.HubException)
    {
        if (dir is not null) { AgentOs.RemoteAgent.ScopedAutonomy.TryDelete(dir); }
        return new RunnerToolResult(call.RequestId, call.ToolCallId, false, string.Empty, ex.Message);
    }
}

// Best effort: a lost progress line only means the Board shows the previous step a little longer.
async Task ReportProgressAsync(string requestId, string step)
{
    try { await connection.SendAsync("ReportProgress", requestId, step).ConfigureAwait(false); }
    catch (Exception ex) when (ex is InvalidOperationException or IOException) { _ = ex; }
}

// Evidence of the tool calls a CLI run made (the server records them). Best effort for the run — a lost batch never fails
// the work, and NO send failure may end the caller's stdout read loop (the CLI would block on a full pipe) — but never
// silent: the console says how many calls could not be reported. Sent in messages of at most 200 calls, the most the
// server accepts in one batch, so a closing line with hundreds of permission_denials is not cut.
async Task ReportToolCallsAsync(string requestId, string permissions, IReadOnlyList<AgentOs.RemoteAgent.RunnerToolEvent> calls)
{
    if (calls.Count == 0) { return; }
    foreach (var message in AgentOs.RemoteAgent.CliToolCalls.Messages(calls))
    {
        try { await connection.SendAsync("ReportToolCalls", requestId, permissions, message).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[agent] {requestId}: {message.Count} tool call(s) could not be reported to the server: {ex.Message}");
        }
    }
}

// Best effort as well: a lost preview report leaves the Board on the previous state until the next one.
async Task ReportPreviewAsync(string previewId, string state, string? message)
{
    try { await connection.SendAsync("ReportPreview", previewId, state, message).ConfigureAwait(false); }
    catch (Exception ex) when (ex is InvalidOperationException or IOException) { _ = ex; }
}

// The previews this runner runs (also those re-attached after a restart) and the ones it found gone — on every
// (re)connect, so the server re-attaches them to their Board cards. Best effort: the next reconnect sends it again.
async Task AnnouncePreviewsAsync()
{
    var (running, gone) = previews.Announcements();
    try { await connection.SendAsync("AnnouncePreviews", running, gone).ConfigureAwait(false); }
    catch (Exception ex) when (ex is InvalidOperationException or IOException) { _ = ex; }
}

// CLI runs in flight, by request id — what a "Cancel" from the server kills.
internal static partial class Program
{
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Process> RunningCli = new(StringComparer.Ordinal);

    // Every pipe to and from a CLI is UTF-8 without a BOM (a BOM on stdin would reach the model as a stray character).
    internal static readonly System.Text.Encoding Utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    // The docker CLI the end-of-run cleanup asks for the containers a run's Aspire app left (RunCleanup.cs).
    internal static readonly AgentOs.RemoteAgent.IDockerCli Docker = new AgentOs.RemoteAgent.DockerCli();

    // Requests stopped while they waited for a CLI slot — skipped instead of started.
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> CancelledBeforeStart = new(StringComparer.Ordinal);

    // A tool call's JSON input is serialized by the server with default (PascalCase) names.
    internal static readonly JsonSerializerOptions ToolJson = new() { PropertyNameCaseInsensitive = true };
}

// ── DTOs — must match the server's shapes ───────────────────────────────────────────────────────

internal sealed record RemoteExecRequest(string Id, string SystemPrompt, string UserPrompt, string Model, string? Cli = null, string? Autonomy = null,
    IReadOnlyList<AgentOs.RemoteAgent.RunFiles.Entry>? Files = null, AgentOs.RemoteAgent.RunUploads.Limits? Collect = null, string? ResumeOf = null);
internal sealed record WriteFilesInput(IReadOnlyList<AgentOs.RemoteAgent.RunFiles.Entry>? Files);
internal sealed record RemoteExecResult(string Id, bool Ok, string Content, string? Error)
{
    // Real usage reported by the CLI (cache reads/writes are a subset of the input); null = not reported.
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public int? CacheReadTokens { get; init; }
    public int? CacheWriteTokens { get; init; }
    public int? ReasoningTokens { get; init; }
    // The models that did the work, the main one first (CliModelUsage.cs); null = the CLI didn't say.
    public IReadOnlyList<AgentOs.RemoteAgent.CliModelTokens>? Models { get; init; }
    // This run continued an earlier one's CLI session (`--resume <id>` in its kept folder) — not a fresh conversation.
    public bool Resumed { get; init; }
}
internal sealed record RunnerToolCall(string RequestId, string ToolCallId, string ToolName, string JsonInput);
internal sealed record RunnerToolResult(string RequestId, string ToolCallId, bool Ok, string JsonOutput, string? Error);

// How to invoke one subscription CLI agent: the command, whether the prompt goes to stdin or as a
// positional arg, the default flags, and the extra "autonomous" flags appended when REMOTE_AGENT_YOLO
// is set (the "Run on my machine" opt-in that lets the CLI run tools non-interactively on this box).
internal sealed record CliProfile(string Command, bool PromptViaStdin, string[] DefaultArgs, string[] AutoArgs);
