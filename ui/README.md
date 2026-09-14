# Clarity frontend

Svelte 5 + TypeScript, scaffolded with Vite. Requires Node.js supported by Vite 8
(Node 22.12+ or 20.19+).

```powershell
cd ui
npm install
npm run check
npm run build
npm run dev
```

The dev server is fixed at `http://127.0.0.1:5173`, with `/api` proxied to
`http://127.0.0.1:5080`, with `changeOrigin: true` for backend Host validation.
Start the backend separately in Development so this
origin is allowed. Production uses same-origin `/api` and builds into `ui/dist`;
the root build script owns copying assets into the backend's `wwwroot`.

## Behavior and safety

- The session token stays in memory, never local storage. Every `/api` request
  includes `X-App-Token`. The initial `/api/session` bootstrap sends an empty
  header because no token exists yet; the backend must exempt session bootstrap
  from token validation.
- Status polling runs at approximately one second during queued/running jobs
  and five seconds when idle. No SSE/live row stream is used. Previous published
  scan results remain visible until a new scan completes.
- Nonempty searches require 3-200 characters; sizes must be finite and
  nonnegative, and an explicit maximum of zero is preserved for empty files.
- Catalog requests contain at most 100 files. Cursor history enables Previous;
  changes to filters reset pagination. Only the visible fixed-height window is
  rendered. Deletion, rename, and selection previews also use windowing.
- Selection is an explicit in-memory ID map, capped at 5,000 files, retained
  across pages, and invalidated by scans and mutations.
- Exact group review requires choosing a keeper before selecting other members.
  Fuzzy results are manual selections with 0–100 similarity scores, never
  probabilities. Candidate matching uses normalized names/tokens, sizes within
  10%, and a minimum score of 85. It is capped and not exhaustive.
- Deletion defaults to Recycle Bin and requires a server-produced immutable
  plan plus the exact confirmation text. Permanent deletion requires choosing
  that mode and typing `DELETE PERMANENTLY`.
  If recycling is unavailable in Recycle Bin mode, Windows requires a separate
  confirmation before permanent deletion; the app never automatically approves
  that warning. Decline the Windows prompt to prevent that fallback. Successful
  user-confirmed fallbacks are noted in job item results.
- Rename supports a single new name or bulk prefix/suffix transformations while
  preserving extensions. The server remains authoritative for filesystem
  validation, collision prevention, and mutation safety.
- Native dialogs provide focus trapping and Escape handling. API errors are
  shown inside the active dialog and as notifications. Loss of status
  connectivity disables mutations.
- CSV uses authenticated fetch and a browser download; no unauthenticated
  export link or arbitrary file preview/execution is used. Export and mutations
  are disabled while a job is active.
- Job details remain available during jobs and after completion. Partial
  failures are labeled "completed with errors"; counters and bounded item pages
  expose errors and warnings. An open job detail updates when its job completes.
  Cloud placeholders/reparse entries are skipped by the backend to avoid
  downloads. Group/browse cap failures surface the server's explicit error.
- Exact groups include zero-byte files; hardlinks have one representative.
  Renames invalidate affected fuzzy suggestions and require a rescan.
