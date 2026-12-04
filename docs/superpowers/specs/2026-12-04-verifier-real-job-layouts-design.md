# Verifier on real jobs: CSV layouts and barcode determination (Stage 1)

Date: 2026-12-04 · Branch: `feature/csv-verification` · Builds on `2026-11-23-csv-barcode-verification-design.md` (and its 2026-11-24 addendum)

## Why

On 2026-12-04 the branch was run against 17 real production jobs from the live uploads folder, with their CSVs from Cerm (scripts: `scratchpad/regress/verify.py`, not in the repo). The imposition was pixel-identical to production on all 24 jobs and 11,079 sheets. The verifier was not ready: with the default mode `Rolls` it **falsely blocked 10 of 17 good jobs**. It caught the deliberate mix-up (A20435 BLAUW PDF with the GROEN CSV → Blocked) and passed the 4 jobs in the standard layout.

| Cause | Jobs |
|---|---|
| CSV header is not exactly `Kolom_k,pdf_k,omschrijving_k` | 8: A06616, Maandstickers (A23713), Kerstman (A23129), and five df_naar_csv CSVs (tuana thee ×3, Tuana Kruiden, Seed labels) |
| Lane has no barcode at all, even though every printed number matched → "no barcode found" | 1: A20975 (number-only labels) |
| Barcode type not in the reader list (Code 39) | 1: Quirlsberg (A24775) |

Goal: the verifier can go live with `Rolls` as the default without blocking good jobs. It must still block the errors it exists for: the wrong CSV, a barcode or number wired to the wrong column or lane, and a wrong value.

## Goals

1. Read the NumGen-family CSV layouts by column name. These are the standard layout plus the variants with extra columns or other names (A06616, Maandstickers, Kerstman).
2. **Determine the barcode first.** Per lane, find out which barcode type the label uses before checking values. Switch on every barcode type ZXing.Net can read.
3. A lane verified by its printed value alone (no barcode) passes.
4. When the verifier cannot check something, it says **"Not checked"** with an explanation instead of blocking. This applies to an unknown CSV layout (including every df_naar_csv CSV for now) and to a lane where nothing could be matched.
5. The 17 real jobs become a repeatable acceptance run.

## Non-goals (Stage 2 or later)

- The df_naar_csv mode itself. In Stage 1 these jobs come out Not checked, recognised by layout. Section 7 describes the coming format (the test branch) and the proposed mode, so Stage 1 doesn't block it.
- Detecting barcodes from PDF vector geometry, the ZXingCpp decoder for MicroQR, DataBar Limited and MicroPDF417, and "same pattern on every label" checks for fixed control codes. See `scratchpad/barcode-research.md`.
- MSI and Laetus Pharmacode (see Decisions, D5).
- Code 32 (Paraf Italy) and PZN value conversion.

## Anti-goals: these would make it a failure even if it works

- **Learning which column the barcode encodes from the PDF.** The verifier exists to catch a barcode wired to the wrong column. If it learned "this barcode encodes `hoofdtekst_1`", it would accept exactly that error. Which column is expected stays fixed by rule. Only the barcode **type** is determined from the PDF.
- Turning a real mismatch into "Not checked". Not checked is only for "nothing to compare with", never for "compared and different".
- Making operators override routinely. An override every day trains people to stop reading.

## Decisions taken with Mike (2026-12-04)

- D1. Switch on all readable barcode types.
- D2. An unknown CSV layout gives **Not checked plus an explanation**, not Blocked.
- D3. **Determine the barcode type first**, then verify with that type.
- D4. No tiering (common types first, the rest after). The extra cost is milliseconds: measured per 200-dpi page, 4–320 ms for 6 common types against 12–470 ms for all 16 types; trying each of the 16 types separately took at most 730 ms.
- D5 (my call, flagged): **MSI and Pharmacode are left out of Stage 1.** Measured on 8 jobs, Pharmacode "found" 3–10 false codes on every page, including pages without any barcode, and MSI found 2 on Quirlsberg. Both have no start/stop pattern or check digit. They can only be decoded safely where we know a barcode is, which is Stage 2 (geometry). No production job in the sample uses them.

## Approaches considered (how to determine the type)

| | Approach | Trade-off | |
|---|---|---|---|
| **A** | Automatic: per lane, try every readable type on the first rows; a type counts when its decoded value equals the CSV value | no operator input; matching the CSV is strong proof | **picked** |
| B | Operator declares the type per customer/format and it is stored | fast and explicit, but needs a new screen; a wrong setting means false blocks | |
| C | A, plus remember the result per customer/format and warn when a job differs | most work; adds little on top of the CSV match | later, if wanted |

The first idea, tiered A (common types first), was dropped by D4.

## Design

### 1. CSV layout recognition (`VerificationCsv`)

Columns are grouped per lane by their `_k` suffix. Names compare case-insensitively.

| Role | Column (lane k) | Notes |
|---|---|---|
| Value | `Kolom_k`, else the first `kolom<digits>_k` (e.g. `kolom1_k`) | the label's identity, as now |
| Background | `pdf_k` | `stans.pdf` = covered row (no label), as now via `CoveringBackgrounds` |
| Description | `omschrijving_k` | roll texts, as now |
| Barcode value | `url_k` when present, else Value | Kerstman: the QR holds the URL, the human-readable code is `Kolom_k` |
| Other | every other column of lane k (`hoofdtekst_k`, `datum_k`, `kleur_k`, `beeld_k`, `versie_k`, `maand_k`, …) | used only for diagnostics ("the barcode shows `datum_2`") and the CSV-ownership check |

- Column order no longer matters, and extra columns are allowed.
- Checked on the real CSVs: in all four NumGen-family layouts `pdf_k` holds only `leeg.pdf` and `stans.pdf`, the first row is a `stans.pdf` lead-in, and `omschrijving_k` holds `Rol N | first - last | …` roll texts. So `RollStructure` and `RollTextCheck` work unchanged.
- **Not recognised** means some lane lacks a Value or Background column, or lanes don't number 1..n without gaps. The result is **NotChecked**, headline `Not checked: CSV layout not recognised`, plus an explanation that lists the columns found and the missing role. For the df_naar_csv layout (`pdf`, `omschrijving`, `Artnr`, `sluitbarcode`, optional `etiketnummer`) the explanation says so explicitly: "df_naar_csv CSV: not supported by the check yet".
- A CSV that cannot be **read at all** (file missing, I/O error) **stays Blocked** (fail closed), as now. Only "read fine, layout unknown" becomes Not checked.

### 2. Barcode determination per lane (new step before the check)

Readable set (14 types): QR, DataMatrix, Code 128, Codabar, EAN-13, EAN-8, UPC-A, UPC-E, Code 39, Code 93, ITF, GS1 DataBar (RSS-14), GS1 DataBar Expanded, PDF417.

1. **Determination rows:** the first rows of the selection in which the lane has a label (not covered), up to 10.
2. On those rows, decode the full page at 200 dpi **once per type** (one reader per type, `DecodeMultiple`). This stops one type's reader from claiming another type's real barcode, the kind of claiming documented in `CsvVerifier.IsMisread`.
3. A type is **determined for lane k** when its decoded value equals lane k's Barcode value on **at least 3** determination rows. When the lane has fewer than 3 such rows, every one of them must match. Values are compared after `Clean`, and also with GS1 AI parentheses removed.
4. The check then decodes the selected rows with only the union of the determined types. The pass 2 retry per lane band works as now, limited to that lane's types.
5. A lane with **no determined type** gets no barcode check. "No barcode found" no longer blocks on its own; the lane falls through to the text check (3).
6. `FindJobFormats` (formats whose value equals a CSV value) is replaced by this step. The misread logic (`IsMisread`, `FindSystematicOtherSymbology`) stays, applied to types that weren't determined.

Cost: at most about 0.75 s per determination page (14 readers), on at most 10 pages per job.

### 3. Printed value

A lane's printed value counts as found when the lane's words contain:
- the Value, whole (as now), **or**
- **all its parts.** The Value is split on ` - `, `|` and whitespace, and every part must appear in the lane's words on that row.

A06616 is the case for parts: `Kolom_1 = "P065 - 18.03.27"` is printed as the separate words `P065` and `18.03.27`. Matching parts keeps `Kolom` as the anchor, so no other column is learned (see Anti-goals). The existing "text-wrong" rule (another lane's value found instead) applies to whole values and to parts.

### 4. CSV-ownership check (first row)

The existing check "the first selected row must have at least one CSV value on its page" uses **any** non-empty cell of that row as evidence: Value, its parts, or Other columns, but not `*.pdf` file names. It still blocks when nothing is found: "CSV does not belong to this PDF". This keeps the GROEN/BLAUW mix-up blocked and stops A06616 from failing on its combined `Kolom` value.

### 5. Outcome per lane and per job

| Lane situation | Lane result |
|---|---|
| Barcode type determined, values match | verified (barcode) |
| No barcode type, printed value found on the checked rows | verified (text only): A20975 |
| Barcode or printed value of **another lane / column**, or a wrong value | **Blocked**, as now |
| Neither a barcode type nor a printed value could be matched on the determination rows | **Not checked**, reason: "no barcode or printed value of this lane matches the CSV on the first rows: barcode type not supported, or the value is not printed as text" |

Job outcome:
- Any blocking reason → **Blocked**, as now.
- All lanes verified → **Passed** or **PassedWithWarnings**, as now.
- Some lanes verified, some Not checked → **PassedWithWarnings**, with the Not-checked lanes listed by name and reason.
- No lane verified → **NotChecked** with the reason.

The ownership check (4) runs first, so a wrong CSV is Blocked before any lane can come out "Not checked".

### 6. Report and UI

- `LaneFinding` gains: `Symbologies` (determined types, possibly empty), `VerifiedBy` (`Barcode`, `Text`, `Both` or `NotChecked`), and `NotCheckedReason`.
- `VerificationReport` gains `NotCheckedReason` for job-level Not checked (layout, or no lane verifiable).
- VerificationPanel: show the type and VerifiedBy per lane, and the Not-checked reason next to the headline.
- The daily report keeps counting NotChecked and adds the breakdown: "verification off / no CSV / layout not recognised / nothing verifiable".

### 7. df_naar_csv: what Stage 1 must already respect, and the coming mode

df_naar_csv will change in production. The branch `codex/df-csv-main-integration-test` in Django-l02-app03 (19 commits, 26 Oct – 1 Dec 2026, not merged) is the target format. The verifier is designed for that format, not for the CSVs on `main` today.

**The branch's CSV, per lane k** (`planned_processing.export_selected`, `business_logic.rol_beeld_is_pdf_uit_excel`; pinned by `test_label_numbering.py:163`):

- Columns: `pdf_k, omschrijving_k, Artnr_k, sluitbarcode_k`, plus `etiketnummer_k` when label numbering is on.
- One sale roll, top to bottom:

| Rows | `pdf_k` | `etiketnummer_k` | Printed |
|---|---|---|---|
| 1 | `sluitetiket_rol_N.pdf` | empty | closing label (generated PDF) |
| ordered labels | the artwork (`beeld`, e.g. `art0.pdf`) | consecutive numbers | artwork + label number (the VDP template links `etiketnummer_k` to the number text) |
| extra labels | the artwork | **empty** | artwork, no number |
| wrapper × w | `stans.pdf` | empty | nothing |
| 1 | `sluitetiket_rol_N.pdf` (the same N) | empty | closing label |
| 1 | `leeg.pdf` | empty | blank |

- Between rolls there may be a waste strip (`stans.pdf`, `omschrijving_k = AFVALSTROOK`, first and last row `afvalstrook_begin/einde/enkel.pdf`). Lead-in and run-out rows are calibration rows with an empty `etiketnummer`.
- `sluitbarcode_k` is the same on every row of a roll. It is only **printed** on the closing label, and only by the Engelvaart template (EAN-8). The standard template prints "Rol N", the description, "Netto besteld: N etiketten", the label range and the **order number**, plus a QR code that contains the order number.

**What Stage 1 must do with it:** recognise the layout (columns `pdf, omschrijving, Artnr, sluitbarcode[, etiketnummer]`) and return **NotChecked**, "df_naar_csv CSV: not supported by the check yet". The `Rolls` row selection must not run on it, because `stans.pdf` here is the wrapper, not a roll boundary.

**The coming df_naar_csv mode (proposal; its own design and plan once Stage 1 is in):**

1. Recognise row kinds per lane from `pdf_k`: closing (`sluitetiket_rol_*.pdf`), label (any other `*.pdf` except `stans.pdf`, `leeg.pdf` and `afvalstrook_*.pdf`), wrapper (`stans.pdf` inside a roll), blank (`leeg.pdf`), strip (`AFVALSTROOK`).
2. Take roll boundaries from the **pair of closing labels with the same N**, not from `stans.pdf` blocks.
3. Selected rows: both closing labels of every roll, plus the first and last 5 numbered labels of every roll.
4. Checks:
   - **Label number:** on numbered rows, the printed number equals `etiketnummer_k`, and another lane's number is text-wrong. This is the same rule as the Value check today, and catches the most likely template error: `etiketnummer_2` linked in lane 1.
   - **Closing label:** "Rol N" and the printed label range equal the first and last `etiketnummer` of that roll's ordered labels, and "Netto besteld" equals the number of ordered labels. This is the df_naar_csv counterpart of `RollTextCheck`, checked on the PDF.
   - **Closing-label barcodes:** EAN-8 equals `sluitbarcode_k` (Engelvaart template). The QR equals the order number, an **expected fixed value** taken from the job (the CSV's Cerm folder `A21720_677970`), so it is neither a misread nor an "unconfirmed fixed barcode".
   - Extra labels, wrapper, blank and strips carry no data; at most the check confirms that no number is printed on extra labels.
5. Without numbering (`etiketnummer` absent), only the closing labels can be checked. The ordered labels show nothing but artwork, so per-label checks are Not checked, with that explanation.

Open questions for this mode (to Mike, later):
- Does `sluitbarcode = 00000000` mean "no barcode on this roll"?
- Which closing-label templates are used in production besides standard and Engelvaart?
- Does any template print the label number on extra labels?

## Acceptance

1. **Unit tests** for: layout recognition (each of the 5 real headers, including df_naar_csv → NotChecked); type determination (3-match rule, per-type readers, the fewer-than-3 rule); text by parts; the ownership check with Other columns; lane and job outcomes.
2. **Real jobs**: the 17 jobs from 2026-12-04, plus negative controls:

| Job | Expected |
|---|---|
| A20435 BLAUW/GROEN VDP1/VDP2 | Passed |
| A20435 BLAUW VDP1 with the GROEN CSV | **Blocked** (CSV does not belong) |
| COMBI VDP_1/VDP_2, A23758 | PassedWithWarnings (unchanged) |
| Quirlsberg | Passed, lane 1 = Code 39 |
| A20975 | Passed, lane 1 verified by text |
| A06616 | Passed or PassedWithWarnings, verified by text (parts) |
| Maandstickers | Passed or PassedWithWarnings |
| Kerstman (A23129) | Passed, QR = `url_k` |
| tuana thee ×3, Tuana Kruiden, Seed labels | **NotChecked**: df_naar_csv layout |
| Negative: Quirlsberg with `Kolom` values shifted one row | **Blocked** |
| Negative: A20975 with lanes swapped or a wrong digit | **Blocked** |

Any job whose real result differs from this table is investigated before release. The expectation is only changed together with Mike.
3. The existing 303 backend and 59 frontend tests stay green.

## Constraints

- .NET 8; ZXing.Net 0.16.11 via `ZXing.Net.Bindings.SkiaSharp` 0.16.25. No new packages in Stage 1.
- Fail closed stays for file and I/O errors and for every comparison that found a difference.
- Customer PDFs and CSVs stay local; real-job fixtures are not committed. The acceptance run reads them from a folder (`SHEETBUILDER_REAL_JOBS`, as the existing acceptance tests do).

## Left to the builder

- The exact number of determination rows (up to 10), and how lane centres are found for lanes without barcodes. Today centres come from barcode positions; for text-only lanes, the positions of the matched words are an obvious choice.
- UI wording and layout of the new lane fields.
- How the 17-job acceptance set is assembled as fixtures (PDF + CSV pairs from the live uploads folder and Cerm).
- Test structure and naming, following the existing `Tests/Verification/*` files.
