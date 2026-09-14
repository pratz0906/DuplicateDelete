let token = ''

export async function request(path: string, init: RequestInit = {}): Promise<Response> {
  const headers = new Headers(init.headers)
  // Session bootstrap also sends the header; the token is not known until it returns.
  headers.set('X-App-Token', token)
  if (init.body) headers.set('Content-Type', 'application/json')
  const response = await fetch(`/api${path}`, { ...init, headers, credentials: 'same-origin' })
  if (!response.ok) {
    let message = `Request failed (${response.status})`
    try {
      const error = await response.json() as { error?: string }
      if (error.error) message = error.error
    } catch { /* Some infrastructure failures have no JSON body. */ }
    throw new Error(message)
  }
  return response
}

export async function api<T>(path: string, body?: unknown): Promise<T> {
  const response = await request(path, body === undefined ? {} : { method: 'POST', body: JSON.stringify(body) })
  return response.json() as Promise<T>
}

export async function connect(): Promise<void> {
  token = ''
  const session = await api<{ token: string }>('/session')
  if (!session.token) throw new Error('The server did not provide an application token.')
  token = session.token
}

export function bytes(value: number): string {
  if (!value) return '0 B'
  const unit = Math.min(4, Math.floor(Math.log(value) / Math.log(1024)))
  return `${(value / 1024 ** unit).toLocaleString(undefined, { maximumFractionDigits: unit ? 1 : 0 })} ${['B', 'KB', 'MB', 'GB', 'TB'][unit]}`
}

export function active(job: { state: string } | null): boolean {
  return job?.state === 'queued' || job?.state === 'running'
}
