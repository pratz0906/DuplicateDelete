# server.ps1 — PowerShell HTTP Server for File Manager UI
# Serves static files and REST API for scan, delete, rename operations

param(
    [int]$Port = 8080
)

$ScriptRoot = $PSScriptRoot
$DataFile = Join-Path $ScriptRoot "file_data.jsonl"
$ProgressFile = Join-Path $ScriptRoot "scan_progress.json"
$ScanPathsFile = Join-Path $ScriptRoot "scan_paths.txt"
$ScanJob = $null

# --- Helper Functions ---

function Send-JsonResponse {
    param(
        [System.Net.HttpListenerResponse]$Response,
        [object]$Data,
        [int]$StatusCode = 200
    )
    $json = $Data | ConvertTo-Json -Depth 10 -Compress
    $buffer = [System.Text.Encoding]::UTF8.GetBytes($json)
    $Response.StatusCode = $StatusCode
    $Response.ContentType = "application/json; charset=utf-8"
    $Response.ContentLength64 = $buffer.Length
    $Response.OutputStream.Write($buffer, 0, $buffer.Length)
    $Response.OutputStream.Close()
}

function Send-FileResponse {
    param(
        [System.Net.HttpListenerResponse]$Response,
        [string]$FilePath
    )
    if (-not (Test-Path $FilePath)) {
        $Response.StatusCode = 404
        $buffer = [System.Text.Encoding]::UTF8.GetBytes("Not Found")
        $Response.ContentLength64 = $buffer.Length
        $Response.OutputStream.Write($buffer, 0, $buffer.Length)
        $Response.OutputStream.Close()
        return
    }

    $ext = [System.IO.Path]::GetExtension($FilePath).ToLower()
    $contentType = switch ($ext) {
        ".html" { "text/html; charset=utf-8" }
        ".css"  { "text/css; charset=utf-8" }
        ".js"   { "application/javascript; charset=utf-8" }
        ".json" { "application/json; charset=utf-8" }
        ".png"  { "image/png" }
        ".ico"  { "image/x-icon" }
        default { "application/octet-stream" }
    }

    $bytes = [System.IO.File]::ReadAllBytes($FilePath)
    $Response.StatusCode = 200
    $Response.ContentType = $contentType
    $Response.ContentLength64 = $bytes.Length
    $Response.OutputStream.Write($bytes, 0, $bytes.Length)
    $Response.OutputStream.Close()
}

function Send-ErrorResponse {
    param(
        [System.Net.HttpListenerResponse]$Response,
        [string]$Message,
        [int]$StatusCode = 400
    )
    Send-JsonResponse -Response $Response -Data @{ error = $Message } -StatusCode $StatusCode
}

function Test-SafePath {
    param([string]$Path)
    # Validate the path is a real, rooted path and doesn't contain traversal
    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
    if ($Path.Contains("..")) { return $false }
    if (-not [System.IO.Path]::IsPathRooted($Path)) { return $false }
    return $true
}

function Move-ToRecycleBin {
    param([string]$FilePath)
    $shell = New-Object -ComObject Shell.Application
    $dir = $shell.Namespace((Split-Path $FilePath -Parent))
    $item = $dir.ParseName((Split-Path $FilePath -Leaf))
    if ($null -eq $item) {
        throw "File not found: $FilePath"
    }
    $item.InvokeVerb("delete")
}

# --- JSONL Data Cache ---
$script:CachedData = $null
$script:CachedTimestamp = [datetime]::MinValue
$script:CachedLineCount = 0

function Get-JsonlData {
    param([switch]$ForceReload)
    if (-not (Test-Path $DataFile)) { return @() }

    $fileLastWrite = (Get-Item $DataFile).LastWriteTime
    if ($ForceReload -or $null -eq $script:CachedData -or $fileLastWrite -gt $script:CachedTimestamp) {
        $lines = [System.IO.File]::ReadAllLines($DataFile, [System.Text.Encoding]::UTF8)
        $script:CachedData = [System.Collections.Generic.List[PSCustomObject]]::new()
        foreach ($line in $lines) {
            if ($line.Trim() -ne "") {
                try {
                    $obj = $line | ConvertFrom-Json
                    $script:CachedData.Add($obj)
                } catch {}
            }
        }
        $script:CachedTimestamp = $fileLastWrite
        $script:CachedLineCount = $script:CachedData.Count
        Write-Host "  JSONL reloaded: $($script:CachedData.Count) records" -ForegroundColor DarkGray
    }
    return $script:CachedData
}

function Get-NewFilesSince {
    param([int]$SinceIndex)
    if (-not (Test-Path $DataFile)) { return @(), 0 }
    $lines = [System.IO.File]::ReadAllLines($DataFile, [System.Text.Encoding]::UTF8)
    $total = $lines.Count
    $newFiles = [System.Collections.Generic.List[PSCustomObject]]::new()
    for ($i = $SinceIndex; $i -lt $total; $i++) {
        $line = $lines[$i]
        if ($line.Trim() -ne "") {
            try {
                $obj = $line | ConvertFrom-Json
                $newFiles.Add($obj)
            } catch {}
        }
    }
    return $newFiles, $total
}

# --- Start HTTP Listener ---

$url = "http://localhost:$Port/"
$listener = [System.Net.HttpListener]::new()
$listener.Prefixes.Add($url)

try {
    $listener.Start()
}
catch {
    Write-Host "ERROR: Could not start listener on $url" -ForegroundColor Red
    Write-Host "  $_" -ForegroundColor Red
    Write-Host "  Try running as Administrator, or change the port." -ForegroundColor Yellow
    exit 1
}

Write-Host "=== File Manager Server ===" -ForegroundColor Cyan
Write-Host "Listening on $url" -ForegroundColor Green
Write-Host "Press Ctrl+C to stop.`n" -ForegroundColor Yellow

# --- Request Loop ---

try {
    while ($listener.IsListening) {
        $context = $listener.GetContext()
        $request = $context.Request
        $response = $context.Response

        $method = $request.HttpMethod
        $path = $request.Url.AbsolutePath
        $query = $request.Url.Query

        Write-Host "[$method] $path$query" -ForegroundColor DarkCyan

        try {
            # --- API Routes ---

            if ($path -eq "/api/scan/start" -and $method -eq "POST") {
                # Start a scan as a background job with user-selected folders
                if ($null -ne $ScanJob -and $ScanJob.State -eq "Running") {
                    Send-JsonResponse -Response $response -Data @{ status = "already_running" }
                }
                else {
                    # Read POST body for folder list
                    $body = ""
                    $reader = [System.IO.StreamReader]::new($request.InputStream, $request.ContentEncoding)
                    $body = $reader.ReadToEnd()
                    $reader.Close()

                    $folders = @()
                    if ($body -ne "") {
                        try {
                            $payload = $body | ConvertFrom-Json
                            $folders = @($payload.folders | Where-Object { $_ -ne $null -and $_.Trim() -ne "" })
                        } catch {}
                    }

                    # Write scan paths to file for scanner to read
                    if ($folders.Count -gt 0) {
                        $folders | Set-Content -Path $ScanPathsFile -Encoding UTF8 -Force
                    }
                    elseif (Test-Path $ScanPathsFile) {
                        Remove-Item $ScanPathsFile -Force
                    }

                    # Clear old data file
                    if (Test-Path $DataFile) { Remove-Item $DataFile -Force }

                    $scannerPath = Join-Path $ScriptRoot "scanner.ps1"
                    $ScanJob = Start-Job -ScriptBlock {
                        param($sp, $df, $pf, $spf)
                        & $sp -DataFile $df -ProgressFile $pf -ScanPathsFile $spf
                    } -ArgumentList $scannerPath, $DataFile, $ProgressFile, $ScanPathsFile
                    $script:CachedData = $null
                    Send-JsonResponse -Response $response -Data @{ status = "started"; jobId = $ScanJob.Id; folders = $folders }
                }
            }
            elseif ($path -eq "/api/drives" -and $method -eq "GET") {
                # List available drives for folder picker
                $driveList = @(Get-PSDrive -PSProvider FileSystem | Where-Object {
                    $_.Used -ne $null -or $_.Free -ne $null
                } | ForEach-Object {
                    @{
                        name = $_.Name
                        root = $_.Root
                        freeGB = [math]::Round($_.Free / 1GB, 2)
                        usedGB = [math]::Round($_.Used / 1GB, 2)
                    }
                })
                Send-JsonResponse -Response $response -Data @{ drives = $driveList }
            }
            elseif ($path -eq "/api/browse" -and $method -eq "GET") {
                # Browse subfolders for folder picker
                $params = [System.Web.HttpUtility]::ParseQueryString($request.Url.Query)
                $browsePath = if ($params["path"]) { $params["path"] } else { "" }
                if (-not (Test-SafePath -Path $browsePath) -or -not (Test-Path -LiteralPath $browsePath)) {
                    Send-ErrorResponse -Response $response -Message "Invalid path"
                }
                else {
                    $subFolders = @(Get-ChildItem -Path $browsePath -Directory -Force -ErrorAction SilentlyContinue |
                        Where-Object { -not $_.Attributes.HasFlag([System.IO.FileAttributes]::System) } |
                        Select-Object -First 200 |
                        ForEach-Object { @{ name = $_.Name; path = $_.FullName } })
                    Send-JsonResponse -Response $response -Data @{ folders = $subFolders; parent = (Split-Path $browsePath -Parent) }
                }
            }
            elseif ($path -eq "/api/files/stream" -and $method -eq "GET") {
                # Return new files since a given index (for real-time feed during scan)
                $params = [System.Web.HttpUtility]::ParseQueryString($request.Url.Query)
                $sinceVal = $params["since"]; if (-not $sinceVal) { $sinceVal = "0" }
                $since = [int]$sinceVal
                $newFiles, $currentTotal = Get-NewFilesSince -SinceIndex $since
                Send-JsonResponse -Response $response -Data @{
                    files = @($newFiles)
                    total = $currentTotal
                    since = $since
                }
            }
            elseif ($path -eq "/api/scan/status" -and $method -eq "GET") {
                $progress = @{ phase = "idle"; status = "No scan in progress" }
                if (Test-Path $ProgressFile) {
                    try {
                        $progress = Get-Content -Path $ProgressFile -Raw -Encoding UTF8 | ConvertFrom-Json
                    } catch {}
                }
                if ($null -ne $ScanJob) {
                    $progress | Add-Member -NotePropertyName "jobState" -NotePropertyValue $ScanJob.State.ToString() -Force
                    if ($ScanJob.State -eq "Completed" -or $ScanJob.State -eq "Failed") {
                        $ScanJob | Receive-Job -ErrorAction SilentlyContinue | Out-Null
                        $ScanJob | Remove-Job -Force -ErrorAction SilentlyContinue
                        $ScanJob = $null
                        $script:CachedData = $null
                    }
                } else {
                    $progress | Add-Member -NotePropertyName "jobState" -NotePropertyValue "None" -Force
                }
                Send-JsonResponse -Response $response -Data $progress
            }
            elseif ($path -eq "/api/files" -and $method -eq "GET") {
                $data = Get-JsonlData
                # Parse query params
                $params = [System.Web.HttpUtility]::ParseQueryString($request.Url.Query)
                $page = if ($params["page"]) { [int]$params["page"] } else { 1 }
                $pageSize = if ($params["pageSize"]) { [int]$params["pageSize"] } else { 100 }
                $search = if ($params["search"]) { $params["search"] } else { "" }
                $sortBy = if ($params["sortBy"]) { $params["sortBy"] } else { "Name" }
                $sortDir = if ($params["sortDir"]) { $params["sortDir"] } else { "asc" }
                $extFilter = if ($params["ext"]) { $params["ext"] } else { "" }
                $minSize = if ($params["minSize"]) { [long]$params["minSize"] } else { [long]0 }
                $maxSize = if ($params["maxSize"]) { [long]$params["maxSize"] } else { [long]0 }

                # Filter
                $filtered = $data
                if ($search -ne "") {
                    $searchLower = $search.ToLower()
                    $filtered = $filtered | Where-Object {
                        $_.Name.ToLower().Contains($searchLower) -or
                        $_.FullPath.ToLower().Contains($searchLower)
                    }
                }
                if ($extFilter -ne "") {
                    $extLower = $extFilter.ToLower()
                    if (-not $extLower.StartsWith(".")) { $extLower = ".$extLower" }
                    $filtered = $filtered | Where-Object { $_.Extension.ToLower() -eq $extLower }
                }
                if ($minSize -gt 0) {
                    $filtered = $filtered | Where-Object { [long]$_.SizeBytes -ge $minSize }
                }
                if ($maxSize -gt 0) {
                    $filtered = $filtered | Where-Object { [long]$_.SizeBytes -le $maxSize }
                }

                $filteredArray = @($filtered)
                $totalCount = $filteredArray.Count

                # Sort
                $validSortColumns = @("Name", "Extension", "SizeBytes", "FullPath", "LastModified", "DateCreated")
                if ($sortBy -notin $validSortColumns) { $sortBy = "Name" }

                if ($sortBy -eq "SizeBytes") {
                    if ($sortDir -eq "desc") {
                        $filteredArray = $filteredArray | Sort-Object { [long]$_.$sortBy } -Descending
                    } else {
                        $filteredArray = $filteredArray | Sort-Object { [long]$_.$sortBy }
                    }
                } else {
                    if ($sortDir -eq "desc") {
                        $filteredArray = $filteredArray | Sort-Object -Property $sortBy -Descending
                    } else {
                        $filteredArray = $filteredArray | Sort-Object -Property $sortBy
                    }
                }

                # Paginate
                $skip = ($page - 1) * $pageSize
                $pageData = @($filteredArray | Select-Object -Skip $skip -First $pageSize)

                Send-JsonResponse -Response $response -Data @{
                    files      = $pageData
                    total      = $totalCount
                    page       = $page
                    pageSize   = $pageSize
                    totalPages = [math]::Ceiling($totalCount / $pageSize)
                    extensions = @($data | Select-Object -ExpandProperty Extension -Unique | Where-Object { $_ -ne "" } | Sort-Object)
                }
            }
            elseif ($path -eq "/api/duplicates" -and $method -eq "GET") {
                $data = Get-JsonlData
                $params = [System.Web.HttpUtility]::ParseQueryString($request.Url.Query)
                $page = if ($params["page"]) { [int]$params["page"] } else { 1 }
                $pageSize = if ($params["pageSize"]) { [int]$params["pageSize"] } else { 100 }

                $duplicates = @($data | Where-Object { [int]$_.DuplicateGroup -gt 0 } | Sort-Object { [int]$_.DuplicateGroup }, Name)
                $totalCount = $duplicates.Count

                $skip = ($page - 1) * $pageSize
                $pageData = @($duplicates | Select-Object -Skip $skip -First $pageSize)

                # Get group info
                $groups = $duplicates | Group-Object -Property DuplicateGroup
                $groupCount = $groups.Count

                Send-JsonResponse -Response $response -Data @{
                    files           = $pageData
                    total           = $totalCount
                    page            = $page
                    pageSize        = $pageSize
                    totalPages      = [math]::Ceiling($totalCount / $pageSize)
                    duplicateGroups = $groupCount
                    extensions      = @($data | Select-Object -ExpandProperty Extension -Unique | Where-Object { $_ -ne "" } | Sort-Object)
                }
            }
            elseif ($path -eq "/api/delete" -and $method -eq "POST") {
                $body = ""
                $reader = [System.IO.StreamReader]::new($request.InputStream, $request.ContentEncoding)
                $body = $reader.ReadToEnd()
                $reader.Close()

                $payload = $body | ConvertFrom-Json
                $filePaths = @($payload.files)

                if ($filePaths.Count -eq 0) {
                    Send-ErrorResponse -Response $response -Message "No files specified"
                    continue
                }

                $results = @()
                foreach ($fp in $filePaths) {
                    if (-not (Test-SafePath -Path $fp)) {
                        $results += @{ path = $fp; success = $false; error = "Invalid or unsafe path" }
                        continue
                    }
                    if (-not (Test-Path -LiteralPath $fp)) {
                        $results += @{ path = $fp; success = $false; error = "File not found" }
                        continue
                    }
                    try {
                        Move-ToRecycleBin -FilePath $fp
                        $results += @{ path = $fp; success = $true; error = "" }
                    }
                    catch {
                        $results += @{ path = $fp; success = $false; error = $_.Exception.Message }
                    }
                }

                $successCount = ($results | Where-Object { $_.success }).Count
                $failCount = ($results | Where-Object { -not $_.success }).Count

                # Invalidate cache after deletions
                if ($successCount -gt 0) {
                    $script:CachedData = $null
                }

                Send-JsonResponse -Response $response -Data @{
                    results  = $results
                    deleted  = $successCount
                    failed   = $failCount
                    total    = $results.Count
                }
            }
            elseif ($path -eq "/api/rename" -and $method -eq "POST") {
                $body = ""
                $reader = [System.IO.StreamReader]::new($request.InputStream, $request.ContentEncoding)
                $body = $reader.ReadToEnd()
                $reader.Close()

                $payload = $body | ConvertFrom-Json
                $renameOps = @($payload.operations)

                if ($renameOps.Count -eq 0) {
                    Send-ErrorResponse -Response $response -Message "No rename operations specified"
                    continue
                }

                $results = @()
                foreach ($op in $renameOps) {
                    $oldPath = $op.oldPath
                    $newName = $op.newName

                    if (-not (Test-SafePath -Path $oldPath)) {
                        $results += @{ oldPath = $oldPath; success = $false; error = "Invalid or unsafe path" }
                        continue
                    }
                    if ([string]::IsNullOrWhiteSpace($newName)) {
                        $results += @{ oldPath = $oldPath; success = $false; error = "New name is empty" }
                        continue
                    }
                    # Sanitize new name — no path separators allowed
                    if ($newName.Contains('\') -or $newName.Contains('/') -or $newName.Contains('..')) {
                        $results += @{ oldPath = $oldPath; success = $false; error = "Invalid characters in new name" }
                        continue
                    }
                    if (-not (Test-Path -LiteralPath $oldPath)) {
                        $results += @{ oldPath = $oldPath; success = $false; error = "File not found" }
                        continue
                    }

                    try {
                        $dir = Split-Path $oldPath -Parent
                        $newPath = Join-Path $dir $newName
                        if (Test-Path -LiteralPath $newPath) {
                            $results += @{ oldPath = $oldPath; newPath = $newPath; success = $false; error = "A file with that name already exists" }
                            continue
                        }
                        Rename-Item -LiteralPath $oldPath -NewName $newName -ErrorAction Stop
                        $results += @{ oldPath = $oldPath; newPath = $newPath; success = $true; error = "" }
                    }
                    catch {
                        $results += @{ oldPath = $oldPath; success = $false; error = $_.Exception.Message }
                    }
                }

                $successCount = ($results | Where-Object { $_.success }).Count
                $failCount = ($results | Where-Object { -not $_.success }).Count

                if ($successCount -gt 0) {
                    $script:CachedData = $null
                }

                Send-JsonResponse -Response $response -Data @{
                    results  = $results
                    renamed  = $successCount
                    failed   = $failCount
                    total    = $results.Count
                }
            }
            elseif ($path -eq "/api/export" -and $method -eq "GET") {
                # Generate CSV on-the-fly from JSONL data
                $data = Get-JsonlData
                if ($data.Count -eq 0) {
                    Send-ErrorResponse -Response $response -Message "No data available. Run a scan first." -StatusCode 404
                }
                else {
                    $csvContent = ($data | Select-Object Name, Extension, SizeBytes, FullPath, LastModified, DateCreated, FileHash, DuplicateGroup |
                        ConvertTo-Csv -NoTypeInformation) -join "`r`n"
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes($csvContent)
                    $response.StatusCode = 200
                    $response.ContentType = "text/csv; charset=utf-8"
                    $response.AddHeader("Content-Disposition", "attachment; filename=file_catalog.csv")
                    $response.ContentLength64 = $bytes.Length
                    $response.OutputStream.Write($bytes, 0, $bytes.Length)
                    $response.OutputStream.Close()
                }
            }
            # --- Static File Routes ---
            elseif ($path -eq "/" -or $path -eq "/index.html") {
                Send-FileResponse -Response $response -FilePath (Join-Path $ScriptRoot "index.html")
            }
            elseif ($path -match "^\/([\w\-\.]+\.(css|js|html|png|ico))$") {
                $fileName = $Matches[1]
                Send-FileResponse -Response $response -FilePath (Join-Path $ScriptRoot $fileName)
            }
            else {
                Send-ErrorResponse -Response $response -Message "Not Found" -StatusCode 404
            }
        }
        catch {
            Write-Host "  ERROR: $_" -ForegroundColor Red
            try {
                Send-ErrorResponse -Response $response -Message "Internal server error" -StatusCode 500
            } catch {}
        }
    }
}
finally {
    $listener.Stop()
    $listener.Close()
    Write-Host "`nServer stopped." -ForegroundColor Yellow
}
