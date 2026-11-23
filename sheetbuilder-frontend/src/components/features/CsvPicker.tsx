import { useEffect, useState } from 'react'
import { ArrowUp, FileText, Folder, Home } from 'lucide-react'
import { Button, LoadingSpinner } from '../ui'
import { apiClient } from '../../services'
import type { CermEntry } from '../../types'
import { parentFolder } from './useCsvLookups'

interface CsvPickerProps {
  /** Folder relative to the Cerm root to open first ('' = root). */
  startFolder: string
  onSelect: (entry: CermEntry) => void
  onCancel: () => void
}

const browse = (path: string) => apiClient.browseCerm(path)

/** Server-side file browser on Cerm, confined to the Cerm root, for picking a job's CSV. */
export function CsvPicker({ startFolder, onSelect, onCancel }: CsvPickerProps) {
  const [path, setPath] = useState(startFolder)
  const [entries, setEntries] = useState<CermEntry[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [attempt, setAttempt] = useState(0)

  useEffect(() => {
    let current = true
    setLoading(true)
    setError(null)
    browse(path).then(
      list => {
        if (!current) return
        setEntries(list)
        setLoading(false)
      },
      (err: unknown) => {
        if (!current) return
        setEntries([])
        setError(err instanceof Error ? err.message : 'Could not list this folder.')
        setLoading(false)
      }
    )
    return () => {
      current = false
    }
  }, [path, attempt])

  return (
    <div
      data-testid="csv-picker"
      className="mt-2 rounded-lg border border-slate-200 dark:border-slate-700 bg-white dark:bg-slate-900"
    >
      <div className="flex items-center justify-between gap-2 px-3 py-2 border-b border-slate-200 dark:border-slate-700">
        <div className="min-w-0">
          <p className="text-xs font-medium text-slate-900 dark:text-slate-100">Choose CSV on Cerm</p>
          <p className="text-xs text-slate-500 dark:text-slate-400 truncate" title={path || 'Cerm'}>
            Cerm{path ? ` / ${path.split('/').join(' / ')}` : ''}
          </p>
        </div>
        <div className="flex items-center gap-1 flex-shrink-0">
          <Button
            variant="ghost"
            size="sm"
            onClick={() => setPath(parentFolder(path))}
            disabled={path === '' || loading}
            aria-label="Up one folder"
          >
            <ArrowUp className="w-4 h-4" />
          </Button>
          <Button
            variant="ghost"
            size="sm"
            onClick={() => setPath('')}
            disabled={path === '' || loading}
            aria-label="Cerm root"
          >
            <Home className="w-4 h-4" />
          </Button>
        </div>
      </div>

      <div className="max-h-64 overflow-y-auto">
        {loading ? (
          <div className="px-3 py-4">
            <LoadingSpinner size="sm" text="Loading folder…" />
          </div>
        ) : error ? (
          <div className="px-3 py-3 space-y-2">
            <p role="alert" className="text-xs text-red-700 dark:text-red-400">{error}</p>
            <Button variant="outline" size="sm" onClick={() => setAttempt(a => a + 1)}>
              Try again
            </Button>
          </div>
        ) : entries.length === 0 ? (
          <p className="px-3 py-3 text-xs text-slate-500 dark:text-slate-400">No folders or CSV files here.</p>
        ) : (
          <ul className="divide-y divide-slate-100 dark:divide-slate-800">
            {entries.map(entry => (
              <li key={entry.relativePath}>
                <button
                  type="button"
                  onClick={() => (entry.isFolder ? setPath(entry.relativePath) : onSelect(entry))}
                  className="w-full flex items-center gap-2 px-3 py-1.5 text-left text-sm hover:bg-slate-50 dark:hover:bg-slate-800"
                >
                  {entry.isFolder ? (
                    <Folder aria-hidden="true" className="w-4 h-4 text-amber-500 flex-shrink-0" />
                  ) : (
                    <FileText aria-hidden="true" className="w-4 h-4 text-primary-600 flex-shrink-0" />
                  )}
                  <span className="truncate text-slate-800 dark:text-slate-200">{entry.name}</span>
                </button>
              </li>
            ))}
          </ul>
        )}
      </div>

      <div className="flex justify-end px-3 py-2 border-t border-slate-200 dark:border-slate-700">
        <Button variant="ghost" size="sm" onClick={onCancel}>
          Cancel
        </Button>
      </div>
    </div>
  )
}
