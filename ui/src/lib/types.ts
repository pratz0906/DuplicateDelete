export type Kind = 'all' | 'exact' | 'fuzzy'
export type FileRow = {
  id: number
  name: string
  path: string
  extension: string
  size: number
  modifiedUtc: string
  createdUtc: string
  exactGroup: string | null
}
export type Job = {
  id: string
  kind: 'scan' | 'delete' | 'rename'
  state: 'queued' | 'running' | 'completed' | 'cancelled' | 'failed' | 'interrupted'
  phase: string
  message: string
  processed: number
  total: number
  errors: number
  createdUtc: string
  updatedUtc: string
}
export type Status = {
  job: Job | null
  stats: { files: number; exactGroups: number; fuzzyPairs: number; redundantBytes: number }
}
export type FilePage = { files: FileRow[]; nextCursor: string | null; extensions: string[] }
export type Drive = { name: string; path: string; freeBytes: number; totalBytes: number }
export type FolderPage = { path: string; parent: string | null; folders: { name: string; path: string }[] }
export type Plan = { id: string; mode: 'recycle' | 'permanent'; count: number; bytes: number; files: FileRow[]; warnings: string[] }
export type JobItem = { id: number; path: string; state: string; error: string | null }
