using System.Text;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Accounts;

/// <summary>
/// AUTH-8 security view: sign-ins, failed sign-ins, slow-downs, key, token and owner events. Kept in
/// <c>data/security-events.jsonl</c> (the newest 5,000), newest first when read, filterable by kind. No passwords,
/// key secrets or tokens are ever written; names and addresses only.
/// </summary>
public sealed class SecurityLog
{
    public const int Keep = 5000;
    public static readonly IReadOnlyList<string> Kinds =
    [
        "login", "login-failed", "login-slowed", "logout", "owner-created", "owner-reset", "owner-rebound", "user-created", "user-deleted",
        "password-changed", "key-created", "key-revoked", "admin-token-regenerated", "access-denied"
    ];

    private readonly string _path;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private readonly List<JsonObject> _events;

    public SecurityLog(string dataDirectory, Func<DateTimeOffset>? clock = null)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "security-events.jsonl");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _events = File.Exists(_path)
            ? File.ReadLines(_path).TakeLast(Keep).Select(line => { try { return JsonNode.Parse(line) as JsonObject; } catch (System.Text.Json.JsonException) { return null; } })
                .OfType<JsonObject>().ToList()
            : [];
    }

    /// <summary>Raised for each new event (the event stream pushes it to open pages).</summary>
    public event Action<JsonObject>? Recorded;

    public void Record(string kind, string user, string address, string detail = "")
    {
        if (!Kinds.Contains(kind)) throw new ArgumentException("Unknown security event kind " + kind, nameof(kind));
        var row = new JsonObject
        {
            ["at"] = _clock().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["kind"] = kind, ["user"] = Clip(user, 64), ["address"] = Clip(address, 64), ["detail"] = Clip(detail, 300)
        };
        lock (_gate)
        {
            _events.Add(row);
            if (_events.Count > Keep * 2)
            {
                _events.RemoveRange(0, _events.Count - Keep);
                File.WriteAllLines(_path, _events.Select(item => item.ToJsonString()), new UTF8Encoding(false));
            }
            else File.AppendAllText(_path, row.ToJsonString() + "\n", new UTF8Encoding(false));
        }
        Recorded?.Invoke((JsonObject)row.DeepClone());
    }

    public JsonObject Snapshot(string? kind = null, int limit = 200)
    {
        limit = Math.Clamp(limit, 1, 1000);
        JsonObject[] rows;
        lock (_gate)
            rows = _events.AsEnumerable().Reverse().Where(row => string.IsNullOrEmpty(kind) || row["kind"]?.GetValue<string>() == kind)
                .Take(limit).Select(row => (JsonObject)row.DeepClone()).ToArray();
        return new JsonObject
        {
            ["items"] = new JsonArray(rows.Cast<JsonNode>().ToArray()),
            ["kinds"] = new JsonArray(Kinds.Select(item => (JsonNode)JsonValue.Create(item)!).ToArray())
        };
    }

    private static string Clip(string? value, int length)
    {
        value = new string((value ?? "").Where(character => !char.IsControl(character)).ToArray());
        return value.Length > length ? value[..length] : value;
    }
}

/// <summary>
/// Failed sign-ins slow down (AUTH-8). Every attempt is counted before the password is checked (so parallel
/// attempts cannot skip the delay) and a successful sign-in clears it. From the 5th attempt in 15 minutes for one
/// address or one name, each further attempt waits 2, 4, 8 … up to 30 s. Only the pair (name, address) is refused
/// outright after 20 attempts, so nobody can lock the owner out from elsewhere. Names are trimmed and compared
/// without case. A burst (10 failures within 5 minutes across all callers) is reported once per window.
/// Behind a reverse proxy that is not in AUTH_TRUSTED_PROXIES every caller shares the proxy's address; the refusal
/// stays (it is the brute-force limit), and the sign-in code tells the admins to set AUTH_TRUSTED_PROXIES.
/// 0.6.0: the table is bounded. It is at capacity for a new (name, address) pair when its address has already tried
/// 50 different names in the window or the whole table is full. Then no new entry is created; the attempt is counted
/// on the address entry and the name entry when they exist, and it is checked after the longest delay (30 s), so a
/// shared proxy address is not locked out by a flood from other addresses. It is refused only when that address's
/// own attempts made at capacity pass 100, or the name got more than 200 attempts at capacity: one address
/// cannot guess without limit. Names an address already tried keep their own limit; the admin token, API keys and
/// open sessions are not affected. Expired entries are removed at most once a minute, not in a full pass on every attempt.
/// </summary>
public sealed class LoginThrottle(Func<DateTimeOffset>? clock = null)
{
    public const int MaxNamesPerAddress = 50, MaxBuckets = 100_000;
    /// <summary>Attempts after which a (name, address) pair is refused; at capacity also the limit of a name's own entry.</summary>
    public const int AttemptLimit = 20;
    /// <summary>At capacity: attempts of one address in the window after which its new pairs are refused.</summary>
    public const int AddressLimitAtCapacity = 100;
    /// <summary>At capacity: attempts on one name in the window, from any address, after which it is refused.</summary>
    public const int NameLimitAtCapacity = 200;
    private const int OverflowEntries = 20_000;
    private readonly Dictionary<string, (int Count, DateTimeOffset Since)> _overflow = new(StringComparer.Ordinal);

    /// <summary>Counts one at-capacity attempt for a key inside the window; the table is bounded by evicting its oldest entry.</summary>
    private int Overflow(string key, DateTimeOffset now)
    {
        var entry = _overflow.TryGetValue(key, out var found) && now - found.Since < Window && now >= found.Since ? found : (Count: 0, Since: now);
        if (!_overflow.ContainsKey(key) && _overflow.Count >= OverflowEntries)
            _overflow.Remove(_overflow.MinBy(pair => pair.Value.Since).Key);
        _overflow[key] = (entry.Count + 1, entry.Since);
        return entry.Count + 1;
    }
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15), PruneEvery = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, string> _pairAddress = new(StringComparer.Ordinal); // pair bucket -> its address
    private readonly Dictionary<string, int> _names = new(StringComparer.Ordinal);          // address -> pair buckets it holds
    private DateTimeOffset _pruned = DateTimeOffset.MinValue;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, List<DateTimeOffset>> _attempts = new(StringComparer.Ordinal);
    private readonly List<DateTimeOffset> _failures = [];
    private DateTimeOffset _burstReported = DateTimeOffset.MinValue;
    private readonly object _gate = new();

    public static string NameKey(string? name) => (name ?? "").Trim().ToLowerInvariant();

    /// <summary>Counts this attempt and returns the delay before checking it, or null when it is refused outright.</summary>
    public TimeSpan? Before(string address, string name)
    {
        var now = _clock();
        var key = NameKey(name);
        lock (_gate)
        {
            if (now - _pruned >= PruneEvery || now < _pruned) { Prune(now); _pruned = now; }
            var pair = "p:" + key + "|" + address;
            if (Count(pair) >= AttemptLimit) return null;
            if (!_attempts.ContainsKey(pair) && (_names.GetValueOrDefault(address) >= MaxNamesPerAddress || _attempts.Count + 3 > MaxBuckets))
            {
                // At capacity the table does not grow, but nobody is locked out by other people's attempts (a shared proxy
                // address, a flood): the attempt is counted where an entry exists and checked at the longest delay. Only
                // this address's own volume, or a name that is itself under attack, refuses it.
                // Counted separately from the full table, in a small table of its own that evicts its oldest entry, so
                // an attempt made at capacity is always counted for its address and its name.
                var own = Overflow("a:" + address, now);
                var named = Overflow("n:" + key, now);
                // The address is refused on its own volume. A name is refused only at a much higher count than a pair
                // (it takes ten times the attempts to lock a name out from elsewhere, and only for the window), so
                // guessing one name from many addresses is still bounded.
                return own > AddressLimitAtCapacity || named > NameLimitAtCapacity ? null : TimeSpan.FromSeconds(30);
            }
            var count = Math.Max(Count("a:" + address), Count("n:" + key));
            foreach (var bucket in new[] { "a:" + address, "n:" + key, pair })
            {
                if (!_attempts.TryGetValue(bucket, out var list))
                {
                    _attempts[bucket] = list = [];
                    if (ReferenceEquals(bucket, pair)) { _pairAddress[pair] = address; _names[address] = _names.GetValueOrDefault(address) + 1; }
                }
                list.Add(now);
            }
            return count < 4 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, count - 3)));
        }
    }

    /// <summary>The attempt failed; true when this failure starts a burst admins should hear about.</summary>
    public bool Failed()
    {
        var now = _clock();
        lock (_gate)
        {
            _failures.Add(now);
            _failures.RemoveAll(at => now - at > TimeSpan.FromMinutes(5));
            if (_failures.Count >= 10 && now - _burstReported > Window) { _burstReported = now; return true; }
            return false;
        }
    }

    public void Succeeded(string address, string name)
    {
        var key = NameKey(name);
        lock (_gate) { _attempts.Remove("a:" + address); _attempts.Remove("n:" + key); Drop("p:" + key + "|" + address); }
    }

    private int Count(string key)
    {
        if (!_attempts.TryGetValue(key, out var list)) return 0;
        var now = _clock();
        list.RemoveAll(at => now - at > Window);
        return list.Count;
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in _attempts.Keys.ToArray())
        {
            _attempts[key].RemoveAll(at => now - at > Window);
            if (_attempts[key].Count == 0) Drop(key);
        }
    }

    private void Drop(string bucket)
    {
        _attempts.Remove(bucket);
        if (!_pairAddress.Remove(bucket, out var address)) return;
        if (_names.GetValueOrDefault(address) <= 1) _names.Remove(address); else _names[address]--;
    }

    /// <summary>Entries held (for tests of the bound).</summary>
    public int Buckets { get { lock (_gate) return _attempts.Count; } }
}
