namespace AgentsLight.Sources;

/// <summary>One Session as the strip needs it, independent of which agent produced it.</summary>
public sealed record AgentSession(
    string Agent,
    string Id,
    string Title,
    string State,
    long Since)
{
    /// <summary>
    /// The directory the agent was working in. Used to reopen a conversation in the
    /// right place; empty when the record does not say.
    /// </summary>
    public string Cwd { get; init; } = "";

    /// <summary>
    /// The name the agent puts in the window title ("ai-title" in a Claude
    /// transcript). It is shorter than the prompt-derived title and is what the
    /// terminal actually shows, so it is the reliable way to find that window.
    /// </summary>
    public string WindowTitle { get; init; } = "";
}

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
