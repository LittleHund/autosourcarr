using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoSourcarr.Core.Connections;

namespace AutoSourcarr.Core.Notifications;

/// <summary>
/// A channel whose targets are the enabled connections of one connection type (Settings, Connections, group
/// "Notifications"). Every send gets a fresh handler from the same factory the connection tests use: no cookies and no
/// redirects, so a webhook secret is never replayed to another host. Private addresses are allowed on purpose (ntfy,
/// Gotify or Home Assistant on the LAN): the owner typed the address.
/// </summary>
public sealed class ConnectionNotificationChannel(string type, string label, Func<string, IReadOnlyList<ConnectionConfig>> enabled,
    Func<HttpMessageHandler> handlers, Func<ConnectionConfig, NotificationMessage, HttpMessageHandler, CancellationToken, Task<ChannelResult>> send) : INotificationChannel
{
    public string Type => type;
    public string Label => label;

    public IReadOnlyList<NotificationTarget> Targets() =>
        enabled(type).Select(connection => new NotificationTarget(connection.Id, connection.Id, type, connection.Label.Length > 0 ? connection.Label : label)).ToArray();

    public async Task<ChannelResult> SendAsync(NotificationTarget target, NotificationMessage message, CancellationToken cancellationToken)
    {
        if (enabled(type).FirstOrDefault(connection => connection.Id == target.Id) is not { } connection)
            return ChannelResult.Fail("This connection was removed or switched off.", permanent: true);
        using var handler = handlers();
        return await send(connection, message, handler, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The three channels of 0.6.1: Discord, webhook and email.</summary>
    /// <param name="registerSecrets">Adds values to the support redaction (SupportPrivacy.Register): the token inside a
    /// Discord webhook address is registered on its own, so it is scrubbed even where only a part of the address shows.</param>
    public static IReadOnlyList<INotificationChannel> All(Func<string, IReadOnlyList<ConnectionConfig>> enabled, Func<HttpMessageHandler>? handlers = null,
        Action<IReadOnlyDictionary<string, string?>>? registerSecrets = null)
    {
        handlers ??= ConnectionStore.DefaultHandler;
        IReadOnlyList<ConnectionConfig> Discord(string type)
        {
            var connections = enabled(type);
            if (registerSecrets is not null)
                foreach (var connection in connections)
                    if (DiscordNotifier.Token(connection) is { } token) registerSecrets(new Dictionary<string, string?> { ["webhook_token"] = token });
            return connections;
        }
        return
        [
            new ConnectionNotificationChannel(DiscordNotifier.Type, "Discord", Discord, handlers, DiscordNotifier.SendAsync),
            new ConnectionNotificationChannel(WebhookNotifier.Type, "Webhook", enabled, handlers, WebhookNotifier.SendAsync),
            new ConnectionNotificationChannel(EmailNotifier.Type, "Email", enabled, handlers, (connection, message, _, token) => EmailNotifier.SendAsync(connection, message, token)),
        ];
    }
}

/// <summary>The outbound HTTP rules of the notification channels: a descriptive User-Agent, a 15 s timeout, at most 8 KiB of an answer read, no redirect followed.</summary>
internal static class NotificationHttp
{
    public const string UserAgent = "AutoSourcarr (notifications; self-hosted; +https://github.com/LittleHund/autosourcarr)";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>An absolute http(s) address without a user name; otherwise what to tell the owner.</summary>
    public static Uri? Address(string value, out string error)
    {
        error = "";
        if (!Uri.TryCreate((value ?? "").Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.Host.Length == 0)
        { error = "The address must be a full http:// or https:// address."; return null; }
        if (url.UserInfo.Length > 0) { error = "Put secrets in their own fields, not as user name and password in the address."; return null; }
        return url;
    }

    public static async Task<(int Status, string Body, TimeSpan? RetryAfter, string? Failure)> SendAsync(HttpMessageHandler handler, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout };
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var buffer = new byte[8192]; var length = 0;
            try
            {
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                    length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or IOException) { }
            TimeSpan? retry = response.Headers.RetryAfter is { } header
                ? header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null)
                : response.Headers.TryGetValues("Retry-After", out var raw) && double.TryParse(raw.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? TimeSpan.FromSeconds(seconds) : null;
            return ((int)response.StatusCode, Encoding.UTF8.GetString(buffer, 0, length), retry, null);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return (0, "", null, "no answer within 15 s"); }
        catch (HttpRequestException error) { return (0, "", null, "could not connect (" + error.HttpRequestError + ")"); }
        catch (IOException error) { return (0, "", null, "the connection broke (" + error.GetType().Name + ")"); }
    }

    /// <summary>The usual reading of an answer: 2xx sent; a redirect and most 4xx are a wrong address or secret (no retry); the rest is retried.</summary>
    public static ChannelResult Result(string label, int status, TimeSpan? retryAfter, string? failure)
    {
        if (failure is not null) return ChannelResult.Fail(label + ": " + failure + ".");
        if (status is >= 200 and <= 299) return ChannelResult.Sent;
        var code = "HTTP " + status.ToString(CultureInfo.InvariantCulture);
        if (status == 429) return ChannelResult.Fail(label + " is rate limiting (" + code + ").", retryAfter ?? TimeSpan.FromSeconds(30));
        if (status is >= 300 and <= 399) return ChannelResult.Fail(label + " answered with a redirect (" + code + "), which is never followed. Enter the final address.", permanent: true);
        if (status is >= 400 and <= 499 and not 408) return ChannelResult.Fail(label + " refused the message (" + code + "). Check the address and the secret.", permanent: true);
        return ChannelResult.Fail(label + " answered " + code + ".", retryAfter);
    }
}

/// <summary>Discord: one embed per message, posted to a webhook address (a secret: whoever has it can post).</summary>
public static class DiscordNotifier
{
    public const string Type = "discord", UrlField = "webhook_url";

    public static JsonObject Payload(NotificationMessage message) => new()
    {
        ["username"] = "AutoSourcarr",
        // Titles come from sources: nothing in them may ping @everyone or a role.
        ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
        ["embeds"] = new JsonArray(new JsonObject
        {
            ["title"] = Cut(message.Title, 256), ["description"] = Cut(message.Text, 4000), ["color"] = message.Urgent ? 0xE74C3C : 0x3498DB,
            ["timestamp"] = message.SentAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["footer"] = new JsonObject { ["text"] = message.Test ? "AutoSourcarr test" : message.Urgent ? "AutoSourcarr, urgent" : "AutoSourcarr" },
        }),
    };

    public static async Task<ChannelResult> SendAsync(ConnectionConfig connection, NotificationMessage message, HttpMessageHandler handler, CancellationToken cancellationToken)
    {
        if (NotificationHttp.Address(connection.Value(UrlField), out var problem) is not { } url) return ChannelResult.Fail(problem, permanent: true);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(Payload(message).ToJsonString(), Encoding.UTF8, "application/json") };
        var (status, body, retry, failure) = await NotificationHttp.SendAsync(handler, request, cancellationToken).ConfigureAwait(false);
        // Discord names the wait in the Retry-After header and, in seconds with decimals, as retry_after in the body.
        if (status == 429 && retry is null && RetryAfterBody(body) is { } seconds) retry = TimeSpan.FromSeconds(seconds);
        return NotificationHttp.Result("Discord", status, retry, failure);
    }

    /// <summary>The Connections "Test": reads the webhook (GET), which posts nothing.</summary>
    public static async Task<ConnectionTestResult> TestAsync(ConnectionConfig connection, HttpMessageHandler handler, CancellationToken cancellationToken)
    {
        if (NotificationHttp.Address(connection.Value(UrlField), out var problem) is not { } url) return ConnectionTestResult.Fail(problem);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var (status, body, retry, failure) = await NotificationHttp.SendAsync(handler, request, cancellationToken).ConfigureAwait(false);
        var result = NotificationHttp.Result("Discord", status, retry, failure);
        if (!result.Ok) return ConnectionTestResult.Fail(result.Error);
        string? name = null;
        try { name = JsonNode.Parse(body) is JsonObject webhook && webhook["name"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null; }
        catch (JsonException) { }
        return name is null ? ConnectionTestResult.Fail("The address answered, but not like a Discord webhook. Copy the webhook URL from Discord (channel settings, Integrations, Webhooks).")
            : ConnectionTestResult.Pass("The Discord webhook \"" + Cut(name, 80) + "\" answers. Nothing was posted; use \"Send a test notification\" on the Notifications tab for a real message.");
    }

    /// <summary>The secret part of a webhook address: its last path segment.</summary>
    public static string? Token(ConnectionConfig connection) =>
        NotificationHttp.Address(connection.Value(UrlField), out _) is { } url && url.AbsolutePath.TrimEnd('/').Split('/')[^1] is { Length: >= 8 } token ? token : null;

    private static double? RetryAfterBody(string body)
    {
        try { return JsonNode.Parse(body) is JsonObject row && row["retry_after"] is JsonValue value && value.TryGetValue<double>(out var seconds) && seconds >= 0 ? seconds : null; }
        catch (JsonException) { return null; }
    }

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";
}

/// <summary>
/// A generic webhook: one JSON POST per message. The body shape is stable (documented in docs/USER_GUIDE.md, "Notifications"):
/// <c>{app, format, id, test, kind, title, text, urgent, sent_at, items: [{kind, title, text, urgent, count, first_at, last_at}]}</c>.
/// With a signing secret the header <c>X-AutoSourcarr-Signature: sha256=&lt;hex&gt;</c> carries the HMAC-SHA256 of the
/// exact body bytes.
/// </summary>
public static partial class WebhookNotifier
{
    public const string Type = "webhook", UrlField = "url", HeaderNameField = "header_name", HeaderValueField = "header_value", SigningSecretField = "signing_secret";
    public const string SignatureHeader = "X-AutoSourcarr-Signature", EventHeader = "X-AutoSourcarr-Event";
    public const int Format = 1;

    public static JsonObject Payload(NotificationMessage message) => new()
    {
        ["app"] = "AutoSourcarr", ["format"] = Format, ["id"] = message.Id, ["test"] = message.Test, ["kind"] = message.Kind, ["title"] = message.Title,
        ["text"] = message.Text, ["urgent"] = message.Urgent, ["sent_at"] = Stamp(message.SentAt),
        ["items"] = new JsonArray(message.Items.Select(item => (JsonNode?)new JsonObject
        {
            ["kind"] = item.Kind, ["title"] = item.Title, ["text"] = item.Text, ["urgent"] = item.Urgent, ["count"] = item.Count,
            ["first_at"] = Stamp(item.First), ["last_at"] = Stamp(item.Last),
        }).ToArray()),
    };

    public static string Signature(byte[] body, string secret) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    /// <summary>What is wrong with the settings, or null.</summary>
    public static string? Problem(ConnectionConfig connection)
    {
        if (NotificationHttp.Address(connection.Value(UrlField), out var problem) is null) return problem;
        var name = connection.Value(HeaderNameField).Trim();
        if (name.Length > 0 && (!HeaderName().IsMatch(name) || name.ToLowerInvariant() is "host" or "content-length" or "content-type" or "transfer-encoding" or "connection" or "user-agent"))
            return "The header name must be a plain HTTP header name such as Authorization or X-Api-Key.";
        if (name.Length == 0 && connection.Value(HeaderValueField).Length > 0) return "A header value needs a header name.";
        return connection.Value(HeaderValueField).AsSpan().IndexOfAny('\r', '\n') >= 0 ? "The header value must be one line." : null;
    }

    public static async Task<ChannelResult> SendAsync(ConnectionConfig connection, NotificationMessage message, HttpMessageHandler handler, CancellationToken cancellationToken)
    {
        if (Problem(connection) is { } problem) return ChannelResult.Fail(problem, permanent: true);
        var body = Encoding.UTF8.GetBytes(Payload(message).ToJsonString());
        using var request = new HttpRequestMessage(HttpMethod.Post, NotificationHttp.Address(connection.Value(UrlField), out _)) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        request.Headers.TryAddWithoutValidation(EventHeader, message.Kind);
        if (connection.Value(HeaderNameField).Trim() is { Length: > 0 } name) request.Headers.TryAddWithoutValidation(name, connection.Value(HeaderValueField));
        if (connection.Value(SigningSecretField) is { Length: > 0 } secret) request.Headers.TryAddWithoutValidation(SignatureHeader, Signature(body, secret));
        var (status, _, retry, failure) = await NotificationHttp.SendAsync(handler, request, cancellationToken).ConfigureAwait(false);
        return NotificationHttp.Result("The webhook", status, retry, failure);
    }

    /// <summary>
    /// The Connections "Test". A webhook has no read-only call, so this is the one test that sends something: a message
    /// marked <c>"test": true</c> with kind "test", which a receiver can ignore.
    /// </summary>
    public static async Task<ConnectionTestResult> TestAsync(ConnectionConfig connection, HttpMessageHandler handler, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var message = new NotificationMessage(Guid.NewGuid().ToString("N"), [new(NotificationKinds.Test, "Connection test",
            "AutoSourcarr tested this webhook from Settings, Connections.", false, 1, now, now)], now, Test: true);
        var result = await SendAsync(connection, message, handler, cancellationToken).ConfigureAwait(false);
        return result.Ok ? ConnectionTestResult.Pass("The webhook accepted a test message (marked \"test\": true)"
            + (connection.Value(SigningSecretField).Length > 0 ? ", signed in " + SignatureHeader + "." : ".")) : ConnectionTestResult.Fail(result.Error);
    }

    private static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\A[A-Za-z0-9!#$%&'*+.^_`|~-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderName();
}

/// <summary>
/// Email through the owner's own mail account (owner decision Q7), sent with MailKit. Microsoft marks
/// System.Net.Mail.SmtpClient as not recommended for new code and names MailKit; MailKit also does what a small
/// hand-written client would get wrong with real servers (login methods, encoded subjects, dot-stuffing).
/// STARTTLS and TLS need a certificate the system trusts and never fall back to plain text; "none" sends everything,
/// the password included, unencrypted and is meant for a relay on the same machine or LAN.
/// </summary>
public static class EmailNotifier
{
    public const string Type = "email", HostField = "host", PortField = "port", SecurityField = "security", UserField = "user",
        PasswordField = "password", FromField = "from", ToField = "to";
    public static readonly IReadOnlyList<string> SecurityModes = ["starttls", "tls", "none"];

    public static Task<ChannelResult> SendAsync(ConnectionConfig connection, NotificationMessage message, CancellationToken cancellationToken) =>
        RunAsync(connection, message, cancellationToken);

    /// <summary>The Connections "Test": connects, upgrades to TLS as configured and signs in, then leaves without sending mail.</summary>
    public static async Task<ConnectionTestResult> TestAsync(ConnectionConfig connection, CancellationToken cancellationToken)
    {
        var result = await RunAsync(connection, null, cancellationToken).ConfigureAwait(false);
        return result.Ok ? ConnectionTestResult.Pass("The mail server answers" + (connection.Value(UserField).Length > 0 ? " and accepted the sign-in" : "")
            + ". No mail was sent; use \"Send a test notification\" on the Notifications tab for a real message.") : ConnectionTestResult.Fail(result.Error);
    }

    private static async Task<ChannelResult> RunAsync(ConnectionConfig connection, NotificationMessage? message, CancellationToken cancellationToken)
    {
        var host = connection.Value(HostField).Trim();
        var security = connection.Value(SecurityField, "starttls").Trim().ToLowerInvariant();
        if (host.Length == 0 || Uri.CheckHostName(host) == UriHostNameType.Unknown) return ChannelResult.Fail("Enter the mail server's host name, for example smtp.example.org.", permanent: true);
        if (!int.TryParse(connection.Value(PortField, "587"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            return ChannelResult.Fail("The port must be a number from 1 to 65535 (587 for STARTTLS, 465 for TLS).", permanent: true);
        if (!SecurityModes.Contains(security)) return ChannelResult.Fail("Security must be starttls, tls or none.", permanent: true);
        MimeKit.MailboxAddress from; MimeKit.InternetAddressList to;
        try
        {
            from = MimeKit.MailboxAddress.Parse(connection.Value(FromField));
            to = MimeKit.InternetAddressList.Parse(connection.Value(ToField));
            if (to.Mailboxes.Count() is 0 or > 20) throw new FormatException();
        }
        catch (Exception error) when (error is MimeKit.ParseException or FormatException or ArgumentException)
        { return ChannelResult.Fail("\"From\" must be one mail address and \"To\" one to twenty addresses separated by commas.", permanent: true); }

        using var client = new MailKit.Net.Smtp.SmtpClient { Timeout = (int)NotificationHttp.Timeout.TotalMilliseconds };
        try
        {
            await client.ConnectAsync(host, port, security switch
            {
                "tls" => MailKit.Security.SecureSocketOptions.SslOnConnect, "none" => MailKit.Security.SecureSocketOptions.None,
                _ => MailKit.Security.SecureSocketOptions.StartTls, // fails when the server offers no STARTTLS: never plain text by accident
            }, cancellationToken).ConfigureAwait(false);
            if (connection.Value(UserField) is { Length: > 0 } user)
                await client.AuthenticateAsync(user, connection.Value(PasswordField), cancellationToken).ConfigureAwait(false);
            if (message is not null)
            {
                using var mail = new MimeKit.MimeMessage();
                mail.From.Add(from); mail.To.AddRange(to);
                mail.Subject = "[AutoSourcarr] " + (message.Urgent ? "Urgent: " : "") + message.Title;
                mail.Body = new MimeKit.TextPart("plain") { Text = message.Text + "\n\n-- \nSent by AutoSourcarr. Change what you get under Settings, Notifications.\n" };
                await client.SendAsync(new MailKit.SendRequest(mail), cancellationToken).ConfigureAwait(false);
            }
            await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            return ChannelResult.Sent;
        }
        catch (OperationCanceledException) { throw; }
        catch (MailKit.Security.AuthenticationException) { return ChannelResult.Fail("The mail server refused the user name or password.", permanent: true); }
        catch (MailKit.Security.SslHandshakeException) { return ChannelResult.Fail("The secure connection to the mail server failed: its certificate is not trusted or it does not speak TLS on this port (587 is usually STARTTLS, 465 TLS)."); }
        catch (MailKit.Net.Smtp.SmtpCommandException error) { return ChannelResult.Fail("The mail server refused the message (SMTP status " + ((int)error.StatusCode).ToString(CultureInfo.InvariantCulture) + ").", permanent: (int)error.StatusCode >= 500); }
        // 0.6.1 (audit s41): never the server's own words (banner, error text): the address is the admin's to choose, also
        // one inside the network, and the answer reaches the test result and the notification history. The protocol's
        // status number and the kind of failure are enough to act on.
        catch (NotSupportedException) { return ChannelResult.Fail("The mail server does not support what this connection asks for (the sign-in method, or the chosen security).", permanent: true); }
        catch (Exception error) when (error is MailKit.ProtocolException or MailKit.ServiceNotConnectedException or MailKit.ServiceNotAuthenticatedException
            or IOException or System.Net.Sockets.SocketException or TimeoutException or InvalidOperationException)
        { return ChannelResult.Fail("The mail server could not be reached or answered unexpectedly (" + error.GetType().Name + ")."); }
    }
}
