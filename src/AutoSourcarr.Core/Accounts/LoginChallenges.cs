using System.Security.Cryptography;

namespace AutoSourcarr.Core.Accounts;

/// <summary>
/// 0.6.1 (AUTH-7): what stands between the right password and the session when an account has two-factor sign-in.
/// A challenge is a random 256-bit token for one account, good for 5 minutes and for nothing but the second step:
/// it is not a session (no page or API call accepts it), it is spent by the right code, and it takes 5 codes at
/// most, so a new try needs the password again. Kept in memory only (a restart asks for the password again), by
/// fingerprint, and bounded.
/// 0.6.1 (audit a8): an attempt is reserved (<see cref="TryAttempt"/>) before its code is checked, under the lock, so
/// requests sent at once cannot all pass a count that is only raised afterwards; and the challenge carries the
/// account's session epoch of the moment the password was right, so a password change (or any other change of the
/// account's sign-in) in between makes it worthless.
/// </summary>
public sealed class LoginChallenges(Func<DateTimeOffset>? clock = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    /// <summary>Codes one challenge takes, right or wrong, whatever the number of requests sent at once.</summary>
    public const int Attempts = 5;
    public const int MaxOpen = 10_000;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, Entry> _open = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    private sealed class Entry { public required string AccountId; public required string Name; public required DateTimeOffset Expires; public long Epoch; public int Attempts; }

    public string Issue(string accountId, string name, long epoch = 0)
    {
        var token = "asc_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = _clock();
        lock (_gate)
        {
            foreach (var key in _open.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray()) _open.Remove(key);
            // Only a right password opens one, so this is not reachable by guessing; the oldest go first.
            while (_open.Count >= MaxOpen) _open.Remove(_open.MinBy(pair => pair.Value.Expires).Key);
            _open[PasswordHashing.Fingerprint(token)] = new Entry { AccountId = accountId, Name = name, Expires = now + Lifetime, Epoch = epoch };
        }
        return token;
    }

    /// <summary>The account (and the name it signed in with) a live challenge belongs to, or null.</summary>
    public (string AccountId, string Name, long Epoch)? Find(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return null;
        lock (_gate)
        {
            var key = PasswordHashing.Fingerprint(token);
            if (!_open.TryGetValue(key, out var entry)) return null;
            if (entry.Expires <= _clock()) { _open.Remove(key); return null; }
            return (entry.AccountId, entry.Name, entry.Epoch);
        }
    }

    /// <summary>
    /// Reserves one attempt, immediately before a code is checked: false when the challenge is gone, over, or has had its
    /// 5 attempts (it is removed then). Counted before the check and under the lock, so N requests at once get 5 checks.
    /// </summary>
    public bool TryAttempt(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return false;
        lock (_gate)
        {
            var key = PasswordHashing.Fingerprint(token);
            if (!_open.TryGetValue(key, out var entry)) return false;
            if (entry.Expires <= _clock() || entry.Attempts >= Attempts) { _open.Remove(key); return false; }
            entry.Attempts++;
            return true;
        }
    }

    /// <summary>After a wrong code: true when the challenge takes another one (false: it is gone, start again with the password).</summary>
    public bool Wrong(string token)
    {
        lock (_gate)
        {
            var key = PasswordHashing.Fingerprint(token);
            if (!_open.TryGetValue(key, out var entry)) return false;
            if (entry.Attempts < Attempts && entry.Expires > _clock()) return true;
            _open.Remove(key);
            return false;
        }
    }

    /// <summary>The code was right: the challenge is spent. True for the one caller that removed it; a session is
    /// started only then, so two right codes sent at once give one session.</summary>
    public bool Spend(string token) { lock (_gate) return _open.Remove(PasswordHashing.Fingerprint(token)); }

    public int Open { get { lock (_gate) return _open.Count; } }
}
