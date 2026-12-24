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
        return ConnectionTesting.RunAsync(Label, _ => DiscordNotifier.TestAsync(connection, http, cancellationToken), cancellationToken);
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
        new(WebhookNotifier.UrlField, "Address", ConnectionFieldKind.Url, Required: true, Default: null,
            Help: "Receives a JSON POST. An address on your own network is fine. Redirects are never followed. Do not put a token in the address: use the secret header."),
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
        return ConnectionTesting.RunAsync(Label, _ => WebhookNotifier.TestAsync(connection, http, cancellationToken), cancellationToken);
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
        return ConnectionTesting.RunAsync(Label, _ => EmailNotifier.TestAsync(connection, cancellationToken), cancellationToken);
    }
}
