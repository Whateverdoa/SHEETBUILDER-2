# CSV Barcode Verification Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** While SheetBuilder imposes a VDP PDF, compare its barcodes and printed numbers with the CSV the job was made from, and lock the download (override with reason) when they disagree.

**Architecture:** A pure verifier decides outcomes from per-page readings; a page inspector produces those readings (PDFium render + ZXing decode for barcodes, iText for positioned text); a locator finds the CSV on Cerm. `PdfProcessingService` runs the check after imposition and before deleting the source; results go to a new `JobVerification` table, and the download endpoint refuses blocked jobs. Output files move out of `wwwroot`.

**Tech Stack:** .NET 8, ASP.NET Core, EF Core SQLite, iText 8 (existing), PDFtoImage 5.4.0 (MIT; PDFium + SkiaSharp, osx-arm64), ZXing.Net.Bindings.SkiaSharp 0.16.25 (Apache-2.0), xUnit; React + TypeScript + Vitest.

**Spec:** `docs/superpowers/specs/2026-11-23-csv-barcode-verification-design.md`

## Global Constraints

- Runs on macOS arm64, .NET 8. No AGPL dependencies added (Ghostscript, PDFsharp ≥ 6.5 excluded). Library versions above were verified on the production Mac (2026-11-23 spike).
- CSV standard: header `Kolom_k,pdf_k,omschrijving_k` for k = 1..N; row r = page r; barcode on lane k must equal `Kolom_k` exactly after trimming (Codabar start/stop A–D stripped).
- "Not read" never blocks on its own; a lane blocks only if *every* expected barcode in the checked rows is not read.
- Outcomes: `Passed`, `PassedWithWarnings`, `Blocked`, `NotChecked`. Job state for blocked jobs: `VerificationFailed` (distinct from `Failed`). Blocked download → HTTP 423.
- Override reason: minimum 10 characters; store reason and UTC time.
- Config: `Verification:DefaultMode` = `Quick`; `Verification:CermRoot` = `/Volumes/Cerm/VDP`; `Verification:CoveringBackgrounds` = `["stans.pdf"]`; `Verification:QuickRows` = 10; `Verification:LookupTimeoutSeconds` = 3.
- Schema: `JobVerification` created with `CREATE TABLE IF NOT EXISTS` in `DatabaseInitializer` (EnsureCreated does not alter existing DBs).
- Nothing may be served from `wwwroot/uploads` any more; downloads only through the API.
- Run backend tests with `cd ConsoleApp1_vdp_sheetbuilder && dotnet test`; frontend with `cd sheetbuilder-frontend && npm run test:run`.

## Review Focus

1. **Quick mode on stans-heavy CSVs:** row 1 (and roll-start rows) are fully covered on every real job. Quick must take the first and last 10 rows *that have at least one uncovered lane*, not rows 1–10, otherwise it checks nothing. → Task 1 test `Quick_SkipsFullyCoveredRows`.
2. **CSV exported by Excel with `;`, BOM, CRLF or quoted fields:** must parse the same as the comma file. → Task 1 test `Load_AcceptsSemicolonBomCrlfAndQuotes`.
3. **Cerm unmounted or slow:** lookup must return `NotFound` within the timeout, never hang the form. → Task 4 test `Locate_ReturnsNotFound_WhenRootMissing` and `Locate_TimesOut`.
4. **Uploaded name differs from the Cerm name** (`… (1).pdf`, renamed): lookup still keys on job number + VDP run; ambiguity goes to the picker, never a guess. → Task 4 test `Locate_IgnoresBrowserCopySuffix` and `Locate_ReturnsCandidates_WhenAmbiguous`.
5. **Same PDF re-uploaded with another CSV or mode:** must run again, not return the earlier (possibly blocked) result. → Task 6 test `Fingerprint_DiffersByCsvAndMode`.

## File Structure

Backend, all under `ConsoleApp1_vdp_sheetbuilder/ConsoleApp1_vdp_sheetbuilder/`:

| File | Responsibility |
|---|---|
| `Services/Verification/VerificationCsv.cs` | Parse the standard CSV; row/lane access |
| `Services/Verification/RowSelector.cs` | Which rows Quick/Full check |
| `Services/Verification/PageReading.cs` | `DecodedBarcode`, `TextRun`, `PageReading` records |
| `Services/Verification/IPageInspector.cs`, `PdfPageInspector.cs` | Render + decode barcodes, positioned text |
| `Services/Verification/CsvVerifier.cs`, `VerificationReport.cs` | Pure outcome logic and report |
| `Services/Verification/CsvLocator.cs`, `CermBrowser.cs` | Find CSV on Cerm; confined folder listing |
| `Services/Verification/VerificationOptions.cs` | Config binding |
| `Data/Entities/JobVerificationEntity.cs`, `Services/Verification/JobVerificationStore.cs` | Persistence |
| `Controllers/VerificationController.cs` | locate / browse / override endpoints |

Tests under `ConsoleApp1_vdp_sheetbuilder.Tests/Verification/`. Frontend: `src/types/api.ts`, `src/services/api-client.ts`, `src/components/features/ProcessingForm.tsx`, `src/components/features/ProcessingResults.tsx`, new `src/components/features/CsvPicker.tsx`, `src/components/features/VerificationPanel.tsx`.

---

### Task 1: CSV model and row selection

**Files:**
- Create: `Services/Verification/VerificationCsv.cs`, `Services/Verification/RowSelector.cs`, `Services/Verification/VerificationOptions.cs`
- Test: `ConsoleApp1_vdp_sheetbuilder.Tests/Verification/VerificationCsvTests.cs`, `RowSelectorTests.cs`

**Interfaces:**
- Produces:
  - `enum VerificationMode { Off, Quick, Full }`
  - `class VerificationOptions { VerificationMode DefaultMode = Quick; string CermRoot = "/Volumes/Cerm/VDP"; string[] CoveringBackgrounds = ["stans.pdf"]; int QuickRows = 10; int LookupTimeoutSeconds = 3; }`
  - `sealed class VerificationCsv { int LaneCount; int RowCount; string Value(int row, int lane); string Background(int row, int lane); bool IsCovered(int row, int lane, IReadOnlyCollection<string> covering); static VerificationCsv Load(string path); }` (row and lane are 1-based)
  - `static IReadOnlyList<int> RowSelector.Select(VerificationCsv csv, VerificationMode mode, int quickRows, IReadOnlyCollection<string> covering)`

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Load_ReadsLanesAndRows()          // header Kolom_1..3 + pdf_k + omschrijving_k, 2 rows
{ var csv = VerificationCsv.Load(Write("Kolom_1,pdf_1,omschrijving_1,Kolom_2,pdf_2,omschrijving_2\nD2640001,leeg.pdf,,D2656001,stans.pdf,\n"));
  Assert.Equal(2, csv.LaneCount); Assert.Equal(1, csv.RowCount);
  Assert.Equal("D2656001", csv.Value(1, 2)); Assert.True(csv.IsCovered(1, 2, new[] { "stans.pdf" })); }
[Fact] public void Load_AcceptsSemicolonBomCrlfAndQuotes()  // "﻿Kolom_1;pdf_1;omschrijving_1\r\n\"0012\";leeg.pdf;\"Rulle 01 | a; b\"\r\n" → Value(1,1)=="0012"
[Fact] public void Load_RejectsNonStandardHeader()           // header "Code,File" → throws InvalidDataException mentioning "Kolom_1"
[Fact] public void Quick_TakesFirstAndLastRows()             // 50 uncovered rows, quickRows 10 → [1..10, 41..50]
[Fact] public void Quick_SkipsFullyCoveredRows()             // rows 1 and 12 all-stans → first block is 2..11 then 13; last block unaffected
[Fact] public void Quick_SmallCsvChecksEveryRow()            // 15 rows → 1..15, no duplicates
[Fact] public void Full_TakesAllRowsWithAnUncoveredLane()
[Fact] public void Off_TakesNothing()
```

- [ ] **Step 2: Run them to verify they fail** — `dotnet test --filter "FullyQualifiedName~Verification"`: compile errors (types missing).
- [ ] **Step 3: Implement** `VerificationCsv.Load` (delimiter = whichever of `,`/`;` appears in the header; strip BOM; RFC-4180 quotes; CRLF) and `RowSelector.Select`.
- [ ] **Step 4: Run the tests** — all pass.
- [ ] **Step 5: Commit** — `feat(api): parse standard VDP CSV and select rows to verify`

### Task 2: Page inspector (render, decode, positioned text)

**Files:**
- Modify: `ConsoleApp1_vdp_sheetbuilder.csproj` (add `PDFtoImage` 5.4.0, `ZXing.Net.Bindings.SkiaSharp` 0.16.25)
- Create: `Services/Verification/PageReading.cs`, `IPageInspector.cs`, `PdfPageInspector.cs`
- Test: `ConsoleApp1_vdp_sheetbuilder.Tests/Verification/PdfPageInspectorTests.cs` (fixtures built with iText's `Barcode128` and `BarcodeQRCode` + `ShowText`)

**Interfaces:**
- Produces:
  - `record DecodedBarcode(string Value, string Format, float CentreX)` (CentreX in PDF points from the page's left edge)
  - `record TextRun(string Text, float CentreX)`
  - `record PageReading(int PageNumber, float PageWidth, IReadOnlyList<DecodedBarcode> Barcodes, IReadOnlyList<TextRun> Text)`
  - `interface IPageInspector : IDisposable { int PageCount { get; } PageReading Read(int pageNumber, IReadOnlyList<(float Left, float Right)>? retryBands = null); }`
  - `interface IPageInspectorFactory { IPageInspector Open(string pdfPath); }` with `PdfPageInspectorFactory`

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Read_DecodesCode128AndQrWithPositions()     // page: Code128 "D2640001" at x≈50pt, QR "11880001" at x≈300pt
{ var r = Open(fixture).Read(1);
  Assert.Equal(new[] { "D2640001", "11880001" }, r.Barcodes.OrderBy(b => b.CentreX).Select(b => b.Value));
  Assert.InRange(r.Barcodes.First().CentreX, 30, 120); }
[Fact] public void Read_ReturnsTextRunsWithPositions()         // ShowText "2761991211" at x=400 → TextRun with Text "2761991211", CentreX in 380..460
[Fact] public void Read_RetryBandFindsBarcodeMissedOnFirstPass() // retryBands covering a small Code128 → decoded
[Fact] public void Read_StripsCodabarStartStop()               // Codabar "A12345B" → Value "12345"
[Fact] public void PageCount_MatchesPdf()
```

- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement `PdfPageInspector`**: render with `PDFtoImage.Conversion.ToImage(stream, page, new RenderOptions(Dpi: 200))`; decode with `BarcodeReader.DecodeMultiple` (`TryHarder`, formats QR, DataMatrix, Code 128, Codabar, EAN-13, EAN-8, UPC-A); for each retry band re-render that page at 300 dpi and decode the cropped band. Text via iText `PdfCanvasProcessor` + an `IEventListener` collecting `TextRenderInfo` words with their base-line centre. Dispose every `SKBitmap`.
- [ ] **Step 4: Run the tests** — pass.
- [ ] **Step 5: Commit** — `feat(api): read barcodes and positioned text from VDP pages`

### Task 3: Verifier (pure outcome logic)

**Files:**
- Create: `Services/Verification/CsvVerifier.cs`, `Services/Verification/VerificationReport.cs`
- Test: `ConsoleApp1_vdp_sheetbuilder.Tests/Verification/CsvVerifierTests.cs` (fake `IPageInspector` returning canned `PageReading`s)

**Interfaces:**
- Consumes: Task 1 `VerificationCsv`, `RowSelector`; Task 2 `IPageInspector`, `PageReading`.
- Produces:
  - `enum VerificationOutcome { Passed, PassedWithWarnings, Blocked, NotChecked }`
  - `record LaneFinding(int Lane, int Ok, int Wrong, int NotRead, int TextWrong, int TextNotRead, string? ContainsColumn, string Summary)`
  - `record RowProblem(int Row, int Lane, string Expected, string? Actual, string Kind)` (Kind: `wrong`, `not-read`, `text-wrong`, `text-not-read`)
  - `record VerificationReport(VerificationOutcome Outcome, string Headline, VerificationMode Mode, int CsvRows, int PdfPages, int RowsChecked, IReadOnlyList<LaneFinding> Lanes, IReadOnlyList<RowProblem> Examples)` (Examples capped at 20)
  - `static VerificationReport CsvVerifier.Verify(VerificationCsv csv, IPageInspector pages, VerificationMode mode, VerificationOptions options, Action<int, int>? onRowChecked = null)`

- [ ] **Step 1: Write the failing tests** (each asserts `Outcome` and the exact headline or lane summary):

```csharp
[Fact] public void AllMatch_Passes()
[Fact] public void SwappedColumns_BlocksWithDiagnosis()   // lane 2 always shows Kolom_1 → Blocked; Lanes[1].Summary == "lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2"
[Fact] public void RowCountMismatch_Blocks()              // csv 100 rows, pdf 99 pages → Blocked, Headline == "CSV does not belong to this PDF: 100 rows, 99 pages"
[Fact] public void FirstCheckedRowNotOnPage_Blocks()      // values of another run → Blocked "CSV does not belong to this PDF"
[Fact] public void SomeNotRead_PassesWithWarning()         // 3 of 80 not read, rest OK → PassedWithWarnings
[Fact] public void LaneNeverRead_Blocks()                  // lane 3 not read on every checked row → Blocked "lane 3: no barcode found"
[Fact] public void CoveredLanes_AreNotExpected()           // stans lanes produce no barcode → Passed
[Fact] public void TextWrong_Blocks()                      // barcode right, text in lane 1 band shows Kolom_2 → Blocked
[Fact] public void TextMissing_IsWarningOnly()             // no text at all → PassedWithWarnings
[Fact] public void StaticBarcode_IsIgnoredAndReported()    // extra constant "8712345678906" on every row → Passed, reported once
[Fact] public void ModeOff_NotChecked()
[Fact] public void LanesAssignedByPosition_NotPageWidth()  // barcodes clustered at x 60/260/460 on a 900pt page with a 200pt margin → lanes 1..3 correct
```

- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement `CsvVerifier.Verify`**: row selection via `RowSelector`; lane bands = midpoints between the per-lane median `CentreX` of barcodes that equal their row's `Kolom_k` (fall back to equal division of the span between outermost barcode centres when a lane never matched); pass missing lanes as `retryBands` to `IPageInspector.Read`; text run belongs to the band containing its `CentreX`; apply the spec's Outcome rules table.
- [ ] **Step 4: Run the tests** — pass.
- [ ] **Step 5: Commit** — `feat(api): verify VDP barcodes and numbers against CSV`

### Task 4: CSV locator and Cerm browser

**Files:**
- Create: `Services/Verification/CsvLocator.cs`, `Services/Verification/CermBrowser.cs`
- Test: `ConsoleApp1_vdp_sheetbuilder.Tests/Verification/CsvLocatorTests.cs`, `CermBrowserTests.cs` (temp directory trees `<root>/<customer>/<format>/<job>/csv/…`)

**Interfaces:**
- Produces:
  - `record CsvLookupResult(string Status, string? CsvPath, IReadOnlyList<string> Candidates, string? NearestFolder, string Message)` (Status: `found`, `ambiguous`, `not-found`)
  - `static CsvLookupResult CsvLocator.Locate(string uploadedFileName, VerificationOptions options, CancellationToken ct)`
  - `record CermEntry(string Name, string RelativePath, bool IsFolder)`
  - `static IReadOnlyList<CermEntry> CermBrowser.List(string cermRoot, string relativePath)` (throws `UnauthorizedAccessException` outside root)

- [ ] **Step 1: Write the failing tests**

```csharp
[Theory]
[InlineData("916202_1 barcode_VDP_1_35x980-vdp.pdf", "916202_612503/csv/916202_612503 VDP_1.csv")]
[InlineData("A17291_01 VDP-2 6x930-vdp.pdf",          "A17291_675152/csv/A17291_675152 VDP_2.csv")]
[InlineData("S-103096-PLUSPACK-vdp1f-vdp.pdf",        "S-103096/csv/S-103096 VDP_1.csv")]
[InlineData("A06234_01 667554_CODE_VDP 15x945-vdp.pdf","A06234_667554/csv/A06234_667554 VDP.csv")]   // single run
public void Locate_FindsCsvByJobAndRun(string upload, string expectedRelative)
[Fact] public void Locate_IgnoresBrowserCopySuffix()          // "916202_1 barcode_VDP_1_35x980-vdp (1).pdf" → same CSV
[Fact] public void Locate_ReturnsCandidates_WhenAmbiguous()   // two job folders start with 916202 → Status "ambiguous", 2 candidates
[Fact] public void Locate_ReturnsNotFound_WhenRootMissing()
[Fact] public void Locate_TimesOut()                          // cancelled token → "not-found", Message contains "timed out"
[Fact] public void Browse_ListsFoldersAndCsvOnly()
[Fact] public void Browse_RejectsPathOutsideRoot()            // "../../etc" → UnauthorizedAccessException
```

- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement**: job number = `^([A-Z]-?\d{5,6}|[A-Z]?\d{5,6})`; run = `(?i)vdp[ _-]?(\d+)` (none → single run); search only depth 3 directories under root whose name starts with the job number; within `csv/`, prefer `*VDP_<n>.csv`, else the only CSV for a single run; canonical-path confinement in `CermBrowser` (same pattern as `UploadPaths.ForUpload`).
- [ ] **Step 4: Run the tests** — pass.
- [ ] **Step 5: Commit** — `feat(api): locate the job CSV on Cerm with a confined browser fallback`

### Task 5: Persistence

**Files:**
- Create: `Data/Entities/JobVerificationEntity.cs`, `Services/Verification/JobVerificationStore.cs`
- Modify: `Data/SheetBuilderDbContext.cs` (DbSet), `Data/DatabaseInitializer.cs` (CREATE TABLE IF NOT EXISTS + index on JobId and OutputFileName), `Program.cs` (DI, options binding `Verification`)
- Test: `ConsoleApp1_vdp_sheetbuilder.Tests/Verification/JobVerificationStoreTests.cs`

**Interfaces:**
- Consumes: Task 3 `VerificationReport`.
- Produces: `interface IJobVerificationStore { Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report); Task<JobVerificationEntity?> GetByJobAsync(string jobId); Task<JobVerificationEntity?> GetByOutputFileAsync(string outputFileName); Task<bool> OverrideAsync(string jobId, string reason); }`. Entity columns exactly as the spec's Data section, plus `OutputFileName`; `ReportJson` = serialized `VerificationReport`.

- [ ] **Step 1: Write the failing tests**: `Initializer_AddsTableToExistingDatabase` (create a SQLite DB containing only `JobHistory`, run `DatabaseInitializer.InitializeAsync`, assert `JobVerification` exists); `Save_ThenGetByOutputFile`; `Override_RequiresTenCharacters` (9 chars → false, nothing stored); `Override_StoresReasonAndUtcTime`.
- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement** entity, DbSet, raw `CREATE TABLE IF NOT EXISTS "JobVerification" (…)` after `EnsureCreatedAsync`, and the store.
- [ ] **Step 4: Run the tests** — pass.
- [ ] **Step 5: Commit** — `feat(api): store verification results with explicit schema update`

### Task 6: Run verification inside the job

**Files:**
- Modify: `Models/PdfProcessingRequest.cs` (`string? CsvPath`, `VerificationMode? VerificationMode`), `Models/PdfProcessingResponse` (add `VerificationReport? Verification`, `bool DownloadLocked`), `Models/ProgressModels.cs` (`ProcessingStage.Verifying`, `ProcessingStage.VerificationFailed`), `Models/UploadFingerprint.cs` (add `CsvPath`, `Mode`), `Services/PdfProcessingService.cs`, `Services/ProgressService.cs` (`BlockJob(string jobId, PdfProcessingResponse result)`), `Controllers/PdfController.cs` (both `/process` and `/process-with-progress`)
- Test: `ConsoleApp1_vdp_sheetbuilder.Tests/Verification/VerificationPipelineTests.cs`, extend `PdfProcessingIntegrationTests.cs`

**Interfaces:**
- Consumes: Tasks 1–5.
- Produces: `PdfProcessingService` constructor gains `IPageInspectorFactory`, `IJobVerificationStore`, `IOptions<VerificationOptions>`; `IPdfProcessingService.ProcessPdfWithProgressFromPath(..., string? csvPath, VerificationMode mode)` (other two entry points get the same two parameters). Response JSON adds `verification` and `downloadLocked`.

- [ ] **Step 1: Write the failing tests**: `Blocked_JobEndsVerificationFailed_SheetsStillProduced`; `Passed_JobCompletesWithReport`; `NoCsv_NotChecked_NotLocked`; `SourceDeletedOnlyAfterVerification`; `Progress_ReportsVerifyingStage`; `Fingerprint_DiffersByCsvAndMode`; `DuplicateOfBlockedJob_IsNotReturnedAsCompleted`; `SyncProcessEndpoint_AlsoVerifies`.
- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement**: after `source.Impose(...)`, if a CSV path is given and mode ≠ Off, open the uploaded PDF with `IPageInspectorFactory`, run `CsvVerifier.Verify` with progress mapped to 90–99 %, save via the store; on `Blocked` set `DownloadLocked = true` and the controller calls `ProgressService.BlockJob` instead of `CompleteJob`; delete the source in `finally` only after this. CSV paths from the request must resolve inside `CermRoot` (reject otherwise, 400).
- [ ] **Step 4: Run the tests** — pass, plus the whole suite.
- [ ] **Step 5: Commit** — `feat(api): verify against CSV during sheet production`

### Task 7: Close the bypasses, lock downloads, override and lookup endpoints

**Files:**
- Modify: `Models/FileStorageOptions.cs` (`GetStoragePath(string contentRootPath)` → `<ContentRoot>/Data/files`), every caller of `GetStoragePath`/`WebRootPath` + `"uploads"` (`PdfController`, `FileCleanupService`, `PdfProcessingService` upload save), `Controllers/PdfController.cs` (`DownloadFile` checks the store → 423 `{ success=false, locked=true, headline }`)
- Create: `Controllers/VerificationController.cs`: `GET /api/verification/locate?fileName=`, `GET /api/verification/browse?path=`, `POST /api/verification/{jobId}/override` body `{ reason }`
- Test: `ConsoleApp1_vdp_sheetbuilder.Tests/Verification/VerificationEndpointTests.cs`, update `DownloadFileTests.cs`

**Interfaces:**
- Consumes: Tasks 4–6.
- Produces (used by Task 8): `locate` → `CsvLookupResult` JSON; `browse` → `CermEntry[]`; `override` → `{ success, downloadUrl }` or 400 `{ message: "Reason must be at least 10 characters" }`.

- [ ] **Step 1: Write the failing tests**: `StaticUploadsPath_Returns404` (`GET /uploads/<output>` after a job → 404); `Download_LockedJob_Returns423`; `Override_ThenDownload_Returns200`; `Override_ShortReason_Returns400`; `Browse_OutsideRoot_Returns403`; `Locate_ReturnsFound` (temp `CermRoot` via factory config).
- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement** the storage move (also move leftovers on startup: none required, cleanup service ages them out of the old folder), the lock check and the controller.
- [ ] **Step 4: Run the tests** — pass, whole suite green.
- [ ] **Step 5: Commit** — `feat(api): lock blocked downloads, add override and CSV lookup endpoints`

### Task 8: Frontend

**Files:**
- Modify: `src/types/api.ts`, `src/services/api-client.ts`, `src/components/features/ProcessingForm.tsx`, `src/components/features/ProcessingResults.tsx`
- Create: `src/components/features/CsvPicker.tsx`, `src/components/features/VerificationPanel.tsx`
- Test: `src/test/api-client.test.ts` (extend), `src/test/verification.test.tsx`

**Interfaces:**
- Consumes: Task 7 endpoints; response fields `verification`, `downloadLocked`.
- Produces: `apiClient.locateCsv(fileName): Promise<CsvLookupResult>`, `apiClient.browseCerm(path): Promise<CermEntry[]>`, `apiClient.overrideVerification(jobId, reason): Promise<{ downloadUrl: string }>`; form fields `verificationMode: 'Off' | 'Quick' | 'Full'` (default `'Quick'`) and per-file `csvPath`.

- [ ] **Step 1: Write the failing tests**: form appends `csvPath` and `verificationMode` to the upload; each queued file shows "CSV: <relative path>" after lookup or a "Choose CSV on Cerm" button when `not-found`/`ambiguous`; blocked result shows the headline, lane summaries and a disabled download until an override reason of ≥ 10 characters is submitted (placeholder "Reason and your name"); `NotChecked` shows "Not checked against CSV".
- [ ] **Step 2: Run them to verify they fail** — `npm run test:run`.
- [ ] **Step 3: Implement** the components (Tailwind, existing `ui/` primitives).
- [ ] **Step 4: Run** `npm run test:run`, `npm run lint`, `npm run build` — all pass.
- [ ] **Step 5: Commit** — `feat(frontend): CSV verification controls, picker and blocked-job override`

### Task 9: Daily report and real-job acceptance

**Files:**
- Modify: `Services/ReportService.cs` (verification counts: checked / passed / blocked / overridden / not checked)
- Create: `ConsoleApp1_vdp_sheetbuilder.Tests/Verification/RealJobAcceptanceTests.cs` (skipped unless env `SHEETBUILDER_REAL_JOBS` points to a folder with the copies below)

- [ ] **Step 1: Write the failing tests**: report contains the five counts; acceptance (Quick and Full) on Weber 916202 VDP_1, A17291 VDP_1, A06234 and Etiflex S-103096 vdp1 with their CSVs → `Passed` or `PassedWithWarnings`, zero `wrong`; the same jobs with `Kolom_1`/`Kolom_2` swapped in a copied CSV → `Blocked` with "lane 1: … contain Kolom_2, expected Kolom_1".
- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement** the report counts; run acceptance with `SHEETBUILDER_REAL_JOBS=<scratchpad>/weber-etiflex`; record Quick and Full timings per job in the commit message.
- [ ] **Step 4: Run** the whole backend and frontend suites — green.
- [ ] **Step 5: Commit** — `feat(api): verification in daily report; real-job acceptance`
