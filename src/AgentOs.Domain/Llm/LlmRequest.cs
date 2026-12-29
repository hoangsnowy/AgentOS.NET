// AgentOs.Domain/Llm/LlmRequest.cs
// Sprint 1 — LLM Gateway contract (request side).

namespace AgentOs.Domain.Llm;

/// <summary>
/// Request passed into <see cref="ILlmClient.SendAsync(LlmRequest, System.Threading.CancellationToken)"/>.
/// This is a provider-neutral DTO — <see cref="ILlmClient"/> maps it to the Anthropic / Azure OpenAI shape.
/// </summary>
/// <param name="SystemPrompt">System / role prompt applied to the agent. Must not be null but may be empty.</param>
/// <param name="UserPrompt">User prompt. Required, non-empty.</param>
/// <param name="Model">Model name (for example "claude-sonnet-4-20250514", "gpt-4.1"). Required.</param>
/// <param name="Temperature">Sampling temperature. Default 0 (deterministic).</param>
/// <param name="MaxTokens">Output token limit. Default 4096.</param>
/// <param name="JsonSchema">JSON schema (optional) for structured output. Null = free-form text.</param>
/// <param name="Tools">
/// Optional tool names the agent is allowed to invoke during this call. The gateway resolves each
/// name via the configured <see cref="AgentOs.Domain.Tools.IToolRegistry"/>, exposes the tool to
/// the provider (Anthropic/OpenAI/MCP), and runs the tool-call loop transparently before returning
/// the final <see cref="LlmResponse"/>. Null/empty = no tools available for this call. Names that
/// aren't registered are silently dropped — the orchestrator never sends an unresolved tool to the
/// model.
/// </param>
/// <param name="Timeout">
/// Optional per-request timeout hint. Provider-neutral: the HTTP-backed clients (Claude / Azure)
/// rely on their own SDK timeouts and ignore this, but <c>RemoteAgentLlmClient</c> honours it as the
/// dispatch deadline — a single agentic CLI run on a paired dev machine (clone → build → test → push)
/// far outlasts the default 120s, so the caller raises it for that path. Null = provider default.
/// </param>
/// <param name="Cli">
/// Optional CLI-agent profile hint (e.g. <c>"claude"</c>, <c>"codex"</c>). Only <c>RemoteAgentLlmClient</c>
/// honours it — it tells the paired runner which subscription CLI to invoke (Claude Code vs OpenAI Codex),
/// so the run uses the member's flat monthly subscription instead of metered API tokens. Null = the
/// runner's configured default. Ignored by the HTTP-backed providers.
/// </param>
public sealed record LlmRequest(
    string SystemPrompt,
    string UserPrompt,
    string Model,
    double Temperature = 0.0,
    int MaxTokens = 4096,
    string? JsonSchema = null,
    System.Collections.Generic.IReadOnlyList<string>? Tools = null,
    System.TimeSpan? Timeout = null,
    string? Cli = null)
{
    /// <summary>
    /// Deadline for one specialist answer (a spec, a ticket split, a review) on a paired computer: a CLI answer takes a
    /// minute or two, more on a busy machine — and a thinking model doing real Coding work in the Workflow pipeline
    /// took over 5 minutes, so the old 5-minute cap killed it mid-answer (lab, 2026-11-04). The default of the
    /// `Agents:AnswerTimeoutMinutes` setting; agents read the tenant's value per call.
    /// </summary>
    public static readonly System.TimeSpan AgentAnswerTimeout = System.TimeSpan.FromMinutes(15);

    /// <summary>
    /// Optional canonical agent role behind this request (<c>"Requirement"</c>/<c>"Coding"</c>/<c>"Testing"</c>/
    /// <c>"Qa"</c>), set by the specialist agents. Lets a provider identify the agent WITHOUT parsing the system
    /// prompt — the offline provider uses it so canned-output routing survives a tenant prompt override that
    /// rewords the prompt's opening line. Null for raw/ad-hoc calls.
    /// </summary>
    public string? AgentRole { get; init; }

    /// <summary>
    /// What a paired-runner CLI agent may do on the member's machine for this request: <c>null</c> = answer only
    /// (no file or shell tools — every text-generating agent), <see cref="WorkspaceAutonomy.Scoped"/> = clone, edit,
    /// build, test and push inside a fresh directory made for this run (issue-work "Run on my machine"). Only
    /// <c>RemoteAgentLlmClient</c> honours it; the runner applies it unless its owner switched scoped runs off.
    /// </summary>
    public string? Autonomy { get; init; }

    /// <summary>
    /// Optional live progress: a paired-runner CLI run reports the plain step it is on (a
    /// <see cref="AgentOs.Domain.Sessions.TaskSteps"/> key, e.g. <c>"testing"</c>) as it happens. Only
    /// <c>RemoteAgentLlmClient</c> raises it; other providers ignore it.
    /// </summary>
    public System.IProgress<string>? Progress { get; init; }

    /// <summary>
    /// Ticket files sent with this run (ADR-0015): the paired runner writes them under
    /// <c>&lt;run dir&gt;/<see cref="AgentOs.Domain.Files.RunFile.Folder"/>/&lt;path&gt;</c> before the CLI starts. Only
    /// <c>RemoteAgentLlmClient</c> honours it; other providers ignore it (their prompt then carries no file section).
    /// </summary>
    public System.Collections.Generic.IReadOnlyList<AgentOs.Domain.Files.RunFile>? Files { get; init; }

    /// <summary>
    /// Images sent with the user prompt (multimodal) — the Designer agent's screenshots (ADR-0016). The HTTP-backed
    /// providers attach them as image content after the text; <c>RemoteAgentLlmClient</c> can't carry them (the member's
    /// CLI reads files instead), so a caller checks <see cref="LlmImage.Carries"/> and falls back to <see cref="Files"/>.
    /// </summary>
    public System.Collections.Generic.IReadOnlyList<LlmImage>? Images { get; init; }

    /// <summary>
    /// Files the paired runner sends back after the run (ADR-0016 — the Testing agent's screenshots): it uploads the image
    /// files the agent listed in its reply, path-checked and size-capped, and the server stores them in the tenant's file
    /// store under <see cref="RunUploadTarget.ScopeKey"/> (never into git). Only <c>RemoteAgentLlmClient</c> honours it.
    /// </summary>
    public RunUploadTarget? Uploads { get; init; }

    /// <summary>
    /// Why this call is made, for metrics: null = the agent's own work; <see cref="LlmCallPurposes.ReplyRecovery"/> = asking a
    /// run that ended without its reply for it. Recorded with the call (<see cref="LlmCallRecord.Purpose"/>) so Insights
    /// can count it; providers ignore it.
    /// </summary>
    public string? Purpose { get; init; }

    /// <summary>
    /// Continue an earlier run instead of starting a fresh one: the <see cref="LlmResponse.Continuation"/> of that run's
    /// reply. Only <c>RemoteAgentLlmClient</c> honours it — the paired runner then works in that run's folder (and, for
    /// Claude Code, resumes its CLI session) when it still has them, else it starts fresh. Null = a fresh run.
    /// </summary>
    public string? ResumeOf { get; init; }

    /// <summary>
    /// Take the answer even when it breaks off or is a refusal (<see cref="LlmResponse.Stop"/> says so) instead of an
    /// <see cref="LlmIncompleteException"/>. For the connection test, which allows five tokens and only wants a sign of life.
    /// </summary>
    public bool AcceptIncomplete { get; init; }

    /// <summary>
    /// Validates required values. Throws <see cref="System.ArgumentException"/> if invalid.
    /// </summary>
    public void Validate()
    {
        ValidateAllowingNoModel();
        if (string.IsNullOrWhiteSpace(Model))
        {
            throw new System.ArgumentException("Model must not be null or whitespace.", nameof(Model));
        }
    }

    /// <summary>
    /// Validates required values but accepts an empty <see cref="Model"/>: a provider that chooses the model itself (a
    /// member's paired CLI runs its own default) accepts "no model chosen". Server providers resolve an empty model to
    /// their configured one and then call <see cref="Validate"/>.
    /// </summary>
    public void ValidateAllowingNoModel()
    {
        if (SystemPrompt is null)
        {
            throw new System.ArgumentException("SystemPrompt must not be null.", nameof(SystemPrompt));
        }

        if (string.IsNullOrWhiteSpace(UserPrompt))
        {
            throw new System.ArgumentException("UserPrompt must not be null or whitespace.", nameof(UserPrompt));
        }

        if (Temperature is < 0.0 or > 2.0)
        {
            throw new System.ArgumentException("Temperature must be in [0, 2].", nameof(Temperature));
        }

        if (MaxTokens <= 0)
        {
            throw new System.ArgumentException("MaxTokens must be positive.", nameof(MaxTokens));
        }
    }
}

/// <summary>An image sent with a prompt.</summary>
/// <param name="Name">What the prompt calls it ("Checkout · phone · dark").</param>
/// <param name="Data">The image bytes.</param>
/// <param name="MediaType"><c>image/png</c>, <c>image/jpeg</c> or <c>image/webp</c>.</param>
public sealed record LlmImage(string Name, byte[] Data, string MediaType)
{
    /// <summary>True when a provider sends images to the model itself: every HTTP-backed provider. A member's computer
    /// (<c>RemoteAgent</c>) runs a CLI that reads files from its run folder instead.</summary>
    public static bool Carries(string? provider) => !string.Equals(provider, "RemoteAgent", System.StringComparison.OrdinalIgnoreCase);
}

/// <summary>Where the files a runner sends back after a run are stored, and the caps on them.</summary>
/// <param name="ScopeKey">The scope in the tenant's file store (e.g. <c>DesignScope.For(…)</c>).</param>
/// <param name="Limits">How many files and bytes the run may send back.</param>
public sealed record RunUploadTarget(string ScopeKey, AgentOs.Domain.Files.RunCollect Limits)
{
    /// <summary>A folder inside the scope the files are stored under (e.g. one per repo of a multi-repo task); "" = the root.</summary>
    public string PathPrefix { get; init; } = string.Empty;
}
