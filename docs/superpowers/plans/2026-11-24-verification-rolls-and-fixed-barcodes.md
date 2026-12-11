# Verification: Rolls Mode, Joined Printed Numbers, Fixed-Barcode Confirmation — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace Quick/Full with a Rolls check (roll beginnings/ends plus a roll-text check), make per-digit printed numbers checkable, and make a static non-CSV barcode block until an operator confirms it as fixed artwork (remembered per customer/format).

**Architecture:** Pure CSV logic first: `RollStructure` finds production rolls per lane, `RowSelector` picks their boundary rows (fallback first/last 10), `RollTextCheck` compares roll texts with the rolls. `CsvVerifier` folds roll results and fixed-barcode findings (with approvals passed in) into the existing report. `PdfPageInspector` joins glyphs across text-shows. A new `FixedBarcodeConfirmation` table plus a transactional confirm operation on `JobVerificationStore` releases jobs; `VerificationController` exposes it; the React panel gets the "This is fixed artwork" form.

**Tech Stack:** .NET 8, ASP.NET Core, EF Core SQLite, iText 8, PDFtoImage 5.4.0, ZXing.Net 0.16.25, xUnit; React + TypeScript + Vitest.

**Spec:** `docs/superpowers/specs/2026-11-23-csv-barcode-verification-design.md`, section "Addendum 2026-11-24" (it supersedes the original sections it names). Previous plan: `docs/superpowers/plans/2026-11-23-csv-barcode-verification.md`.

## Global Constraints

- Production app on the shared Mac; branch `feature/csv-verification`. Do not push or merge.
- Modes: `Off`, `Rolls`; default `Rolls`. Legacy `Quick`/`Full` stay as enum members only so old JSON, DB rows, config and form posts parse; every input path maps them to `Rolls` via `VerificationModes.Normalize`. Old stored modes display unchanged.
- Config: `Verification:RollBoundaryRows` = 5, `Verification:FallbackRows` = 10 (replaces `QuickRows`), `Verification:MaxDegreeOfParallelism` = 4 (kept), `Verification:CoveringBackgrounds` = `["stans.pdf"]`.
- Covered = `pdf_k` in `CoveringBackgrounds`; a production roll = maximal run of uncovered rows in one lane.
- Roll-text range regex (the anchor): `(?:^|\|)\s*(?<from>[A-Za-z0-9]+)\s*[-–]\s*(?<to>[A-Za-z0-9]+)\s*(?:\||$)`.
- Exact messages:
  - `lane {k} roll {n}: roll text says {A} - {B}, CSV roll runs {first} - {last}` (Blocked)
  - `lane {k} row {r}: roll text says {A} - {B}, no roll in lane {k} runs {A} - {B}` (Blocked)
  - `lane {k} roll {n} (rows {a}–{b}): no roll text` (warning)
  - `lane {k} roll {n} (rows {a}–{b}): roll text "{text}" has no number range` (warning)
  - `extra barcode found in {lanes}: {SYMBOLOGY} '{value}', same on every label — is this fixed artwork?` (Blocked; when seen on fewer than all checked rows: `same on {n} of {m} checked labels`); `{lanes}` = `lane 2` | `lanes 1–3` (contiguous, en dash) | `lanes 1, 3`
  - `fixed barcode {SYMBOLOGY} '{value}' confirmed by {name} on {yyyy-MM-dd}` (note)
- Confirmation: name ≥ 2 trimmed characters, reason ≥ 10 (`JobVerificationStore.MinOverrideReasonLength`). Scope = first two path segments of the CSV relative to `CermRoot` when the relative path has ≥ 3 segments, compared case-insensitively; otherwise `job:{jobId}`.
- Safety: blocked download 423, unreadable store 503, nothing fails open; confirmations unreadable during verification → verify with none.
- New table via `CREATE TABLE IF NOT EXISTS` in `DatabaseInitializer`; `JobVerification` gets no new columns.
- Backend: `cd ConsoleApp1_vdp_sheetbuilder && dotnet test`. Frontend: `cd sheetbuilder-frontend && npm run test:run && npm run lint && npm run build`.
- Conventional Commits, subject ≤ 72 chars, body ends with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

1. **Lanes that do not change together** (A06234: lanes 3–7 end in an all-stans filler roll with the unparsable text "Rol 73 | LEGE ROL (opvulrol) | 2500 etiketten"): runs are per lane, the filler raises neither a warning nor a block. → Task 2 test `FillerRollWithoutRange_AtLaneEnd_NoWarning`.
2. **Lead-in and run-out strips** (5–35 sample rows before roll 1 and after the last roll, preceded by a text-less row 1 or the trailer block): they must not raise "no roll text" or a range mismatch, or every real job ends with warnings. → Task 2 tests `LeadInStrip_WithoutText_NoWarning`, `RunOutStrip_AfterTrailer_NotChecked`.
3. **Only one of the two duplicated introduction texts altered**: R1 sees the correct last copy; R3 must still block. → Task 2 test `AlteredFirstCopyOfIntroduction_Blocks`.
4. **Old mode values** from the browser (`verificationMode=Quick` form field), config (`DefaultMode: Full`) and old DB rows (`Mode = "Quick"`, `ReportJson` with `"mode":"Quick"`): no 400, no startup crash, old rows still download/override and display "Quick". → Task 1 `Normalize_MapsLegacyToRolls`, Task 6 `ProcessWithProgress_LegacyQuickMode_RunsRolls`, `OldQuickRow_OverrideAndDownloadStillWork`, Task 7 `renders legacy Quick mode as stored`.
5. **Scope spelled differently** (`Weber/40x25` vs `weber/40X25`, CSV picked shallower than customer/format): same scope matches; shallow CSV is job-only. → Task 5 tests `ScopeFor_*`, `Approvals_MatchScopeCaseInsensitively`.

## File Structure

Backend under `ConsoleApp1_vdp_sheetbuilder/ConsoleApp1_vdp_sheetbuilder/`, tests under `ConsoleApp1_vdp_sheetbuilder/ConsoleApp1_vdp_sheetbuilder.Tests/Verification/`.

| File | Change |
|---|---|
| `Services/Verification/VerificationOptions.cs` | Modes, `VerificationModes.Normalize`, new options |
| `Services/Verification/RollStructure.cs` (new) | Runs per lane, strips, stans-block texts |
| `Services/Verification/RowSelector.cs` | Rolls selection + fallback |
| `Services/Verification/RollTextCheck.cs` (new) | Range parse, R1–R3 |
| `Services/Verification/CsvVerifier.cs`, `VerificationReport.cs` | Roll results, fixed barcodes, approvals |
| `Services/Verification/PdfPageInspector.cs` | Cross-show glyph joining |
| `Services/Verification/CermScope.cs` (new) | CSV → confirmation scope |
| `Data/Entities/FixedBarcodeConfirmationEntity.cs` (new), `Data/SheetBuilderDbContext.cs`, `Data/DatabaseInitializer.cs` | Table |
| `Services/Verification/JobVerificationStore.cs` | Approvals read, transactional confirm |
| `Services/PdfProcessingService.cs`, `Controllers/PdfController.cs`, `Controllers/VerificationController.cs`, `Program.cs` | Wiring, normalization, lock check, endpoint |
| `sheetbuilder-frontend/src/types/api.ts`, `src/services/api-client.ts`, `src/components/features/{ProcessingForm,VerificationPanel,ProcessingResults}.tsx` | UI |

---

### Task 1: Modes, roll structure and row selection

**Files:**
- Modify: `Services/Verification/VerificationOptions.cs`, `Services/Verification/RowSelector.cs`, `Program.cs` (normalize `DefaultMode` with `PostConfigure<VerificationOptions>`)
- Create: `Services/Verification/RollStructure.cs`
- Test: `RowSelectorTests.cs` (rewrite), `RollStructureTests.cs` (new); in `CsvVerifierTests.cs` and `VerificationPipelineTests.cs` replace `VerificationMode.Quick`/`Full` with `Rolls` (rename `Full_ChecksEveryRowAndReportsProgress` → `Rolls_ReportsProgress`). Existing `CsvVerifierTests` keep their "20/20" counts by changing the `RealLike` helper to 40 rows with rows 1 and 21 fully covered: Rolls then selects exactly 20 rows (2–6, 16–20, 22–26, 36–40); later tasks' tests use this helper too

**Interfaces:**
- Produces:
  - `enum VerificationMode { Off, Rolls, Quick, Full }` (Quick/Full: legacy, doc comment "read as Rolls")
  - `static class VerificationModes { static VerificationMode Normalize(VerificationMode m); }` (Quick/Full → Rolls)
  - `VerificationOptions`: `DefaultMode = Rolls`, `RollBoundaryRows = 5`, `FallbackRows = 10`; `QuickRows` removed
  - `record ProductionRoll(int Lane, int Number, int FirstRow, int LastRow, bool IsStrip)` (`Number` = 1-based among non-strip runs of the lane, 0 for strips)
  - `record StansBlock(int Lane, int FirstRow, int LastRow, IReadOnlyList<(int Row, string Text)> Texts)` (non-empty `omschrijving_k`, trimmed)
  - `sealed class RollStructure { bool HasRolls; IReadOnlyList<ProductionRoll> Rolls(int lane); IReadOnlyList<StansBlock> Blocks(int lane); StansBlock? BlockBefore(ProductionRoll roll); static RollStructure Analyse(VerificationCsv csv, IReadOnlyCollection<string> covering); }`
  - `enum RowSelectionKind { RollBoundaries, FirstAndLast }`
  - `record RowSelection(IReadOnlyList<int> Rows, RowSelectionKind Kind)`
  - `static RowSelection RowSelector.Select(VerificationCsv csv, VerificationMode mode, VerificationOptions options)` (rows ascending; Off → empty, Kind `FirstAndLast`)

- [ ] **Step 1: Write the failing tests**

```csharp
// RollStructureTests — CSV builder: lanes given as strings of 'S' (stans) / 'L' (leeg) per row
[Fact] public void Analyse_FindsRunsPerLane()                 // lane1 "SLLLSSLLLL", lane2 "SLLLSSSSSS" → lane1 runs (2–4),(7–10); lane2 (2–4)
[Fact] public void Analyse_MarksLeadInAndRunOutStrips()        // lane "S"+5L+"S"*3+100L+"S"*3+100L+"S"*2+6L → runs 1 and 4 IsStrip, Numbers 0,1,2,0
[Fact] public void Analyse_SingleRun_IsNotAStrip()              // "S"+3L → one run, IsStrip false, Number 1
[Fact] public void Analyse_CollectsBlockTextsAndBlockBefore()   // texts on rows 6,7 of block 5–8 → BlockBefore(roll at 9) has Texts [(6,..),(7,..)]
[Fact] public void Analyse_NoCoveredRow_HasRollsFalse()         // all pdf_k "leeg.pdf" or empty → HasRolls false

// RowSelectorTests
[Fact] public void Rolls_TakesFiveAtEachEndOfEveryRollPerLane() // lane "S"+20L+"SS"+20L → [2..6,17..21,24..28,39..43], Kind RollBoundaries
[Fact] public void Rolls_UnionsLanesThatChangeAtDifferentRows() // lane2 boundary at row 30 while lane1 at 23 → both sets present, no duplicates, ascending
[Fact] public void Rolls_ShortRoll_NoDuplicates()                // run of 7 rows → its 7 rows once
[Fact] public void Rolls_AddsFirstAndLastFiveLabelRowsOfJob()   // job label rows 2..60 → contains 2..6 and 56..60
[Fact] public void Rolls_NoRollStructure_FallsBackToFirstAndLastTen() // 50 uncovered rows → [1..10, 41..50], Kind FirstAndLast
[Fact] public void Rolls_FullyCoveredRowsSplitRolls()           // old Quick data: rows 1 and 12 all stans, rest uncovered, 40 rows → Kind RollBoundaries, rows [2..6, 7..11, 13..17, 36..40]
[Fact] public void Fallback_EmptyBackgrounds_FirstAndLastTen()    // pdf_k empty on all 15 rows → Kind FirstAndLast, rows 1..15 once
[Fact] public void Off_TakesNothing()
[Fact] public void Normalize_MapsLegacyToRolls()                  // Quick→Rolls, Full→Rolls, Off→Off, Rolls→Rolls
```

- [ ] **Step 2: Run to verify they fail** — `dotnet test --filter "FullyQualifiedName~RowSelector|FullyQualifiedName~RollStructure"`: compile errors.
- [ ] **Step 3: Implement** `RollStructure.Analyse` (one pass per lane; strip = first or last run of a lane with ≥ 2 runs and length < half the lane's longest run), `RowSelector.Select`, `VerificationModes.Normalize`, the option changes and `PostConfigure` normalization. Keep `CsvVerifier` compiling by calling the new `Select` and using `.Rows`.
- [ ] **Step 4: Run** `dotnet test --filter "FullyQualifiedName~Verification"` — all pass.
- [ ] **Step 5: Commit** — `feat(verify): Rolls mode selects roll boundary rows per lane`

### Task 2: Roll-text check in the verifier

**Files:**
- Create: `Services/Verification/RollTextCheck.cs`
- Modify: `Services/Verification/VerificationReport.cs`, `Services/Verification/CsvVerifier.cs`
- Test: `RollTextCheckTests.cs` (new), `CsvVerifierTests.cs`

**Interfaces:**
- Consumes: Task 1 `RollStructure`, `RowSelection`.
- Produces:
  - `static (string From, string To)? RollTextCheck.ParseRange(string text)`
  - `record RollTextResult(IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings)`
  - `static RollTextResult RollTextCheck.Check(VerificationCsv csv, RollStructure rolls)`
  - `VerificationReport` init properties: `RowSelectionKind Selection`, `IReadOnlyList<string> RollProblems`, `IReadOnlyList<string> RollWarnings` (default empty)

- [ ] **Step 1: Write the failing tests**

```csharp
[Theory]
[InlineData("Rol 001 | 51600369 - 51601352 | 984 etiketten", "51600369", "51601352")]
[InlineData("Rulle 01 | 11880001 - 11882500 | 2500 etiketter", "11880001", "11882500")]
[InlineData("Rol 01 | D2640001 - D2656000 | 16000 etiketten", "D2640001", "D2656000")]
[InlineData("Rol 01 | 2761991211 – 2761993710", "2761991211", "2761993710")]   // en dash, no trailing segment
public void ParseRange_FindsAnchoredRange(string text, string from, string to)
[Theory, InlineData("Rol 73 | LEGE ROL (opvulrol) | 2500 etiketten"), InlineData("Rol 01"), InlineData("")]
public void ParseRange_Unparsable_ReturnsNull(string text)

// Check — one-lane CSV in the real pattern: row 1 S (no text); lead-in 5L (1001–1005); header block 6 S with texts
// ["Rol 01 | 1001 - 1020 | 20 etiketten", "Rol 02 | 1021 - 1040 | 20 etiketten", intro1, intro1];
// roll 1 20L (1001–1020); block 4 S [intro2, intro2] ("Rol 02 | 1021 - 1040 | 20 etiketten");
// roll 2 20L (1021–1040); trailer 4 S [roll-1 text, roll-2 text]; run-out 6L (1035–1040).
// Rows: lead-in 2–6, header 7–12 (texts on 8, 9, 11, 12), roll 1 13–32, block 33–36 (texts on 34, 35),
// roll 2 37–56, trailer 57–60 (texts on 59, 60), run-out 61–66.
[Fact] public void RealPattern_AllConsistent_NoProblemsNoWarnings()
[Fact] public void IntroductionShifted_BlocksWithRollMessage()
// intro2 both copies "Rol 02 | 1022 - 1041 | 20 etiketten" →
// Problems == ["lane 1 roll 2: roll text says 1022 - 1041, CSV roll runs 1021 - 1040"]
[Fact] public void AlteredFirstCopyOfIntroduction_Blocks()         // only row 34 (first copy of intro2) altered to "Rol 02 | 1022 - 1041 | 20 etiketten" → Problems == ["lane 1 row 34: roll text says 1022 - 1041, no roll in lane 1 runs 1022 - 1041"]
[Fact] public void HeaderTextNamingLastRoll_IsAccepted()           // header "last" text = roll 2 range → no problem
[Fact] public void RollWithoutText_Warns()                         // block before roll 2 has no text → Warnings == ["lane 1 roll 2 (rows 37–56): no roll text"]
[Fact] public void IntroductionWithoutRange_Warns()                // → "lane 1 roll 2 (rows 37–56): roll text \"Rol 02 | ? | 20 etiketten\" has no number range"
[Fact] public void LeadInStrip_WithoutText_NoWarning()
[Fact] public void RunOutStrip_AfterTrailer_NotChecked()           // trailer's last text = last roll; run-out = its last 6 values → no problem
[Fact] public void FillerRollWithoutRange_AtLaneEnd_NoWarning()     // lane 2 ends in stans block with "Rol 73 | LEGE ROL (opvulrol) | 20 etiketten" ×2 → nothing
[Fact] public void NoRollStructure_NothingChecked()

// CsvVerifierTests
[Fact] public void RollTextProblem_BlocksAndIsInHeadline()       // Outcome Blocked; RollProblems.Count == 1; Headline starts "Blocked: lane 1 roll 2: roll text says"
[Fact] public void RollTextWarning_PassesWithWarning()             // Outcome PassedWithWarnings; Headline contains "1 roll text warning"
[Fact] public void Report_NamesRowSelection()                       // stans CSV → Selection RollBoundaries; plain CSV → FirstAndLast
```

- [ ] **Step 2: Run to verify they fail.**
- [ ] **Step 3: Implement** `ParseRange` (regex from Global Constraints, first match), `Check` with rules R1 (last text of the block before each non-strip run), R2 (warnings), R3 (every other parseable text in the lane must equal some run's first/last `Kolom_k`; skip the texts R1 evaluated). In `CsvVerifier.Run`, after the row-count check: run `RollTextCheck.Check` when `Selection == RollBoundaries`; problems are blocking reasons (joined into the Blocked headline before lane summaries, first 3 then `and {n} more`), warnings add `{n} roll text warning(s)` to the warning list. Set `Selection`, `RollProblems`, `RollWarnings` on every report.
- [ ] **Step 4: Run** `dotnet test --filter "FullyQualifiedName~Verification"` — pass.
- [ ] **Step 5: Commit** — `feat(verify): check roll texts against the rolls they introduce`

### Task 3: Join printed numbers drawn one digit per text-show

**Files:**
- Modify: `Services/Verification/PdfPageInspector.cs` (`WordListener`)
- Test: `PdfPageInspectorTests.cs` (fixtures built with iText: one `BeginText/ShowText/EndText` per digit, Helvetica)

**Interfaces:**
- Produces: no signature change; `PageReading.Text` now contains joined words.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Read_DigitsShownOneByOne_AreJoinedIntoOneWord()
// "11880001" at 10 pt, each digit its own text-show at its natural advance from x=200 →
// Assert.Single(r.Text, t => t.Text == "11880001"); centre within 2 pt of the same string drawn in one show
[Fact] public void Read_DigitsOneByOne_WithSmallKerningGap_Joined()     // extra 1.5 pt between digits (0.15 × size) → one word
[Fact] public void Read_NumbersInNeighbouringLanes_NotJoined()          // "1188" ends at x≈225, "2250" starts at x=260 (gap 3.5 × size) → two words
[Fact] public void Read_DifferentBaselines_NotJoined()                  // second digit 4 pt higher → two words
[Fact] public void Read_RotatedDigitsOneByOne_Joined()                  // same as first test with text matrix rotated 90° → one word "11880001"
[Fact] public void Verify_PerDigitNumbers_Pass()                         // 3 lanes, Code 128 + per-digit numbers, 12 rows → Outcome Passed (not PassedWithWarnings)
```

- [ ] **Step 2: Run to verify they fail** (first, second, fifth and sixth fail today).
- [ ] **Step 3: Implement**: the listener collects glyphs for the whole page (text, base-line start/end in user space, height = base-line-to-ascent distance, rendered `xa`/`xb` as today) and builds words in content order after `ProcessPageContent`. Within one text-show, behaviour is unchanged (split only on whitespace). Across text-shows, glyph g joins the current word when: base-line directions agree (dot product of unit vectors ≥ 0.9998), perpendicular distance of g's base-line start from the previous glyph's base line ≤ 0.2 h, and the gap along the direction from the previous glyph's base-line end to g's start is within [−0.2 h, 0.3 h] (h = previous glyph's height; when h ≤ 0 use the font size). Word centre = (first `xa` + last `xb`) / 2 as today.
- [ ] **Step 4: Run** `dotnet test --filter "FullyQualifiedName~PdfPageInspector|FullyQualifiedName~CsvVerifier"` — pass.
- [ ] **Step 5: Commit** — `fix(verify): join printed numbers drawn one digit at a time`

### Task 4: Fixed barcodes block unless approved

**Files:**
- Modify: `Services/Verification/VerificationReport.cs`, `Services/Verification/CsvVerifier.cs`
- Test: `CsvVerifierTests.cs` (replace `StaticBarcode_IsIgnoredAndReported`, `StaticBarcode_MissingOnSomeRows_StillIgnored`, `Blocked_HeadlineAlsoNamesIgnoredStaticBarcode`)

**Interfaces:**
- Consumes: Task 2 report shape.
- Produces:
  - `record FixedBarcodeApproval(string Symbology, string Value, string ConfirmedBy, DateTime ConfirmedAt)`
  - `record FixedBarcodeFinding(string Symbology, string Value, IReadOnlyList<int> Lanes, int Rows, string? ConfirmedBy, DateTime? ConfirmedAt, string Message)` (Message = the "extra barcode found…" text when unconfirmed, the "confirmed by…" note when confirmed)
  - `VerificationReport` init properties: `IReadOnlyList<FixedBarcodeFinding> FixedBarcodes`, `IReadOnlyList<string> Notes`, `VerificationOutcome? OutcomeIfFixedConfirmed`, `string? HeadlineIfFixedConfirmed` (both non-null only when unconfirmed fixed barcodes are the only blocking reason). `StaticBarcodes` stays (values of all fixed barcodes) for old readers.
  - Both `CsvVerifier.Verify` overloads gain trailing `IReadOnlyCollection<FixedBarcodeApproval>? approvals = null`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void FixedBarcode_Unconfirmed_Blocks()
// 3 lanes, CODE_128 "ORD5001" in every lane on every checked row, everything else OK →
// Outcome Blocked; FixedBarcodes.Single().Message ==
// "extra barcode found in lanes 1–3: CODE_128 'ORD5001', same on every label — is this fixed artwork?";
// OutcomeIfFixedConfirmed == Passed; HeadlineIfFixedConfirmed starts "Passed:"
[Fact] public void FixedBarcode_OnSomeRows_SaysHowMany()          // on 15 of 20 rows, lane 2 → "...in lane 2: CODE_128 'ORD5001', same on 15 of 20 checked labels — is this fixed artwork?"
[Fact] public void FixedBarcode_Approved_PassesWithNote()
// approvals [("CODE_128","ORD5001","Mike",2026-11-24)] → Outcome Passed;
// Notes contains "fixed barcode CODE_128 'ORD5001' confirmed by Mike on 2026-11-24"
[Fact] public void FixedBarcode_ApprovalForOtherSymbology_StillBlocks() // approval QR_CODE/ORD5001 → Blocked
[Fact] public void FixedBarcode_PlusWrongLane_NoReleaseOutcome()  // also lane 2 swapped → Blocked; OutcomeIfFixedConfirmed null
[Fact] public void FixedBarcode_PlusNotReadWarning_ReleaseIsPassedWithWarnings()
[Fact] public void VariableNonCsvBarcode_StillWrong()              // value differs per row → counted wrong as today (unchanged)
[Fact] public void SporadicMisread_StillIgnored()                   // existing MisreadInSymbologyTheJobDoesNotUse_IsIgnoredAndCounted keeps passing
```

- [ ] **Step 2: Run to verify they fail.**
- [ ] **Step 3: Implement**: extend `Job.FindStaticBarcodes` to keep per value its majority format, the lanes (`LaneAt` of each occurrence, after `FindLaneCentres`) and the row count. In `Classify`, unconfirmed fixed barcodes are blocking reasons (headline `Blocked: {message}; …`); compute the outcome/headline without them for `OutcomeIfFixedConfirmed`/`HeadlineIfFixedConfirmed`; approved ones go to `Notes`. Approval match = `Symbology` ordinal + `Value` ordinal. Drop the old "(ignored static barcode …)" headline suffix.
- [ ] **Step 4: Run** `dotnet test --filter "FullyQualifiedName~CsvVerifier"` — pass.
- [ ] **Step 5: Commit** — `feat(verify): block unconfirmed fixed barcodes`

### Task 5: Confirmation table, scope and transactional confirm

**Files:**
- Create: `Data/Entities/FixedBarcodeConfirmationEntity.cs`, `Services/Verification/CermScope.cs`
- Modify: `Data/SheetBuilderDbContext.cs` (DbSet `FixedBarcodeConfirmation`, unique index, `Scope` with `UseCollation("NOCASE")`), `Data/DatabaseInitializer.cs`, `Services/Verification/JobVerificationStore.cs`
- Test: `JobVerificationStoreTests.cs`, `CermScopeTests.cs` (new); update fakes implementing `IJobVerificationStore` (`VerificationEndpointTests.UnreadableStore`)

**Interfaces:**
- Consumes: Task 4 `FixedBarcodeApproval`, `VerificationReport` fields.
- Produces:
  - Entity/table `FixedBarcodeConfirmation`: `Id`, `Scope` (TEXT NOT NULL COLLATE NOCASE), `Symbology`, `Value`, `ConfirmedBy`, `Reason`, `JobId`, `CsvPath` (null), `ConfirmedAt`; `CREATE UNIQUE INDEX IF NOT EXISTS "IX_FixedBarcodeConfirmation_Scope_Symbology_Value"`
  - `static string CermScope.For(string cermRoot, string? csvPath, string jobId)`
  - `IJobVerificationStore` gains `Task<IReadOnlyList<FixedBarcodeApproval>> GetApprovalsAsync(string scope)` and `Task<ConfirmFixedResult> ConfirmFixedBarcodesAsync(string jobId, string scope, string name, string reason)`
  - `enum ConfirmFixedStatus { Released, ConfirmedStillBlocked, NotFound, NotBlocked, AlreadyOverridden, NothingToConfirm, Invalid }`; `record ConfirmFixedResult(ConfirmFixedStatus Status, VerificationReport? Report)`; `JobVerificationStore.MinConfirmNameLength = 2`

- [ ] **Step 1: Write the failing tests**

```csharp
[Theory]
[InlineData("/cerm", "/cerm/Weber/40x25/916202_612503/csv/x.csv", "job-1", "Weber/40x25")]
[InlineData("/cerm", "/cerm/Weber/x.csv", "job-1", "job:job-1")]        // too shallow
[InlineData("/cerm", "/elsewhere/a/b/c.csv", "job-1", "job:job-1")]       // outside root
[InlineData("/cerm", null, "job-1", "job:job-1")]
public void ScopeFor_(string root, string? csv, string jobId, string expected)

[Fact] async Task Initializer_AddsConfirmationTableToExistingDatabase() // DB with JobHistory + JobVerification only → table and unique index exist after InitializeAsync; second run does not throw
[Fact] async Task Confirm_OnlyFixedBlocking_ReleasesAtomically()
// saved Blocked report with one unconfirmed fixed barcode and OutcomeIfFixedConfirmed Passed →
// Status Released; stored Outcome "Passed"; ReportJson headline == HeadlineIfFixedConfirmed + note;
// one FixedBarcodeConfirmation row (Scope, CODE_128, ORD5001, ConfirmedBy "Mike")
[Fact] async Task Confirm_WithOtherBlockingReasons_StoresButStaysBlocked() // Status ConfirmedStillBlocked; Outcome "Blocked"; row stored; report finding shows ConfirmedBy
[Fact] async Task Confirm_ShortNameOrReason_Invalid_NothingStored()       // name "M" or reason 9 chars → Invalid, 0 rows
[Fact] async Task Confirm_NotBlocked_Overridden_Missing_NothingToConfirm()   // → NotBlocked / AlreadyOverridden / NotFound / NothingToConfirm, 0 rows
[Fact] async Task Confirm_Concurrent_ExactlyOneReleases()                    // two parallel confirms → one Released, other NotBlocked; one row per barcode
[Fact] async Task Confirm_ExistingApprovalInScope_KeepsOriginal()            // pre-existing row (ConfirmedBy "Anna") → still "Anna" after second confirm
[Fact] async Task Approvals_MatchScopeCaseInsensitively()                    // stored "Weber/40x25", GetApprovalsAsync("weber/40X25") → 1
```

- [ ] **Step 2: Run to verify they fail.**
- [ ] **Step 3: Implement**: DDL constant + index after the JobVerification DDL; `CermScope.For` via `Path.GetRelativePath` on full paths (reject `..`-prefixed and rooted results); `ConfirmFixedBarcodesAsync` in one `BeginTransactionAsync`: read the record, validate, `INSERT OR IGNORE` one row per unconfirmed finding, rewrite the report (findings get ConfirmedBy/At, notes added; if `OutcomeIfFixedConfirmed` is set, Outcome/Headline replaced by it), then a conditional `ExecuteUpdateAsync` on `JobId`, `Outcome == "Blocked"`, `OverrideAt == null` and `ReportJson == <the JSON read>`; 0 rows changed → roll back and return `NotBlocked`.
- [ ] **Step 4: Run** `dotnet test --filter "FullyQualifiedName~JobVerificationStore|FullyQualifiedName~CermScope"` — pass.
- [ ] **Step 5: Commit** — `feat(api): store fixed-barcode confirmations per customer/format`

### Task 6: Pipeline, lock check and confirm endpoint

**Files:**
- Modify: `Services/PdfProcessingService.cs` (`Verify` loads approvals for `CermScope.For(...)`, passes them to `CsvVerifier.Verify`; on exception logs and passes none), `Controllers/PdfController.cs` (`ResolveVerification` normalizes mode; `IsStillLockedAsync` → `stored is null || IsLocked(stored)`), `Controllers/VerificationController.cs`
- Test: `VerificationPipelineTests.cs`, `VerificationEndpointTests.cs`

**Interfaces:**
- Consumes: Tasks 1, 4, 5.
- Produces (used by Task 7): `POST /api/verification/{jobId}/confirm-fixed`, body `{ name, reason }` → 200 `{ success: true, released: bool, downloadLocked: bool, downloadUrl: string | null, verification: VerificationReport }`; 400 `{ message: "Name must be at least 2 characters" }` / `{ message: "Reason must be at least 10 characters" }`; 404 no record; 409 `{ message }` for NotBlocked ("This job is not blocked."), AlreadyOverridden ("This job has already been overridden."), NothingToConfirm ("This job has no unconfirmed fixed barcode."); 503 store error.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] async Task ProcessWithProgress_LegacyQuickMode_RunsRolls()        // form verificationMode=Quick → not 400; report.Mode == Rolls
[Fact] async Task DefaultModeFullInConfig_RunsRolls()                     // factory config Verification:DefaultMode=Full → report.Mode == Rolls
[Fact] async Task FixedBarcode_ApprovedInScope_JobPasses()                // seed approval for the CSV's scope → job Completed, report.Notes has "confirmed by"
[Fact] async Task ApprovalsUnreadable_FixedBarcodeBlocks()                 // store GetApprovalsAsync throws → VerificationFailed, download 423
[Fact] async Task ConfirmFixed_ReleasesJob_ThenDownload200()               // blocked by fixed only → 200 released:true; GET download 200; job status result downloadLocked false
[Fact] async Task ConfirmFixed_OtherReasonsRemain_Still423()                // released:false; download 423; override then still works
[Fact] async Task ConfirmFixed_ShortName_400_ShortReason_400()
[Fact] async Task ConfirmFixed_StoreUnavailable_503()
[Fact] async Task ConfirmFixed_SecondJobSameScope_PassesWithoutAsking()     // job A confirmed; job B same CSV folder → Completed, Passed
[Fact] async Task OldQuickRow_OverrideAndDownloadStillWork()                // seed JobVerification Mode "Quick", ReportJson with "mode":"Quick", Blocked → override 200, download 200
```

- [ ] **Step 2: Run to verify they fail.**
- [ ] **Step 3: Implement** the wiring and the endpoint (mirror `Override`: validate, call store, map status, catch → 503; log a warning with name and reason).
- [ ] **Step 4: Run** the whole backend suite — `cd ConsoleApp1_vdp_sheetbuilder && dotnet test` — green.
- [ ] **Step 5: Commit** — `feat(api): confirm fixed barcodes to release blocked jobs`

### Task 7: Frontend

**Files:**
- Modify: `src/types/api.ts`, `src/services/api-client.ts`, `src/components/features/ProcessingForm.tsx`, `src/components/features/VerificationPanel.tsx`, `src/components/features/ProcessingResults.tsx`
- Test: `src/test/verification.test.tsx`, `src/test/api-client.test.ts`

**Interfaces:**
- Consumes: Task 6 endpoint and report fields.
- Produces:
  - `type VerificationMode = 'Off' | 'Rolls'`; `type ReportMode = VerificationMode | 'Quick' | 'Full'`; `VerificationReport.mode: ReportMode`; optional `selection?: 'RollBoundaries' | 'FirstAndLast'`, `rollProblems?: string[]`, `rollWarnings?: string[]`, `fixedBarcodes?: FixedBarcodeFinding[]`, `notes?: string[]`
  - `interface FixedBarcodeFinding { symbology: string; value: string; lanes: number[]; rows: number; confirmedBy: string | null; confirmedAt: string | null; message: string }`
  - `apiClient.confirmFixedBarcodes(jobId: string, name: string, reason: string): Promise<ConfirmFixedResponse>` with `ConfirmFixedResponse { success: boolean; released: boolean; downloadLocked: boolean; downloadUrl: string | null; verification: VerificationReport }`
  - `export function FixedBarcodeConfirmForm({ jobId, onConfirmed }: { jobId?: string; onConfirmed: (r: ConfirmFixedResponse) => void })` in `VerificationPanel.tsx`

- [ ] **Step 1: Write the failing tests**
  - form: options are exactly "Off" and "Roll starts and ends"; default sends `verificationMode=Rolls`.
  - panel: mode line reads `Rolls check · 131 of 12034 CSV rows checked · 12034 PDF pages`; with `selection: 'FirstAndLast'` it adds `(no roll structure: first and last 10 rows)`; legacy `mode: 'Quick'` renders `Quick check · …` (renders legacy Quick mode as stored); roll problems listed in red, roll warnings in amber, notes in slate.
  - blocked report with an unconfirmed fixed barcode shows its message and a "This is fixed artwork" form with Name and Reason; submit disabled until name ≥ 2 and reason ≥ 10 trimmed characters; calls `confirmFixedBarcodes('job-1', 'Mike', 'Logo barcode on every label')`.
  - `released: true` → download enabled, panel shows the returned report (outcome Passed); `released: false` → still locked, override form still shown, finding shows "confirmed by Mike".
  - api-client posts `{ name, reason }` to `/api/verification/job-1/confirm-fixed`.
- [ ] **Step 2: Run** `npm run test:run` — fail.
- [ ] **Step 3: Implement** (existing `ui/` primitives; same styling as `OverrideForm`; `ProcessingResults` reuses its override unlock path when `released`).
- [ ] **Step 4: Run** `npm run test:run && npm run lint && npm run build` — pass.
- [ ] **Step 5: Commit** — `feat(frontend): Rolls mode, roll findings and fixed-barcode confirmation`

### Task 8: Real-job acceptance

**Files:**
- Modify: `RealJobAcceptanceTests.cs` (remove the Quick/Full theories and `SHEETBUILDER_REAL_JOBS_FULL`)

**Interfaces:**
- Consumes: everything above; `SHEETBUILDER_REAL_JOBS=/private/tmp/claude-501/-Users-miketenhoonte-PROJECTS-REA-og/22a4793a-1a54-4686-9a4f-ea7df44fd84d/scratchpad/realjobs` with `weber-916202-vdp1`, `weber-A17291-vdp1`, `weber-A06234`, `etiflex-S103096-vdp1` (`.pdf` + `.csv` each). All four CSVs have stans rows (checked 2026-11-24), so every acceptance run exercises the Rolls path; the fallback is covered only by unit tests.

- [ ] **Step 1: Write the tests** (verify with `MaxDegreeOfParallelism` 4, no approvals; write a timing line per job to test output)

```csharp
[RealJobTheory, MemberData(nameof(AllJobs))] public void Rolls_RealJob_Passes(string job)
// Outcome Passed or PassedWithWarnings; Selection RollBoundaries; all lanes Wrong == 0 and TextWrong == 0;
// RollProblems empty; RollWarnings empty; FixedBarcodes empty;
// RowsChecked == { "weber-916202-vdp1": 50, "weber-A17291-vdp1": 131, "weber-A06234": 130, "etiflex-S103096-vdp1": 100 }[job]
[RealJobTheory, InlineData("etiflex-S103096-vdp1")] public void Rolls_Etiflex_PassedWithoutWarnings(string job)          // Outcome == Passed; all lanes TextNotRead == 0
[RealJobTheory, MemberData(nameof(AllJobs))] public void Rolls_SwappedKolom1AndKolom2_IsBlockedWithLane1Summary(string job)
// copy CSV with Kolom_1/Kolom_2 swapped → Blocked; lane 1 summary matches ^lane 1: \d+/\d+ barcodes contain Kolom_2, expected Kolom_1$
[RealJobTheory, MemberData(nameof(AllJobs))] public void Rolls_AlteredRollText_IsBlockedWithRollMessage(string job)
// copy CSV; in lane 1, the last text of the stans block before roll 2, add 1 to the numeric tail of both range values
// (keep prefix and width: D2736001 → D2736002) → Blocked;
// RollProblems contains a match of ^lane 1 roll 2: roll text says \S+ - \S+, CSV roll runs \S+ - \S+$
```

- [ ] **Step 2: Run** `SHEETBUILDER_REAL_JOBS=… dotnet test --filter "FullyQualifiedName~RealJobAcceptance"` — all pass. If Etiflex is PassedWithWarnings, inspect the per-digit text order on one page (Task 3) before changing thresholds.
- [ ] **Step 3: Record** per job: rows checked, seconds, outcome, in the commit body (also the swapped and altered-roll-text results).
- [ ] **Step 4: Run** both full suites — green.
- [ ] **Step 5: Commit** — `test(verify): Rolls real-job acceptance on four jobs`
