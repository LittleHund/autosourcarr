using System.Text.Json.Nodes;
using AutoSourcarr.Core.Sources.Repositories;

namespace AutoSourcarr.Core.Settings;

public sealed partial class CanonicalConfiguration
{
    internal JsonObject RepositorySnapshot()
    {
        lock (_gate)
        {
            _ = RecoverCore();
            return SourceRepositoryStore.Parse(RepositoryBytes());
        }
    }

    internal JsonObject ChangeRepository(string url, string revision, bool remove)
    {
        lock (_gate)
        {
            // A pending setup rollback is reconciled before comparing the actual env bytes.
            // All future setup/env editors must retain this same canonical path-keyed gate.
            _ = RecoverCore();
            var after = SourceRepositoryStore.Edit(RepositoryBytes(), url, revision, remove);
            _files.Write("source-host.env", after, preserveSourceHostMode: true);
            var snapshot = SourceRepositoryStore.Parse(RepositoryBytes());
            snapshot["restart_required"] = true;
            return snapshot;
        }
    }

    /// <summary>Replaces the whole repository list (setup wizard), with the same gate and recovery as single edits.</summary>
    internal void SetExtensionStores(string json)
    {
        lock (_gate)
        {
            _ = RecoverCore();
            var after = PatchEnvironment(RepositoryBytes(), new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["EXTENSION_STORES"] = JsonValue.Create(json) });
            _files.Write("source-host.env", after, preserveSourceHostMode: true);
        }
    }

    // 0.6.0: a fresh install has no source-host.env yet. That is an empty repository list, not an error (the Sources
    // page and the first-boot setup could not load or add a repository until some other save had created the file).
    private byte[] RepositoryBytes() => _files.Read("source-host.env") ?? [];
}
