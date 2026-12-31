# Matching core (Blood library)

AutoSourcarr is moving from C# to the [Blood](https://blood-lang.org) language piece by piece. The Blood code is one
library, `autosourcarr_core`, that the C# app loads. This file is the reference for the boundary between the two;
every piece follows it.

Blood is pre-alpha (toolchain pinned to **0.0.26** in `workspace.blood`). Its crypto and TLS are unaudited: this
library uses none of it and has no package dependencies. Sign-in, two-factor, encrypted backups, web push, HTTP/TLS,
database access and imaging stay in C#.

## What is in the library

| Piece | C# face (public methods, unchanged) | Blood |
| --- | --- | --- |
| 1 + 2 | `TextMatcher`: `NormalizeTitle`, `TitleMediaVariant`, `MediaBaseTitle`, `TitleColorVariant`, `ColorBaseTitle`, `IsMeaningfulTitle`, `IsSingleWordTitle`, `IsMatchEvidenceTitle`, `IsAliasFragment`, `TitleSimilarity`, `AutomaticTitleSimilarity`, `NameSimilarity`, `BestTitleScore`, `BestAutomaticTitleScore`, `LooksEnglish`, `LooksRomanizedJapanese`, `LooksPreferredEnglish`, `StripKnownSourceSuffix`, `ScoreMatch` | `fold.blood`, `nfkc.blood`, `text.blood`, `titles.blood`, `facts.blood` |
| 1 + 2 | `TextMatcher`: `CleanSummary`, `NormalizeDescription`, `IsMeaningfulSummary`, `DescriptionSimilarity`, `BestDescriptionScore`, `ExtractAltTitles` | `text.blood`, `alias.blood` |
| 1 + 2 | `MatchScorer`: `Score`, `TitleScore`, `MissingWordPenalty`, `EditionBaseTitle`, `IsDistinctive`, `ColorEdition`, `MediaEdition`, `IsAnimated`, `AuthorEvidence`, `CreatorsDiverge`, `SamePerson`; `MatchScoringOptions.Normalized`; `IndelSimilarity` | `scorer.blood`, `decision.blood`, `indel.blood` |
| 1 | the matching expressions | `regex.blood` + `gen_patterns.blood`, `gen_extra.blood` |
| 3 (matching) | `PageColorAnalysis`: `Inspect`, `Classify`, `LongStrip`, `SampleIndexes` (on decoded pixels; decoding images stays in C#) | `page_color.blood` |
| 3 (matching) | `EditionSignals`: `Decide`, `Combine`; `EditionDecision.Strong` (collecting the evidence, `Color` and `Media`, stays in C#: tag synonyms, host names, its own expressions) | `editions.blood` |
| 3 (matching) | `MatchProfiles`: `OptionsFor` (the numbers, after C# read them from JSON), `Stricter`, `Combine`; `PolicyTags.Overlap` (`Keys` stays in C#: JSON, tag synonyms) | `profiles.blood` |
| 3 (matching) | `DuplicateEvidence.MergeScore`: the score and reason from the rows C# read (the reads, the edition and review checks before them and the identity's name stay in C#) | `merge_score.blood` |
| 4 | `ChapterNumbering`: `Parse`, `WithPart`, `Resolve`, `Title`, `Compare`; `SeasonContinuation`: `Plan`, `Apply`; `ChapterNumbers`: `RegexText`, `Digits` | `chapters.blood`, `cat_regex.blood` + `gen_catalogue.blood` |
| 4 | `GalleryTagEquivalence`: `Normalize`, `Tag`, `CanonicalKeys`, `Mapping`; `TagSynonyms`: `BuiltIn`, `Validate`; `TagSynonymMap`: `Mapping`, `Canonical`, `CanonicalKey`, `CanonicalKeys`, `Annotate` | `tags.blood`, `cat_regex.blood` + `gen_catalogue.blood` |
| 5 | `ExtensionIndex.Parse` (the messages of an index.pb document) | `proto_wire.blood`, `index_pb.blood` |
| 5 | `MihonBackupReader.Read` (the check of the limits before reading and the messages of a decoded backup) | `proto_wire.blood`, `mihon_backup.blood` |

**The app has no C# implementation of these.** The C# code of 0.6.2 lives in the test project only
(`tests/AutoSourcarr.Tests/BloodCore/Reference/`) as the reference the library is checked against; it is not shipped.
The all-C# app is kept on the branch `csharp-backup` (image 0.6.2).

Still done by .NET, on purpose (thin code around the call, `BloodScore.cs`):

| What | Why |
| --- | --- |
| The percent text of a decision (`ScoredMatchDecision.Percent`, format `"0.#"`) | .NET's number formatting (15 significant digits, then rounding of the digits) is exact only with arbitrary-precision arithmetic, and `Reason` is a property of a C# record that is also read on decisions the library never made. The library returns the two numbers; C# writes them. |
| The exact-cover comparison for fingerprints **outside ASCII** (`OrdinalIgnoreCase`) | Case rules outside ASCII are .NET's internal tables. ASCII fingerprints (what fingerprints are) are compared in the library; for other text C# sends .NET's answer. |
| The two matched titles in the "title" evidence, `ToJson`, `Math.Round` | Text and JSON assembly of the C# record. |
| The result caches | See "Caches". |
| Chapter numbers as text (`ChapterNumbers.Format`, `ChapterNumbers.Key`, `ChapterResolver.DisplayName`, the text assembly of `ChapterNumbering.DisplayName`) and `ChapterNumbers.Float` | .NET's number formatting and general number parsing. The numbers inside chapter labels are read in the library: the expressions admit only 1 to 6 digits with an optional fraction of 1 to 6 digits, for which one division of two exact doubles gives what `double.TryParse` gives. |
| Reading tag values out of JSON (`GalleryJson`), the synonym store (`TagSynonyms.Load`, `Save`), `TagSynonyms.Revision` (SHA-256), the limit of 2,000 entries | JSON, SQLite and hashing stay in .NET. `TagSynonymMap` keeps the library's answers for keys outside its mapping in a bounded cache of its own (4,096 keys per map). |
| `UnicodeCaseFold.Fold`, `.Truncate`, `UnicodeText.Trim`, `UnicodeCodePointComparer.Compare` | General helpers used in 44 files, among them sign-in identity keys (`Api/Security/UiIdentity.cs`), notification access, repair code rules, source packages and canonical JSON: security parts stay in C#, and a library call per sort comparison is the wrong cost. They never throw `MatchingCoreException`. The library has its own copies (`cat_unicode.blood`, operations 202 – 205) for the chapter and tag logic; the app does not call them, and the parity tests check them against these C# methods. |
| `ChapterResolver` (reader), `BoundedLruCache` | Not part of piece 4: the reader's resolver is unchanged C#, and the cache is a stateful, locked .NET collection (the library holds no state). |

## File parsing (piece 5)

The library reads two kinds of files that come from outside: a repository's `index.pb` and a Mihon/Tachiyomi backup.
It only reads. Bytes go in and parsed facts come out (`BloodCore/BloodFiles.cs`); what is listed, imported or refused
is decided in C#, as before.

| Stays in .NET | Why |
| --- | --- |
| gzip, the size limits of the upload and of the decoded bytes, the "this is JSON" check | file handling |
| Decoding text (`Encoding.UTF8`, which replaces invalid sequences; strict decoding of a manga's URL), `Trim`, `Uri` | .NET's own text rules (boundary rule 9); the library returns the bytes of each text |
| The legacy `index.min.json` reader | `System.Text.Json` |
| Which index rows are listed, source names, the version family of a backup | decisions on the parsed facts |
| ZIP and APK inspection (`CheckedZipArchive`, `ApkInspection`, `SourcePackage`, `RawArchive`) | not moved: these files are up to 32 MiB (a request is at most 8 MiB), the checks need the whole archive at once, and they are checked against .NET's own ZIP reader, which stays |

Rules of these parsers (`proto_wire.blood`):

- Hand-written, no package. No recursion: the schemas are at most four messages deep (plain functions calling
  downwards), groups nest on a stack of at most 100 numbers. Every length is compared with the bytes that remain before
  it is used; nothing is allocated from a length read from the file; a reply is at most about twice its request.
- They accept and refuse what the generated Google.Protobuf parsers of 0.6.2 accepted and refused (reference:
  `tests/…/BloodCore/Reference/Files*.cs`, which compiles the two `.proto` files; the app no longer references
  Google.Protobuf). The parity tests compare every returned value and every refusal on the sample files and on more
  than 200,000 generated, damaged and hostile inputs per parser.
- **A file that cannot be read is an ordinary answer** (the reply starts with 0), not a refused call: C# throws the
  exception it always threw (`InvalidDataException`, `BackupDecodeException`) and the Status counters do not move.
- **Backups are read in windows.** A decoded backup may be 64 MiB, a request 8 MiB. C# sends windows that start at a
  top-level record; the library reads the records that lie completely inside and says where it stopped. One record
  (one manga with all its chapters) larger than a window (8 MiB minus 64 bytes) cannot be read: the backup is refused
  with a message that says so. 0.6.2 read such a record.
- **The limits of a backup (100,000 manga, 20,000 chapters of one manga) are enforced where the result is built.**
  The check before reading (311) and the reading (312) run the same function, so they cannot read a file differently;
  that function refuses the manga or chapter over the limit before it reads it, and `BloodFiles` counts again while
  it adds what came back. What the reader does not understand is "not readable", never "within the limits". 0.6.2
  counted with a separate, lenient scan that stopped at a group, at a tag with bits above the 32nd or at an odd
  packed length, and then let the parser build everything: such a backup over a limit was read and is now refused.
- Operation numbers 301 – 309 are left free (the boundary test asks 301 and expects "unknown operation").

## The library is required

- `MatchingCore.EnsureReady()` loads the library and runs a self-check: boundary version, table fingerprint, known
  answers for five titles and two decisions, and a deliberate trap that must come back as a status.
- `Program.cs` calls it before any configuration is read or converted. On failure the app prints one line and exits
  with code 78 (as for a configuration it cannot read); nothing is written, safe mode is not entered (the library
  belongs to the image, not to the data, so there is nothing the UI could repair):
  `AutoSourcarr cannot start: The matching core library (libautosourcarr_core.so) cannot be used: <problem>. It is expected at <path>. …`
- The library is looked for next to the app (`libautosourcarr_core.so`, `autosourcarr_core.dll`). For development and
  tests the plain environment variable `AUTOSOURCARR_BLOOD_LIBRARY` names another path (not a Settings field).
- There is no `BLOOD_CORE` setting, no compare mode and no fallback any more.
- System, Status shows the card "Matching core": library version, boundary version, table fingerprint and, since the
  start, calls answered, calls refused, traps and texts with invalid Unicode. Refused calls or traps make it "degraded".

## What a caller gets when the library does not answer

| Answer of the library | The C# caller gets | Counted as |
| --- | --- | --- |
| Reply | the result | call |
| Reply "not readable" of a file parser (operations 310 – 312) | the refusal of that file as before: `InvalidDataException` (index), `BackupDecodeException` (backup); nothing is listed or imported | call |
| Status 6: text .NET cannot normalize (a surrogate without its partner, U+FFFE), at a step where the C# code normalized it | `ArgumentException`, as in 0.6.2 | invalid text |
| Status 3, 4, 5, a reply without its layout | `MatchingCoreException` | refused (logged, at most 40 lines per start, with the request's hash and size, never its text) |
| Status 0 (trap) | `MatchingCoreException` | trap (logged the same way) |

There is no second implementation, so a call without an answer has no result: no score, no decision, no "not
similar". Whatever was being compared is not matched (fail closed; hard rule 2). `SourceResultTracker.IsLocal` classes
`MatchingCoreException` as the app's own failure, so it is never recorded as a source outage or a missing title (hard
rule 3); jobs treat the item as not answered and try it again later.

## Boundary rules

1. **One entry point.** `int32 asc_call(uint32 op, const uint8 *request, size_t request_len, uint8 *out, size_t out_len, uint64 *written)`
   plus `uint32 asc_abi_version(void)`.
2. **Who owns memory.** The caller owns both buffers. The library keeps nothing after the call and hands out no pointer.
   When `out` is too small the status is 2 and `written` is the size needed; the caller calls again.
3. **Text is UTF-16** code units, little-endian: a text field is `u32 unit count` + units. This is the form .NET strings
   have, so every string crosses unchanged, text .NET itself would refuse included. Numbers are little-endian. Doubles
   cross as their 64 raw bits. An ASCII field (normalized text, fixed words) is `u32 byte length` + bytes; a list is
   `u32 count` + items. (`wire.blood`, `WireWriter` / `WireReader`.)
4. **Text .NET cannot normalize.** `string.Normalize` throws on a surrogate without its partner and on U+FFFE. The
   library answers status 6 exactly where the C# code it replaced normalized such text, and nowhere else: text the C#
   code never normalized (the description of one side when the other has none, `LooksEnglish`, …) is still accepted.
5. **Statuses.** Every call returns a status; no exception crosses. `1` ok, `2` reply buffer too small, `3` bad input
   (malformed request), `4` over a limit (request above 8 MiB, or an expression needing more than 20,000,000 steps),
   `5` unknown operation, `6` text .NET cannot normalize. **`0` means the call trapped.**
6. **Traps.** A Blood trap (index out of range, overflow, division by zero, failed contract, out of memory) inside
   a `--emit cdylib` library does not end the process: the exported function returns 0 and the runtime keeps a
   per-thread record, read at once on the same thread with `blood_last_trap_code()` / `blood_last_trap_msg()`.
   The library works normally afterwards. **A stack overflow is not contained** (it ends the process, as it does in
   .NET). Therefore: no recursion in exported code paths (loops and explicit stacks only), inputs are bounded, and
   exported code is written to be total (checked reads, `fails` instead of traps); the trap firewall is the backstop.
7. **Threads and state.** The library has no mutable global state; every call works on its own values. Calls from any
   number of threads at once are safe (tested with 32 threads). Each thread calls `blood_thread_enter()` once before
   its first call (the bridge does it).
8. **Versioning.** `asc_abi_version()` (now **2**) changes whenever a layout, an operation number or a status changes
   meaning. The app uses a library only when the number equals `BloodCoreLibrary.ExpectedAbi` and the table
   fingerprint equals `BloodCoreLibrary.ExpectedTables`. Operation 1 returns the library version and the fingerprint.
9. **.NET's own text rules stay in .NET** where they cannot be made exact (table above). Inside, the library works on
   UTF-16 units like .NET does, so lengths, trimming and expression matching mean the same.
10. **Parity before removal.** A function leaves the app only when the parity tests show identical output against the
    reference (numbers by raw bits, at least 200,000 generated inputs per function). Matching decides merges in a
    person's library: one unit in the last decimal is a failure.

## Caches

The library keeps nothing. What it works out about a text is returned as a small record (`facts.blood`: a title, a
description, a creator field), and the C# side keeps those records in bounded caches keyed by the text, as 0.6.2 kept
normalized titles and summaries:

| Cache (in `TextMatcher`) | Entries | Holds |
| --- | --- | --- |
| titles | 32,768 | normalized title, edition-free normalized title, colour/media variant, novel/animation label, flags |
| descriptions | 8,192 | cleaned summary, normalized description, meaningful or not |
| creator fields | 8,192 | the names of one field, each with its parts and Latin-script flag |

Operations that compare (`Score`, `TitleSimilarity`, `ScoreMatch`, …) receive the records, not the text. A record is
valid only for the library that made it (same process); the library checks every record it is handed and refuses
(status 3) what it did not write. A failed call is never cached.

## Adding a piece

Three pieces can be worked on at the same time without touching the same lines:

| Area | Operations | Blood file (operations and their numbers) | C# wrapper | Reference and parity test |
| --- | --- | --- | --- | --- |
| system | 1 – 9 | `ops_system.blood` | `BloodCoreLibrary.cs`, `MatchingCore.cs` | `BloodParityTests.cs` |
| text (pieces 1, 2) | 10 – 49 | `ops_text.blood` | `BloodCore/BloodText.cs` | `Reference/TextMatcherReference.cs` …, `BloodFunctionParityTests.cs` |
| scorer (pieces 1, 2) | 50 – 79 | `ops_score.blood` | `BloodCore/BloodScore.cs` | `Reference/MatchScorerReference.cs`, `BloodFunctionParityTests.cs` |
| primitives (tests) | 80 – 99 | `ops_primitives.blood` | — | `BloodParityTests.cs` |
| matching logic | 100 – 199 | `ops_matching.blood` | `BloodCore/BloodMatching.cs` (new) | `Reference/Matching*.cs`, `BloodMatchingParityTests.cs` (new) |
| catalogue logic (piece 4) | 200 – 299 (202 – 205, 209 – 217, 220 – 226 taken; 201 is kept free, the boundary test asks it as an unknown operation) | `ops_catalogue.blood` | `BloodCore/BloodCatalogue.cs` | `Reference/Catalogue*.cs`, `BloodCatalogueParityTests.cs` |
| file parsing | 300 – 399 | `ops_files.blood` | `BloodCore/BloodFiles.cs` (new) | `Reference/Files*.cs`, `BloodFilesParityTests.cs` (new) |

Steps for one operation in your area:

1. **Blood.** Put the logic in new `.blood` files of your own (one namespace, `autosourcarr_core`; any file name not
   taken). In your `ops_<area>.blood` add `const OP_…: u32 = <next free number of your range>` with a comment giving
   the request and reply layout, and a branch in `dispatch_<area>` that reads the whole request (`read_*` of
   `wire.blood`, then `read_end`), calls the logic and writes the reply (`push_*`). The area probe (operation 100, 200,
   300) is the pattern. Refuse with `fail .BadInput` / `.Limit`; no recursion; no global state.
2. **C#.** In your `BloodCore/Blood<Area>.cs` (internal static class) add a method that writes the request with
   `WireWriter`, calls `MatchingCore.Call(number, "Name", writer.Written)` and reads the reply with `WireReader`
   (`reader.End()` at the end). Operation numbers are private constants of that file. The public method of the app
   calls it; its C# body moves to `tests/AutoSourcarr.Tests/BloodCore/Reference/` unchanged.
3. **Parity.** A test class of your own (`BloodParity.Tally`, `BloodCorpus`), registered with **one** line in
   `BloodParityTests.Register`: reference against the app's public method, fixtures plus at least 200,000 generated
   inputs per function, numbers by raw bits (`BloodParity.Bits`).
4. **A new area** (beyond the three prepared ones) takes the next free hundred: its own `ops_<area>.blood` with
   `dispatch_<area>` and one line in `dispatch` of `exports.blood`.
5. **Shared files** change only when the boundary itself changes: `exports.blood` (statuses, `ABI_VERSION`),
   `wire.blood`, `BloodCoreLibrary.cs`. Adding operations does not change `ABI_VERSION`; changing the layout or the
   number of an existing operation does (and `BloodCoreLibrary.ExpectedAbi` with it). Say so in the hand-over, because
   two pieces raising it at once must agree on the number.
6. New generated tables go into a `gen_<area>.blood` of your own, written by a function of your own in the test
   project; do not extend `gen_patterns.blood` (its fingerprint is checked at start).

## Build

Needs Blood 0.0.26 and Clang 16+ (Windows also `lld-link` and the MSVC build tools).

| Where | Command | Result |
| --- | --- | --- |
| Windows (Git Bash) | `sh blood/build.sh` | `blood/out/autosourcarr_core.dll` |
| Windows (PowerShell) | `blood\build.ps1` | same |
| Linux | `sh blood/build.sh` | `blood/out/libautosourcarr_core.so` |
| Linux library from Windows | `sh blood/tools/build-linux-in-container.sh` (throwaway Ubuntu 24.04 container) | same |
| Release image | stage `blood` of `docker/Dockerfile` (mandatory: the image build fails without the library) | `/app/libautosourcarr_core.so` |

`build.sh` runs `blood check`, `blood test`, `blood lint` and builds with `BLOOD_CPU=generic` (no AVX).
`tools/install-blood.sh` installs the pinned toolchain from its release archive with SHA-256 verification (it leaves
its download folder under the temp folder; remove it by hand if you want). `tools/check-library.sh` checks the exports,
the needed libraries and that no AVX instruction is present. Blood cannot cross-build for Linux from Windows (no glibc
sysroot), hence the container.

**The test project needs the library.** It copies `blood/out/<library>` next to the tests and refuses to build without
it, with one line: `The matching core library is not built: blood/out/… is missing. Run "sh blood/build.sh" …`. A
library that is present but unusable stops the test runner before the first test with the same message the app prints.
The API project copies a locally built library next to a local build (so the app and the 0.4 migration tool,
`scripts/migrate-from-0.4.ps1`, run from `bin/`) but never publishes it: the image gets it only from its own build
stage. Without `blood/out/<library>` the API project still builds, and the app or the migration tool says at start what
is missing (`The migration cannot start: … Nothing was migrated.`, exit 3). CI builds the library before the .NET build
(`conversion.yml`, `release.yml`).

## Tests

```
sh blood/build.sh
dotnet build tests/AutoSourcarr.Tests -c Release
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --filter "blood parity"
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --filter matching --filter duplicate
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --blood-measure
```

Every matching test of the suite runs on the library through the app's public methods. Each run ends with a line
`MATCHING-CORE library=… calls=… invalid-text=… refused=… traps=…`; a refused call or a trap outside the tests that
provoke them fails the run. The runner option `--blood-core` and the variable `AUTOSOURCARR_BLOOD_REQUIRED` of piece 1
are gone (there is nothing to choose and nothing to skip).

## Generated tables

`autosourcarr_core/gen_*.blood` are generated; do not edit them.

```
sh blood/tools/fetch-ucd.sh
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --write-blood-tables blood/.ucd blood/autosourcarr_core
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --write-blood-extra-tables blood/autosourcarr_core
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --write-blood-catalogue-tables blood/autosourcarr_core
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --blood-known-answers
```

The second command writes the first four files; the third writes `gen_extra.blood` alone and needs no Unicode files;
the fourth writes `gen_catalogue.blood` alone (generator `BloodCatalogueTables.cs`: the expressions are read from the
`Regex` fields of `Reference/Catalogue*.cs`; operation 209 returns the fingerprint and a parity test compares it with
the generator's, so the test fails until the file is regenerated and the library rebuilt). The
generator reads the expressions from `src/AutoSourcarr.Core/Matching/patterns.json` and from the `[GeneratedRegex]`
methods of the reference code, so an expression is changed there, the tables are regenerated, and
`BloodCoreLibrary.ExpectedTables` and (if a known title changes) `MatchingCore.KnownTitles` are updated; the parity
tests fail until all of them agree.

| File | From | Licence |
| --- | --- | --- |
| `gen_nfkc.blood` | Unicode Character Database **15.1.0** (`UnicodeData.txt`, `CompositionExclusions.txt`) | Unicode License v3, `NOTICES/Unicode-LICENSE.txt` |
| `gen_unidecode.blood` | the table of the Unidecode.NET 2.2.1 package, read from the package itself | MIT, `NOTICES/Unidecode.NET-LICENSE.txt` |
| `gen_patterns.blood` | the expressions, the character classes of the running .NET (checked against UCD **16.0.0**), `unicode-properties.json` | Unicode License v3 for the class data |
| `gen_extra.blood` | per expression the units a match can begin with, the Latin ranges of `unicode-properties.json`, the units .NET lower-cases to ASCII | same |
| `gen_catalogue.blood` | the chapter and tag expressions as programs for `cat_regex.blood` with the character classes of the running .NET, .NET's decimal digits and their values, Unicode **15.0** full case folding (`src/AutoSourcarr.Core/Unicode/unicode-casefold.json`, the table the app's `UnicodeCaseFold` embeds) | Unicode License v3 for the class, digit and case-fold data |

Unicode versions: the tables normalize with Unicode 15.1, which is what `string.Normalize` gave in 0.6.2 (.NET 10 uses
the operating system's ICU: libicu 74 in the release image, Windows 11 today). The app no longer asks the operating
system, so its normalization does not change when ICU does. The reference in the test project still uses .NET: on a
machine whose ICU has newer data, 37 code points that gained a compatibility mapping in Unicode 16.0 (U+1CCD6 and
neighbours) make the NFKC parity test fail there until the tables are regenerated; that is a decision to take then
(following Unicode changes how stored titles normalize).
