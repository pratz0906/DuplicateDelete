<script lang="ts">
  import { onMount } from 'svelte'
  import Modal from './lib/Modal.svelte'
  import { active, api, bytes, connect, request } from './lib/api'
  import type { Drive, FilePage, FileRow, FolderPage, Job, JobItem, Kind, Plan, Status } from './lib/types'

  const selectionLimit = 5000
  const rowHeight = 62
  let connected = $state(false)
  let connectionError = $state('')
  let busy = $state(false)
  let status = $state<Status>({ job: null, stats: { files: 0, exactGroups: 0, fuzzyPairs: 0, redundantBytes: 0 } })
  let jobs = $state<Job[]>([])
  let roots = $state<string[]>([])
  let rootText = $state('')
  let fuzzy = $state(false)
  let kind = $state<Kind>('all')
  let search = $state('')
  let extension = $state('')
  let minSize = $state<number | undefined>(undefined)
  let maxSize = $state<number | undefined>(undefined)
  let sort = $state('name')
  let direction = $state('asc')
  let files = $state<FileRow[]>([])
  let extensions = $state<string[]>([])
  let nextCursor = $state<string | null>(null)
  let cursors = $state<(string | null)[]>([null])
  let page = $state(0)
  let loading = $state(false)
  let fileError = $state('')
  let selected = $state<Map<number, FileRow>>(new Map())
  let scrollTop = $state(0)
  let viewport: HTMLDivElement
  let viewportHeight = $state(440)
  let modal = $state<'browse' | 'review' | 'delete' | 'rename' | 'jobs' | 'selection' | null>(null)
  let drives = $state<Drive[]>([])
  let folder = $state<FolderPage | null>(null)
  let browsePath = $state('')
  let modalLoading = $state(false)
  let modalError = $state('')
  let reviewFile = $state<FileRow | null>(null)
  let group = $state<FileRow[]>([])
  let matches = $state<{ file: FileRow; score: number; reason: string }[]>([])
  let keeper = $state<number | null>(null)
  let reviewKind = $state<'exact' | 'fuzzy'>('exact')
  let deleteMode = $state<'recycle' | 'permanent'>('recycle')
  let plan = $state<Plan | null>(null)
  let confirmation = $state('')
  let previewScroll = $state(0)
  let renameRows = $state<FileRow[]>([])
  let newName = $state('')
  let prefix = $state('')
  let suffix = $state('')
  let selectedJob = $state<Job | null>(null)
  let jobItems = $state<JobItem[]>([])
  let nextAfter = $state<number | null>(null)
  let itemAfter = $state(0)
  let toasts = $state<{ id: number; message: string; error: boolean }[]>([])
  let toastId = 0
  let requestId = 0
  let detailId = 0
  let destroyed = false
  let timer: ReturnType<typeof setTimeout>
  let lastJobStamp = ''
  let refreshing = false
  let mutationVersion = 0
  let exportBusy = $state(false)

  const jobActive = $derived(active(status.job))
  const locked = $derived(busy || jobActive || !connected || !!connectionError)
  const start = $derived(Math.max(0, Math.min(files.length - 1, Math.floor(scrollTop / rowHeight) - 3)))
  const visibleFiles = $derived(files.slice(start, start + Math.ceil(viewportHeight / rowHeight) + 6))
  const selectedRows = $derived([...selected.values()])
  const selectedBytes = $derived(selectedRows.reduce((sum, file) => sum + file.size, 0))
  const previewRows = $derived(modal === 'delete' ? (plan?.files ?? []) : modal === 'rename' ? renameRows : selectedRows)
  const previewStart = $derived(Math.max(0, Math.min(previewRows.length - 1, Math.floor(previewScroll / rowHeight) - 2)))
  const previewVisible = $derived(previewRows.slice(previewStart, previewStart + 12))
  const progress = $derived(status.job?.total ? Math.min(100, Math.round(status.job.processed / status.job.total * 100)) : 0)
  const filterKey = $derived(JSON.stringify([kind, search, extension, minSize, maxSize, sort, direction]))
  const searchError = $derived(search.trim().length > 0 && search.trim().length < 3
    ? 'Enter at least 3 characters to search, or clear the search.'
    : search.trim().length > 200 ? 'Search must be 200 characters or fewer.' : '')
  const renameValid = $derived(renameRows.length > 0 && renameRows.every(file => validName(renameName(file)) && renameName(file) !== file.name))

  function notify(message: string, error = false) {
    if (error && modal) modalError = message
    const id = ++toastId
    toasts = [...toasts.slice(-3), { id, message, error }]
    if (!error) setTimeout(() => { toasts = toasts.filter(toast => toast.id !== id) }, 7000)
  }
  function fail(error: unknown) { notify(error instanceof Error ? error.message : String(error), true) }
  function addRoots(text: string) {
    const additions = text.split(/\r?\n/).map(path => path.trim().replace(/^"(.*)"$/, '$1')).filter(Boolean)
    const seen = new Set(roots.map(path => path.toLocaleLowerCase().replace(/[\\\/]+$/, '')))
    for (const path of additions) {
      const key = path.toLocaleLowerCase().replace(/[\\\/]+$/, '')
      if (!seen.has(key)) { roots = [...roots, path]; seen.add(key) }
    }
    rootText = ''
  }
  function parameters(cursor: string | null = null) {
    const params = new URLSearchParams({ kind, search: search.trim(), extension, sort, direction, limit: '100' })
    if (minSize !== undefined) params.set('minSize', String(Math.ceil(minSize * 1024 * 1024)))
    if (maxSize !== undefined) params.set('maxSize', String(Math.floor(maxSize * 1024 * 1024)))
    if (cursor) params.set('after', cursor)
    return params
  }
  function validSizes() {
    return (minSize === undefined || Number.isSafeInteger(Math.ceil(minSize * 1024 * 1024)) && minSize >= 0)
      && (maxSize === undefined || Number.isSafeInteger(Math.floor(maxSize * 1024 * 1024)) && maxSize >= 0)
      && (minSize === undefined || maxSize === undefined || Math.ceil(minSize * 1024 * 1024) <= Math.floor(maxSize * 1024 * 1024))
  }
  async function loadFiles(reset = false) {
    const id = ++requestId
    if (reset) { cursors = [null]; page = 0 }
    loading = true
    fileError = ''
    if (searchError) { fileError = searchError; nextCursor = null; loading = false; return }
    if (!validSizes()) { fileError = 'Enter a valid size range (minimum must not exceed maximum).'; loading = false; return }
    const key = filterKey
    try {
      const result = await api<FilePage>(`/files?${parameters(cursors[page])}`)
      if (id !== requestId || key !== filterKey || destroyed) return
      files = result.files.slice(0, 100)
      extensions = result.extensions
      nextCursor = result.nextCursor
      scrollTop = 0
      if (viewport) viewport.scrollTop = 0
    } catch (error) {
      if (id === requestId) { files = []; nextCursor = null; fileError = error instanceof Error ? error.message : String(error) }
    } finally { if (id === requestId) loading = false }
  }
  $effect(() => {
    filterKey
    if (!connected) return
    loading = true
    const debounce = setTimeout(() => { void loadFiles(true) }, 250)
    return () => clearTimeout(debounce)
  })
  function changePage(offset: number) {
    if (loading) return
    if (offset > 0 && nextCursor) { cursors = [...cursors.slice(0, page + 1), nextCursor]; page += 1 }
    else if (offset < 0 && page > 0) page -= 1
    else return
    void loadFiles()
  }
  function toggle(file: FileRow) {
    if (locked) return
    const next = new Map(selected)
    if (next.has(file.id)) next.delete(file.id)
    else if (next.size < selectionLimit) next.set(file.id, file)
    else { notify('Selection is limited to 5,000 files. Review and process this batch first.', true); return }
    selected = next
  }
  function invalidate() {
    selected = new Map()
    plan = null
    if (modal !== 'jobs') { modal = null; detailId++; modalLoading = false; previewScroll = 0 }
  }
  async function refreshStatus() {
    if (refreshing || destroyed) return
    refreshing = true
    const version = mutationVersion
    try {
      const latest = await api<Status>('/status')
      if (destroyed || version !== mutationVersion) return
      const stamp = latest.job ? `${latest.job.id}:${latest.job.state}` : ''
      status = latest
      connectionError = ''
      if (latest.job) {
        const latestJob = latest.job
        jobs = jobs.map(job => job.id === latestJob.id ? latestJob : job)
        if (selectedJob?.id === latest.job.id) selectedJob = latest.job
      }
      if (stamp !== lastJobStamp) {
        if (lastJobStamp || active(latest.job)) invalidate()
        lastJobStamp = stamp
        if (!active(latest.job)) void loadFiles(true)
        if (modal === 'jobs' && latest.job && selectedJob?.id === latest.job.id && !active(latest.job)) {
          void showJob(latest.job)
        }
        const latestJobs = await api<Job[]>('/jobs')
        if (version === mutationVersion) jobs = latestJobs.slice(0, 20)
      }
    } catch (error) {
      if (version === mutationVersion) connectionError = error instanceof Error ? error.message : String(error)
    } finally {
      refreshing = false
      if (!destroyed) timer = setTimeout(() => { void refreshStatus() }, active(status.job) ? 1000 : 5000)
    }
  }
  async function initialize() {
    busy = true
    try {
      await connect()
      connected = true
      clearTimeout(timer)
      await refreshStatus()
      jobs = (await api<Job[]>('/jobs')).slice(0, 20)
    } catch (error) { connected = false; connectionError = error instanceof Error ? error.message : String(error) }
    finally { busy = false }
  }
  onMount(() => { void initialize(); return () => { destroyed = true; clearTimeout(timer); requestId++; detailId++ } })
  function acceptJob(job: Job) {
    mutationVersion++
    invalidate()
    status = { ...status, job }
    lastJobStamp = `${job.id}:${job.state}`
    jobs = [job, ...jobs.filter(item => item.id !== job.id)].slice(0, 20)
    notify(`${job.kind === 'scan' ? 'Scan' : job.kind === 'delete' ? 'Deletion' : 'Rename'} ${job.state}.`)
    if (!active(job)) void loadFiles(true)
    clearTimeout(timer)
    void refreshStatus()
  }
  async function scan() {
    if (locked || !roots.length) return
    busy = true
    try { acceptJob(await api<Job>('/scans', { roots, fuzzy })) }
    catch (error) { fail(error) }
    finally { busy = false }
  }
  async function cancel() {
    if (!status.job || !jobActive || busy) return
    busy = true
    try { const job = await api<Job>(`/jobs/${encodeURIComponent(status.job.id)}/cancel`, {}); mutationVersion++; status = { ...status, job }; notify('Cancellation requested. Completed operations are not rolled back.') }
    catch (error) { fail(error) }
    finally { busy = false }
  }
  function closeModal() {
    if (busy) return
    modal = null; detailId++; modalLoading = false; modalError = ''; previewScroll = 0
  }
  async function browse(path?: string) {
    modalError = ''
    const id = ++detailId
    modal = 'browse'; modalLoading = true
    try {
      if (path !== undefined) {
        const result = await api<FolderPage>(`/browse?${new URLSearchParams({ path })}`)
        if (id === detailId) { folder = result; browsePath = result.path }
      } else {
        const result = await api<{ drives: Drive[] }>('/drives')
        if (id === detailId) { drives = result.drives; folder = null; browsePath = '' }
      }
    } catch (error) { if (id === detailId) fail(error) }
    finally { if (id === detailId) modalLoading = false }
  }
  async function review(file: FileRow, type: 'exact' | 'fuzzy') {
    modalError = ''
    const id = ++detailId
    modal = 'review'; reviewFile = file; reviewKind = type; group = []; matches = []; keeper = null; modalLoading = true
    try {
      if (type === 'exact') {
        const result = await api<{ files: FileRow[] }>(`/groups/${file.id}`)
        if (id === detailId) group = result.files
      } else {
        const result = await api<{ matches: typeof matches }>(`/similar/${file.id}`)
        if (id === detailId) matches = result.matches
      }
    } catch (error) { if (id === detailId) fail(error) }
    finally { if (id === detailId) modalLoading = false }
  }
  function selectGroup() {
    if (keeper === null || locked) return
    const next = new Map(selected)
    next.delete(keeper)
    for (const file of group) if (file.id !== keeper) next.set(file.id, file)
    if (next.size > selectionLimit) { notify('This group would exceed the 5,000-file selection limit.', true); return }
    selected = next
    notify(`Keeper excluded; ${group.length - 1} other group members selected.`)
    closeModal()
  }
  function openDelete() {
    if (locked || !selected.size) return
    modal = 'delete'; modalError = ''; deleteMode = 'recycle'; plan = null; confirmation = ''; previewScroll = 0
  }
  async function preparePlan() {
    if (locked || !selected.size) return
    busy = true
    modalError = ''
    try {
      plan = await api<Plan>('/deletion-plans', { fileIds: [...selected.keys()], mode: deleteMode })
      confirmation = ''; previewScroll = 0
    } catch (error) { fail(error) }
    finally { busy = false }
  }
  async function executePlan() {
    if (locked || !plan || confirmation !== (plan.mode === 'recycle' ? 'RECYCLE' : 'DELETE PERMANENTLY')) return
    busy = true
    modalError = ''
    try { acceptJob(await api<Job>(`/deletion-plans/${encodeURIComponent(plan.id)}/execute`, { confirmation })) }
    catch (error) { fail(error) }
    finally { busy = false; if (jobActive) modal = null }
  }
  function openRename(rows: FileRow[]) {
    if (locked || !rows.length) return
    modal = 'rename'; modalError = ''; renameRows = rows; newName = rows[0]?.name ?? ''; prefix = ''; suffix = ''; previewScroll = 0
  }
  function renameName(file: FileRow) {
    if (renameRows.length === 1) return newName
    const dot = file.name.lastIndexOf('.')
    return dot > 0 ? `${prefix}${file.name.slice(0, dot)}${suffix}${file.name.slice(dot)}` : `${prefix}${file.name}${suffix}`
  }
  function validName(name: string) {
    return name.length > 0 && name.length <= 255 && !/[<>:"/\\|?*\u0000-\u001F]/.test(name)
      && !/[. ]$/.test(name) && !/^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)/i.test(name)
      && name !== '.' && name !== '..'
  }
  async function rename() {
    if (locked || !renameValid) return
    busy = true
    modalError = ''
    try { acceptJob(await api<Job>('/rename', { operations: renameRows.map(file => ({ fileId: file.id, newName: renameName(file) })) })) }
    catch (error) { fail(error) }
    finally { busy = false; if (jobActive) modal = null }
  }
  async function exportCsv() {
    if (locked || exportBusy || !validSizes() || searchError) return
    exportBusy = true
    try {
      const response = await request(`/export?${parameters()}`)
      const url = URL.createObjectURL(await response.blob())
      const anchor = document.createElement('a')
      anchor.href = url; anchor.download = `duplicate-finder-${kind}.csv`; anchor.click()
      setTimeout(() => URL.revokeObjectURL(url), 1000)
      notify('CSV download prepared.')
    } catch (error) { fail(error) }
    finally { exportBusy = false }
  }
  async function showJob(job: Job, after = 0) {
    modalError = ''
    const id = ++detailId
    modal = 'jobs'; selectedJob = job; modalLoading = true; jobItems = []; nextAfter = null
    try {
      const result = await api<{ items: JobItem[]; nextAfter: number | null }>(`/jobs/${encodeURIComponent(job.id)}/items?after=${after}&limit=100`)
      if (id === detailId) { jobItems = result.items.slice(0, 100); nextAfter = result.nextAfter; itemAfter = after }
    } catch (error) { if (id === detailId) fail(error) }
    finally { if (id === detailId) modalLoading = false }
  }
</script>

<svelte:head><title>Clarity · Local duplicate finder</title><meta name="description" content="Review duplicate files on your Windows computer. Local scanning and deliberate, reviewed cleanup." /></svelte:head>

<div class="app-shell">
  <aside class="sidebar">
    <a class="brand" href="#main"><span class="brand-icon" aria-hidden="true">▧</span><span>clarity<span class="brand-sub">LOCAL DUPLICATE FINDER</span></span></a>
    <div class="sidebar-label">WORKSPACE <span class="local-badge">LOCAL ONLY</span></div>
    <h2>Where to look</h2><p class="muted small">Add folders to find identical files and possible matches.</p>
    <label for="roots">Folder paths <span class="muted">(one per line)</span></label>
    <textarea id="roots" bind:value={rootText} placeholder={'C:\\Users\\you\\Documents\nD:\\Photos'} rows="3" disabled={locked}></textarea>
    <div class="button-row"><button onclick={() => addRoots(rootText)} disabled={locked || !rootText.trim()}>＋ Add paths</button><button onclick={() => browse()} disabled={locked}>Browse…</button></div>
    <ul class="roots">{#each roots as root}<li><span title={root}>▱ {root}</span><button class="icon-button" aria-label={`Remove ${root}`} onclick={() => roots = roots.filter(value => value !== root)} disabled={locked}>×</button></li>{/each}</ul>
    {#if !roots.length}<div class="folder-placeholder">No folders added yet</div>{/if}
    <label class="check-line"><input type="checkbox" bind:checked={fuzzy} disabled={locked} /><span>Find similar files too<small>Similarity scores need manual review.</small></span></label>
    <button class="primary full" onclick={scan} disabled={locked || !roots.length}>↗ Start scan <span>{roots.length ? `${roots.length} folder${roots.length === 1 ? '' : 's'}` : ''}</span></button>
    <div class="sidebar-bottom"><span class="shield" aria-hidden="true">◇</span><strong>Your files stay yours.</strong><p>Runs on this computer. Files are never uploaded. Recycle Bin is the default; nothing is deleted automatically.</p></div>
  </aside>

  <main id="main">
    <header class="topbar"><div><div class="eyebrow">A LITTLE SPACE. A LOT MORE CLARITY.</div><h1>File workspace</h1></div><div class="top-actions"><span class:offline={!connected || !!connectionError} class="connection-dot"></span><span class="small muted">{connected && !connectionError ? 'Local connection' : 'Connection unavailable'}</span><button onclick={() => { modal = 'jobs'; selectedJob = null }} disabled={!connected}>Job history</button></div></header>
    {#if connectionError}<div class="notice error" role="alert"><span>{connectionError} Controls remain locked while server state is uncertain.</span><button disabled={busy} onclick={initialize}>Reconnect</button></div>{/if}
    <section class="stats" aria-label="Catalog summary">
      <div><span>FILES INDEXED</span><strong>{status.stats.files.toLocaleString()}</strong><small>In your local catalog</small></div>
      <div><span>EXACT GROUPS</span><strong>{status.stats.exactGroups.toLocaleString()}</strong><small>Identical file content</small></div>
      <div><span>SIMILAR PAIRS</span><strong>{status.stats.fuzzyPairs.toLocaleString()}</strong><small>Review before taking action</small></div>
      <div class="accent-stat"><span>REDUNDANT SPACE</span><strong>{bytes(status.stats.redundantBytes)}</strong><small>Exact duplicates only</small></div>
    </section>
    {#if status.job}
      <section class="job-card" aria-label="Latest job progress">
        <div class="job-copy"><span class:spinning={jobActive} class="job-symbol" aria-hidden="true">{jobActive ? '◌' : status.job.errors || status.job.state !== 'completed' ? '!' : '✓'}</span><div><strong>{status.job.kind} · {status.job.phase || status.job.state}</strong><p>{status.job.message || status.job.state}</p></div></div>
        <div class="job-progress" aria-live="polite"><div><span>{status.job.processed.toLocaleString()} / {status.job.total ? status.job.total.toLocaleString() : '—'}</span><span class:invalid={status.job.errors > 0}>{status.job.errors} errors · {status.job.state === 'completed' && status.job.errors ? 'completed with errors' : status.job.state}</span></div><progress aria-label="Job progress" max="100" value={status.job.total ? progress : undefined}></progress></div>
        <button onclick={() => status.job && showJob(status.job)}>{status.job.errors ? 'Inspect errors' : 'Details / warnings'}</button>{#if jobActive}<button onclick={cancel} disabled={busy}>Cancel job</button>{/if}
      </section>
    {/if}
    <section class="catalog">
      <div class="catalog-top"><div class="tabs" role="group" aria-label="File category">{#each [{ value: 'all', label: 'All files' }, { value: 'exact', label: 'Exact duplicates' }, { value: 'fuzzy', label: 'Similar files' }] as tab}<button aria-pressed={kind === tab.value} class:active={kind === tab.value} onclick={() => kind = tab.value as Kind}>{tab.label}</button>{/each}</div><button class="quiet" onclick={exportCsv} disabled={locked || exportBusy || !!searchError || !validSizes()}>{exportBusy ? 'Preparing…' : '↓ Export CSV'}</button></div>
      <div class="filters">
        <label class="search-label"><span class="sr-only">Search names and paths</span><input type="search" placeholder="Search names or paths (3+ characters)…" maxlength="200" aria-invalid={!!searchError} aria-describedby={searchError ? 'search-error' : undefined} bind:value={search} /></label>
        <label><span class="sr-only">File type</span><select bind:value={extension}><option value="">All file types</option>{#each extensions as ext}<option value={ext}>{ext || '(no extension)'}</option>{/each}</select></label>
        <label class="size-filter"><span class="sr-only">Minimum size in MB</span><input aria-label="Minimum size in MB" type="number" min="0" step="any" placeholder="Min MB" bind:value={minSize} /></label>
        <span class="muted">–</span><label class="size-filter"><span class="sr-only">Maximum size in MB</span><input aria-label="Maximum size in MB" type="number" min="0" step="any" placeholder="Max MB" bind:value={maxSize} /></label>
        <label><span class="sr-only">Sort by</span><select bind:value={sort}><option value="name">Name</option><option value="size">Size</option><option value="modified">Modified</option><option value="path">Path</option></select></label>
        <button aria-label={direction === 'asc' ? 'Ascending order; switch to descending' : 'Descending order; switch to ascending'} onclick={() => direction = direction === 'asc' ? 'desc' : 'asc'}>{direction === 'asc' ? '↑ Asc' : '↓ Desc'}</button>
      </div>
      {#if searchError}<div id="search-error" class="subtle-notice" role="status">{searchError}</div>{/if}
      {#if kind === 'fuzzy'}<div class="subtle-notice">Scores of 85+ use normalized names/tokens and sizes within 10%; matching is capped, not exhaustive. Scores are not probabilities. No automatic selections. Rescan after renaming to refresh suggestions.</div>{/if}
      {#if jobActive}<div class="subtle-notice">Published catalog snapshot · Previous scan results remain until a new scan completes. Only job progress updates live. Selection, mutations, and export are paused.</div>{/if}
      <div class="table-head" aria-hidden="true"><span></span><span>NAME / LOCATION</span><span>SIZE</span><span>MODIFIED</span><span>REVIEW</span></div>
      <!-- svelte-ignore a11y_no_noninteractive_tabindex (Scrollable regions must support keyboard scrolling.) -->
      <div class="file-viewport" bind:this={viewport!} bind:clientHeight={viewportHeight} onscroll={(event) => scrollTop = event.currentTarget.scrollTop} aria-busy={loading} role="region" aria-label="Files, virtualized page of up to 100 rows" tabindex="0">
        {#if loading}<div class="empty-state"><span class="empty-icon">◌</span><h3>Loading catalog</h3><p>Fetching one bounded page…</p></div>
        {:else if fileError}<div class="empty-state" role="alert"><h3>Couldn’t load files</h3><p>{fileError}</p><button onclick={() => loadFiles()}>Try again</button></div>
        {:else if !files.length}<div class="empty-state"><span class="empty-icon">▧</span><h3>{status.stats.files ? 'No matching files' : 'Make room for what matters'}</h3><p>{status.stats.files ? 'Try another category or adjust your search and filters.' : 'Add folders on the left and start a scan. Review the results before changing anything.'}</p></div>
        {:else}
          <div style={`height:${start * rowHeight}px`} aria-hidden="true"></div>
          {#each visibleFiles as file (file.id)}
            <div class:selected={selected.has(file.id)} class="file-row">
              <input aria-label={`Select ${file.path}`} type="checkbox" checked={selected.has(file.id)} onchange={() => toggle(file)} disabled={locked || !!connectionError} />
              <div class="file-info"><span class="file-icon" aria-hidden="true">{file.extension.replace('.', '').slice(0, 4) || 'FILE'}</span><div><strong title={file.name}>{file.name}</strong><span title={file.path}>{file.path}</span></div></div>
              <span class="numeric">{bytes(file.size)}</span><span class="date">{new Date(file.modifiedUtc).toLocaleDateString()}</span>
              <div class="row-actions">{#if file.exactGroup}<button class="tag exact" onclick={() => review(file, 'exact')}>Exact group</button>{/if}{#if kind === 'fuzzy'}<button class="tag similar" onclick={() => review(file, 'fuzzy')}>Similar</button>{/if}<button class="icon-button" aria-label={`Rename ${file.name}`} title="Rename" disabled={locked || !!connectionError} onclick={() => openRename([file])}>✎</button></div>
            </div>
          {/each}
          <div style={`height:${Math.max(0, files.length - start - visibleFiles.length) * rowHeight}px`} aria-hidden="true"></div>
        {/if}
      </div>
      <footer class="pagination"><span>{files.length} files on this page <span class="muted">· maximum 100 · scroll to review</span></span><div><button disabled={page === 0 || loading} onclick={() => changePage(-1)}>← Previous</button><span>Page {page + 1}</span><button disabled={!nextCursor || loading} onclick={() => changePage(1)}>Next →</button></div></footer>
    </section>
    <section class="selection-bar" aria-label="Selected file actions"><div><strong>{selected.size.toLocaleString()} selected</strong><span>{bytes(selectedBytes)} · retained across pages · max 5,000</span></div><div class="button-row"><button disabled={!selected.size} onclick={() => { modal = 'selection'; previewScroll = 0 }}>Review selection</button><button class="quiet" onclick={() => selected = new Map()} disabled={!selected.size || busy}>Clear</button><button disabled={locked || !!connectionError || !selected.size} onclick={() => openRename(selectedRows)}>Rename…</button><button class="danger" disabled={locked || !!connectionError || !selected.size} onclick={openDelete}>Review deletion…</button></div></section>
    <p class="footer-note">Intentional cleanup. Exact matches are content-identical; similar matches always need your judgment.</p>
  </main>
</div>

{#if modal === 'browse'}
  <Modal title="Choose a folder" error={modalError} onclose={closeModal}>
    <p class="muted">Browse local folders or paste a full Windows path. Add multiple folders before scanning.</p>
    <form class="button-row" onsubmit={(event) => { event.preventDefault(); void browse(browsePath) }}><input aria-label="Folder to browse" bind:value={browsePath} placeholder="C:\Users" /><button disabled={modalLoading}>Go</button></form>
    <div class="button-row spaced"><button onclick={() => browse()} disabled={modalLoading}>This PC</button>{#if folder?.parent}<button onclick={() => browse(folder!.parent!)} disabled={modalLoading}>↑ Parent</button>{/if}</div>
    <div class="folder-list">{#if modalLoading}<p role="status">Loading folders…</p>{:else if folder}<p class="path-text">{folder.path}</p>{#each folder.folders as item}<button onclick={() => browse(item.path)}>▱ <span>{item.name}</span><span>→</span></button>{/each}{#if !folder.folders.length}<p class="muted">No subfolders here.</p>{/if}{:else}{#each drives as drive}<button onclick={() => browse(drive.path)}>▣ <span>{drive.name}<small>{bytes(drive.freeBytes)} free of {bytes(drive.totalBytes)}</small></span><span>→</span></button>{/each}{/if}</div>
    <footer class="modal-footer"><button onclick={closeModal}>Done</button><button class="primary" disabled={!folder || modalLoading || locked} onclick={() => { if (folder) { addRoots(folder.path); notify('Folder added to scan roots.') } }}>Add this folder</button></footer>
  </Modal>
{:else if modal === 'review'}
  <Modal title={reviewKind === 'exact' ? 'Review exact group' : 'Review similar files'} error={modalError} onclose={closeModal}>
    <p class="path-text">{reviewFile?.path}</p>
    {#if modalLoading}<p role="status">Loading review…</p>{:else if reviewKind === 'exact'}
      <p class="muted">Choose the file to keep. Only the other members of this group will be selected, never the whole catalog.</p>
      <div class="review-list">{#each group as file}<label class="review-file"><input type="radio" name="keeper" value={file.id} bind:group={keeper} disabled={locked} /><span><strong>{file.name}</strong><span class="path-text">{file.path}</span><small>{bytes(file.size)} · Modified {new Date(file.modifiedUtc).toLocaleString()}</small></span><span class="tag">{keeper === file.id ? 'KEEP' : 'Review'}</span></label>{/each}</div>
      {#if !group.length}<p>No group available. It may have changed since this page loaded.</p>{/if}
      <footer class="modal-footer"><button onclick={closeModal}>Cancel</button><button class="primary" disabled={keeper === null || group.length < 2 || locked || !!connectionError} onclick={selectGroup}>Keep chosen file; select {Math.max(0, group.length - 1)} others</button></footer>
    {:else}
      <p class="notice">Scores run from 0–100 and are not probabilities or proof of duplicate content. Inspect filenames and locations; make each selection yourself.</p>
      <div class="review-list">{#each matches as match}<label class="review-file"><input type="checkbox" checked={selected.has(match.file.id)} disabled={locked || !!connectionError} onchange={() => toggle(match.file)} /><span><strong>{match.file.name}</strong><span class="path-text">{match.file.path}</span><small>{bytes(match.file.size)} · {match.reason}</small></span><span class="tag similar">Score {Math.max(0, Math.min(100, match.score)).toFixed(0)}</span></label>{/each}{#if !matches.length}<p>No similar matches available.</p>{/if}</div><footer class="modal-footer"><button onclick={closeModal}>Done reviewing</button></footer>
    {/if}
  </Modal>
{:else if modal === 'delete'}
  <Modal title="Review deletion" error={modalError} onclose={closeModal}>
    <p class="muted">Prepare an immutable server plan, inspect the full path list, then explicitly confirm. No files change until you execute.</p>
    <fieldset disabled={busy || !!plan}><legend>Deletion mode</legend><label class="check-line"><input type="radio" value="recycle" bind:group={deleteMode} /> Recycle Bin <span class="tag exact">DEFAULT</span></label><label class="check-line"><input type="radio" value="permanent" bind:group={deleteMode} /> Permanently delete (cannot be undone)</label></fieldset>
    {#if deleteMode === 'recycle'}<p class="notice warning">If recycling is unavailable, Windows requires a separate confirmation before permanently deleting the file. This app does not automatically approve that warning. Cancel the Windows prompt to decline permanent deletion. Check job details for any confirmed fallback notes.</p>{/if}
    {#if plan}
      <div class:error={plan.mode === 'permanent'} class="notice"><strong>{plan.count.toLocaleString()} files · {bytes(plan.bytes)} · {plan.mode === 'recycle' ? 'Recycle Bin' : 'PERMANENT DELETION'}</strong></div>
      {#each plan.warnings as warning}<p class="notice warning">{warning}</p>{/each}
      <p class="small muted">Full server plan below; scroll to inspect every path. Cancel to change selection or mode.</p>
      <!-- svelte-ignore a11y_no_noninteractive_tabindex (Scrollable regions must support keyboard scrolling.) -->
      <div class="preview-list" onscroll={(event) => previewScroll = event.currentTarget.scrollTop} role="region" tabindex="0" aria-label="All paths in deletion plan">
        <div style={`height:${previewStart * rowHeight}px`}></div>{#each previewVisible as file}<div class="preview-row"><strong title={file.path}>{file.path}</strong><small>{bytes(file.size)}</small></div>{/each}<div style={`height:${Math.max(0, previewRows.length - previewStart - previewVisible.length) * rowHeight}px`}></div>
      </div>
      <label class="confirmation-label">Type <strong>{plan.mode === 'recycle' ? 'RECYCLE' : 'DELETE PERMANENTLY'}</strong> to confirm<input autocomplete="off" spellcheck="false" bind:value={confirmation} disabled={busy} /></label>
      <footer class="modal-footer"><button onclick={closeModal} disabled={busy}>Cancel</button><button class="danger" disabled={locked || !!connectionError || !plan.count || confirmation !== (plan.mode === 'recycle' ? 'RECYCLE' : 'DELETE PERMANENTLY')} onclick={executePlan}>{busy ? 'Submitting…' : plan.mode === 'recycle' ? 'Move to Recycle Bin' : 'Delete permanently'}</button></footer>
    {:else}<p>{selected.size.toLocaleString()} selected files · {bytes(selectedBytes)}</p><footer class="modal-footer"><button onclick={closeModal} disabled={busy}>Cancel</button><button class="primary" onclick={preparePlan} disabled={locked || !!connectionError}>{busy ? 'Preparing plan…' : 'Prepare preview'}</button></footer>{/if}
  </Modal>
{:else if modal === 'rename'}
  <Modal title={renameRows.length === 1 ? 'Rename file' : `Rename ${renameRows.length.toLocaleString()} files`} error={modalError} onclose={closeModal}>
    <p class="muted">Files stay in their current folders. Conflicts and invalid names are rejected by the server; files are never overwritten.</p>
    {#if renameRows.length === 1}<label>New filename (including extension)<input bind:value={newName} disabled={busy} /></label>{:else}<p class="small">Add a prefix and/or suffix to each existing base filename. Extensions are preserved.</p><div class="rename-inputs"><label>Prefix<input bind:value={prefix} placeholder="e.g. archived_" disabled={busy} /></label><label>Suffix before extension<input bind:value={suffix} placeholder="e.g. _2026" disabled={busy} /></label></div>{/if}
    <!-- svelte-ignore a11y_no_noninteractive_tabindex (Scrollable regions must support keyboard scrolling.) -->
    <div class="preview-list spaced" onscroll={(event) => previewScroll = event.currentTarget.scrollTop} role="region" tabindex="0" aria-label="Rename preview">
      <div style={`height:${previewStart * rowHeight}px`}></div>{#each previewVisible as file}<div class="preview-row"><strong title={file.path}>{file.path}</strong><small class:invalid={!validName(renameName(file))}>→ {renameName(file)}</small></div>{/each}<div style={`height:${Math.max(0, previewRows.length - previewStart - previewVisible.length) * rowHeight}px`}></div>
    </div>
    {#if !renameValid}<p class="small warning-text">Every new name must differ from its original and be a valid Windows filename.</p>{/if}
    <footer class="modal-footer"><button disabled={busy} onclick={closeModal}>Cancel</button><button class="primary" disabled={locked || !!connectionError || !renameValid} onclick={rename}>{busy ? 'Submitting…' : `Rename ${renameRows.length} file${renameRows.length === 1 ? '' : 's'}`}</button></footer>
  </Modal>
{:else if modal === 'selection'}
  <Modal title={`Selected files (${selected.size.toLocaleString()} / 5,000)`} error={modalError} onclose={closeModal}>
    <p class="muted">Explicit file IDs retained across pages. Scans and mutations clear this selection. Removing a selection does not delete a file.</p>
    <!-- svelte-ignore a11y_no_noninteractive_tabindex (Scrollable regions must support keyboard scrolling.) -->
    <div class="preview-list" onscroll={(event) => previewScroll = event.currentTarget.scrollTop} role="region" tabindex="0" aria-label="Selected paths">
      <div style={`height:${previewStart * rowHeight}px`}></div>{#each previewVisible as file}<div class="preview-row with-action"><div><strong title={file.path}>{file.path}</strong><small>{bytes(file.size)} · ID {file.id}</small></div><button disabled={locked} onclick={() => toggle(file)} aria-label={`Remove ${file.path} from selection`}>Remove</button></div>{/each}<div style={`height:${Math.max(0, previewRows.length - previewStart - previewVisible.length) * rowHeight}px`}></div>
    </div><footer class="modal-footer"><button onclick={closeModal}>Done</button></footer>
  </Modal>
{:else if modal === 'jobs'}
  <Modal title="Job history" error={modalError} onclose={closeModal}>
    <p class="muted">Latest 20 jobs. Cancellation stops pending work, not completed changes. Inspect the paged results for errors, skipped folders, cloud placeholders, and matching-limit warnings. Completed jobs can have partial failures.</p>
    <div class="job-history">{#each jobs as job}<button class:chosen={selectedJob?.id === job.id} onclick={() => showJob(job)}><strong>{job.kind} · {job.state}</strong><span>{new Date(job.createdUtc).toLocaleString()}</span><small>{job.processed.toLocaleString()} processed · {job.errors} errors</small></button>{/each}{#if !jobs.length}<p>No jobs yet.</p>{/if}</div>
    {#if selectedJob}
      <h3>{selectedJob.kind} results</h3>
      <p class:warning={selectedJob.errors > 0} class="notice" role="status">{selectedJob.state === 'completed' && selectedJob.errors ? 'Completed with errors' : selectedJob.state} · {selectedJob.processed.toLocaleString()} processed · {selectedJob.errors.toLocaleString()} errors</p>
      <p class="muted">{selectedJob.message}</p>
      {#if selectedJob.kind === 'rename' && !active(selectedJob)}<p class="notice">Affected similar-file suggestions were invalidated. Rescan to refresh them.</p>{/if}
      {#if modalLoading}
        <p role="status">Loading results…</p>
      {:else}
        <div class="job-items" role="region" aria-label="Job item results, up to 100 per page">
          {#each jobItems as item}<div><strong class="path-text">{item.path}</strong><small class:invalid={!!item.error}>{item.state}{item.error ? ` · ${item.error}` : ''}</small></div>{/each}
          {#if !jobItems.length && !modalError}<p>No item results on this page.</p>{/if}
        </div>
      {/if}
      <footer class="modal-footer"><button disabled={modalLoading} onclick={() => selectedJob && showJob(selectedJob, itemAfter)}>Refresh page</button><button disabled={modalLoading || itemAfter === 0} onclick={() => selectedJob && showJob(selectedJob)}>First page</button><button disabled={modalLoading || nextAfter === null} onclick={() => selectedJob && nextAfter !== null && showJob(selectedJob, nextAfter)}>Next results →</button></footer>
    {/if}
  </Modal>
{/if}

<div class="toast-region" aria-live="polite" aria-relevant="additions">{#each toasts as toast (toast.id)}<div class:error={toast.error} class="toast" role={toast.error ? 'alert' : 'status'}><span>{toast.message}</span><button aria-label="Dismiss notification" onclick={() => toasts = toasts.filter(item => item.id !== toast.id)}>×</button></div>{/each}</div>
