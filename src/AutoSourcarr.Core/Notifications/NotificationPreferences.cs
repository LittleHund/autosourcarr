using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Notifications;

/// <summary>
/// One user's choices (SET-11): per event kind the channels they want, and their quiet hours. A kind the user never
/// saved follows the default: urgent kinds on every channel, the others off. <see cref="Quiet"/> is "" (the instance
/// default, NOTIFICATION_QUIET_HOURS), "off" or "HH:mm-HH:mm".
/// </summary>
public sealed record UserNotificationChoices(IReadOnlyDictionary<string, IReadOnlyList<string>> Kinds, string Quiet)
{
    public static UserNotificationChoices Default { get; } = new(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal), "");

    public bool Wants(NotificationKind kind, string choice) =>
        Kinds.TryGetValue(kind.Id, out var chosen) ? chosen.Contains(choice, StringComparer.Ordinal) : kind.Urgent;

    public QuietHours? QuietHours(QuietHours? instanceDefault) => Quiet.Length == 0 ? instanceDefault : Notifications.QuietHours.Parse(Quiet);
}

/// <summary>
/// 0.6.1: the per-user notification choices in <c>notifications/preferences.json</c> under the data folder, keyed by the
/// same profile key as the UI preferences ("account:&lt;id&gt;", "authelia:&lt;name&gt;", "local:default"). A file and not
/// the catalogue database: the choices must be readable in safe mode (a failed update is the most urgent message) and
/// must not vanish with a catalogue reset. Holds no secrets.
/// </summary>
public sealed class NotificationPreferences
{
    public const int MaxUsers = 500, MaxChoices = 100;
    private readonly string? _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, UserNotificationChoices> _users = new(StringComparer.Ordinal);

    public NotificationPreferences(string? directory)
    {
        _path = directory is null ? null : Path.Combine(directory, "preferences.json");
        if (NotificationFiles.Read(_path) is not { } saved || saved["users"] is not JsonObject users) return;
        foreach (var (key, value) in users)
            if (value is JsonObject row && _users.Count < MaxUsers) _users[key] = Parse(row);
    }

    public UserNotificationChoices Of(string user) { lock (_gate) return _users.GetValueOrDefault(user) ?? UserNotificationChoices.Default; }

    public IReadOnlyList<string> SavedUsers() { lock (_gate) return _users.Keys.ToArray(); }

    /// <summary>Saves a user's choices: {kinds: {id: [choices]}, quiet_hours: ""|"off"|"HH:mm-HH:mm"}. Unknown kinds are refused.</summary>
    public UserNotificationChoices Save(string user, JsonObject body)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        if (body["kinds"] is not null and not JsonObject) throw new ArgumentException("kinds must be an object of event kind to a list of channels.");
        foreach (var (kind, value) in body["kinds"] as JsonObject ?? [])
        {
            if (NotificationKinds.Find(kind) is null) throw new ArgumentException("Unknown event kind: " + kind + ".");
            if (value is not JsonArray list || list.Count > MaxChoices || list.Any(item => item is not JsonValue text || !text.TryGetValue<string>(out var id) || id.Length is 0 or > 128))
                throw new ArgumentException("The channels of " + kind + " must be a list of channel ids.");
        }
        var quiet = body["quiet_hours"] is null ? "" : body["quiet_hours"] is JsonValue q && q.TryGetValue<string>(out var given) ? given.Trim() : throw new ArgumentException("quiet_hours must be text.");
        if (quiet.Length > 0 && quiet != "off" && QuietHours.Parse(quiet) is null)
            throw new ArgumentException("Quiet hours are two different times such as 22:00-07:00, or off.");
        var choices = Parse(new JsonObject { ["kinds"] = body["kinds"]?.DeepClone(), ["quiet_hours"] = quiet });
        lock (_gate)
        {
            if (!_users.ContainsKey(user) && _users.Count >= MaxUsers) throw new ArgumentException("Too many users have saved notification choices.");
            _users[user] = choices;
            var users = new JsonObject();
            foreach (var (key, value) in _users) users[key] = Json(value);
            NotificationFiles.Write(_path, new JsonObject { ["version"] = 1, ["users"] = users });
        }
        return choices;
    }

    public static JsonObject Json(UserNotificationChoices choices)
    {
        var kinds = new JsonObject();
        foreach (var (kind, chosen) in choices.Kinds) kinds[kind] = new JsonArray(chosen.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        return new JsonObject { ["kinds"] = kinds, ["quiet_hours"] = choices.Quiet };
    }

    private static UserNotificationChoices Parse(JsonObject row)
    {
        var kinds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (kind, value) in row["kinds"] as JsonObject ?? [])
            if (NotificationKinds.Find(kind) is not null && value is JsonArray list)
                kinds[kind] = list.Select(item => item is JsonValue text && text.TryGetValue<string>(out var id) ? id : "").Where(id => id.Length > 0)
                    .Distinct(StringComparer.Ordinal).Take(MaxChoices).ToArray();
        var quiet = row["quiet_hours"] is JsonValue q && q.TryGetValue<string>(out var saved) ? saved : "";
        return new(kinds, quiet == "off" || QuietHours.Parse(quiet) is not null ? quiet : "");
    }
}

/// <summary>Small JSON files of the notification state: written to a temporary file and moved into place.</summary>
internal static class NotificationFiles
{
    public const int MaxBytes = 4 * 1024 * 1024;

    public static JsonObject? Read(string? path)
    {
        try
        {
            if (path is null || !File.Exists(path) || new FileInfo(path).Length > MaxBytes) return null;
            return JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject;
        }
        // A damaged or unreadable file starts empty: losing waiting notifications must never stop the app.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    public static void Write(string? path, JsonObject value)
    {
        if (path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, System.Text.Encoding.UTF8.GetBytes(value.ToJsonString()));
        File.Move(temporary, path, overwrite: true);
    }
}
