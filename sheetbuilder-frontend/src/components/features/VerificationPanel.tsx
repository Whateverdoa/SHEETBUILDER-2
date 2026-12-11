import { useState, type FormEvent } from 'react'
import { AlertTriangle, CircleSlash, ShieldAlert, ShieldCheck } from 'lucide-react'
import { Button } from '../ui'
import { apiClient } from '../../services'
import { ApiError } from '../../services/api-client'
import type {
  ConfirmFixedResponse,
  FixedBarcodeFinding,
  LaneReport,
  PdfProcessingResponse,
  VerificationOutcome,
  VerificationReport,
} from '../../types'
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
          {verification.selection === 'FirstAndLast' &&
            (verification.fallbackRows != null
              ? ` (no roll structure: first and last ${verification.fallbackRows} rows)`
              : ' (no roll structure: first and last rows)')}
        </p>
      )}

      {(verification?.rollProblems ?? []).length > 0 && (
        <ul className="space-y-0.5 text-xs" data-testid="roll-problems">
          {verification!.rollProblems!.map((text, i) => (
            <li key={i} className="text-red-700 dark:text-red-400">{text}</li>
          ))}
        </ul>
      )}

      {(verification?.rollWarnings ?? []).length > 0 && (
        <ul className="space-y-0.5 text-xs" data-testid="roll-warnings">
          {verification!.rollWarnings!.map((text, i) => (
            <li key={i} className="text-amber-800 dark:text-amber-300">{text}</li>
          ))}
        </ul>
      )}

      {(verification?.fixedBarcodes ?? []).length > 0 && (
        <ul className="space-y-0.5 text-xs" data-testid="fixed-barcodes">
          {verification!.fixedBarcodes!.map((finding, i) => (
            <li
              key={i}
              className={
                finding.confirmedBy
                  ? 'text-slate-600 dark:text-slate-400'
                  : 'text-red-700 dark:text-red-400'
              }
            >
              {finding.message}
            </li>
          ))}
        </ul>
      )}

      {(verification?.notes ?? []).length > 0 && (
        <ul className="space-y-0.5 text-xs" data-testid="verification-notes">
          {verification!.notes!.map((text, i) => (
            <li key={i} className="text-slate-600 dark:text-slate-400">{text}</li>
          ))}
        </ul>
      )}

      {verification?.csvPath && (
        <p className="text-xs text-slate-600 dark:text-slate-400 break-all" data-testid="verification-csv">
          CSV used: {verification.csvPath}
        </p>
      )}

      {verification?.csvChoice && (
        <div className="space-y-1 text-xs" data-testid="verification-csv-choice">
          <p className="text-slate-600 dark:text-slate-400">Chosen by: {verification.csvChoice.chosenBy}</p>
          {verification.csvChoice.operatorMessage && (
            <p
              className="whitespace-pre-line rounded border border-amber-300 bg-amber-50 p-2 text-amber-900 dark:border-amber-700 dark:bg-amber-950 dark:text-amber-200"
              data-testid="verification-csv-message"
            >
              {verification.csvChoice.operatorMessage}
            </p>
          )}
          {verification.csvChoice.operatorMessage && verification.csvChoice.candidates.length > 0 && (
            <ul className="space-y-0.5 text-slate-600 dark:text-slate-400" data-testid="verification-csv-candidates">
              {verification.csvChoice.candidates.map(candidate => {
                const sample = verification.csvChoice!.samples.find(s => s.csvPath === candidate.path)
                return (
                  <li key={candidate.path} className="break-all">
                    {candidate.path} · score {candidate.score}
                    {sample ? ` · ${sample.matched}/${sample.sampled} matched` : ''}
                  </li>
                )
              })}
            </ul>
          )}
        </div>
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
              {lane.verifiedBy && (
                <span data-testid={`lane-evidence-${lane.lane}`} className="ml-2 text-slate-500 dark:text-slate-400">
                  {laneEvidence(lane)}
                </span>
              )}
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

export const MIN_CONFIRM_NAME = 2

interface FixedBarcodeConfirmFormProps {
  jobId?: string
  /** The unconfirmed extra barcodes; one confirmation covers all of them. */
  barcodes?: FixedBarcodeFinding[]
  onConfirmed: (result: ConfirmFixedResponse) => void
  /** The job changed under the operator (409): its current result, read back from the server. */
  onRefreshed?: (result: PdfProcessingResponse) => void
}

/** 409 codes meaning the job is no longer what the form was shown for: refresh it instead of showing an error. */
const STALE_JOB_CODES = new Set(['not-blocked', 'already-overridden', 'nothing-to-confirm'])

const conflictCode = (err: unknown): string | undefined => {
  if (!(err instanceof ApiError) || err.status !== 409) return undefined
  const body = err.body
  return body && typeof body === 'object' && 'code' in body && typeof body.code === 'string' ? body.code : undefined
}

/** "This is fixed artwork" for a blocked job with extra barcodes: needs a name and a reason, stored per customer/format. */
export function FixedBarcodeConfirmForm({ jobId, barcodes = [], onConfirmed, onRefreshed }: FixedBarcodeConfirmFormProps) {
  const [name, setName] = useState('')
  const [reason, setReason] = useState('')
  const [submitting, setSubmitting] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const trimmedName = name.trim()
  const trimmedReason = reason.trim()
  const canSubmit =
    trimmedName.length >= MIN_CONFIRM_NAME && trimmedReason.length >= MIN_OVERRIDE_REASON && !submitting && !!jobId

  const handleSubmit = async (event: FormEvent) => {
    event.preventDefault()
    if (!canSubmit || !jobId) return

    setSubmitting(true)
    setError(null)
    try {
      onConfirmed(await apiClient.confirmFixedBarcodes(jobId, trimmedName, trimmedReason))
    } catch (err) {
      const code = conflictCode(err)
      if (code && STALE_JOB_CODES.has(code)) {
        // Released, overridden or confirmed elsewhere: show what the server now has for this job.
        try {
          const current = await apiClient.getJobResult(jobId)
          if (current) {
            onRefreshed?.(current)
            return
          }
        } catch {
          // fall through to the error below
        }
        setError('This job was changed elsewhere and could not be reloaded; reload the page.')
        return
      }
      setError(err instanceof Error && err.message ? err.message : 'The confirmation could not be saved.')
    } finally {
      setSubmitting(false)
    }
  }

  if (!jobId) return null

  return (
    <form onSubmit={handleSubmit} className="mt-3 space-y-2">
      <p className="text-xs font-medium text-slate-700 dark:text-slate-300">
        Are these extra barcodes fixed artwork on every label? Submitting confirms all extra barcodes listed below as
        fixed artwork.
      </p>
      {barcodes.length > 0 && (
        <ul className="list-disc pl-5 text-xs font-mono text-slate-700 dark:text-slate-300" data-testid="confirm-fixed-list">
          {barcodes.map((finding, i) => (
            <li key={i}>{`${finding.symbology} '${finding.value}'`}</li>
          ))}
        </ul>
      )}
      <label className="block text-xs font-medium text-slate-700 dark:text-slate-300" htmlFor={`confirm-name-${jobId}`}>
        Name
      </label>
      <input
        id={`confirm-name-${jobId}`}
        value={name}
        onChange={event => setName(event.target.value)}
        disabled={submitting}
        className="input w-full text-sm"
      />
      <label className="block text-xs font-medium text-slate-700 dark:text-slate-300" htmlFor={`confirm-reason-${jobId}`}>
        Reason
      </label>
      <textarea
        id={`confirm-reason-${jobId}`}
        value={reason}
        onChange={event => setReason(event.target.value)}
        rows={2}
        disabled={submitting}
        className="input w-full text-sm"
      />
      <div className="flex items-center justify-between gap-2">
        <span className="text-xs text-slate-500 dark:text-slate-400">
          Name at least {MIN_CONFIRM_NAME} and reason at least {MIN_OVERRIDE_REASON} characters; remembered for this customer and format.
        </span>
        <Button type="submit" variant="destructive" size="sm" disabled={!canSubmit} loading={submitting}>
          This is fixed artwork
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

const symbologyNames: Record<string, string> = {
  QR_CODE: 'QR', DATA_MATRIX: 'DataMatrix', CODE_128: 'Code 128', CODE_39: 'Code 39', CODE_93: 'Code 93',
  CODABAR: 'Codabar', EAN_13: 'EAN-13', EAN_8: 'EAN-8', UPC_A: 'UPC-A', UPC_E: 'UPC-E', ITF: 'ITF',
  RSS_14: 'GS1 DataBar', RSS_EXPANDED: 'GS1 DataBar Expanded', PDF_417: 'PDF417',
}

/** "Code 39 · barcode + text", "printed value only", "not checked" (Stage 1 lane evidence). */
function laneEvidence(lane: LaneReport): string {
  if (lane.verifiedBy === 'NotChecked') return 'not checked'
  if (lane.verifiedBy === 'Text') return 'printed value only'
  const types = (lane.symbologies ?? []).map(t => symbologyNames[t] ?? t).join(', ')
  const how = lane.verifiedBy === 'Both' ? 'barcode + text' : 'barcode'
  return types ? `${types} · ${how}` : how
}
