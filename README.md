# Duplicate Finder

A local Windows web application: **ASP.NET Core / .NET 10 + Svelte / TypeScript +
SQLite**. The browser reviews results; a loopback-only backend scans and manages
files under the signed-in Windows user. Files are not uploaded to a cloud service.

## Guides

- [Architecture](architecture.md): components, scan and cleanup pipelines, storage,
  performance choices, and safety boundaries.
- [User flow](<user flow.ms>): setup, folder selection, result review, safe cleanup,
  rename/export, and troubleshooting. This guide is Markdown text using the
  requested `.ms` filename.

## Run

Requirements: Windows 10/11, .NET 10 SDK, a current Node.js LTS release supported
by Vite, and Edge/Chrome/Firefox. Run without administrator privileges.

```powershell
.\build.ps1
.\start.ps1
```

The launcher waits for readiness and opens `http://127.0.0.1:5080`. Use
`.\start.ps1 -Port 5090` to choose another port, or `-NoBrowser` to leave the
browser closed. Keep the launcher open; Ctrl+C stops its backend process.

The build checks frontend types, bundles the UI, and publishes the backend and
assets into `artifacts\app`. Rebuild after source changes.
For subsequent builds with unchanged dependencies, use `.\build.ps1 -NoRestore`.

The original scripts are retained, but their generated JSONL catalog is **not**
imported: start a fresh scan in the replacement. To use the original application:

```powershell
.\start.ps1 -Legacy -Port 8080
```

See [legacy documentation](LEGACY.md) for that implementation.

## Workflow

1. Browse or paste one or more local folders. Empty selection never scans all drives.
2. Enable optional fuzzy filename matching and start the background scan.
3. Follow enumeration, hashing, matching, and publishing progress. You can cancel;
   the last completed catalog remains available until a replacement is published.
4. Review All Files, Exact Duplicates, or Fuzzy Matches. Search requires at least
   three characters and uses an indexed substring search. Filters and sorting run
   in SQLite; the browser only retrieves bounded cursor pages.
5. Expand exact groups and choose a retained copy before selecting the others.
   Fuzzy suggestions are never automatically selected.
6. Review a deletion plan. Recycle Bin is the default. Permanent deletion requires
   the explicit confirmation `DELETE PERMANENTLY`.
7. Inspect job outcomes and errors. Successful deletions/renames update the catalog.
   Rename removes affected fuzzy suggestions; rescan to recompute them.

## Matching and safety

- Exact matches use equal size followed by full SHA-256, including empty files.
- Only one representative of a hard-link identity participates in exact groups.
- Redundant-space figures estimate logical file bytes, not guaranteed free space.
  Hard links, compression, and filesystem allocation can change actual savings.
- Fuzzy candidates use normalized names (copy suffixes and separators), shared
  name tokens, the same extension, and size proximity within 10%. Edit-distance
  and token similarity produce a heuristic score; results start at 85.
- A fuzzy score is **not** a probability or evidence of identical content.
  Cross-format matching, extracted document text, perceptual image matching, and
  semantic/LLM comparison are not implemented.
- Candidate searches use indexed size buckets and ID seeks, with a per-file work
  budget and at most ten outgoing suggestions retained per file. Caps are reported
  in job warnings, and fuzzy
  matching is deliberately not exhaustive. Short names with no shared tokens can
  be missed unless their normalized names match.
- Repeated/overlapping roots are collapsed. System/dependency directories are
  excluded before descending. Network/device paths, linked/reparse folders and
  files, and cloud placeholders are excluded to avoid traversing links or
  unexpectedly downloading cloud files. Some hydrated cloud-provider files also
  carry reparse attributes and are therefore skipped.
- File actions operate on catalog IDs and reviewed snapshots, not arbitrary paths.
  Plans expire after 30 minutes and cannot be reused.
- At least one copy in every affected exact group must remain. Its metadata and
  full hash are revalidated and its handle remains protected from writes/deletion
  throughout cleanup. Selected exact duplicates are also rehashed before deletion.
- Permanent deletion uses a validated Windows file handle. It is irreversible
  but **not secure erasure**.
- Recycling uses Windows Shell batches with confirmed per-item outcomes. If a file
  cannot be recycled, Windows may show a separate permanent-deletion warning. The app never automatically
  approves that warning; cancel it to retain the file. Watch for a native Windows
  dialog if a cleanup job appears to be waiting. Moving files to the Recycle Bin does
  **not** immediately free disk space. Restore through Windows Recycle Bin.
- Cancellation stops outstanding work; it does not roll back completed actions.
  On restart, interrupted jobs are marked explicitly and destructive work is not
  retried. An interrupted cleanup requires a fresh scan before further mutations.
  The rescan requirement is persisted; restarting cannot bypass it. Cleanup jobs
  with errors also require a fresh scan because some outcomes may be uncertain.
- Background scans and file-action jobs are serialized to avoid competing for the
  same files/disks. Within a job, hashing has bounded parallelism; permanent
  deletion uses global and per-volume worker limits (both default to two).
  On an HDD, lower `DeleteWorkersPerVolume` to one and benchmark before increasing it.
  Drive letters can share physical storage; physical-device discovery and adaptive
  concurrency are not implemented.

## Architecture

```text
Browser: Svelte + TypeScript, virtualized bounded result windows
          |
          | same-origin HTTP / progress events
          v
ASP.NET Core: validated API, job coordinator, background workers
          |                         |
          v                         v
SQLite WAL catalog          Windows filesystem / Shell adapter
files, search index,         streamed enumeration, bounded hashing,
exact groups, fuzzy pairs,   batch recycling, handle-based deletion
plans and operation log
```

- Metadata ingestion uses batches; file contents are streamed for hashing.
- No all-pairs fuzzy comparison or million-row browser array.
- SQLite uses indexed cursor queries and batched mutation updates.
- Progress is available through `/api/events`; ordinary job/status endpoints also
  support bounded polling.
- The database is stored in `%LOCALAPPDATA%\DuplicateFinder`, outside the repository
  and OneDrive. Only one backend instance can open that data directory at a time.
- Incomplete scans do not overwrite the active catalog. Inactive file catalogs are
  pruned after a completed scan. Jobs and operation logs are retained.
- CSV export streams a consistent database snapshot. Spreadsheet formula-like
  string values are escaped. Long-running exports can retain WAL history until
  their snapshot closes.

### Configuration

Configuration uses the standard .NET configuration providers. For example:

```powershell
Set-Location .\artifacts\app
dotnet .\DuplicateFinder.dll --Port 5080 `
  --App:DataDirectory "$env:LOCALAPPDATA\DuplicateFinder" `
  --App:HashWorkers 2 --App:DeleteWorkers 2 --App:DeleteWorkersPerVolume 2 `
  --App:FuzzyCandidateLimit 100
```

When invoking the DLL directly, run from `artifacts\app` (and use
`dotnet .\DuplicateFinder.dll`) so its web assets are found. Prefer the launcher.
Worker counts accept 1-8; fuzzy candidate limits accept 1-500 candidate visits per file.
More workers are not automatically faster, particularly on HDDs.

### Local access

The server binds only to IPv4 loopback, validates Host/Origin, and requires an
in-memory session token for API access. The UI obtains that token from the
same-origin session endpoint. No remote/LAN access or permissive CORS is enabled.
This protects against browser cross-origin access; it is not an authentication
boundary against other programs already running as your Windows user.

## Development and validation

- [Backend](src/DuplicateFinder)
- [Frontend](ui)
- [Regression tests](tests/DuplicateFinder.Tests)
- [VS Code tasks](.vscode/tasks.json): Build replacement, Build backend, Test backend,
  Start replacement.

```powershell
dotnet test .\tests\DuplicateFinder.Tests\DuplicateFinder.Tests.csproj
```

The tests create isolated temporary fixtures. They never scan personal folders.
Permanent-deletion tests affect only those fixtures; recycle behavior is exercised
with a fake adapter unless a dedicated native check is explicitly run.

To exercise Windows recycling on four newly generated disposable files, including
pre-cancellation and retention of an unselected file:

```powershell
$env:DUPLICATE_FINDER_NATIVE_RECYCLE = '1'
dotnet test .\tests\DuplicateFinder.Tests\DuplicateFinder.Tests.csproj `
  --filter 'Category=NativeRecycle'
Remove-Item Env:\DUPLICATE_FINDER_NATIVE_RECYCLE
```

This leaves the four small `DuplicateFinder-native-smoke-*` fixtures in the
Windows Recycle Bin, intentionally demonstrating recoverable deletion. The test
does not empty the Recycle Bin or modify its existing contents.

An opt-in metadata benchmark seeds one million synthetic SQLite records without
creating or reading a million files:

```powershell
$env:DUPLICATE_FINDER_BENCHMARK = '1'
dotnet test .\tests\DuplicateFinder.Tests\DuplicateFinder.Tests.csproj `
  --filter 'Category=Performance' --logger 'console;verbosity=normal'
Remove-Item Env:\DUPLICATE_FINDER_BENCHMARK
```

This measures indexing and bounded-query behavior, **not** real-disk scan,
hashing, fuzzy throughput, or deletion speed. Those vary with storage, antivirus,
cloud providers, filenames, and file sizes; no fixed throughput is promised.

### Initial validation results

- Release build and Svelte/TypeScript checks passed with no errors or warnings.
- 29 non-performance test cases were verified, including
  batched native recycling, permanent deletion, cancellation, keeper protection,
  stale-file rejection, cursor invalidation, and persistent rescan recovery.
- Synthetic catalog benchmark: 1,000,000 metadata inserts in **5 min 29 sec**;
  twenty warm 100-row first-page queries (alternating name/size sort) took
  **11.2 ms total**. This is a local microbenchmark, not an end-to-end scan or
  browser latency measurement.
- Live browser/API verification used 224 generated files: scan, exact-group keeper
  review, confirmed recycling, fuzzy explanations, filtered CSV, rename, and
  catalog updates worked. The browser rendered **11 rows** of a 100-row page at
  the tested viewport. Host, Origin, and missing-token rejection were checked.
- The production bundle was approximately 82 KB JavaScript (30 KB gzip) plus
  15 KB CSS (4 KB gzip). Native fallback warning interaction was not automated.
- Zero-byte maximums and fractional-MB size filters were verified against the
  final published build in the browser.

For frontend development, run the backend with `ASPNETCORE_ENVIRONMENT=Development`
and use `npm run dev` in `ui`. Vite proxies API requests to port 5080; the backend
allows the localhost port 5173 development Origin only in Development mode.

## Current limits and next steps

- 64 selected roots, 5,000 files per cleanup plan/group review, 100 similar matches
  per details request, and 1,000 folder-browser entries per directory.
- Scan errors are counted fully; detailed scan error records are capped at 1,000.
- Persistent scan resume, incremental hash caching, native USN journal ingestion,
  thumbnail/text previews, saved profiles, and scan-history browsing are future work.
- Safety rehashing can dominate cleanup time for large exact duplicates. Recycling
  is optimized by batching, not by assuming unrestricted Shell parallelism.
- The current browser CSV download buffers a Blob; very large exports can consume
  substantial browser memory despite the server streaming the response.
- Disk contents can change outside the application. Revalidate and rescan after
  external changes; keep separate backups for irreplaceable data.
