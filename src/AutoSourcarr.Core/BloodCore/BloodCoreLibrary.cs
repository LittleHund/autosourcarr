using System.Runtime.InteropServices;
using System.Text;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>
/// The loaded Blood library (blood/autosourcarr_core) and the one way to call it. Rules of the boundary (blood/README.md):
/// the caller owns both buffers, text crosses as UTF-16 code units, doubles as their 64 raw bits, every call returns a
/// status and no exception crosses. Status 0 is what the Blood runtime returns when the call trapped.
/// </summary>
internal static unsafe partial class BloodCoreLibrary
{
    /// <summary>The boundary version this code speaks; a library with another number is not used.</summary>
    public const uint ExpectedAbi = 2;
    /// <summary>
    /// The fingerprint of the generated tables this build was written against (blood/autosourcarr_core/gen_patterns.blood,
    /// TABLES_FINGERPRINT). A library built from other expressions or tables is not used. The test project recomputes the
    /// value from the reference code (BloodTableGenerator.Fingerprint) and fails when this constant is stale.
    /// </summary>
    public const string ExpectedTables = "948adb507c489916b7813bee9ab6b5234d96686afdce933d10eed6e35c28991d";
    public const string LibraryPathVariable = "AUTOSOURCARR_BLOOD_LIBRARY";
    private const string Name = "autosourcarr_core";

    public const int Trapped = 0, Ok = 1, TooSmall = 2, BadInput = 3, Limit = 4, UnknownOperation = 5, InvalidText = 6;
    /// <summary>The library refuses larger requests; they are not sent.</summary>
    public const int MaximumRequest = 8 * 1024 * 1024;
    private const int KeptBuffer = 256 * 1024;

    [LibraryImport(Name)] private static partial uint asc_abi_version();
    [LibraryImport(Name)] private static partial int asc_call(uint operation, byte* request, nuint requestLength, byte* output, nuint outputLength, ulong* written);
    [LibraryImport(Name)] private static partial int blood_thread_enter();
    [LibraryImport(Name)] private static partial int blood_last_trap_code();
    [LibraryImport(Name)] private static partial byte* blood_last_trap_msg();

    private static readonly string[] Exports = ["asc_abi_version", "asc_call", "blood_thread_enter", "blood_last_trap_code", "blood_last_trap_msg"];
    private static nint _handle;
    [ThreadStatic] private static bool _entered;
    [ThreadStatic] private static byte[]? _reply;

    static BloodCoreLibrary() =>
        NativeLibrary.SetDllImportResolver(typeof(BloodCoreLibrary).Assembly, (name, _, _) => name == Name ? _handle : 0);

    public static string FileName => OperatingSystem.IsWindows() ? Name + ".dll" : OperatingSystem.IsMacOS() ? "lib" + Name + ".dylib" : "lib" + Name + ".so";

    /// <summary>Where the library is looked for: the path in AUTOSOURCARR_BLOOD_LIBRARY (development and tests), else next to the app.</summary>
    public static string ExpectedPath =>
        Environment.GetEnvironmentVariable(LibraryPathVariable) is { Length: > 0 } path ? Path.GetFullPath(path) : Path.Combine(AppContext.BaseDirectory, FileName);

    public static bool Loaded => _handle != 0;

    /// <summary>Loads the library once. Returns null when it is loaded and speaks this build's boundary version, otherwise why not; never throws.</summary>
    public static string? Load()
    {
        if (_handle != 0) return null;
        if (!BitConverter.IsLittleEndian) return "this machine is not little-endian (the boundary carries little-endian data)";
        var path = ExpectedPath;
        try
        {
            if (!File.Exists(path)) return "the file is missing";
            if (!NativeLibrary.TryLoad(path, out var handle)) return "the file could not be loaded (not a library for this system, or a library it needs is missing)";
            foreach (var export in Exports)
                if (!NativeLibrary.TryGetExport(handle, export, out _)) return "the file is not the AutoSourcarr matching core (it lacks " + export + ")";
            // The resolver hands out the handle only from here on; asc_abi_version is the first call into the library.
            _handle = handle;
            var abi = asc_abi_version();
            if (abi == ExpectedAbi) return null;
            _handle = 0;
            return "it speaks boundary version " + abi.ToString(System.Globalization.CultureInfo.InvariantCulture) + " and this build needs version "
                + ExpectedAbi.ToString(System.Globalization.CultureInfo.InvariantCulture) + " (the library and the app are from different builds)";
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            _handle = 0;
            return "the file could not be loaded (" + error.GetType().Name + ")";
        }
    }

    /// <summary>
    /// One call. On <see cref="Ok"/> the reply is valid until this thread's next call. On <see cref="Trapped"/>
    /// <paramref name="trap"/> describes the trap. No other state is kept.
    /// </summary>
    public static int Call(uint operation, ReadOnlySpan<byte> request, out ReadOnlySpan<byte> reply, out string? trap)
    {
        reply = default; trap = null;
        if (_handle == 0) return UnknownOperation;
        if (request.Length > MaximumRequest) return Limit;
        if (!_entered) { _ = blood_thread_enter(); _entered = true; }
        var buffer = _reply ??= new byte[1024];
        for (var attempt = 0; ; attempt++)
        {
            ulong written = 0;
            int status;
            fixed (byte* input = request)
            fixed (byte* output = buffer)
                status = asc_call(operation, input, (nuint)request.Length, output, (nuint)buffer.Length, &written);
            if (status == Trapped)
            {
                // The trap record belongs to this thread and must be read before any other call into the library.
                var code = blood_last_trap_code();
                var message = Marshal.PtrToStringUTF8((nint)blood_last_trap_msg());
                trap = "trap " + code.ToString(System.Globalization.CultureInfo.InvariantCulture) + (string.IsNullOrEmpty(message) ? "" : ": " + message);
                return Trapped;
            }
            if (status == TooSmall && attempt == 0 && written <= int.MaxValue / 2)
            {
                buffer = new byte[(int)written];
                _reply = buffer.Length <= KeptBuffer ? buffer : null;
                continue;
            }
            if (status != Ok || written > (ulong)buffer.Length) return status == Ok ? BadInput : status;
            reply = buffer.AsSpan(0, (int)written);
            return Ok;
        }
    }
}

/// <summary>
/// Writes a request: little-endian numbers, doubles as raw bits, a text as u32 count of UTF-16 units + the units, an
/// ASCII text as u32 byte length + bytes, a prepared record (see <see cref="TitleFacts"/>) as the bytes the library made.
/// </summary>
internal ref struct WireWriter(Span<byte> initial)
{
    private Span<byte> _buffer = initial;
    private byte[]? _rented;
    private int _length;

    public readonly ReadOnlySpan<byte> Written => _buffer[.._length];

    private void Reserve(int more)
    {
        if (_length + more <= _buffer.Length) return;
        var grown = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, checked(_length + more)));
        _buffer[.._length].CopyTo(grown);
        if (_rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(_rented);
        _buffer = _rented = grown;
    }

    public void Byte(byte value) { Reserve(1); _buffer[_length++] = value; }
    public void Bool(bool value) => Byte(value ? (byte)1 : (byte)0);
    public void UInt32(uint value) { Reserve(4); System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(_buffer[_length..], value); _length += 4; }
    public void Int32(int value) { Reserve(4); System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(_buffer[_length..], value); _length += 4; }
    public void Double(double value) { Reserve(8); System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(_buffer[_length..], BitConverter.DoubleToInt64Bits(value)); _length += 8; }

    /// <summary>A text field: the string's own UTF-16 units (this machine is little-endian; <see cref="BloodCoreLibrary.Load"/> checks).</summary>
    public void Text(ReadOnlySpan<char> text)
    {
        var bytes = MemoryMarshal.AsBytes(text);
        Reserve(checked(4 + bytes.Length));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(_buffer[_length..], (uint)text.Length);
        bytes.CopyTo(_buffer[(_length + 4)..]);
        _length += 4 + bytes.Length;
    }

    public void Texts(IReadOnlyList<string> texts)
    {
        UInt32((uint)texts.Count);
        foreach (var text in texts) Text(text);
    }

    /// <summary>An ASCII field; the caller has checked that every character is ASCII.</summary>
    public void Ascii(ReadOnlySpan<char> text)
    {
        Reserve(checked(4 + text.Length));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(_buffer[_length..], (uint)text.Length);
        _length += 4 + Encoding.Latin1.GetBytes(text, _buffer[(_length + 4)..]);
    }

    /// <summary>A prepared record, exactly as the library wrote it.</summary>
    public void Record(ReadOnlySpan<byte> record)
    {
        Reserve(record.Length);
        record.CopyTo(_buffer[_length..]);
        _length += record.Length;
    }

    public void Dispose()
    {
        if (_rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(_rented);
        _rented = null;
    }
}

/// <summary>Reads a reply; a reply that does not have the expected layout is a refused call (<see cref="MatchingCoreException"/>).</summary>
internal ref struct WireReader(ReadOnlySpan<byte> data)
{
    private ReadOnlySpan<byte> _rest = data;

    private ReadOnlySpan<byte> Take(long count)
    {
        if (count < 0 || count > _rest.Length) throw MatchingCore.MalformedReply();
        var taken = _rest[..(int)count];
        _rest = _rest[(int)count..];
        return taken;
    }

    public readonly bool AtEnd => _rest.IsEmpty;
    public readonly int Remaining => _rest.Length;
    public void End() { if (!_rest.IsEmpty) throw MatchingCore.MalformedReply(); }
    public byte Byte() => Take(1)[0];
    public bool Bool() => Take(1)[0] switch { 0 => false, 1 => true, _ => throw MatchingCore.MalformedReply() };
    public uint UInt32() => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public int Int32() => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    public double Double() => BitConverter.Int64BitsToDouble(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(Take(8)));
    public string Text() => new(MemoryMarshal.Cast<byte, char>(Take(2L * UInt32())));
    public string Ascii() => Encoding.Latin1.GetString(Take(UInt32()));
    public ReadOnlySpan<byte> Field() => Take(UInt32());
}
