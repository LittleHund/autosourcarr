using System.Reflection;
using System.Text.Json;

namespace AutoSourcarr.Core.Settings;

/// <summary>One revision of the first-boot setup with what changed in it, in the owner's words.</summary>
public sealed record SetupRevisionNote(int Revision, string Version, IReadOnlyList<string> Notes);

/// <summary>
/// 0.6.0: the first-boot setup has a revision number (setup-revisions.json). config.json remembers the revision an
/// instance last completed or declined, so an update that changed the setup can ask once whether to go through it
/// again and say what changed. The 0.5.x wizard is revision 0: an instance that finished it is asked, never forced.
/// </summary>
public static class SetupRevisions
{
    public static IReadOnlyList<SetupRevisionNote> All { get; } = Load();

    /// <summary>The revision of the setup this build ships.</summary>
    public static int Current { get; } = All.Count == 0 ? 0 : All[^1].Revision;

    /// <summary>What changed after the given revision, oldest first.</summary>
    public static IReadOnlyList<SetupRevisionNote> Since(int revision) => All.Where(note => note.Revision > revision).ToArray();

    /// <summary>The revision a saved setup record stands for: null when setup was never finished, 0 for the 0.5.x wizard.</summary>
    public static int? Completed(ConfigSetupRecord? record) => record?.Completed == true ? Math.Clamp(record.Revision ?? 0, 0, Current) : null;

    /// <summary>The newest revision the owner has seen: finished, or answered "Not now" to.</summary>
    public static int? Seen(ConfigSetupRecord? record) => Completed(record) is { } completed
        ? Math.Max(completed, Math.Clamp(record!.DismissedRevision ?? 0, 0, Current)) : null;

    private static IReadOnlyList<SetupRevisionNote> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AutoSourcarr.Core.Settings.setup-revisions.json")
            ?? throw new InvalidDataException("Missing setup revisions.");
        using var document = JsonDocument.Parse(stream);
        var notes = document.RootElement.GetProperty("revisions").EnumerateArray().Select(item => new SetupRevisionNote(
            item.GetProperty("revision").GetInt32(), item.GetProperty("version").GetString() ?? "",
            item.GetProperty("notes").EnumerateArray().Select(note => note.GetString() ?? "").Where(note => note.Length > 0).ToArray()))
            .OrderBy(note => note.Revision).ToArray();
        if (notes.Select((note, index) => note.Revision == index + 1).Any(ordered => !ordered))
            throw new InvalidDataException("Setup revisions must count up from 1 without gaps.");
        return notes;
    }
}
