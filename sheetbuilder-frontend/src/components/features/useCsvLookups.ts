import { useCallback, useRef, useState } from 'react'
import { apiClient } from '../../services'
import type { CermEntry, CsvLookupResult, CsvSource } from '../../types'

/** CSV state of one queued file. */
export type CsvFileState =
  | { status: 'loading' }
  /**
   * csvPath is sent with the upload; display is the path relative to the Cerm root. source: 'lookup' when the
   * lookup found it by name, 'operator' when the operator picked it.
   */
  | { status: 'found'; csvPath: string; display: string; source: CsvSource }
  /** Not found, ambiguous or lookup error; the operator can pick a CSV starting in startFolder. */
  | { status: 'missing'; message: string; startFolder: string; candidates: string[] }

const locate = (fileName: string) => apiClient.locateCsv(fileName)

export const parentFolder = (relativePath: string): string => {
  const cut = relativePath.lastIndexOf('/')
  return cut > 0 ? relativePath.slice(0, cut) : ''
}

/** Possible CSVs best first: the server's scored order when present, else the plain candidate list. */
export const orderedCandidates = (result: CsvLookupResult): string[] =>
  result.scored && result.scored.length > 0
    ? [...result.scored].sort((a, b) => b.score - a.score).map(c => c.path)
    : result.candidates

const fromLookup = (result: CsvLookupResult): CsvFileState => {
  if (result.status === 'found' && result.csvPath) {
    return { status: 'found', csvPath: result.csvPath, display: result.candidates[0] ?? result.csvPath, source: 'lookup' }
  }

  const candidates = orderedCandidates(result)
  const firstCandidate = candidates[0]
  return {
    status: 'missing',
    message: result.message || 'No CSV found for this file.',
    candidates,
    startFolder: result.nearestFolder ?? (firstCandidate ? parentFolder(parentFolder(firstCandidate)) : ''),
  }
}

/**
 * Per-file CSV lookup for the upload queue. A lookup starts as soon as a file is queued and may take ~20 s
 * on a cold Cerm index; it never blocks adding other files. The operator's own pick always wins over a
 * lookup that answers later.
 */
export function useCsvLookups() {
  // Refs are the source of truth so the (long-running) queue loop always reads the latest state.
  const statesRef = useRef(new Map<File, CsvFileState>())
  const pendingRef = useRef(new Map<File, Promise<void>>())
  const [, setVersion] = useState(0)

  const update = useCallback((file: File, state: CsvFileState) => {
    statesRef.current.set(file, state)
    setVersion(v => v + 1)
  }, [])

  /** Starts lookups for newly queued files and forgets files that left the queue. */
  const sync = useCallback((files: File[]) => {
    const queued = new Set(files)
    for (const file of [...statesRef.current.keys()]) {
      if (!queued.has(file)) {
        statesRef.current.delete(file)
        pendingRef.current.delete(file)
      }
    }

    for (const file of files) {
      if (statesRef.current.has(file)) continue

      statesRef.current.set(file, { status: 'loading' })
      const stillWaiting = () => statesRef.current.get(file)?.status === 'loading'
      const pending = locate(file.name)
        .then(
          result => {
            if (stillWaiting()) update(file, fromLookup(result))
          },
          (error: unknown) => {
            if (stillWaiting()) {
              const reason = error instanceof Error ? error.message : 'unknown error'
              update(file, { status: 'missing', message: `CSV lookup failed: ${reason}`, startFolder: '', candidates: [] })
            }
          }
        )
        .finally(() => {
          if (pendingRef.current.get(file) === pending) pendingRef.current.delete(file)
        })
      pendingRef.current.set(file, pending)
    }
    setVersion(v => v + 1)
  }, [update])

  /** The operator picked a CSV on Cerm (path relative to the Cerm root). */
  const choose = useCallback((file: File, entry: CermEntry) => {
    update(file, { status: 'found', csvPath: entry.relativePath, display: entry.relativePath, source: 'operator' })
  }, [update])

  const get = useCallback((file: File) => statesRef.current.get(file), [])

  /** Waits for a running lookup, then returns the CSV to send and who chose it (undefined = not checked). */
  const resolveCsv = useCallback(
    async (file: File): Promise<{ csvPath: string; csvSource: CsvSource } | undefined> => {
      const pending = pendingRef.current.get(file)
      if (pending) await pending
      const state = statesRef.current.get(file)
      return state?.status === 'found' ? { csvPath: state.csvPath, csvSource: state.source } : undefined
    },
    []
  )

  return { sync, choose, get, resolveCsv }
}
