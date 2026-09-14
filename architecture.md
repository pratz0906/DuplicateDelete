# Architecture

[Home](README.md) | [User flow](<user flow.ms>)

This guide describes the implemented application, not a proposed future design.
Duplicate Finder is a **local Windows web app**: a browser provides the interface,
and an ASP.NET Core backend does the filesystem work as the signed-in user.
It is not a cloud service, Windows service, Tauri app, or browser-only scanner.

## 1. System overview

```text
Windows computer
|
+-- Browser: Svelte + TypeScript
|   Folder selection, virtualized results, review dialogs, job progress
|                |
|                | Same-origin HTTP, X-App-Token
|                v
+-- ASP.NET Core / .NET 10: http://127.0.0.1:5080
|   Local-access validation -> API routes -> Job coordinator
|                               |                 |
|                               v                 v
|                         Catalog queries    Background workers
|                               |            /               \
|                               v           v                 v
|                         SQLite WAL     Scan engine      Cleanup engine
|                         + indexes      enumerate/hash   validate/review
|                         + job log      exact/fuzzy      rename/delete
|                                              |               |
|                                              v               v
+-- Local disk: selected folders       Windows Shell Recycle Bin
                                       or validated-handle deletion
```

Files are not uploaded. The browser sends folder paths and selected catalog IDs,
not file contents. SQLite stores metadata, hashes, match relationships, and
operation records rather than copies of the scanned files.

## 2. Components and responsibilities

| Component | Responsibility | Implementation |
| --- | --- | --- |
| Frontend | Folder entry/browser, filtering, pagination, bounded selection, review and confirmation | [App.svelte](ui/src/App.svelte) |
| API client | Local session token, authenticated requests, error messages | [api.ts](ui/src/lib/api.ts) |
| API host | Loopback listener, endpoints, error responses, static frontend assets, export and progress | [Program.cs](src/DuplicateFinder/Program.cs) |
| Local access | Validate loopback client, Host, Origin, and session token; set browser response headers | [LocalAccess.cs](src/DuplicateFinder/LocalAccess.cs) |
| Job coordinator | Serialize scan/rename/delete jobs, track progress and cancellation, persist recovery state | [JobCoordinator.cs](src/DuplicateFinder/JobCoordinator.cs) |
| Scan engine | Stream enumeration, hash equal-size candidates, generate exact and fuzzy matches, publish results | [ScanEngine.cs](src/DuplicateFinder/ScanEngine.cs) |
| Similarity logic | Normalize names, size buckets, edit-distance/token scoring | [Similarity.cs](src/DuplicateFinder/Similarity.cs) |
| Catalog | SQLite schema, indexed queries, snapshots, plans, job/item persistence | [Catalog.cs](src/DuplicateFinder/Catalog.cs) |
| Cleanup engine | Validate plans and keepers, coordinate recycling/permanent deletion, update renamed files | [CleanupEngine.cs](src/DuplicateFinder/CleanupEngine.cs) |
| File safety | Path rules, file identity, metadata validation, filename validation | [FileSafety.cs](src/DuplicateFinder/FileSafety.cs) |
| Native recycling | Execute Windows Shell batches on a dedicated STA thread and collect per-file outcomes | [NativeRecycleBin.cs](src/DuplicateFinder/NativeRecycleBin.cs) |

## 3. Scan and matching pipeline

```text
Explicit folder roots
  -> normalize and collapse overlaps
  -> stream directory enumeration
  -> insert metadata in batches into a staging scan
  -> hash equal-size candidates with bounded workers
  -> assign exact groups
  -> optionally compare indexed fuzzy candidates
  -> publish the completed scan
  -> prune inactive scan data
```

### Enumeration

- Empty selection never implies "scan every drive."
- At most 64 roots are accepted; nested/duplicate roots are collapsed.
- System/dependency folders, linked/reparse entries, cloud placeholders, and the
  app's data directory are excluded. Network/device paths are not supported.
- Metadata is inserted in batches of 256, rather than accumulating the whole
  catalog in application memory.
- Errors are counted and exposed through job details. Detailed scan error
  records are capped at 1,000 to bound exceptionally noisy scans.

### Exact duplicates

Equal size is a candidate filter, not proof. The backend streams the complete
file through SHA-256 and validates identity and metadata. Matching supports
different names/extensions and zero-byte files. Only one representative of each
hard-link identity participates in exact grouping.

### Fuzzy suggestions

The current "intelligence" is deterministic filename/size heuristics, not an LLM:

1. Normalize separators and copy suffixes while retaining meaningful numbers.
2. Find candidates using normalized names/tokens, the same extension, and indexed
   size buckets.
3. Require sizes within 10%; score name edit distance and token similarity along
   with size proximity.
4. Keep scores of at least 85, retaining at most ten outgoing suggestions per file.

Candidate visits have a configurable cap (default 100). This avoids an exhaustive
all-pairs comparison but means some possible matches are missed. A score is
**neither a probability nor proof that content is duplicated**. Text extraction,
perceptual image hashes, semantic matching, and cross-format comparison are not
implemented.

### Publication and cancellation

A new scan is staged separately. Queries continue to read the previous published
catalog until the replacement is ready. Canceling before publication preserves
the old results; publication is the commit point. A canceled scan does not resume
automatically and must be started again.

## 4. Data and query design

The default store is `%LOCALAPPDATA%\DuplicateFinder\catalog.db`, outside the
repository and OneDrive. An instance lock prevents two app servers from using
the same data directory simultaneously.

| Stored data | Purpose |
| --- | --- |
| Settings | Active scan, catalog revision, persistent rescan requirement |
| Files | Paths, names, extension, size, timestamps, identity, hash, exact group |
| Name tokens and size buckets | Bound fuzzy candidate lookups |
| FTS5 trigram index | Indexed substring search across names and paths |
| Similar pairs | Candidate relationships, scores, and explanation text |
| Jobs and job items | Durable state, progress, per-file outcomes/errors |
| Deletion plans | Reviewed selected-file and retained-copy snapshots |

- SQLite WAL allows readers alongside a writer; it does not create unlimited
  concurrent writers. Writes use short transactions and batching where applicable.
- The UI fetches 100-row cursor pages and virtualizes the visible rows.
  The API accepts page sizes of 1-500.
- Filters and sort order are applied server-side. Cursors include a query
  signature and catalog revision; stale cursors are rejected rather than
  silently continuing over changed data.
- Statistics and extension lists are cached by catalog revision.
- CSV export uses the same filters and a consistent read snapshot. The server
  streams it, but the current browser download buffers a Blob.

## 5. Cleanup pipeline and safety boundaries

```text
Select catalog IDs (maximum 5,000)
  -> choose recycle or permanent mode
  -> create immutable, expiring preview plan
  -> explicit confirmation
  -> verify retained exact copies and hold their handles
  -> revalidate selected files; rehash exact duplicates
  -> execute bounded batches
  -> persist each confirmed outcome and update catalog
```

Plans expire after 30 minutes and cannot be reused. Selecting every member of an
affected exact group is rejected. Keeper handles remain protected against writes
and deletion for the cleanup job. Fuzzy-only or unique selections are allowed
with a warning: users are responsible for reviewing those files.

### Recycle Bin

Recycling is the default and requires typing `RECYCLE`. Batches of up to 64 paths
use Windows `IFileOperation` on a dedicated STA thread. The adapter validates
identity before deletion and reports individual confirmed outcomes.

If recycling is unavailable, Windows may show a separate permanent-deletion
warning. The app never automatically approves it. Cancel that native prompt to
keep the file; approved fallback is noted in job details. Recycling is path-based
and is not fully atomic with validation, unlike the permanent-delete handle path.

### Permanent deletion

Permanent mode requires typing `DELETE PERMANENTLY`. The backend opens and
validates a file handle, then marks that handle for deletion. Work is bounded
globally and per volume (default two workers for each limit), using batches of
128. This is irreversible deletion, **not secure erasure**.

### Recovery

Cancellation does not undo completed file operations. Confirmed successes are
reconciled with the catalog. Failed, canceled, or interrupted mutation work can
leave uncertain outcomes; a fresh scan is required before further mutations.
The requirement is persisted, so restarting does not bypass it. Startup marks
unfinished jobs interrupted rather than replaying destructive work.

## 6. API and progress

| API family | Role |
| --- | --- |
| `GET /api/session` | Bootstrap the in-memory local session token |
| `GET /api/drives`, `GET /api/browse` | Discover selectable folders |
| `POST /api/scans` | Queue a scan |
| `GET /api/status`, `GET /api/jobs`, `GET /api/jobs/{id}/items` | Summary, recent jobs, paged outcomes |
| `POST /api/jobs/{id}/cancel` | Request cancellation |
| `GET /api/files`, `GET /api/groups/{id}`, `GET /api/similar/{id}` | Query and review results |
| `POST /api/deletion-plans`, `POST /api/deletion-plans/{id}/execute` | Preview and confirm cleanup |
| `POST /api/rename` | Queue reviewed rename operations |
| `GET /api/export` | Export filtered CSV |
| `GET /api/events` | SSE progress stream available to clients |

Except for bootstrap, API requests require `X-App-Token`. The implemented UI uses
bounded status polling; SSE is available but is not its current transport.

## 7. Performance choices and limits

| Choice | Benefit | Trade-off |
| --- | --- | --- |
| Compiled .NET filesystem backend | Keeps disk work out of browser rendering | Still limited by storage, antivirus, and hashing |
| Equal-size prefilter | Avoids hashing files with unique sizes | Equal-size candidates still require full reads |
| Indexed fuzzy blocking and caps | Avoids quadratic all-pairs work | Non-exhaustive recall |
| Cursor pages and virtualization | Bounds browser arrays and DOM work | Not an all-results-in-memory view |
| Bounded workers and native batches | Limits contention while enabling useful concurrency | More workers are not always faster |
| Safety rehashing | Rejects changed exact duplicates before cleanup | Can dominate cleanup time on large files |

Only one scan or mutation job is active at a time. Lower per-volume deletion
workers to one for HDD testing. Drive letters can share physical storage;
physical-device detection and adaptive scheduling are not implemented.

The target is large catalogs (100,000-1 million files), not a guaranteed
files-per-second rate. See [recorded validation results](README.md#initial-validation-results)
for the synthetic million-row benchmark and its limitations.

## 8. Hosting, privacy, and development

- Production assets are bundled by Vite and served by the same .NET host.
  [build.ps1](build.ps1) publishes to `artifacts\app`;
  [start.ps1](start.ps1) checks readiness and opens the browser.
- The server binds IPv4 loopback, not LAN interfaces. Host/Origin checks and a
  session token restrict cross-origin browser access. There is no permissive CORS.
- This is not isolation from other programs running as the same Windows user.
  Catalogs/logs contain sensitive local paths and should be treated accordingly.
- Development Vite requests proxy to port 5080. Port 5173 origins are allowed
  only when the backend is running in Development mode.
- Worker configuration, launch commands, regression tests, and benchmark commands
  are documented in the [README](README.md).

Incremental hash caching, persistent scan resume, richer content matching, and
saved profiles remain future work. These are not prerequisites hidden behind
the current workflow.
