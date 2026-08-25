namespace Doover.Docker;

/// <summary>
/// A channel, plus the agent that owns it — the <c>(channel_name, agent_id)</c>
/// pair every channel-scoped device-agent request now carries.
/// <para>
/// A <c>null</c> <see cref="AgentId"/> means "the agent I am talking to". That
/// is what every caller written before cross-agent access existed means, and
/// pydoover omits the proto field entirely on that path, so such a request stays
/// byte-identical to one sent before the field existed. A <c>string</c> converts
/// implicitly, so own-channel call sites read exactly as they did.
/// </para>
/// <para>
/// A non-self agent id requires the device's token to hold a grant on that agent
/// (<c>ag:{agent_id}</c>) or channel (<c>ch:{agent_id}:{name}</c>); without one
/// the agent answers 403. Cross-agent aggregate <em>writes</em> are best-effort
/// at the agent — never persisted across a restart, never merged into its local
/// cache — because a remote aggregate is a read-through cache of the owning
/// agent's state rather than state this agent owns.
/// </para>
/// </summary>
public readonly record struct ChannelRef(string Name, ulong? AgentId = null)
{
    /// <summary>A channel on this device's own agent — what a bare string means.</summary>
    public static ChannelRef Own(string name) => new(name);

    /// <summary>
    /// A channel owned by another agent. Needs a token grant on that agent or
    /// channel, or the agent answers 403.
    /// </summary>
    public static ChannelRef OnAgent(string name, ulong agentId) => new(name, agentId);

    /// <summary>
    /// The cache key for this channel, namespaced by owning agent (pydoover
    /// <c>_channel_key</c>).
    /// <para>
    /// Own channels keep their bare name, so nothing about existing single-agent
    /// behaviour changes; another agent's channels are prefixed, so two agents
    /// with a channel of the same name never collide in the caches. Mirrors the
    /// device agent's own key scheme.
    /// </para>
    /// </summary>
    public string CacheKey => AgentId is { } agentId ? $"{agentId}:{Name}" : Name;

    public static implicit operator ChannelRef(string name) => new(name);

    public override string ToString() => CacheKey;
}
