# User flow: find, review, and clean up duplicate files

[Home](README.md) | [Architecture](architecture.md)

This guide uses Markdown text in the requested `user flow.ms` file. If your editor
does not render it, select Markdown as the file's language mode or read it as text.
The application's browser title is **Clarity - Local duplicate finder**.

## Quick overview

```text
Launch app
  -> Add folders
  -> Choose whether to include similar-file suggestions
  -> Start scan and inspect warnings
  -> Filter results
  -> Review exact groups or fuzzy suggestions
  -> Select only unwanted files
       +-> Export filtered CSV (does not change files)
       +-> Preview and apply rename
       +-> Preview deletion -> explicitly confirm -> inspect outcomes
  -> Rescan after external changes or uncertain outcomes
```

**Start with a small test folder and keep a separate backup of irreplaceable
files. Nothing is deleted automatically by scanning or opening a review.**

## 1. Build and open the application

Use Windows 10/11 with .NET 10 SDK, a current Node.js LTS supported by Vite,
and a modern browser. Open PowerShell in the repository folder:

```powershell
.\build.ps1
.\start.ps1
```

If already built, run only `.\start.ps1`. The browser opens
`http://127.0.0.1:5080`. Keep the launcher terminal open; Ctrl+C stops the backend.
Run without administrator privileges.

If the port is occupied:

```powershell
.\start.ps1 -Port 5090
```

Use `.\build.ps1 -NoRestore` for subsequent source rebuilds with unchanged
dependencies. The app runs locally; it does not upload your files.

## 2. Select the folders to scan

In **Where to look**:

1. Paste fully qualified folder paths, one per line, into **Folder paths**:

   ```text
   C:\Users\you\Documents
   D:\PhotoArchive
   ```

2. Click **Add paths**. Alternatively, use **Browse...** to navigate drives and
   folders and add a folder.
3. Review the added list. Remove any location you do not want included.
4. Enable **Find similar files too** if you want fuzzy suggestions in addition
   to exact duplicates. Leave it off for exact matching only.

You can select up to 64 roots. Overlapping roots are collapsed by the backend,
so the same subtree is not scanned twice. Empty selection never scans all drives.
Folder selections are not saved profiles; be prepared to add them again after
reloading the browser.

### Locations that are intentionally skipped

Network/device paths, linked/reparse folders and files, system/dependency folders,
and cloud placeholders are not supported for scanning in this release.
Some locally downloaded OneDrive files also have reparse attributes and can be
skipped. The app does not download cloud-only files to compare them.

If your intended files are skipped, review the warnings. For a trial run, use
ordinary local files in a non-linked folder rather than changing permissions or
running the app as administrator.

## 3. Run the scan

Click **Start scan**.

| Phase | What the app is doing |
| --- | --- |
| Enumerating | Recording file paths, sizes, names, and timestamps |
| Hashing | Reading equal-size candidates to compare SHA-256 content hashes |
| Fuzzy matching, if enabled | Comparing bounded filename/size candidates |
| Publishing | Making the completed catalog available for review |

Use **Details / warnings** or **Inspect errors** to investigate skipped files.
The error total can exceed the detailed scan records, which are capped at 1,000.

You can use **Cancel job**. Before publication, cancellation keeps the previous
completed catalog; on the first scan, there may be no results to show.
There is no persistent scan resume: start another scan when ready.

While a job is active, file selection and mutations are paused. You may still
see the previous published results, not a partially completed new catalog.

## 4. Understand the results

| View or summary | Meaning |
| --- | --- |
| All files | The published catalog, not just duplicates |
| Exact duplicates | Equal size and matching full SHA-256 content hash |
| Similar files | Filename/size suggestions requiring your judgment |
| Files indexed | Number of cataloged files |
| Exact groups | Groups containing multiple confirmed content copies |
| Similar pairs | Suggestion relationships, not a count of unique files |
| Redundant space | Estimated logical duplicate bytes, not guaranteed disk space reclaimed |

Use search (3-200 characters), file type, minimum/maximum MB, and sort controls.
Search applies to names and paths. A blank maximum means no upper limit; a
maximum of `0` selects empty files. Fractional MB values are accepted.

**Next** and **Previous** navigate bounded pages. The list only renders visible
rows, so scrolling does not load the entire catalog into the browser.

## 5. Review before selecting

### Exact duplicate groups

1. Open **Exact duplicates**.
2. Click **Exact group** beside a file.
3. Inspect the full paths and timestamps.
4. Choose the radio button for the copy to **keep**.
5. Click **Keep chosen file; select ... others**.

This selects the other members of that group, not every duplicate in the
catalog. The backend rejects a deletion plan that selects all members of an
affected exact group.

Example: `Report.txt` and `Report - Copy.txt` contain identical bytes.
Choose `Report.txt` as the keeper, then review the selected copy before cleanup.
Equal content does not tell you which folder location your other applications
depend on, so the keeper decision is yours.

### Fuzzy suggestions

1. Open **Similar files**.
2. Click **Similar** beside a file.
3. Read each score and explanation; inspect both paths.
4. Select an unwanted candidate only after manually checking it.

For example, `Budget draft.txt` and `Budget drafts.txt` may have similar names
and sizes but different content. A score of 94 does **not** mean a 94% chance
that deleting either is safe.

The app does not currently preview document contents or images. Open files
outside the app to compare them when needed. Fuzzy results are not exhaustive,
and no fuzzy candidate is automatically selected.

### Selection across pages

- Selection is retained as you navigate pages, up to 5,000 files.
- Use **Review selection** to inspect every selected path.
- Use **Clear** to start over. Do not assume a filter change clears earlier
  selections.
- Completed jobs can invalidate selections and previews as catalog data changes.

Unique and fuzzy-only files can also be selected from the catalog. They do not
have the same retained-copy protection as a confirmed exact group, and the
deletion preview warns about them.

## 6. Recycle selected files (recommended)

1. Click **Review deletion...**.
2. Leave **Recycle Bin** selected.
3. Click **Prepare preview**.
4. Inspect the full server-generated path list, count, estimated bytes, and
   warnings. Cancel if anything is unexpected.
5. Type `RECYCLE` exactly.
6. Click **Move to Recycle Bin**.
7. Wait for completion and inspect **Details / warnings** for individual outcomes.

The backend rechecks files and retained exact copies before cleanup. A changed
or locked file may be skipped. Plans expire after 30 minutes and cannot be
reused; create a new preview if requested.

### A separate Windows warning may appear

If a file cannot be recycled, Windows may ask for confirmation before permanent
deletion. The app never automatically approves that warning.

- **Cancel the Windows prompt to retain the file.**
- Approve only if you intentionally accept permanent deletion.
- Check job details for any confirmed permanent-fallback note.
- If the job appears to be waiting, check for a native Windows dialog.

Moving a file into the Recycle Bin does **not** immediately free its disk space.
You can restore recycled files through Windows Recycle Bin. After restoring,
rescan to update the catalog. The app does not automatically empty the bin.

## 7. Permanently delete only when intentional

From **Review deletion...**, choose **Permanently delete (cannot be undone)**,
prepare and inspect the preview, then type:

```text
DELETE PERMANENTLY
```

Execute only after verifying every selected path and your backups. This mode
does not use the Recycle Bin and provides no app undo. It is not secure erasure.
Deletion is bounded and parallel, but exact-duplicate safety rehashing can take
time for large files.

**Cancel job** stops outstanding work at safe boundaries; it does not restore
files already deleted or recycled.

## 8. Rename and export

### Rename

- Use a row's rename button, or select files and choose **Rename...**.
- For one file, enter the new filename including its extension.
- For a multiple-file selection, use the available prefix/suffix controls and
  inspect the generated preview.
- Confirm only after checking the names. Files remain in their existing folders;
  invalid names and destination conflicts are rejected, not overwritten.
- Successful renames update the catalog and remove affected fuzzy suggestions.
  Rescan to recompute those suggestions.

### CSV export

Set the desired category and filters, then choose **Export CSV**. The export
contains matching catalog rows across pages, **not just selected checkboxes or
the visible page**. Export does not change files.

Export is disabled during active jobs. Very large downloads can use substantial
browser memory; narrow the filters if needed.

## 9. Inspect outcomes and recover

Use **Job history** for recent jobs and open a job's details for paged file
outcomes. Do not assume a completed job means every file succeeded: inspect the
error count and any "completed with errors" status.

| Situation | What to do |
| --- | --- |
| File changed, disappeared, or is locked | Close applications using it if appropriate; rescan and review a new plan |
| Scan canceled before publication | Continue reviewing the old catalog or start a new scan |
| Cleanup canceled, failed, or interrupted | Inspect outcomes; complete a fresh scan before further mutations |
| Backend restarted during a job | Review the interrupted job; destructive work is not automatically retried |
| Connection unavailable or token expired | Restart the backend if needed, then use **Reconnect** or reload the page |
| Cursor or plan no longer valid | Refresh results and prepare a new review/preview |
| Fuzzy candidate cap warning | Treat results as incomplete; narrow scan folders or consult configuration guidance |
| No results for a selected location | Check skipped-file warnings, filters, and supported-location rules |

The rescan requirement after uncertain cleanup is persistent; restarting does
not bypass it. The catalog is a snapshot, not a live filesystem watcher.
Rescan after moving, editing, deleting, or restoring files outside the app.

## 10. End the session

Finish or cancel active work, inspect outcomes, and press Ctrl+C in the launcher
terminal. The published catalog and operation history remain in
`%LOCALAPPDATA%\DuplicateFinder` for the next launch. Browser selections and
folder inputs should not be treated as durable saved state.

For configuration and limitations, see the [README](README.md).
For the original PowerShell application, see [legacy documentation](LEGACY.md);
its JSONL catalog is not imported into this replacement.
