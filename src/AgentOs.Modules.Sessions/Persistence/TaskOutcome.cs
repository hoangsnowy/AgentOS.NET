using System;

namespace AgentOs.Modules.Sessions.Persistence;

/// <summary>How one AI task ended: merged, or stuck waiting for a person.</summary>
/// <param name="SessionId">The task.</param>
/// <param name="FixRounds">How often its change was sent back.</param>
/// <param name="Merged">All its changes merged; false = it couldn't finish.</param>
public sealed record TaskOutcome(Guid SessionId, int FixRounds, bool Merged);
