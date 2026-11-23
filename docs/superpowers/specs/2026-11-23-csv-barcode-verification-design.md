# CSV barcode verification in SheetBuilder: design

Date: 2026-11-23 · Branch: `feature/csv-verification` (from `perf/share-repeated-labels`)

## Intent

Operators build VDP files in Esko Dynamic VDP by linking CSV columns to the objects in a template.
The failure this feature exists to catch: **the operator links the wrong CSV column to the barcode**
(or forgets to relink it). Esko then produces a perfectly valid-looking PDF whose barcodes contain the
wrong data, and it goes to press.

SheetBuilder already receives every VDP file before it goes to press. It should, while making the
sheets, compare the barcodes in that PDF with the CSV the job was made from, and stop the job from
going out when they don't match.

A wrong link is a *systematic* error (wrong on every row), so a quick check of a few rows catches it.
A full check adds protection against row-level problems (shifted, truncated or wrong-run CSV).

## Goals

- Detect a barcode that does not contain the CSV value it should, per lane, and say **which column it
  does contain** (e.g. "lane 2: barcode contains Kolom_1, expected Kolom_2").
- Detect a printed (human-readable) number that does not match the CSV / its barcode on the same label.
- Detect a CSV that does not belong to the PDF (row count ≠ page count, wrong run).
- Two check modes per job: **Quick** (first 10 + last 10 rows) and **Full** (every row), plus **Off**.
- Find the CSV automatically on the Cerm share; let the operator pick it there when it cannot be found.
- **Block** the download on a mismatch, with an override that requires a reason; record everything in
  the job history.

## Non-goals

- Grading barcode print quality (ISO 15415/15416 grade). That needs a physical verifier on a print.
- Checking imposition (sheet order/rotation). The imposition code is tested separately; this checks the
  data in the VDP PDF.
- Uploading a CSV through the browser (the operator picks it on Cerm instead; see "Finding the CSV").
- Validating CSV content itself (duplicates, gaps in numbering); only PDF-vs-CSV agreement.

## Anti-goals (would make this a failure even if it works)

- A check that blocks good jobs because the decoder could not read a code. "Not read" must never be
  treated as "wrong".
- A check that silently passes because it compared nothing (no barcodes found, CSV not found, mode Off).
  Every job must end with an explicit verification state that is visible to the operator and stored.
- Making imposition noticeably slower in Quick mode.

## The CSV standard (given)

The CSV layout is standardised across jobs (confirmed by the user, and observed on Etiflex S-103096 and
Weber 916202 / A17291 / A06234):

- Header: `Kolom_1,pdf_1,omschrijving_1,…,Kolom_N,pdf_N,omschrijving_N` (N = number of lanes).
- **Row r (1-based, excluding header) = page r of the VDP PDF.**
- Lane k's barcode must **equal** `Kolom_k` exactly; its printed number is also `Kolom_k`. Values are
  not always numeric or 8 digits: observed `51600369`, `2761991211` (10 digits) and `D2640001`
  (alphanumeric).
- `pdf_k` names the background placed on lane k. A covering background (e.g. `stans.pdf`, opaque white
  plus die line) hides the barcode, so that lane has no visible barcode on that row.
- `omschrijving_k` is an optional roll text (not checked by this feature).

### Observed on real jobs (2026-11-23, row 2 of each, decoded with zxing-cpp)

| Job | Lanes | Barcode | Decoded = `Kolom_k` | `Kolom_k` literally in page text |
|---|---|---|---|---|
| Etiflex S-103096 vdp1 | 4 | QR | 4/4 | 4/4 |
| Weber A17291 VDP-1 | 3 | Code 128 | 3/3 | 3/3 |
| Weber A06234 | 7 | Code 128 | 7/7 | 7/7 |
| Weber 916202 VDP-1 | 6 | Code 128 | 6/6 | 6/6 |

One variable barcode per lane, ordered left to right like the lanes, no static barcodes; numbers are
real text (not outlines). Row 1 of every job is a covered (`stans.pdf`) row.

## Finding the CSV (decided)

Job folders on Cerm look like this:

```
/Volumes/Cerm/VDP/<customer>/<format>/<job folder>/
    <job>…VDP_1…-vdp.pdf           VDP files in the root (names vary: VDP_1, VDP-1, vdp1, vdp1f)
    csv/<job> VDP_1.csv             one CSV per VDP run ("VDP.csv" when there is a single run)
```

1. **Automatic (primary).** From the uploaded file name, take the job number (leading token, e.g.
   `916202`, `A17291`, `S-103096`) and the VDP run number (`vdp[ _-]?(\d+)`, case-insensitive; none →
   single run). Look for a job folder starting with that job number at depth
   `<root>/<customer>/<format>/<job folder>` under the configured root (`Verification:CermRoot`,
   default `/Volumes/Cerm/VDP`), then `csv/*VDP_<n>.csv` (or the only CSV for a single run).
2. **Confirm by content** inside the job: CSV row count must equal the PDF page count, and the first
   row that has uncovered lanes must have its `Kolom_k` values on its page. Before upload only the
   file match is known; a confirmation failure inside the job blocks it (see Outcome rules).
3. **Operator picks (fallback).** When step 1 or 2 does not yield exactly one confirmed CSV, the form
   shows a file browser on Cerm (server-side, restricted to `CermRoot`) starting in the closest folder
   found, and the operator selects the CSV.

The lookup happens **before upload**, from the file name the browser already knows, so the operator
sees "CSV: csv/916202_612503 VDP_1.csv" (or the picker) before starting the job. Content confirmation
runs inside the job, once the PDF is on the server.

## What gets checked (decided: approach A + C)

Per checked row r (Quick: rows 1–10 and the last 10; Full: all rows; small CSVs are checked fully):

- **A. Barcodes, by rendering and decoding.** Render page r to an image and decode all barcodes on it
  (QR, DataMatrix, Code 128, Codabar, EAN/UPC at least). Assign each decoded barcode to a lane by its
  horizontal position (left to right). For each lane k:
  - covered lane (`pdf_k` is a covering background, see "Configuration"): no barcode expected; skip.
  - decoded value = `Kolom_k` (exact, after trimming whitespace; Codabar start/stop characters
    stripped) → OK.
  - decoded value ≠ `Kolom_k` → **wrong**; also record which column(s) of that row it equals.
  - *My call:* a decoded barcode that matches no column and has the same value on every checked row is
    treated as static artwork: reported, not counted as wrong. None were seen in real jobs.
  - nothing decoded → retry at a higher resolution; still nothing → **not read**.
- **C. Printed number.** Extract the page text with positions. In lane k's horizontal band, the text
  must contain `Kolom_k` literally (values can be alphanumeric, so no digit-pattern matching). If the
  band contains another row value of a *different* column instead → **wrong** (text). If no CSV value
  is found in the band → **not read** (text), same rules as barcodes (never blocks on its own).
- **Lane bands** (*my call*): derived from the barcode positions found across the checked rows
  (lanes are left to right; covered lanes on one row are seen on other rows), not from page width ÷ N,
  because pages have margins and marks.

### Outcome rules

| Situation | Result |
|---|---|
| CSV rows ≠ PDF pages, or the first checkable row's values are not on its page | **Blocked**: "CSV does not belong to this PDF"; the report names the CSV used, so the operator can pick another and run again (*my call*: no paused job state; the confirmation inside the job is final, a wrong automatic match must not slip through as "not checked") |
| Any **wrong** barcode or wrong printed number | **Blocked**, with per-lane diagnosis |
| A lane where **every** expected barcode in the checked rows is *not read* | **Blocked**: "lane k: no barcode found" (could be a missing link) |
| Some *not read*, rest OK | **Passed with warning** (count shown); not blocked |
| All OK | **Passed** |
| Mode Off, or no CSV and operator did not pick one | **Not checked** (shown and stored; not blocked) |

The per-lane diagnosis aggregates over the checked rows, e.g. "lane 2: 20/20 barcodes contain
Kolom_1, expected Kolom_2", plus up to 20 example rows with expected and actual values.

## Blocking and override (decided)

- The sheets are still produced. On **Blocked**, the job ends in a new state `VerificationFailed`
  (distinct from `Failed`, which means processing crashed). The download endpoint refuses the file
  (HTTP 423 Locked) for that job.
- The result screen shows the report and an **"Download anyway"** button that requires a free-text
  reason (minimum 10 characters). The override is stored (reason, time) and unlocks the download.
- SheetBuilder has no user accounts, so the override records the reason and time, not a person.
  The reason field's placeholder asks the operator to include their name.

### Closing the bypasses (decided: only the web page uses SheetBuilder's output)

The block must not be avoidable. Today there are three ways around a download lock:

1. Output PDFs live in `wwwroot/uploads`, which `UseStaticFiles` serves publicly at `/uploads/<file>`.
   Move job files to a non-public folder (e.g. `<ContentRoot>/Data/jobs`); downloads only via the API.
2. `POST /api/pdf/process` (synchronous) returns a download URL directly. Apply the same verification
   and lock (or retire it; nothing but the web page uses it).
3. Upload duplicate detection (`UploadFingerprint`: name, size, rotation, order) returns an earlier
   result without re-running. Add the CSV path and check mode to the fingerprint, and never hand back
   a `VerificationFailed` result as if it were complete.

## Data and history

- New table `JobVerification` (JobId, Mode, CsvPath, CsvRows, PdfPages, RowsChecked, BarcodesOk,
  BarcodesWrong, BarcodesNotRead, TextWrong, Outcome, ReportJson, OverrideReason, OverrideAt,
  CreatedAt). `JobHistory` itself is not changed.
- **Schema update must be explicit.** The app uses `EnsureCreated`, which does not add tables to an
  existing database, so production would silently lack the table. `DatabaseInitializer` must run
  `CREATE TABLE IF NOT EXISTS` for `JobVerification` on startup.
- The daily report gets a verification line (checked / passed / blocked / overridden / not checked).

## Constraints

- Runs on the production Mac (macOS arm64, .NET 8). New libraries must run there and must not be
  AGPL (iText already is; Ghostscript and PDFsharp ≥ 6.5 are AGPL). Candidate stack, to be confirmed
  by the builder: PDFium for rendering and text (Apache/BSD, via a maintained .NET wrapper with
  osx-arm64 binaries) and ZXing.Net (Apache-2.0) for decoding.
- Verification reads the **uploaded VDP PDF**, so it must finish before the service deletes the source
  file (today `Impose` deletes it in `finally`).
- Quick mode must add only seconds. Full mode may take minutes on large jobs (≈ 20,000 pages); it must
  report progress through the existing progress stream (new stage `Verifying`) and use multiple cores.
- The Cerm share may be slow or unmounted; lookups must time out (a few seconds) and fall back to the
  picker rather than hang the form.
- The file browser must not allow access outside `CermRoot` (canonical-path check), and only lists
  folders and `.csv` files.
- Lessons from the prototype (scratchpad `verify_vdp.py`): OpenCV failed to read 0.17% of Esko's own
  valid QR codes, so retries and the "not read ≠ wrong" rule are essential; and masking regions hid a
  real defect once, so this feature must not mask anything it is supposed to check.

## Configuration

- `Verification:DefaultMode`: `Quick` (my call: it catches the target error in seconds; operators can
  switch to Full or Off per job).
- `Verification:CermRoot`: default `/Volumes/Cerm/VDP`.
- `Verification:CoveringBackgrounds`: default `["stans.pdf"]`; lanes whose `pdf_k` is in this list
  expect no visible barcode.
- `Verification:QuickRows`: default 10 (first N and last N).

## Approaches considered

- **A. Render + decode (chosen, with C).** Checks what a scanner sees, for any barcode type and any
  way Esko draws it. Costs a renderer dependency and minutes in Full mode; needs the not-read rule.
- **B. Read barcodes from the PDF drawing instructions.** Exact and fast, but needs a parser per
  barcode type and per drawing style, and breaks silently when Esko draws differently. Too fragile for
  a safety check.
- **C. Compare only the printed number.** Fast, but misses the target error (number linked correctly,
  barcode linked wrong). Chosen only as an addition to A.
- CSV discovery: automatic lookup with a picker fallback (chosen) vs. always picking the PDF on Cerm
  inside SheetBuilder (bigger workflow change; kept only as the fallback for the CSV).

## Left to the builder

- Exact .NET libraries for rendering/text and decoding (within the constraints above), and render
  resolutions/retry strategy.
- How lanes are derived from barcode positions when a row has covered lanes (use the CSV's lane count
  and the uncovered lanes' expected order).
- API shape: a lookup endpoint (`file name → candidates`), a browse endpoint, a CSV path on the
  existing process request, and an override endpoint; frontend changes in `ProcessingForm` and
  `ProcessingResults`.
- Whether verification runs before, after, or alongside imposition, as long as the constraints hold.
