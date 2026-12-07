namespace AgentsLight.Sources;

/// <summary>One Session as the strip needs it, independent of which agent produced it.</summary>
public sealed record AgentSession(
    string Agent,
    string Id,
    string Title,
    string State,
    long Since);

/// <summary>
/// A source of Sessions. Implementations are polled on a timer, so Poll must be
/// cheap and must never throw: one unreadable agent at one moment cannot be
/// allowed to take the whole strip down.
/// </summary>
public interface IAgentSource
{
    /// <summary>Short identifier, also used to pick the agent's icon.</summary>
    string Agent { get; }

    IEnumerable<AgentSession> Poll();
}
