import { useState, type FormEvent } from 'react'
import { AlertTriangle, CircleSlash, ShieldAlert, ShieldCheck } from 'lucide-react'
import { Button } from '../ui'
import { apiClient } from '../../services'
import type { VerificationOutcome, VerificationReport } from '../../types'
import { cn } from '../../utils'

const MAX_EXAMPLES = 20
export const MIN_OVERRIDE_REASON = 10

const outcomeStyles: Record<VerificationOutcome, { title: string; box: string; text: string; Icon: typeof ShieldCheck }> = {
  Passed: {
    title: 'Checked against CSV: passed',
    box: 'bg-green-50 dark:bg-green-900/20 border-green-200 dark:border-green-800',
    text: 'text-green-800 dark:text-green-300',
    Icon: ShieldCheck,
  },
  PassedWithWarnings: {
    title: 'Checked against CSV: passed with warnings',
    box: 'bg-amber-50 dark:bg-amber-900/20 border-amber-200 dark:border-amber-800',
    text: 'text-amber-800 dark:text-amber-300',
    Icon: AlertTriangle,
  },
  Blocked: {
    title: 'Blocked by CSV check: download locked',
    box: 'bg-red-50 dark:bg-red-900/20 border-red-200 dark:border-red-800',
    text: 'text-red-800 dark:text-red-300',
    Icon: ShieldAlert,
  },
  NotChecked: {
    title: 'Not checked against CSV',
    box: 'bg-slate-50 dark:bg-slate-800 border-slate-200 dark:border-slate-700',
    text: 'text-slate-700 dark:text-slate-300',
    Icon: CircleSlash,
  },
}

const plural = (count: number, one: string, many: string) => `${count} ${count === 1 ? one : many}`

const exampleKind: Record<string, string> = {
  wrong: 'barcode wrong',
  'not-read': 'barcode not read',
  'text-wrong': 'printed number wrong',
  'text-not-read': 'printed number not read',
}

interface VerificationPanelProps {
  /** Null/undefined on a successful result means nothing was checked. */
  verification?: VerificationReport | null
  className?: string
}

/** The CSV check result of one job: outcome, headline, per-lane diagnosis and example rows. */
export function VerificationPanel({ verification, className }: VerificationPanelProps) {
  const [showExamples, setShowExamples] = useState(false)
  const outcome: VerificationOutcome = verification?.outcome ?? 'NotChecked'
  const style = outcomeStyles[outcome] ?? outcomeStyles.NotChecked
  const checked = verification != null && outcome !== 'NotChecked'

  const lanes = verification?.lanes ?? []
  const notRead = lanes.reduce((sum, lane) => sum + lane.notRead, 0)
  const textNotRead = lanes.reduce((sum, lane) => sum + lane.textNotRead, 0)
  const examples = (verification?.examples ?? []).slice(0, MAX_EXAMPLES)

  return (
    <div
      data-testid="verification-panel"
      data-outcome={outcome}
      className={cn('mt-3 rounded-lg border p-3 text-sm space-y-2', style.box, className)}
    >
      <div className={cn('flex items-center gap-2 font-medium', style.text)}>
        <style.Icon aria-hidden="true" className="w-4 h-4 flex-shrink-0" />
        <span>{style.title}</span>
      </div>

      {verification?.headline && <p className={style.text}>{verification.headline}</p>}

      {checked && (
        <p className="text-xs text-slate-600 dark:text-slate-400">
          {verification.mode} check · {verification.rowsChecked} of {verification.csvRows} CSV rows checked ·{' '}
          {verification.pdfPages} PDF pages
        </p>
      )}

      {verification?.csvPath && (
        <p className="text-xs text-slate-600 dark:text-slate-400 break-all" data-testid="verification-csv">
          CSV used: {verification.csvPath}
        </p>
      )}

      {checked && (notRead > 0 || textNotRead > 0) && (
        <p className="text-xs text-amber-800 dark:text-amber-300">
          {[
            notRead > 0 ? `${plural(notRead, 'barcode', 'barcodes')} not read` : null,
            textNotRead > 0 ? `${plural(textNotRead, 'printed number', 'printed numbers')} not read` : null,
          ]
            .filter(Boolean)
            .join(' · ')}
        </p>
      )}

      {lanes.length > 0 && (
        <ul className="space-y-0.5 text-xs">
          {lanes.map(lane => (
            <li
              key={lane.lane}
              className={
                lane.wrong > 0 || lane.textWrong > 0
                  ? 'text-red-700 dark:text-red-400'
                  : 'text-slate-700 dark:text-slate-300'
              }
            >
              {lane.summary}
            </li>
          ))}
        </ul>
      )}

      {examples.length > 0 && (
        <div>
          <button
            type="button"
            onClick={() => setShowExamples(v => !v)}
            aria-expanded={showExamples}
            className="text-xs font-medium text-primary-700 dark:text-primary-400 hover:underline"
          >
            {showExamples ? 'Hide examples' : `Show ${examples.length} example${examples.length === 1 ? '' : 's'}`}
          </button>
          {showExamples && (
            <div className="mt-2 overflow-x-auto">
              <table className="w-full text-xs text-left">
                <thead className="text-slate-500 dark:text-slate-400">
                  <tr>
                    <th className="pr-3 font-medium">Row</th>
                    <th className="pr-3 font-medium">Lane</th>
                    <th className="pr-3 font-medium">Expected</th>
                    <th className="pr-3 font-medium">Found</th>
                    <th className="font-medium">Problem</th>
                  </tr>
                </thead>
                <tbody className="text-slate-800 dark:text-slate-200">
                  {examples.map((example, index) => (
                    <tr key={`${example.row}-${example.lane}-${example.kind}-${index}`}>
                      <td className="pr-3">{example.row}</td>
                      <td className="pr-3">{example.lane}</td>
                      <td className="pr-3 font-mono">{example.expected}</td>
                      <td className="pr-3 font-mono">{example.actual ?? '(not read)'}</td>
                      <td>{exampleKind[example.kind] ?? example.kind}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}
    </div>
  )
}

interface OverrideFormProps {
  jobId?: string
  onOverridden: (downloadUrl: string) => void
}

/** "Download anyway" for a blocked job: needs a reason (stored with the job) of at least 10 characters. */
export function OverrideForm({ jobId, onOverridden }: OverrideFormProps) {
  const [reason, setReason] = useState('')
  const [submitting, setSubmitting] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const trimmed = reason.trim()
  const canSubmit = trimmed.length >= MIN_OVERRIDE_REASON && !submitting && !!jobId

  const handleSubmit = async (event: FormEvent) => {
    event.preventDefault()
    if (!canSubmit || !jobId) return

    setSubmitting(true)
    setError(null)
    try {
      const result = await apiClient.overrideVerification(jobId, trimmed)
      onOverridden(result.downloadUrl)
    } catch (err) {
      // 400 (reason too short), 404, 409 (not blocked / already overridden) and 503 carry a message for the operator.
      setError(err instanceof Error && err.message ? err.message : 'The override could not be saved.')
      setSubmitting(false)
    }
  }

  if (!jobId) {
    return (
      <p className="mt-2 text-xs text-red-700 dark:text-red-400">
        This job has no job id, so it cannot be unlocked here.
      </p>
    )
  }

  return (
    <form onSubmit={handleSubmit} className="mt-3 space-y-2">
      <label className="block text-xs font-medium text-slate-700 dark:text-slate-300" htmlFor={`override-${jobId}`}>
        Download anyway: why is this job OK to print?
      </label>
      <textarea
        id={`override-${jobId}`}
        value={reason}
        onChange={event => setReason(event.target.value)}
        placeholder="Reason and your name"
        rows={2}
        disabled={submitting}
        className="input w-full text-sm"
      />
      <div className="flex items-center justify-between gap-2">
        <span className="text-xs text-slate-500 dark:text-slate-400">
          At least {MIN_OVERRIDE_REASON} characters; stored with the job.
        </span>
        <Button type="submit" variant="destructive" size="sm" disabled={!canSubmit} loading={submitting}>
          Download anyway
        </Button>
      </div>
      {error && (
        <p role="alert" className="text-xs text-red-700 dark:text-red-400">
          {error}
        </p>
      )}
    </form>
  )
}
