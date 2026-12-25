using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Matching.Decisions;
using AutoSourcarr.Core.Persistence;
using static AutoSourcarr.Core.Matching.Manual.ManualSql;

namespace AutoSourcarr.Core.Catalogue.Maintenance;

/// <summary>
/// The manual decisions a normal database reset keeps although they name entries by id: "different works" reviews
/// (duplicate_reviews not_duplicate), separate-entry rules, main-title overrides, title scopes and manual aliases.
/// The reset clears the entries, so before clearing it saves the source records each named entry held
/// (<see cref="CarrySetting"/>); after subscriptions and manual matches are restored, <see cref="RekeyKeptDecisions"/>
/// points every kept decision at the entry that now holds those records (or that came back under its id / alias).
/// 0.6.0: a decision whose work is not back yet is not dropped: it stays saved with its records in the carry and is
/// re-attached by a later pass (after "Rebuild library", after the old catalogue was revalidated, at every start).
/// Only decisions of works that held no source record at the reset and are not subscribed are dropped, and counted.
/// </summary>
public sealed partial class CatalogueMaintenance
{
    /// <summary>Settings row holding what a normal reset must re-key (removed once re-keyed, and by a full reset).</summary>
    public const string CarrySetting = "reset_kept_decisions_v1";

    /// <summary>What a normal reset clears, stated exactly (the route summary and the reset log use it).</summary>
    public const string NormalResetSummary = "Database reset: entries, automatic matches and titles, merge/split history, automatic duplicate state and caches are cleared. "
        + "Kept: manual matches and groups (restored), deleted-record suppression, mixed-entry reviews, import history and configuration. "
        + "Different-works reviews, separate-entry rules, manual titles, title scopes and manual aliases are re-attached to the entry that holds their records after the restore; "
        + "so are library membership and monitoring (downloaded files stay). Those whose work is not back yet stay saved and are re-attached when its records return; "
        + "only decisions of works without any source record that are not subscribed are dropped and counted in the summary. "
        // 0.6.2 (GST-5): guest_reports is in neither reset list; an open report finds its entry again by its source records (GuestReports.Attach).
        + "Guest reports stay: an open one is shown again at the entry that holds its source records, or as gone when that is not clear. "
        + "Guest votes on duplicate pairs stay too: an open pair is attached again to the entries that hold its source records, or shown as gone when that is not clear.";

    /// <summary>The entries the id-based kept decisions (and library membership / monitoring) name.</summary>
    private static SortedSet<long> KeptDecisionEntries(DatabaseSession c)
    {
        var ids = new SortedSet<long>();
        foreach (var row in c.Query("SELECT left_entry_id,right_entry_id FROM duplicate_reviews WHERE decision='not_duplicate'")) { ids.Add(row.Integer("left_entry_id")); ids.Add(row.Integer("right_entry_id")); }
        foreach (var row in c.Query("SELECT target_entry_id,COALESCE(separate_entry_id_hint,0) hint FROM manual_separate_records")) { ids.Add(row.Integer("target_entry_id")); ids.Add(row.Integer("hint")); }
        // 0.5.2: library membership and monitoring stay through a reset too; they are re-keyed like the decisions.
        foreach (var sql in new[] { "SELECT entry_id FROM preferred_title_overrides", "SELECT entry_id FROM manual_title_scopes", "SELECT entry_id FROM titles WHERE title_type='manual'",
                     "SELECT entry_id FROM library_series", "SELECT entry_id FROM library_tracking" })
            foreach (var row in c.Query(sql)) ids.Add(row.Integer("entry_id"));
        ids.RemoveWhere(id => id <= 0);
        return ids;
    }

    private const string HeldRecords = "SELECT source_id,source_manga_id FROM source_matches WHERE entry_id=$p0 AND active=1 UNION SELECT source_id,source_manga_id FROM source_variants WHERE entry_id=$p0 AND active=1";

    /// <summary>
    /// 0.6.0, for the reset preview: works named by kept decisions that hold no source record. Their decisions are the ones
    /// a normal reset really drops, unless the work is a main-library subscription (those come back under their id).
    /// </summary>
    private static long KeptDecisionWorksWithoutRecords(DatabaseSession c)
    {
        JsonObject? carried = null;
        try { carried = c.Scalar("SELECT value FROM settings WHERE key=$p0", P(CarrySetting)) is string raw ? JsonNode.Parse(raw)?["records"] as JsonObject : null; }
        catch (JsonException) { carried = null; }
        return KeptDecisionEntries(c).Count(id => carried?[id.ToString(CultureInfo.InvariantCulture)] is null && c.Query(HeldRecords, P(Canonical(c, id))).Count == 0);
    }

    private static void CaptureKeptDecisions(DatabaseSession c)
    {
        var ids = KeptDecisionEntries(c);
        // 0.6.0: a carry still pending from an earlier reset is merged, never overwritten: its works are not back yet, so
        // their record lists and manual aliases exist only there.
        JsonObject? earlier = null;
        try { earlier = c.Scalar("SELECT value FROM settings WHERE key=$p0", P(CarrySetting)) is string pending ? JsonNode.Parse(pending) as JsonObject : null; }
        catch (JsonException) { earlier = null; }
        var records = new JsonObject();
        foreach (var id in ids.Where(id => id > 0))
        {
            var owner = Canonical(c, id);
            var held = c.Query(HeldRecords, P(owner));
            if (held.Count == 0)
            {
                if (earlier?["records"]?[id.ToString(CultureInfo.InvariantCulture)] is JsonArray saved) records[id.ToString(CultureInfo.InvariantCulture)] = saved.DeepClone();
                continue;
            }
            records[id.ToString(CultureInfo.InvariantCulture)] = new JsonArray(held.Select(row => (JsonNode)new JsonArray(row.Text("source_id"), row.Integer("source_manga_id"))).ToArray());
        }
        var aliases = new JsonArray(c.Query("SELECT entry_id,title,normalized,language,source_id,source_manga_id FROM titles WHERE title_type='manual' ORDER BY id").Select(row => (JsonNode)new JsonObject
        {
            ["entry_id"] = row.Integer("entry_id"), ["title"] = row.Text("title"), ["normalized"] = row.Text("normalized"), ["language"] = row.Text("language"),
            ["source_id"] = row.Text("source_id"), ["source_manga_id"] = row.Integer("source_manga_id"),
        }).ToArray());
        var known = aliases.Select(alias => alias!.ToJsonString()).ToHashSet(StringComparer.Ordinal);
        foreach (var alias in (earlier?["aliases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            if (known.Add(alias.ToJsonString())) aliases.Add(alias.DeepClone());
        var carry = new JsonObject { ["records"] = records, ["aliases"] = aliases };
        c.Execute("INSERT INTO settings(key,value) VALUES($p0,$p1) ON CONFLICT(key) DO UPDATE SET value=excluded.value", P(CarrySetting, carry.ToJsonString()));
    }

    /// <summary>
    /// Monitoring follows its work; when two old works land on one entry it stays on if either was monitored (never turned
    /// off by row order). The observation is marked for a fresh check, as after a merge.
    /// </summary>
    private static void MoveTracking(DatabaseSession c, long old, long target)
    {
        const string Recheck = "json_set(CASE WHEN json_valid(observation_json) THEN observation_json ELSE '{}' END,'$.download_state','unknown','$.coverage_state','verification')";
        if (c.Scalar("SELECT 1 FROM library_tracking WHERE entry_id=$p0", P(old)) is null) return;
        if (c.Scalar("SELECT 1 FROM library_tracking WHERE entry_id=$p0", P(target)) is null)
            c.Execute("UPDATE library_tracking SET entry_id=$p0,revision=revision+1,observation_json=" + Recheck + " WHERE entry_id=$p1", P(target, old));
        else
        {
            c.Execute("UPDATE library_tracking SET monitored=MAX(monitored,(SELECT monitored FROM library_tracking WHERE entry_id=$p1)),revision=revision+1,observation_json=" + Recheck + " WHERE entry_id=$p0", P(target, old));
            c.Execute("DELETE FROM library_tracking WHERE entry_id=$p0", P(old));
        }
    }

    /// <summary>
    /// After a normal reset's restore: re-keys the kept id-based manual decisions to the entries that now hold their
    /// records (aliasing the old id to it, like the manual-match restore). A decision whose work is not back yet waits
    /// (its row and the carry stay; the next pass tries again); one whose work held no record and did not come back is
    /// dropped. Answers kept/dropped/waiting counts per kind; a no-op without a carry.
    /// </summary>
    /// <summary>0.6.0: one sentence for a job result about decisions that wait because their work came back split ("" when none).</summary>
    public static string WaitingSplitText(JsonObject rekey)
    {
        ArgumentNullException.ThrowIfNull(rekey);
        if (rekey["waiting_split"] is not JsonArray { Count: > 0 } split) return "";
        var groups = split.OfType<JsonObject>().Take(5).Select(item => string.Join(" / ", (item["works"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(work => Text(work["title"]))));
        return "kept decisions of " + split.Count.ToString(CultureInfo.InvariantCulture) + " work(s) wait because the work came back as several works ("
            + string.Join("; ", groups) + (split.Count > 5 ? "; …" : "") + "): merge those works to re-attach them";
    }

    public JsonObject RekeyKeptDecisions()
    {
        var result = Write(c =>
        {
            if (c.Scalar("SELECT value FROM settings WHERE key=$p0", P(CarrySetting)) is not string raw) return new JsonObject { ["pending"] = false };
            JsonObject carry;
            try { carry = JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { carry = new JsonObject(); }
            var records = carry["records"] as JsonObject ?? new JsonObject();
            var stamp = Stamp();
            var resolved = new Dictionary<long, long?>();
            // 0.6.0: old entry ids whose records are known but attached nowhere (or to several works) yet.
            var waiting = new SortedSet<long>(); var changed = carry["passes"] is null;
            // 0.6.0: of those, the ones whose records came back split over several works. No owner is picked for them (hard
            // rule 1: that would move a saved decision by guess); they are listed in the result so the owner can merge the works.
            var split = new SortedDictionary<long, long[]>();
            long? Resolve(long id)
            {
                if (id <= 0) return null;
                if (resolved.TryGetValue(id, out var known)) return known;
                long? answer = null;
                var canonical = Canonical(c, id);
                if (EntryExists(c, canonical)) answer = canonical;
                else if (records[id.ToString(CultureInfo.InvariantCulture)] is JsonArray held)
                {
                    var owners = held.OfType<JsonArray>().Where(pair => pair.Count == 2)
                        .Select(pair => Owner(c, pair[0]?.GetValue<string>() ?? "", pair[1]?.GetValue<long>() ?? 0)).OfType<long>().Distinct().ToArray();
                    if (owners.Length == 1)
                    {
                        answer = owners[0];
                        if (canonical == id && c.Scalar("SELECT 1 FROM entry_aliases WHERE old_entry_id=$p0", P(id)) is null)
                            c.Execute("INSERT INTO entry_aliases(old_entry_id,canonical_entry_id,reason,merged_at) VALUES($p0,$p1,'reset-rekey',$p2)", P(id, answer.Value, stamp));
                        changed = true;
                    }
                    else if (held.Count > 0) { waiting.Add(id); if (owners.Length > 1) split[id] = owners; }
                }
                resolved[id] = answer;
                return answer;
            }
            // True when the work of an unresolved id can still come back (the decision is kept as it is); false: it is dropped.
            bool Waits(long id) { var wait = waiting.Contains(id); if (!wait) changed = true; return wait; }
            int waitingDecisions = 0;
            int reviewsKept = 0, reviewsDropped = 0, separateKept = 0, separateDropped = 0, overridesKept = 0, overridesDropped = 0, scopesKept = 0, scopesDropped = 0, aliasesKept = 0, aliasesDropped = 0;
            foreach (var row in c.Query("SELECT left_entry_id,right_entry_id,reviewed_at FROM duplicate_reviews WHERE decision='not_duplicate'"))
            {
                var (oldLeft, oldRight) = (row.Integer("left_entry_id"), row.Integer("right_entry_id"));
                var (left, right) = (Resolve(oldLeft), Resolve(oldRight));
                if ((left is null || right is null) && (left is not null || waiting.Contains(oldLeft)) && (right is not null || waiting.Contains(oldRight))) { waitingDecisions++; continue; }
                if (left is null || right is null || left == right) { c.Execute("DELETE FROM duplicate_reviews WHERE left_entry_id=$p0 AND right_entry_id=$p1", P(oldLeft, oldRight)); reviewsDropped++; changed = true; continue; }
                var (low, high) = Pair(left.Value, right.Value);
                if (low != oldLeft || high != oldRight)
                {
                    c.Execute("DELETE FROM duplicate_reviews WHERE left_entry_id=$p0 AND right_entry_id=$p1", P(oldLeft, oldRight));
                    c.Execute("INSERT INTO duplicate_reviews(left_entry_id,right_entry_id,decision,reviewed_at) VALUES($p0,$p1,'not_duplicate',$p2) ON CONFLICT(left_entry_id,right_entry_id) DO UPDATE SET decision='not_duplicate'", P(low, high, row.Text("reviewed_at")));
                }
                reviewsKept++;
            }
            foreach (var row in c.Query("SELECT * FROM manual_separate_records"))
            {
                var oldTarget = row.Integer("target_entry_id"); var source = row.Text("source_id"); var manga = row.Integer("source_manga_id");
                var target = Resolve(oldTarget);
                if (target is null && Waits(oldTarget)) { waitingDecisions++; continue; }
                if (target is null) { c.Execute("DELETE FROM manual_separate_records WHERE target_entry_id=$p0 AND source_id=$p1 AND source_manga_id=$p2", P(oldTarget, source, manga)); separateDropped++; continue; }
                var hint = row["separate_entry_id_hint"] is null ? null : Resolve(row.Integer("separate_entry_id_hint"));
                c.Execute("DELETE FROM manual_separate_records WHERE target_entry_id=$p0 AND source_id=$p1 AND source_manga_id=$p2", P(oldTarget, source, manga));
                c.Execute("""
                    INSERT INTO manual_separate_records(target_entry_id,source_id,source_manga_id,separate_entry_id_hint,source_title,created_at,updated_at) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6)
                    ON CONFLICT(target_entry_id,source_id,source_manga_id) DO NOTHING
                    """, P(target.Value, source, manga, hint, row.Text("source_title"), row.Text("created_at"), stamp));
                separateKept++;
            }
            foreach (var row in c.Query("SELECT entry_id,title,updated_at FROM preferred_title_overrides"))
            {
                var old = row.Integer("entry_id"); var entry = Resolve(old);
                if (entry is null && Waits(old)) { waitingDecisions++; continue; }
                if (entry is null) { c.Execute("DELETE FROM preferred_title_overrides WHERE entry_id=$p0", P(old)); overridesDropped++; continue; }
                if (entry.Value != old)
                {
                    c.Execute("DELETE FROM preferred_title_overrides WHERE entry_id=$p0", P(old));
                    if (c.Scalar("SELECT 1 FROM preferred_title_overrides WHERE entry_id=$p0", P(entry.Value)) is not null) { overridesDropped++; continue; }
                    c.Execute("INSERT INTO preferred_title_overrides(entry_id,title,updated_at) VALUES($p0,$p1,$p2)", P(entry.Value, row.Text("title"), row.Text("updated_at")));
                }
                c.Execute("UPDATE entries SET preferred_title=$p0,manual_preferred_title=1,updated_at=$p1 WHERE id=$p2 AND manual_preferred_title=0", P(row.Text("title"), stamp, entry.Value));
                overridesKept++;
            }
            foreach (var row in c.Query("SELECT * FROM manual_title_scopes"))
            {
                var old = row.Integer("entry_id"); var source = row.Text("source_id"); var manga = row.Integer("source_manga_id");
                var entry = Owner(c, source, manga) ?? Resolve(old);
                if (entry is null && Waits(old)) { waitingDecisions++; continue; }
                c.Execute("DELETE FROM manual_title_scopes WHERE entry_id=$p0 AND source_id=$p1 AND source_manga_id=$p2", P(old, source, manga));
                if (entry is null) { scopesDropped++; continue; }
                c.Execute("INSERT OR IGNORE INTO manual_title_scopes(entry_id,source_id,source_manga_id,title,captured_at) VALUES($p0,$p1,$p2,$p3,$p4)", P(entry.Value, source, manga, row.Text("title"), row.Text("captured_at")));
                scopesKept++;
            }
            var aliasesWaiting = new JsonArray();
            foreach (var alias in (carry["aliases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var entry = Resolve(Integer(alias["entry_id"]));
                if (entry is null && Waits(Integer(alias["entry_id"]))) { aliasesWaiting.Add(alias.DeepClone()); waitingDecisions++; continue; }
                if (entry is null) { aliasesDropped++; continue; }
                c.Execute("INSERT OR IGNORE INTO titles(entry_id,title,normalized,language,title_type,source_id,source_manga_id) VALUES($p0,$p1,$p2,$p3,'manual',$p4,$p5)",
                    P(entry.Value, Text(alias["title"]), Text(alias["normalized"]), Text(alias["language"]), Text(alias["source_id"]), Integer(alias["source_manga_id"])));
                aliasesKept++;
            }
            // 0.5.2: library membership (library_series) and monitoring (library_tracking) follow their work; a work that is
            // not back loses both (its downloaded files stay on disk). A target that already has a row keeps it (membership is OR-ed).
            int libraryKept = 0, libraryDropped = 0;
            foreach (var row in c.Query("SELECT entry_id,in_library FROM library_series ORDER BY entry_id"))
            {
                var old = row.Integer("entry_id"); var entry = Resolve(old);
                if (entry is null && Waits(old)) { waitingDecisions++; continue; }
                if (entry is null)
                {
                    c.Execute("DELETE FROM library_series WHERE entry_id=$p0", P(old));
                    c.Execute("DELETE FROM library_tracking WHERE entry_id=$p0", P(old));
                    libraryDropped++; continue;
                }
                if (entry.Value != old)
                {
                    // Membership, queued and downloaded chapters and their history move like in a merge.
                    Structure.CataloguePreferenceLineage.ReparentLibrary(c, entry.Value, old, stamp);
                    MoveTracking(c, old, entry.Value);
                }
                libraryKept++;
            }
            foreach (var old in c.Query("SELECT entry_id FROM library_tracking WHERE entry_id NOT IN (SELECT entry_id FROM library_series)").Select(row => row.Integer("entry_id")).ToList())
            {
                // Monitoring rows of works outside the library follow their work the same way.
                if (EntryExists(c, old)) continue;
                var entry = Resolve(old);
                if (entry is null && Waits(old)) continue;
                if (entry is null) c.Execute("DELETE FROM library_tracking WHERE entry_id=$p0", P(old));
                else MoveTracking(c, old, entry.Value);
            }
            // The carry stays while a work is still waiting, reduced to what the next pass needs.
            if (waiting.Count == 0) c.Execute("DELETE FROM settings WHERE key=$p0", P(CarrySetting));
            else
            {
                var left = new JsonObject();
                foreach (var id in waiting.Select(id => id.ToString(CultureInfo.InvariantCulture))) left[id] = records[id]!.DeepClone();
                c.Execute("UPDATE settings SET value=$p0 WHERE key=$p1", P(new JsonObject { ["records"] = left, ["aliases"] = aliasesWaiting, ["passes"] = Integer(carry["passes"]) + 1 }.ToJsonString(), CarrySetting));
            }
            var summary = new JsonObject
            {
                ["pending"] = waiting.Count > 0, ["waiting_works"] = waiting.Count, ["waiting_decisions"] = waitingDecisions,
                ["different_works_reviews"] = new JsonObject { ["kept"] = reviewsKept, ["dropped"] = reviewsDropped },
                ["separate_rules"] = new JsonObject { ["kept"] = separateKept, ["dropped"] = separateDropped },
                ["manual_titles"] = new JsonObject { ["kept"] = overridesKept, ["dropped"] = overridesDropped },
                ["title_scopes"] = new JsonObject { ["kept"] = scopesKept, ["dropped"] = scopesDropped },
                ["manual_aliases"] = new JsonObject { ["kept"] = aliasesKept, ["dropped"] = aliasesDropped },
                ["library_works"] = new JsonObject { ["kept"] = libraryKept, ["dropped"] = libraryDropped },
                ["waiting_split_works"] = split.Count,
                ["waiting_split"] = new JsonArray(split.Select(pair => (JsonNode)new JsonObject
                {
                    ["old_entry_id"] = pair.Key,
                    ["works"] = new JsonArray(pair.Value.Order().Select(owner => (JsonNode)new JsonObject
                        { ["entry_id"] = owner, ["title"] = c.Scalar("SELECT preferred_title FROM entries WHERE id=$p0", P(owner)) as string ?? "" }).ToArray()),
                }).ToArray()),
                ["note"] = "Waiting decisions stay saved and are re-attached when their work's source records are matched again. "
                    + "Works under waiting_split came back as several works: their decisions wait until you merge those works (or decide otherwise); nothing is chosen for you. "
                    + "Dropped decisions named works without any source record that were not restored as subscriptions, or were replaced by the decision already on the rebuilt work.",
            };
            // Later passes are logged only when they changed something.
            if (changed) Log("reset.database.rekey", DecisionActor.Automatic, resolved.Values.OfType<long>(), [], "Kept manual decisions re-attached after a database reset", after: (JsonObject)summary.DeepClone());
            return summary;
        });
        // Not without a carry: this also runs at every start and after the rebuild jobs.
        if (result.ContainsKey("library_works")) _hooks.ResetCaches?.Invoke();
        return result;
    }
}
