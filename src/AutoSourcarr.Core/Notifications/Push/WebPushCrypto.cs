using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace AutoSourcarr.Core.Notifications.Push;

/// <summary>
/// 0.6.1 (SET-11, web push): message encryption for Web Push (RFC 8291) in the aes128gcm content encoding (RFC 8188),
/// with .NET's own ECDH P-256, HKDF-SHA256 and AES-128-GCM. No package: the two libraries looked at on 2026-12-24
/// (WebPush 1.0.13, Lib.Net.Http.WebPush 3.3.1) bring BouncyCastle or a second package and their own HTTP handling,
/// and this is about sixty lines that the RFC's worked example (Appendix A) proves in the tests.
/// </summary>
public static class WebPushCrypto
{
    /// <summary>An uncompressed P-256 point: 0x04, X (32), Y (32).</summary>
    public const int PublicKeyLength = 65;
    public const int AuthSecretLength = 16, SaltLength = 16, RecordSize = 4096;
    /// <summary>The most plaintext one record carries: the record size less the padding delimiter and the tag.</summary>
    public const int MaxPlaintext = RecordSize - 1 - 16;

    public static string Encode(ReadOnlySpan<byte> bytes) => Base64Url.EncodeToString(bytes);

    /// <summary>Base64url with or without padding; null when the text is not base64url.</summary>
    public static byte[]? Decode(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 4096) return null;
        try { return Base64Url.DecodeFromChars(text.AsSpan().TrimEnd('=')); }
        catch (FormatException) { return null; }
    }

    /// <summary>The key pair of a P-256 public point (and its private scalar when given). Throws CryptographicException for a point that is not on the curve.</summary>
    public static ECParameters Parameters(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> privateKey = default)
    {
        if (publicKey.Length != PublicKeyLength || publicKey[0] != 4) throw new CryptographicException("Not an uncompressed P-256 public key.");
        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = publicKey.Slice(1, 32).ToArray(), Y = publicKey.Slice(33, 32).ToArray() },
            D = privateKey.IsEmpty ? null : privateKey.ToArray(),
        };
        parameters.Validate();
        return parameters;
    }

    public static byte[] PublicKey(ECParameters parameters) => [4, .. parameters.Q.X!, .. parameters.Q.Y!];

    /// <summary>
    /// A browser's public key, imported (which checks that the point is on the curve). Windows reports a point that
    /// is not on the curve as "platform not supported"; here it is the same CryptographicException as everywhere else.
    /// </summary>
    public static ECDiffieHellman Import(ReadOnlySpan<byte> publicKey)
    {
        var parameters = Parameters(publicKey);
        try { return ECDiffieHellman.Create(parameters); }
        catch (PlatformNotSupportedException error) { throw new CryptographicException("Not a valid P-256 public key.", error); }
    }

    /// <summary>
    /// One encrypted push message body: header (salt, record size, sender public key) and one record.
    /// <paramref name="sender"/> and <paramref name="salt"/> are fresh for every message; the tests pass the RFC's values.
    /// </summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> userAgentPublicKey, ReadOnlySpan<byte> authSecret,
        ECDiffieHellman? sender = null, byte[]? salt = null)
    {
        if (plaintext.Length > MaxPlaintext) throw new ArgumentException("The push message is too long for one record.", nameof(plaintext));
        if (authSecret.Length != AuthSecretLength) throw new CryptographicException("The authentication secret must be 16 bytes.");
        salt ??= RandomNumberGenerator.GetBytes(SaltLength);
        if (salt.Length != SaltLength) throw new ArgumentException("The salt must be 16 bytes.", nameof(salt));
        using var own = sender is null ? ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256) : null;
        var local = sender ?? own!;
        var senderPublic = PublicKey(local.ExportParameters(false));
        using var receiver = Import(userAgentPublicKey);
        var secret = local.DeriveRawSecretAgreement(receiver.PublicKey);
        try
        {
            // RFC 8291 section 3.4: combine the ECDH secret with the authentication secret, then RFC 8188 key and nonce.
            var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, secret, authSecret.ToArray());
            byte[] keyInfo = [.. "WebPush: info\0"u8, .. userAgentPublicKey, .. senderPublic];
            var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);
            var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
            var key = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
            var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

            var header = SaltLength + 4 + 1 + PublicKeyLength;
            var body = new byte[header + plaintext.Length + 1 + 16];
            salt.CopyTo(body, 0);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(SaltLength), RecordSize);
            body[SaltLength + 4] = PublicKeyLength;
            senderPublic.CopyTo(body, SaltLength + 5);
            // The last (and only) record ends with the delimiter 0x02; no further padding.
            byte[] padded = [.. plaintext, 2];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, padded, body.AsSpan(header, padded.Length), body.AsSpan(header + padded.Length, 16));
            CryptographicOperations.ZeroMemory(prkKey); CryptographicOperations.ZeroMemory(ikm); CryptographicOperations.ZeroMemory(prk); CryptographicOperations.ZeroMemory(key);
            return body;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
