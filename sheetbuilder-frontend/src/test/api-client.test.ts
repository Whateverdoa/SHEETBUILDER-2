import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { ApiClient, ApiError } from '../services/api-client'
import type {
  ChunkProgress,
  JobStatusResponse,
  PdfProcessingRequest,
  PdfProcessingResponse,
  StartProcessingResponse,
  UploadProgress,
} from '../types'

type EventCallback = (data?: unknown) => void

type UploadListener = (event: string, callback: EventCallback) => void

interface TriggerableUpload {
  addEventListener: UploadListener
  _trigger: (event: string, data?: unknown) => void
}

interface TriggerableXMLHttpRequest extends XMLHttpRequest {
  _trigger: (event: string, data?: unknown) => void
  upload: TriggerableUpload
  status: number
  statusText: string
  responseText: string
}

interface MockProgressEvent {
  lengthComputable: boolean
  loaded: number
  total: number
}

type ProgressHandlerFn = (progress: UploadProgress | ChunkProgress) => void

type ApiClientInternals = ApiClient & {
  startProgressUpload: (
    request: PdfProcessingRequest,
    formData: FormData,
    onUploadProgress?: ProgressHandlerFn
  ) => Promise<StartProcessingResponse>
  waitForJobCompletion: (
    jobId: string,
    options: { onProgress?: ProgressHandlerFn }
  ) => Promise<PdfProcessingResponse>
  computeFingerprint: (request: PdfProcessingRequest) => string
  getJobStatus: (jobId: string) => Promise<JobStatusResponse>
}

describe('ApiClient Upload', () => {
  let apiClient: ApiClient
  let internalClient: ApiClientInternals
  let mockXHR: TriggerableXMLHttpRequest
  let progressCallback: vi.Mock

  beforeEach(() => {
    apiClient = new ApiClient('http://localhost:5000')
    internalClient = apiClient as unknown as ApiClientInternals
    progressCallback = vi.fn()

    const XMLHttpRequestCtor = global.XMLHttpRequest as unknown as { new (): TriggerableXMLHttpRequest }
    mockXHR = new XMLHttpRequestCtor()
    vi.spyOn(global, 'XMLHttpRequest').mockImplementation(() => mockXHR)
  })

  afterEach(() => {
    vi.restoreAllMocks()
    window.localStorage.clear()
  })

  describe('postFormData', () => {
    it('should handle successful uploads', async () => {
      const formData = new FormData()
      const file = new File(['pdf content'], 'test.pdf', { type: 'application/pdf' })
      formData.append('pdfFile', file)

      mockXHR.status = 200
      mockXHR.responseText = JSON.stringify({ success: true, message: 'Success' })

      const uploadPromise = apiClient.postFormData('/api/pdf/process', formData, progressCallback)

      mockXHR._trigger('load')

      const result = await uploadPromise
      expect(result).toEqual({ success: true, message: 'Success' })
    })

    it('should track upload progress', async () => {
      const formData = new FormData()
      const file = new File(['pdf content'], 'test.pdf', { type: 'application/pdf' })
      formData.append('pdfFile', file)

      mockXHR.status = 200
      mockXHR.responseText = JSON.stringify({ success: true })

      const uploadPromise = apiClient.postFormData('/api/pdf/process', formData, progressCallback)

      const progressEvent: MockProgressEvent = { lengthComputable: true, loaded: 25, total: 100 }
      mockXHR.upload._trigger('progress', progressEvent)

      expect(progressCallback).toHaveBeenCalledWith(
        expect.objectContaining({
          loaded: 25,
          total: 100,
          percentage: 25,
          stage: 'uploading',
        })
      )

      mockXHR._trigger('load')
      await uploadPromise
    })

    it('should handle network errors', async () => {
      const formData = new FormData()
      const file = new File(['pdf content'], 'test.pdf', { type: 'application/pdf' })
      formData.append('pdfFile', file)

      const uploadPromise = apiClient.postFormData('/api/pdf/process', formData, progressCallback)

      mockXHR._trigger('error')

      await expect(uploadPromise).rejects.toThrow('Network error occurred')
    })

    it('should handle HTTP errors with JSON response', async () => {
      const formData = new FormData()
      const file = new File(['pdf content'], 'test.pdf', { type: 'application/pdf' })
      formData.append('pdfFile', file)

      mockXHR.status = 400
      mockXHR.responseText = JSON.stringify({ message: 'File too large' })

      const uploadPromise = apiClient.postFormData('/api/pdf/process', formData, progressCallback)

      mockXHR._trigger('load')

      await expect(uploadPromise).rejects.toThrow('File too large')
    })

    it('should handle HTTP errors without JSON response', async () => {
      const formData = new FormData()
      const file = new File(['pdf content'], 'test.pdf', { type: 'application/pdf' })
      formData.append('pdfFile', file)

      mockXHR.status = 500
      mockXHR.statusText = 'Internal Server Error'
      mockXHR.responseText = 'Server Error'

      const uploadPromise = apiClient.postFormData('/api/pdf/process', formData, progressCallback)

      mockXHR._trigger('load')

      await expect(uploadPromise).rejects.toThrow('Internal Server Error')
    })

    it('should handle malformed JSON responses', async () => {
      const formData = new FormData()
      const file = new File(['pdf content'], 'test.pdf', { type: 'application/pdf' })
      formData.append('pdfFile', file)

      mockXHR.status = 200
      mockXHR.responseText = 'invalid json'

      const uploadPromise = apiClient.postFormData('/api/pdf/process', formData, progressCallback)

      mockXHR._trigger('load')

      await expect(uploadPromise).rejects.toThrow('Failed to parse response JSON')
    })
  })

  describe('processPdf', () => {
    const createRequest = (): PdfProcessingRequest => ({
      pdfFile: new File(['pdf content'], 'test.pdf', { type: 'application/pdf', lastModified: 1700000000000 }),
      rotationAngle: 180,
      order: 'Rev',
    })

    it('starts a new progress job and waits for completion', async () => {
      const request = createRequest()
      const expected: PdfProcessingResponse = {
        success: true,
        message: 'Done',
        outputFileName: 'output.pdf',
        downloadUrl: '/uploads/output.pdf',
        processingTime: '00:00:05',
        inputPages: 10,
        outputPages: 2,
      }

      const startSpy = vi
        .spyOn(internalClient, 'startProgressUpload')
        .mockResolvedValue({ success: true, jobId: 'job-123' } as StartProcessingResponse)

      const waitSpy = vi
        .spyOn(internalClient, 'waitForJobCompletion')
        .mockResolvedValue(expected)

      const result = await apiClient.processPdf(request, progressCallback)

      expect(startSpy).toHaveBeenCalled()
      expect(waitSpy).toHaveBeenCalledWith(
        'job-123',
        expect.objectContaining({ onProgress: expect.any(Function) })
      )
      expect(result).toEqual({ ...expected, totalTimeMs: expect.any(Number) })
    })

    it('returns cached result when start response includes result', async () => {
      const request = createRequest()
      const expected: PdfProcessingResponse = {
        success: true,
        message: 'Cached',
        outputFileName: 'cached.pdf',
        downloadUrl: '/uploads/cached.pdf',
        processingTime: '00:00:03',
        inputPages: 5,
        outputPages: 1,
      }

      vi.spyOn(internalClient, 'startProgressUpload').mockResolvedValue({
        success: true,
        jobId: 'job-dup',
        result: expected,
      } as StartProcessingResponse)

      const waitSpy = vi.spyOn(internalClient, 'waitForJobCompletion')

      const result = await apiClient.processPdf(request, progressCallback)

      expect(waitSpy).not.toHaveBeenCalled()
      expect(result).toEqual({ ...expected, totalTimeMs: expect.any(Number) })
    })

    it('resumes existing job from local storage when completed', async () => {
      const request = createRequest()
      const expected: PdfProcessingResponse = {
        success: true,
        message: 'Completed',
        outputFileName: 'done.pdf',
        downloadUrl: '/uploads/done.pdf',
        processingTime: '00:00:04',
        inputPages: 8,
        outputPages: 2,
      }

      const fingerprint = internalClient.computeFingerprint(request)
      const storageKey = `sheetbuilder:job:${fingerprint}`
      window.localStorage.setItem(
        storageKey,
        JSON.stringify({ jobId: 'resume-1', status: 'processing', updatedAt: Date.now() })
      )

      vi.spyOn(internalClient, 'getJobStatus').mockResolvedValue({
        success: true,
        jobId: 'resume-1',
        stage: 'Completed',
        startTime: new Date().toISOString(),
        endTime: new Date().toISOString(),
        progress: null,
        result: expected,
        error: null,
      })

      const startSpy = vi.spyOn(internalClient, 'startProgressUpload')
      const waitSpy = vi.spyOn(internalClient, 'waitForJobCompletion')

      const result = await apiClient.processPdf(request, progressCallback)

      expect(startSpy).not.toHaveBeenCalled()
      expect(waitSpy).not.toHaveBeenCalled()
      expect(result).toEqual({ ...expected, totalTimeMs: expect.any(Number) })
    })

    it('surfacing backend failures as ApiError', async () => {
      const request = createRequest()
      vi.spyOn(internalClient, 'startProgressUpload').mockResolvedValue({
        success: true,
        jobId: 'job-fail',
      } as StartProcessingResponse)

      vi.spyOn(internalClient, 'waitForJobCompletion').mockRejectedValue(new ApiError('Processing failed', 500))

      await expect(apiClient.processPdf(request, progressCallback)).rejects.toThrow('Processing failed')
    })
  })
  describe('CSV verification', () => {
    const jsonResponse = (body: unknown, status = 200) =>
      new Response(JSON.stringify(body), {
        status,
        headers: { 'Content-Type': 'application/json' },
      })

    const createRequest = (extra: Partial<PdfProcessingRequest> = {}): PdfProcessingRequest => ({
      pdfFile: new File(['pdf content'], '916202_612503 VDP_1-vdp.pdf', {
        type: 'application/pdf',
        lastModified: 1700000000000,
      }),
      rotationAngle: 180,
      order: 'Rev',
      ...extra,
    })

    const blockedResult: PdfProcessingResponse = {
      success: true,
      message: 'Done',
      outputFileName: 'out.pdf',
      downloadUrl: undefined,
      processingTime: '00:00:05',
      inputPages: 4,
      outputPages: 1,
      jobId: 'job-blocked',
      downloadLocked: true,
      verification: {
        outcome: 'Blocked',
        headline: 'Lane 2: barcode contains Kolom_1, expected Kolom_2',
        mode: 'Quick',
        csvRows: 4,
        pdfPages: 4,
        rowsChecked: 4,
        lanes: [],
        examples: [],
        staticBarcodes: [],
      },
    }

    it('locateCsv asks the backend with the encoded file name', async () => {
      const body = {
        status: 'found',
        csvPath: '/Volumes/Cerm/VDP/Klant/F/916202 job/csv/916202_612503 VDP_1.csv',
        candidates: ['Klant/F/916202 job/csv/916202_612503 VDP_1.csv'],
        nearestFolder: null,
        message: 'CSV found.',
      }
      const fetchSpy = vi.spyOn(global, 'fetch').mockResolvedValue(jsonResponse(body))

      const result = await apiClient.locateCsv('916202 VDP_1 & co.pdf')

      expect(fetchSpy.mock.calls[0][0]).toBe(
        'http://localhost:5000/api/verification/locate?fileName=916202%20VDP_1%20%26%20co.pdf'
      )
      expect(result).toEqual(body)
    })

    it('browseCerm lists a folder relative to the Cerm root', async () => {
      const entries = [
        { name: 'csv', relativePath: 'Klant/F/job/csv', isFolder: true },
        { name: 'a.csv', relativePath: 'Klant/F/job/a.csv', isFolder: false },
      ]
      const fetchSpy = vi.spyOn(global, 'fetch').mockResolvedValue(jsonResponse(entries))

      const result = await apiClient.browseCerm('Klant/F/job')

      expect(fetchSpy.mock.calls[0][0]).toBe(
        'http://localhost:5000/api/verification/browse?path=Klant%2FF%2Fjob'
      )
      expect(result).toEqual(entries)
    })

    it('browseCerm surfaces the backend message on a slow share (504)', async () => {
      vi.spyOn(global, 'fetch').mockResolvedValue(
        jsonResponse({ message: 'The Cerm folder did not answer in time; try again.' }, 504)
      )

      await expect(apiClient.browseCerm('')).rejects.toMatchObject({
        status: 504,
        message: 'The Cerm folder did not answer in time; try again.',
      })
    })

    it('overrideVerification posts the reason and returns the download url', async () => {
      const fetchSpy = vi.spyOn(global, 'fetch').mockResolvedValue(
        jsonResponse({ success: true, downloadLocked: false, downloadUrl: '/api/pdf/jobs/job-1/download' })
      )

      const result = await apiClient.overrideVerification('job-1', 'Checked by hand - Mike')

      const [url, init] = fetchSpy.mock.calls[0] as [string, RequestInit]
      expect(url).toBe('http://localhost:5000/api/verification/job-1/override')
      expect(init.method).toBe('POST')
      expect(JSON.parse(init.body as string)).toEqual({ reason: 'Checked by hand - Mike' })
      expect(result.downloadUrl).toBe('/api/pdf/jobs/job-1/download')
    })

    it('confirmFixedBarcodes posts name and reason only', async () => {
      const fetchSpy = vi.spyOn(global, 'fetch').mockResolvedValue(
        jsonResponse({ success: true, released: false, downloadLocked: true, downloadUrl: null, verification: {} })
      )

      const result = await apiClient.confirmFixedBarcodes('job-1', 'Mike', 'Logo barcode on every label')

      const [url, init] = fetchSpy.mock.calls[0] as [string, RequestInit]
      expect(url).toBe('http://localhost:5000/api/verification/job-1/confirm-fixed')
      expect(init.method).toBe('POST')
      expect(JSON.parse(init.body as string)).toEqual({ name: 'Mike', reason: 'Logo barcode on every label' })
      expect(result.released).toBe(false)
    })

    it('confirmFixedBarcodes rejects on 409 with the response body (code) on the error', async () => {
      vi.spyOn(global, 'fetch').mockResolvedValue(
        jsonResponse({ message: 'This job is not blocked.', code: 'not-blocked' }, 409)
      )

      await expect(apiClient.confirmFixedBarcodes('job-1', 'Mike', 'Logo barcode on every label')).rejects.toMatchObject({
        status: 409,
        message: 'This job is not blocked.',
        body: { code: 'not-blocked' },
      })
    })

    it('getJobResult returns the result of the job status', async () => {
      const fetchSpy = vi.spyOn(global, 'fetch').mockResolvedValue(
        jsonResponse({ success: true, jobId: 'job-1', stage: 'Completed', startTime: 'x', result: blockedResult })
      )

      const result = await apiClient.getJobResult('job-1')

      expect((fetchSpy.mock.calls[0] as [string])[0]).toBe('http://localhost:5000/api/pdf/status/job-1')
      expect(result).toEqual(blockedResult)
    })

    it('overrideVerification rejects with the backend message on 409', async () => {
      vi.spyOn(global, 'fetch').mockResolvedValue(
        jsonResponse({ message: 'This job has already been overridden.' }, 409)
      )

      await expect(apiClient.overrideVerification('job-1', 'Checked by hand - Mike')).rejects.toMatchObject({
        status: 409,
        message: 'This job has already been overridden.',
      })
    })

    it('appends csvPath and verificationMode to the upload form data', async () => {
      const request = createRequest({ csvPath: 'Klant/F/job/csv/x VDP_1.csv', verificationMode: 'Rolls' })
      const startSpy = vi
        .spyOn(internalClient, 'startProgressUpload')
        .mockResolvedValue({ success: true, jobId: 'job-1', result: blockedResult } as StartProcessingResponse)

      await apiClient.processPdf(request, progressCallback)

      const formData = startSpy.mock.calls[0][1]
      expect(formData.get('csvPath')).toBe('Klant/F/job/csv/x VDP_1.csv')
      expect(formData.get('verificationMode')).toBe('Rolls')
      expect(formData.get('rotationAngle')).toBe('180')
    })

    it('sends csvSource with csvPath, so the server knows a self-located CSV from an operator pick', async () => {
      const request = createRequest({ csvPath: '/Volumes/Cerm/x VDP_1.csv', csvSource: 'lookup' })
      const startSpy = vi
        .spyOn(internalClient, 'startProgressUpload')
        .mockResolvedValue({ success: true, jobId: 'job-1', result: blockedResult } as StartProcessingResponse)

      await apiClient.processPdf(request, progressCallback)

      const formData = startSpy.mock.calls[0][1]
      expect(formData.get('csvPath')).toBe('/Volumes/Cerm/x VDP_1.csv')
      expect(formData.get('csvSource')).toBe('lookup')
    })

    it('fingerprint differs by CSV source', () => {
      const lookup = internalClient.computeFingerprint(createRequest({ csvPath: 'a/b.csv', csvSource: 'lookup' }))
      expect(internalClient.computeFingerprint(createRequest({ csvPath: 'a/b.csv', csvSource: 'operator' }))).not.toBe(lookup)
    })

    it('omits csvPath when no CSV was chosen but still sends the mode', async () => {
      const request = createRequest({ verificationMode: 'Rolls' })
      const startSpy = vi
        .spyOn(internalClient, 'startProgressUpload')
        .mockResolvedValue({ success: true, jobId: 'job-1', result: blockedResult } as StartProcessingResponse)

      await apiClient.processPdf(request, progressCallback)

      const formData = startSpy.mock.calls[0][1]
      expect(formData.has('csvPath')).toBe(false)
      expect(formData.has('csvSource')).toBe(false)
      expect(formData.get('verificationMode')).toBe('Rolls')
    })

    it('fingerprint differs by CSV and mode, so a resumed job is never one with another check', () => {
      const base = internalClient.computeFingerprint(createRequest({ verificationMode: 'Off' }))
      expect(internalClient.computeFingerprint(createRequest({ verificationMode: 'Rolls' }))).not.toBe(base)
      expect(
        internalClient.computeFingerprint(createRequest({ verificationMode: 'Rolls', csvPath: 'a/b.csv' }))
      ).not.toBe(base)
    })

    it('treats VerificationFailed as a terminal stage when polling', async () => {
      vi.spyOn(internalClient, 'getJobStatus').mockResolvedValue({
        success: true,
        jobId: 'job-blocked',
        stage: 'VerificationFailed',
        startTime: new Date().toISOString(),
        result: blockedResult,
      })

      const originalEventSource = (globalThis as { EventSource?: unknown }).EventSource
      ;(globalThis as { EventSource?: unknown }).EventSource = undefined
      try {
        const result = await internalClient.waitForJobCompletion('job-blocked', {})
        expect(result).toEqual(blockedResult)
      } finally {
        ;(globalThis as { EventSource?: unknown }).EventSource = originalEventSource
      }
    })

    it('treats VerificationFailed as a terminal stage on the SSE stream', async () => {
      class FakeEventSource {
        static last: FakeEventSource | null = null
        onmessage: ((event: { data: string }) => void) | null = null
        onerror: (() => void) | null = null
        closed = false
        constructor() {
          FakeEventSource.last = this
        }
        close() {
          this.closed = true
        }
      }
      const originalEventSource = (globalThis as { EventSource?: unknown }).EventSource
      ;(globalThis as { EventSource?: unknown }).EventSource = FakeEventSource

      vi.spyOn(internalClient, 'getJobStatus').mockResolvedValue({
        success: true,
        jobId: 'job-blocked',
        stage: 'VerificationFailed',
        startTime: new Date().toISOString(),
        result: blockedResult,
      })

      try {
        const pending = internalClient.waitForJobCompletion('job-blocked', { onProgress: progressCallback })
        FakeEventSource.last!.onmessage!({
          data: JSON.stringify({
            jobId: 'job-blocked',
            stage: 'VerificationFailed',
            currentPage: 4,
            totalPages: 4,
            percentageComplete: 100,
            pagesPerSecond: 0,
            estimatedTimeRemaining: '',
            elapsedTime: '',
            currentOperation: 'Lane 2: barcode contains Kolom_1, expected Kolom_2',
            performance: null,
            timestamp: new Date().toISOString(),
          }),
        })

        await expect(pending).resolves.toEqual(blockedResult)
        expect(FakeEventSource.last!.closed).toBe(true)
      } finally {
        ;(globalThis as { EventSource?: unknown }).EventSource = originalEventSource
      }
    })

    it('resumes a persisted job that ended VerificationFailed without waiting', async () => {
      const request = createRequest({ verificationMode: 'Rolls' })
      const fingerprint = internalClient.computeFingerprint(request)
      window.localStorage.setItem(
        `sheetbuilder:job:${fingerprint}`,
        JSON.stringify({ jobId: 'job-blocked', status: 'processing', updatedAt: Date.now() })
      )
      vi.spyOn(internalClient, 'getJobStatus').mockResolvedValue({
        success: true,
        jobId: 'job-blocked',
        stage: 'VerificationFailed',
        startTime: new Date().toISOString(),
        result: blockedResult,
      })
      const waitSpy = vi.spyOn(internalClient, 'waitForJobCompletion')

      const result = await apiClient.processPdf(request, progressCallback)

      expect(waitSpy).not.toHaveBeenCalled()
      expect(result).toEqual({ ...blockedResult, totalTimeMs: expect.any(Number) })
    })
  })
})
