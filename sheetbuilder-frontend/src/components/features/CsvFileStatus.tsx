import { AlertTriangle, FileCheck2, Loader2 } from 'lucide-react'
import { Button } from '../ui'
import type { CermEntry } from '../../types'
import { CsvPicker } from './CsvPicker'
import { parentFolder, type CsvFileState } from './useCsvLookups'

interface CsvFileStatusProps {
  state?: CsvFileState
  picking: boolean
  disabled?: boolean
  onPick: () => void
  onCancelPick: () => void
  onSelect: (entry: CermEntry) => void
}

/** One queued file's CSV: lookup state, the CSV it will be checked against, or a way to pick one on Cerm. */
export function CsvFileStatus({ state, picking, disabled = false, onPick, onCancelPick, onSelect }: CsvFileStatusProps) {
  if (!state) return null

  const startFolder =
    state.status === 'missing' ? state.startFolder : state.status === 'found' ? parentFolder(state.display) : ''

  return (
    <div className="mt-2 pl-11 text-xs">
      {state.status === 'loading' && (
        <p className="flex items-center gap-1.5 text-slate-500 dark:text-slate-400">
          <Loader2 aria-hidden="true" className="w-3.5 h-3.5 animate-spin" />
          <span>Looking up CSV…</span>
        </p>
      )}

      {state.status === 'found' && (
        <div className="flex items-center justify-between gap-2">
          <p className="flex items-center gap-1.5 min-w-0 text-green-700 dark:text-green-400">
            <FileCheck2 aria-hidden="true" className="w-3.5 h-3.5 flex-shrink-0" />
            <span className="truncate" title={state.display}>{`CSV: ${state.display}`}</span>
          </p>
          {!picking && !disabled && (
            <Button variant="ghost" size="sm" className="text-xs px-2 py-0.5" onClick={onPick}>
              Change CSV
            </Button>
          )}
        </div>
      )}

      {state.status === 'missing' && (
        <div className="flex items-center justify-between gap-2">
          <p className="flex items-center gap-1.5 min-w-0 text-amber-700 dark:text-amber-400">
            <AlertTriangle aria-hidden="true" className="w-3.5 h-3.5 flex-shrink-0" />
            <span>{state.message}</span>
          </p>
          {!picking && (
            <Button
              variant="outline"
              size="sm"
              className="text-xs px-2 py-0.5 flex-shrink-0"
              onClick={onPick}
              disabled={disabled}
            >
              Choose CSV on Cerm
            </Button>
          )}
        </div>
      )}

      {state.status === 'missing' && !picking && !disabled && state.candidates.length > 0 && (
        <ul aria-label="Possible CSVs" className="mt-1 space-y-0.5">
          {state.candidates.map(path => (
            <li key={path} className="flex items-center justify-between gap-2">
              <span className="truncate text-slate-600 dark:text-slate-300" title={path}>{path}</span>
              <Button
                variant="ghost"
                size="sm"
                className="text-xs px-2 py-0.5 flex-shrink-0"
                onClick={() => onSelect({ name: path.slice(path.lastIndexOf('/') + 1), relativePath: path, isFolder: false })}
              >
                Use this CSV
              </Button>
            </li>
          ))}
        </ul>
      )}

      {picking && <CsvPicker startFolder={startFolder} onSelect={onSelect} onCancel={onCancelPick} />}
    </div>
  )
}
