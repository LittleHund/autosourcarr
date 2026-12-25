using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Notifications.Push;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Connections;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Notifications;

/// <summary>
/// 0.6.1 (UI-15, SET-11 part 2): web push and the installed app. The encryption is proven against the worked example
/// of RFC 8291 (Appendix A) and by decrypting what the channel sends; the push services are a stub handler. No real
/// push service, browser or phone is contacted: that part needs the owner's device.
/// </summary>
public static class WebPushTests
{
    private sealed record Seen(string Url, Dictionary<string, string> Headers, byte[] Body);

    /// <summary>A browser's side of a subscription: its key pair and authentication secret.</summary>
    private sealed class Browser
    {
        private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        public byte[] Auth { get; } = RandomNumberGenerator.GetBytes(16);
        public byte[] Public => WebPushCrypto.PublicKey(_key.ExportParameters(false));
        public string P256dh => WebPushCrypto.Encode(Public);
        public string AuthText => WebPushCrypto.Encode(Auth);
        public string Text(byte[] body) => Encoding.UTF8.GetString(Decrypt(body, Public, _key.ExportParameters(true).D!, Auth));
    }

    /// <summary>The receiving side of RFC 8291, written out separately from the code under test.</summary>
    private static byte[] Decrypt(byte[] body, byte[] userAgentPublic, byte[] userAgentPrivate, byte[] auth)
    {
        var salt = body[..16];
        Check.Equal(4096u, BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16)));
        Check.Equal(65, (int)body[20]);
        var senderPublic = body[21..86];
        using var own = ECDiffieHellman.Create(WebPushCrypto.Parameters(userAgentPublic, userAgentPrivate));
        using var sender = ECDiffieHellman.Create(WebPushCrypto.Parameters(senderPublic));
        var secret = own.DeriveRawSecretAgreement(sender.PublicKey);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, HKDF.Extract(HashAlgorithmName.SHA256, secret, auth), 32, [.. "WebPush: info\0"u8, .. userAgentPublic, .. senderPublic]);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var key = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());
        var record = body[86..];
        var plain = new byte[record.Length - 16];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, record.AsSpan(0, plain.Length), record.AsSpan(plain.Length), plain);
        Check.Equal(2, (int)plain[^1]); // the delimiter of the last record
        return plain[..^1];
    }

    private static StubHandler Stub(List<Seen> seen, Func<int, HttpResponseMessage> answer) => new(request =>
    {
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(pair => pair.Key, pair => string.Join(",", pair.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content?.ReadAsByteArrayAsync().GetAwaiter().GetResult() ?? [];
        lock (seen) { seen.Add(new(request.RequestUri!.ToString(), headers, body)); return answer(seen.Count); }
    });

    private static NotificationMessage Message(string kind = NotificationKinds.TaskFailed, bool urgent = false, string text = "Import of 'Berserk' failed: the disk is full")
    {
        var at = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        return new("message-1", [new(kind, NotificationKinds.Find(kind)?.Title ?? "Event", text, urgent, 1, at, at)], at);
    }

    private static T Wait<T>(Task<T> task) { Check.True(task.Wait(TimeSpan.FromSeconds(30)), "finished in time"); return task.Result; }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AutoSourcarr.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found above the test output.");
    }

    public static void Register(TestSuite suite)
    {
        suite.Add("push encryption: the worked example of RFC 8291 (section 5, Appendix A) gives the published bytes", () =>
        {
            static byte[] B(string text) => WebPushCrypto.Decode(text.Replace(" ", "", StringComparison.Ordinal))!;
            var plaintext = B("V2hlbiBJIGdyb3cgdXAsIEkgd2FudCB0byBiZSBhIHdhdGVybWVsb24");
            Check.Equal("When I grow up, I want to be a watermelon", Encoding.ASCII.GetString(plaintext));
            var senderPublic = B("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIg Dll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
            var senderPrivate = B("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw");
            var receiverPublic = B("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcx aOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4");
            var receiverPrivate = B("q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94");
            var auth = B("BTBZMqHH6r4Tts7J_aSIgg");
            var salt = B("DGv6ra1nlYgDCS1FRnbzlw");
            using var sender = ECDiffieHellman.Create(WebPushCrypto.Parameters(senderPublic, senderPrivate));
            var body = WebPushCrypto.Encrypt(plaintext, receiverPublic, auth, sender, salt);
            // Section 5: the whole message body (header, ciphertext and tag).
            Check.Equal("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPT"
                + "pK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN", WebPushCrypto.Encode(body));
            // Header (86), text (41), delimiter (1) and tag (16). The example's "Content-Length: 145" is one more than the bytes it prints.
            Check.Equal(144, body.Length);
            // Appendix A: the 86-byte header and the ciphertext.
            Check.Equal("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8", WebPushCrypto.Encode(body.AsSpan(0, 86)));
            Check.Equal("8pfeW0KbunFT06SuDKoJH9Ql87S1QUrdirN6GcG7sFz1y1sqLgVi1VhjVkHsUoEsbI_0LpXMuGvnzQ", WebPushCrypto.Encode(body.AsSpan(86)));
            // The receiver of the example reads it back, and a fresh message (own key, own salt) differs every time.
            Check.Equal("When I grow up, I want to be a watermelon", Encoding.ASCII.GetString(Decrypt(body, receiverPublic, receiverPrivate, auth)));
            var first = WebPushCrypto.Encrypt(plaintext, receiverPublic, auth);
            var second = WebPushCrypto.Encrypt(plaintext, receiverPublic, auth);
            Check.True(!first.AsSpan().SequenceEqual(second) && !first.AsSpan(0, 16).SequenceEqual(second.AsSpan(0, 16)), "a new salt and sender key per message");
            Check.Equal("When I grow up, I want to be a watermelon", Encoding.ASCII.GetString(Decrypt(first, receiverPublic, receiverPrivate, auth)));
            // Refused: a point that is not on the curve, a wrong secret length, a message longer than one record.
            var offCurve = (byte[])receiverPublic.Clone(); offCurve[64] ^= 1;
            Check.Throws<CryptographicException>(() => WebPushCrypto.Encrypt(plaintext, offCurve, auth));
            Check.Throws<CryptographicException>(() => WebPushCrypto.Encrypt(plaintext, receiverPublic, auth[..15]));
            Check.Throws<ArgumentException>(() => WebPushCrypto.Encrypt(new byte[WebPushCrypto.MaxPlaintext + 1], receiverPublic, auth));
            Check.True(WebPushCrypto.Decode("not base64!") is null && WebPushCrypto.Decode("") is null && WebPushCrypto.Decode("QUJD=")!.Length == 3, "base64url with or without padding");
        });

        suite.Add("push keys: the VAPID token verifies with the public key, names the push service's origin and expires soon; the private key is stored encrypted and never returned", () =>
        {
            using var temp = new Sandbox();
            var keys = new VapidKeys(temp.Path);
            var publicKey = keys.PublicKey();
            var point = WebPushCrypto.Decode(publicKey)!;
            Check.True(point.Length == 65 && point[0] == 4, "an uncompressed P-256 point");
            var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
            var header = keys.Authorization(new Uri("https://fcm.googleapis.com/fcm/send/abc:def?x=1"), "https://manga.example.org/app/", now);
            Check.True(header.StartsWith("vapid t=", StringComparison.Ordinal) && header.EndsWith(", k=" + publicKey, StringComparison.Ordinal), header);
            var token = header["vapid t=".Length..header.IndexOf(", k=", StringComparison.Ordinal)].Split('.');
            Check.Equal(3, token.Length);
            Check.Equal("{\"typ\":\"JWT\",\"alg\":\"ES256\"}", Encoding.UTF8.GetString(WebPushCrypto.Decode(token[0])!));
            var claims = JsonNode.Parse(WebPushCrypto.Decode(token[1])!)!.AsObject();
            Check.Equal("https://fcm.googleapis.com", claims["aud"]!.GetValue<string>()); // the origin only: no path, no query
            Check.Equal("https://manga.example.org", claims["sub"]!.GetValue<string>()); // the instance's own address, never a person's mail address
            Check.Equal(now.AddHours(2).ToUnixTimeSeconds(), claims["exp"]!.GetValue<long>());
            Check.True(VapidKeys.TokenLifetime <= TimeSpan.FromHours(24), "push services refuse more than 24 hours");
            Check.Equal(3, claims.Count);
            var signature = WebPushCrypto.Decode(token[2])!;
            Check.Equal(64, signature.Length);
            using (var verify = ECDsa.Create(WebPushCrypto.Parameters(point)))
            {
                Check.True(verify.VerifyData(Encoding.ASCII.GetBytes(token[0] + "." + token[1]), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), "the signature verifies with the public key");
                Check.True(!verify.VerifyData(Encoding.ASCII.GetBytes(token[0] + "." + token[1] + "x"), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), "and only for this token");
            }
            // The subject: the public https address, else a neutral one (no address set, http, loopback).
            foreach (var address in new[] { null, "", "http://192.168.1.10:8282", "http://127.0.0.1:8282", "https://localhost", "not an address" })
                Check.Equal(VapidKeys.NeutralSubject, VapidKeys.Subject(address));
            Check.Equal("https://manga.example.org:8443", VapidKeys.Subject("https://manga.example.org:8443/x?y=1"));
            Check.True(VapidKeys.NeutralSubject.StartsWith("mailto:", StringComparison.Ordinal) && VapidKeys.NeutralSubject.EndsWith(".invalid", StringComparison.Ordinal), "names nobody");

            // On disk: the public key in clear, the private key encrypted with config.key; a second start reads the same pair.
            var file = File.ReadAllText(Path.Combine(temp.Path, VapidKeys.FileName));
            var saved = JsonNode.Parse(file)!.AsObject();
            Check.Equal(publicKey, saved["public_key"]!.GetValue<string>());
            Check.True(SettingsSecrets.IsProtected(saved["private_key"]!.GetValue<string>()), "encrypted like every other secret");
            Check.True(File.Exists(Path.Combine(temp.Path, SettingsSecrets.KeyFileName)), "config.key is the key");
            var privateKey = SettingsSecrets.Open(temp.Path, create: false).Unprotect(VapidKeys.PrivateKeyName, saved["private_key"]!.GetValue<string>());
            Check.True(!file.Contains(privateKey, StringComparison.Ordinal) && !header.Contains(privateKey, StringComparison.Ordinal), "the private key is nowhere in clear");
            var replaced = 0;
            Check.Equal(publicKey, new VapidKeys(temp.Path, () => replaced++).PublicKey());
            Check.Equal(0, replaced);
            // Another config.key (a restore without it): the pair cannot be read, a new one is made and the caller is told once.
            File.WriteAllText(Path.Combine(temp.Path, SettingsSecrets.KeyFileName), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "\n");
            var other = new VapidKeys(temp.Path, () => replaced++);
            Check.True(other.PublicKey() != publicKey && other.PublicKey() == other.PublicKey(), "a new pair");
            Check.Equal(1, replaced);
        });

        suite.Add("push subscriptions: only https addresses at a push service; devices are per user, capped, named from the browser and kept across a restart", () =>
        {
            using var temp = new Sandbox();
            var browser = new Browser();
            var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
            var store = new PushSubscriptions(temp.Path);
            var changes = 0; store.Changed += () => changes++;
            foreach (var endpoint in new[] { "http://fcm.googleapis.com/fcm/send/a", "https://user:pw@fcm.googleapis.com/a", "https://127.0.0.1/a", "https://192.168.1.10/a", "https://[::1]/a",
                "https://localhost/a", "https://nas/a", "ftp://push.example.org/a", "/relative", "", "https://push.example.org/a#frag", "https://push.example.org/" + new string('a', 3000) })
            {
                Check.True(PushSubscriptions.Problem(endpoint, browser.P256dh, browser.AuthText) is not null, "refused: " + endpoint);
                Check.Throws<ArgumentException>(() => store.Add("account:a", endpoint, browser.P256dh, browser.AuthText, "x", now));
            }
            Check.True(PushSubscriptions.Problem("https://fcm.googleapis.com/fcm/send/a", browser.P256dh, browser.AuthText) is null);
            Check.True(PushSubscriptions.Problem("https://fcm.googleapis.com/a", "AAAA", browser.AuthText) is not null && PushSubscriptions.Problem("https://fcm.googleapis.com/a", browser.P256dh, "AAAA") is not null
                && PushSubscriptions.Problem("https://fcm.googleapis.com/a", WebPushCrypto.Encode(new byte[65]), browser.AuthText) is not null, "keys are checked");
            var offCurve = browser.Public; offCurve[64] ^= 1;
            Check.True(PushSubscriptions.Problem("https://fcm.googleapis.com/a", WebPushCrypto.Encode(offCurve), browser.AuthText) is not null, "a point that is not on the curve is refused");
            Check.Equal(0, changes);

            var phone = store.Add("account:a", "https://fcm.googleapis.com/fcm/send/phone-a", browser.P256dh, browser.AuthText, "Chrome on Android", now);
            store.Add("account:a", "https://updates.push.services.mozilla.com/wpush/v2/laptop-a", browser.P256dh, browser.AuthText, "Firefox on Windows", now);
            var other = store.Add("account:b", "https://web.push.apple.com/QOtherUser", browser.P256dh, browser.AuthText, "Safari on iPhone", now);
            Check.Equal(16, phone.Id.Length);
            Check.Equal(PushSubscriptions.DeviceId("https://fcm.googleapis.com/fcm/send/phone-a"), phone.Id);
            Check.Equal("Chrome on Android,Firefox on Windows", string.Join(',', store.Devices("account:a").Select(device => device.Name)));
            Check.Equal("Safari on iPhone", store.Devices("account:b").Single().Name);
            Check.Equal(0, store.Devices("account:c").Count);
            // A user removes only their own device.
            Check.True(!store.Remove("account:a", other.Id) && !store.Remove("account:c", phone.Id) && store.Devices("account:b").Count == 1, "another user's device cannot be removed");
            // The same browser again refreshes its entry; another user enabling it in that browser takes it over.
            store.Add("account:a", "https://fcm.googleapis.com/fcm/send/phone-a", browser.P256dh, browser.AuthText, "Chrome on Android", now.AddDays(1));
            Check.True(store.Devices("account:a").Count == 2 && store.Devices("account:a").Single(device => device.Id == phone.Id).Created == now, "refreshed, not doubled");
            store.Add("account:b", "https://fcm.googleapis.com/fcm/send/phone-a", browser.P256dh, browser.AuthText, "Chrome on Android", now);
            Check.True(store.Devices("account:a").Count == 1 && store.Devices("account:b").Count == 2, "one browser belongs to one user");
            // Hide details: on until switched off, per user.
            Check.True(store.HideDetails("account:a") && store.HideDetails("nobody"));
            store.SetHideDetails("account:a", false);
            Check.True(!store.HideDetails("account:a") && store.HideDetails("account:b"));
            // The cap per user.
            for (var index = store.Devices("account:b").Count; index < PushSubscriptions.MaxDevicesPerUser; index++)
                store.Add("account:b", "https://fcm.googleapis.com/fcm/send/more-" + index, browser.P256dh, browser.AuthText, "Chrome on Android", now);
            Check.Throws<ArgumentException>(() => store.Add("account:b", "https://fcm.googleapis.com/fcm/send/one-too-many", browser.P256dh, browser.AuthText, "x", now));
            Check.True(changes > 4, "changes are announced (the hub forgets its cached targets)");

            store.Result(other.Id, now.AddHours(1), "");
            var again = new PushSubscriptions(temp.Path);
            Check.Equal(1, again.Devices("account:a").Count);
            Check.Equal(PushSubscriptions.MaxDevicesPerUser, again.Devices("account:b").Count);
            Check.True(!again.HideDetails("account:a") && again.Devices("account:b").Single(device => device.Id == other.Id).LastSent == now.AddHours(1));
            again.Expired(other.Id);
            Check.True(again.Devices("account:b").All(device => device.Id != other.Id));
            again.Clear();
            Check.True(again.All().Count == 0 && !again.HideDetails("account:a"), "the devices go, the choice stays");

            Check.Equal("Chrome on Android", PushSubscriptions.DeviceName("Mozilla/5.0 (Linux; Android 16; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Mobile Safari/537.36"));
            Check.Equal("Safari on iPhone", PushSubscriptions.DeviceName("Mozilla/5.0 (iPhone; CPU iPhone OS 19_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/19.2 Mobile/15E148 Safari/604.1"));
            Check.Equal("Firefox on Windows", PushSubscriptions.DeviceName("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:146.0) Gecko/20100101 Firefox/146.0"));
            Check.Equal("Edge on Windows", PushSubscriptions.DeviceName("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0"));
            Check.Equal("Safari on Mac", PushSubscriptions.DeviceName("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/19.2 Safari/605.1.15"));
            Check.Equal("Browser", PushSubscriptions.DeviceName(null));
        });

        suite.Add("push channel: an encrypted message with the VAPID signature and no app credential; details are hidden by default; 404/410 remove the device; a redirect is never followed", () =>
        {
            using var temp = new Sandbox();
            var browser = new Browser();
            var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
            var store = new PushSubscriptions(Path.Combine(temp.Path, "notifications"));
            var keys = new VapidKeys(temp.Path);
            var seen = new List<Seen>();
            var status = HttpStatusCode.Created;
            var enabled = true;
            var channel = new WebPushChannel(store, keys, () => enabled, () => "https://manga.example.org", () => Stub(seen, _ =>
            {
                var response = new HttpResponseMessage(status);
                if (status == HttpStatusCode.TooManyRequests) response.Headers.TryAddWithoutValidation("Retry-After", "120");
                if (status == HttpStatusCode.Found) response.Headers.Location = new Uri("https://evil.example.org/collect");
                return response;
            }), () => now);
            var phone = store.Add("account:a", "https://fcm.googleapis.com/fcm/send/phone-a", browser.P256dh, browser.AuthText, "Chrome on Android", now);
            var laptop = store.Add("account:b", "https://updates.push.services.mozilla.com/wpush/v2/laptop-b", browser.P256dh, browser.AuthText, "Firefox on Windows", now);

            // Targets: one per device, owned by its user, all under the one choice "push".
            var targets = channel.Targets();
            Check.Equal(WebPushChannel.TargetId("account:a", phone.Id) + "=account:a|" + WebPushChannel.TargetId("account:b", laptop.Id) + "=account:b", string.Join('|', targets.Select(target => target.Id + "=" + target.User)));
            Check.True(targets.All(target => target.Choice == "push" && target.Type == "push") && targets[0].Label == "Push (Chrome on Android)");

            var result = Wait(channel.SendAsync(targets[0], Message(), CancellationToken.None));
            Check.True(result.Ok, result.Error);
            var request = seen.Single();
            Check.Equal("https://fcm.googleapis.com/fcm/send/phone-a", request.Url);
            Check.Equal("aes128gcm", request.Headers["Content-Encoding"]);
            Check.Equal("application/octet-stream", request.Headers["Content-Type"]);
            Check.Equal("86400", request.Headers["TTL"]);
            Check.Equal("normal", request.Headers["Urgency"]);
            Check.True(request.Headers["Authorization"].StartsWith("vapid t=", StringComparison.Ordinal) && request.Headers["Authorization"].EndsWith(", k=" + keys.PublicKey(), StringComparison.Ordinal));
            var claims = JsonNode.Parse(WebPushCrypto.Decode(request.Headers["Authorization"]["vapid t=".Length..].Split(',')[0].Split('.')[1])!)!;
            Check.Equal("https://fcm.googleapis.com", claims["aud"]!.GetValue<string>());
            Check.Equal("https://manga.example.org", claims["sub"]!.GetValue<string>());
            // Nothing of the app goes along: no cookie, no admin token, no key header.
            Check.True(!request.Headers.Keys.Any(name => name.Contains("Cookie", StringComparison.OrdinalIgnoreCase) || name.StartsWith("X-", StringComparison.OrdinalIgnoreCase)), string.Join(',', request.Headers.Keys));
            Check.True(request.Headers["User-Agent"].StartsWith("AutoSourcarr", StringComparison.Ordinal));
            // The body is unreadable on the way and reads back on the device: hidden details by default.
            Check.True(!Encoding.Latin1.GetString(request.Body).Contains("Berserk", StringComparison.Ordinal), "encrypted");
            var payload = JsonNode.Parse(browser.Text(request.Body))!.AsObject();
            Check.Equal("A task failed", payload["title"]!.GetValue<string>());
            Check.Equal(WebPushChannel.HiddenBody, payload["body"]!.GetValue<string>());
            Check.Equal("Open AutoSourcarr for details.", WebPushChannel.HiddenBody);
            Check.Equal("/#/activity", payload["url"]!.GetValue<string>());
            Check.Equal("task-failed", payload["tag"]!.GetValue<string>());
            Check.True(!payload.ToJsonString().Contains("Berserk", StringComparison.Ordinal) && !payload.ToJsonString().Contains("disk", StringComparison.Ordinal), "nothing of the text with hidden details");
            Check.Equal(now, store.Devices("account:a").Single().LastSent!.Value);

            // Details shown when the user switched hiding off: the scrubbed text, shortened; an urgent message lives longer.
            store.SetHideDetails("account:a", false);
            Wait(channel.SendAsync(targets[0], Message(NotificationKinds.UpdateFailed, urgent: true, text: new string('x', 900)), CancellationToken.None));
            payload = JsonNode.Parse(browser.Text(seen[^1].Body))!.AsObject();
            Check.True(payload["body"]!.GetValue<string>().Length == WebPushChannel.MaxBodyLength && payload["body"]!.GetValue<string>().EndsWith('…') && payload["urgent"]!.GetValue<bool>());
            Check.Equal("/#/system", payload["url"]!.GetValue<string>());
            Check.True(seen[^1].Headers["TTL"] == "259200" && seen[^1].Headers["Urgency"] == "high");
            Check.True(seen[^1].Body.Length < 4096, "one small record: " + seen[^1].Body.Length);
            Check.Equal("Import of 'Berserk' failed: the disk is full", WebPushChannel.Payload(Message(), hideDetails: false)["body"]!.GetValue<string>());
            // The other user still hides, and a test message always shows its (fixed) text.
            Wait(channel.SendAsync(targets[1], Message(), CancellationToken.None));
            Check.Equal(WebPushChannel.HiddenBody, JsonNode.Parse(browser.Text(seen[^1].Body))!["body"]!.GetValue<string>());
            var test = new NotificationMessage("t", [new(NotificationKinds.Test, "Test notification", "AutoSourcarr can reach this channel.", false, 1, now, now)], now, Test: true);
            Check.Equal("AutoSourcarr can reach this channel.", WebPushChannel.Payload(test, hideDetails: true)["body"]!.GetValue<string>());
            Check.Equal("/#/settings/notifications", WebPushChannel.Payload(test, hideDetails: true)["url"]!.GetValue<string>());
            foreach (var kind in NotificationKinds.All) Check.True(WebPushChannel.Route(kind.Id).StartsWith("/#/", StringComparison.Ordinal), kind.Id);
            // 0.6.2: the guest kinds open the pages where an admin decides them.
            Check.True(WebPushChannel.Route(NotificationKinds.RequestNew) == "/#/requests" && WebPushChannel.Route(NotificationKinds.RequestDone) == "/#/requests" && WebPushChannel.Route(NotificationKinds.GuestReport) == "/#/reports", "guest kinds open Requests and Reports");

            // 429: wait as long as the service says. 5xx: retried. A redirect is not followed and not retried.
            status = HttpStatusCode.TooManyRequests;
            result = Wait(channel.SendAsync(targets[0], Message(), CancellationToken.None));
            Check.True(!result.Ok && !result.Permanent && result.RetryAfter == TimeSpan.FromSeconds(120), result.Error);
            Check.True(store.Devices("account:a").Single().LastError.Contains("429", StringComparison.Ordinal));
            status = HttpStatusCode.BadGateway;
            result = Wait(channel.SendAsync(targets[0], Message(), CancellationToken.None));
            Check.True(!result.Ok && !result.Permanent);
            status = HttpStatusCode.Found;
            var before = seen.Count;
            result = Wait(channel.SendAsync(targets[0], Message(), CancellationToken.None));
            Check.True(!result.Ok && result.Permanent && seen.Count == before + 1 && seen.All(item => !item.Url.Contains("evil", StringComparison.Ordinal)), "a redirect is never followed");
            status = HttpStatusCode.Forbidden;
            result = Wait(channel.SendAsync(targets[0], Message(), CancellationToken.None));
            Check.True(!result.Ok && result.Permanent && store.Devices("account:a").Count == 1, "a refused signature keeps the device");
            // 410 (and 404): the subscription ended; the device is removed and the other user's stays.
            status = HttpStatusCode.Gone;
            result = Wait(channel.SendAsync(targets[0], Message(), CancellationToken.None));
            Check.True(!result.Ok && result.Permanent && result.Error.Contains("removed", StringComparison.Ordinal), result.Error);
            Check.True(store.Devices("account:a").Count == 0 && store.Devices("account:b").Count == 1);
            Check.True(!result.Error.Contains("fcm.googleapis.com/fcm/send", StringComparison.Ordinal), "the device's address is not in the message");
            status = HttpStatusCode.NotFound;
            Wait(channel.SendAsync(targets[1], Message(), CancellationToken.None));
            Check.Equal(0, store.All().Count);
            result = Wait(channel.SendAsync(targets[1], Message(), CancellationToken.None));
            Check.True(!result.Ok && result.Permanent, "a removed device is not sent to");
            // Switched off: no targets and nothing sent.
            store.Add("account:a", "https://fcm.googleapis.com/fcm/send/phone-a", browser.P256dh, browser.AuthText, "Chrome on Android", now);
            enabled = false; before = seen.Count;
            Check.Equal(0, channel.Targets().Count);
            Check.True(!Wait(channel.SendAsync(targets[0], Message(), CancellationToken.None)).Ok && seen.Count == before);
        });

        suite.Add("push in the hub: only the device's own user decides, urgent kinds are on by default, quiet hours and grouping apply, a 429 is waited out", () =>
        {
            using var rig = new NotificationHubTests.Rig();
            var browserA = new Browser(); var browserB = new Browser();
            var store = new PushSubscriptions(rig.Directory);
            var seen = new List<Seen>();
            var limited = 0;
            var channel = new WebPushChannel(store, new VapidKeys(rig.Temp.Path), () => true, () => null, () => Stub(seen, _ =>
            {
                if (limited-- <= 0) return new HttpResponseMessage(HttpStatusCode.Created);
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.TryAddWithoutValidation("Retry-After", "7");
                return response;
            }), () => rig.Now);
            var hub = rig.Hub(channel);
            store.Changed += hub.InvalidateTargets;
            rig.Admins.AddRange(["account:a", "account:b"]);
            store.Add("account:a", "https://fcm.googleapis.com/fcm/send/phone-a", browserA.P256dh, browserA.AuthText, "Chrome on Android", rig.Now);
            store.Add("account:b", "https://web.push.apple.com/QPhoneB", browserB.P256dh, browserB.AuthText, "Safari on iPhone", rig.Now);
            string Sent(Seen request) => request.Url.Contains("phone-a", StringComparison.Ordinal) ? "a:" + JsonNode.Parse(browserA.Text(request.Body))!["title"] : "b:" + JsonNode.Parse(browserB.Text(request.Body))!["title"];

            // Both users see one choice "push"; A's choice for a kind does not reach B's device.
            Check.Equal("push", string.Join(',', hub.TargetsFor("account:a").Select(target => target.Choice)));
            Check.Equal(1, hub.TargetsFor("account:b").Count);
            NotificationHubTests.Choose(hub, "account:a", NotificationKinds.TaskFailed, "push");
            for (var index = 0; index < 30; index++) hub.Raise(NotificationKinds.TaskFailed, "Library scan failed");
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal(0, seen.Count); // grouping: nothing before the window closes
            rig.Now += TimeSpan.FromMinutes(5);
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal("a:A task failed (30 times)", string.Join('|', seen.Select(Sent)));

            // An urgent kind is on by default for every user's devices, and is sent at once.
            seen.Clear();
            hub.Raise(NotificationKinds.LoginBurst, "Many failed sign-ins from 203.0.113.9");
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal("a:Many failed sign-ins|b:Many failed sign-ins", string.Join('|', seen.Select(Sent).Order()));

            // Quiet hours of the device's owner hold a normal message; B (no quiet hours, kind not chosen) gets nothing.
            seen.Clear();
            NotificationHubTests.Quiet(hub, "account:a", "11:00-13:00");
            hub.Raise(NotificationKinds.TaskFailed, "Import failed");
            rig.Now += TimeSpan.FromMinutes(5);
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal(0, seen.Count);
            rig.Now = new DateTimeOffset(2026, 12, 24, 13, 0, 0, TimeSpan.Zero);
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal("a:A task failed", string.Join('|', seen.Select(Sent)));

            // 429 with Retry-After 7: the next attempt comes after 7 seconds, not before.
            seen.Clear(); limited = 1;
            hub.Raise(NotificationKinds.UpdateFailed, "Rolled back");
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal(2, seen.Count); // one refused (whichever came first), one accepted
            rig.Now += TimeSpan.FromSeconds(6);
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal(2, seen.Count);
            rig.Now += TimeSpan.FromSeconds(1);
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal(3, seen.Count);
            Check.True(hub.History("account:a").Concat(hub.History("account:b")).Any(row => row!["status"]!.GetValue<string>() == "retry" && row["type"]!.GetValue<string>() == "push"), "a retry row for the device's own user");
            Check.Equal(0, hub.History(null).Count); // push rows are nobody else's to see

            // The test button reaches only the caller's own devices.
            seen.Clear();
            var results = Wait(hub.SendTestAsync("account:b", "push", CancellationToken.None));
            Check.True(results.Count == 1 && results[0].Result.Ok && seen.Single().Url.Contains("apple", StringComparison.Ordinal));
            Check.Equal("AutoSourcarr can reach this channel. Sent with the test button on the Notifications tab.", JsonNode.Parse(browserB.Text(seen[0].Body))!["body"]!.GetValue<string>());
        });

        suite.Add("push v1: a user adds, lists and removes only their own devices; no address or key is answered; the test button sends to them; off answers 409", () =>
        {
            using var rig = new NotificationHubTests.Rig();
            var browser = new Browser();
            var store = new PushSubscriptions(rig.Directory);
            var seen = new List<Seen>();
            var enabled = true;
            var channel = new WebPushChannel(store, new VapidKeys(rig.Temp.Path), () => enabled, () => "https://manga.example.org", () => Stub(seen, _ => new HttpResponseMessage(HttpStatusCode.Created)), () => rig.Now);
            var hub = rig.Hub(channel);
            store.Changed += hub.InvalidateTargets;
            var settings = new AutoSourcarrSettings { AdminToken = "admin" };
            var services = new ApiV1Services(() => settings, rig.Temp.Path, null)
            {
                Notifications = new NotificationsV1Services { Hub = hub, Options = () => rig.Options },
                Push = new PushV1Services { Channel = channel, Hub = hub, PublicAddress = () => "https://manga.example.org", UserName = key => key["account:".Length..].ToUpperInvariant() },
            };
            using var host = new HostBuilder().ConfigureWebHost(builder => builder.UseTestServer().ConfigureServices(collection => collection.AddRouting()).Configure(app =>
            {
                // Two signed-in admins and a reader device, as the access check would have resolved them.
                app.Use((Func<HttpContext, RequestDelegate, Task>)((context, next) =>
                {
                    var who = context.Request.Headers["X-Test-User"].ToString();
                    if (who == "reader") context.Items[AccessControlMiddleware.CallerItem] = new Caller(Role.Reader, "device", "key");
                    else if (who.Length > 0) context.Items[AccessControlMiddleware.CallerItem] = new Caller(who == "olga" ? Role.Owner : Role.Admin, who, "session", who);
                    return next(context);
                }));
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapApiV1(services));
            })).Build();
            host.StartAsync().GetAwaiter().GetResult();
            using var client = host.GetTestServer().CreateClient();
            var answers = new List<string>();
            (HttpStatusCode Status, JsonObject Body) Send(HttpMethod method, string path, string? user, JsonObject? body = null, string agent = "Mozilla/5.0 (Linux; Android 16) Chrome/143.0 Mobile Safari/537.36")
            {
                using var request = new HttpRequestMessage(method, "/api/v1" + path);
                if (user is not null) request.Headers.Add("X-Test-User", user);
                request.Headers.TryAddWithoutValidation("User-Agent", agent);
                if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = client.SendAsync(request).GetAwaiter().GetResult();
                var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                answers.Add(text);
                return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
            }
            JsonObject Subscription(string endpoint) => new() { ["endpoint"] = endpoint, ["expirationTime"] = null, ["keys"] = new JsonObject { ["p256dh"] = browser.P256dh, ["auth"] = browser.AuthText } };

            var (status, overview) = Send(HttpMethod.Get, "/push", "ada");
            Check.True(status == HttpStatusCode.OK, overview.ToJsonString());
            Check.True(overview["enabled"]!.GetValue<bool>() && overview["hide_details"]!.GetValue<bool>() && overview["devices"]!.AsArray().Count == 0);
            Check.Equal(channel.Keys.PublicKey(), overview["public_key"]!.GetValue<string>());
            Check.True(overview["install"]!["ready"]!.GetValue<bool>() && overview["install"]!["public_address"]!.GetValue<string>() == "https://manga.example.org");
            Check.Equal(HttpStatusCode.Unauthorized, Send(HttpMethod.Get, "/push", null).Status);
            Check.Equal(HttpStatusCode.Forbidden, Send(HttpMethod.Get, "/push", "reader").Status);
            Check.Equal(HttpStatusCode.Forbidden, Send(HttpMethod.Post, "/push/subscriptions", "reader", Subscription("https://fcm.googleapis.com/fcm/send/x")).Status);

            (status, overview) = Send(HttpMethod.Post, "/push/subscriptions", "ada", Subscription("https://fcm.googleapis.com/fcm/send/ada-phone"));
            Check.True(status == HttpStatusCode.OK, overview.ToJsonString());
            var adaPhone = overview["device"]!.GetValue<string>();
            Check.Equal("Chrome on Android", overview["devices"]!.AsArray().Single()!["name"]!.GetValue<string>());
            Check.Equal(adaPhone, overview["devices"]![0]!["id"]!.GetValue<string>());
            Check.True(hub.Preferences.SavedUsers().Contains("account:ada"), "the device's owner became a recipient");
            (status, overview) = Send(HttpMethod.Post, "/push/subscriptions", "bob", Subscription("https://web.push.apple.com/QBobPhone"), "Mozilla/5.0 (iPhone; CPU iPhone OS 19_2 like Mac OS X) Version/19.2 Mobile/15E148 Safari/604.1");
            var bobPhone = overview["device"]!.GetValue<string>();
            Check.Equal("Safari on iPhone", overview["devices"]!.AsArray().Single()!["name"]!.GetValue<string>());
            // Refused subscriptions.
            foreach (var endpoint in new[] { "http://fcm.googleapis.com/fcm/send/x", "https://192.168.1.5/x", "https://localhost/x", "" })
                Check.Equal(HttpStatusCode.BadRequest, Send(HttpMethod.Post, "/push/subscriptions", "ada", Subscription(endpoint)).Status);
            Check.Equal(HttpStatusCode.BadRequest, Send(HttpMethod.Post, "/push/subscriptions", "ada", new JsonObject { ["endpoint"] = "https://fcm.googleapis.com/fcm/send/x" }).Status);

            // Each user lists only their own, and cannot remove the other's (answered like a device that does not exist).
            Check.Equal(adaPhone, string.Join(',', Send(HttpMethod.Get, "/push", "ada").Body["devices"]!.AsArray().Select(row => row!["id"]!.GetValue<string>())));
            Check.Equal(bobPhone, string.Join(',', Send(HttpMethod.Get, "/push", "bob").Body["devices"]!.AsArray().Select(row => row!["id"]!.GetValue<string>())));
            Check.Equal(HttpStatusCode.NotFound, Send(HttpMethod.Delete, "/push/subscriptions/" + bobPhone, "ada").Status);
            Check.Equal(HttpStatusCode.NotFound, Send(HttpMethod.Delete, "/push/subscriptions/nope", "ada").Status);
            Check.Equal(1, store.Devices("account:bob").Count);

            // The Notifications tab now offers the one column "push" to each of them, and the test button reaches only the caller's device.
            var tab = Send(HttpMethod.Get, "/notifications", "ada").Body;
            Check.Equal("push:push", string.Join('|', tab["channels"]!.AsArray().Select(row => row!["id"]!.GetValue<string>() + ":" + row["type"]!.GetValue<string>())));
            Check.True(tab["effective"]![NotificationKinds.LoginBurst]!.AsArray().Count == 1 && tab["effective"]![NotificationKinds.TaskFailed]!.AsArray().Count == 0, "urgent on, others off until chosen");
            var test = Send(HttpMethod.Post, "/notifications/test", "ada", new JsonObject { ["channel"] = "push" }).Body;
            Check.True(test["sent"]!.GetValue<int>() == 1 && seen.Single().Url.EndsWith("/ada-phone", StringComparison.Ordinal), test.ToJsonString());
            // 0.6.1 (audit p11b): the button is not a way to flood a channel, and what it sent to Ada's device is in Ada's history only.
            Check.Equal(HttpStatusCode.TooManyRequests, Send(HttpMethod.Post, "/notifications/test", "ada", new JsonObject { ["channel"] = "push" }).Status);
            Check.Equal(1, seen.Count);
            Check.Equal(1, test["history"]!.AsArray().Count);
            Check.True(Send(HttpMethod.Get, "/notifications", "ada").Body["history"]!.AsArray().Single()!["channel"]!.GetValue<string>() == "Push (Chrome on Android)");
            Check.True(Send(HttpMethod.Get, "/notifications", "bob").Body["history"]!.AsArray().Count == 0 && Send(HttpMethod.Get, "/notifications/history", "bob").Body["items"]!.AsArray().Count == 0, "another user's device is not in my history");
            Check.Equal(1, Send(HttpMethod.Get, "/notifications/history", "ada").Body["items"]!.AsArray().Count);

            // The profile tag (for the browser's own note) is opaque and per user; only the owner is offered the list of all devices.
            var adaView = Send(HttpMethod.Get, "/push", "ada").Body; var olgaView = Send(HttpMethod.Get, "/push", "olga").Body;
            Check.True(adaView["profile"]!.GetValue<string>().Length == 12 && adaView["profile"]!.GetValue<string>() != olgaView["profile"]!.GetValue<string>() && !adaView["profile"]!.GetValue<string>().Contains("ada", StringComparison.Ordinal));
            Check.True(!adaView["all_devices"]!.GetValue<bool>() && olgaView["all_devices"]!.GetValue<bool>());
            Check.Equal(HttpStatusCode.Forbidden, Send(HttpMethod.Get, "/push/devices", "ada").Status);
            Check.Equal(HttpStatusCode.Forbidden, Send(HttpMethod.Get, "/push/devices", "reader").Status);
            Check.Equal(HttpStatusCode.Unauthorized, Send(HttpMethod.Get, "/push/devices", null).Status);
            var all = Send(HttpMethod.Get, "/push/devices", "olga").Body["devices"]!.AsArray();
            Check.Equal("ADA:Chrome on Android|BOB:Safari on iPhone", string.Join('|', all.Select(row => row!["user"]!.GetValue<string>() + ":" + row["name"]!.GetValue<string>()).Order()));
            Check.True(!all.ToJsonString().Contains("account:", StringComparison.Ordinal) && all.All(row => row!["receiving"]!.GetValue<bool>()), all.ToJsonString());
            // The owner revokes one device of another user; an admin cannot, and a made-up ref answers 404.
            Send(HttpMethod.Post, "/push/subscriptions", "cy", Subscription("https://updates.push.services.mozilla.com/wpush/v2/cy-laptop"), "Mozilla/5.0 (Windows NT 10.0; rv:146.0) Gecko/20100101 Firefox/146.0");
            var cyRef = Send(HttpMethod.Get, "/push/devices", "olga").Body["devices"]!.AsArray().Single(row => row!["user"]!.GetValue<string>() == "CY")!["ref"]!.GetValue<string>();
            Check.Equal(HttpStatusCode.Forbidden, Send(HttpMethod.Delete, "/push/devices/" + cyRef, "ada").Status);
            Check.Equal(HttpStatusCode.NotFound, Send(HttpMethod.Delete, "/push/devices/000000000000-0000000000000000", "olga").Status);
            Check.Equal(1, store.Devices("account:cy").Count);
            Check.Equal(2, Send(HttpMethod.Delete, "/push/devices/" + cyRef, "olga").Body["devices"]!.AsArray().Count);
            Check.Equal(0, store.Devices("account:cy").Count);

            // Hide details is the caller's own choice.
            Check.Equal(HttpStatusCode.BadRequest, Send(HttpMethod.Put, "/push/preferences", "ada", new JsonObject { ["hide_details"] = "no" }).Status);
            Check.Equal(false, Send(HttpMethod.Put, "/push/preferences", "ada", new JsonObject { ["hide_details"] = false }).Body["hide_details"]!.GetValue<bool>());
            Check.True(Send(HttpMethod.Get, "/push", "bob").Body["hide_details"]!.GetValue<bool>());

            // No answer carries a device's address, its keys or anything of the private key.
            foreach (var text in answers)
                foreach (var secret in new[] { "ada-phone", "QBobPhone", "cy-laptop", "fcm/send", "wpush", browser.P256dh, browser.AuthText, "private", "account:" })
                    Check.True(!text.Contains(secret, StringComparison.Ordinal), secret + " in: " + text);

            Check.Equal(0, Send(HttpMethod.Delete, "/push/subscriptions/" + adaPhone, "ada").Body["devices"]!.AsArray().Count);
            Check.True(store.Devices("account:ada").Count == 0 && store.Devices("account:bob").Count == 1);
            Check.Equal(0, Send(HttpMethod.Get, "/notifications", "ada").Body["channels"]!.AsArray().Count);

            // PUSH_ENABLED off: nothing is added, the overview says so and hands out no key.
            enabled = false;
            Check.Equal(HttpStatusCode.Conflict, Send(HttpMethod.Post, "/push/subscriptions", "ada", Subscription("https://fcm.googleapis.com/fcm/send/ada-phone")).Status);
            overview = Send(HttpMethod.Get, "/push", "ada").Body;
            Check.True(!overview["enabled"]!.GetValue<bool>() && overview["public_key"]!.GetValue<string>().Length == 0);
            host.StopAsync().GetAwaiter().GetResult();
            Check.True(new ApiV1Services(() => settings, rig.Temp.Path, null).Push is null, "without the channel the routes answer 503");

            // The HTTPS check in plain words (UI-15): not set, http, https.
            Check.True(!PushV1Endpoints.InstallCheck("http://127.0.0.1:8282")["public_address_set"]!.GetValue<bool>() && PushV1Endpoints.InstallCheck("")["message"]!.GetValue<string>().StartsWith("No public address is set", StringComparison.Ordinal));
            var http = PushV1Endpoints.InstallCheck("http://192.168.1.10:8282");
            Check.True(http["public_address_set"]!.GetValue<bool>() && !http["ready"]!.GetValue<bool>() && http["message"]!.GetValue<string>().Contains("uses http.", StringComparison.Ordinal), http.ToJsonString());
            var https = PushV1Endpoints.InstallCheck("https://manga.example.org/");
            Check.True(https["ready"]!.GetValue<bool>() && https["message"]!.GetValue<string>().Contains("https://manga.example.org uses https", StringComparison.Ordinal), https.ToJsonString());
        });

        suite.Add("install: the manifest follows APP_ICON with real 192 and 512 icons and a maskable one; manifest and service worker are signed-in fetches, never cached; the worker keeps no copy of anything", () => Install().GetAwaiter().GetResult());
    }

    private static async Task Install()
    {
        var shipped = Path.Combine(RepositoryRoot(), "autosourcarr", "app", "static");
        // The shipped icons of every set: real PNG files of the size the manifest names.
        foreach (var set in AppIcons.Sets)
            foreach (var (file, size) in new[] { ("app-icon-192.png", 192), ("app-icon-512.png", 512), ("app-icon-maskable-512.png", 512) })
            {
                var icon = AppIcons.Resolve(shipped, set, file);
                Check.True(icon is not null && icon.Value.Path.Contains(set == AppIcons.Default ? "icons" : set, StringComparison.Ordinal), set + "/" + file);
                var bytes = File.ReadAllBytes(icon!.Value.Path);
                Check.True(bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) && Encoding.ASCII.GetString(bytes, 12, 4) == "IHDR", "a PNG: " + set + "/" + file);
                Check.Equal(size, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)));
                Check.Equal(size, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
                // A maskable icon fills its square (colour type 2: no transparency), so a round or squircle mask has no holes.
                if (file.Contains("maskable", StringComparison.Ordinal)) Check.Equal(2, (int)bytes[25]);
            }
        var manifest = AppIcons.Manifest(shipped, "gold");
        Check.Equal("AutoSourcarr|AutoSourcarr|/|/|standalone|/", string.Join('|', new[] { "name", "short_name", "start_url", "scope", "display", "id" }.Select(name => manifest[name]!.GetValue<string>())));
        Check.True(manifest["background_color"]!.GetValue<string>() == "#1B1F26" && manifest["theme_color"]!.GetValue<string>() == "#12161D", "the default theme's colours");
        var theme = File.ReadAllText(Path.Combine(shipped, "theme.js"));
        Check.True(theme.Contains("dark:{bg:'#1B1F26'", StringComparison.Ordinal) && theme.Contains("chrome:'#12161D'", StringComparison.Ordinal), "the colours are those of the default theme (theme.js)");
        Check.Equal("/app-icon/app-icon-192.png?v=gold 192x192 any|/app-icon/app-icon-512.png?v=gold 512x512 any|/app-icon/app-icon-maskable-512.png?v=gold 512x512 maskable",
            string.Join('|', manifest["icons"]!.AsArray().Select(icon => icon!["src"] + " " + icon["sizes"] + " " + icon["purpose"])));
        Check.True(manifest["icons"]!.AsArray().All(icon => icon!["type"]!.GetValue<string>() == "image/png"));
        Check.True(AppIcons.Manifest(shipped, "nope")["icons"]![0]!["src"]!.GetValue<string>().EndsWith("?v=classic", StringComparison.Ordinal), "an unknown set is the classic one");

        // The pages: the manifest link asks with the sign-in (decision Q9) and carries the icon set like the icon links.
        var index = File.ReadAllText(Path.Combine(shipped, "index.html"));
        Check.True(index.Contains("<link rel=\"manifest\" href=\"/manifest.webmanifest\" crossorigin=\"use-credentials\"/>", StringComparison.Ordinal), "manifest link with credentials");
        Check.True(index.Contains("<meta name=\"theme-color\" content=\"#12161D\"/>", StringComparison.Ordinal));
        Check.True(AppIcons.Links(index, "gear10").Contains("href=\"/manifest.webmanifest?v=gear10\" crossorigin=\"use-credentials\"", StringComparison.Ordinal), "the link names the set");
        Check.True(!File.ReadAllText(Path.Combine(shipped, "login.html")).Contains("manifest", StringComparison.Ordinal), "the sign-in page is not installable on its own");

        // The service worker source: it keeps no copy of anything and touches no data request.
        var worker = File.ReadAllText(Path.Combine(shipped, PushV1Endpoints.WorkerFile));
        foreach (var forbidden in new[] { "caches", "cache.put", "cache.add", "indexedDB", "/api/", "importScripts", "localStorage", "precache" })
            Check.True(!worker.Contains(forbidden, StringComparison.Ordinal), "the worker must not use " + forbidden);
        Check.True(worker.Contains("self.skipWaiting()", StringComparison.Ordinal) && worker.Contains("self.clients.claim()", StringComparison.Ordinal), "a new worker takes over at once");
        Check.True(worker.Contains("if (request.mode !== 'navigate' || request.method !== 'GET') return;", StringComparison.Ordinal), "only page loads pass through the handler");
        Check.Equal(1, worker.Split("respondWith(").Length - 1);
        Check.True(worker.Contains("addEventListener('push'", StringComparison.Ordinal) && worker.Contains("addEventListener('notificationclick'", StringComparison.Ordinal) && worker.Contains("showNotification(", StringComparison.Ordinal));
        Check.True(PushV1Endpoints.RetiredWorker.Contains("self.registration.unregister()", StringComparison.Ordinal) && !PushV1Endpoints.RetiredWorker.Contains("fetch", StringComparison.Ordinal));

        // Through the app: signed-in fetches with the right headers; nothing new is public.
        using var temp = new Sandbox();
        var settings = new AutoSourcarrSettings
        {
            DataDir = Path.Combine(temp.Path, "data"), SettingsConfigDir = Path.Combine(temp.Path, "config"), SourceEngineMode = "external",
            SourceSuwayomiUrl = "http://127.0.0.1:1", AdminToken = "configured-admin-token", AutosourcarrReaderApiToken = "configured-reader-token", AuthMethod = "forms",
        };
        var runtime = await ApplicationRuntime.CreateExternalForTestsAsync(settings, settings.SettingsConfigDir);
        await using var _ = runtime;
        var assets = Path.Combine(temp.Path, "assets");
        Directory.CreateDirectory(Path.Combine(assets, "icons", "gold"));
        File.WriteAllText(Path.Combine(assets, "index.html"), "<link rel=\"manifest\" href=\"/manifest.webmanifest\" crossorigin=\"use-credentials\"/>");
        File.WriteAllText(Path.Combine(assets, "login.html"), "login-page");
        File.WriteAllText(Path.Combine(assets, PushV1Endpoints.WorkerFile), "/* the worker */ self.addEventListener('push',()=>{});");
        foreach (var file in AppIcons.Files.Keys) { File.WriteAllText(Path.Combine(assets, "icons", file), "classic"); File.WriteAllText(Path.Combine(assets, "icons", "gold", file), "gold"); }
        using var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => services.AddRouting()).Configure(app => runtime.ConfigureHttp(app, assets))).Build();
        await host.StartAsync();
        using var anonymous = host.GetTestClient();
        using var admin = host.GetTestClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Token", "configured-admin-token");
        admin.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");

        foreach (var path in new[] { AppIcons.ManifestPath, PushV1Endpoints.WorkerPath })
        {
            Check.Equal(AccessLevel.Guest, AccessPolicy.Required("GET", path)); // signed in; not one of the public paths
            Check.Equal(HttpStatusCode.Redirect, (await anonymous.GetAsync(path)).StatusCode);
        }
        Check.Equal(AccessLevel.Admin, AccessPolicy.Required("POST", "/api/v1/push/subscriptions"));
        Check.Equal(AccessLevel.Admin, AccessPolicy.Required("GET", "/api/v1/push"));
        Check.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/push")).StatusCode);

        var answer = await admin.GetAsync(AppIcons.ManifestPath);
        Check.Equal(HttpStatusCode.OK, answer.StatusCode);
        Check.Equal("application/manifest+json", answer.Content.Headers.ContentType!.MediaType);
        Check.Equal("no-cache", answer.Headers.CacheControl!.ToString());
        Check.True(answer.Headers.ETag!.Tag.Contains("classic", StringComparison.Ordinal), "the ETag names the icon set: " + answer.Headers.ETag);
        var served = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
        Check.True(served["icons"]!.AsArray().Count == 3 && served["icons"]!.AsArray().All(icon => icon!["src"]!.GetValue<string>().EndsWith("?v=classic", StringComparison.Ordinal)));
        var classicTag = answer.Headers.ETag;

        var editor = runtime.ApiV1!.Editor;
        using (var change = System.Text.Json.JsonDocument.Parse("\"gold\""))
            editor.Save(new Dictionary<string, System.Text.Json.JsonElement> { ["APP_ICON"] = change.RootElement }, editor.Revision());
        // A browser that holds the classic manifest asks "changed?" and gets the gold one, not 304.
        using (var conditional = new HttpRequestMessage(HttpMethod.Get, AppIcons.ManifestPath))
        {
            conditional.Headers.IfNoneMatch.Add(classicTag);
            answer = await admin.SendAsync(conditional);
        }
        Check.Equal(HttpStatusCode.OK, answer.StatusCode);
        served = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
        Check.True(served["icons"]!.AsArray().All(icon => icon!["src"]!.GetValue<string>().EndsWith("?v=gold", StringComparison.Ordinal)), served.ToJsonString());
        Check.Equal("gold", await admin.GetStringAsync(served["icons"]![1]!["src"]!.GetValue<string>()));
        using (var conditional = new HttpRequestMessage(HttpMethod.Get, AppIcons.ManifestPath))
        {
            conditional.Headers.IfNoneMatch.Add(answer.Headers.ETag!);
            Check.Equal(HttpStatusCode.NotModified, (await admin.SendAsync(conditional)).StatusCode);
        }
        Check.True((await admin.GetStringAsync("/")).Contains("href=\"/manifest.webmanifest?v=gold\"", StringComparison.Ordinal), "the page's manifest link follows the setting");

        answer = await admin.GetAsync(PushV1Endpoints.WorkerPath);
        Check.Equal(HttpStatusCode.OK, answer.StatusCode);
        Check.Equal("text/javascript", answer.Content.Headers.ContentType!.MediaType);
        Check.Equal("no-cache", answer.Headers.CacheControl!.ToString());
        var policy = string.Join(";", answer.Headers.GetValues("Content-Security-Policy"));
        Check.True(policy.Contains("worker-src 'self'", StringComparison.Ordinal) && policy.Contains("default-src 'self'", StringComparison.Ordinal), policy);
        Check.Equal("nosniff", string.Join(",", answer.Headers.GetValues("X-Content-Type-Options")));
        Check.True(!answer.Headers.Contains("Service-Worker-Allowed"), "served at the top of the site: the scope needs no extra header");
        Check.True((await answer.Content.ReadAsStringAsync()).StartsWith("/* the worker */", StringComparison.Ordinal));

        // The Status page says whether install and push can work, from the public address.
        var services = await admin.GetStringAsync("/api/v1/internal-services");
        Check.True(JsonNode.Parse(services)!["services"]!["app_install"]!["message"]!.GetValue<string>().StartsWith("No public address is set", StringComparison.Ordinal), services);

        // PUSH_ENABLED off: the worker that removes itself is served, and the overview says push is off.
        // 0.6.1 (audit p11c): push devices belong to a signed-in user; the admin token is refused there.
        Check.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/push")).StatusCode);
        using var signedIn = host.GetTestClient();
        signedIn.DefaultRequestHeaders.Add("Cookie", AccessControlMiddleware.SessionCookie + "=" + runtime.Access!.Accounts.IssueSession(runtime.Access.Accounts.CreateOwner("olga", "owner-password").Id));
        signedIn.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        Check.True(JsonNode.Parse(await signedIn.GetStringAsync("/api/v1/push"))!["enabled"]!.GetValue<bool>());
        Check.Equal("PUSH_ENABLED", AutoSourcarrSettings.Definitions.Single(definition => definition.Key == "PUSH_ENABLED").Key);
        Check.True(SettingsLoader.Load().PushEnabled && !SettingsLoader.Load(configuration: new Dictionary<string, string?> { ["PUSH_ENABLED"] = "false" }).PushEnabled, "on by default, settable by environment variable");
        using (var change = System.Text.Json.JsonDocument.Parse("false"))
            editor.Save(new Dictionary<string, System.Text.Json.JsonElement> { ["PUSH_ENABLED"] = change.RootElement }, editor.Revision());
        await Task.Delay(5200); // the setting is read at most every five seconds
        Check.Equal(PushV1Endpoints.RetiredWorker, await admin.GetStringAsync(PushV1Endpoints.WorkerPath));
        Check.True(!JsonNode.Parse(await signedIn.GetStringAsync("/api/v1/push"))!["enabled"]!.GetValue<bool>());
        Check.Equal(HttpStatusCode.OK, (await admin.GetAsync(AppIcons.ManifestPath)).StatusCode); // installing does not depend on push
        await host.StopAsync();
    }
}
