using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AutoSourcarr.Core.Accounts;

/// <summary>
/// 0.6.1 (AUTH-7): time-based one-time codes for authenticator apps (RFC 6238 over RFC 4226): HMAC-SHA1, 6 digits,
/// 30-second steps. A code is accepted one step early or late (a phone clock that is a little off) and only once:
/// the caller keeps the last accepted step and passes it back. Uses the .NET runtime only.
/// </summary>
public static class Totp
{
    public const int Digits = 6, StepSeconds = 30, Window = 1, SecretBytes = 20;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>A new 160-bit secret from the system's random generator, in base32 (what authenticator apps take).</summary>
    public static string NewSecret() => Base32(RandomNumberGenerator.GetBytes(SecretBytes));

    public static long Step(long unixSeconds) => Math.DivRem(unixSeconds, StepSeconds, out var rest) - (rest < 0 ? 1 : 0);

    /// <summary>The code of one time step (RFC 4226 dynamic truncation).</summary>
    public static string Code(ReadOnlySpan<byte> secret, long step, int digits = Digits)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> mac = stackalloc byte[20];
        HMACSHA1.HashData(secret, counter, mac);
        var offset = mac[^1] & 0x0f;
        var value = (uint)(BinaryPrimitives.ReadInt32BigEndian(mac.Slice(offset, 4)) & 0x7fffffff);
        var modulus = 1u; for (var i = 0; i < digits; i++) modulus *= 10;
        return (value % modulus).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>
    /// The time step whose code this is, or null: the current step, one before or one after, and always later than
    /// <paramref name="lastStep"/> (a code that was accepted, and every older one, never works again). Every candidate
    /// is compared (constant time each), so timing does not tell which step matched.
    /// </summary>
    public static long? Match(ReadOnlySpan<byte> secret, string? code, long unixSeconds, long lastStep)
    {
        code = Digits6(code);
        if (code is null) return null;
        var given = Encoding.ASCII.GetBytes(code);
        var now = Step(unixSeconds);
        long? found = null;
        for (var step = now - Window; step <= now + Window; step++)
        {
            var same = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step)), given);
            if (same && step > lastStep && found is null) found = step;
        }
        return found;
    }

    /// <summary>Six digits as people type them ("123 456", "123-456"), or null when it is not a code from an app.</summary>
    public static string? Digits6(string? text)
    {
        if (text is null || text.Length > 16) return null;
        var digits = new string(text.Where(character => character is not (' ' or '-')).ToArray());
        return digits.Length == Digits && digits.All(character => character is >= '0' and <= '9') ? digits : null;
    }

    /// <summary>The address an authenticator app reads from the QR code (Google Authenticator key URI format).</summary>
    public static string Uri(string accountName, string secret) =>
        "otpauth://totp/AutoSourcarr:" + System.Uri.EscapeDataString(accountName) + "?secret=" + secret + "&issuer=AutoSourcarr";

    public static string Base32(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value; bits += 8;
            while (bits >= 5) { text.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) text.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return text.ToString();
    }

    /// <summary>Base32 without padding; spaces, dashes and case are ignored. Null when the text is not base32.</summary>
    public static byte[]? FromBase32(string? text)
    {
        if (text is null) return null;
        var bytes = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var character in text)
        {
            if (character is ' ' or '-' or '=') continue;
            var index = Alphabet.IndexOf(char.ToUpperInvariant(character), StringComparison.Ordinal);
            if (index < 0) return null;
            buffer = ((buffer << 5) | index) & 0xfff; bits += 5;
            if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return bytes.ToArray();
    }
}

/// <summary>
/// 0.6.1 (AUTH-9, SET-12): the instance's backup recovery codes, as far as accounts need them. SET-12 (the codes that
/// unlock secrets in backups) is its own package and brings the implementation; until then nothing implements this,
/// owner recovery by code answers "not available" and the server-side reset (AUTH_RESET_OWNER, AUTH-10) is the way back in.
/// </summary>
/// <summary>0.6.1 (audit s41): prepared new backup recovery codes, see <see cref="IInstanceRecoveryCodes.PrepareRotation"/>.</summary>
/// <param name="Id">0.6.1 (audit s42): names this replacement. Commit keeps the previous state of the codes under it; the
/// handover writes it into the accounts file together with the roles, so a start can tell a finished handover from one
/// that stopped between the two files.</param>
/// <param name="Undo">Puts the codes back as they were before Commit (the roles could not be written).</param>
/// <param name="Settle">Drops what Commit kept for Undo (the roles are written).</param>
public sealed record RecoveryCodeRotation(Action Commit, Action After, string? Id = null, Action? Undo = null, Action? Settle = null);

public interface IInstanceRecoveryCodes
{
    /// <summary>Codes exist on this instance (false: recovery by code is not offered).</summary>
    bool Available { get; }
    /// <summary>True when this is one of the instance's valid backup recovery codes. Whether a code is spent by this is
    /// the implementation's rule (SET-12); the caller limits the attempts.</summary>
    bool Verify(string code);
    /// <summary>The codes are replaced after ownership changed hands (AUTH-9); the new owner reads the new ones where SET-12 shows them.</summary>
    void Regenerate(string reason);
    /// <summary>
    /// 0.6.1 (audit s41): the replacement of the codes as two steps, so an owner handover can make it part of its own
    /// write. This call does the slow part (new codes and their keys) and writes nothing; the answer's Commit saves them
    /// (one file write; an exception means nothing was replaced) and After starts what follows (kept backups are
    /// wrapped again). Null: there are no codes to replace. Throws when the codes exist but cannot be read or replaced.
    /// </summary>
    RecoveryCodeRotation? PrepareRotation() => Available ? new(() => Regenerate("owner transfer"), () => { }) : null;
    /// <summary>0.6.1 (audit s40): a code was used to recover the owner sign-in. The codes are not spent by that, so the
    /// owner is told to replace them until they do.</summary>
    void UsedForRecovery() { }
}
