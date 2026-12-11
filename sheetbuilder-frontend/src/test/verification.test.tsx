import { describe, it, expect, vi, afterEach } from 'vitest'
import type { ReactElement } from 'react'
import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { apiClient, ApiError } from '../services/api-client'
import { ProcessingForm } from '../components/features/ProcessingForm'
import { ProcessingResults } from '../components/features/ProcessingResults'
import { VerificationPanel, FixedBarcodeConfirmForm } from '../components/features/VerificationPanel'
import type {
  CermEntry,
  CsvLookupResult,
  PdfProcessingRequest,
  PdfProcessingResponse,
  VerificationReport,
} from '../types'

const renderWithClient = (ui: ReactElement) => {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(<QueryClientProvider client={client}>{ui}</QueryClientProvider>)
}

const report = (overrides: Partial<VerificationReport> = {}): VerificationReport => ({
  outcome: 'Passed',
  headline: 'All checked rows match the CSV',
  mode: 'Rolls',
  csvRows: 40,
  pdfPages: 40,
  rowsChecked: 20,
  lanes: [],
  examples: [],
  staticBarcodes: [],
  ...overrides,
})

const response = (overrides: Partial<PdfProcessingResponse> = {}): PdfProcessingResponse => ({
  success: true,
  message: 'PDF processed',
  outputFileName: '916202_VDP_1_A180_REV.pdf',
  downloadUrl: '/api/pdf/jobs/job-1/download',
  processingTime: '00:00:03.000',
  inputPages: 40,
  outputPages: 4,
  jobId: 'job-1',
  downloadLocked: false,
  verification: report(),
  ...overrides,
})

const blockedReport = report({
  outcome: 'Blocked',
  headline: 'Lane 2: barcode contains Kolom_1, expected Kolom_2',
  lanes: [
    {
      lane: 1, ok: 20, wrong: 0, notRead: 0, textWrong: 0, textNotRead: 0,
      containsColumn: null, summary: 'lane 1: 20/20 barcodes OK',
    },
    {
      lane: 2, ok: 0, wrong: 20, notRead: 0, textWrong: 0, textNotRead: 0,
      containsColumn: 'Kolom_1', summary: 'lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2',
    },
  ],
  examples: Array.from({ length: 25 }, (_, i) => ({
    row: i + 1,
    lane: 2,
    expected: `B${i + 1}`,
    actual: `A${i + 1}`,
    kind: 'wrong' as const,
  })),
})

afterEach(() => {
  vi.restoreAllMocks()
  window.localStorage.clear()
})

describe('VerificationPanel', () => {
  it('shows "Not checked against CSV" for NotChecked', () => {
    render(
      <VerificationPanel
        verification={report({ outcome: 'NotChecked', headline: 'Not checked: no CSV chosen', mode: 'Quick' })}
      />
    )
    expect(screen.getByText('Not checked against CSV')).toBeInTheDocument()
    expect(screen.getByText('Not checked: no CSV chosen')).toBeInTheDocument()
  })

  it('shows "Not checked against CSV" when a successful result carries no report', () => {
    render(<VerificationPanel verification={null} />)
    expect(screen.getByText('Not checked against CSV')).toBeInTheDocument()
  })

  it('shows a warning with counts for PassedWithWarnings', () => {
    render(
      <VerificationPanel
        verification={report({
          outcome: 'PassedWithWarnings',
          headline: 'Passed with 3 not read',
          lanes: [
            { lane: 1, ok: 18, wrong: 0, notRead: 2, textWrong: 0, textNotRead: 1, containsColumn: null, summary: 'lane 1: 18/20 OK, 2 not read' },
          ],
        })}
      />
    )
    const panel = screen.getByTestId('verification-panel')
    expect(panel).toHaveAttribute('data-outcome', 'PassedWithWarnings')
    expect(panel.className).toMatch(/amber/)
    expect(screen.getByText(/2 barcodes not read/)).toBeInTheDocument()
    expect(screen.getByText(/1 printed number not read/)).toBeInTheDocument()
    expect(screen.getByText('lane 1: 18/20 OK, 2 not read')).toBeInTheDocument()
  })

  it('shows the barcode type and the evidence per lane (Stage 1)', () => {
    render(
      <VerificationPanel
        verification={report({
          outcome: 'Passed',
          headline: 'Passed: 21 rows checked',
          lanes: [
            { lane: 1, ok: 21, wrong: 0, notRead: 0, textWrong: 0, textNotRead: 0, containsColumn: null, summary: 'lane 1: 21/21 OK',
              symbologies: ['CODE_39'], verifiedBy: 'Both', notCheckedReason: null },
            { lane: 2, ok: 0, wrong: 0, notRead: 0, textWrong: 0, textNotRead: 0, containsColumn: null, summary: 'lane 2: 21/21 printed values OK',
              symbologies: [], verifiedBy: 'Text', notCheckedReason: null },
          ],
        })}
      />
    )
    expect(screen.getByTestId('lane-evidence-1')).toHaveTextContent('Code 39 · barcode + text')
    expect(screen.getByTestId('lane-evidence-2')).toHaveTextContent('printed value only')
  })

  it('marks a lane that could not be checked', () => {
    render(
      <VerificationPanel
        verification={report({
          outcome: 'PassedWithWarnings',
          headline: 'Passed with warnings: lane 3 not checked',
          lanes: [
            { lane: 3, ok: 0, wrong: 0, notRead: 0, textWrong: 0, textNotRead: 20, containsColumn: null,
              summary: 'lane 3: not checked: no barcode or printed value matches the CSV', symbologies: [], verifiedBy: 'NotChecked',
              notCheckedReason: 'no-lane-verifiable' },
          ],
        })}
      />
    )
    expect(screen.getByTestId('lane-evidence-3')).toHaveTextContent('not checked')
  })

  it('shows no evidence tag for reports stored before Stage 1', () => {
    render(
      <VerificationPanel
        verification={report({
          outcome: 'Passed',
          headline: 'Passed',
          lanes: [{ lane: 1, ok: 2, wrong: 0, notRead: 0, textWrong: 0, textNotRead: 0, containsColumn: null, summary: 'lane 1: 2/2 OK' }],
        })}
      />
    )
    expect(screen.getByText('lane 1: 2/2 OK')).toBeInTheDocument()
    expect(screen.queryByTestId('lane-evidence-1')).not.toBeInTheDocument()
  })

  it('names the CSV that was used', () => {
    render(<VerificationPanel verification={{ ...blockedReport, csvPath: 'Klant/F/J1/csv/J1_vdp1.csv' }} />)
    expect(screen.getByText('CSV used: Klant/F/J1/csv/J1_vdp1.csv')).toBeInTheDocument()
  })

  it('shows chosen-by and the mismatch message with candidates', () => {
    const operatorMessage = [
      'This PDF does not match the CSV it was most likely made from.',
      'Either the PDF was made from another CSV, or the PDF is wrong. Choose the right CSV to check again, or have prepress look at the PDF.',
      'Name pointed to J1_vdp1.csv.',
    ].join('\n')
    render(
      <VerificationPanel
        verification={{
          ...blockedReport,
          csvPath: 'Klant/F/J1/csv/J1_vdp1.csv',
          blockReason: 'csv-content-mismatch',
          csvChoice: {
            chosenBy: 'name',
            candidates: [
              { path: 'Klant/F/J1/csv/J1_vdp1.csv', score: 5, run: 1 },
              { path: 'Klant/F/J1/csv/J1_vdp2.csv', score: 3, run: 2 },
            ],
            samples: [
              { csvPath: 'Klant/F/J1/csv/J1_vdp1.csv', sampled: 10, matched: 2, pagesSampled: [1, 2, 9], pagesMatched: [1], csvRows: 9 },
            ],
            namePointedTo: 'Klant/F/J1/csv/J1_vdp1.csv',
            operatorMessage,
          },
        }}
      />,
    )
    expect(screen.getByText('Chosen by: name')).toBeInTheDocument()
    const callout = screen.getByTestId('verification-csv-message')
    expect(callout).toHaveTextContent('This PDF does not match the CSV it was most likely made from.')
    expect(callout).toHaveTextContent('Choose the right CSV to check again, or have prepress look at the PDF.')
    expect(callout.className).toContain('whitespace-pre-line')
    const items = within(screen.getByTestId('verification-csv-candidates')).getAllByRole('listitem')
    expect(items).toHaveLength(2)
    expect(items[0]).toHaveTextContent('Klant/F/J1/csv/J1_vdp1.csv')
    expect(items[0]).toHaveTextContent('score 5')
    expect(items[0]).toHaveTextContent('2/10')
    expect(items[1]).toHaveTextContent('score 3')
    expect(items[1]).not.toHaveTextContent(/\d+\/\d+/)  // no sample for this candidate
  })

  it('renders a combined-PDF choice without a CSV path', () => {
    render(
      <VerificationPanel
        verification={{
          ...blockedReport,
          outcome: 'Passed',
          csvPath: null,
          csvChoice: { chosenBy: 'content', candidates: [], samples: [], namePointedTo: null, operatorMessage: null },
        }}
      />,
    )
    expect(screen.getByText('Chosen by: content')).toBeInTheDocument()
    expect(screen.queryByTestId('verification-csv-message')).not.toBeInTheDocument()
  })

  it('shows no CSV line when the report has no csvPath', () => {
    render(<VerificationPanel verification={blockedReport} />)
    expect(screen.queryByTestId('verification-csv')).not.toBeInTheDocument()
  })

  it('shows up to 20 examples, collapsed until asked', async () => {
    const user = userEvent.setup()
    render(<VerificationPanel verification={blockedReport} />)

    expect(screen.queryByText('B1')).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /show 20 examples/i }))

    expect(screen.getByText('B1')).toBeInTheDocument()
    expect(screen.getByText('B20')).toBeInTheDocument()
    expect(screen.queryByText('B21')).not.toBeInTheDocument()
  })
})

describe('Blocked result', () => {
  const blocked = () =>
    response({
      jobId: 'job-blocked',
      downloadUrl: undefined,
      downloadLocked: true,
      verification: blockedReport,
    })

  it('shows the headline, lane summaries and a disabled download', () => {
    renderWithClient(<ProcessingResults results={[blocked()]} />)

    expect(screen.getByText('Lane 2: barcode contains Kolom_1, expected Kolom_2')).toBeInTheDocument()
    expect(screen.getByText('lane 1: 20/20 barcodes OK')).toBeInTheDocument()
    expect(screen.getByText('lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^download$/i })).toBeDisabled()
  })

  it('enables "Download anyway" only at 10 trimmed characters and unlocks on success', async () => {
    const user = userEvent.setup()
    const overrideSpy = vi
      .spyOn(apiClient, 'overrideVerification')
      .mockResolvedValue({ success: true, downloadLocked: false, downloadUrl: '/api/pdf/jobs/job-blocked/download' })
    const downloadSpy = vi.spyOn(apiClient, 'downloadFile').mockResolvedValue()

    renderWithClient(<ProcessingResults results={[blocked()]} />)

    const reason = screen.getByPlaceholderText('Reason and your name')
    const submit = screen.getByRole('button', { name: /download anyway/i })
    expect(submit).toBeDisabled()

    await user.type(reason, '   short    ')
    expect(submit).toBeDisabled()

    await user.clear(reason)
    await user.type(reason, '  Checked by hand - Mike  ')
    expect(submit).toBeEnabled()

    await user.click(submit)

    expect(overrideSpy).toHaveBeenCalledWith('job-blocked', 'Checked by hand - Mike')
    await waitFor(() => expect(screen.getByRole('button', { name: /^download$/i })).toBeEnabled())
    expect(downloadSpy).toHaveBeenCalledWith('/api/pdf/jobs/job-blocked/download', '916202_VDP_1_A180_REV.pdf')
    expect(screen.queryByPlaceholderText('Reason and your name')).not.toBeInTheDocument()
  })

  it('shows the backend message when the override is rejected (409)', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'overrideVerification').mockRejectedValue(
      new ApiError('This job has already been overridden.', 409)
    )

    renderWithClient(<ProcessingResults results={[blocked()]} />)

    await user.type(screen.getByPlaceholderText('Reason and your name'), 'Checked by hand - Mike')
    await user.click(screen.getByRole('button', { name: /download anyway/i }))

    expect(await screen.findByText('This job has already been overridden.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^download$/i })).toBeDisabled()
  })

  it('shows "Not checked against CSV" on a NotChecked result with an enabled download', () => {
    renderWithClient(
      <ProcessingResults
        results={[response({ verification: report({ outcome: 'NotChecked', headline: 'Not checked: verification is off', mode: 'Off' }) })]}
      />
    )
    expect(screen.getByText('Not checked against CSV')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^download$/i })).toBeEnabled()
  })
})

describe('ProcessingForm CSV lookup', () => {
  const pdf = (name: string) => new File(['%PDF'], name, { type: 'application/pdf', lastModified: 1 })

  const found: CsvLookupResult = {
    status: 'found',
    csvPath: '/Volumes/Cerm/VDP/Klant/F/916202 job/csv/916202 VDP_1.csv',
    candidates: ['Klant/F/916202 job/csv/916202 VDP_1.csv'],
    nearestFolder: null,
    message: 'CSV found.',
  }
  const notFound: CsvLookupResult = {
    status: 'not-found',
    csvPath: null,
    candidates: [],
    nearestFolder: 'Klant/F/A17291 job',
    message: 'Job folder found but no matching CSV in its csv folder.',
  }

  const listings: Record<string, CermEntry[]> = {
    'Klant/F/A17291 job': [{ name: 'csv', relativePath: 'Klant/F/A17291 job/csv', isFolder: true }],
    'Klant/F/A17291 job/csv': [
      { name: 'A17291 VDP_2.csv', relativePath: 'Klant/F/A17291 job/csv/A17291 VDP_2.csv', isFolder: false },
    ],
  }

  const addFiles = async (user: ReturnType<typeof userEvent.setup>, container: HTMLElement, files: File[]) => {
    const input = container.querySelector('input[type="file"]') as HTMLInputElement
    await user.upload(input, files)
  }

  it('shows "Looking up CSV…" and then the CSV path or a picker button per file', async () => {
    const user = userEvent.setup()
    let resolveFirst: (r: CsvLookupResult) => void = () => {}
    vi.spyOn(apiClient, 'locateCsv').mockImplementation((name: string) =>
      name.startsWith('916202')
        ? new Promise<CsvLookupResult>(resolve => { resolveFirst = resolve })
        : Promise.resolve(notFound)
    )

    const { container } = renderWithClient(<ProcessingForm />)
    await addFiles(user, container, [pdf('916202 VDP_1-vdp.pdf'), pdf('A17291 vdp2.pdf')])

    // react-dropzone hands dropped files over asynchronously
    expect(await screen.findByText('Looking up CSV…')).toBeInTheDocument()
    expect(await screen.findByText('Job folder found but no matching CSV in its csv folder.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Choose CSV on Cerm' })).toBeInTheDocument()

    resolveFirst(found)
    expect(await screen.findByText('CSV: Klant/F/916202 job/csv/916202 VDP_1.csv')).toBeInTheDocument()
    expect(screen.queryByText('Looking up CSV…')).not.toBeInTheDocument()
  })

  it('shows the picker button for an ambiguous match', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'locateCsv').mockResolvedValue({
      status: 'ambiguous',
      csvPath: null,
      candidates: ['K/F/J/csv/a VDP_1.csv', 'K/F/J2/csv/b VDP_1.csv'],
      nearestFolder: null,
      message: 'Several CSVs match; pick one.',
    })

    const { container } = renderWithClient(<ProcessingForm />)
    await addFiles(user, container, [pdf('916202 VDP_1-vdp.pdf')])

    expect(await screen.findByText('Several CSVs match; pick one.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Choose CSV on Cerm' })).toBeInTheDocument()
  })

  it('lists the possible CSVs in scored order', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'locateCsv').mockResolvedValue({
      status: 'ambiguous',
      csvPath: null,
      candidates: ['K/F/J/csv/low.csv', 'K/F/J/csv/high.csv'],
      scored: [
        { path: 'K/F/J/csv/high.csv', score: 1, run: null },
        { path: 'K/F/J/csv/low.csv', score: -1, run: null },
      ],
      nearestFolder: null,
      message: 'Several CSVs match; pick one.',
    })

    const { container } = renderWithClient(<ProcessingForm />)
    await addFiles(user, container, [pdf('916202 VDP_1-vdp.pdf')])

    const items = await screen.findAllByRole('listitem')
    expect(items.map(i => i.textContent)).toEqual([
      expect.stringContaining('K/F/J/csv/high.csv'),
      expect.stringContaining('K/F/J/csv/low.csv'),
    ])
    await user.click(screen.getAllByRole('button', { name: 'Use this CSV' })[0])
    expect(await screen.findByText('CSV: K/F/J/csv/high.csv')).toBeInTheDocument()
  })

  it('shows a found lookup as its pick, without listing the scored siblings', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'locateCsv').mockResolvedValue({
      ...found,
      scored: [
        { path: 'Klant/F/916202 job/csv/916202 VDP_1.csv', score: 3, run: 1 },
        { path: 'Klant/F/916202 job/csv/916202 extra VDP_1.csv', score: 4, run: 1 },
      ],
      chosenBy: 'name',
    })

    const { container } = renderWithClient(<ProcessingForm />)
    await addFiles(user, container, [pdf('916202 VDP_1-vdp.pdf')])

    expect(await screen.findByText('CSV: Klant/F/916202 job/csv/916202 VDP_1.csv')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Use this CSV' })).not.toBeInTheDocument()
    expect(screen.queryByText(/916202 extra VDP_1\.csv/)).not.toBeInTheDocument()
  })

  it('lets the operator pick a CSV on Cerm and sends csvPath and verificationMode with the upload', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'locateCsv').mockImplementation((name: string) =>
      Promise.resolve(name.startsWith('916202') ? found : notFound)
    )
    const browseSpy = vi
      .spyOn(apiClient, 'browseCerm')
      .mockImplementation((path: string) => Promise.resolve(listings[path] ?? []))
    const processSpy = vi
      .spyOn(apiClient, 'processPdf')
      .mockImplementation((request: PdfProcessingRequest) =>
        Promise.resolve(response({ outputFileName: request.pdfFile.name }))
      )
    const onComplete = vi.fn()

    const { container } = renderWithClient(<ProcessingForm onProcessingComplete={onComplete} />)
    await addFiles(user, container, [pdf('916202 VDP_1-vdp.pdf'), pdf('A17291 vdp2.pdf')])

    await user.click(await screen.findByRole('button', { name: 'Choose CSV on Cerm' }))

    const picker = await screen.findByTestId('csv-picker')
    expect(browseSpy).toHaveBeenCalledWith('Klant/F/A17291 job')
    await user.click(await within(picker).findByRole('button', { name: /^csv$/ }))
    expect(browseSpy).toHaveBeenCalledWith('Klant/F/A17291 job/csv')
    await user.click(await within(picker).findByRole('button', { name: /A17291 VDP_2\.csv/ }))

    expect(await screen.findByText('CSV: Klant/F/A17291 job/csv/A17291 VDP_2.csv')).toBeInTheDocument()
    expect(screen.queryByTestId('csv-picker')).not.toBeInTheDocument()

    // default mode is Rolls
    expect(screen.getByLabelText('CSV check')).toHaveValue('Rolls')

    await user.click(screen.getByRole('button', { name: /process 2 files/i }))

    await waitFor(() => expect(onComplete).toHaveBeenCalled(), { timeout: 4000 })
    const requests = processSpy.mock.calls.map(call => call[0])
    expect(requests[0]).toMatchObject({
      csvPath: found.csvPath,
      csvSource: 'lookup',
      verificationMode: 'Rolls',
    })
    expect(requests[1]).toMatchObject({
      csvPath: 'Klant/F/A17291 job/csv/A17291 VDP_2.csv',
      csvSource: 'operator',
      verificationMode: 'Rolls',
    })
  })

  it('sends the default Rolls mode and no csvPath for a file without a CSV', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'locateCsv').mockResolvedValue(notFound)
    const processSpy = vi.spyOn(apiClient, 'processPdf').mockResolvedValue(
      response({ verification: report({ outcome: 'NotChecked', headline: 'Not checked: no CSV chosen' }) })
    )
    const onComplete = vi.fn()

    const { container } = renderWithClient(<ProcessingForm onProcessingComplete={onComplete} />)
    await addFiles(user, container, [pdf('A17291 vdp2.pdf')])
    await screen.findByRole('button', { name: 'Choose CSV on Cerm' })

    await user.click(screen.getByRole('button', { name: /process pdf/i }))

    await waitFor(() => expect(onComplete).toHaveBeenCalled())
    const request = processSpy.mock.calls[0][0]
    expect(request.verificationMode).toBe('Rolls')
    expect(request.csvPath).toBeUndefined()
    expect(request.csvSource).toBeUndefined()
  })

  it('does not wait for the CSV lookup when the check is Off', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'locateCsv').mockReturnValue(new Promise<CsvLookupResult>(() => {}))
    const processSpy = vi.spyOn(apiClient, 'processPdf').mockResolvedValue(
      response({ verification: report({ outcome: 'NotChecked', headline: 'Not checked: verification is off', mode: 'Off' }) })
    )
    const onComplete = vi.fn()

    const { container } = renderWithClient(<ProcessingForm onProcessingComplete={onComplete} />)
    await addFiles(user, container, [pdf('A17291 vdp2.pdf')])
    await screen.findByText('Looking up CSV…')

    await user.selectOptions(screen.getByLabelText('CSV check'), 'Off')
    await user.click(screen.getByRole('button', { name: /process pdf/i }))

    await waitFor(() => expect(onComplete).toHaveBeenCalled())
    const request = processSpy.mock.calls[0][0]
    expect(request.verificationMode).toBe('Off')
    expect(request.csvPath).toBeUndefined()
  })
})

describe('ProcessingForm modes', () => {
  it('offers exactly Off and "Roll starts and ends", default Rolls', async () => {
    vi.spyOn(apiClient, 'locateCsv').mockResolvedValue({
      status: 'not-found', csvPath: null, candidates: [], nearestFolder: null, message: '',
    })
    const user = userEvent.setup()
    const { container } = renderWithClient(<ProcessingForm onProcessingComplete={vi.fn()} />)
    const input = container.querySelector('input[type="file"]') as HTMLInputElement
    await user.upload(input, new File(['x'], 'A1 vdp.pdf', { type: 'application/pdf' }))
    const select = await screen.findByLabelText('CSV check')
    const options = within(select).getAllByRole('option').map(o => [o.getAttribute('value'), o.textContent])
    expect(options).toEqual([
      ['Rolls', 'Roll starts and ends'],
      ['Off', 'Off'],
    ])
    expect(select).toHaveValue('Rolls')
  })
})

describe('VerificationPanel roll report', () => {
  it('shows the Rolls mode line', () => {
    renderWithClient(
      <VerificationPanel verification={report({ mode: 'Rolls', rowsChecked: 131, csvRows: 12034, pdfPages: 12034 })} />
    )
    expect(screen.getByText('Rolls check · 131 of 12034 CSV rows checked · 12034 PDF pages')).toBeInTheDocument()
  })

  it('adds the fallback note for FirstAndLast with the row count from the report', () => {
    renderWithClient(<VerificationPanel verification={report({ selection: 'FirstAndLast', fallbackRows: 7 })} />)
    expect(screen.getByText(/\(no roll structure: first and last 7 rows\)/)).toBeInTheDocument()
  })

  it('leaves the number out of the fallback note when the report has none', () => {
    renderWithClient(<VerificationPanel verification={report({ selection: 'FirstAndLast' })} />)
    expect(screen.getByText(/\(no roll structure: first and last rows\)/)).toBeInTheDocument()
  })

  it('renders legacy Quick mode as stored', () => {
    renderWithClient(<VerificationPanel verification={report({ mode: 'Quick' })} />)
    expect(screen.getByText(/^Quick check · /)).toBeInTheDocument()
  })

  it('lists roll problems in red, warnings in amber and notes in slate', () => {
    renderWithClient(
      <VerificationPanel
        verification={report({
          outcome: 'Blocked',
          rollProblems: ['lane 1 roll 2: roll text says A - B, CSV roll runs C - D'],
          rollWarnings: ['lane 2 roll 1 (rows 1–5): no roll text'],
          notes: ['fixed barcode CODE_128 \'X\' confirmed by Mike on 2026-11-24'],
        })}
      />
    )
    expect(screen.getByText('lane 1 roll 2: roll text says A - B, CSV roll runs C - D').className).toMatch(/red/)
    expect(screen.getByText('lane 2 roll 1 (rows 1–5): no roll text').className).toMatch(/amber/)
    expect(screen.getByText(/confirmed by Mike on 2026-11-24/).className).toMatch(/slate/)
  })
})

describe('Fixed barcode confirmation', () => {
  const finding = (over = {}) => ({
    symbology: 'CODE_128', value: 'ORD5001', lanes: [2], rows: 131, confirmedBy: null, confirmedAt: null,
    message: "extra barcode found in lane 2: CODE_128 'ORD5001', same on every label — is this fixed artwork?",
    ...over,
  })
  const fixedBlocked = () =>
    response({
      jobId: 'job-1',
      downloadUrl: undefined,
      downloadLocked: true,
      verification: report({ outcome: 'Blocked', headline: 'Blocked headline', fixedBarcodes: [finding()] }),
    })

  const fillForm = async (user: ReturnType<typeof userEvent.setup>) => {
    await user.type(screen.getByLabelText('Name'), ' Mike ')
    await user.type(screen.getByLabelText('Reason'), ' Logo barcode on every label ')
  }

  it('shows the finding and enables the form at name>=2 and reason>=10 trimmed', async () => {
    const user = userEvent.setup()
    const spy = vi.spyOn(apiClient, 'confirmFixedBarcodes').mockResolvedValue({
      success: true, released: true, downloadLocked: false, downloadUrl: '/api/pdf/jobs/job-1/download',
      verification: report({ outcome: 'Passed', headline: 'All good' }),
    })
    vi.spyOn(apiClient, 'downloadFile').mockResolvedValue()
    renderWithClient(<ProcessingResults results={[fixedBlocked()]} />)

    expect(screen.getByText(/is this fixed artwork\?/)).toBeInTheDocument()
    const submit = screen.getByRole('button', { name: 'This is fixed artwork' })
    expect(submit).toBeDisabled()
    await user.type(screen.getByLabelText('Name'), 'M')
    await user.type(screen.getByLabelText('Reason'), 'Logo barcode on every label')
    expect(submit).toBeDisabled()
    await user.clear(screen.getByLabelText('Name'))
    await user.clear(screen.getByLabelText('Reason'))
    await fillForm(user)
    expect(submit).toBeEnabled()
    await user.click(submit)

    expect(spy).toHaveBeenCalledWith('job-1', 'Mike', 'Logo barcode on every label')
    await waitFor(() => expect(screen.getByRole('button', { name: /^download$/i })).toBeEnabled())
    expect(screen.getByTestId('verification-panel')).toHaveAttribute('data-outcome', 'Passed')
  })

  it('stays locked when other problems remain', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'confirmFixedBarcodes').mockResolvedValue({
      success: true, released: false, downloadLocked: true, downloadUrl: null,
      verification: report({
        outcome: 'Blocked', headline: 'old headline',
        fixedBarcodes: [finding({ confirmedBy: 'Mike', confirmedAt: '2026-11-24', message: "fixed barcode CODE_128 'ORD5001' confirmed by Mike on 2026-11-24" })],
      }),
    })
    renderWithClient(<ProcessingResults results={[fixedBlocked()]} />)
    await fillForm(user)
    await user.click(screen.getByRole('button', { name: 'This is fixed artwork' }))

    expect(await screen.findByText(/confirmed by Mike/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^download$/i })).toBeDisabled()
    expect(screen.getByPlaceholderText('Reason and your name')).toBeInTheDocument()
  })

  it('on 409 not-blocked refreshes the job and unlocks it from the stored report', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'confirmFixedBarcodes').mockRejectedValue(
      new ApiError('This job is not blocked.', 409, undefined, { message: 'This job is not blocked.', code: 'not-blocked' })
    )
    const refresh = vi.spyOn(apiClient, 'getJobResult').mockResolvedValue(
      response({
        jobId: 'job-1',
        downloadLocked: false,
        downloadUrl: '/api/pdf/jobs/job-1/download',
        verification: report({ outcome: 'Passed', headline: 'Released elsewhere' }),
      })
    )
    vi.spyOn(apiClient, 'downloadFile').mockResolvedValue()
    renderWithClient(<ProcessingResults results={[fixedBlocked()]} />)
    await fillForm(user)
    await user.click(screen.getByRole('button', { name: 'This is fixed artwork' }))

    expect(refresh).toHaveBeenCalledWith('job-1')
    await waitFor(() => expect(screen.getByRole('button', { name: /^download$/i })).toBeEnabled())
    expect(screen.getByTestId('verification-panel')).toHaveAttribute('data-outcome', 'Passed')
    expect(screen.getByText('Released elsewhere')).toBeInTheDocument()
    expect(screen.queryByText('This job is not blocked.')).not.toBeInTheDocument()
  })

  it('on 409 nothing-to-confirm shows the stored report and stays locked', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'confirmFixedBarcodes').mockRejectedValue(
      new ApiError('This job has no unconfirmed fixed barcode.', 409, undefined, { code: 'nothing-to-confirm' })
    )
    vi.spyOn(apiClient, 'getJobResult').mockResolvedValue(
      response({
        jobId: 'job-1',
        downloadLocked: true,
        downloadUrl: undefined,
        verification: report({
          outcome: 'Blocked', headline: 'Blocked: lane 2 wrong',
          fixedBarcodes: [finding({ confirmedBy: 'Anna', confirmedAt: '2026-11-24', message: "fixed barcode CODE_128 'ORD5001' confirmed by Anna on 2026-11-24" })],
        }),
      })
    )
    renderWithClient(<ProcessingResults results={[fixedBlocked()]} />)
    await fillForm(user)
    await user.click(screen.getByRole('button', { name: 'This is fixed artwork' }))

    expect(await screen.findByText(/confirmed by Anna/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'This is fixed artwork' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^download$/i })).toBeDisabled()
  })

  it('does not match on the 409 message: a 409 without a known code is shown as an error', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'confirmFixedBarcodes').mockRejectedValue(new ApiError('This job is not blocked.', 409))
    const refresh = vi.spyOn(apiClient, 'getJobResult')
    renderWithClient(<ProcessingResults results={[fixedBlocked()]} />)
    await fillForm(user)
    await user.click(screen.getByRole('button', { name: 'This is fixed artwork' }))

    expect(await screen.findByText('This job is not blocked.')).toBeInTheDocument()
    expect(refresh).not.toHaveBeenCalled()
    expect(screen.getByRole('button', { name: /^download$/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'This is fixed artwork' })).toBeEnabled()
  })

  it('shows an error and re-enables the form when the refresh after a 409 fails', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'confirmFixedBarcodes').mockRejectedValue(
      new ApiError('This job is not blocked.', 409, undefined, { code: 'not-blocked' })
    )
    vi.spyOn(apiClient, 'getJobResult').mockRejectedValue(new ApiError('Job not found', 404))
    renderWithClient(<ProcessingResults results={[fixedBlocked()]} />)
    await fillForm(user)
    await user.click(screen.getByRole('button', { name: 'This is fixed artwork' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/reload/i)
    expect(screen.getByRole('button', { name: 'This is fixed artwork' })).toBeEnabled()
    expect(screen.getByRole('button', { name: /^download$/i })).toBeDisabled()
  })

  it('says one confirmation covers every listed extra barcode, and lists them', () => {
    renderWithClient(
      <FixedBarcodeConfirmForm
        jobId="job-1"
        barcodes={[finding(), finding({ symbology: 'QR_CODE', value: 'LOGO' })]}
        onConfirmed={vi.fn()}
      />
    )
    expect(screen.getByText(/confirms all extra barcodes listed below as fixed artwork/i)).toBeInTheDocument()
    const list = screen.getByTestId('confirm-fixed-list')
    expect(within(list).getByText("CODE_128 'ORD5001'")).toBeInTheDocument()
    expect(within(list).getByText("QR_CODE 'LOGO'")).toBeInTheDocument()
    expect(screen.queryByText(/is the extra barcode/i)).not.toBeInTheDocument()
  })

  it('shows other errors', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient, 'confirmFixedBarcodes').mockRejectedValue(new ApiError('Name is too short.', 400))
    renderWithClient(<FixedBarcodeConfirmForm jobId="job-1" onConfirmed={vi.fn()} />)
    await fillForm(user)
    await user.click(screen.getByRole('button', { name: 'This is fixed artwork' }))
    expect(await screen.findByText('Name is too short.')).toBeInTheDocument()
  })
})
