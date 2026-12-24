using System.Security.Cryptography;

namespace AutoSourcarr.Core.Accounts;

/// <summary>
/// 0.6.1 (AUTH-7): what stands between the right password and the session when an account has two-factor sign-in.
/// A challenge is a random 256-bit token for one account, good for 5 minutes and for nothing but the second step:
/// it is not a session (no page or API call accepts it), it is spent by the right code, and it ends after 5 wrong
/// codes, so a new try needs the password again. Kept in memory only (a restart asks for the password again), by
/// fingerprint, and bounded.
/// </summary>
public sealed class LoginChallenges(Func<DateTimeOffset>? clock = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    public const int WrongCodes = 5, MaxOpen = 10_000;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, Entry> _open = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    private sealed class Entry { public required string AccountId; public required string Name; public required DateTimeOffset Expires; public int Wrong; }

    public string Issue(string accountId, string name)
    {
        var token = "asc_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = _clock();
        lock (_gate)
        {
            foreach (var key in _open.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray()) _open.Remove(key);
            // Only a right password opens one, so this is not reachable by guessing; the oldest go first.
            while (_open.Count >= MaxOpen) _open.Remove(_open.MinBy(pair => pair.Value.Expires).Key);
            _open[PasswordHashing.Fingerprint(token)] = new Entry { AccountId = accountId, Name = name, Expires = now + Lifetime };
        }
        return token;
    }

    /// <summary>The account (and the name it signed in with) a live challenge belongs to, or null.</summary>
    public (string AccountId, string Name)? Find(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return null;
        lock (_gate)
        {
            var key = PasswordHashing.Fingerprint(token);
            if (!_open.TryGetValue(key, out var entry)) return null;
            if (entry.Expires <= _clock()) { _open.Remove(key); return null; }
            return (entry.AccountId, entry.Name);
        }
    }

    /// <summary>A wrong code was entered; true when the challenge is still open (false: start again with the password).</summary>
    public bool Wrong(string token)
    {
        lock (_gate)
        {
            var key = PasswordHashing.Fingerprint(token);
            if (!_open.TryGetValue(key, out var entry)) return false;
            if (++entry.Wrong < WrongCodes) return true;
            _open.Remove(key);
            return false;
        }
    }

    /// <summary>The code was right: the challenge is spent.</summary>
    public void Spend(string token) { lock (_gate) _open.Remove(PasswordHashing.Fingerprint(token)); }

    public int Open { get { lock (_gate) return _open.Count; } }
}
