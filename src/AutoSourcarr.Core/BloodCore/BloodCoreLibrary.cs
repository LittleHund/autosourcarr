using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>
/// The loaded Blood library (blood/autosourcarr_core) and the one way to call it. Rules of the boundary (blood/README.md):
/// the caller owns both buffers, text crosses as UTF-8, doubles as their 64 raw bits, every call returns a status and no
/// exception crosses. Status 0 is what the Blood runtime returns when the call trapped.
/// </summary>
internal static unsafe partial class BloodCoreLibrary
{
    /// <summary>The boundary version this code speaks; a library with another number is not used.</summary>
    public const uint ExpectedAbi = 1;
    public const string LibraryPathVariable = "AUTOSOURCARR_BLOOD_LIBRARY";
    private const string Name = "autosourcarr_core";

    public const int Trapped = 0, Ok = 1, TooSmall = 2, BadInput = 3, Limit = 4, UnknownOperation = 5;
    /// <summary>Requests above this size stay in C# (the library refuses them as well).</summary>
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

    /// <summary>Loads the library once. Returns null when it is usable, otherwise why it is not; never throws.</summary>
    public static string? Load()
    {
        if (_handle != 0) return null;
        var path = ExpectedPath;
        try
        {
            if (!File.Exists(path)) return "the Blood library is not installed (" + FileName + " not found)";
            if (!NativeLibrary.TryLoad(path, out var handle)) return "the Blood library could not be loaded";
            foreach (var export in Exports)
                if (!NativeLibrary.TryGetExport(handle, export, out _)) return "the Blood library lacks " + export;
            // The resolver hands out the handle only from here on; asc_abi_version is the first call into the library.
            _handle = handle;
            var abi = asc_abi_version();
            if (abi == ExpectedAbi) return null;
            _handle = 0;
            return "the Blood library speaks boundary version " + abi + ", this build needs " + ExpectedAbi;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            _handle = 0;
            return "the Blood library could not be loaded (" + error.GetType().Name + ")";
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

    /// <summary>
    /// True when the text can cross as UTF-8 without loss and the C# code would not refuse it: no surrogate without its
    /// partner and no U+FFFE (string.Normalize throws ArgumentException on both; such text is answered by C#).
    /// </summary>
    public static bool CanCross(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c < 0xD800) continue;
            if (c == 0xFFFE) return false;
            if (c > 0xDFFF) continue;
            if (c > 0xDBFF || i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return false;
            i++;
        }
        return true;
    }

    /// <summary>Library version and the fingerprint of the tables it was generated with; null when the call fails.</summary>
    public static (string Version, string Fingerprint)? Info()
    {
        if (Call(1, default, out var reply, out _) != Ok) return null;
        var reader = new WireReader(reply);
        return (reader.Text(), reader.Text());
    }
}

/// <summary>Writes a request: little-endian numbers, texts as u32 byte length + UTF-8, doubles as raw bits.</summary>
internal ref struct WireWriter(Span<byte> initial)
{
    private Span<byte> _buffer = initial;
    private byte[]? _rented;
    private int _length;

    public readonly ReadOnlySpan<byte> Written => _buffer[.._length];

    private void Reserve(int more)
    {
        if (_length + more <= _buffer.Length) return;
        var grown = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, _length + more));
        _buffer[.._length].CopyTo(grown);
        if (_rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(_rented);
        _buffer = _rented = grown;
    }

    public void Byte(byte value) { Reserve(1); _buffer[_length++] = value; }
    public void UInt32(uint value) { Reserve(4); System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(_buffer[_length..], value); _length += 4; }
    public void Int32(int value) { Reserve(4); System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(_buffer[_length..], value); _length += 4; }
    public void Double(double value) { Reserve(8); System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(_buffer[_length..], BitConverter.DoubleToInt64Bits(value)); _length += 8; }

    /// <summary>The text alone, without a length (operations whose whole request is one text).</summary>
    public void RawText(ReadOnlySpan<char> text)
    {
        Reserve(Encoding.UTF8.GetMaxByteCount(text.Length));
        _length += Encoding.UTF8.GetBytes(text, _buffer[_length..]);
    }

    public void Text(ReadOnlySpan<char> text)
    {
        Reserve(4 + Encoding.UTF8.GetMaxByteCount(text.Length));
        var size = Encoding.UTF8.GetBytes(text, _buffer[(_length + 4)..]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(_buffer[_length..], (uint)size);
        _length += 4 + size;
    }

    public void Texts(IReadOnlyList<string> texts)
    {
        UInt32((uint)texts.Count);
        foreach (var text in texts) Text(text);
    }

    public void Dispose()
    {
        if (_rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(_rented);
        _rented = null;
    }
}

/// <summary>Reads a reply; a reply that does not have the expected shape throws <see cref="InvalidDataException"/> (caught at the switch).</summary>
internal ref struct WireReader(ReadOnlySpan<byte> data)
{
    private ReadOnlySpan<byte> _rest = data;

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > _rest.Length) throw new InvalidDataException("Blood reply is shorter than its layout.");
        var taken = _rest[..count];
        _rest = _rest[count..];
        return taken;
    }

    public readonly bool AtEnd => _rest.IsEmpty;
    public byte Byte() => Take(1)[0];
    public uint UInt32() => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public int Int32() => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    public double Double() => BitConverter.Int64BitsToDouble(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(Take(8)));
    public string Text() => Encoding.UTF8.GetString(Take(checked((int)UInt32())));
}
