import { useState } from 'react'
import { Download, CheckCircle, Clock, FileText, ArrowRight, ShieldAlert } from 'lucide-react'
import { Card, CardContent, Button } from '../ui'
import { FixedBarcodeConfirmForm, OverrideForm, VerificationPanel } from './VerificationPanel'
import type { ConfirmFixedResponse, PdfProcessingResponse } from '../../types'
import { formatDuration, formatMs, formatRelativeTime } from '../../utils'
import { useDownloadFile } from '../../services'
import toast from 'react-hot-toast'

interface ProcessingResultsProps {
  results: PdfProcessingResponse[]
  className?: string
}

interface ResultCardProps {
  result: PdfProcessingResponse
  timestamp: Date
}

function ResultCard({ result, timestamp }: ResultCardProps) {
  const { mutate: downloadFile, isPending: isDownloading } = useDownloadFile()
  // Set once the operator overrides a blocked job; the backend then hands out the job's download URL.
  const [unlockedUrl, setUnlockedUrl] = useState<string | null>(null)
  // The report returned by a fixed-barcode confirmation replaces the one the job finished with.
  const [report, setReport] = useState(result.verification)
  const locked = result.downloadLocked === true && !unlockedUrl
  const downloadUrl = unlockedUrl ?? result.downloadUrl ?? null
  const blocked = result.success && locked

  const startDownload = (url: string | null) => {
    if (url && result.outputFileName) {
      downloadFile(
        { downloadUrl: url, fileName: result.outputFileName },
        {
          onSuccess: () => {
            toast.success('Download started!')
          },
          onError: () => {
            toast.error('Failed to download file')
          },
        }
      )
    }
  }

  const handleDownload = () => startDownload(locked ? null : downloadUrl)

  const unconfirmedFixed = (report?.fixedBarcodes ?? []).filter(f => !f.confirmedBy)
  const hasUnconfirmedFixed = unconfirmedFixed.length > 0

  const handleConfirmed = (confirmed: ConfirmFixedResponse) => {
    if (confirmed.verification) setReport(confirmed.verification)
    if (!confirmed.released) return
    const url = confirmed.downloadUrl ?? result.downloadUrl ?? `/api/pdf/jobs/${result.jobId}/download`
    setUnlockedUrl(url)
    toast.success('Fixed barcode confirmed: download unlocked')
    startDownload(url)
  }

  // The job changed elsewhere (released, overridden or confirmed): take the server's current report and lock.
  const handleRefreshed = (current: PdfProcessingResponse) => {
    if (current.verification) setReport(current.verification)
    if (current.downloadLocked !== false) return
    const url = current.downloadUrl ?? result.downloadUrl ?? `/api/pdf/jobs/${result.jobId}/download`
    setUnlockedUrl(url)
    toast.success('Download unlocked')
    startDownload(url)
  }

  const handleOverridden = (url: string) => {
    setUnlockedUrl(url)
    toast.success('Override saved: download unlocked')
    startDownload(url)
  }

  return (
    <Card className="hover:shadow-lg transition-all duration-200">
      <CardContent className="p-6">
        <div className="flex items-start justify-between">
          <div className="flex items-start space-x-4 flex-1">
            {/* Status Icon */}
            <div className={`w-10 h-10 rounded-full flex items-center justify-center ${
              result.success && !blocked
                ? 'bg-green-100 dark:bg-green-900/30' 
                : 'bg-red-100 dark:bg-red-900/30'
            }`}>
              {blocked ? (
                <ShieldAlert className="w-5 h-5 text-red-600" />
              ) : result.success ? (
                <CheckCircle className="w-5 h-5 text-green-600" />
              ) : (
                <Clock className="w-5 h-5 text-red-600" />
              )}
            </div>

            {/* File Info */}
            <div className="flex-1 min-w-0">
              <div className="flex items-center space-x-2 mb-1">
                <FileText className="w-4 h-4 text-slate-500" />
                <h3 className="text-sm font-medium text-slate-900 dark:text-slate-100 truncate">
                  {result.outputFileName || 'Processing Result'}
                </h3>
              </div>
              
              <p className="text-xs text-slate-500 dark:text-slate-400 mb-2">
                {formatRelativeTime(timestamp)}
              </p>

              {result.success ? (
                <div className="space-y-1">
                  <p className="text-sm text-green-700 dark:text-green-400">
                    ✓ {result.message}
                  </p>
                  
                  <div className="flex items-center space-x-4 text-xs text-slate-600 dark:text-slate-400">
                    <div className="flex items-center space-x-1">
                      <span>Input:</span>
                      <span className="font-medium">{result.inputPages} pages</span>
                    </div>
                    <ArrowRight className="w-3 h-3" />
                    <div className="flex items-center space-x-1">
                      <span>Output:</span>
                      <span className="font-medium">{result.outputPages} sheets</span>
                    </div>
                    <div
                      className="flex items-center space-x-1"
                      title="Total: upload, imposition and check, as you waited for it. Imposition: the sheet building alone."
                    >
                      <Clock className="w-3 h-3" />
                      {result.totalTimeMs != null ? (
                        <span>
                          {formatMs(result.totalTimeMs)}
                          <span className="text-slate-400"> (imposition {formatDuration(result.processingTime)})</span>
                        </span>
                      ) : (
                        <span>imposition {formatDuration(result.processingTime)}</span>
                      )}
                    </div>
                  </div>

                  <VerificationPanel verification={report} />
                  {blocked && hasUnconfirmedFixed && (
                    <FixedBarcodeConfirmForm
                      jobId={result.jobId}
                      barcodes={unconfirmedFixed}
                      onConfirmed={handleConfirmed}
                      onRefreshed={handleRefreshed}
                    />
                  )}
                  {blocked && <OverrideForm jobId={result.jobId} onOverridden={handleOverridden} />}
                </div>
              ) : (
                <p className="text-sm text-red-700 dark:text-red-400">
                  ✗ {result.message || 'Processing failed'}
                </p>
              )}
            </div>
          </div>

          {/* Download Button */}
          {result.success && (
            <Button
              variant="secondary"
              size="sm"
              onClick={handleDownload}
              loading={isDownloading}
              disabled={locked || !downloadUrl}
              title={locked ? 'Locked: the CSV check blocked this job' : undefined}
              className="ml-4 flex-shrink-0"
            >
              <Download className="w-4 h-4" />
              Download
            </Button>
          )}
        </div>
      </CardContent>
    </Card>
  )
}

export function ProcessingResults({ results, className }: ProcessingResultsProps) {
  if (results.length === 0) {
    return (
      <Card className={className}>
        <CardContent className="p-12 text-center">
          <FileText className="w-12 h-12 text-slate-300 dark:text-slate-600 mx-auto mb-4" />
          <h3 className="text-lg font-medium text-slate-900 dark:text-slate-100 mb-2">
            No Processing Results
          </h3>
          <p className="text-slate-600 dark:text-slate-400">
            Upload and process a PDF file to see results here.
          </p>
        </CardContent>
      </Card>
    )
  }

  return (
    <div className={className}>
      <div className="flex items-center justify-between mb-6">
        <h2 className="text-xl font-semibold text-slate-900 dark:text-slate-100">
          Processing Results
        </h2>
        <span className="text-sm text-slate-500 dark:text-slate-400">
          {results.length} result{results.length !== 1 ? 's' : ''}
        </span>
      </div>

      <div className="space-y-4">
        {results.map((result, index) => (
          <ResultCard
            // New results are prepended, so count from the end to keep each card's (override) state attached.
            key={`${result.jobId ?? 'result'}-${results.length - index}`}
            result={result}
            timestamp={new Date(Date.now() - index * 60000)} // Mock timestamps
          />
        ))}
      </div>
    </div>
  )
}