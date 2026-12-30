using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>Which implementation answers the code that exists both in C# and in the Blood library (setting BLOOD_CORE).</summary>
public enum BloodCoreMode
{
    /// <summary>C# only; the library is not loaded.</summary>
    CSharp,
    /// <summary>The Blood library answers; a call it cannot answer (refused, trapped, text that cannot cross) is answered by C#.</summary>
    Blood,
    /// <summary>C# answers; the Blood result is computed as well and every difference is counted and logged.</summary>
    Compare,
}

/// <summary>What the Status page and the tests read. Counters are since the process started.</summary>
public sealed record BloodCoreStatus(string Requested, string Active, bool LibraryLoaded, string? LibraryVersion, string Message,
    long BloodCalls, long Fallbacks, long Traps, long Mismatches);

/// <summary>
/// The fallback switch of the Blood boundary. Every ported operation goes through <see cref="Text"/>, <see cref="Flag"/>,
/// <see cref="Number"/> or a typed wrapper; C# code stays in place and is the default. The app never fails to start
/// because of the library: when it is missing, cannot be loaded, speaks another boundary version or fails the start-up
/// comparison, C# answers and the reason is logged once and shown in <see cref="Status"/>.
/// </summary>
public static class BloodCoreSwitch
{
    public const string CSharpName = "csharp", BloodName = "blood", CompareName = "compare";
    /// <summary>At most this many lines about differences, refusals and traps are logged per start; counting goes on.</summary>
    public const int MaximumLogLines = 40;

    private static readonly Lock Gate = new();
    private static volatile BloodCoreMode _active = BloodCoreMode.CSharp;
    private static BloodCoreMode _requested = BloodCoreMode.CSharp;
    private static BloodCoreMode? _forced;
    private static string _message = "C# implementation (default).";
    private static string? _libraryVersion;
    private static long _calls, _fallbacks, _traps, _mismatches;
    private static int _logged;
    private static Action<string>? _log;
    private static readonly List<string> Pending = [];

    /// <summary>The implementation in effect right now.</summary>
    public static BloodCoreMode Active => _active;

    public static BloodCoreMode Parse(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        BloodName => BloodCoreMode.Blood,
        CompareName => BloodCoreMode.Compare,
        _ => BloodCoreMode.CSharp,
    };

    private static string NameOf(BloodCoreMode mode) => mode switch { BloodCoreMode.Blood => BloodName, BloodCoreMode.Compare => CompareName, _ => CSharpName };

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

    /// <summary>
    /// Test runs only (<c>--blood-core</c>): fixes the mode for the whole process, so that the runtimes the tests start
    /// (which apply the BLOOD_CORE setting, default csharp) do not change it back. Null removes the override.
    /// </summary>
    public static void Force(BloodCoreMode? mode)
    {
        lock (Gate) _forced = mode;
        Configure(NameOf(mode ?? BloodCoreMode.CSharp));
    }

    /// <summary>Applies the BLOOD_CORE setting. Safe to call again; never throws.</summary>
    public static void Configure(string? setting)
    {
        string? announce = null;
        lock (Gate)
        {
            var requested = _forced ?? Parse(setting);
            _requested = requested;
            var active = BloodCoreMode.CSharp;
            if (requested == BloodCoreMode.CSharp) _message = "C# implementation (BLOOD_CORE=csharp).";
            else
            {
                var problem = BloodCoreLibrary.Load() ?? SelfCheck();
                if (problem is null)
                {
                    _libraryVersion = BloodCoreLibrary.Info()?.Version;
                    active = requested;
                    _message = requested == BloodCoreMode.Blood ? "Blood library " + _libraryVersion + " answers; C# is the fallback."
                        : "C# answers; Blood library " + _libraryVersion + " is compared on every call.";
                }
                else _message = "C# implementation: BLOOD_CORE=" + NameOf(requested) + " was asked for, but " + problem + ".";
            }
            var changed = active != _active;
            _active = active;
            // Results are cached per input; a cache filled by one implementation must not answer for the other.
            if (changed) Matching.TextMatcher.ClearCaches();
            if (requested != BloodCoreMode.CSharp) announce = _message;
        }
        if (announce is not null) Emit(announce);
    }

    public static BloodCoreStatus Status()
    {
        lock (Gate)
            return new(NameOf(_requested), NameOf(_active), BloodCoreLibrary.Loaded, _libraryVersion, _message,
                Interlocked.Read(ref _calls), Interlocked.Read(ref _fallbacks), Interlocked.Read(ref _traps), Interlocked.Read(ref _mismatches));
    }

    /// <summary>
    /// A few fixed inputs through both implementations before the library is trusted on this machine: it catches a
    /// library built from other tables and an operating system whose Unicode data differs from the tables' (U+1CCD6
    /// has a compatibility mapping from Unicode 16.0 on; the tables and today's ICU are 15.1).
    /// </summary>
    private static string? SelfCheck()
    {
        string[] samples = ["Ｓｐｙ×Ｆａｍｉｌｙ & ワンパンマン (Full Color)", "Gotōge Koyoharu — 鬼滅の刃 [Manga]", "한국어 제목 웹툰판 ㍍ \U0001CCD6", "  A  ", ""];
        foreach (var sample in samples)
        {
            string expected;
            try { expected = Matching.TextMatcher.NormalizeTitleCSharp(sample); }
            catch (ArgumentException) { continue; }
            var status = BloodText(BloodOperation.NormalizeTitle, sample, out var actual, out var trap);
            if (status != BloodCoreLibrary.Ok) return "the start-up comparison was refused (status " + status.ToString(CultureInfo.InvariantCulture) + (trap is null ? "" : ", " + trap) + ")";
            if (!string.Equals(expected, actual, StringComparison.Ordinal)) return "the start-up comparison gave a different result than C#";
        }
        return null;
    }

    // ---- calls ----

    private static int BloodText(BloodOperation operation, string input, out string result, out string? trap)
    {
        result = ""; trap = null;
        if (input.Length > BloodCoreLibrary.MaximumRequest / 4 || !BloodCoreLibrary.CanCross(input)) return BloodCoreLibrary.BadInput;
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.RawText(input);
            var status = BloodCoreLibrary.Call((uint)operation, writer.Written, out var reply, out trap);
            if (status == BloodCoreLibrary.Ok) result = Encoding.UTF8.GetString(reply);
            return status;
        }
        finally { writer.Dispose(); }
    }

    /// <summary>A text-to-text operation through the switch. <paramref name="csharp"/> is the C# implementation.</summary>
    internal static string Text(BloodOperation operation, string input, Func<string, string> csharp)
    {
        var mode = _active;
        if (mode == BloodCoreMode.CSharp) return csharp(input);
        if (mode == BloodCoreMode.Blood)
        {
            var status = BloodText(operation, input, out var result, out var trap);
            if (status == BloodCoreLibrary.Ok) { Interlocked.Increment(ref _calls); return result; }
            Fallback(operation, status, trap, input);
            return Answered(csharp, input);
        }
        var expected = csharp(input);
        var compared = BloodText(operation, input, out var actual, out var comparedTrap);
        if (compared != BloodCoreLibrary.Ok) Fallback(operation, compared, comparedTrap, input);
        else
        {
            Interlocked.Increment(ref _calls);
            if (!string.Equals(expected, actual, StringComparison.Ordinal)) Mismatch(operation, input, expected, actual);
        }
        return expected;
    }

    /// <summary>A text-to-code operation (the library answers one byte); <paramref name="names"/> maps the byte to the C# result.</summary>
    internal static string Choice(BloodOperation operation, string input, string[] names, Func<string, string> csharp)
    {
        var mode = _active;
        if (mode == BloodCoreMode.CSharp) return csharp(input);
        var expected = mode == BloodCoreMode.Compare ? csharp(input) : null;
        var status = BloodByte(operation, input, out var code, out var trap);
        if (status == BloodCoreLibrary.Ok && code < names.Length)
        {
            Interlocked.Increment(ref _calls);
            if (expected is null) return names[code];
            if (!string.Equals(expected, names[code], StringComparison.Ordinal)) Mismatch(operation, input, expected, names[code]);
            return expected;
        }
        Fallback(operation, status == BloodCoreLibrary.Ok ? BloodCoreLibrary.BadInput : status, trap, input);
        return expected ?? Answered(csharp, input);
    }

    /// <summary>A text-to-yes/no operation through the switch.</summary>
    internal static bool Flag(BloodOperation operation, string input, Func<string, bool> csharp)
    {
        var mode = _active;
        if (mode == BloodCoreMode.CSharp) return csharp(input);
        bool? expected = mode == BloodCoreMode.Compare ? csharp(input) : null;
        var status = BloodByte(operation, input, out var code, out var trap);
        if (status == BloodCoreLibrary.Ok && code <= 1)
        {
            Interlocked.Increment(ref _calls);
            if (expected is null) return code == 1;
            if (expected.Value != (code == 1)) Mismatch(operation, input, expected.Value ? "true" : "false", code == 1 ? "true" : "false");
            return expected.Value;
        }
        Fallback(operation, status == BloodCoreLibrary.Ok ? BloodCoreLibrary.BadInput : status, trap, input);
        return expected ?? Answered(csharp, input);
    }

    private static int BloodByte(BloodOperation operation, string input, out byte code, out string? trap)
    {
        code = 0; trap = null;
        if (input.Length > BloodCoreLibrary.MaximumRequest / 4 || !BloodCoreLibrary.CanCross(input)) return BloodCoreLibrary.BadInput;
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.RawText(input);
            var status = BloodCoreLibrary.Call((uint)operation, writer.Written, out var reply, out trap);
            if (status != BloodCoreLibrary.Ok) return status;
            if (reply.Length != 1) return BloodCoreLibrary.BadInput;
            code = reply[0];
            return BloodCoreLibrary.Ok;
        }
        finally { writer.Dispose(); }
    }

    /// <summary>A two-text-to-number operation through the switch; numbers are compared by their 64 raw bits.</summary>
    internal static double Number(BloodOperation operation, string left, string right, Func<string, string, double> csharp)
    {
        var mode = _active;
        if (mode == BloodCoreMode.CSharp) return csharp(left, right);
        double? expected = mode == BloodCoreMode.Compare ? csharp(left, right) : null;
        var status = BloodNumber(operation, left, right, out var value, out var trap);
        if (status == BloodCoreLibrary.Ok)
        {
            Interlocked.Increment(ref _calls);
            if (expected is null) return value;
            if (BitConverter.DoubleToInt64Bits(expected.Value) != BitConverter.DoubleToInt64Bits(value))
                Mismatch(operation, left + "\u0001" + right, Bits(expected.Value), Bits(value));
            return expected.Value;
        }
        Fallback(operation, status, trap, left + "\u0001" + right);
        if (expected is { } known) return known;
        _answering++;
        try { return csharp(left, right); }
        finally { _answering--; }
    }

    private static int BloodNumber(BloodOperation operation, string left, string right, out double value, out string? trap)
    {
        value = 0; trap = null;
        if ((long)left.Length + right.Length > BloodCoreLibrary.MaximumRequest / 4 || !BloodCoreLibrary.CanCross(left) || !BloodCoreLibrary.CanCross(right)) return BloodCoreLibrary.BadInput;
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(left); writer.Text(right);
            var status = BloodCoreLibrary.Call((uint)operation, writer.Written, out var reply, out trap);
            if (status != BloodCoreLibrary.Ok) return status;
            if (reply.Length != 8) return BloodCoreLibrary.BadInput;
            value = BitConverter.Int64BitsToDouble(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(reply));
            return BloodCoreLibrary.Ok;
        }
        finally { writer.Dispose(); }
    }

    internal static string Bits(double value) =>
        value.ToString("R", CultureInfo.InvariantCulture) + " (0x" + BitConverter.DoubleToInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture) + ")";

    // ---- bookkeeping ----

    internal static void CountCall() => Interlocked.Increment(ref _calls);

    [ThreadStatic] private static int _answering;

    /// <summary>
    /// Runs the C# implementation as the answer to a call the library did not answer. While it runs, the operations it
    /// uses go through the switch as usual, but one of them falling back as well is the same event, not a second one:
    /// it is not counted or logged again.
    /// </summary>
    internal static TResult Answered<TInput, TResult>(Func<TInput, TResult> csharp, TInput input)
    {
        _answering++;
        try { return csharp(input); }
        finally { _answering--; }
    }

    /// <summary>Tests only: the counters and the number of lines logged, to put back after a test that provokes differences.</summary>
    internal static long[] SnapshotCounters() =>
        [Interlocked.Read(ref _calls), Interlocked.Read(ref _fallbacks), Interlocked.Read(ref _traps), Interlocked.Read(ref _mismatches), Volatile.Read(ref _logged)];

    internal static void RestoreCounters(long[] snapshot, bool logBudgetOnly = false)
    {
        if (!logBudgetOnly)
        {
            Interlocked.Exchange(ref _calls, snapshot[0]); Interlocked.Exchange(ref _fallbacks, snapshot[1]);
            Interlocked.Exchange(ref _traps, snapshot[2]); Interlocked.Exchange(ref _mismatches, snapshot[3]);
        }
        Interlocked.Exchange(ref _logged, (int)snapshot[4]);
    }

    /// <summary>The library did not answer (status other than Ok); C# answers this call.</summary>
    internal static void Fallback(BloodOperation operation, int status, string? trap, string input)
    {
        if (_answering > 0) return;
        Interlocked.Increment(ref _fallbacks);
        if (status == BloodCoreLibrary.Trapped) Interlocked.Increment(ref _traps);
        var reason = status switch
        {
            BloodCoreLibrary.Trapped => trap ?? "trap",
            BloodCoreLibrary.BadInput => "text that cannot cross the boundary or a malformed request",
            BloodCoreLibrary.Limit => "over the library's size or step limit",
            BloodCoreLibrary.TooSmall => "reply did not fit",
            _ => "status " + status.ToString(CultureInfo.InvariantCulture),
        };
        // Text that cannot cross is expected (C# refuses or handles it); it is counted but not logged.
        if (status == BloodCoreLibrary.BadInput) return;
        Bounded(operation + " answered by C# (" + reason + "), input " + Fingerprint(input));
    }

    internal static void Mismatch(BloodOperation operation, string input, string expected, string actual)
    {
        Interlocked.Increment(ref _mismatches);
        Bounded("DIFFERENCE in " + operation + ", input " + Fingerprint(input) + ", C#=" + Shown(expected) + ", Blood=" + Shown(actual));
    }

    private static string Fingerprint(string input) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..16] + " (" + input.Length.ToString(CultureInfo.InvariantCulture) + " chars)";

    private static string Shown(string value) => "\"" + (value.Length <= 160 ? value : value[..160] + "…") + "\"";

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
}

/// <summary>Operation numbers of <c>asc_call</c> (blood/autosourcarr_core/exports.blood).</summary>
internal enum BloodOperation : uint
{
    Info = 1,
    TrapProbe = 2,
    NormalizeTitle = 10,
    TitleMediaVariant = 11,
    MediaBaseTitle = 12,
    TitleColorVariant = 13,
    ColorBaseTitle = 14,
    CleanSummary = 15,
    NormalizeDescription = 16,
    IsMeaningfulSummary = 17,
    DescriptionSimilarity = 18,
    Score = 20,
    TitleScore = 21,
    EditionBaseTitle = 22,
    Nfkc = 30,
    AsciiFold = 31,
    RegexFirst = 32,
    RegexReplace = 33,
    RegexSplit = 34,
    IndelRatio = 35,
    TokenSet = 36,
}
