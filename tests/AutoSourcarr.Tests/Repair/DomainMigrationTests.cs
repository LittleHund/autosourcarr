using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Repair.Migration;

namespace AutoSourcarr.Tests.Repair;

/// <summary>Phase 6e domain migration: constant-pool rewrite, JAR structure check, refusal and repair rollback.</summary>
public static class DomainMigrationTests
{
    private const string OldUrl = "https://old.example/api";

    /// <summary>A hand-written class file. Offsets of the Utf8 entry holding the URL are returned for byte comparisons.</summary>
    private sealed class ClassBuilder
    {
        private readonly MemoryStream _pool = new();
        private int _next = 1;
        public int UrlEntryStart { get; private set; }
        public int UrlEntryEnd { get; private set; }

        private void U1(int value) => _pool.WriteByte((byte)value);
        private void U2(int value) { _pool.WriteByte((byte)(value >> 8)); _pool.WriteByte((byte)value); }
        public int Utf8(byte[] raw) { U1(1); U2(raw.Length); _pool.Write(raw); return _next++; }
        public int Utf8(string ascii) => Utf8(Encoding.ASCII.GetBytes(ascii));
        public int Url(string ascii)
        {
            UrlEntryStart = 10 + (int)_pool.Length;
            var index = Utf8(ascii);
            UrlEntryEnd = 10 + (int)_pool.Length;
            return index;
        }
        public int Ref(int tag, int index) { U1(tag); U2(index); return _next++; }
        public int Pair(int tag, int first, int second) { U1(tag); U2(first); U2(second); return _next++; }
        public int Four(int tag, uint value) { U1(tag); U2((int)(value >> 16)); U2((int)(value & 0xFFFF)); return _next++; }
        public int Eight(int tag, ulong value)
        {
            U1(tag); for (var shift = 56; shift >= 0; shift -= 8) U1((int)(value >> shift) & 0xFF);
            var index = _next; _next += 2; return index; // long and double take two slots
        }
        public int Handle(int kind, int reference) { U1(15); U1(kind); U2(reference); return _next++; }

        public byte[] Build(int thisClass, int superClass)
        {
            using var output = new MemoryStream();
            output.Write([0xCA, 0xFE, 0xBA, 0xBE, 0x00, 0x00, 0x00, 0x34]); // magic, minor 0, major 52
            output.WriteByte((byte)(_next >> 8)); output.WriteByte((byte)_next);
            _pool.Position = 0; _pool.CopyTo(output);
            // access_flags, this_class, super_class, interfaces, fields, methods, attributes
            output.Write([0x00, 0x21, (byte)(thisClass >> 8), (byte)thisClass, (byte)(superClass >> 8), (byte)superClass, 0, 0, 0, 0, 0, 0, 0, 0]);
            output.Write(Encoding.ASCII.GetBytes("TAIL")); // trailing bytes must survive unchanged
            return output.ToArray();
        }
    }

    /// <summary>Class name, super java/lang/Object, the URL, a Long (double slot), a Double, a MethodHandle and the other tags.</summary>
    private static (byte[] Bytes, ClassBuilder Builder) SampleClass(string name = "eu/kanade/tachiyomi/extension/en/example/Example", string url = OldUrl)
    {
        var b = new ClassBuilder();
        var nameUtf8 = b.Utf8(name);
        var thisClass = b.Ref(7, nameUtf8);
        var objectUtf8 = b.Utf8("java/lang/Object");
        var superClass = b.Ref(7, objectUtf8);
        var urlUtf8 = b.Url(url);
        b.Ref(8, urlUtf8);                                // String
        b.Eight(5, 0x0102030405060708UL);                 // Long
        b.Eight(6, 0x400921FB54442D18UL);                 // Double (pi)
        b.Four(3, 42);                                    // Integer
        b.Four(4, 0x3F800000);                            // Float 1.0
        var init = b.Utf8("<init>");
        var descriptor = b.Utf8("()V");
        var nameAndType = b.Pair(12, init, descriptor);
        var method = b.Pair(10, superClass, nameAndType); // Methodref
        b.Pair(9, superClass, nameAndType);               // Fieldref (shape only)
        b.Pair(11, superClass, nameAndType);              // InterfaceMethodref (shape only)
        b.Handle(7, method);                              // MethodHandle REF_invokeSpecial
        b.Ref(16, descriptor);                            // MethodType
        b.Pair(17, 0, nameAndType);                       // Dynamic
        b.Pair(18, 0, nameAndType);                       // InvokeDynamic
        b.Ref(19, nameUtf8);                              // Module (shape only)
        b.Ref(20, nameUtf8);                              // Package (shape only)
        b.Utf8([0x63, 0x61, 0x66, 0xC3, 0xA9, 0xC0, 0x80]); // "café\0" in modified UTF-8
        b.Utf8("https://bold.example/ and old.example.org stay");
        return (b.Build(thisClass, superClass), b);
    }

    private static byte[] Zip(params (string Name, byte[] Contents)[] entries)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, contents) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using var stream = entry.Open(); stream.Write(contents);
            }
        return output.ToArray();
    }

    private static Dictionary<string, byte[]> Entries(byte[] jar)
    {
        using var archive = new ZipArchive(new MemoryStream(jar), ZipArchiveMode.Read);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open(); using var copy = new MemoryStream(); stream.CopyTo(copy); result[entry.FullName] = copy.ToArray();
        }
        return result;
    }

    private static byte[] SampleJar(string url = OldUrl) => Zip(
        ("META-INF/MANIFEST.MF", Encoding.ASCII.GetBytes("Manifest-Version: 1.0\r\n\r\n")),
        ("eu/kanade/tachiyomi/extension/en/example/Example.class", SampleClass(url: url).Bytes),
        ("eu/kanade/tachiyomi/extension/en/example/Other.class", SampleClass("eu/kanade/tachiyomi/extension/en/example/Other", "https://cdn.unrelated.example/x").Bytes),
        ("eu/kanade/tachiyomi/extension/en/example/Broken.class", [0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 52, 0, 9, 99, 1, 2]),
        ("assets/i18n/messages_en.properties", Encoding.UTF8.GetBytes("site=https://old.example\n")));

    public static void Register(TestSuite suite)
    {
        suite.Add("domain migration: Utf8 constant replaced with a new length; long/double slots, MethodHandle and all other tags parsed; other bytes identical", () =>
        {
            var (original, builder) = SampleClass();
            var before = ClassFileStrings.Parse(original);
            Check.Equal("eu/kanade/tachiyomi/extension/en/example/Example", before.ThisClass);
            Check.True(before.Utf8.Contains("café\0"), "modified UTF-8 (two-byte NUL) decoded");
            Check.Equal(27, before.PoolCount);
            Check.Equal(7, before.Utf8.Count);

            var result = ClassFileStrings.Rewrite(original, text => DomainMigration.ReplaceHost(text, "old.example", "new-site.example"));
            Check.True(result.Parsed, result.Error ?? "");
            Check.Equal(1, result.Replacements);
            Check.Equal(OldUrl, result.Changes[0].Before);
            Check.Equal("https://new-site.example/api", result.Changes[0].After);

            // Recount: parsing the rewritten class finds the same pool, the new string once and the old one nowhere.
            var after = ClassFileStrings.Parse(result.Bytes);
            Check.Equal(before.PoolCount, after.PoolCount);
            Check.Equal(before.Utf8.Count, after.Utf8.Count);
            Check.Equal(before.ThisClass, after.ThisClass);
            Check.Equal(1, after.Utf8.Count(text => text == "https://new-site.example/api"));
            Check.True(!after.Utf8.Any(text => text.Contains("://old.example", StringComparison.Ordinal)), "old URL gone");
            Check.True(after.Utf8.Contains("https://bold.example/ and old.example.org stay"), "look-alike hosts untouched");
            Check.Equal(0, ClassFileStrings.Rewrite(result.Bytes, text => DomainMigration.ReplaceHost(text, "old.example", "new-site.example")).Replacements);

            // Length prefix rewritten; everything before and after the entry byte-identical.
            var delta = "new-site.example".Length - "old.example".Length;
            Check.Equal(original.Length + delta, result.Bytes.Length);
            Check.True(original.AsSpan(0, builder.UrlEntryStart + 1).SequenceEqual(result.Bytes.AsSpan(0, builder.UrlEntryStart + 1)), "prefix identical");
            var length = (result.Bytes[builder.UrlEntryStart + 1] << 8) | result.Bytes[builder.UrlEntryStart + 2];
            Check.Equal("https://new-site.example/api".Length, length);
            Check.True(original.AsSpan(builder.UrlEntryEnd).SequenceEqual(result.Bytes.AsSpan(builder.UrlEntryEnd + delta)), "suffix identical");
            Check.True(result.Bytes.AsSpan(result.Bytes.Length - 4).SequenceEqual("TAIL"u8), "class body kept");

            // A class whose pool does not parse is reported and returned unchanged.
            var broken = original[..40];
            var refused = ClassFileStrings.Rewrite(broken, text => text + "x");
            Check.True(!refused.Parsed && ReferenceEquals(broken, refused.Bytes) && refused.Replacements == 0, "truncated class left untouched");
            var badTag = (byte[])original.Clone(); badTag[10] = 2; // tag 2 does not exist
            Check.True(!ClassFileStrings.Rewrite(badTag, text => text).Parsed, "unknown tag refused");
            Check.True(Check.Throws<InvalidDataException>(() => ClassFileStrings.Parse(badTag)).Message.Contains("tag", StringComparison.Ordinal));

            // Modified UTF-8 round trip of NUL and a supplementary character (two surrogates, three bytes each).
            var sample = "a\0\U0001F600";
            var encoded = ClassFileStrings.EncodeModifiedUtf8(sample);
            Check.Equal(1 + 2 + 6, encoded.Length);
            Check.Equal(sample, ClassFileStrings.DecodeModifiedUtf8(encoded));
        });

        suite.Add("domain migration: host replacement keeps whole host names only and can upgrade http to https", () =>
        {
            Check.Equal("https://new.example/api", DomainMigration.ReplaceHost("https://old.example/api", "old.example", "new.example"));
            Check.Equal("https://cdn.new.example/i.png", DomainMigration.ReplaceHost("https://cdn.old.example/i.png", "old.example", "new.example"));
            Check.Equal("new.example", DomainMigration.ReplaceHost("OLD.EXAMPLE", "old.example", "new.example"));
            Check.Equal("https://bold.example", DomainMigration.ReplaceHost("https://bold.example", "old.example", "new.example"));
            Check.Equal("https://old.example.org/", DomainMigration.ReplaceHost("https://old.example.org/", "old.example", "new.example"));
            Check.Equal("https://old.example-cdn.com", DomainMigration.ReplaceHost("https://old.example-cdn.com", "old.example", "new.example"));
            Check.Equal("https://new.example:443/x", DomainMigration.ReplaceHost("https://old.example:443/x", "old.example", "new.example"));
            Check.Equal("https://new.example/", DomainMigration.ReplaceHost("http://old.example/", "old.example", "new.example", "https"));
            Check.Equal("http://new.example/", DomainMigration.ReplaceHost("http://old.example/", "old.example", "new.example"));
            Check.Equal("new.example", DomainMigration.NormalizeHost("https://New.Example/path"));
            Check.Throws<DomainMigrationException>(() => DomainMigration.NormalizeHost("not a host"));
            Check.True(DomainMigration.SameSite("www.old.example", "old.example") && !DomainMigration.SameSite("new.example", "old.example"));
        });

        suite.Add("domain migration: JAR round trip passes the structure check; manifest, assets and other classes unchanged", () =>
        {
            var jar = SampleJar();
            var result = DomainMigration.Migrate(jar, "https://old.example", "https://new-site.example");
            Check.Equal(1, result.Replacements);
            var report = result.Report;
            Check.Equal("old.example", report["old_host"]!.GetValue<string>());
            Check.Equal("new-site.example", report["new_host"]!.GetValue<string>());
            Check.Equal(1, report["classes_changed"]!.GetValue<int>());
            Check.Equal(1, report["unparsed_classes"]!.AsArray().Count);
            Check.True(report["structure"]!["ok"]!.GetValue<bool>(), "structure ok");
            Check.Equal(5, report["structure"]!["entries"]!.GetValue<int>());
            Check.Equal(2, report["structure"]!["classes_parsed"]!.GetValue<int>());

            var before = Entries(jar); var after = Entries(result.Jar);
            Check.Equal(before.Count, after.Count);
            foreach (var name in new[] { "META-INF/MANIFEST.MF", "assets/i18n/messages_en.properties",
                         "eu/kanade/tachiyomi/extension/en/example/Other.class", "eu/kanade/tachiyomi/extension/en/example/Broken.class" })
                Check.True(before[name].AsSpan().SequenceEqual(after[name]), name + " unchanged");
            var changed = ClassFileStrings.Parse(after["eu/kanade/tachiyomi/extension/en/example/Example.class"]);
            Check.True(changed.Utf8.Contains("https://new-site.example/api"), "class rewritten");

            // The check runs again on its own and catches a changed non-class entry or a class that no longer parses.
            Check.True(DomainMigration.CheckStructure(jar, result.Jar)["ok"]!.GetValue<bool>());
            var tampered = Zip(after.Select(pair => (pair.Key, pair.Key.StartsWith("assets/", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes("changed") : pair.Value)).ToArray());
            Check.Equal("structure_check", Check.Throws<DomainMigrationException>(() => DomainMigration.CheckStructure(jar, tampered)).Code);
            var unparsable = Zip(after.Select(pair => (pair.Key, pair.Key.EndsWith("Example.class", StringComparison.Ordinal) ? pair.Value[..30] : pair.Value)).ToArray());
            Check.Equal("structure_check", Check.Throws<DomainMigrationException>(() => DomainMigration.CheckStructure(jar, unparsable)).Code);
            var shorter = Zip(after.Where(pair => !pair.Key.StartsWith("assets/", StringComparison.Ordinal)).Select(pair => (pair.Key, pair.Value)).ToArray());
            Check.Equal("structure_check", Check.Throws<DomainMigrationException>(() => DomainMigration.CheckStructure(jar, shorter)).Code);
        });

        suite.Add("domain migration: refused when nothing refers to the old host, for an APK and for the same host", () =>
        {
            var jar = SampleJar("https://elsewhere.example/api");
            Check.Equal("nothing_replaced", Check.Throws<DomainMigrationException>(() => DomainMigration.Migrate(jar, "old.example", "new.example")).Code);
            var apk = Zip(("AndroidManifest.xml", new byte[64]), ("classes.dex", new byte[64]));
            Check.True(DomainMigration.IsApk(apk), "APK recognised");
            Check.Equal("apk_input", Check.Throws<DomainMigrationException>(() => DomainMigration.Migrate(apk, "old.example", "new.example")).Code);
            Check.Equal("same_host", Check.Throws<DomainMigrationException>(() => DomainMigration.Migrate(SampleJar(), "old.example", "OLD.example")).Code);
            Check.Equal("invalid_jar", Check.Throws<DomainMigrationException>(() => DomainMigration.Migrate([1, 2, 3], "old.example", "new.example")).Code);
        });

        suite.Add("domain repair: keeps the working jar, installs the rewrite, rolls back when the content check fails, and restores on request", () =>
        {
            using var temp = new Sandbox();
            var original = SampleJar();
            var host = new FakeHost(original);
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1));

            host.ContentWorks = false;
            var failed = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            Check.Equal("rolled_back", failed["state"]!.GetValue<string>());
            Check.Equal("pages", failed["content_check"]!["failed_at"]!.GetValue<string>());
            Check.Equal(2, host.Installs.Count);
            Check.True(host.Installs[1].AsSpan().SequenceEqual(original), "kept jar installed again");
            var sha = DomainMigration.Sha(original);
            Check.True(File.Exists(Path.Combine(repair.LastWorkingDirectory(FakeHost.Package), sha + ".jar")), "last working jar kept");
            Check.True(File.Exists(Path.Combine(repair.LastWorkingDirectory(FakeHost.Package), sha + ".json")), "kept record written");
            Check.Equal("rolled_back", repair.LastReport(FakeHost.Package)!["state"]!.GetValue<string>());

            host.ContentWorks = true;
            var repaired = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "https://new-site.example")).GetAwaiter().GetResult();
            Check.Equal("repaired", repaired["state"]!.GetValue<string>());
            Check.Equal(3, host.Installs.Count);
            Check.Equal(DomainMigration.Sha(host.Installs[2]), repaired["installed_sha256"]!.GetValue<string>());
            Check.True(repaired["content_check"]!["ok"]!.GetValue<bool>(), "content check passed");

            var restored = repair.RollbackAsync(FakeHost.Package).GetAwaiter().GetResult();
            Check.Equal("rolled_back", restored["state"]!.GetValue<string>());
            Check.True(host.Installs[^1].AsSpan().SequenceEqual(original), "rollback installs the last kept working jar");

            // Nothing to replace: refused before anything is installed.
            var before = host.Installs.Count;
            host.Jar = SampleJar("https://elsewhere.example/api");
            var refused = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            Check.Equal("refused", refused["state"]!.GetValue<string>());
            Check.Equal(before, host.Installs.Count);
            Check.Throws<DomainRepairException>(() => repair.RunAsync("../escape").GetAwaiter().GetResult());
        });

        suite.Add("domain repair: a local deferral in the content check is not checked, not failed; a health check never keeps the repaired jar; a damaged kept jar refuses rollback (hard rules 3, 5)", () =>
        {
            using var temp = new Sandbox();
            var original = SampleJar();
            var host = new FakeHost(original) { ContentWorks = true };
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1));
            foreach (var deferral in new Exception[] { new AutoSourcarr.Core.Sources.SourceWorkDeferredException("capacity"), new AutoSourcarr.Core.Concurrency.WorkDeferredException(), new TimeoutException("local") })
            {
                host.Jar = original;
                host.DuringCheck = _ => throw deferral;
                var deferred = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
                Check.Equal("rolled_back", deferred["state"]!.GetValue<string>());
                Check.Equal(true, deferred["content_check_deferred"]!.GetValue<bool>());
                Check.True(deferred["content_check"]!["deferred"]!.GetValue<bool>(), deferral.GetType().Name);
                Check.True(deferred["message"]!.GetValue<string>().Contains("says nothing about the repaired code", StringComparison.Ordinal), deferred["message"]!.GetValue<string>());
                Check.True(host.Jar.AsSpan().SequenceEqual(original), "the unchecked jar never stays installed");
            }
            host.DuringCheck = null;
            var repaired = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            Check.Equal("repaired", repaired["state"]!.GetValue<string>());
            // The next health check passes on the repaired jar: it is not kept as "last working" (Revert must restore the original).
            Check.True(repair.KeepLastWorkingAsync(FakeHost.Package).GetAwaiter().GetResult() is null, "the repaired jar is not kept");
            var restored = repair.RollbackAsync(FakeHost.Package).GetAwaiter().GetResult();
            Check.Equal("rolled_back", restored["state"]!.GetValue<string>());
            Check.True(host.Jar.AsSpan().SequenceEqual(original), "Revert installs the pre-repair bytes");
            // A damaged newest kept copy refuses; it never silently falls back to an older version.
            var kept = Path.Combine(repair.LastWorkingDirectory(FakeHost.Package), DomainMigration.Sha(original) + ".jar");
            var bytes = File.ReadAllBytes(kept); bytes[^1] ^= 0xff; File.WriteAllBytes(kept, bytes);
            var before = host.Installs.Count;
            Check.Throws<DomainRepairException>(() => repair.RollbackAsync(FakeHost.Package).GetAwaiter().GetResult());
            Check.Equal(before, host.Installs.Count);
        });

        suite.Add("domain repair: an observed cross-site redirect gives the new host; a same-site redirect is refused", () =>
        {
            using var temp = new Sandbox();
            var host = new FakeHost(SampleJar()) { ContentWorks = true };
            var final = "https://new-site.example/";
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1),
                (url, _) => Task.FromResult(new JsonObject { ["requested_url"] = url, ["final_url"] = final, ["state"] = "working",
                    ["redirects"] = new JsonArray((JsonNode?)final) }));
            var repaired = repair.RunAsync(FakeHost.Package).GetAwaiter().GetResult();
            Check.Equal("repaired", repaired["state"]!.GetValue<string>());
            Check.Equal("observed-redirect", repaired["address_basis"]!.GetValue<string>());
            Check.Equal("new-site.example", repaired["new_host"]!.GetValue<string>());

            final = "https://www.old.example/";
            host.Jar = SampleJar();
            var refused = repair.RunAsync(FakeHost.Package).GetAwaiter().GetResult();
            Check.Equal("refused", refused["state"]!.GetValue<string>());
        });

        suite.Add("domain repair: an automatic run follows a redirect only to a site of the same name; another name is a proposal and installs nothing", () =>
        {
            using var temp = new Sandbox();
            var original = SampleJar();
            var host = new FakeHost(original) { ContentWorks = true };
            var final = "https://lookalike-manga.example/";
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1),
                (url, _) => Task.FromResult(new JsonObject { ["requested_url"] = url, ["final_url"] = final, ["state"] = "working",
                    ["redirects"] = new JsonArray((JsonNode?)final) }));
            var unattended = new DomainRepairOptions(RequireSharedNameLabel: true);
            var proposal = repair.RunAsync(FakeHost.Package, unattended).GetAwaiter().GetResult();
            Check.Equal("refused", proposal["state"]!.GetValue<string>());
            Check.Equal("name_label_differs", proposal["reason"]!.GetValue<string>());
            Check.Equal("lookalike-manga.example", proposal["proposed_new_host"]!.GetValue<string>());
            Check.True(proposal["needs_confirmation"]!.GetValue<bool>() && !proposal["shares_name_label"]!.GetValue<bool>(), proposal.ToJsonString());
            Check.True(proposal["new_host"] is null, "no new host is accepted");
            Check.True(proposal["message"]!.GetValue<string>().Contains("Nothing was installed", StringComparison.Ordinal)
                && proposal["message"]!.GetValue<string>().Contains("lookalike-manga.example", StringComparison.Ordinal), proposal["message"]!.GetValue<string>());
            Check.Equal(0, host.Installs.Count);
            Check.True(host.Jar.AsSpan().SequenceEqual(original), "the installed jar is untouched");
            Check.True(!repair.HasPending(FakeHost.Package), "no install was prepared");
            Check.Equal("name_label_differs", repair.LastReport(FakeHost.Package)!["reason"]!.GetValue<string>());

            // The owner confirms by starting the repair with that address.
            var confirmed = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "lookalike-manga.example")).GetAwaiter().GetResult();
            Check.Equal("repaired", confirmed["state"]!.GetValue<string>());
            Check.Equal("explicit", confirmed["address_basis"]!.GetValue<string>());

            // The same name under another ending is followed unattended.
            host.Jar = original; var installs = host.Installs.Count;
            final = "https://www.old.net/";
            var followed = repair.RunAsync(FakeHost.Package, unattended).GetAwaiter().GetResult();
            Check.True(followed["state"]!.GetValue<string>() == "repaired", followed.ToJsonString());
            Check.Equal("www.old.net", followed["new_host"]!.GetValue<string>());
            Check.True(followed["shares_name_label"]!.GetValue<bool>(), "same name label");
            Check.Equal(installs + 1, host.Installs.Count);
        });

        suite.Add("domain repair: every repair and rollback report says what the source host runs under; an accepted unsandboxed repair says the code ran unsandboxed", () =>
        {
            using var temp = new Sandbox();
            var original = SampleJar();
            var host = new FakeHost(original) { ContentWorks = true };
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1));
            // A host that reports nothing: unknown, never "sandboxed".
            var silent = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            Check.Equal("unknown", silent["source_host_sandbox"]!["state"]!.GetValue<string>());
            Check.True(!silent["source_host_sandbox"]!["sandboxed"]!.GetValue<bool>(), "unknown is not sandboxed");
            repair.RollbackAsync(FakeHost.Package).GetAwaiter().GetResult();

            var state = new AutoSourcarr.Core.Sources.Runtime.SourceHostSandboxState("unsandboxed", 0, false, false, null, "sandbox-missing");
            repair.SourceSandbox = () => state;
            var open = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example", AcceptUnsandboxed: true)).GetAwaiter().GetResult();
            Check.True(open["state"]!.GetValue<string>() == "repaired", open.ToJsonString());
            Check.Equal("unsandboxed", open["source_host_sandbox"]!["state"]!.GetValue<string>());
            Check.Equal("sandbox-missing", open["source_host_sandbox"]!["reason"]!.GetValue<string>());
            Check.True(!open["source_host_sandbox"]!["sandboxed"]!.GetValue<bool>(), "not sandboxed");
            Check.True(open["message"]!.GetValue<string>().Contains("without a sandbox (sandbox-missing)", StringComparison.Ordinal), open["message"]!.GetValue<string>());
            Check.Equal("unsandboxed", repair.LastReport(FakeHost.Package)!["source_host_sandbox"]!["state"]!.GetValue<string>());

            state = new("sandboxed", 6, true, false, 568, "");
            var back = repair.RollbackAsync(FakeHost.Package).GetAwaiter().GetResult();
            Check.Equal("rolled_back", back["state"]!.GetValue<string>());
            Check.True(back["source_host_sandbox"]!["sandboxed"]!.GetValue<bool>() && back["source_host_sandbox"]!["landlock_abi"]!.GetValue<int>() == 6, back.ToJsonString());
            // A refusal carries it too, without the note about repaired code (none ran).
            host.Jar = SampleJar("https://elsewhere.example/api");
            var refused = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            Check.Equal("refused", refused["state"]!.GetValue<string>());
            Check.Equal("sandboxed", refused["source_host_sandbox"]!["state"]!.GetValue<string>());
        });

        suite.Add("domain repair: an unsandboxed or unproven source host refuses the repair and installs nothing unless a person accepted it; a sandboxed host is unaffected", () =>
        {
            using var temp = new Sandbox();
            var original = SampleJar();
            var host = new FakeHost(original) { ContentWorks = true };
            var final = "https://www.old.net/";
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1),
                (url, _) => Task.FromResult(new JsonObject { ["requested_url"] = url, ["final_url"] = final, ["state"] = "working",
                    ["redirects"] = new JsonArray((JsonNode?)final) }));
            Check.True(repair.UnsandboxedSourceHost() is null, "no sandbox reporting wired: no gate");
            AutoSourcarr.Core.Sources.Runtime.SourceHostSandboxState? state = new("unsandboxed", 0, false, false, null, "sandbox-missing");
            repair.SourceSandbox = () => state;
            Check.Equal("unsandboxed: sandbox-missing", repair.UnsandboxedSourceHost());

            // Automatic (the watcher's options): refused, the observed address kept as a proposal, nothing installed.
            var unattended = new DomainRepairOptions(RequireSharedNameLabel: true);
            var refused = repair.RunAsync(FakeHost.Package, unattended).GetAwaiter().GetResult();
            Check.Equal("refused", refused["state"]!.GetValue<string>());
            Check.Equal(DomainRepair.NotSandboxedReason, refused["reason"]!.GetValue<string>());
            Check.Equal("www.old.net", refused["proposed_new_host"]!.GetValue<string>());
            Check.True(refused["needs_confirmation"]!.GetValue<bool>() && refused["new_host"] is null, refused.ToJsonString());
            Check.Equal("unsandboxed", refused["source_host_sandbox"]!["state"]!.GetValue<string>());
            Check.True(refused["message"]!.GetValue<string>().Contains("Nothing was installed", StringComparison.Ordinal)
                && refused["message"]!.GetValue<string>().Contains("not sandboxed (unsandboxed: sandbox-missing)", StringComparison.Ordinal)
                && refused["message"]!.GetValue<string>().Contains("confirm running without the sandbox", StringComparison.Ordinal), refused["message"]!.GetValue<string>());
            Check.Equal(0, host.Installs.Count);
            Check.True(host.Jar.AsSpan().SequenceEqual(original), "the installed jar is untouched");
            Check.True(!repair.HasPending(FakeHost.Package), "no install was prepared");
            Check.Equal(DomainRepair.NotSandboxedReason, repair.LastReport(FakeHost.Package)!["reason"]!.GetValue<string>());

            // A person's run without the acknowledgement is refused the same way; no proof yet and no report count as not sandboxed.
            var manual = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            Check.True(manual["state"]!.GetValue<string>() == "refused" && manual["reason"]!.GetValue<string>() == DomainRepair.NotSandboxedReason
                && manual["proposed_new_host"]!.GetValue<string>() == "new-site.example", manual.ToJsonString());
            state = new("unknown", 0, false, false, null, "no-proof");
            Check.Equal(DomainRepair.NotSandboxedReason, repair.RunAsync(FakeHost.Package, unattended).GetAwaiter().GetResult()["reason"]!.GetValue<string>());
            state = null;
            Check.Equal("unknown: not-reported", repair.UnsandboxedSourceHost());
            Check.Equal(DomainRepair.NotSandboxedReason, repair.RunAsync(FakeHost.Package, unattended).GetAwaiter().GetResult()["reason"]!.GetValue<string>());
            Check.Equal(0, host.Installs.Count);

            // With the acknowledgement the repair runs and its report says the code ran unsandboxed.
            state = new("unsandboxed", 0, false, false, null, "sandbox-missing");
            var accepted = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example", AcceptUnsandboxed: true)).GetAwaiter().GetResult();
            Check.True(accepted["state"]!.GetValue<string>() == "repaired", accepted.ToJsonString());
            Check.True(accepted["message"]!.GetValue<string>().Contains("without a sandbox", StringComparison.Ordinal), accepted["message"]!.GetValue<string>());
            Check.Equal(1, host.Installs.Count);

            // Sandboxed: automatic and manual runs are unaffected.
            state = new("sandboxed", 6, true, false, 568, "");
            Check.True(repair.UnsandboxedSourceHost() is null, "sandboxed");
            host.Jar = original;
            var followed = repair.RunAsync(FakeHost.Package, unattended).GetAwaiter().GetResult();
            Check.True(followed["state"]!.GetValue<string>() == "repaired" && followed["new_host"]!.GetValue<string>() == "www.old.net", followed.ToJsonString());
            Check.True(!followed["message"]!.GetValue<string>().Contains("sandbox", StringComparison.OrdinalIgnoreCase), followed["message"]!.GetValue<string>());
        });

        suite.Add("domain repair: SRC-8 a maintained version in a configured repository refuses the repair", () =>
        {
            using var temp = new Sandbox();
            var host = new FakeHost(SampleJar()) { ContentWorks = true };
            var asked = new List<string>();
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1),
                officialReplacement: (package, _) => { asked.Add(package); return Task.FromResult<string?>("version 1.4.9 is listed by https://repo.example/index.min.json"); });
            var refused = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            Check.Equal("refused", refused["state"]!.GetValue<string>());
            Check.Equal("official_replacement", refused["reason"]!.GetValue<string>());
            Check.True(refused["message"]!.GetValue<string>().Contains("repository", StringComparison.Ordinal), "tells the person to use the repository");
            Check.Equal(0, host.Installs.Count);
            Check.Equal(FakeHost.Package, asked.Single());
            Check.Equal("refused", repair.LastReport(FakeHost.Package)!["state"]!.GetValue<string>());

            // No maintained version (or an unreadable inventory): the repair goes ahead.
            var open = new DomainRepair(Path.Combine(temp.Path, "open"), host, new SemaphoreSlim(1, 1),
                officialReplacement: (_, _) => Task.FromException<string?>(new HttpRequestException("engine down")));
            var repaired = open.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            Check.Equal("repaired", repaired["state"]!.GetValue<string>());
            Check.True(repaired["official_replacement_check"] is not null, "an unavailable check is recorded");
        });

        suite.Add("domain repair: the admin lock is free during the content check and a second repair of the package is refused", () =>
        {
            using var temp = new Sandbox();
            var host = new FakeHost(SampleJar()) { ContentWorks = true };
            var admin = new SemaphoreSlim(1, 1);
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, admin);
            int? lockDuringCheck = null; JsonObject? second = null; DomainRepairException? rollback = null; JsonObject? keep = null;
            host.DuringCheck = async _ =>
            {
                host.DuringCheck = null;
                lockDuringCheck = admin.CurrentCount;
                second = await repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "other.example"));
                try { await repair.RollbackAsync(FakeHost.Package); }
                catch (DomainRepairException error) { rollback = error; }
                keep = await repair.KeepLastWorkingAsync(FakeHost.Package);
            };
            var progress = new List<string>();
            var repaired = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example"), progress.Add).GetAwaiter().GetResult();
            Check.Equal("repaired", repaired["state"]!.GetValue<string>());
            Check.Equal(1, lockDuringCheck ?? -1);
            Check.Equal("refused", second!["state"]!.GetValue<string>());
            Check.Equal("busy", second!["reason"]!.GetValue<string>());
            Check.Equal(409, rollback?.Status ?? 0);
            Check.True(keep is null, "an unverified repaired jar is never kept as working");
            Check.Equal(1, host.Installs.Count);
            Check.True(progress.Any(text => text.StartsWith("Content check:", StringComparison.Ordinal)), "the content check reports progress");
            Check.Equal("repaired", repair.LastReport(FakeHost.Package)!["state"]!.GetValue<string>());
            Check.Equal(1, admin.CurrentCount);
        });

        suite.Add("domain repair: a cancel after install restores the kept jar, saves the report and rethrows", () =>
        {
            using var temp = new Sandbox();
            var original = SampleJar();
            var host = new FakeHost(original) { ContentWorks = true };
            var admin = new SemaphoreSlim(1, 1);
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, admin);
            using var cancel = new CancellationTokenSource();
            host.DuringCheck = _ => { cancel.Cancel(); return Task.CompletedTask; };
            Check.Throws<OperationCanceledException>(() => repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example"),
                cancellationToken: cancel.Token).GetAwaiter().GetResult());
            Check.Equal(2, host.Installs.Count);
            Check.True(host.Installs[1].AsSpan().SequenceEqual(original), "kept jar installed again after the cancel");
            var report = repair.LastReport(FakeHost.Package)!;
            Check.Equal("rolled_back", report["state"]!.GetValue<string>());
            Check.Equal("cancelled", report["reason"]!.GetValue<string>());
            Check.Equal(1, admin.CurrentCount);
            Check.True(!repair.IsChanging(FakeHost.Package), "package gate released");

            // A content check that hangs ends at its deadline and rolls back.
            host.Jar = original; host.Installs.Clear();
            host.DuringCheck = token => Task.Delay(Timeout.Infinite, token);
            var slow = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example", ContentDeadline: TimeSpan.FromMilliseconds(200)))
                .GetAwaiter().GetResult();
            Check.Equal("rolled_back", slow["state"]!.GetValue<string>());
            Check.True(slow["content_check"]!["error"]!.GetValue<string>().Contains("did not finish", StringComparison.Ordinal), "deadline reported");
            Check.True(host.Installs[^1].AsSpan().SequenceEqual(original), "kept jar installed again after the deadline");
        });

        suite.Add("domain repair: rollback after a second refused run restores the first run's kept bytes; a rollback that changes nothing says so (hard rule 5)", () =>
        {
            using var temp = new Sandbox();
            var original = SampleJar();
            var host = new FakeHost(original) { ContentWorks = true };
            var final = "https://new-site.example/";
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1),
                (url, _) => Task.FromResult(new JsonObject { ["requested_url"] = url, ["final_url"] = final, ["state"] = "working", ["redirects"] = new JsonArray((JsonNode?)final) }));
            var first = repair.RunAsync(FakeHost.Package).GetAwaiter().GetResult();
            Check.Equal("repaired", first["state"]!.GetValue<string>());
            var keptSha = DomainMigration.Sha(original); var repairedSha = first["installed_sha256"]!.GetValue<string>();
            Check.Equal(keptSha, first["kept"]!["sha256"]!.GetValue<string>());

            // The second run reads the repaired jar and is refused: it must not make that jar the newest kept one, and the
            // first run's report (with its kept jar) stays reachable.
            final = "https://www.old.example/";
            var second = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(OldHost: "old.example")).GetAwaiter().GetResult();
            Check.Equal("refused", second["state"]!.GetValue<string>());
            Check.Equal(keptSha, second["kept"]!["sha256"]!.GetValue<string>());
            Check.True(!File.Exists(Path.Combine(repair.LastWorkingDirectory(FakeHost.Package), repairedSha + ".jar")), "the repaired jar is not stamped as last working");
            Check.Equal("refused", repair.LastReport(FakeHost.Package)!["state"]!.GetValue<string>());
            Check.Equal(repairedSha, repair.InstalledRepair(FakeHost.Package)!["installed_sha256"]!.GetValue<string>());
            Check.True(repair.KeepLastWorkingAsync(FakeHost.Package).GetAwaiter().GetResult() is null, "a health check still does not keep the unconfirmed repaired jar");

            var restored = repair.RollbackAsync(FakeHost.Package).GetAwaiter().GetResult();
            Check.Equal("rolled_back", restored["state"]!.GetValue<string>());
            Check.True(host.Jar.AsSpan().SequenceEqual(original), "rollback installs the first run's kept bytes");
            Check.True(repair.InstalledRepair(FakeHost.Package) is null, "no repair is installed after the rollback");

            // Nothing to undo now: said so, nothing installed, the last report untouched.
            var installs = host.Installs.Count;
            foreach (var again in new[] { repair.RollbackAsync(FakeHost.Package).GetAwaiter().GetResult(), repair.RollbackAsync(FakeHost.Package, keptSha: keptSha).GetAwaiter().GetResult() })
            {
                Check.Equal("unchanged", again["state"]!.GetValue<string>());
                Check.Equal("already_installed", again["reason"]!.GetValue<string>());
            }
            Check.Equal(installs, host.Installs.Count);
            Check.Equal("rolled_back", repair.LastReport(FakeHost.Package)!["state"]!.GetValue<string>());
            // A job's kept jar that is no longer retained refuses; it never falls back to another version.
            Check.Equal("kept_damaged", Check.Throws<DomainRepairException>(() => repair.RollbackAsync(FakeHost.Package, keptSha: new string('a', 64)).GetAwaiter().GetResult()).Code);
        });

        suite.Add("domain repair: a jar the user confirmed as fixed is kept as last working and a bad update rolls back to it (hard rules 5, 6)", () =>
        {
            using var temp = new Sandbox();
            var original = SampleJar();
            var host = new FakeHost(original) { ContentWorks = true };
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1));
            var repaired = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            var repairedSha = repaired["installed_sha256"]!.GetValue<string>(); var repairedJar = host.Jar;
            Check.Equal(409, Check.Throws<DomainRepairException>(() => repair.KeepConfirmedAsync(FakeHost.Package, DomainMigration.Sha(original)).GetAwaiter().GetResult()).Status);
            var kept = repair.KeepConfirmedAsync(FakeHost.Package, repairedSha).GetAwaiter().GetResult();
            Check.Equal("confirmed-fixed", kept["reason"]!.GetValue<string>());
            Check.True(File.ReadAllBytes(Path.Combine(repair.LastWorkingDirectory(FakeHost.Package), repairedSha + ".jar")).AsSpan().SequenceEqual(repairedJar), "the confirmed jar is kept byte for byte");
            // A repository update replaces the jar and does not work: rollback gives the confirmed jar, not the pre-repair one.
            host.Jar = SampleJar("https://broken-update.example/api");
            var restored = repair.RollbackAsync(FakeHost.Package).GetAwaiter().GetResult();
            Check.Equal("rolled_back", restored["state"]!.GetValue<string>());
            Check.True(host.Jar.AsSpan().SequenceEqual(repairedJar), "rollback installs the confirmed jar");
        });

        suite.Add("domain repair: a pending marker at start-up restores the kept jar; the unchecked jar is never kept and Discard sees it (hard rule 5)", () =>
        {
            using var temp = new Sandbox();
            var original = SampleJar();
            var host = new FakeHost(original) { ContentWorks = true };
            var root = Path.Combine(temp.Path, "source-maintenance");
            var pending = Path.Combine(root, "domain-repairs-pending"); var saved = Path.Combine(temp.Path, "saved-marker");
            var repair = new DomainRepair(root, host, new SemaphoreSlim(1, 1));
            // The marker as it is on disk while the unchecked jar is installed (during the content check).
            host.DuringCheck = _ =>
            {
                Directory.CreateDirectory(saved);
                foreach (var file in Directory.GetFiles(pending)) File.Copy(file, Path.Combine(saved, Path.GetFileName(file)));
                return Task.CompletedTask;
            };
            var repaired = repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult();
            Check.Equal("repaired", repaired["state"]!.GetValue<string>());
            Check.True(Directory.GetFiles(saved).Length > 0 && Directory.GetFiles(pending).Length == 0, "marker written before the install and removed with the outcome");
            void PutMarker() { foreach (var file in Directory.GetFiles(saved)) File.Copy(file, Path.Combine(pending, Path.GetFileName(file)), overwrite: true); }
            host.DuringCheck = null;

            // The app stopped between saving the report and removing the marker: the outcome is recorded, nothing is restored.
            PutMarker();
            Check.True(!new DomainRepair(root, host, new SemaphoreSlim(1, 1)).HasPending(FakeHost.Package), "a recorded outcome resolves the marker");
            Check.Equal(0, Directory.GetFiles(pending).Length);

            // The app stopped during the content check: the repaired jar is installed, no outcome was recorded.
            PutMarker();
            File.Delete(repair.ReportPath(FakeHost.Package));
            var restarted = new DomainRepair(root, host, new SemaphoreSlim(1, 1));
            Check.True(restarted.HasPending(FakeHost.Package), "the interrupted repair is seen");
            Check.True(restarted.KeepLastWorkingAsync(FakeHost.Package).GetAwaiter().GetResult() is null, "the unchecked jar is not kept as last working");
            var refused = restarted.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "other.example")).GetAwaiter().GetResult();
            Check.Equal("interrupted_repair", refused["reason"]!.GetValue<string>());
            var installs = host.Installs.Count;
            var recovered = restarted.RecoverInterruptedAsync().GetAwaiter().GetResult();
            Check.Equal("rolled_back", recovered.Single()["state"]!.GetValue<string>());
            Check.Equal("interrupted", recovered.Single()["reason"]!.GetValue<string>());
            Check.Equal(installs + 1, host.Installs.Count);
            Check.True(host.Jar.AsSpan().SequenceEqual(original), "the kept jar is installed again at start-up");
            Check.True(!restarted.HasPending(FakeHost.Package) && Directory.GetFiles(pending).Length == 0, "marker removed after the restore");
            Check.Equal(0, restarted.RecoverInterruptedAsync().GetAwaiter().GetResult().Count);

            // The app stopped before the host got the repaired jar: nothing is installed over the working one.
            PutMarker();
            File.Delete(repair.ReportPath(FakeHost.Package));
            var untouched = new DomainRepair(root, host, new SemaphoreSlim(1, 1)).RecoverInterruptedAsync().GetAwaiter().GetResult().Single();
            Check.Equal("unchanged", untouched["state"]!.GetValue<string>());
            Check.Equal(installs + 1, host.Installs.Count);
        });

        suite.Add("domain repair: an observed redirect to a parking service is refused", () =>
        {
            using var temp = new Sandbox();
            var host = new FakeHost(SampleJar()) { ContentWorks = true };
            var repair = new DomainRepair(Path.Combine(temp.Path, "source-maintenance"), host, new SemaphoreSlim(1, 1),
                (url, _) => Task.FromResult(new JsonObject { ["requested_url"] = url, ["final_url"] = "https://old-example.parkingcrew.net/", ["state"] = "working",
                    ["redirects"] = new JsonArray((JsonNode?)"https://old-example.parkingcrew.net/") }));
            var refused = repair.RunAsync(FakeHost.Package).GetAwaiter().GetResult();
            Check.Equal("refused", refused["state"]!.GetValue<string>());
            Check.Equal("parked_domain", refused["reason"]!.GetValue<string>());
            Check.Equal(0, host.Installs.Count);
            // The admin may still name such a host explicitly (manual new_host is not checked).
            Check.Equal("repaired", repair.RunAsync(FakeHost.Package, new DomainRepairOptions(NewHost: "new-site.example")).GetAwaiter().GetResult()["state"]!.GetValue<string>());
        });
    }

    /// <summary>A source host with one installed package whose content check works or fails on demand.</summary>
    private sealed class FakeHost(byte[] jar) : IDomainRepairHost, IContentCheckSource
    {
        public const string Package = "eu.kanade.tachiyomi.extension.en.example";
        public byte[] Jar { get; set; } = jar;
        public string BaseUrl { get; } = "https://old.example";
        public bool ContentWorks { get; set; }
        public List<byte[]> Installs { get; } = [];
        public IContentCheckSource Content => this;

        private JsonObject Row() => new()
        {
            ["pkgName"] = Package, ["versionName"] = "1.4.7", ["isInstalled"] = true, ["loadError"] = null,
            ["source"] = new JsonObject { ["nodes"] = new JsonArray(new JsonObject { ["id"] = "123", ["name"] = "Example", ["lang"] = "en", ["baseUrl"] = BaseUrl }) },
        };
        public Task<JsonObject?> ExtensionAsync(string packageName, CancellationToken cancellationToken) => Task.FromResult<JsonObject?>(packageName == Package ? Row() : null);
        public Task<byte[]> ReadJarAsync(string packageName, CancellationToken cancellationToken) => Task.FromResult(Jar);
        public Task<JsonObject> InstallJarAsync(string packageName, byte[] jar, CancellationToken cancellationToken)
        {
            Installs.Add(jar); Jar = jar;
            return Task.FromResult(Row());
        }

        public Task<JsonObject> BrowseAsync(string sourceId, string mode, string query, CancellationToken cancellationToken) =>
            Task.FromResult(new JsonObject { ["hasNextPage"] = false, ["mangas"] = new JsonArray(new JsonObject { ["id"] = 7, ["sourceId"] = sourceId, ["title"] = "T" }) });
        public Task<JsonObject> DetailsAsync(long mangaId, CancellationToken cancellationToken) =>
            Task.FromResult(new JsonObject { ["manga"] = new JsonObject { ["id"] = mangaId, ["title"] = "T" },
                ["chapters"] = new JsonArray(new JsonObject { ["id"] = 70, ["mangaId"] = mangaId }, new JsonObject { ["id"] = 71, ["mangaId"] = mangaId }) });
        /// <summary>Runs inside the content check (after the repaired jar is installed), before the pages answer.</summary>
        public Func<CancellationToken, Task>? DuringCheck { get; set; }
        public async Task<List<string>> PagesAsync(long chapterId, CancellationToken cancellationToken)
        {
            if (DuringCheck is { } during) await during(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return ContentWorks ? new List<string> { "/api/v1/manga/7/chapter/1/page/0" } : [];
        }
        public Task<(byte[] Bytes, string ContentType)> FirstImageAsync(long mangaId, long chapterId, CancellationToken cancellationToken) =>
            Task.FromResult((new byte[2048], "image/jpeg"));
    }
}
