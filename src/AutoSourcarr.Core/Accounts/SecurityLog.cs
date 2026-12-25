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
        "password-changed", "key-created", "key-revoked", "admin-token-regenerated", "access-denied",
        // 0.6.1 (AUTH-7, AUTH-9)
        "two-factor-enabled", "two-factor-disabled", "two-factor-reset", "recovery-codes-regenerated",
        "owner-transfer-started", "owner-transfer-cancelled", "owner-transfer-completed", "owner-recovered",
        // 0.6.1 (SET-12): the backup recovery codes
        "backup-codes-generated", "backup-codes-viewed", "backup-codes-downloaded", "backup-codes-regenerated",
        "backup-codes-locked", "backup-codes-unlocked", "backup-codes-used",
        // 0.6.1 (audit s40): NOTIFICATIONS_ENABLED, PUSH_ENABLED, quiet hours or the grouping time were changed
        "notifications-changed",
        // 0.6.2 (GST-2): guest access by invite
        "guest-invite-created", "guest-invite-revoked", "guest-device-joined", "guest-join-failed", "guest-device-revoked", "guest-access-changed",
        // 0.6.2 (GST-3, GST-4): a guest sent requests; an admin approved, declined or reopened some; a request rule was changed
        "guest-request-sent", "guest-request-decided", "guest-requests-changed"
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
/// without case, by the same rule as the account lookup (see <see cref="NameKey"/>). 0.6.1 (audit s40): wrong two-factor
/// codes have their own bound per account, over all addresses, in <see cref="AccountStore"/> (WrongCodeLimit). A burst (10 failures within 5 minutes across all callers) is reported once per window.
/// Behind a reverse proxy that is not in AUTH_TRUSTED_PROXIES every caller shares the proxy's address; the refusal
/// stays (it is the brute-force limit), and the sign-in code tells the admins to set AUTH_TRUSTED_PROXIES.
/// 0.6.0: the table is bounded. It is at capacity for a new (name, address) pair when its address has already tried
/// 50 different names in the window or the whole table is full. Then no new entry is created; the attempt is counted
/// on the address entry and the name entry when they exist, and it is checked after the longest delay (30 s), so a
/// shared proxy address is not locked out by a flood from other addresses. It is refused only when that address's
/// own attempts made at capacity pass 100. Attempts on one name from addresses it never signed in from take turns
/// (one per 30 s, refused when the queue would pass 5 minutes), so a name cannot be guessed without limit; an address
/// the name signed in from before is exempt from that queue, so its owner is not locked out: one address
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
    /// <summary>At capacity: how far ahead attempts on one name may be queued before further ones are refused.</summary>
    public static readonly TimeSpan NameQueueLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NameSlot = TimeSpan.FromSeconds(30);
    private const int Slots = 1 << 16, RememberedAddresses = 8;
    // Fixed-size, so they can never be "full": an attempt made at capacity is always counted. The index is salted per
    // process, so an attacker cannot aim at somebody else's slot; a collision only makes two keys share a count.
    private readonly long _salt = Random.Shared.NextInt64();
    private readonly (int Count, long Since)[] _addressSlots = new (int, long)[Slots];
    private readonly long[] _nameNext = new long[Slots];
    // Addresses a name signed in from successfully (newest last). Only a correct password adds one, so nobody can fill it.
    private readonly Dictionary<string, List<string>> _goodAddresses = new(StringComparer.Ordinal);

    private int Slot(string key) => (int)((uint)HashCode.Combine(key, _salt) % Slots);

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15), PruneEvery = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, string> _pairAddress = new(StringComparer.Ordinal); // pair bucket -> its address
    private readonly Dictionary<string, int> _names = new(StringComparer.Ordinal);          // address -> pair buckets it holds
    private DateTimeOffset _pruned = DateTimeOffset.MinValue;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, List<DateTimeOffset>> _attempts = new(StringComparer.Ordinal);
    private readonly List<DateTimeOffset> _failures = [];
    private DateTimeOffset _burstReported = DateTimeOffset.MinValue;
    private readonly object _gate = new();

    /// <summary>
    /// 0.6.1 (audit s40): folded exactly as the account lookup compares names (<see cref="AccountStore.VerifyPassword"/>:
    /// trimmed, ordinal without case, which compares the invariant upper-case form of each character). The lower-case
    /// form used before kept spellings apart that the lookup takes for the same account: the micro sign and the Greek
    /// mu, and 58 more such pairs up to U+052F (counted on .NET 10). Each such letter in a name doubled
    /// the attempts an address had for it. With the upper-case form no two spellings of one account have two keys; the
    /// long s shares a key with s although the lookup keeps them apart, which only makes two names share a count.
    /// </summary>
    public static string NameKey(string? name) => (name ?? "").Trim().ToUpperInvariant();

    /// <summary>0.6.1 (audit s40): this name signed in from this address before (with the right password, and code where
    /// the account asks for one). Wrong two-factor codes from such an address are counted on their own.</summary>
    public bool KnownGood(string address, string name)
    {
        lock (_gate) return _goodAddresses.TryGetValue(NameKey(name), out var good) && good.Contains(address);
    }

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
                // The address is always counted, and refused on its own volume.
                ref var mine = ref _addressSlots[Slot("a:" + address)];
                if (now.Ticks - mine.Since >= Window.Ticks || now.Ticks < mine.Since) mine = (0, now.Ticks);
                if (++mine.Count > AddressLimitAtCapacity) return null;
                // An address this name signed in from before is never held up by other people's attempts on the name.
                if (_goodAddresses.TryGetValue(key, out var good) && good.Contains(address)) return NameSlot;
                // Everyone else takes turns on the name: one attempt per 30 s whatever the number of addresses, so
                // guessing one name is bounded, and the owner of the name (see above) is not locked out by it.
                ref var next = ref _nameNext[Slot("n:" + key)];
                var start = Math.Max(next, now.Ticks);
                var wait = TimeSpan.FromTicks(start - now.Ticks) + NameSlot;
                if (wait > NameQueueLimit) return null;
                next = start + NameSlot.Ticks;
                return wait;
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
        lock (_gate)
        {
            _attempts.Remove("a:" + address); _attempts.Remove("n:" + key); Drop("p:" + key + "|" + address);
            if (!_goodAddresses.TryGetValue(key, out var good)) _goodAddresses[key] = good = [];
            good.Remove(address); good.Add(address);
            if (good.Count > RememberedAddresses) good.RemoveAt(0);
        }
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
