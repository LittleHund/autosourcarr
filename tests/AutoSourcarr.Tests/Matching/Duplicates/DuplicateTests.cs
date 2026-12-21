using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue;
using AutoSourcarr.Core.Catalogue.Structure;
using AutoSourcarr.Core.Matching.Decisions;
using AutoSourcarr.Core.Matching.Duplicates;
using AutoSourcarr.Core.Persistence;

namespace AutoSourcarr.Tests.Matching;

public static class DuplicateTests
{
    private static readonly DecisionActor Person = DecisionActor.User("tester");
    private static long N(JsonNode? node) => long.Parse((node ?? throw new InvalidOperationException("missing number")).ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture);

    public static void Register(TestSuite suite)
    {
        suite.Add("duplicates: synthetic duplicate test set scores no wrong merges", () =>
        {
            var result = DuplicateTestSet.Evaluate(DuplicateTestSet.SyntheticPath);
            Console.WriteLine(DuplicateTestSet.Report(result));
            Check.True(result.Pairs >= 60, "The synthetic set keeps at least 60 pairs");
            Check.True(result.WrongMerges.Count == 0, "Wrong merges: " + string.Join("; ", result.WrongMerges));
            Check.True(result.Recall >= 0.5, "Recall on same-work pairs fell to " + result.Recall.ToString("P1", CultureInfo.InvariantCulture));
            // The same pairs through match-on-ingest (side a, then side b): a different work never attaches.
            Check.True(result.Ingest is { } ingest && ingest.Pairs == result.Pairs, "the ingest path is evaluated over the same pairs");
            Check.True(result.Ingest!.WrongMerges.Count == 0, "Ingest wrong merges: " + string.Join("; ", result.Ingest!.WrongMerges));
        });
        // The user's own decisions (2,680 pairs). Removed from the repository at cutover (phase 14): the test registers
        // only when a local copy exists at DuplicateTestSet.UserPath (git-ignored) or the environment variable names one.
        // With the local copy the suite runs every different-work pair (the only ones that can merge wrongly) plus an
        // even sample of the same-work pairs, 300 in all; the environment variable runs the whole set.
        // Pairs labelled same came from historical automatic merges, so recall is reported, never asserted.
        var privateSet = Environment.GetEnvironmentVariable(DuplicateTestSet.EnvironmentVariable);
        var whole = !string.IsNullOrWhiteSpace(privateSet) && File.Exists(privateSet);
        if (whole || File.Exists(DuplicateTestSet.UserPath))
            suite.Add("duplicates: user duplicate test set scores no wrong merges on the automatic sweep or on ingest", () =>
            {
                using var sample = new Sandbox();
                var path = whole ? privateSet! : DuplicateTestSet.Sample(DuplicateTestSet.UserPath, 300, Path.Combine(sample.Path, "pairs.json"));
                var result = DuplicateTestSet.Evaluate(path);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"user duplicate set: pairs {result.Pairs} · wrong merges {result.WrongMerges.Count} · recall {result.Recall:P1} · ingest wrong merges {result.Ingest?.WrongMerges.Count} · ingest recall {result.Ingest?.Recall:P1}"));
                Check.True(result.WrongMerges.Count == 0, "Wrong merges: " + result.WrongMerges.Count.ToString(CultureInfo.InvariantCulture));
                // Owner decision 2026-11-02: match-on-ingest never attaches on a title alone (it attached 15 of the 66
                // identical-title different-work pairs before), so ingest has no wrong merges either.
                foreach (var wrong in result.Ingest?.WrongMerges ?? []) Console.WriteLine("ingest wrong merge " + wrong);
                Check.True(result.Ingest is { WrongMerges.Count: 0 }, "Ingest wrong merges: " + (result.Ingest?.WrongMerges.Count ?? -1).ToString(CultureInfo.InvariantCulture));
            });

        suite.Add("duplicates: stand-in gate blocks editions, adaptations, sequels and other creators", () =>
        {
            var gate = new TextAutomaticMatchGate();
            static JsonObject S(string[] titles, string author = "Same Author", long? year = null, string color = "unknown", string media = "unknown")
            {
                var value = new JsonObject
                {
                    ["titles"] = new JsonArray(titles.Select(title => (JsonNode?)title).ToArray()), ["author"] = author, ["color_mode"] = color, ["media_mode"] = media,
                    ["normalized_titles"] = new JsonArray(titles.Select(title => (JsonNode?)AutoSourcarr.Core.Matching.TextMatcher.NormalizeTitle(title)).ToArray()),
                };
                if (year is { } y) value["year"] = y;
                return value;
            }
            Check.True(gate.Decide(S(["The Long Journey Home", "Nagai Tabiji no Kaeri"]), S(["Nagai Tabiji no Kaeri", "The Long Journey Home"])).Eligible, "two exact distinctive titles merge");
            Check.True(gate.Decide(S(["The Long Journey Home"]), S(["The Long Journey Home!"])).Eligible, "punctuation variant with the same creator merges");
            Check.True(!gate.Decide(S(["The Long Journey Home"]), S(["The Long Journey Home"], "Someone Else Entirely")).Eligible, "different creators never merge");
            Check.True(!gate.Decide(S(["The Long Journey Home"], year: 2001), S(["The Long Journey Home"], year: 2012)).Eligible, "different years never merge");
            Check.True(!gate.Decide(S(["The Long Journey Home"]), S(["The Long Journey Home (Colored)"])).Eligible, "colored edition never merges with the plain edition");
            Check.True(!gate.Decide(S(["The Long Journey Home"], color: "colored"), S(["The Long Journey Home"], color: "monochrome")).Eligible, "colored/monochrome edition modes never merge");
            Check.True(!gate.Decide(S(["The Long Journey Home"]), S(["The Long Journey Home (Light Novel)"])).Eligible, "novel adaptation never merges");
            Check.True(!gate.Decide(S(["The Long Journey Home 2"]), S(["The Long Journey Home 3"])).Eligible, "sequel numbers never merge");
            Check.True(!gate.Decide(S(["First Love"]), S(["First Love"])).Eligible, "generic exact titles are not proof");
            var trusted = S(["Generic"]); trusted["identity_details"] = new JsonArray(new JsonObject { ["provider"] = "anilist", ["external_id"] = "7", ["match_type"] = "manual", ["locked"] = true });
            var other = S(["Other Name"], "Different Person"); other["identity_details"] = trusted["identity_details"]!.DeepClone();
            // 0.6.0 (owner decision 2026-12-21, hard rule 2): a trusted identity alone no longer merges; the titles must reach
            // the 0.94 floor and pass the sequel-number check. A pair that fails keeps the shared identity as review evidence.
            var refused = gate.Decide(trusted, other);
            Check.True(!refused.Eligible && refused.Reason.Contains("needs review", StringComparison.Ordinal), "a trusted identity with unlike titles goes to review: " + refused.Reason);
            Check.Equal("[[\"anilist\",\"7\"]]", refused.Evidence["trusted_shared_identities"]!.ToJsonString());
            var same = S(["Generic"], "Different Person"); same["identity_details"] = trusted["identity_details"]!.DeepClone();
            var allowed = gate.Decide(trusted, same);
            Check.True(allowed.Eligible && allowed.Reason.StartsWith("trusted shared anilist identity 7", StringComparison.Ordinal), "a trusted identity with a title at the floor merges, creators aside: " + allowed.Reason);
            var near = S(["The Long Journey Home!"], "Different Person"); near["identity_details"] = trusted["identity_details"]!.DeepClone();
            var longer = S(["The Long Journey Home"]); longer["identity_details"] = trusted["identity_details"]!.DeepClone();
            Check.True(gate.Decide(longer, near).Eligible, "a trusted identity with a punctuation variant merges");
            var sequel = S(["The Long Journey Home 2"]); sequel["identity_details"] = trusted["identity_details"]!.DeepClone();
            var part = S(["The Long Journey Home 3"]); part["identity_details"] = trusted["identity_details"]!.DeepClone();
            Check.True(!gate.Decide(sequel, part).Eligible, "a trusted identity never merges different sequel numbers");
            foreach (var kind in new[] { "source-exact", "manual-search" })
            {
                var a = S(["Generic"]); a["identity_details"] = new JsonArray(new JsonObject { ["provider"] = "mal", ["external_id"] = "9", ["match_type"] = kind });
                var b = S(["Entirely Unrelated Words"]); b["identity_details"] = a["identity_details"]!.DeepClone();
                Check.True(!gate.Decide(a, b).Eligible, kind + " identity with unlike titles is not merged");
            }
            Check.True(!gate.Decide(S(["The Long Journey Home"], "A, B"), S(["The Long Journey Home"], "A, C")).Eligible, "two adaptations with different artists never merge");
            // Hard rule 2 / owner decision C (2026-11-04: the sweep too): a title alone never merges automatically. Exact
            // titles need agreeing creators; a summary, an exact cover or a shared identity are the other corroborations.
            Check.True(!gate.Decide(S(["Blue Flag", "Ao no Flag"], ""), S(["Blue Flag", "Ao no Flag"])).Eligible, "short exact titles with a creator missing are not proof");
            Check.True(!gate.Decide(S(["The Long Journey Home", "Nagai Tabiji no Kaeri"], ""), S(["Nagai Tabiji no Kaeri", "The Long Journey Home"])).Eligible,
                "specific exact titles with a creator missing are not proof either");
            Check.True(!gate.Decide(S(["The Long Journey Home", "Nagai Tabiji no Kaeri"], ""), S(["Nagai Tabiji no Kaeri", "The Long Journey Home"], "")).Eligible,
                "exact titles with no creators at all are not proof");
            var withSummary = S(["The Long Journey Home"], ""); withSummary["descriptions"] = new JsonArray("A retired courier walks across the northern mountains to return a letter he never delivered forty years ago.");
            var sameSummary = S(["The Long Journey Home"], ""); sameSummary["descriptions"] = withSummary["descriptions"]!.DeepClone();
            Check.True(gate.Decide(withSummary, sameSummary).Eligible, "an exact distinctive title with the same summary still merges");
            var production = new AutoSourcarr.Core.Matching.Scoring.ScoredAutomaticMatchGate(gate);
            Check.True(!production.Decide(S(["The Long Journey Home", "Nagai Tabiji no Kaeri"], ""), S(["Nagai Tabiji no Kaeri", "The Long Journey Home"])).Eligible,
                "the production sweep gate refuses a title-only pair");
            var scored = new AutoSourcarr.Core.Matching.Scoring.ScoredAutomaticMatchGate(gate);
            Check.True(!scored.Decide(S(["The Long Journey Home", "Nagai Tabiji no Kaeri"], "Writer Lee"), S(["The Long Journey Home", "Nagai Tabiji no Kaeri"], "Writer Park")).Eligible,
                "the production gate refuses two different writers sharing name parts");
        });

        suite.Add("duplicates: automatic consolidation is non-transitive and logged as automatic", () =>
        {
            using var f = new DuplicateFixture();
            var a = f.Entry(["The Crimson Lantern Society", "Akai Chouchin no Kai"], ["Mori Takeshi"], 2010);
            var b = f.Entry(["The Crimson Lantern Society", "Akai Chouchin no Kai", "Lanterns of the Crimson Street", "Beniiro Machi no Toumyou"], ["Mori Takeshi"], 2010);
            var c = f.Entry(["Lanterns of the Crimson Street", "Beniiro Machi no Toumyou"], ["Mori Takeshi"], 2010);
            var lone = f.Entry(["A Completely Unrelated Story Here"], ["Someone Else"], 1999);
            f.Duplicates.RepairCatalogDuplicates(DecisionActor.Automatic);
            Check.Equal(f.Canonical(a), f.Canonical(b));
            Check.True(f.Canonical(c) != f.Canonical(a), "A-B and B-C never imply A-C");
            Check.Equal(lone, f.Canonical(lone));
            Check.Equal(1L, f.Scalar("SELECT COUNT(*) FROM automatic_merge_events"));
            Check.Equal(2L, f.Scalar("SELECT COUNT(*) FROM automatic_merge_lineage"));
            Check.True(f.Log.Events.Any(e => e.Kind == "merge.automatic" && e.Actor == DecisionActor.Automatic), "automatic merge recorded with the automatic actor");
            var history = f.Duplicates.History();
            Check.Equal(1L, N(history["total"]));
            var detail = f.Duplicates.HistoryDetail(N(history["items"]![0]!["id"]));
            Check.Equal(2, detail["before"]!.AsArray().Count);
            Check.Throws<KeyNotFoundException>(() => f.Duplicates.HistoryDetail(424242));
        });

        suite.Add("duplicates: reviews win over automation and are logged with the person", () =>
        {
            using var f = new DuplicateFixture();
            var a = f.Entry(["The Silver Archive of Dawn", "Gin no Shoko"], ["Hara Yuu"], 2015);
            var b = f.Entry(["The Silver Archive of Dawn", "Gin no Shoko"], ["Hara Yuu"], 2015);
            var review = f.Duplicates.Review(a, b, "not_duplicate", Person);
            Check.Equal("not_duplicate", review["decision"]!.GetValue<string>());
            f.Duplicates.RepairCatalogDuplicates(DecisionActor.Automatic);
            Check.True(f.Canonical(a) != f.Canonical(b), "a not-duplicate review is never merged automatically");
            Check.True(f.Log.Events.Any(e => e.Kind == "review.duplicate" && e.Actor == Person), "review recorded with the person");
            f.Duplicates.Review(a, b, "clear", Person);
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM duplicate_reviews"));
            var merged = f.Duplicates.Review(a, b, "duplicate", Person);
            Check.True(merged["merged"]!.GetValue<bool>(), "a duplicate review merges");
            Check.Equal(f.Canonical(a), f.Canonical(b));
            Check.Equal(2L, f.Scalar("SELECT COUNT(*) FROM manual_match_bindings"));
            Check.Equal(2L, f.Scalar("SELECT COUNT(*) FROM source_matches WHERE locked=1 AND match_type='manual'") + f.Scalar("SELECT COUNT(*) FROM source_variants WHERE locked=1 AND match_type='manual'"));
            Check.True(f.Log.Events.Any(e => e.Kind == "merge.manual" && e.Actor == Person && e.Records.Count == 2), "manual merge recorded with both records");
        });

        suite.Add("duplicates: a workbench merge is a reviewed duplicate: records locked, one manual group, one transaction", () =>
        {
            using var f = new DuplicateFixture();
            var a = f.Entry(["The Paper Moon Courier"], ["Sato Ken"], 2012);
            var b = f.Entry(["Paper Moon Courier"], ["Sato Ken"], 2012);
            var merged = f.Duplicates.MergeReviewed(a, b, Person, "workbench", "manual-review-workbench");
            Check.Equal(f.Canonical(a), f.Canonical(b));
            Check.True(merged["manual_group_id"] is JsonValue, "the reviewed records form one manual group");
            Check.Equal(2L, f.Scalar("SELECT COUNT(*) FROM manual_match_bindings WHERE group_id IS NOT NULL"));
            Check.Equal(2L, f.Scalar("SELECT COUNT(*) FROM source_matches WHERE locked=1 AND match_type='manual' AND active=1") + f.Scalar("SELECT COUNT(*) FROM source_variants WHERE locked=1 AND match_type='manual' AND active=1"));
            Check.Equal(1L, f.Scalar("SELECT COUNT(*) FROM duplicate_review_history WHERE decision='duplicate'"));
            Check.True(f.Log.Events.Count(e => e.Kind == "merge.manual" && e.Actor == Person) == 1, "one manual merge decision with the person");
            Check.Throws<InvalidOperationException>(() => f.Duplicates.MergeReviewed(a, b, Person, "again"));
        });

        suite.Add("duplicates: a merge and its rollback event, lineage and decision commit together or not at all", () =>
        {
            using var f = new DuplicateFixture();
            var a = f.Entry(["The Crimson Lantern Society", "Akai Chouchin no Kai"], ["Mori Takeshi"], 2010);
            var b = f.Entry(["The Crimson Lantern Society", "Akai Chouchin no Kai"], ["Mori Takeshi"], 2010);
            var failing = new DuplicateMatching(f.Database, f.Gate, f.Structure, f.Evidence.Snapshot, new FailingDecisionLog(), () => f.Settings);
            var decision = new JsonObject { ["eligible"] = true, ["reason"] = "2 exact native titles" };
            Check.Throws<InvalidOperationException>(() => failing.MergeAutomatic(a, b, decision, DecisionActor.Automatic));
            Check.True(f.Canonical(a) != f.Canonical(b), "the merge rolled back with its decision");
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM automatic_merge_events"));
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM automatic_merge_lineage"));
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM entry_aliases"));
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM pending_entry_merges"));
            Check.Throws<InvalidOperationException>(() => failing.Review(a, b, "duplicate", Person));
            Check.True(f.Canonical(a) != f.Canonical(b), "a reviewed merge rolls back with its group and decision");
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM manual_match_bindings"));
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM duplicate_review_history"));
            var target = f.Duplicates.MergeAutomatic(a, b, decision, DecisionActor.Automatic);
            Check.Equal(target, f.Canonical(a));
            Check.Equal(1L, f.Scalar("SELECT COUNT(*) FROM automatic_merge_events"));
        });

        suite.Add("duplicates: automatic merges never drop manual titles; manual merges keep them on the survivor", () =>
        {
            using var f = new DuplicateFixture();
            var curated = f.Entry(["The Hollow Bell Garden", "Utsuro Kane no Niwa"], ["Abe Rin"], 2014);
            var reliable = f.Entry(["The Hollow Bell Garden", "Utsuro Kane no Niwa"], ["Abe Rin"], 2014, locked: true);
            f.Database.Write(DatabaseFile.Catalog, c =>
            {
                c.Execute("INSERT INTO titles(entry_id,title,normalized,title_type) VALUES($p0,'Hollow Bell','hollow bell','manual')", ("$p0", curated));
                return c.Execute("INSERT INTO preferred_title_overrides(entry_id,title,updated_at) VALUES($p0,'Hollow Bell','2026-01-01')", ("$p0", curated));
            });
            var evidence = f.Duplicates.GroupEvidence(curated, reliable);
            Check.True(!evidence["eligible"]!.GetValue<bool>() && evidence["reason"]!.GetValue<string>() == "manual-titles", evidence.ToJsonString());
            Check.Throws<InvalidOperationException>(() => f.Duplicates.MergeAutomatic(curated, reliable, new JsonObject { ["reason"] = "test" }, DecisionActor.Automatic));
            Check.True(f.Canonical(curated) != f.Canonical(reliable), "nothing was merged");
            f.Duplicates.Review(curated, reliable, "duplicate", Person);
            Check.Equal(reliable, f.Canonical(curated));
            Check.Equal(1L, f.Scalar("SELECT COUNT(*) FROM titles WHERE title_type='manual' AND entry_id=" + reliable.ToString(CultureInfo.InvariantCulture)));
            Check.Equal(1L, f.Scalar("SELECT COUNT(*) FROM preferred_title_overrides WHERE entry_id=" + reliable.ToString(CultureInfo.InvariantCulture)));
        });

        suite.Add("duplicates: a split and its decision_log row commit in one transaction (a failing log write leaves no split)", () =>
        {
            using var f = new DuplicateFixture();
            var log = new DecisionLog(f.Database);
            var entry = f.Entry(["The Glass Garden Chronicle"], ["Aoi Sora"], 2018);
            var wrong = f.Attach(entry, "Swordmaster of the Endless Sky");
            IDuplicateStructure structure = f.Structure;
            var entries = f.Scalar("SELECT COUNT(*) FROM entries");
            try
            {
                structure.SplitRecords(entry, [wrong], true, "split-duplicate", (_, original, created) =>
                {
                    log.Record(new DecisionEvent("split", Person, [original, created], ["x"], "test"));
                    throw new InvalidOperationException("log failure after the row was written");
                });
                Check.True(false, "the failure must reach the caller");
            }
            catch (InvalidOperationException error) when (error.Message.StartsWith("log failure", StringComparison.Ordinal)) { }
            Check.Equal(entries, f.Scalar("SELECT COUNT(*) FROM entries"));
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM decision_log"));
            Check.Equal(entry, f.Database.Read(DatabaseFile.Catalog, c => c.Query("SELECT entry_id FROM source_matches WHERE source_id=$p0 AND source_manga_id=$p1 AND active=1 UNION ALL SELECT entry_id FROM source_variants WHERE source_id=$p0 AND source_manga_id=$p1 AND active=1",
                ("$p0", wrong.SourceId), ("$p1", wrong.MangaId)).Single().Integer("entry_id")));
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM pending_entry_splits") + f.Scalar("SELECT COUNT(*) FROM duplicate_split_history"));

            // Through the duplicate owner with the real log: the split and its row are both there.
            var duplicates = new DuplicateMatching(f.Database, f.Gate, f.Structure, f.Evidence.Snapshot, log, () => f.Settings);
            var split = duplicates.UnmatchRecords(entry, [wrong], Person);
            var created = N(split["new_entry_id"]);
            Check.True(created != entry, "split happened");
            Check.Equal(1L, f.Scalar("SELECT COUNT(*) FROM decision_log WHERE kind='split' AND entries_json LIKE '%" + created.ToString(CultureInfo.InvariantCulture) + "%'"));

            // Audit A5: unbind and separate write their not-duplicate review inside the split; a failing review write leaves no split.
            var other = f.Entry(["The Bronze Harbor Tales"], ["Kai Ren"], 2019);
            var automatic = f.Attach(other, "Totally Different Mecha Story");
            f.Attach(other, "The Bronze Harbor Tales", "manual", locked: true);
            var before = f.Scalar("SELECT COUNT(*) FROM entries"); var rows = f.Scalar("SELECT COUNT(*) FROM decision_log");
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("ALTER TABLE duplicate_review_history RENAME TO duplicate_review_history_gone"));
            Check.Throws<Microsoft.Data.Sqlite.SqliteException>(() => duplicates.UnbindAutomaticRecords(other, Person));
            Check.Equal(before, f.Scalar("SELECT COUNT(*) FROM entries"));
            Check.Equal(rows, f.Scalar("SELECT COUNT(*) FROM decision_log"));
            Check.Equal(other, f.Database.Read(DatabaseFile.Catalog, c => c.Query("SELECT entry_id FROM source_matches WHERE source_id=$p0 AND source_manga_id=$p1 AND active=1 UNION ALL SELECT entry_id FROM source_variants WHERE source_id=$p0 AND source_manga_id=$p1 AND active=1",
                ("$p0", automatic.SourceId), ("$p1", automatic.MangaId)).Single().Integer("entry_id")));
            Check.Throws<Microsoft.Data.Sqlite.SqliteException>(() => duplicates.SeparateSourceRecord(other, automatic.SourceId, automatic.MangaId, "Totally Different Mecha Story", Person));
            Check.Equal(before, f.Scalar("SELECT COUNT(*) FROM entries"));
            Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM manual_separate_records WHERE target_entry_id=" + other.ToString(CultureInfo.InvariantCulture)));
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("ALTER TABLE duplicate_review_history_gone RENAME TO duplicate_review_history"));
            var unbound = duplicates.UnbindAutomaticRecords(other, Person);
            Check.Equal(1L, N(unbound["split_records"]));
            Check.Equal(1L, f.Scalar("SELECT COUNT(*) FROM decision_log WHERE kind='review.duplicate'"));
        });

        suite.Add("duplicates: unmatch, unbind and redo split records without touching manual ones", () =>
        {
            using var f = new DuplicateFixture();
            var entry = f.Entry(["The Glass Garden Chronicle"], ["Aoi Sora"], 2018);
            var wrong = f.Attach(entry, "Swordmaster of the Endless Sky");
            var kept = f.Attach(entry, "The Glass Garden Chronicle", "manual", locked: true);
            var split = f.Duplicates.UnmatchRecords(entry, [wrong], Person);
            var created = N(split["new_entry_id"]);
            Check.True(created != entry, "unmatch creates a separate entry");
            Check.Equal("not_duplicate", f.Database.Read(DatabaseFile.Catalog, c => DuplicateEvidence.Review(c, entry, created)));
            Check.Equal(1L, f.Scalar("SELECT COUNT(*) FROM manual_separate_records"));
            Check.True(f.Log.Events.Any(e => e.Kind == "split" && e.Actor == Person), "split recorded with the person");

            var other = f.Entry(["The Bronze Harbor Tales"], ["Kai Ren"], 2019);
            var automatic = f.Attach(other, "Totally Different Mecha Story");
            f.Attach(other, "The Bronze Harbor Tales", "manual", locked: true);
            var unbound = f.Duplicates.UnbindAutomaticRecords(other, Person);
            Check.Equal(1L, N(unbound["split_records"]));
            var owner = f.Database.Read(DatabaseFile.Catalog, c => c.Query("SELECT entry_id FROM source_matches WHERE source_id=$p0 AND active=1 UNION ALL SELECT entry_id FROM source_variants WHERE source_id=$p0 AND active=1", ("$p0", automatic.SourceId)).Single().Integer("entry_id"));
            Check.True(owner != other, "the automatic record left the entry");
            Check.Equal(2L, f.Database.Read(DatabaseFile.Catalog, c => Convert.ToInt64(c.Scalar("SELECT COUNT(*) FROM (SELECT 1 FROM source_matches WHERE entry_id=$p0 AND active=1 UNION ALL SELECT 1 FROM source_variants WHERE entry_id=$p0 AND active=1)", ("$p0", other)), CultureInfo.InvariantCulture)));

            var third = f.Entry(["The Iron Lotus Saga"], ["Mei Lan"], 2020, locked: true);
            f.Attach(third, "An Entirely Unrelated Cooking Manga");
            var manual = f.Attach(third, "The Iron Lotus Saga", "manual", locked: true);
            var redo = f.Duplicates.PrepareRedo(third, Person);
            Check.Equal(1L, N(redo["split_records"]));
            Check.True(N(redo["preserved_records"]) >= 2, "anchor and manual record stay");
            Check.Equal(third, f.Database.Read(DatabaseFile.Catalog, c => DuplicateEvidence.Canonical(c, c.Query("SELECT entry_id FROM source_matches WHERE source_id=$p0 AND active=1 UNION ALL SELECT entry_id FROM source_variants WHERE source_id=$p0 AND active=1", ("$p0", manual.SourceId)).Single().Integer("entry_id"))));
            Check.True(f.Log.Events.Any(e => e.Kind == "split.redo"), "redo recorded");
            _ = kept;
        });

        suite.Add("duplicates: review snapshot feeds candidates, pruning and status counts", () =>
        {
            using var f = new DuplicateFixture();
            var a = f.Entry(["The Midnight Cartographer"], ["Ito Ren"], 2016);
            var b = f.Entry(["The Midnight Cartographer"], ["Someone Different"], 2016);
            Check.True(f.Duplicates.GroupsCached() is null, "no snapshot before the first scan");
            var groups = f.Duplicates.Groups(force: true);
            Check.Equal(1, groups.Count);
            var pair = groups[0]!["pairs"]![0]!;
            Check.True(!pair["auto_merge_eligible"]!.GetValue<bool>(), "different creators are shown for review, not merged");
            var summary = f.Duplicates.SnapshotSummary();
            Check.True(summary["ready"]!.GetValue<bool>(), "snapshot ready");
            Check.Equal(2L, N(summary["entries"]));
            var cached = f.Duplicates.CandidatesCached([a])!;
            Check.True(cached[a.ToString(CultureInfo.InvariantCulture)] is JsonObject, "cached candidates for the entry");
            var stats = new CatalogueStatusStats(f.Database, () => f.Settings, duplicates: f.Duplicates.SnapshotSummary).Build();
            Check.Equal(2L, N(stats["catalog"]!["possible_duplicates"]));
            Check.Equal(1L, N(stats["catalog"]!["duplicate_groups"]));
            var reviewed = f.Duplicates.Review(a, b, "not_duplicate", Person);
            Check.Equal(0, reviewed["groups"]!.AsArray().Count);
            var filtered = DuplicateMatching.Filter(groups, _ => false);
            Check.Equal(0, filtered.Count);
            Check.Equal(0L, N(f.Duplicates.AutoMergePreview()["pair_count"]));
        });

        suite.Add("duplicates: a scan that finishes after an invalidation is published and stays stale", () =>
        {
            var gate = new HookedGate();
            using var f = new DuplicateFixture(gate);
            f.Entry(["The Midnight Cartographer"], ["Ito Ren"], 2016);
            f.Entry(["The Midnight Cartographer"], ["Someone Different"], 2016);
            gate.Hook = () => f.Duplicates.Invalidate();
            var groups = f.Duplicates.Groups(force: true);
            Check.Equal(1, groups.Count);
            Check.Equal(1, f.Duplicates.GroupsCached()!.Count);
            var summary = f.Duplicates.SnapshotSummary();
            Check.True(summary["ready"]!.GetValue<bool>() && summary["stale"]!.GetValue<bool>(), "published, and still stale so a later refresh runs");
            gate.Hook = null;
            f.Duplicates.Groups(force: true);
            Check.True(!f.Duplicates.SnapshotSummary()["stale"]!.GetValue<bool>(), "an undisturbed scan is current");
        });

        suite.Add("duplicates: a pair reviewed not duplicate during the scan is not published", () =>
        {
            var gate = new HookedGate();
            using var f = new DuplicateFixture(gate);
            var a = f.Entry(["The Midnight Cartographer"], ["Ito Ren"], 2016);
            var b = f.Entry(["The Midnight Cartographer"], ["Someone Different"], 2016);
            var c = f.Entry(["The Paper Lantern Atlas"], ["Abe Rin"], 2011);
            var d = f.Entry(["The Paper Lantern Atlas"], ["Another Person"], 2011);
            var once = false;
            gate.Hook = () => { if (once) return; once = true; f.Duplicates.Review(a, b, "not_duplicate", Person); };
            var groups = f.Duplicates.Groups(force: true);
            Check.Equal(1, groups.Count);
            var cached = f.Duplicates.GroupsCached()!;
            Check.Equal(1, cached.Count);
            var ids = cached[0]!["entry_ids"]!.AsArray().Select(N).ToArray();
            Check.True(ids.SequenceEqual([c, d]), "only the unreviewed pair is listed: " + string.Join(",", ids));
            Check.True(f.Duplicates.SnapshotSummary()["stale"]!.GetValue<bool>(), "stays stale");
        });

        suite.Add("duplicates: the sweep merges an eligible pair beyond the first 10,000 entries", () =>
        {
            using var f = new DuplicateFixture();
            f.Database.Write(DatabaseFile.Catalog, c =>
            {
                for (var i = 0; i < 10001; i++)
                    c.Execute("INSERT INTO entries(preferred_title,created_at,updated_at) VALUES($p0,'2026-10-21','2026-10-21')", ("$p0", "Filler " + i.ToString(CultureInfo.InvariantCulture)));
                return 0;
            });
            var a = f.Entry(["The Crimson Lantern Society", "Akai Chouchin no Kai"], ["Mori Takeshi"], 2010);
            var b = f.Entry(["The Crimson Lantern Society", "Akai Chouchin no Kai"], ["Mori Takeshi"], 2010);
            Check.True(a > 10000 && b > 10000, "the pair lies beyond the old cap");
            var result = f.Duplicates.RunAutomaticAsync().GetAwaiter().GetResult();
            Check.Equal(f.Canonical(a), f.Canonical(b));
            Check.Equal(1L, N(result["merged"]));
            Check.True(N(result["checked"]) > 10000, "every entry is covered");
        });

        suite.Add("duplicates: the consolidate preview answers from the snapshot without rescanning", () =>
        {
            var gate = new HookedGate();
            using var f = new DuplicateFixture(gate);
            f.Entry(["The Crimson Lantern Society", "Akai Chouchin no Kai"], ["Mori Takeshi"], 2010);
            f.Entry(["The Crimson Lantern Society", "Akai Chouchin no Kai"], ["Mori Takeshi"], 2010);
            var empty = f.Duplicates.AutoMergePreview();
            Check.True(empty["pending"]!.GetValue<bool>() && N(empty["pair_count"]) == 0, "no snapshot yet: pending, nothing listed");
            Check.Equal(0, gate.Calls);
            f.Duplicates.Groups(force: true);
            var calls = gate.Calls;
            var preview = f.Duplicates.AutoMergePreview();
            Check.Equal(1L, N(preview["pair_count"]));
            Check.True(!preview["pending"]!.GetValue<bool>() && !preview["stale"]!.GetValue<bool>(), "a current snapshot is not pending");
            f.Duplicates.Invalidate();
            var stale = f.Duplicates.AutoMergePreview();
            Check.True(stale["pending"]!.GetValue<bool>() && stale["stale"]!.GetValue<bool>() && N(stale["pair_count"]) == 1, "a stale snapshot still answers and says so");
            Check.Equal(calls, gate.Calls);
        });

        suite.Add("duplicates: automatic merge reasons exclude manual, import and split merges", () =>
        {
            Check.True(DuplicateMatching.AutomaticMergeReason("merge:automatic-safe:2 exact native titles"), "automatic-safe");
            Check.True(DuplicateMatching.AutomaticMergeReason("merge:automatic-consolidation"), "consolidation");
            Check.True(!DuplicateMatching.AutomaticMergeReason("merge:manual-duplicate-review"), "manual");
            Check.True(!DuplicateMatching.AutomaticMergeReason("merge:import-source-bind"), "import");
            Check.True(!DuplicateMatching.AutomaticMergeReason(""), "empty");
        });

        suite.Add("duplicates: pausing automatic matching defers sweeps until every reason ends", () =>
        {
            using var f = new DuplicateFixture();
            using (f.Duplicates.PauseAutomatic("rebuild"))
            {
                using (f.Duplicates.PauseAutomatic("rebuild")) Check.True(f.Duplicates.Paused, "paused");
                Check.True(f.Duplicates.Paused, "still paused by the outer scope");
                var deferred = f.Duplicates.RunAutomaticAsync().GetAwaiter().GetResult();
                Check.True(deferred["deferred"]!.GetValue<bool>(), "sweep deferred while paused");
            }
            Check.True(!f.Duplicates.Paused, "resumed");
            Check.Equal(0, f.Duplicates.PauseReasons().Count);
        });
    }

    /// <summary>The stand-in gate with a call count and a hook that runs in the middle of a scan.</summary>
    private sealed class HookedGate : IAutomaticMatchGate
    {
        private readonly TextAutomaticMatchGate _inner = new();
        public Action? Hook { get; set; }
        public int Calls { get; private set; }
        public AutomaticMatchDecision Decide(JsonObject left, JsonObject right) { Calls++; Hook?.Invoke(); return _inner.Decide(left, right); }
    }

    private sealed class FailingDecisionLog : IDecisionLog
    {
        public long Record(DecisionEvent decision) => throw new InvalidOperationException("decision log unavailable");
    }
}
