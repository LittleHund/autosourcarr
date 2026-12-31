using System.Globalization;
using System.Security.Cryptography;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>
/// The matching core library is missing or cannot be used on this machine. The app does not start without it: title
/// text and match scoring have no other implementation. The message says what is wrong and where the library is expected.
/// </summary>
public sealed class MatchingCoreUnavailableException(string message) : Exception(message);

/// <summary>
/// One call the matching core did not answer: it refused the request (over its size or step limit, a malformed request
/// or reply) or it trapped. There is no second implementation, so the caller gets no result: whatever was being compared
/// is not a match (fail closed). This is the app's own failure, never a source's: <c>SourceResultTracker.IsLocal</c>
/// classes it as local, so it is not recorded as a source outage or a missing title (hard rule 3).
/// </summary>
public sealed class MatchingCoreException(string message) : Exception(message);

/// <summary>What the Status page and the tests read. Counters are since the process started.</summary>
public sealed record MatchingCoreStatus(bool Ready, string Message, string LibraryPath, string? LibraryVersion, uint BoundaryVersion, string? Tables,
    long Calls, long InvalidText, long Refused, long Traps);

/// <summary>
/// The Blood library behind title text and match scoring (blood/README.md). It is required: <see cref="EnsureReady"/>
/// loads it and runs a self-check, and throws <see cref="MatchingCoreUnavailableException"/> when it is missing, speaks
/// another boundary version, was built from other tables or fails the check. Every operation goes through
/// <see cref="Call"/>; calls are counted, refused calls and traps are logged (bounded) and thrown.
/// </summary>
public static class MatchingCore
{
    /// <summary>At most this many lines about refused calls and traps are logged per start; counting goes on.</summary>
    public const int MaximumLogLines = 40;
    internal const string InvalidTextMessage = "The text has an invalid Unicode sequence (a surrogate without its partner, or U+FFFE) and cannot be normalized.";

    private static readonly Lock Gate = new();
    private static volatile bool _ready;
    private static string? _problem;
    private static string? _libraryVersion, _tables;
    private static long _calls, _invalid, _refused, _traps;
    private static int _logged;
    private static Action<string>? _log;
    private static readonly List<string> Pending = [];
    /// <summary>Set on the thread that runs the self-check, whose calls must pass before the library counts as ready.</summary>
    [ThreadStatic] private static bool _checking;

    /// <summary>True once the library is loaded and has passed the self-check.</summary>
    public static bool Ready => _ready;

    /// <summary>
    /// Loads the library and checks it, once per process. Throws when it cannot be used; the outcome is kept, so a later
    /// call reports the same problem without trying again.
    /// </summary>
    public static void EnsureReady()
    {
        if (_ready) return;
        lock (Gate)
        {
            if (_ready) return;
            _problem ??= BloodCoreLibrary.Load() ?? SelfCheck();
            if (_problem is null) { _ready = true; return; }
            throw new MatchingCoreUnavailableException(Unavailable(_problem));
        }
    }

    private static string Unavailable(string problem) =>
        "The matching core library (" + BloodCoreLibrary.FileName + ") cannot be used: " + problem + ". It is expected at " + BloodCoreLibrary.ExpectedPath
        + ". The release image contains it; a development build makes it with \"sh blood/build.sh\" (blood/README.md).";

    public static MatchingCoreStatus Status()
    {
        lock (Gate)
            return new(_ready, _ready ? "Blood library " + _libraryVersion + " (boundary version " + BloodCoreLibrary.ExpectedAbi.ToString(CultureInfo.InvariantCulture)
                    + ", tables " + (_tables is { Length: >= 12 } tables ? tables[..12] : _tables) + ")."
                : _problem is null ? "Not loaded yet." : Unavailable(_problem),
                BloodCoreLibrary.ExpectedPath, _libraryVersion, BloodCoreLibrary.ExpectedAbi, _tables,
                Interlocked.Read(ref _calls), Interlocked.Read(ref _invalid), Interlocked.Read(ref _refused), Interlocked.Read(ref _traps));
    }

    /// <summary>Where log lines go (the app's log store). Lines written before a sink exists are kept and delivered to the first sink.</summary>
    public static void SetLog(Action<string>? log)
    {
        string[] waiting;
        lock (Gate)
        {
            _log = log;
            if (log is null) return;
            waiting = [.. Pending];
            Pending.Clear();
        }
        foreach (var line in waiting) log(line);
    }

    // ---- the self-check ----

    /// <summary>Fixed inputs with the answers the reference code gives (the test project checks these constants against it).</summary>
    internal static readonly (string Title, string Normalized)[] KnownTitles =
    [
        ("Ｓｐｙ×Ｆａｍｉｌｙ & ワンパンマン (Full Color)", "spyxfamily and wanpanman full color"),
        ("Gotōge Koyoharu — 鬼滅の刃 [Manga]", "gotoge koyoharu gui mie noren manga"),
        ("한국어 제목 웹툰판 ㍍", "hangugeo jemog webtunpan me toru"),
        ("  A  ", "a"),
        ("", ""),
    ];

    /// <summary>
    /// Before the library is trusted: its version and tables, known answers for title normalization and one decision,
    /// and a deliberate trap that must come back as a status with the library still working afterwards.
    /// </summary>
    private static string? SelfCheck()
    {
        try
        {
            if (BloodCoreLibrary.Call(1, default, out var reply, out var trap) != BloodCoreLibrary.Ok) return "it does not answer the information call" + (trap is null ? "" : " (" + trap + ")");
            var info = new WireReader(reply);
            _libraryVersion = info.Ascii();
            _tables = info.Ascii();
            if (!string.Equals(_tables, BloodCoreLibrary.ExpectedTables, StringComparison.Ordinal))
                return "it was built from other matching tables (" + Short(_tables) + ") than this build of the app (" + Short(BloodCoreLibrary.ExpectedTables) + ")";
            _checking = true; // the typed wrappers below go through Call on this thread
            try
            {
                foreach (var (title, normalized) in KnownTitles)
                    if (!string.Equals(BloodText.Title(title).Normalized, normalized, StringComparison.Ordinal)) return "the self-check failed (a known title is normalized differently)";
                var decision = BloodScore.Score(new() { Titles = ["Attack on Titan"], Year = 2009 }, new() { Titles = ["ATTACK ON TITAN"], Year = 2009 }, null);
                if (!decision.AutomaticMatch || decision.TitleScore != 1 || decision.Floor != Matching.Scoring.MatchScorer.MinimumFloor) return "the self-check failed (a known pair is scored differently)";
                var edition = BloodScore.Score(new() { Titles = ["One Piece"] }, new() { Titles = ["One Piece (Full Color)"] }, null);
                if (edition.AutomaticMatch || edition.Blockers.Count == 0) return "the self-check failed (an edition is not kept apart)";
                if (BloodCoreLibrary.Call(2, [1], out _, out trap) != BloodCoreLibrary.Trapped || trap is null) return "the self-check failed (a trap inside the library is not contained)";
                if (!string.Equals(BloodText.Title("After the Trap!").Normalized, "after the trap", StringComparison.Ordinal)) return "the self-check failed (the library does not work after a trap)";
            }
            finally { _checking = false; }
            return null;
        }
        catch (Exception error) when (error is MatchingCoreException or ArgumentException)
        {
            return "the self-check failed (" + error.Message + ")";
        }
    }

    private static string Short(string? fingerprint) => fingerprint is { Length: >= 12 } ? fingerprint[..12] : fingerprint ?? "none";

    // ---- calls ----

    /// <summary>
    /// One operation. Returns the reply (valid until this thread's next call). Text .NET cannot normalize, at a step
    /// where the C# code this library replaced normalized it, throws <see cref="ArgumentException"/> as that code did;
    /// any other answer than a reply throws <see cref="MatchingCoreException"/>.
    /// </summary>
    internal static ReadOnlySpan<byte> Call(uint operation, string name, ReadOnlySpan<byte> request)
    {
        if (!_ready && !_checking) EnsureReady();
        var status = BloodCoreLibrary.Call(operation, request, out var reply, out var trap);
        if (status == BloodCoreLibrary.Ok)
        {
            Interlocked.Increment(ref _calls);
            return reply;
        }
        if (status == BloodCoreLibrary.InvalidText) throw InvalidText();
        throw Refused(name, status, trap, request);
    }

    /// <summary>The exception .NET's own normalization threw for such text (0.6.2 behaviour), counted.</summary>
    internal static ArgumentException InvalidText()
    {
        Interlocked.Increment(ref _invalid);
        return new ArgumentException(InvalidTextMessage);
    }

    internal static MatchingCoreException MalformedReply()
    {
        Interlocked.Increment(ref _refused);
        Bounded("A reply of the matching core does not have its layout.");
        return new MatchingCoreException("The matching core gave a reply that does not have its layout.");
    }

    private static MatchingCoreException Refused(string name, int status, string? trap, ReadOnlySpan<byte> request)
    {
        if (status == BloodCoreLibrary.Trapped) Interlocked.Increment(ref _traps); else Interlocked.Increment(ref _refused);
        var reason = status switch
        {
            BloodCoreLibrary.Trapped => trap ?? "trap",
            BloodCoreLibrary.BadInput => "malformed request",
            BloodCoreLibrary.Limit => "over the size limit of " + (BloodCoreLibrary.MaximumRequest / 1048576).ToString(CultureInfo.InvariantCulture) + " MiB or the step limit of one expression",
            BloodCoreLibrary.TooSmall => "reply did not fit",
            BloodCoreLibrary.UnknownOperation => "operation unknown to this library",
            _ => "status " + status.ToString(CultureInfo.InvariantCulture),
        };
        // The request itself (titles, descriptions) is never logged: its hash and size identify it.
        Bounded(name + " was not answered (" + reason + "); request sha256:" + Convert.ToHexStringLower(SHA256.HashData(request))[..16] + ", "
            + request.Length.ToString(CultureInfo.InvariantCulture) + " bytes. Nothing was matched on it.");
        return new MatchingCoreException("The matching core did not answer " + name + " (" + (status == BloodCoreLibrary.Trapped ? "internal fault" : reason) + ").");
    }

    private static void Bounded(string line)
    {
        var count = Interlocked.Increment(ref _logged);
        if (count > MaximumLogLines) return;
        Emit(count == MaximumLogLines ? line + " (further lines are not logged; the counters go on)" : line);
    }

    private static void Emit(string line)
    {
        Action<string>? log;
        lock (Gate)
        {
            log = _log;
            if (log is null) { if (Pending.Count < MaximumLogLines + 4) Pending.Add(line); return; }
        }
        try { log(line); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>Tests only: the counters and the number of lines logged, to put back after a test that provokes refusals.</summary>
    internal static long[] SnapshotCounters() =>
        [Interlocked.Read(ref _calls), Interlocked.Read(ref _invalid), Interlocked.Read(ref _refused), Interlocked.Read(ref _traps), Volatile.Read(ref _logged)];

    internal static void RestoreCounters(long[] snapshot)
    {
        Interlocked.Exchange(ref _calls, snapshot[0]); Interlocked.Exchange(ref _invalid, snapshot[1]);
        Interlocked.Exchange(ref _refused, snapshot[2]); Interlocked.Exchange(ref _traps, snapshot[3]);
        Interlocked.Exchange(ref _logged, (int)snapshot[4]);
    }
}
