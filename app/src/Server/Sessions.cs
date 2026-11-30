using System.Collections.Concurrent;
using System.Security.Cryptography;
using ServidorClock.Core;

namespace ServidorClock.Server;

/// <summary>Sessões do painel: um código aleatório num cookie, que expira depois de 30 minutos sem uso.</summary>
public sealed class SessionStore
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    private sealed record Session(string User, DateTime LastSeenUtc);

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly IClock _clock;

    public SessionStore(IClock clock) => _clock = clock;

    public string Create(string user)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        _sessions[token] = new Session(user, _clock.UtcNow);
        return token;
    }

    public string? Validate(string? token)
    {
        if (string.IsNullOrEmpty(token) || !_sessions.TryGetValue(token, out var s)) return null;
        var now = _clock.UtcNow;
        if (now - s.LastSeenUtc > IdleTimeout)
        {
            _sessions.TryRemove(token, out _);
            return null;
        }
        _sessions[token] = s with { LastSeenUtc = now };
        return s.User;
    }

    public void Remove(string? token)
    {
        if (!string.IsNullOrEmpty(token)) _sessions.TryRemove(token, out _);
    }
}

public sealed class SyncStatus
{
    public DateTime? LastRunUtc { get; set; }
    public SyncResult? LastResult { get; set; }
    public string? LastError { get; set; }
}
