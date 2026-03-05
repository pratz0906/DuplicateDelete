// app.js — Client-side logic for File Manager & Duplicate Finder

// === State ===
let currentTab = 'all';
let currentPage = 1;
let totalPages = 0;
let pageSize = 100;
let currentSort = 'Name';
let currentSortDir = 'asc';
let selectedFiles = new Set();
let currentFiles = [];
let scanPollInterval = null;
let streamPollInterval = null;
let streamIndex = 0;
let selectedFolders = [];
let currentBrowsePath = '';

// === Initialization ===
document.addEventListener('DOMContentLoaded', () => {
    loadFiles();
    setupRenameRadios();
    // Check if a scan is already running
    checkScanStatus();

    // Enter key triggers filter
    document.getElementById('search-input').addEventListener('keydown', (e) => {
        if (e.key === 'Enter') applyFilters();
    });
});

// === API Helpers ===
async function api(endpoint, options = {}) {
    const resp = await fetch(endpoint, options);
    if (!resp.ok) {
        const err = await resp.json().catch(() => ({ error: resp.statusText }));
        throw new Error(err.error || 'Request failed');
    }
    return resp.json();
}

// === Tab Switching ===
function switchTab(tab) {
    currentTab = tab;
    currentPage = 1;
    selectedFiles.clear();
    updateSelectionUI();

    document.querySelectorAll('.tab').forEach(t => t.classList.remove('active'));
    document.querySelector(`.tab[data-tab="${tab}"]`).classList.add('active');

    const groupHeader = document.getElementById('col-group-header');
    const autoSelectBtn = document.getElementById('btn-auto-select-dupes');

    if (tab === 'duplicates') {
        groupHeader.style.display = '';
        autoSelectBtn.style.display = '';
    } else {
        groupHeader.style.display = 'none';
        autoSelectBtn.style.display = 'none';
    }

    loadFiles();
}

// === Load Files ===
async function loadFiles() {
    const endpoint = currentTab === 'duplicates' ? '/api/duplicates' : '/api/files';
    const params = new URLSearchParams({
        page: currentPage,
        pageSize: pageSize,
        sortBy: currentSort,
        sortDir: currentSortDir,
    });

    const search = document.getElementById('search-input').value.trim();
    const ext = document.getElementById('ext-filter').value;
    const minSize = document.getElementById('min-size').value.trim();
    const maxSize = document.getElementById('max-size').value.trim();

    if (search) params.set('search', search);
    if (ext) params.set('ext', ext);
    if (minSize) params.set('minSize', minSize);
    if (maxSize) params.set('maxSize', maxSize);

    try {
        const data = await api(`${endpoint}?${params}`);
        currentFiles = data.files || [];
        totalPages = data.totalPages || 0;
        renderTable(currentFiles);
        renderPagination(data);
        // Populate type filter dropdown from discovered extensions
        if (data.extensions) {
            populateTypeFilter(data.extensions);
        }
    } catch (err) {
        showToast('Failed to load files: ' + err.message, 'error');
        renderEmptyTable('Failed to load data. Is a scan complete?');
    }
}

function populateTypeFilter(extensions) {
    const select = document.getElementById('ext-filter');
    const currentValue = select.value;
    // Only repopulate if options changed
    if (select.dataset.populated === 'true' && select.options.length > 1) {
        return;
    }
    select.innerHTML = '<option value="">All Types</option>';
    extensions.sort();
    for (const ext of extensions) {
        const opt = document.createElement('option');
        opt.value = ext;
        opt.textContent = ext;
        select.appendChild(opt);
    }
    select.value = currentValue;
    select.dataset.populated = 'true';
}

// === Render Table ===
function renderTable(files) {
    const tbody = document.getElementById('file-tbody');
    const isDupeTab = currentTab === 'duplicates';

    if (!files || files.length === 0) {
        renderEmptyTable(isDupeTab ? 'No duplicates found.' : 'No files found. Run a scan or adjust filters.');
        return;
    }

    let html = '';
    let lastGroup = null;

    for (const file of files) {
        const isSelected = selectedFiles.has(file.FullPath);
        const group = parseInt(file.DuplicateGroup) || 0;
        let rowClass = isSelected ? 'selected' : '';

        if (isDupeTab && group > 0) {
            rowClass += group % 2 === 0 ? ' dup-group-even' : ' dup-group-odd';
            if (lastGroup !== null && lastGroup !== group) {
                rowClass += ' group-separator';
            }
            lastGroup = group;
        }

        html += `<tr class="${rowClass}" data-path="${escapeAttr(file.FullPath)}">
            <td class="col-check">
                <input type="checkbox" ${isSelected ? 'checked' : ''}
                    onchange="toggleFileSelect('${escapeJs(file.FullPath)}', this.checked)" />
            </td>
            <td class="col-name" title="${escapeAttr(file.Name)}">${escapeHtml(file.Name)}</td>
            <td class="col-ext">${escapeHtml(file.Extension)}</td>
            <td class="col-size" title="${parseInt(file.SizeBytes).toLocaleString()} bytes">${formatSize(file.SizeBytes)}</td>
            <td class="col-path" title="${escapeAttr(file.FullPath)}">${escapeHtml(file.FullPath)}</td>
            <td class="col-date">${escapeHtml(file.LastModified)}</td>
            <td class="col-date">${escapeHtml(file.DateCreated)}</td>
            ${isDupeTab ? `<td class="col-group">${group > 0 ? group : ''}</td>` : ''}
        </tr>`;
    }

    tbody.innerHTML = html;
    updateHeaderCheckbox();
}

function renderEmptyTable(message) {
    const colspan = currentTab === 'duplicates' ? 8 : 7;
    document.getElementById('file-tbody').innerHTML =
        `<tr><td colspan="${colspan}" class="empty-state">${escapeHtml(message)}</td></tr>`;
}

// === Pagination ===
function renderPagination(data) {
    const total = data.total || 0;
    totalPages = data.totalPages || 0;
    currentPage = data.page || 1;

    document.getElementById('page-info-text').textContent =
        `Page ${currentPage} of ${totalPages} (${total.toLocaleString()} files)`;

    document.getElementById('btn-first').disabled = currentPage <= 1;
    document.getElementById('btn-prev').disabled = currentPage <= 1;
    document.getElementById('btn-next').disabled = currentPage >= totalPages;
    document.getElementById('btn-last').disabled = currentPage >= totalPages;

    // Page number buttons
    const container = document.getElementById('page-numbers');
    let html = '';
    const maxButtons = 7;
    let start = Math.max(1, currentPage - Math.floor(maxButtons / 2));
    let end = Math.min(totalPages, start + maxButtons - 1);
    if (end - start < maxButtons - 1) {
        start = Math.max(1, end - maxButtons + 1);
    }

    for (let i = start; i <= end; i++) {
        html += `<button class="${i === currentPage ? 'active' : ''}" onclick="goToPage(${i})">${i}</button>`;
    }
    container.innerHTML = html;
}

function goToPage(page) {
    if (page < 1 || page > totalPages) return;
    currentPage = page;
    loadFiles();
    window.scrollTo({ top: 0, behavior: 'smooth' });
}

function changePageSize(size) {
    pageSize = parseInt(size);
    currentPage = 1;
    loadFiles();
}

// === Sorting ===
function sortBy(column) {
    if (currentSort === column) {
        currentSortDir = currentSortDir === 'asc' ? 'desc' : 'asc';
    } else {
        currentSort = column;
        currentSortDir = 'asc';
    }

    // Update sort arrows
    document.querySelectorAll('th.sortable').forEach(th => {
        th.classList.remove('sort-asc', 'sort-desc');
        if (th.dataset.sort === currentSort) {
            th.classList.add(currentSortDir === 'asc' ? 'sort-asc' : 'sort-desc');
        }
    });

    currentPage = 1;
    loadFiles();
}

// === Filters ===
function applyFilters() {
    currentPage = 1;
    loadFiles();
}

function clearFilters() {
    document.getElementById('search-input').value = '';
    document.getElementById('ext-filter').value = '';
    document.getElementById('min-size').value = '';
    document.getElementById('max-size').value = '';
    currentPage = 1;
    loadFiles();
}

// Trigger filter when type dropdown changes
document.addEventListener('DOMContentLoaded', () => {
    document.getElementById('ext-filter').addEventListener('change', () => {
        currentPage = 1;
        loadFiles();
    });
});

// === Selection ===
function toggleFileSelect(path, checked) {
    if (checked) {
        selectedFiles.add(path);
    } else {
        selectedFiles.delete(path);
    }
    updateSelectionUI();
    updateRowHighlight(path, checked);
}

function toggleSelectAll() {
    const allChecked = currentFiles.every(f => selectedFiles.has(f.FullPath));

    for (const file of currentFiles) {
        if (allChecked) {
            selectedFiles.delete(file.FullPath);
        } else {
            selectedFiles.add(file.FullPath);
        }
    }

    renderTable(currentFiles);
    updateSelectionUI();
}

function updateSelectionUI() {
    const count = selectedFiles.size;
    document.getElementById('selection-count').textContent = `${count} file${count !== 1 ? 's' : ''} selected`;
    document.getElementById('btn-bulk-delete').disabled = count === 0;
    document.getElementById('btn-bulk-rename').disabled = count === 0;
    updateHeaderCheckbox();
}

function updateHeaderCheckbox() {
    const headerCheck = document.getElementById('header-check');
    if (currentFiles.length === 0) {
        headerCheck.checked = false;
        headerCheck.indeterminate = false;
        return;
    }
    const allChecked = currentFiles.every(f => selectedFiles.has(f.FullPath));
    const someChecked = currentFiles.some(f => selectedFiles.has(f.FullPath));
    headerCheck.checked = allChecked;
    headerCheck.indeterminate = someChecked && !allChecked;
}

function updateRowHighlight(path, selected) {
    const row = document.querySelector(`tr[data-path="${CSS.escape(path)}"]`);
    if (row) {
        row.classList.toggle('selected', selected);
    }
}

// Auto-select duplicates: for each group, select all except the first (oldest) file
function autoSelectDuplicates() {
    const groups = {};
    for (const file of currentFiles) {
        const g = parseInt(file.DuplicateGroup) || 0;
        if (g <= 0) continue;
        if (!groups[g]) groups[g] = [];
        groups[g].push(file);
    }

    for (const gid of Object.keys(groups)) {
        const files = groups[gid];
        // Keep the oldest file (earliest DateCreated), select the rest
        files.sort((a, b) => a.DateCreated.localeCompare(b.DateCreated));
        for (let i = 1; i < files.length; i++) {
            selectedFiles.add(files[i].FullPath);
        }
    }

    renderTable(currentFiles);
    updateSelectionUI();
    showToast(`Auto-selected duplicates (keeping oldest in each group)`, 'info');
}

// === Scan ===
async function startScan() {
    // Open folder selection modal instead of starting scan directly
    selectedFolders = [];
    renderSelectedFolders();
    await loadDrives();
    document.getElementById('folder-modal').classList.remove('hidden');
}

async function loadDrives() {
    try {
        const data = await api('/api/drives');
        const container = document.getElementById('folder-drives');
        container.innerHTML = (data.drives || []).map(d =>
            `<button class="btn btn-sm btn-ghost drive-btn" onclick="browseDrive('${escapeJs(d.root)}')" title="${d.usedGB} GB used, ${d.freeGB} GB free">
                ${escapeHtml(d.name)}:\\
            </button>`
        ).join('');
    } catch (err) {
        showToast('Failed to load drives: ' + err.message, 'error');
    }
}

async function browseDrive(root) {
    currentBrowsePath = root;
    document.getElementById('folder-current-path').textContent = root;
    await loadSubFolders(root);
}

async function loadSubFolders(path) {
    try {
        const data = await api(`/api/browse?path=${encodeURIComponent(path)}`);
        const container = document.getElementById('folder-list');
        const folders = data.folders || [];
        if (folders.length === 0) {
            container.innerHTML = '<div class="empty-state-sm">No subfolders</div>';
        } else {
            container.innerHTML = folders.map(f =>
                `<div class="folder-item" ondblclick="navigateFolder('${escapeJs(f.path)}')">
                    <span class="folder-icon">&#128193;</span>
                    <span class="folder-name" title="${escapeAttr(f.path)}">${escapeHtml(f.name)}</span>
                    <button class="btn btn-sm btn-ghost" onclick="event.stopPropagation(); addSpecificFolder('${escapeJs(f.path)}')">+</button>
                </div>`
            ).join('');
        }
        currentBrowsePath = path;
        document.getElementById('folder-current-path').textContent = path;
    } catch (err) {
        showToast('Failed to browse folder: ' + err.message, 'error');
    }
}

function navigateFolder(path) {
    loadSubFolders(path);
}

function folderBrowseUp() {
    if (!currentBrowsePath) return;
    // Go up one level
    const parent = currentBrowsePath.replace(/\\[^\\]+\\?$/, '');
    if (parent && parent !== currentBrowsePath) {
        loadSubFolders(parent.endsWith('\\') ? parent : parent + '\\');
    }
}

function addCurrentFolder() {
    if (currentBrowsePath && !selectedFolders.includes(currentBrowsePath)) {
        selectedFolders.push(currentBrowsePath);
        renderSelectedFolders();
    }
}

function addSpecificFolder(path) {
    if (path && !selectedFolders.includes(path)) {
        selectedFolders.push(path);
        renderSelectedFolders();
    }
}

function addManualFolder() {
    const input = document.getElementById('folder-manual-input');
    const path = input.value.trim();
    if (path && !selectedFolders.includes(path)) {
        selectedFolders.push(path);
        renderSelectedFolders();
        input.value = '';
    }
}

function removeSelectedFolder(index) {
    selectedFolders.splice(index, 1);
    renderSelectedFolders();
}

function renderSelectedFolders() {
    const list = document.getElementById('selected-folder-list');
    const count = document.getElementById('selected-folder-count');
    count.textContent = `(${selectedFolders.length})`;

    if (selectedFolders.length === 0) {
        list.innerHTML = '<li class="empty-state-sm">No folders selected — will scan all drives</li>';
        return;
    }
    list.innerHTML = selectedFolders.map((f, i) =>
        `<li>
            <span class="folder-path-text">${escapeHtml(f)}</span>
            <button class="btn btn-sm btn-ghost btn-remove-folder" onclick="removeSelectedFolder(${i})">&#10005;</button>
        </li>`
    ).join('');
}

function closeFolderModal() {
    document.getElementById('folder-modal').classList.add('hidden');
}

async function startScanWithFolders() {
    closeFolderModal();
    try {
        const data = await api('/api/scan/start', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ folders: selectedFolders }),
        });
        if (data.status === 'already_running') {
            showToast('Scan is already running', 'info');
        } else {
            showToast('Scan started!', 'success');
            // Clear existing table data for fresh scan
            currentFiles = [];
            renderTable([]);
        }
        document.getElementById('scan-banner').classList.remove('hidden');
        document.getElementById('btn-scan').disabled = true;
        streamIndex = 0;
        startScanPolling();
        startStreamPolling();
    } catch (err) {
        showToast('Failed to start scan: ' + err.message, 'error');
    }
}

function startScanPolling() {
    if (scanPollInterval) clearInterval(scanPollInterval);
    scanPollInterval = setInterval(pollScanStatus, 2000);
}

function startStreamPolling() {
    if (streamPollInterval) clearInterval(streamPollInterval);
    streamPollInterval = setInterval(pollNewFiles, 1500);
}

async function pollNewFiles() {
    try {
        const data = await api(`/api/files/stream?since=${streamIndex}`);
        const newFiles = data.files || [];
        if (newFiles.length > 0) {
            streamIndex = data.total;
            // During scanning, append new files to the live feed table
            appendFilesToTable(newFiles);
        }
    } catch {}
}

function appendFilesToTable(files) {
    const tbody = document.getElementById('file-tbody');
    // If the only row is the "no data" empty state, clear it
    if (tbody.querySelector('.empty-state')) {
        tbody.innerHTML = '';
    }

    for (const file of files) {
        currentFiles.push(file);
        const tr = document.createElement('tr');
        tr.setAttribute('data-path', file.FullPath || '');
        tr.innerHTML = `
            <td class="col-check">
                <input type="checkbox" onchange="toggleFileSelect('${escapeJs(file.FullPath)}', this.checked)" />
            </td>
            <td class="col-name" title="${escapeAttr(file.Name)}">${escapeHtml(file.Name)}</td>
            <td class="col-ext">${escapeHtml(file.Extension)}</td>
            <td class="col-size" title="${parseInt(file.SizeBytes).toLocaleString()} bytes">${formatSize(file.SizeBytes)}</td>
            <td class="col-path" title="${escapeAttr(file.FullPath)}">${escapeHtml(file.FullPath)}</td>
            <td class="col-date">${escapeHtml(file.LastModified)}</td>
            <td class="col-date">${escapeHtml(file.DateCreated)}</td>`;
        tbody.appendChild(tr);
    }

    // Update live counter
    document.getElementById('page-info-text').textContent =
        `${currentFiles.length.toLocaleString()} files found (scanning...)`;
}

async function checkScanStatus() {
    try {
        const status = await api('/api/scan/status');
        if (status.phase && status.phase !== 'idle' && status.phase !== 'Complete') {
            document.getElementById('scan-banner').classList.remove('hidden');
            document.getElementById('btn-scan').disabled = true;
            startScanPolling();
            updateScanBanner(status);
        }
    } catch {}
}

async function pollScanStatus() {
    try {
        const status = await api('/api/scan/status');
        updateScanBanner(status);

        if (status.phase === 'Complete' || status.jobState === 'Completed' || status.jobState === 'None') {
            clearInterval(scanPollInterval);
            scanPollInterval = null;
            if (streamPollInterval) {
                clearInterval(streamPollInterval);
                streamPollInterval = null;
            }
            document.getElementById('btn-scan').disabled = false;

            if (status.phase === 'Complete') {
                showToast(`Scan complete! ${status.fileCount?.toLocaleString() || 0} files, ${status.duplicateGroups || 0} duplicate groups`, 'success');
                setTimeout(() => {
                    document.getElementById('scan-banner').classList.add('hidden');
                    // Reload full paginated view with final data (including duplicate info)
                    currentPage = 1;
                    loadFiles();
                }, 3000);
            }
        }
    } catch (err) {
        // Silently retry
    }
}

function updateScanBanner(status) {
    const statusText = document.getElementById('scan-status-text');
    const detail = document.getElementById('scan-detail');
    const fill = document.getElementById('progress-fill');

    statusText.textContent = status.status || status.phase || 'Working...';

    let progress = 0;
    if (status.phase === 'Scanning' && status.totalFolders > 0) {
        progress = ((status.currentFolderIndex - 1) / status.totalFolders) * 50;
        detail.textContent = `Folder ${status.currentFolderIndex}/${status.totalFolders} | ${(status.fileCount || 0).toLocaleString()} files found`;
    } else if (status.phase === 'Hashing' || status.phase === 'Detecting Duplicates') {
        const hashProgress = status.filesToHash > 0 ? (status.hashedCount / status.filesToHash) : 0.5;
        progress = 50 + 40 * hashProgress;
        detail.textContent = `${(status.fileCount || 0).toLocaleString()} files | Hashing: ${(status.hashedCount || 0).toLocaleString()} / ${(status.filesToHash || 0).toLocaleString()}`;
    } else if (status.phase === 'Finalizing') {
        progress = 95;
        detail.textContent = 'Writing final data...';
    } else if (status.phase === 'Complete') {
        progress = 100;
        detail.textContent = `${(status.fileCount || 0).toLocaleString()} files | ${status.duplicateGroups || 0} duplicate groups | ${status.duplicateFiles || 0} duplicate files`;
    } else {
        detail.textContent = status.status || '';
    }

    fill.style.width = progress + '%';
}

// === Bulk Delete ===
function bulkDelete() {
    if (selectedFiles.size === 0) return;

    const list = document.getElementById('delete-preview-list');
    const paths = Array.from(selectedFiles);

    document.getElementById('delete-count').textContent = paths.length;

    // Show first 20 files in preview
    const preview = paths.slice(0, 20);
    list.innerHTML = preview.map(p => `<li>${escapeHtml(p)}</li>`).join('');
    if (paths.length > 20) {
        list.innerHTML += `<li>... and ${paths.length - 20} more</li>`;
    }

    document.getElementById('delete-modal').classList.remove('hidden');
}

function closeDeleteModal() {
    document.getElementById('delete-modal').classList.add('hidden');
}

async function confirmDelete() {
    closeDeleteModal();
    const paths = Array.from(selectedFiles);

    showToast(`Deleting ${paths.length} files...`, 'info');

    try {
        const data = await api('/api/delete', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ files: paths }),
        });

        showResults('Delete Results', data.results, data.deleted, data.failed, 'deleted');

        // Remove successfully deleted files from selection
        for (const r of data.results) {
            if (r.success) selectedFiles.delete(r.path);
        }
        updateSelectionUI();
        loadFiles();
    } catch (err) {
        showToast('Delete failed: ' + err.message, 'error');
    }
}

// === Bulk Rename ===
function openRenameModal() {
    if (selectedFiles.size === 0) return;
    document.getElementById('rename-count').textContent = selectedFiles.size;
    updateRenamePreview();
    document.getElementById('rename-modal').classList.remove('hidden');
}

function closeRenameModal() {
    document.getElementById('rename-modal').classList.add('hidden');
}

function setupRenameRadios() {
    document.querySelectorAll('input[name="rename-mode"]').forEach(radio => {
        radio.addEventListener('change', () => {
            document.getElementById('rename-prefix-input').classList.toggle('hidden', radio.value !== 'prefix');
            document.getElementById('rename-suffix-input').classList.toggle('hidden', radio.value !== 'suffix');
            document.getElementById('rename-replace-input').classList.toggle('hidden', radio.value !== 'replace');
            updateRenamePreview();
        });
    });

    // Update preview on input change
    ['rename-prefix', 'rename-suffix', 'rename-find', 'rename-replace-with'].forEach(id => {
        const el = document.getElementById(id);
        if (el) el.addEventListener('input', updateRenamePreview);
    });
}

function computeNewName(fileName, mode) {
    const ext = fileName.lastIndexOf('.') > 0 ? fileName.substring(fileName.lastIndexOf('.')) : '';
    const baseName = ext ? fileName.substring(0, fileName.lastIndexOf('.')) : fileName;

    switch (mode) {
        case 'prefix': {
            const prefix = document.getElementById('rename-prefix').value;
            return prefix + fileName;
        }
        case 'suffix': {
            const suffix = document.getElementById('rename-suffix').value;
            return baseName + suffix + ext;
        }
        case 'replace': {
            const find = document.getElementById('rename-find').value;
            const replaceWith = document.getElementById('rename-replace-with').value;
            if (!find) return fileName;
            return fileName.split(find).join(replaceWith);
        }
        default:
            return fileName;
    }
}

function updateRenamePreview() {
    const mode = document.querySelector('input[name="rename-mode"]:checked').value;
    const paths = Array.from(selectedFiles).slice(0, 5);
    const list = document.getElementById('rename-preview-list');

    if (paths.length === 0) {
        list.innerHTML = '<li>No files selected</li>';
        return;
    }

    list.innerHTML = paths.map(p => {
        const oldName = p.split('\\').pop();
        const newName = computeNewName(oldName, mode);
        return `<li>
            <span class="old-name">${escapeHtml(oldName)}</span>
            &rarr;
            <span class="new-name">${escapeHtml(newName)}</span>
        </li>`;
    }).join('');
}

async function executeRename() {
    const mode = document.querySelector('input[name="rename-mode"]:checked').value;
    const paths = Array.from(selectedFiles);

    const operations = paths.map(p => {
        const oldName = p.split('\\').pop();
        const newName = computeNewName(oldName, mode);
        return { oldPath: p, newName: newName };
    });

    // Validate — don't proceed if no actual changes
    const hasChanges = operations.some(op => op.newName !== op.oldPath.split('\\').pop());
    if (!hasChanges) {
        showToast('No rename changes to apply', 'info');
        return;
    }

    closeRenameModal();
    showToast(`Renaming ${operations.length} files...`, 'info');

    try {
        const data = await api('/api/rename', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ operations }),
        });

        showResults('Rename Results', data.results, data.renamed, data.failed, 'renamed');

        // Clear selection and reload
        selectedFiles.clear();
        updateSelectionUI();
        loadFiles();
    } catch (err) {
        showToast('Rename failed: ' + err.message, 'error');
    }
}

// === Results Modal ===
function showResults(title, results, successCount, failCount, verb) {
    document.getElementById('results-title').textContent = title;
    document.getElementById('results-summary').innerHTML =
        `<span class="success-count">${successCount} ${verb}</span> | <span class="fail-count">${failCount} failed</span>`;

    const list = document.getElementById('results-list');
    list.innerHTML = results.slice(0, 50).map(r => {
        const path = r.path || r.oldPath || '';
        const fileName = path.split('\\').pop();
        if (r.success) {
            return `<li><span class="result-success">&#10003;</span> ${escapeHtml(fileName)}</li>`;
        } else {
            return `<li><span class="result-fail">&#10007;</span> ${escapeHtml(fileName)} — ${escapeHtml(r.error)}</li>`;
        }
    }).join('');

    if (results.length > 50) {
        list.innerHTML += `<li>... and ${results.length - 50} more</li>`;
    }

    document.getElementById('results-modal').classList.remove('hidden');
}

function closeResultsModal() {
    document.getElementById('results-modal').classList.add('hidden');
}

// === Export CSV ===
function exportCsv() {
    window.location.href = '/api/export';
}

// === Toast Notifications ===
function showToast(message, type = 'info') {
    const toast = document.getElementById('toast');
    toast.textContent = message;
    toast.className = `toast ${type}`;

    // Auto-hide after 4 seconds
    setTimeout(() => {
        toast.classList.add('hidden');
    }, 4000);
}

// === Utility Functions ===
function formatSize(bytes) {
    bytes = parseInt(bytes) || 0;
    if (bytes === 0) return '0 B';
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    const i = Math.floor(Math.log(bytes) / Math.log(1024));
    const size = (bytes / Math.pow(1024, i)).toFixed(i === 0 ? 0 : 1);
    return size + ' ' + units[i];
}

function escapeHtml(str) {
    if (!str) return '';
    const div = document.createElement('div');
    div.textContent = str;
    return div.innerHTML;
}

function escapeAttr(str) {
    if (!str) return '';
    return str.replace(/&/g, '&amp;').replace(/"/g, '&quot;').replace(/'/g, '&#39;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
}

function escapeJs(str) {
    if (!str) return '';
    return str.replace(/\\/g, '\\\\').replace(/'/g, "\\'");
}
