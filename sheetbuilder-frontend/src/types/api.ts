export type VerificationMode = 'Off' | 'Rolls'
/** Reports of old jobs can still carry the retired Quick/Full modes; they are displayed as stored. */
export type ReportMode = VerificationMode | 'Quick' | 'Full'

export type VerificationOutcome = 'Passed' | 'PassedWithWarnings' | 'Blocked' | 'NotChecked'

export interface PdfProcessingRequest {
  pdfFile: File
  rotationAngle: number
  order: 'Norm' | 'Rev'
  /** CSV to check against: absolute (from locate) or relative to the Cerm root (from browse). */
  csvPath?: string
  /**
   * Who chose csvPath: 'lookup' = the upload screen located it by name (the server confirms it by content),
   * 'operator' = the operator picked it. Absent = 'operator' on the server.
   */
  csvSource?: CsvSource
  verificationMode?: VerificationMode
}

export type CsvSource = 'lookup' | 'operator'

export interface LaneReport {
  lane: number
  ok: number
  wrong: number
  notRead: number
  textWrong: number
  textNotRead: number
  containsColumn: string | null
  summary: string
  /** Barcode types determined for the lane (Stage 1); absent in reports stored before it. */
  symbologies?: string[]
  /** What verified the lane (Stage 1). */
  verifiedBy?: 'Barcode' | 'Text' | 'Both' | 'NotChecked'
  /** Stable reason code when the lane could not be checked. */
  notCheckedReason?: string | null
}

export interface VerificationExample {
  row: number
  lane: number
  expected: string
  actual: string | null
  kind: 'wrong' | 'not-read' | 'text-wrong' | 'text-not-read'
}

export interface FixedBarcodeFinding {
  symbology: string
  value: string
  lanes: number[]
  rows: number
  confirmedBy: string | null
  confirmedAt: string | null
  message: string
}

export interface VerificationReport {
  /** Stable reason code when the job was Not checked (verification-off, no-csv, csv-layout-unknown, csv-layout-df-naar-csv, no-lane-verifiable). */
  notCheckedReason?: string | null
  outcome: VerificationOutcome
  headline: string
  mode: ReportMode
  csvRows: number
  pdfPages: number
  rowsChecked: number
  lanes: LaneReport[]
  examples: VerificationExample[]
  staticBarcodes: unknown[]
  /** CSV used for the check, relative to the Cerm root; absent when no CSV was used. */
  csvPath?: string | null
  selection?: 'RollBoundaries' | 'FirstAndLast'
  /** With FirstAndLast: rows taken from the start and from the end (absent on older reports). */
  fallbackRows?: number | null
  rollProblems?: string[]
  rollWarnings?: string[]
  fixedBarcodes?: FixedBarcodeFinding[]
  notes?: string[]
  /** How the CSV was chosen and what else was considered (absent on older reports). */
  csvChoice?: CsvChoice | null
  /** Stable reason code when the job was Blocked without a full check (csv-content-mismatch). */
  blockReason?: string | null
}

export interface CsvCandidate {
  /** Relative to the Cerm root, '/' separators. */
  path: string
  score: number
  run: number | null
}

/** What a CSV candidate's content showed against the PDF's sampled pages. */
export interface ContentSample {
  csvPath: string
  sampled: number
  matched: number
  pagesSampled?: number[]
  pagesMatched: number[]
  csvRows: number
}

export interface CsvChoice {
  chosenBy: 'operator' | 'folder' | 'name' | 'content' | 'name+content'
  candidates: CsvCandidate[]
  samples: ContentSample[]
  namePointedTo?: string | null
  /** Multi-line message for the operator (mismatch); lines are separated by newlines. */
  operatorMessage?: string | null
}

export interface CsvLookupResult {
  status: 'found' | 'ambiguous' | 'not-found'
  /** Absolute path on the server; send it back unchanged as csvPath. */
  csvPath: string | null
  /** Paths relative to the Cerm root. */
  candidates: string[]
  /** The possible CSVs with their name score, best first (same order as candidates when ambiguous). */
  scored?: CsvCandidate[]
  /** How a found CSV was chosen: by location of the PDF, or by name. */
  chosenBy?: 'folder' | 'name' | null
  /** Folder (relative to the Cerm root) to start the picker in. */
  nearestFolder: string | null
  message: string
}

export interface CermEntry {
  name: string
  relativePath: string
  isFolder: boolean
}

export interface OverrideVerificationResponse {
  success: boolean
  downloadLocked: boolean
  downloadUrl: string
}

export interface ConfirmFixedResponse {
  success: boolean
  released: boolean
  downloadLocked: boolean
  downloadUrl: string | null
  verification?: VerificationReport
}

export interface PdfProcessingResponse {
  success: boolean
  message?: string
  outputFileName?: string
  downloadUrl?: string | null
  /** Imposition only, as measured by the server ("hh:mm:ss.fff"). */
  processingTime: string
  /** What the operator waited: upload + imposition + check, measured in the browser. */
  totalTimeMs?: number
  inputPages: number
  outputPages: number
  jobId?: string
  /** Null only when processing failed before verification ran. */
  verification?: VerificationReport | null
  /** True while a Blocked job has no override; downloadUrl is then absent. */
  downloadLocked?: boolean
}

export interface HealthResponse {
  status: string
  timestamp: string
  service: string
}

export interface ProcessingJob {
  id: string
  fileName: string
  status: 'pending' | 'processing' | 'completed' | 'failed'
  progress: number
  startTime: Date
  endTime?: Date
  request: PdfProcessingRequest
  response?: PdfProcessingResponse
  error?: string
}

export interface ProcessingProgressPerformance {
  memoryUsageMB: number
  cacheHitCount: number
  cacheMissCount: number
  cacheHitRatio: number
  xObjectsCached: number
  sheetsGenerated: number
}

export interface ProcessingProgressEvent {
  jobId: string
  stage: string
  currentPage: number
  totalPages: number
  percentageComplete: number
  pagesPerSecond: number
  estimatedTimeRemaining: string
  elapsedTime: string
  currentOperation: string
  performance: ProcessingProgressPerformance
  timestamp: string
}

export interface UploadProgress {
  loaded: number
  total: number
  percentage: number
  /**
   * Optional short label describing the current phase (e.g. "Processing pages 10/200").
   */
  stageLabel?: string
  /**
   * Machine-friendly stage indicator used by UI components.
   */
  stage?: string
  /**
   * Optional message or operation description supplied by the backend.
   */
  message?: string
}

export interface ChunkProgress extends UploadProgress {
  currentChunk: number
  totalChunks: number
  stage: string
}

export interface JobStatusResponse {
  success: boolean
  jobId: string
  stage: string
  startTime: string
  endTime?: string | null
  progress?: ProcessingProgressEvent | null
  result?: PdfProcessingResponse | null
  error?: string | null
}

export interface StartProcessingResponse {
  success: boolean
  jobId: string
  duplicateOf?: boolean
  stage?: string
  result?: PdfProcessingResponse | null
  message?: string
}
