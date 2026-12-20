using System.IO.Compression;
using System.Text;
using AutoSourcarr.Core.Repair;

namespace AutoSourcarr.Tests.Repair;

/// <summary>Phase 6 drag-and-drop APK checks (SRC-2).</summary>
public static class ApkInspectionTests
{
    private const string Manifest = "<manifest xmlns:android=\"" + SourceManifest.AndroidNamespace + "\" package=\"eu.kanade.tachiyomi.extension.en.example\" android:versionName=\"1.4.23\"><uses-permission android:name=\"android.permission.INTERNET\"/><uses-permission android:name=\"android.permission.READ_CONTACTS\"/><application><meta-data android:name=\"tachiyomi.extension.class\" android:value=\".Example\"/></application></manifest>";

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

    public static void Register(TestSuite suite)
    {
        suite.Add("apk checks: identity, permissions and web addresses reported; native code, missing code, bad names and the reader extension refused", () =>
        {
            var dex = Encoding.Latin1.GetBytes("dex\n035\0padding https://www.example-manga.com/api https://cdn.Example-Manga.com/img x" + new string('a', 200));
            var good = Zip(("AndroidManifest.xml", Encoding.UTF8.GetBytes(Manifest)), ("classes.dex", dex));
            var report = ApkInspection.Inspect(good, "Example.apk");
            Check.Equal("eu.kanade.tachiyomi.extension.en.example", report.Package);
            Check.Equal("eu.kanade.tachiyomi.extension.en.example.Example", report.ClassName);
            Check.Equal("1.4", report.LibraryVersion);
            Check.Equal("cdn.example-manga.com,www.example-manga.com", string.Join(',', report.Domains));
            Check.True(report.Warnings.Any(warning => warning.Contains("READ_CONTACTS", StringComparison.Ordinal)));
            Check.Equal(64, report.Sha256.Length);
            var native = Zip(("AndroidManifest.xml", Encoding.UTF8.GetBytes(Manifest)), ("classes.dex", dex), ("lib/arm64-v8a/libevil.so", new byte[300]));
            Check.True(Check.Throws<InvalidDataException>(() => ApkInspection.Inspect(native, "x.apk")).Message.Contains("native code", StringComparison.Ordinal));
            var jar = Zip(("AndroidManifest.xml", Encoding.UTF8.GetBytes(Manifest)), ("Example.class", new byte[300]));
            Check.Throws<InvalidDataException>(() => ApkInspection.Inspect(jar, "x.apk"));
            Check.Throws<InvalidDataException>(() => ApkInspection.Inspect(good, "x.jar"));
            Check.Throws<InvalidDataException>(() => ApkInspection.Inspect(good, "../x.apk"));
            var reader = Zip(("AndroidManifest.xml", Encoding.UTF8.GetBytes(Manifest.Replace("en.example", "all.autosourcarr", StringComparison.Ordinal))), ("classes.dex", dex));
            Check.Throws<InvalidDataException>(() => ApkInspection.Inspect(reader, "x.apk"));
            Check.Throws<InvalidDataException>(() => ApkInspection.Inspect(new byte[500], "x.apk"));
        });
        suite.Add("apk checks: addresses in classes10.dex and later are listed; a symbolic link and more than 160 MiB unpacked are refused", () =>
        {
            var manifest = Encoding.UTF8.GetBytes(Manifest); var dex = Encoding.Latin1.GetBytes("dex\n035\0 https://first.example.com/ " + new string('a', 200));
            var late = Encoding.Latin1.GetBytes("dex\n035\0 https://late.example.org/ " + new string('b', 200));
            var report = ApkInspection.Inspect(Zip(("AndroidManifest.xml", manifest), ("classes.dex", dex), ("classes12.dex", late), ("classes1.dex", Encoding.Latin1.GetBytes("https://not-code.example.net/")), ("classes02.dex", Encoding.Latin1.GetBytes("https://not-code.example.net/"))), "x.apk");
            Check.Equal("first.example.com,late.example.org", string.Join(',', report.Domains));
            // 0.6.0 (hard rule 8): six entries of 30 MiB zeros are a few hundred KiB packed and 180 MiB unpacked.
            var filler = new byte[30 * 1024 * 1024];
            var bomb = Zip(new[] { ("AndroidManifest.xml", manifest), ("classes.dex", dex) }.Concat(Enumerable.Range(2, 6).Select(index => ("classes" + index + ".dex", filler))).ToArray());
            Check.True(bomb.Length < ApkInspection.MaximumBytes, "the packed file is within the upload limit");
            Check.True(Check.Throws<InvalidDataException>(() => ApkInspection.Inspect(bomb, "x.apk")).Message.Contains("160 MiB", StringComparison.Ordinal));
            using var output = new MemoryStream();
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (name, contents, link) in new[] { ("AndroidManifest.xml", manifest, false), ("classes.dex", dex, false), ("assets/link", Encoding.UTF8.GetBytes("/etc/passwd" + new string(' ', 100)), true) })
                {
                    var entry = archive.CreateEntry(name, CompressionLevel.Optimal); if (link) entry.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
                    using var stream = entry.Open(); stream.Write(contents);
                }
            Check.True(Check.Throws<InvalidDataException>(() => ApkInspection.Inspect(output.ToArray(), "x.apk")).Message.Contains("symbolic link", StringComparison.Ordinal));
        });
        suite.Add("apk upload slot: a checked upload stays for another confirm until it is discarded after a successful install", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "autosourcarr-slot-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var data = Encoding.UTF8.GetBytes("checked upload bytes"); var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
                AutoSourcarr.Api.Endpoints.ApkUploadSlots.Store(root, sha, data, "Example.apk");
                // A failed install (engine busy) leaves the slot: the second confirm reads the same bytes and name.
                Check.True(AutoSourcarr.Api.Endpoints.ApkUploadSlots.Read(root, sha) is { } first && first.Data.SequenceEqual(data) && first.Filename == "Example.apk");
                Check.True(AutoSourcarr.Api.Endpoints.ApkUploadSlots.Read(root, sha) is not null, "second confirm");
                // Still bound to the hash: changed bytes are refused and the slot is removed.
                File.WriteAllBytes(Path.Combine(root, sha + ".apk"), Encoding.UTF8.GetBytes("changed"));
                Check.True(AutoSourcarr.Api.Endpoints.ApkUploadSlots.Read(root, sha) is null && !File.Exists(Path.Combine(root, sha + ".apk")), "changed bytes");
                AutoSourcarr.Api.Endpoints.ApkUploadSlots.Store(root, sha, data, "Example.apk"); AutoSourcarr.Api.Endpoints.ApkUploadSlots.Discard(root, sha);
                Check.True(AutoSourcarr.Api.Endpoints.ApkUploadSlots.Read(root, sha) is null, "discarded after success");
            }
            finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        });
    }
}
