using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Core.Notifications.Push;

/// <summary>
/// 0.6.1 (SET-11, web push): the instance's VAPID key pair (RFC 8292, P-256; the curve is fixed by the standard).
/// Made on first use and kept in <c>push-keys.json</c> next to config.json: the public key as base64url, the private
/// key encrypted with config.key like every other secret (AES-256-GCM, bound to the name
/// <see cref="PrivateKeyName"/>). Only the public key ever leaves this class; browsers subscribe with it, and a
/// subscription only accepts messages signed by this pair.
/// </summary>
public sealed class VapidKeys
{
    public const string FileName = "push-keys.json", PrivateKeyName = "push.vapid.private_key";
    /// <summary>Used as the JWT subject when the instance has no public https address (RFC 8292 asks for a contact URI; it names nobody).</summary>
    public const string NeutralSubject = "mailto:webpush@autosourcarr.invalid";
    /// <summary>A token is signed for this long (push services refuse more than 24 hours).</summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(2);
    private readonly string _root;
    private readonly object _gate = new();
    private (byte[] Public, byte[] Private)? _keys;

    private readonly Action? _replaced;

    /// <param name="configurationRoot">The folder of config.json and config.key.</param>
    /// <param name="replaced">Called once when the saved pair could not be read with this config.key and a new one was
    /// made: every device subscribed to the old key is dead and is forgotten by the caller.</param>
    public VapidKeys(string configurationRoot, Action? replaced = null) { _root = configurationRoot; _replaced = replaced; }

    public string FilePath => Path.Combine(_root, FileName);

    /// <summary>The public key browsers subscribe with (base64url of the uncompressed point). Makes the pair on first use.</summary>
    public string PublicKey() => WebPushCrypto.Encode(Load().Public);

    /// <summary>The Authorization header value for one push service: <c>vapid t=&lt;ES256 JWT&gt;, k=&lt;public key&gt;</c>.</summary>
    /// <param name="endpoint">The subscription's address; the token is for its origin only.</param>
    /// <param name="subject">A mailto: or https: URI. Null or anything else becomes <see cref="NeutralSubject"/>.</param>
    public string Authorization(Uri endpoint, string? subject, DateTimeOffset now)
    {
        var (publicKey, privateKey) = Load();
        var header = WebPushCrypto.Encode("{\"typ\":\"JWT\",\"alg\":\"ES256\"}"u8);
        var claims = new JsonObject
        {
            ["aud"] = endpoint.GetLeftPart(UriPartial.Authority),
            ["exp"] = (now + TokenLifetime).ToUnixTimeSeconds(),
            ["sub"] = Subject(subject),
        };
        var signed = header + "." + WebPushCrypto.Encode(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        using var key = ECDsa.Create(WebPushCrypto.Parameters(publicKey, privateKey));
        var signature = key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return "vapid t=" + signed + "." + WebPushCrypto.Encode(signature) + ", k=" + WebPushCrypto.Encode(publicKey);
    }

    /// <summary>The instance's public address when it is https (its origin only), else the neutral subject. Never a person's mail address.</summary>
    public static string Subject(string? publicAddress)
    {
        if (publicAddress is not null && publicAddress.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) && publicAddress.Length > 7) return publicAddress;
        return Uri.TryCreate((publicAddress ?? "").Trim(), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && url.Host.Length > 0 && !url.IsLoopback
            ? url.GetLeftPart(UriPartial.Authority) : NeutralSubject;
    }

    private (byte[] Public, byte[] Private) Load()
    {
        lock (_gate)
        {
            if (_keys is { } known) return known;
            var secrets = SettingsSecrets.Open(_root, create: true);
            var replaced = false;
            if (ConfigFiles.ReadBounded(FilePath) is { } saved)
            {
                try
                {
                    if (JsonNode.Parse(saved) is JsonObject row && WebPushCrypto.Decode(Text(row, "public_key")) is { Length: WebPushCrypto.PublicKeyLength } publicKey
                        && WebPushCrypto.Decode(secrets.Unprotect(PrivateKeyName, Text(row, "private_key"))) is { Length: 32 } privateKey)
                    {
                        using var check = ECDsa.Create(WebPushCrypto.Parameters(publicKey, privateKey));
                        return (_keys = (publicKey, privateKey)).Value;
                    }
                }
                // Another config.key (a restore without it) or an edited file: the old pair is lost, so a new one is made.
                catch (Exception error) when (error is JsonException or ConfigurationException or CryptographicException) { }
                replaced = true;
            }
            using var fresh = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var parameters = fresh.ExportParameters(true);
            var pair = (Public: WebPushCrypto.PublicKey(parameters), Private: parameters.D!);
            var file = new JsonObject
            {
                ["version"] = 1, ["created"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["public_key"] = WebPushCrypto.Encode(pair.Public), ["private_key"] = secrets.Protect(PrivateKeyName, WebPushCrypto.Encode(pair.Private)),
            };
            ConfigFiles.WriteAtomic(FilePath, Encoding.UTF8.GetBytes(file.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n"));
            _keys = pair;
            if (replaced) _replaced?.Invoke();
            return pair;
        }
    }

    private static string Text(JsonObject row, string name) => row[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}
