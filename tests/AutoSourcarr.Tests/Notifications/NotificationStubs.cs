using System.Net;
using System.Net.Sockets;
using System.Text;
using AutoSourcarr.Core.Notifications;

namespace AutoSourcarr.Tests.Notifications;

/// <summary>A channel in memory: records what it was asked to send and answers as the test says.</summary>
internal sealed class FakeChannel(string type, params string[] targets) : INotificationChannel
{
    public List<(string Target, NotificationMessage Message)> Sent { get; } = [];
    public int Calls;
    /// <summary>The answer for call n (1-based); default: sent.</summary>
    public Func<int, NotificationMessage, Task<ChannelResult>> Answer { get; set; } = (_, _) => Task.FromResult(ChannelResult.Sent);
    public List<NotificationTarget> List { get; } = targets.Select(id => new NotificationTarget(id, id, type, "Label " + id)).ToList();
    public string Type => type;
    public string Label => type;
    public IReadOnlyList<NotificationTarget> Targets() => List.ToArray();

    public async Task<ChannelResult> SendAsync(NotificationTarget target, NotificationMessage message, CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref Calls);
        var result = await Answer(call, message).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (result.Ok) lock (Sent) Sent.Add((target.Id, message));
        return result;
    }
}

/// <summary>
/// A small SMTP server on loopback for the email channel: EHLO, AUTH PLAIN and LOGIN, MAIL, RCPT, DATA, QUIT in plain
/// text. It offers no STARTTLS, which is what the "never fall back to plain text" test needs.
/// </summary>
internal sealed class StubSmtpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _user, _password;
    public List<string> Commands { get; } = [];
    public List<string> Messages { get; } = [];
    public int Port { get; }

    public StubSmtpServer(string user = "", string password = "")
    {
        _user = user; _password = password;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                try { await ServeAsync(client).ConfigureAwait(false); }
                catch (IOException) { }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.Latin1);
        async Task Say(string line) => await stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), _stop.Token).ConfigureAwait(false);
        async Task<string?> Hear()
        {
            var line = await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false);
            if (line is not null) lock (Commands) Commands.Add(line);
            return line;
        }
        bool Accept(string user, string password) => user == _user && password == _password;
        await Say("220 stub ESMTP").ConfigureAwait(false);
        while (await Hear().ConfigureAwait(false) is { } line)
        {
            var verb = line.Split(' ')[0].ToUpperInvariant();
            if (verb is "EHLO") await Say("250-stub\r\n250-AUTH PLAIN LOGIN\r\n250 8BITMIME").ConfigureAwait(false);
            else if (verb is "HELO" or "MAIL" or "RCPT" or "RSET" or "NOOP") await Say("250 ok").ConfigureAwait(false);
            else if (verb is "AUTH" && line.StartsWith("AUTH PLAIN", StringComparison.OrdinalIgnoreCase))
            {
                var data = line.Length > 11 ? line[11..] : "";
                if (data.Length == 0) { await Say("334 ").ConfigureAwait(false); data = await Hear().ConfigureAwait(false) ?? ""; }
                var parts = Encoding.UTF8.GetString(Convert.FromBase64String(data)).Split('\0');
                await Say(parts.Length == 3 && Accept(parts[1], parts[2]) ? "235 ok" : "535 bad credentials").ConfigureAwait(false);
            }
            else if (verb is "AUTH" && line.StartsWith("AUTH LOGIN", StringComparison.OrdinalIgnoreCase))
            {
                await Say("334 VXNlcm5hbWU6").ConfigureAwait(false);
                var user = Encoding.UTF8.GetString(Convert.FromBase64String(await Hear().ConfigureAwait(false) ?? ""));
                await Say("334 UGFzc3dvcmQ6").ConfigureAwait(false);
                var password = Encoding.UTF8.GetString(Convert.FromBase64String(await Hear().ConfigureAwait(false) ?? ""));
                await Say(Accept(user, password) ? "235 ok" : "535 bad credentials").ConfigureAwait(false);
            }
            else if (verb is "DATA")
            {
                await Say("354 go on").ConfigureAwait(false);
                var body = new StringBuilder();
                while (await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false) is { } part && part != ".") body.Append(part).Append('\n');
                lock (Messages) Messages.Add(body.ToString());
                await Say("250 queued").ConfigureAwait(false);
            }
            else if (verb is "QUIT") { await Say("221 bye").ConfigureAwait(false); return; }
            else await Say("502 not implemented").ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}
