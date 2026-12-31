using System.Net;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Backup;
using AutoSourcarr.Core.Compatibility;
using AutoSourcarr.Core.Updates;
using AutoSourcarr.Tests.Connections;

namespace AutoSourcarr.Tests.Compatibility;

/// <summary>
/// The two version series: the all-C# line (plain numbers, last 0.6.2) and the Blood line (blood-0.1.0). Numbers are
/// compared only inside one line; the update notice never offers the other line; old release reports are old for a
/// Blood build although their number is higher.
/// </summary>
public static class ReleaseVersionTests
{
    private const string Changelog = """
        ## blood-0.2.0 - 2027-02-01

        - Blood two.

        ## blood-0.1.1 - 2027-01-20

        - Blood one-one.

        ## blood-0.1.0 - 2027-01-10

        - The first release of the Blood line.

        ## 0.6.3 - 2027-01-15

        - A later all-C# release.

        ## 0.6.2 - 2026-12-26

        - The last all-C# release before the Blood line.

        ## 0.6.1 - 2026-12-24

        - Older.
        """;

    public static void Register(TestSuite suite)
    {
        suite.Add("release line: a version is a plain number or <line>-<number>; anything else is not a version", () =>
        {
            Check.True(ReleaseVersion.TryParse("0.6.2", out var plain) && plain.Line.Length == 0 && plain.Number == new Version(0, 6, 2) && plain.ToString() == "0.6.2", "plain");
            Check.True(ReleaseVersion.TryParse("blood-0.1.0", out var blood) && blood.Line == "blood" && blood.Number == new Version(0, 1, 0) && blood.ToString() == "blood-0.1.0", "blood");
            Check.Equal("blood", ReleaseVersion.BloodLine); Check.Equal("blood", ReleaseVersion.LineOf(AutoSourcarr.Api.ApplicationRuntime.Version));
            Check.Equal("", ReleaseVersion.LineOf("0.6.2")); Check.True(ReleaseVersion.LineOf("latest") is null);
            Check.Equal(new Version(0, 6, 2), ReleaseVersion.LastSharedRelease);
            foreach (var bad in new[] { "", " ", "latest", "blood-latest", "blood", "blood-", "-0.1.0", "0.1", "0.1.0.0", "v0.6.2", "Blood-0.1.0", "blood_0.1.0", "blood-0.1.0-rc1",
                "0.6.2-test", "blood-0.1.0+abc", "blood--0.1.0", "blood-0.1.x", "0.6.2\n", " 0.6.2", "9line-0.1.0", "blood-00000.1.0", "a-b-0.1.0", new string('a', 17) + "-0.1.0" })
                Check.True(!ReleaseVersion.TryParse(bad, out _) && ReleaseVersion.LineOf(bad) is null, "not a version: '" + bad + "'");
            Check.True(!ReleaseVersion.TryParse(null, out _), "null");
            Check.Equal("latest", ReleaseVersion.LatestTag("")); Check.Equal("blood-latest", ReleaseVersion.LatestTag("blood"));
            Check.Equal("", default(ReleaseVersion).ToString());
        });

        suite.Add("release line: numbers are compared inside one line only (0.6.2 is older for a Blood build, blood-* is newer for a C# build)", () =>
        {
            static ReleaseRelation? R(string running, string other) => ReleaseVersion.Relation(running, other);
            // Same line: by number, both directions, on both lines.
            Check.Equal(ReleaseRelation.Same, R("blood-0.1.0", "blood-0.1.0")!.Value); Check.Equal(ReleaseRelation.Same, R("0.6.2", "0.6.2")!.Value);
            Check.Equal(ReleaseRelation.Newer, R("blood-0.1.0", "blood-0.2.0")!.Value); Check.Equal(ReleaseRelation.Older, R("blood-0.2.0", "blood-0.1.0")!.Value);
            Check.Equal(ReleaseRelation.Newer, R("blood-0.1.9", "blood-0.1.10")!.Value); Check.Equal(ReleaseRelation.Older, R("blood-0.1.10", "blood-0.1.9")!.Value);
            Check.Equal(ReleaseRelation.Newer, R("0.6.1", "0.6.2")!.Value); Check.Equal(ReleaseRelation.Older, R("0.6.2", "0.5.10")!.Value);
            // A Blood build reading the all-C# line: its own past up to 0.6.2, although 0.6 is more than 0.1.
            foreach (var old in new[] { "0.6.2", "0.6.1", "0.6.0", "0.5.4", "0.5.0", "0.4.5", "0.0.1" })
                Check.Equal(ReleaseRelation.Older, R("blood-0.1.0", old)!.Value);
            Check.Equal(ReleaseRelation.Older, R("blood-9.0.0", "0.6.2")!.Value);
            // An all-C# release after the fork is unknown to this line: newer, never "older data".
            foreach (var later in new[] { "0.6.3", "0.7.0", "1.0.0" }) Check.Equal(ReleaseRelation.Newer, R("blood-0.1.0", later)!.Value);
            // A C#-line build meeting the Blood line: newer, whatever the numbers say.
            foreach (var running in new[] { "0.6.2", "0.5.0", "9.9.9" })
                foreach (var other in new[] { "blood-0.1.0", "blood-0.0.1", "blood-9.9.9" })
                    Check.Equal(ReleaseRelation.Newer, R(running, other)!.Value);
            // Two different named lines do not know each other: newer in both directions.
            Check.Equal(ReleaseRelation.Newer, R("blood-0.1.0", "other-0.0.1")!.Value); Check.Equal(ReleaseRelation.Newer, R("other-9.0.0", "blood-0.1.0")!.Value);
            // Not a version: no answer (a caller never treats that as "older").
            Check.True(R("blood-0.1.0", "latest") is null && R("", "0.6.2") is null && R("0.6.2-test", "0.6.2") is null, "unparsable");

            // IsUpdate: what an update notice may announce.
            Check.True(ReleaseVersion.IsUpdate("blood-0.1.1", "blood-0.1.0") && ReleaseVersion.IsUpdate("0.6.3", "0.6.2"), "same line, higher");
            Check.True(!ReleaseVersion.IsUpdate("blood-0.1.0", "blood-0.1.0") && !ReleaseVersion.IsUpdate("blood-0.0.9", "blood-0.1.0"), "same line, not higher");
            Check.True(!ReleaseVersion.IsUpdate("0.6.2", "blood-0.1.0") && !ReleaseVersion.IsUpdate("9.9.9", "blood-0.1.0"), "a plain release is never an update for Blood");
            Check.True(!ReleaseVersion.IsUpdate("blood-0.1.0", "0.6.2") && !ReleaseVersion.IsUpdate("blood-9.9.9", "0.6.2"), "a Blood release is never an update for C#");
            Check.True(!ReleaseVersion.IsUpdate("latest", "blood-0.1.0") && !ReleaseVersion.IsUpdate("blood-latest", "blood-0.1.0") && !ReleaseVersion.IsUpdate("blood-0.2.0", ""), "tags that are no version");
        });

        suite.Add("update notice: tags, order, CHANGELOG sections and instructions stay inside the release line", () =>
        {
            var tags = ReleaseUpdates.ParseTags("""{"tags":["latest","blood-latest","0.6.2","0.6.1","0.6.10","blood-0.1.0","blood-0.1.10","blood-0.1.9","sha-abc","blood-0.2.0-rc1","blood","other-5.0.0"]}""");
            Check.Equal("0.6.2,0.6.1,0.6.10,blood-0.1.0,blood-0.1.10,blood-0.1.9,other-5.0.0", string.Join(',', tags));
            Check.Equal("blood-0.1.10", ReleaseUpdates.Newest(tags, "blood-0.1.0")); Check.Equal("0.6.10", ReleaseUpdates.Newest(tags, "0.6.2"));
            Check.Equal("0.6.10", ReleaseUpdates.Newest(tags)); // no version given: the all-C# line, as before
            Check.True(ReleaseUpdates.Newest(["0.6.2", "0.7.0", "latest"], "blood-0.1.0") is null, "no Blood tag published: nothing to offer a Blood build");
            Check.True(ReleaseUpdates.Newest(["blood-0.1.0", "blood-9.0.0"], "0.6.2") is null, "no plain tag: nothing to offer a C# build");
            Check.True(ReleaseUpdates.Newest(tags, "not-a-version") is null, "an unreadable own version offers nothing");
            Check.True(!ReleaseUpdates.Newer("0.6.2", "blood-0.1.0") && !ReleaseUpdates.Newer("blood-0.1.0", "0.6.2") && ReleaseUpdates.Newer("blood-0.1.1", "blood-0.1.0") && ReleaseUpdates.Newer("0.6.3", "0.6.2"), "Newer");

            var blood = ReleaseUpdates.ParseChangelog(Changelog, "blood-0.1.0", "blood-0.2.0");
            Check.Equal("blood-0.2.0,blood-0.1.1", string.Join(',', blood.Select(note => note.Version)));
            Check.True(blood[0].Date == "2027-02-01" && blood[0].Text == "- Blood two.", blood[0].Text);
            Check.Equal("blood-0.1.1", string.Join(',', ReleaseUpdates.ParseChangelog(Changelog, "blood-0.1.0", "blood-0.1.1").Select(note => note.Version)));
            Check.Equal("0.6.3", string.Join(',', ReleaseUpdates.ParseChangelog(Changelog, "0.6.2", "0.6.3").Select(note => note.Version))); // no Blood section for a C# build
            Check.Equal("0.6.3,0.6.2", string.Join(',', ReleaseUpdates.ParseChangelog(Changelog, "0.6.1", "0.6.3").Select(note => note.Version)));
            Check.Equal(0, ReleaseUpdates.ParseChangelog(Changelog, "blood-0.1.0", "0.6.3").Count);

            Check.True(ReleaseUpdates.Instructions("blood-0.2.0", "latest", "blood").Single().Contains("autosourcarr:blood-latest:", StringComparison.Ordinal), "the Blood line's moving tag");
            Check.True(ReleaseUpdates.Instructions("blood-0.2.0", "pinned", "blood").Single().Contains("autosourcarr:blood-0.2.0 ", StringComparison.Ordinal), "pinned");
            Check.True(ReleaseUpdates.Instructions("blood-0.2.0", "auto", "blood").All(line => !line.Contains("autosourcarr:latest", StringComparison.Ordinal)), "a Blood build is never told to use latest");
            Check.True(ReleaseUpdates.Instructions("0.6.3", "latest").Single().Contains("autosourcarr:latest:", StringComparison.Ordinal), "the all-C# line keeps latest");
        });

        suite.Add("update notice: a Blood build never announces 0.6.2 or any plain-number release, a C# build never announces blood-*", () =>
        {
            using var sandbox = new Sandbox();
            var published = new List<string> { "latest", "0.6.1", "0.6.2", "blood-latest", "blood-0.1.0" };
            var handler = new StubHandler(request => request.RequestUri!.AbsoluteUri switch
            {
                var url when url.StartsWith("https://ghcr.io/token", StringComparison.Ordinal) => Json("""{"token":"anon"}"""),
                var url when url.StartsWith("https://ghcr.io/v2/littlehund/autosourcarr/tags/list", StringComparison.Ordinal)
                    => Json(new JsonObject { ["tags"] = new JsonArray(published.Select(tag => (JsonNode?)tag).ToArray()) }.ToJsonString()),
                ReleaseUpdates.ChangelogUrl => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Changelog) },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
            using var http = new HttpClient(handler);
            using var blood = new ReleaseUpdates("blood-0.1.0", Path.Combine(sandbox.Path, "blood.json"), http);
            using var csharp = new ReleaseUpdates("0.6.2", Path.Combine(sandbox.Path, "csharp.json"), http);
            var bloodAnnounced = new List<string>(); var csharpAnnounced = new List<string>();
            blood.NewVersion = bloodAnnounced.Add; csharp.NewVersion = csharpAnnounced.Add;

            // Both lines are at their newest release: nothing is offered, although 0.6.2 > 0.1.0 as numbers.
            blood.CheckAsync(CancellationToken.None).GetAwaiter().GetResult(); csharp.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
            var json = blood.Json(true, "auto");
            Check.True(!json["available"]!.GetValue<bool>() && json["latest"]!.GetValue<string>() == "blood-0.1.0" && json["current"]!.GetValue<string>() == "blood-0.1.0" && json["error"] is null, json.ToJsonString());
            Check.True(json["notes"]!.AsArray().Count == 0 && json["instructions"]!.AsArray().Count == 0, json.ToJsonString());
            json = csharp.Json(true, "auto");
            Check.True(!json["available"]!.GetValue<bool>() && json["latest"]!.GetValue<string>() == "0.6.2", json.ToJsonString());
            Check.Equal(0, handler.Requests.Count(url => url == ReleaseUpdates.ChangelogUrl)); // nothing new: the CHANGELOG is not fetched

            // Later all-C# releases appear, with far higher numbers: still nothing for the Blood build.
            published.AddRange(["0.6.3", "0.7.0", "1.0.0"]);
            blood.CheckAsync(CancellationToken.None).GetAwaiter().GetResult(); csharp.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
            json = blood.Json(true, "auto");
            Check.True(!json["available"]!.GetValue<bool>() && json["latest"]!.GetValue<string>() == "blood-0.1.0" && bloodAnnounced.Count == 0, json.ToJsonString());
            json = csharp.Json(true, "latest");
            Check.True(json["available"]!.GetValue<bool>() && json["latest"]!.GetValue<string>() == "1.0.0" && string.Join(',', csharpAnnounced) == "1.0.0", json.ToJsonString());
            Check.True(json["instructions"]!.AsArray().Single()!.GetValue<string>().Contains("autosourcarr:latest:", StringComparison.Ordinal), json.ToJsonString());
            Check.True(json["notes"]!.AsArray().All(note => !note!["version"]!.GetValue<string>().StartsWith("blood", StringComparison.Ordinal)), "no Blood notes for a C# build");

            // A later Blood release appears: only the Blood build announces it, with the Blood notes and the Blood tags.
            published.AddRange(["blood-0.1.1", "blood-0.2.0"]);
            blood.CheckAsync(CancellationToken.None).GetAwaiter().GetResult(); csharp.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
            json = blood.Json(true, "auto");
            Check.True(json["available"]!.GetValue<bool>() && json["latest"]!.GetValue<string>() == "blood-0.2.0" && string.Join(',', bloodAnnounced) == "blood-0.2.0", json.ToJsonString());
            Check.Equal("blood-0.2.0,blood-0.1.1", string.Join(',', json["notes"]!.AsArray().Select(note => note!["version"]!.GetValue<string>())));
            var steps = json["instructions"]!.AsArray().Select(line => line!.GetValue<string>()).ToArray();
            Check.True(steps.Length == 2 && steps[0].Contains("autosourcarr:blood-latest:", StringComparison.Ordinal) && steps[1].Contains("autosourcarr:blood-0.2.0 ", StringComparison.Ordinal)
                && steps.All(line => !line.Contains("autosourcarr:latest", StringComparison.Ordinal)), string.Join(" | ", steps));
            Check.True(csharp.Json(true, "auto")["latest"]!.GetValue<string>() == "1.0.0" && string.Join(',', csharpAnnounced) == "1.0.0", "the C# build still sees only its own line");

            // A dismissal is for a version of the own line and lasts until the next one.
            blood.Dismiss("blood-0.2.0");
            Check.True(blood.Json(true, "auto")["dismissed"]!.GetValue<bool>(), "dismissed");
            published.Add("9.9.9");
            blood.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
            Check.True(blood.Json(true, "auto")["dismissed"]!.GetValue<bool>() && blood.Json(true, "auto")["latest"]!.GetValue<string>() == "blood-0.2.0", "a plain release does not reopen the notice");
        });

        suite.Add("release line: old release reports are old for a Blood build although 0.6 is more than 0.1; a C# build compares numbers as before", () =>
        {
            foreach (var old in new[] { "0.4.1", "0.5.0", "0.6.1", "0.6.2" }) Check.True(OldFileCleanup.OlderRelease(old, "blood-0.1.0"), old + " is before blood-0.1.0");
            foreach (var later in new[] { "0.6.3", "0.9.0", "1.0.0" }) Check.True(!OldFileCleanup.OlderRelease(later, "blood-0.1.0"), later + " is not known to be before blood-0.1.0");
            Check.True(OldFileCleanup.OlderRelease("0.6.2", "blood-9.9.9"), "the same for every later Blood release");
            Check.True(OldFileCleanup.OlderRelease("0.4.1", "0.6.2") && OldFileCleanup.OlderRelease("0.6.1", "0.6.2") && !OldFileCleanup.OlderRelease("0.6.2", "0.6.2") && !OldFileCleanup.OlderRelease("0.9.0", "0.6.2"), "C# line: by number");
            Check.True(OldFileCleanup.OlderRelease("0.4.1", "0.5.0-test") && !OldFileCleanup.OlderRelease("0.9.0", "0.5.0-test"), "a version with a suffix is read as before");
        });
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
}
