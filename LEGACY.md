# Legacy PowerShell File Manager & Duplicate Finder

This documents the original implementation, retained for reference. For the new
.NET + Svelte application, see [README.md](README.md).

A full-stack PowerShell + web application that scans your Windows PC for files, detects duplicates using SHA256 hashing, and provides a modern dark-themed UI for browsing, filtering, bulk deleting, and renaming files.

---

## Table of Contents

- [Features](#features)
- [Architecture](#architecture)
- [Prerequisites](#prerequisites)
- [Project Structure](#project-structure)
- [How to Run](#how-to-run)
- [Usage Guide](#usage-guide)
- [API Reference](#api-reference)
- [Data Files](#data-files)
- [Configuration](#configuration)
- [Security](#security)
- [Troubleshooting](#troubleshooting)

---

## Features

- **Folder Selection** — Choose specific folders to scan or scan all drives
- **Real-Time File Streaming** — Files appear in the UI as they are discovered during scanning
- **SHA256 Duplicate Detection** — Two-pass algorithm (size grouping → hash comparison) for efficient dedup
- **Bulk Delete** — Move selected files to Recycle Bin (recoverable)
- **Bulk Rename** — Rename files using prefix, suffix, or find-and-replace patterns
- **Type Filter Dropdown** — Filter by file extension using an auto-populated dropdown
- **Search & Filter** — Search by name/path, filter by extension, min/max file size
- **Sorting** — Click column headers to sort by name, type, size, path, or date
- **Pagination** — Configurable page sizes (50, 100, 250, 500)
- **CSV Export** — Download the full file catalog as a CSV file
- **Auto-Select Duplicates** — Automatically select all but the oldest file in each duplicate group
- **Dark Theme** — GitHub-inspired dark UI

---

## Architecture

```
┌──────────────────────────────────────────────────┐
│          Browser (index.html + app.js)           │
│          Vanilla HTML/CSS/JS — No frameworks     │
└────────────────────┬─────────────────────────────┘
                     │ HTTP (localhost:8080)
┌────────────────────▼─────────────────────────────┐
│       PowerShell HTTP Server (server.ps1)        │
│   • Serves static files (HTML/CSS/JS)            │
│   • REST API for scan, delete, rename, export    │
│   • Manages background scan jobs                 │
└──────────┬────────────────────┬──────────────────┘
           │                    │
  ┌────────▼────────┐   ┌──────▼──────────┐
  │  Scanner Job    │   │   Data Files    │
  │ (scanner.ps1)   │   │                 │
  │ • File enum     │   │ file_data.jsonl │
  │ • SHA256 hash   │   │ scan_progress   │
  │ • Dedup logic   │   │ scan_paths.txt  │
  └─────────────────┘   └─────────────────┘
```

**Data flow:**
1. User selects folders in the UI and clicks "Start Scan"
2. `server.ps1` launches `scanner.ps1` as a background PowerShell job
3. `scanner.ps1` streams discovered files to `file_data.jsonl` in real-time
4. The UI polls `/api/files/stream` every 1.5s to show new files as they appear
5. After enumeration, the scanner performs SHA256-based duplicate detection
6. The final JSONL is rewritten with hash and duplicate group data
7. The UI reloads the full paginated view with duplicate info

---

## Prerequisites

| Requirement | Details |
|---|---|
| **OS** | Windows 10 / 11 / Server 2016+ |
| **PowerShell** | Version 5.1+ (ships with Windows 10+) |
| **Browser** | Any modern browser (Chrome, Edge, Firefox) |
| **.NET Framework** | 4.5+ (ships with Windows 10+) |

**No external modules or packages required.** The application uses only built-in Windows components:

- `System.Net.HttpListener` — HTTP server
- `Shell.Application` COM object — Recycle Bin operations
- `Get-FileHash` cmdlet — SHA256 hashing
- `Get-PSDrive`, `Get-ChildItem` — File system enumeration

---

## Project Structure

```
Windows Duplicate Delete/
├── start.ps1        # Entry point — starts server & opens browser
├── scanner.ps1      # File scanner & duplicate detector
├── server.ps1       # HTTP server & REST API
├── index.html       # Web UI structure
├── app.js           # Client-side JavaScript logic
├── style.css        # Dark theme styling
└── README.md        # This file
```

**Generated at runtime (not checked in):**

| File | Purpose |
|---|---|
| `file_data.jsonl` | Scanned file catalog (one JSON object per line) |
| `scan_progress.json` | Real-time scan progress state |
| `scan_paths.txt` | User-selected folder paths for the current scan |

---

## How to Run

### Quick Start

1. Open **PowerShell** (regular or as Administrator for full drive access)
2. Navigate to the project folder:
   ```powershell
   cd "C:\path\to\Windows Duplicate Delete"
   ```
3. Run the launcher:
   ```powershell
   .\start.ps1
   ```
4. Your browser will automatically open to `http://localhost:8080`

### Manual Start (Alternative)

Start the server directly with a custom port:
```powershell
.\server.ps1 -Port 9090
```
Then open `http://localhost:9090` in your browser.

### Running as Administrator

For full access to scan all drives (including protected directories), right-click PowerShell and select **Run as Administrator** before running `start.ps1`.

### Stopping the Server

Press `Ctrl+C` in the PowerShell window to stop the server.

---

## Usage Guide

### 1. Starting a Scan

1. Click **Start Scan** in the header
2. The **Folder Selection Modal** opens:
   - Click a **drive button** (C:\, D:\, etc.) to browse that drive
   - **Double-click** folders to navigate into them
   - Click **+ Add Current Folder** to add the currently browsed folder
   - Or **paste a path** in the text input and click **Add**
   - Added folders appear in the right panel — click ✕ to remove
   - Leave the list empty to scan **all drives**
3. Click **Start Scan**
4. Files appear in the table in real-time as they are discovered
5. After enumeration, duplicate detection runs automatically (you'll see "Hashing files" progress)
6. When complete, the table reloads with duplicate group information

### 2. Finding Duplicates

1. Click the **Duplicates** tab to see only duplicate files
2. Duplicates are grouped and color-coded (purple/orange alternating groups)
3. Click **Auto-Select Duplicates** to automatically select all but the oldest file in each group
4. Review the selection, then use **Delete Selected** to remove duplicates

### 3. Filtering Files

- **Search** — Type in the search box to filter by file name or path
- **Type dropdown** — Select a file extension from the auto-populated dropdown
- **Min/Max Size** — Enter size in bytes to filter by file size
- Click **Filter** to apply, **Clear** to reset

### 4. Bulk Delete

1. Select files using checkboxes (or **Select All on Page**)
2. Click **Delete Selected**
3. Review the confirmation modal showing files to be deleted
4. Click **Delete** — files are moved to the **Recycle Bin** (recoverable)
5. A results modal shows success/failure for each file

### 5. Bulk Rename

1. Select files using checkboxes
2. Click **Rename Selected**
3. Choose a rename mode:
   - **Add prefix** — Prepend text to the filename
   - **Add suffix** — Append text before the extension
   - **Find & Replace** — Replace text in the filename
4. Preview the first 5 renames in the modal
5. Click **Rename Files** to apply

### 6. Exporting Data

Click **Download CSV** in the header to download the full file catalog as a CSV file with columns: Name, Extension, SizeBytes, FullPath, LastModified, DateCreated, FileHash, DuplicateGroup.

---

## API Reference

All endpoints are served at `http://localhost:8080`.

### Scanning

| Method | Endpoint | Description |
|---|---|---|
| `POST` | `/api/scan/start` | Start a scan. Body: `{ "folders": ["C:\\Users"] }` (empty array = all drives) |
| `GET` | `/api/scan/status` | Get scan progress (phase, fileCount, duplicateGroups, jobState) |
| `GET` | `/api/files/stream?since=N` | Get new files since index N (for real-time updates during scan) |

### Browsing

| Method | Endpoint | Description |
|---|---|---|
| `GET` | `/api/drives` | List available drives with free/used space |
| `GET` | `/api/browse?path=C:\Users` | List subfolders at a path (max 200 results) |

### File Data

| Method | Endpoint | Description |
|---|---|---|
| `GET` | `/api/files?page=1&pageSize=100&sortBy=Name&sortDir=asc&search=&ext=&minSize=0&maxSize=0` | Paginated file list with filtering and sorting |
| `GET` | `/api/duplicates?page=1&pageSize=100` | Paginated duplicate files only |
| `GET` | `/api/export` | Download CSV file of all scanned data |

### File Operations

| Method | Endpoint | Description |
|---|---|---|
| `POST` | `/api/delete` | Delete files. Body: `{ "files": ["C:\\path\\file.txt"] }`. Moves to Recycle Bin. |
| `POST` | `/api/rename` | Rename files. Body: `{ "operations": [{ "oldPath": "...", "newName": "..." }] }` |

### Static Files

| Method | Endpoint | Description |
|---|---|---|
| `GET` | `/` or `/index.html` | Main web UI |
| `GET` | `/*.css`, `/*.js` | Static assets |

---

## Data Files

### file_data.jsonl

One JSON object per line. Each object has:

```json
{
  "Name": "document.pdf",
  "Extension": ".pdf",
  "SizeBytes": 2048576,
  "FullPath": "C:\\Users\\John\\Documents\\document.pdf",
  "LastModified": "2026-03-05 14:20:00",
  "DateCreated": "2026-03-04 10:15:00",
  "FileHash": "A1B2C3D4...",
  "DuplicateGroup": 3
}
```

- `FileHash` — SHA256 hash (populated only for files in size-matched groups)
- `DuplicateGroup` — Group ID (0 = not a duplicate, >0 = belongs to a duplicate group)

### scan_progress.json

Real-time progress state read by the UI:

```json
{
  "phase": "Scanning",
  "currentFolder": "C:\\Users",
  "fileCount": 50000,
  "totalFolders": 5,
  "currentFolderIndex": 2,
  "status": "Scanning C:\\Users - 12000 files",
  "duplicateGroups": 0,
  "duplicateFiles": 0,
  "filesToHash": 0,
  "hashedCount": 0,
  "timestamp": "2026-03-05 14:23:45"
}
```

Phases: `Scanning` → `Detecting Duplicates` → `Hashing` → `Finalizing` → `Complete`

---

## Configuration

| Setting | Default | How to Change |
|---|---|---|
| **Port** | `8080` | Edit `$Port` in `start.ps1` or run `.\server.ps1 -Port 9090` |
| **Excluded Folders** | Windows, Program Files, ProgramData, $Recycle.Bin, etc. | Edit `$ExcludedFolders` array in `scanner.ps1` |
| **Page Size** | 100 | Change in the UI dropdown (50/100/250/500) |

---

## Security

- **Path Traversal Protection** — All file paths are validated via `Test-SafePath()` to reject paths containing `..` or non-rooted paths
- **Recycle Bin Deletion** — Files are moved to Recycle Bin (not permanently deleted), allowing recovery
- **Rename Validation** — New filenames cannot contain `\`, `/`, or `..`; cannot overwrite existing files
- **Local Only** — The server listens on `localhost` only and is not accessible from other machines
- **No External Dependencies** — No npm packages, no downloads, no third-party code

---

## Troubleshooting

### "Could not start listener" error
- The port may be in use. Try a different port: `.\server.ps1 -Port 9090`
- On some systems, you may need to run PowerShell as Administrator

### Scan is slow
- Scanning all drives with many files takes time. Use the folder selection to scan specific directories
- SHA256 hashing is the bottleneck — it only runs on files sharing the same size
- Large drives (>1M files) may take several minutes

### Browser doesn't open
- Manually open `http://localhost:8080` in your browser
- Check the PowerShell window for error messages

### Files not appearing during scan
- Files stream to the UI in real-time, but there may be a 1-2 second delay
- The table switches to full paginated view after scan completes

### "Access denied" on delete/rename
- Some files may be locked by other processes
- System-protected files cannot be modified without Administrator privileges
- Run PowerShell as Administrator for full access

### Scan data is stale
- Each new scan clears the previous data
- The server caches data and reloads when the JSONL file changes
