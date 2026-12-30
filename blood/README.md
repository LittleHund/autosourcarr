# Blood core library

AutoSourcarr is moving from C# to the [Blood](https://blood-lang.org) language piece by piece. The Blood code is one
library, `autosourcarr_core`, that the C# app loads. This file is the reference for the boundary between the two;
every later piece follows it.

Blood is pre-alpha (toolchain pinned to **0.0.26** in `workspace.blood`). Its crypto and TLS are unaudited: this
library uses none of it and has no package dependencies. Sign-in, two-factor, encrypted backups, web push and
everything else that needs crypto or TLS stays in C#.

## What is in the library (piece 1)

| C# | Blood | Switched in the app |
| --- | --- | --- |
| `TextMatcher.NormalizeTitle` (NFKC, Unidecode, collapse) | `fold.blood`, `nfkc.blood` | yes |
| `TextMatcher.TitleMediaVariant`, `MediaBaseTitle`, `TitleColorVariant`, `ColorBaseTitle` | `text.blood` | yes |
| `TextMatcher.CleanSummary`, `NormalizeDescription`, `IsMeaningfulSummary` | `text.blood` | yes |
| `MatchScorer.Score`, `TitleScore` (with everything they use) | `scorer.blood`, `indel.blood` | yes |
| the app's regular expressions | `regex.blood` + `gen_patterns.blood` | (used by the above) |

Still C# only (start of piece 2): `IsAliasFragment`, `StripKnownSourceSuffix`, `LooksEnglish` and the other
`Looks*`, `BestTitleScore`, `ScoreMatch`, `AliasExtraction`. They call the switched functions.

The C# implementation stays in the app and is the default.

## The switch: `BLOOD_CORE`

Setting `BLOOD_CORE` (Settings field and environment variable, applies after a restart):

| Value | Meaning |
| --- | --- |
| `csharp` (default) | C# only. The library is not loaded. |
| `blood` | The library answers. A call it does not answer (refused, trapped, text that cannot cross) is answered by C#, counted and logged. |
| `compare` | C# answers. The library is called too; every difference is counted and logged (hash of the input and both results). Slower; for checking. |

- At most 40 log lines per process (source `blood-core`); the counters go on. System, Status shows a "Matching core"
  card with the active implementation and the counters.
- The app never fails to start because of the library. Missing file, load error, another boundary version or a
  failed start-up comparison (five fixed titles through both implementations): C# is used, one log line says why.
- The library is looked for next to the app (`libautosourcarr_core.so`, `autosourcarr_core.dll`). For development and
  tests the plain environment variable `AUTOSOURCARR_BLOOD_LIBRARY` names another path (not a Settings field).

## Boundary rules

1. **One entry point.** `int32 asc_call(uint32 op, const uint8 *request, size_t request_len, uint8 *out, size_t out_len, uint64 *written)`
   plus `uint32 asc_abi_version(void)`. Operation numbers are in `exports.blood` and `BloodOperation` (C#).
2. **Who owns memory.** The caller owns both buffers. The library keeps nothing after the call and hands out no pointer.
   When `out` is too small the status is 2 and `written` is the size needed; the caller calls again.
3. **Text is UTF-8** (pointer + length, no terminator). Numbers are little-endian. Doubles cross as their 64 raw bits.
   A text field inside a request is `u32 byte length` + bytes; a list is `u32 count` + items.
4. **Text that never crosses.** A string with a surrogate that has no partner cannot be UTF-8, and .NET's
   `string.Normalize` throws on it and on U+FFFE. C# answers such calls itself (and throws as it always did).
5. **Statuses.** Every call returns a status; no exception crosses. `1` ok, `2` reply buffer too small, `3` bad input
   (malformed UTF-8 or request), `4` over a limit (request above 8 MiB, or an expression needing more than
   20,000,000 steps), `5` unknown operation. **`0` means the call trapped.**
6. **Traps.** A Blood trap (index out of range, overflow, division by zero, failed contract, out of memory) inside
   a `--emit cdylib` library does not end the process: the exported function returns 0 and the runtime keeps a
   per-thread record, read at once on the same thread with `blood_last_trap_code()` / `blood_last_trap_msg()`.
   The library works normally afterwards. **A stack overflow is not contained** (it ends the process, as it does in
   .NET). Therefore: no recursion in exported code paths (loops and explicit stacks only), inputs are bounded, and
   exported code is written to be total (checked reads, `fails` instead of traps); the trap firewall is the backstop.
7. **Threads.** The library has no mutable global state; every call works on its own values. Calls from any number
   of threads at once are safe (tested). Each thread calls `blood_thread_enter()` once before its first call.
8. **Versioning.** `asc_abi_version()` changes whenever a layout, an operation number or a status changes meaning. The
   C# side uses a library only when the number equals `BloodCoreLibrary.ExpectedAbi`. Operation 1 returns the library
   version and the fingerprint of the tables it was generated with.
9. **.NET's own text rules stay in .NET.** Number-to-text formatting (`"0.#"`) and culture-style string comparison
   (`OrdinalIgnoreCase`) are done by C#; the library gets or returns the plain values. Inside, the library works on
   UTF-16 units like .NET does, so lengths, trimming and expression matching mean the same.
10. **Parity before switching.** A function is switched only when the parity tests show identical output (numbers
    by raw bits). Matching decides merges in a person's library: one unit in the last decimal is a failure.

## Build

Needs Blood 0.0.26 and Clang 16+ (Windows also `lld-link` and the MSVC build tools).

| Where | Command | Result |
| --- | --- | --- |
| Windows (Git Bash) | `sh blood/build.sh` | `blood/out/autosourcarr_core.dll` |
| Windows (PowerShell) | `blood\build.ps1` | same |
| Linux | `sh blood/build.sh` | `blood/out/libautosourcarr_core.so` |
| Linux library from Windows | `sh blood/tools/build-linux-in-container.sh` (throwaway Ubuntu 24.04 container) | same |
| Release image | stage `blood` of `docker/Dockerfile` | `/app/libautosourcarr_core.so` |

`build.sh` runs `blood check`, `blood test`, `blood lint` and builds with `BLOOD_CPU=generic` (no AVX).
`tools/install-blood.sh` installs the pinned toolchain from its release archive with SHA-256 verification (it leaves
its download folder under the temp folder; remove it by hand if you want). `tools/check-library.sh` checks the exports,
the needed libraries and that no AVX instruction is present. Blood cannot cross-build for Linux from Windows (no glibc
sysroot), hence the container.

The test project copies a library found in `blood/out/` next to the tests. The app projects never do: the image gets
the library only from its own build stage. A machine without Blood builds and tests the app as before; the Blood
tests then print `SKIP Blood library not built` and pass (CI sets `AUTOSOURCARR_BLOOD_REQUIRED=1`, which turns that
into a failure).

## Tests

```
dotnet build tests/AutoSourcarr.Tests -c Release
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --filter "blood parity"
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --blood-core blood --filter matching
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --blood-measure
```

`--blood-core blood|compare` forces the mode for the whole run and prints a `BLOOD-CORE` line with the counters; a
difference or a trap fails the run.

## Generated tables

`autosourcarr_core/gen_*.blood` are generated; do not edit them.

```
sh blood/tools/fetch-ucd.sh
dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --write-blood-tables blood/.ucd blood/autosourcarr_core
```

| File | From | Licence |
| --- | --- | --- |
| `gen_nfkc.blood` | Unicode Character Database **15.1.0** (`UnicodeData.txt`, `CompositionExclusions.txt`) | Unicode License v3, `NOTICES/Unicode-LICENSE.txt` |
| `gen_unidecode.blood` | the table of the Unidecode.NET 2.2.1 package, read from the package itself | MIT, `NOTICES/Unidecode.NET-LICENSE.txt` |
| `gen_patterns.blood` | the app's expressions (`patterns.json`, `[GeneratedRegex]`), the character classes of the running .NET (checked against UCD **16.0.0**), `unicode-properties.json` | Unicode License v3 for the class data |

Unicode versions: `string.Normalize` in .NET 10 uses the operating system's ICU; on the release image (libicu 74) and
on Windows 11 today that is Unicode 15.1. .NET's own character categories (`char.IsLetter`, regex classes) are Unicode
16.0. The tables follow both. If an ICU with newer data arrives, 37 code points that gained a compatibility mapping in
Unicode 16.0 (U+1CCD6 and neighbours) normalize differently in C#; the start-up comparison contains one of them, so
the library is then not used until the tables are regenerated.

After changing an expression in the C# code, regenerate: the library reports the fingerprint of its tables and the
parity tests compare it with the running code.
