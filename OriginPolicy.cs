namespace MusicQuizCompanion;

/// <summary>Decides which web pages and hosts may talk to the companion. Pure, so it is unit tested.</summary>
public static class OriginPolicy
{
    /// <summary>"HTTP://Localhost:3000/" becomes "http://localhost:3000". Returns null if it is not a plain http(s) origin.</summary>
    public static string? Normalize(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return null;
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var u)) return null;
        if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return null;
        if (u.AbsolutePath != "/" || !string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment) || !string.IsNullOrEmpty(u.UserInfo)) return null;
        return u.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }

    /// <summary>A browser always sends Origin on a WebSocket upgrade. Anything missing or not listed is refused.</summary>
    public static bool IsOriginAllowed(string? origin, IReadOnlyCollection<string> allowed)
    {
        var n = Normalize(origin);
        return n != null && allowed.Contains(n);
    }

    /// <summary>
    /// Defends against DNS rebinding: the Host header must be the loopback address with our port,
    /// not some other name that happens to resolve to 127.0.0.1.
    /// </summary>
    public static bool IsHostAllowed(string? host, int port)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim().ToLowerInvariant();
        return h == $"127.0.0.1:{port}" || h == $"localhost:{port}" || h == $"[::1]:{port}";
    }
}
