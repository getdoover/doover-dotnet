namespace Doover.Api;

/// <summary>
/// A manually-managed bearer token (pydoover <c>StaticTokenAuth</c> semantics:
/// set the token, send <c>Authorization: Bearer …</c>; <c>ensure_token</c> is a
/// no-op).
/// <para>
/// pydoover has a whole auth-client hierarchy (<c>pydoover/api/auth/</c>):
/// <c>~/.doover</c> profiles, refresh-token flows against auth.doover.com,
/// GitHub-OIDC exchange, and expiry-aware <c>ensure_token</c>. Processors never
/// need any of that — they are handed a short-lived JWT in the invocation event
/// and upgrade it via the subscription/schedule info endpoint — so this is
/// deliberately minimal.
/// </para>
/// </summary>
public sealed class BearerAuth
{
    private string? _token;

    public BearerAuth(string? token = null)
    {
        _token = token;
    }

    public string? Token
    {
        get => Volatile.Read(ref _token);
        set => Volatile.Write(ref _token, value);
    }

    /// <summary>The <c>Authorization</c> header value, if a token is set.</summary>
    public string? Authorization => Token is { } token ? $"Bearer {token}" : null;
}
