using AutoSourcarr.Core.Notifications;

namespace AutoSourcarr.Core.Connections.Types;

/// <summary>
/// 0.6.1 (SET-11): the notification channels as connection types, so they are added, tested and switched under Settings,
/// Connections (group "Notifications") like every other service. Who gets which event on which of them is chosen per
/// user on the Notifications tab. Several connections of a type may exist (two Discord channels, two mail accounts).
/// </summary>
public static class NotificationConnectionTypes
{
    public static IReadOnlyList<IConnectionType> All { get; } = [new DiscordConnectionType(), new WebhookConnectionType(), new EmailConnectionType()];

    /// <summary>True for the notification channel types.</summary>
    public static bool IsNotification(string? type) => type is DiscordNotifier.Type or WebhookNotifier.Type or EmailNotifier.Type;

    /// <summary>
    /// 0.6.1 (audit s40): the Test of a notification channel answers one of two fixed texts and how long it took, and
    /// nothing the other side said. An admin (or an admin script key) can point a channel at any address, also inside
    /// the network; quoting the answer (a JSON field of a "Discord" address, the banner or error text of a "mail server")
    /// made the test a small read of internal services. The reason of a failure that the app worked out itself before
    /// connecting (a missing or malformed setting) is still shown: it holds only what the admin typed.
    /// </summary>
    internal static async Task<ConnectionTestResult> FixedOutcome(Func<Task<ConnectionTestResult>> test, Func<string?> settingsProblem, string passed, string failed, CancellationToken cancellationToken)
    {
        if (settingsProblem() is { } problem) return ConnectionTestResult.Fail(problem);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        bool ok;
        try { ok = (await test().ConfigureAwait(false)).Ok; }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not OutOfMemoryException) { _ = error; ok = false; }
        var took = " (" + watch.ElapsedMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms)";
        var details = new System.Text.Json.Nodes.JsonObject { ["latency_ms"] = watch.ElapsedMilliseconds };
        return ok ? ConnectionTestResult.Pass(passed + took, details) : ConnectionTestResult.Fail(failed + took, details);
    }

    /// <summary>What is wrong with an address before anything is sent (only the admin's own input), or null.</summary>
    internal static string? AddressProblem(string value) =>
        value.Length == 0 ? "Enter the address."
        : !Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.Host.Length == 0 ? "Use a complete http:// or https:// address." : null;
}

public sealed class DiscordConnectionType : IConnectionType
{
    public string Type => DiscordNotifier.Type;
    public string Label => "Discord";
    public string Purpose => "Notifications: posts messages to a Discord channel through a webhook.";
    public bool Multiple => true;
    public IReadOnlyList<ConnectionField> Fields { get; } =
    [
        new(DiscordNotifier.UrlField, "Webhook URL", ConnectionFieldKind.Secret, Required: true, Default: null,
            Help: "In Discord: channel settings, Integrations, Webhooks, New Webhook, Copy Webhook URL. Kept secret: whoever has it can post to the channel."),
    ];

    public Task<ConnectionTestResult> TestAsync(ConnectionConfig connection, HttpMessageHandler http, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection); ArgumentNullException.ThrowIfNull(http);
        return NotificationConnectionTypes.FixedOutcome(() => DiscordNotifier.TestAsync(connection, http, cancellationToken), () => NotificationConnectionTypes.AddressProblem(connection.Value(DiscordNotifier.UrlField)),
            "The address answers like a Discord webhook. Nothing was posted; use \"Send a test notification\" on the Notifications tab for a real message.",
            "The address did not answer like a Discord webhook, or it could not be reached. Copy the webhook URL from Discord (channel settings, Integrations, Webhooks).", cancellationToken);
    }
}

public sealed class WebhookConnectionType : IConnectionType
{
    public string Type => WebhookNotifier.Type;
    public string Label => "Webhook";
    public string Purpose => "Notifications: sends each message as JSON to an address of your choice (ntfy, Gotify, Home Assistant, your own script).";
    public bool Multiple => true;
    public IReadOnlyList<ConnectionField> Fields { get; } =
    [
        // 0.6.1 (audit s40): a secret. For ntfy, Gotify and Home Assistant the address is the credential (topic, ?token=,
        // webhook id); as a plain value every admin and script key read it in the connection list and every backup carried it.
        new(WebhookNotifier.UrlField, "Address", ConnectionFieldKind.Secret, Required: true, Default: null,
            Help: "Receives a JSON POST. An address on your own network is fine. Redirects are never followed. Kept secret and not shown again: for ntfy, Gotify and Home Assistant the address itself lets anyone post. Changing it clears the saved header value and signing secret unless you enter them again.", Address: true),
        new(WebhookNotifier.HeaderNameField, "Secret header name", ConnectionFieldKind.Text, Required: false, Default: null,
            Help: "Optional, for example Authorization or X-Api-Key."),
        new(WebhookNotifier.HeaderValueField, "Secret header value", ConnectionFieldKind.Secret, Required: false, Default: null,
            Help: "Sent with every message in the header named above."),
        new(WebhookNotifier.SigningSecretField, "Signing secret", ConnectionFieldKind.Secret, Required: false, Default: null,
            Help: "Optional. When set, the header X-AutoSourcarr-Signature carries sha256=<HMAC-SHA256 of the body>, so the receiver can check the sender."),
    ];

    /// <summary>The one Test that sends something (a message marked as a test): a webhook has no read-only call.</summary>
    public Task<ConnectionTestResult> TestAsync(ConnectionConfig connection, HttpMessageHandler http, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection); ArgumentNullException.ThrowIfNull(http);
        return NotificationConnectionTypes.FixedOutcome(() => WebhookNotifier.TestAsync(connection, http, cancellationToken), () => NotificationConnectionTypes.AddressProblem(connection.Value(WebhookNotifier.UrlField)),
            "The webhook accepted a test message (marked \"test\": true)" + (connection.Value(WebhookNotifier.SigningSecretField).Length > 0 ? ", signed in the header X-AutoSourcarr-Signature." : "."),
            "The webhook did not accept the test message, or it could not be reached. Check the address and the secret header.", cancellationToken);
    }
}

public sealed class EmailConnectionType : IConnectionType
{
    public string Type => EmailNotifier.Type;
    public string Label => "Email";
    public string Purpose => "Notifications: sends mail through your own mail account (SMTP).";
    public bool Multiple => true;
    public IReadOnlyList<ConnectionField> Fields { get; } =
    [
        new(EmailNotifier.HostField, "Mail server", ConnectionFieldKind.Text, Required: true, Default: null, Help: "The SMTP host of your mail provider, for example smtp.example.org.", Destination: true),
        new(EmailNotifier.PortField, "Port", ConnectionFieldKind.Integer, Required: true, Default: "587", Help: "587 for STARTTLS, 465 for TLS.", Destination: true),
        new(EmailNotifier.SecurityField, "Security", ConnectionFieldKind.Text, Required: true, Default: "starttls",
            Help: "starttls, tls or none. With none everything, the password included, is sent unencrypted: only for a relay on your own machine or network.", Destination: true),
        new(EmailNotifier.UserField, "User name", ConnectionFieldKind.Text, Required: false, Default: null, Help: "Leave empty for a relay that needs no sign-in."),
        new(EmailNotifier.PasswordField, "Password", ConnectionFieldKind.Secret, Required: false, Default: null, Help: "Many providers want an app password here, not your normal one."),
        new(EmailNotifier.FromField, "From", ConnectionFieldKind.Text, Required: true, Default: null, Help: "The sender address, usually your own."),
        new(EmailNotifier.ToField, "To", ConnectionFieldKind.Text, Required: true, Default: null, Help: "Who gets the mail; several addresses separated by commas."),
    ];

    /// <summary>SMTP, not HTTP: the handler is not used. Connects and signs in; sends no mail.</summary>
    public Task<ConnectionTestResult> TestAsync(ConnectionConfig connection, HttpMessageHandler http, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return NotificationConnectionTypes.FixedOutcome(() => EmailNotifier.TestAsync(connection, cancellationToken),
            () => connection.Value(EmailNotifier.HostField).Length == 0 ? "Enter the mail server's host name, for example smtp.example.org." : null,
            "The mail server answers" + (connection.Value(EmailNotifier.UserField).Length > 0 ? " and accepted the sign-in" : "") + ". No mail was sent; use \"Send a test notification\" on the Notifications tab for a real message.",
            "The mail server could not be reached, did not offer the chosen security, or refused the sign-in. Check host, port, security (starttls, tls or none), user name and password.", cancellationToken);
    }
}
