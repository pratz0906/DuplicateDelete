# scanner.ps1 — File Scanner & Duplicate Detector
# Scans selected folders, streams files to JSONL in real-time, then detects duplicates via SHA256

param(
    [string]$DataFile = (Join-Path $PSScriptRoot "file_data.jsonl"),
    [string]$ProgressFile = (Join-Path $PSScriptRoot "scan_progress.json"),
    [string]$ScanPathsFile = ""
)

# System folders to exclude (case-insensitive matching)
$ExcludedFolders = @(
    'Windows',
    'Program Files',
    'Program Files (x86)',
    'ProgramData',
    '$Recycle.Bin',
    'System Volume Information',
    'Recovery',
    'Config.Msi',
    'Documents and Settings',
    'MSOCache',
    'PerfLogs'
)

function Write-Progress-File {
    param(
        [string]$Phase,
        [string]$CurrentFolder,
        [int]$FileCount,
        [int]$TotalFolders,
        [int]$CurrentFolderIndex,
        [string]$Status,
        [int]$DuplicateGroups = 0,
        [int]$DuplicateFiles = 0,
        [int]$FilesToHash = 0,
        [int]$HashedCount = 0
    )
    $progress = @{
        phase           = $Phase
        currentFolder   = $CurrentFolder
        fileCount       = $FileCount
        totalFolders    = $TotalFolders
        currentFolderIndex = $CurrentFolderIndex
        status          = $Status
        duplicateGroups = $DuplicateGroups
        duplicateFiles  = $DuplicateFiles
        filesToHash     = $FilesToHash
        hashedCount     = $HashedCount
        timestamp       = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
    }
    $progress | ConvertTo-Json | Set-Content -Path $ProgressFile -Encoding UTF8 -Force
}

function Get-FileHash-Safe {
    param([string]$Path)
    try {
        $hash = Get-FileHash -Path $Path -Algorithm SHA256 -ErrorAction Stop
        return $hash.Hash
    }
    catch {
        return ""
    }
}

# --- Determine scan paths ---

Write-Host "=== File Scanner & Duplicate Detector ===" -ForegroundColor Cyan

$scanPaths = @()
if ($ScanPathsFile -ne "" -and (Test-Path $ScanPathsFile)) {
    $scanPaths = @(Get-Content -Path $ScanPathsFile -Encoding UTF8 | Where-Object { $_.Trim() -ne "" })
    Write-Host "Scan paths from file: $($scanPaths -join ', ')" -ForegroundColor Yellow
}

if ($scanPaths.Count -eq 0) {
    # Default: all drives
    $scanPaths = @(Get-PSDrive -PSProvider FileSystem | Where-Object {
        $_.Used -ne $null -or $_.Free -ne $null
    } | Select-Object -ExpandProperty Root)
    Write-Host "Scanning all drives: $($scanPaths -join ', ')" -ForegroundColor Yellow
}

$totalFolders = $scanPaths.Count

# --- Phase 1: Enumerate files, streaming each to JSONL as discovered ---

# Clear previous data
if (Test-Path $DataFile) { Remove-Item $DataFile -Force }

$stream = [System.IO.StreamWriter]::new($DataFile, $false, [System.Text.Encoding]::UTF8)
$allEntries = [System.Collections.Generic.List[hashtable]]::new()
$totalFileCount = 0
$folderIndex = 0

foreach ($scanPath in $scanPaths) {
    $folderIndex++
    $displayPath = $scanPath.TrimEnd('\')
    Write-Host "`nScanning $displayPath ($folderIndex/$totalFolders)..." -ForegroundColor Green

    Write-Progress-File -Phase "Scanning" -CurrentFolder $displayPath -FileCount $totalFileCount `
        -TotalFolders $totalFolders -CurrentFolderIndex $folderIndex -Status "Scanning $displayPath"

    # Build exclusion paths (only at drive root level)
    $pathRoot = [System.IO.Path]::GetPathRoot($scanPath)
    $exclusionPaths = $ExcludedFolders | ForEach-Object {
        [System.IO.Path]::Combine($pathRoot, $_).ToLower()
    }

    try {
        $files = Get-ChildItem -Path $scanPath -File -Recurse -Force -ErrorAction SilentlyContinue |
            Where-Object {
                $fullPath = $_.FullName.ToLower()
                $isExcluded = $false
                foreach ($ep in $exclusionPaths) {
                    if ($fullPath.StartsWith($ep)) {
                        $isExcluded = $true
                        break
                    }
                }
                -not $isExcluded
            }

        $folderCount = 0
        foreach ($file in $files) {
            $folderCount++
            $totalFileCount++

            $entry = @{
                Name           = $file.Name
                Extension      = $file.Extension
                SizeBytes      = $file.Length
                FullPath       = $file.FullName
                LastModified   = $file.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
                DateCreated    = $file.CreationTime.ToString("yyyy-MM-dd HH:mm:ss")
                FileHash       = ""
                DuplicateGroup = 0
            }

            # Stream to JSONL immediately — UI can see new files in real-time
            $json = $entry | ConvertTo-Json -Compress
            $stream.WriteLine($json)
            $stream.Flush()
            $allEntries.Add($entry)

            if ($folderCount % 5000 -eq 0) {
                Write-Host "  ... $folderCount files in $displayPath ($totalFileCount total)" -ForegroundColor DarkGray
                Write-Progress-File -Phase "Scanning" -CurrentFolder $displayPath -FileCount $totalFileCount `
                    -TotalFolders $totalFolders -CurrentFolderIndex $folderIndex `
                    -Status "Scanning $displayPath - $folderCount files"
            }
        }
        Write-Host "  Found $folderCount files in $displayPath" -ForegroundColor Green
    }
    catch {
        Write-Host "  Error scanning ${displayPath}: $_" -ForegroundColor Red
    }
}

$stream.Close()
Write-Host "`nTotal files found: $totalFileCount" -ForegroundColor Cyan

# --- Phase 2: Duplicate detection (two-pass: size grouping then SHA256) ---

Write-Host "`n--- Phase 2: Detecting duplicates ---" -ForegroundColor Cyan
Write-Progress-File -Phase "Detecting Duplicates" -CurrentFolder "" -FileCount $totalFileCount `
    -TotalFolders $totalFolders -CurrentFolderIndex $totalFolders -Status "Grouping by file size..."

# Group by size — files with unique sizes cannot be duplicates
$sizeGroups = $allEntries | Group-Object { $_["SizeBytes"] } | Where-Object { $_.Count -gt 1 -and $_.Name -ne "0" }

$filesToHash = ($sizeGroups | ForEach-Object { $_.Count } | Measure-Object -Sum).Sum
if ($null -eq $filesToHash) { $filesToHash = 0 }
Write-Host "Files sharing same size (need hashing): $filesToHash" -ForegroundColor Yellow

$hashedCount = 0
$duplicateGroupId = 0
$totalDuplicateFiles = 0

foreach ($group in $sizeGroups) {
    $hashMap = @{}

    foreach ($item in $group.Group) {
        $hashedCount++
        $hash = Get-FileHash-Safe -Path $item["FullPath"]
        if ($hash -ne "") {
            $item["FileHash"] = $hash
            if (-not $hashMap.ContainsKey($hash)) {
                $hashMap[$hash] = [System.Collections.Generic.List[hashtable]]::new()
            }
            $hashMap[$hash].Add($item)
        }

        if ($hashedCount % 1000 -eq 0) {
            Write-Host "  Hashed $hashedCount / $filesToHash files..." -ForegroundColor DarkGray
            Write-Progress-File -Phase "Hashing" -CurrentFolder "" -FileCount $totalFileCount `
                -TotalFolders $totalFolders -CurrentFolderIndex $totalFolders `
                -Status "Hashing files: $hashedCount / $filesToHash" `
                -FilesToHash $filesToHash -HashedCount $hashedCount
        }
    }

    # Assign duplicate group IDs where hash matches
    foreach ($hash in $hashMap.Keys) {
        $matchedFiles = $hashMap[$hash]
        if ($matchedFiles.Count -gt 1) {
            $duplicateGroupId++
            foreach ($f in $matchedFiles) {
                $f["DuplicateGroup"] = $duplicateGroupId
                $totalDuplicateFiles++
            }
        }
    }
}

Write-Host "`nDuplicate detection complete." -ForegroundColor Cyan
Write-Host "  Duplicate groups: $duplicateGroupId" -ForegroundColor Yellow
Write-Host "  Total duplicate files: $totalDuplicateFiles" -ForegroundColor Yellow

# --- Phase 3: Rewrite JSONL with hash/duplicate data ---

Write-Host "`nRewriting JSONL with duplicate info: $DataFile" -ForegroundColor Cyan
Write-Progress-File -Phase "Finalizing" -CurrentFolder "" -FileCount $totalFileCount `
    -TotalFolders $totalFolders -CurrentFolderIndex $totalFolders `
    -Status "Writing final data..." -DuplicateGroups $duplicateGroupId -DuplicateFiles $totalDuplicateFiles

$stream = [System.IO.StreamWriter]::new($DataFile, $false, [System.Text.Encoding]::UTF8)
foreach ($entry in $allEntries) {
    $json = $entry | ConvertTo-Json -Compress
    $stream.WriteLine($json)
}
$stream.Close()

Write-Progress-File -Phase "Complete" -CurrentFolder "" -FileCount $totalFileCount `
    -TotalFolders $totalFolders -CurrentFolderIndex $totalFolders `
    -Status "Scan complete" -DuplicateGroups $duplicateGroupId -DuplicateFiles $totalDuplicateFiles

Write-Host "`n=== Scan Complete ===" -ForegroundColor Green
Write-Host "  Total files cataloged: $totalFileCount"
Write-Host "  Duplicate groups: $duplicateGroupId"
Write-Host "  Duplicate files: $totalDuplicateFiles"
Write-Host "  Data saved to: $DataFile"
