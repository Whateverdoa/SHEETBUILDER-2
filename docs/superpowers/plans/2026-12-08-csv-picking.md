# CSV Picking (R0–R5) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Shadow picks the right CSV for an uploaded VDP PDF far more often (9 of 18 pilot jobs skipped today). It confirms a self-picked CSV by content, and when the content contradicts the pick it blocks with an operator message (D1).

**Architecture:** `CsvLocator` becomes a pipeline of pure name and folder steps: R0 parse, R1 folder, R2 ignore words, R3 score. It returns scored candidates plus `ChosenBy`. A new `CsvContentMatcher` (R4) samples 3 PDF pages against the candidate CSVs. `ShadowProcessor` combines the two, applies the safety rule and D1, and stores a `CsvChoice` in the report JSON. The results are shown in the Sheetbuilder panel, the daily report and the Django `/sbcontrole/` tab, which can re-check a job with an operator-chosen CSV.

**Tech Stack:** .NET 8 / ASP.NET Core, xUnit; React + TypeScript (Vitest) in `sheetbuilder-frontend`; Django 6 (`sbcontrole` app, worktree `~/PRODUCTION/DJANGO-sbcontrole-wt`).

**Spec:** `docs/superpowers/specs/2026-12-08-csv-picking-design.md`

Working directory for .NET commands: `ConsoleApp1_vdp_sheetbuilder/` (the folder holding `ConsoleApp1_vdp_sheetbuilder.sln`). Test command shape: `dotnet test ConsoleApp1_vdp_sheetbuilder.Tests --filter "FullyQualifiedName~<Class>"`. Paths below are relative to `ConsoleApp1_vdp_sheetbuilder/ConsoleApp1_vdp_sheetbuilder/` (app, `A/`) and `ConsoleApp1_vdp_sheetbuilder/ConsoleApp1_vdp_sheetbuilder.Tests/` (tests, `T/`).

## Global Constraints

- Every step may only **narrow** the candidate list. A step that would leave zero candidates is skipped, and the list stays as it was.
- Ignore words: setting `Verification:CsvIgnoreWords`, default `["proef", "proof", "test"]`, matched as whole tokens, case-insensitive.
- R3 points:
  - VDP number equal to the PDF's: **+3**.
  - VDP number present and different: **−3**.
  - Each shared distinctive token: **+2**.
  - Each distinguishing CSV token missing from the PDF name: **−1**.
  - Winner = top score ≥ 2 above the next one, and the winner's VDP number does not differ from the PDF's.
- R4:
  - Pages sampled: 1, 2 and the last page, deduplicated.
  - Match threshold `Verification:ContentMatchThreshold` = **0.8**.
  - At most `Verification:ContentCheckMaxCandidates` = **5** candidates.
  - On/off switch: `Verification:ContentPickEnabled` = **true**.
- `chosenBy` values, exactly: `operator`, `folder`, `name`, `content`, `name+content`.
- Reason codes, exactly: `csv-content-mismatch` (Blocked, D1), `csv-unconfirmed` (Not checked), `combined-pdf` (Not checked). Existing codes stay: `csv-ambiguous`, `csv-not-found`.
- Shadow verdicts stay advisory: no change here may affect a job's completion or download.
- UI copy is English (as the rest of the panel). D1 operator message, verbatim parts:
  - "This PDF does not match the CSV it was most likely made from."
  - "Either the PDF was made from another CSV, or the PDF is wrong. Choose the right CSV to check again, or have prepress look at the PDF."
- Daily-report heading, verbatim: "CSV does not match PDF".

**Spec clarifications made here** (spec intent kept):
- (a) The "token in every candidate scores nothing" rule applies only when there are ≥ 2 candidates. With one candidate (A10958), its shared tokens count.
- (b) `chosenBy` and the candidates live in the report JSON (`ReportJson`, already stored in `JobVerificationEntity` and in Shadow results), not in new DB columns.
- (c) R4's "shape" check is folded into the sample match: a value counts only in the lane computed from its `CentreX` with the candidate's own lane count.

## Review Focus

1. **Name formats the current tests pin** (`916202_1`, `S-103096-…-vdp1f`, `A06234_01 667554_CODE_VDP 15x945`, `VDP_10` vs `VDP_1`) must resolve exactly as before. Task 1 and Task 3 keep `CsvLocatorTests` green unchanged.
2. **A slow or unmounted Cerm during R1's extra listing** must not hang: the folder listing runs inside the existing `LookupTimeoutSeconds` wait and otherwise falls back to "keep all folders". Test in Task 2.
3. **Number-only PDFs** (A20975, no barcodes): R4 must confirm through the text fallback, not report Mismatch. Test in Task 4.
4. **One-page and very large PDFs**: sampled pages are deduplicated (`1, 2, last` on a 1-page PDF = `{1}`), and only 3 pages are read on a 7,648-page PDF. Test in Task 4.
5. **Recheck with a path outside Cerm** (`../`, absolute path, non-`.csv`) → 400, nothing queued. Test in Task 6.

---

### Task 1: R0 — parse the PDF and CSV names

**Files:**
- Create: `A/Services/Verification/CsvNameTokens.cs`
- Modify: `A/Services/Verification/CsvLocator.cs` (use `CsvNameTokens.Parse` instead of `JobRx`/`RunRx`/`CopySuffixRx`; look up every `JobVariants` entry with `index.FindJobFolders`)
- Test: `T/Verification/CsvNameTokensTests.cs`, `T/Verification/CsvLocatorTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record PdfName(string Job, IReadOnlyList<string> JobVariants, int? Run, IReadOnlyList<string> Tokens, string BaseName)`.
    - `BaseName` = the file name without the copy suffix, `-vdp` and the extension.
    - `Tokens` are uppercase.
  - `public static PdfName? CsvNameTokens.Parse(string uploadedFileName)`: null when no job number is found.
  - `public static (int? Run, IReadOnlyList<string> Tokens) CsvNameTokens.ParseCsv(string csvFileName)`.

Rules:
- Copy suffix `\s*\(\d+\)` before `.pdf` is removed.
- Job number:
  - Letter + `0` + 6 digits (`A023129`) → `Job = "A023129"`, `JobVariants = ["A023129", "A23129"]`.
  - Otherwise keep the current pattern `^([A-Z]-?\d{5,6}|[A-Z]?\d{5,6})`, with `JobVariants = [Job]`.
- Run: the current `RunRx` (`vdp[ _-]?(\d+)(?!\d*x)`).
- Tokens: split on space, `_`, `-`, `+` and `.`, then drop:
  - empty tokens;
  - the job number;
  - format tokens `^\d+x\d+$`;
  - `VDP`, `VDP<n>` and run-only tokens;
  - pure 1–2-digit tokens (`01`, `1`).
- For CSV names, `ParseCsv` uses the same rules.

- [ ] **Step 1: Write the failing tests**

```csharp
[Theory]
[InlineData("A20435 677245 BLAUW VDP1  20x960-vdp.pdf", "A20435", 1, new[] { "677245", "BLAUW" })]
[InlineData("A10958_01 300xCandle250ml_VDP4_9x927 HERSTEL-vdp.pdf", "A10958", 4, new[] { "300XCANDLE250ML", "HERSTEL" })]
[InlineData("A23713_01 Maandstickers_42x966-vdp (1).pdf", "A23713", null, new[] { "MAANDSTICKERS" })]
[InlineData("S-103096-PLUSPACK-vdp1f-vdp.pdf", "S-103096", 1, new[] { "PLUSPACK" })]
public void Parse_SplitsJobRunAndTokens(string name, string job, int? run, string[] tokens)
{
    var p = CsvNameTokens.Parse(name)!;
    Assert.Equal(job, p.Job);
    Assert.Equal(run, p.Run);
    Assert.Equal(tokens, p.Tokens);
}

[Fact]
public void Parse_ZeroPaddedJob_HasBothVariants() =>
    Assert.Equal(new[] { "A023129", "A23129" },
        CsvNameTokens.Parse("A023129_01 A5 stickervel Kerstman 4x840-vdp.pdf")!.JobVariants);

[Fact]
public void ParseCsv_ReadsRunAndTokens()
{
    var (run, tokens) = CsvNameTokens.ParseCsv("A10958_671223-HERSTEL VDP 1.csv");
    Assert.Equal(1, run);
    Assert.Contains("HERSTEL", tokens);
}
```

In `CsvLocatorTests`, add:

```csharp
[Fact]
public void Locate_ZeroPaddedJobNumber_FindsUnpaddedFolder()
{
    Csv("C/F/A23129_678834/csv/A23129_678834 VDP.csv");
    var r = CsvLocator.Locate("A023129_01 A5 stickervel Kerstman 4x840-vdp.pdf", Opts(), CancellationToken.None);
    Assert.Equal("found", r.Status);
}
```

- [ ] **Step 2: Run them and confirm they fail.** Run `dotnet test ConsoleApp1_vdp_sheetbuilder.Tests --filter "FullyQualifiedName~CsvNameTokensTests|FullyQualifiedName~CsvLocatorTests"`. Expected: a compile error (`CsvNameTokens` does not exist).
- [ ] **Step 3: Implement `CsvNameTokens` and switch `CsvLocator.Locate` to it.**
- [ ] **Step 4: Run the same filter.** Expected: all pass, including the 12 existing `CsvLocatorTests`.
- [ ] **Step 5: Commit** `feat(locate): R0 — parse PDF and CSV names into job, run and tokens`.

### Task 2: R1 and R2 — job folder and ignore words

**Files:**
- Modify: `A/Services/Verification/CsvLocator.cs`, `A/Services/Verification/VerificationOptions.cs`
- Test: `T/Verification/CsvLocatorTests.cs`

**Interfaces:**
- Consumes: `PdfName` (Task 1).
- Produces:
  - `VerificationOptions.CsvIgnoreWords` (`string[]`, default `["proef", "proof", "test"]`).
  - Internal steps, so Task 3 can chain them:
    - `internal static IReadOnlyList<string> CsvLocator.PickFolders(CermFs fs, string root, IReadOnlyList<string> folders, PdfName name, out bool byLocation)`: returns relative job folders.
    - `internal static IReadOnlyList<string> CsvLocator.DropIgnored(IReadOnlyList<string> csvs, IReadOnlyCollection<string> ignoreWords)`.

R1:
- Among several folders, keep those whose listing (`fs.Files(jobDir)`) contains a file whose name without its extension equals `name.BaseName + "-vdp"` or `name.BaseName`, compared case-insensitively. `byLocation` = this signal decided the result.
- Otherwise keep the folders whose name contains a 6-digit token from `name.Tokens`.
- Otherwise keep all folders.
- The listing runs inside the existing `Task.Run(...).WaitAsync(LookupTimeoutSeconds)` block. A timeout or `IOException` for a folder means "no signal from this folder".

R2: `DropIgnored` applies to each folder's CSV list. The narrow-only rule applies.

- [ ] **Step 1: Write the failing tests.** Use the real layouts from the spec's failure table:

```csharp
[Theory]
[InlineData("A20435 677245 BLAUW VDP1  20x960-vdp.pdf", "A20435_677245 VDP_1.csv")]
[InlineData("A20435 677251 GROEN VDP2  20x960-vdp.pdf", "A20435_677251 VDP_2.csv")]
public void Locate_TwoJobFolders_PicksTheOneHoldingThePdf(string upload, string expectedCsv)
{
    foreach (var f in new[] { "A20435_677245", "A20435_677251" })
    {
        Csv($"C/F/{f}/csv/{f} VDP_1.csv");
        Csv($"C/F/{f}/csv/{f} VDP_2.csv");
    }
    File.WriteAllText(Path.Combine(_root, "C/F/A20435_677245/A20435 677245 BLAUW VDP1  20x960-vdp.pdf"), "");
    File.WriteAllText(Path.Combine(_root, "C/F/A20435_677251/A20435 677251 GROEN VDP2  20x960-vdp.pdf"), "");
    var r = CsvLocator.Locate(upload, Opts(), CancellationToken.None);
    Assert.Equal("found", r.Status);
    Assert.EndsWith(expectedCsv, r.CsvPath);
}

[Fact]
public void Locate_TwoJobFolders_NoPdfOnCerm_UsesOrderNumberInName() { /* same folders, no PDFs written; expect found …677245 VDP_1.csv for the BLAUW VDP1 name */ }

[Fact]
public void Locate_DropsProefCsv()
{
    Csv("C/F/A23713_678483/csv/A23713_678483_lijst_gesorteerd_OPERATOR_VDP.csv");
    Csv("C/F/A23713_678483/csv/A23713_678483_lijst_proef.csv");
    var r = CsvLocator.Locate("A23713_01 Maandstickers_42x966-vdp.pdf", Opts(), CancellationToken.None);
    Assert.Equal("found", r.Status);
    Assert.EndsWith("OPERATOR_VDP.csv", r.CsvPath);
}

[Fact]
public void Locate_OnlyProefCsv_IsKept() { /* one csv "x_proef.csv" → found (narrow-only rule) */ }

[Fact]
public void Locate_FolderListingThrows_KeepsAllFolders()
{
    // CermFs whose Files() throws IOException for job folders (Dirs works) → same result as without R1: "ambiguous" for two folders
}
```

- [ ] **Step 2: Run `--filter "FullyQualifiedName~CsvLocatorTests"`.** Expected: the new tests fail.
- [ ] **Step 3: Implement `PickFolders`, `DropIgnored` and the option, and use them in `Locate`.**
- [ ] **Step 4: Run the same filter.** Expected: all pass.
- [ ] **Step 5: Commit** `feat(locate): R1 job folder by PDF location or order number, R2 ignore proef CSVs`.

### Task 3: R3 — score the names, scored candidates and `ChosenBy`

**Files:**
- Modify: `A/Services/Verification/CsvLocator.cs`, `sheetbuilder-frontend/src/types/api.ts` (`CsvLookupResult`), `sheetbuilder-frontend/src/components/features/useCsvLookups.ts` (order candidates by score)
- Test: `T/Verification/CsvLocatorTests.cs`, `T/Verification/VerificationEndpointTests.cs`, `sheetbuilder-frontend/src/test/verification.test.tsx`

**Interfaces:**
- Consumes: Tasks 1–2.
- Produces:
  - `public sealed record CsvCandidate(string Path, int Score, int? Run)`: `Path` is relative to the Cerm root, with `/` separators.
  - `CsvLookupResult` gains `public IReadOnlyList<CsvCandidate> Scored { get; init; } = [];` and `public string? ChosenBy { get; init; }` (`"folder"` or `"name"` when found).
  - Status meanings:
    - `found`: a unique candidate after R2, or the R3 winner. `ChosenBy = "folder"` when R1 decided by location and one CSV was left; otherwise `"name"`.
    - `ambiguous`: no winner but at least one *possible* candidate. Possible = score > −3, or a VDP number that differs but at least one shared distinctive token. `Candidates`/`Scored` hold the possible candidates, best first.
    - `not-found`: unchanged.
  - Message for a single possible candidate whose run differs: "One possible CSV, but its VDP number differs; it needs a content check."

The R3 algorithm (the one non-obvious part):

```text
distinctive(t) = candidates.Count == 1 || t not in every candidate's tokens
score(c) = (pdf.Run, c.Run) switch {
               (x, y) when x != null && y != null && x == y => +3,
               (x, y) when x != null && y != null           => -3,
               _                                            => 0 }
         + 2 * |{t in c.Tokens ∩ pdf.Tokens : distinctive(t)}|
         - 1 * |{t in c.Tokens \ pdf.Tokens : distinctive(t)}|
winner = best if best.Score - second.Score >= 2 (or only one candidate) and !(pdf.Run != null && best.Run != null && best.Run != pdf.Run)
```

- [ ] **Step 1: Write the failing tests:**
  - `Locate_A06616_ThreeVdpCsvs_IsAmbiguousWithScores`: after `668484_proef` is dropped, the three VDP CSVs remain; status is `ambiguous` and `Scored.Count == 3`.
  - `Locate_A10958_RunDiffersButSharesHerstel_IsAmbiguousWithOneCandidate`: candidate `A10958_671223-HERSTEL VDP 1.csv`, score `-3 (run) + 2 (HERSTEL) - 1 (671223) = -2`.
  - `Locate_DoesNotMatchOtherRunOrInputFolder`: the existing test, unchanged. `VDP_10` shares no token, so it is not possible → `not-found`.
  - `Locate_ScoreWinner_IsFound_ChosenByName`: CSVs `X_H80 VDP.csv` and `X_P150 VDP.csv` with PDF name `X_01 H80 VDP 12x924-vdp.pdf` → found `H80`, `ChosenBy == "name"`.
  - In `VerificationEndpointTests`: `GET /api/verification/locate` returns `scored` and `chosenBy` in its JSON.
  - Frontend: the candidate list renders in `scored` order.
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~CsvLocatorTests|FullyQualifiedName~VerificationEndpointTests"` and `npm test -- verification` (in `sheetbuilder-frontend`). Expected: the new tests fail.
- [ ] **Step 3: Implement the scoring in `CsvLocator`, then the TypeScript type and ordering.**
- [ ] **Step 4: Run both again.** Expected: all pass.
- [ ] **Step 5: Commit** `feat(locate): R3 name scoring with scored candidates and chosenBy`.

### Task 4: R4 — the content matcher

**Files:**
- Create: `A/Services/Verification/CsvContentMatcher.cs`
- Modify: `A/Services/Verification/VerificationOptions.cs` (`ContentPickEnabled = true`, `ContentMatchThreshold = 0.8`, `ContentCheckMaxCandidates = 5`)
- Test: `T/Verification/CsvContentMatcherTests.cs`

**Interfaces:**
- Consumes: `IPageInspector` (`PageCount`, `Read(page)` → `PageReading(PageNumber, PageWidth, Barcodes[DecodedBarcode(Value, Format, CentreX)], Text[TextRun(Text, CentreX)])`).
- Produces:
  - `public enum ContentVerdict { Confirmed, Mismatch, Ambiguous, Combined, Unavailable }`
  - `public sealed record ContentSample(string CsvPath, int Sampled, int Matched, IReadOnlyList<int> PagesMatched, int CsvRows)`
  - `public sealed record ContentMatchResult(ContentVerdict Verdict, string? CsvPath, IReadOnlyList<ContentSample> Samples)`
  - `public static ContentMatchResult CsvContentMatcher.Match(IPageInspector pdf, IReadOnlyList<(string RelativePath, string AbsolutePath)> candidates, VerificationOptions options, CancellationToken ct)`

Rules:
- **Pages:** `{1, 2, PageCount}`, deduplicated, limited to `[1, PageCount]`.
- **Sampled values:** all decoded barcode values on those pages. When there are fewer than 3 barcode values in total, use instead the text runs of ≥ 4 characters that contain a digit.
- **CSV lanes:** read the header and give every column ending in `_<k>` lane `k`, so the standard and df_naar_csv layouts both work. Lane `k` has the set of all non-empty values in its columns. Reuse the field splitter `VerificationCsv.Read` uses (make it `internal static` if it is private).
- **Lane of a value:** `clamp(floor(CentreX / (PageWidth / laneCount)), 0, laneCount - 1) + 1`, using the candidate's lane count. A value matches when it is in that lane's set.
- **Per candidate:** ratio = `Matched / Sampled`. A page "matches" a candidate when its own ratio ≥ the threshold.
- **Verdict:**
  - `Sampled < 3`, or the inspector throws → `Unavailable`.
  - Exactly one candidate ≥ the threshold → `Confirmed` (`CsvPath` set).
  - More than one → `Ambiguous`.
  - None, but every sampled page matches some candidate and at least 2 different candidates are involved → `Combined`.
  - Otherwise → `Mismatch`.
- **Candidates:** at most `ContentCheckMaxCandidates`, taken in the order given.

- [ ] **Step 1: Write the failing tests** with an in-test `FakePages(int pageCount, Func<int, PageReading>)`, the same shape as in `DfNaarCsvVerifierTests`, and temp CSV files:
  - `Match_OneCandidateHoldsTheBarcodes_IsConfirmed`.
  - `Match_ValuesInWrongLane_DoNotCount`: 2 lanes, values swapped → `Mismatch`.
  - `Match_NoBarcodes_UsesNumericText_IsConfirmed` (Review Focus 3).
  - `Match_OnePagePdf_ReadsPageOnce`: the fake counts `Read` calls, expected `1` (Review Focus 4).
  - `Match_LargePdf_ReadsThreePages`: `PageCount = 7648`, expected reads on pages `{1, 2, 7648}`.
  - `Match_FirstPagesOneCsv_LastPageOther_IsCombined`.
  - `Match_TwoCandidatesBothHoldValues_IsAmbiguous`.
  - `Match_FewerThanThreeValues_IsUnavailable`.
  - `Match_RealFixtures_NegativeCsvIsMismatch`: gated like `RealJobMatrixTests` on `SHEETBUILDER_REAL_JOBS`. `a20435-blauw-vdp1.pdf` with `neg-a20435-blauw-with-groen.csv` alone → `Mismatch`; with `a20435-blauw-vdp1.csv` alone → `Confirmed`; `a20975-nummering.pdf` with its CSV → `Confirmed`.
- [ ] **Step 2: Run `--filter "FullyQualifiedName~CsvContentMatcherTests"`.** Expected: a compile error.
- [ ] **Step 3: Implement `CsvContentMatcher.Match` and the options.**
- [ ] **Step 4: Run the filter, then again with `SHEETBUILDER_REAL_JOBS=~/PRODUCTION/SHEETBUILDER/realjobs-fixtures`.** Expected: all pass.
- [ ] **Step 5: Commit** `feat(verify): R4 content matcher samples 3 pages against candidate CSVs`.

### Task 5: Shadow combines R0–R4, the safety rule and D1

**Files:**
- Modify:
  - `A/Services/Shadow/ShadowProcessor.cs` (`RunAsync`, the CSV-choice part);
  - `A/Services/Verification/VerificationReport.cs` (add `CsvChoice`, `BlockReason`);
  - `A/Services/Shadow/ShadowSpool.cs` (`ShadowResult.Completed`: `ReasonCode = report.NotCheckedReason ?? report.BlockReason`);
  - `A/Services/Verification/VerificationCsv.cs` (`NotCheckedReasons`: add `CsvUnconfirmed = "csv-unconfirmed"`, `CombinedPdf = "combined-pdf"`).
- Create: `A/Services/Verification/CsvChoiceMessages.cs` (builds the D1 message)
- Test: `T/Verification/VerificationPipelineTests.cs`, `T/Verification/CsvChoiceMessagesTests.cs`

**Interfaces:**
- Consumes: `CsvLookupResult.Scored`/`ChosenBy` (Task 3), `CsvContentMatcher.Match` (Task 4).
- Produces:
  - `public sealed record CsvChoice(string ChosenBy, IReadOnlyList<CsvCandidate> Candidates, IReadOnlyList<ContentSample> Samples, string? NamePointedTo, string? OperatorMessage)`.
  - `VerificationReport { public CsvChoice? CsvChoice { get; init; } public string? BlockReason { get; init; } }`.
  - `public const string BlockReasons.CsvContentMismatch = "csv-content-mismatch"` (new static class next to `NotCheckedReasons`).
  - `public static string CsvChoiceMessages.Mismatch(CsvChoice choice, ContentSample picked)`: returns the three-part message.
    - Line 1 and line 3 are the verbatim Global Constraints text.
    - Line 2: `"Picked: {path} ({chosenBy}; VDP {run}, shared words {tokens}). {matched} of {sampled} sampled values from pages {pages} found in this CSV."`

Decision table (implement exactly):

| Situation | Result |
|---|---|
| Operator `csvPath` | As now; `CsvChoice.ChosenBy = "operator"`, no R4 |
| `ContentPickEnabled = false` | As now (found → verify; ambiguous → Skipped `csv-ambiguous`), `CsvChoice` with `ChosenBy` filled |
| Lookup `found` or `ambiguous`, R4 `Confirmed` on the lookup's pick | Verify it; `ChosenBy = "name+content"` (also when the lookup said `"folder"`) |
| R4 `Confirmed` on a CSV other than the name pick, or with no name pick | Verify it; `ChosenBy = "content"`; `NamePointedTo` = the found pick, if there was one |
| R4 `Ambiguous` | Skipped `csv-ambiguous`, candidates in the message |
| R4 `Combined` | Completed, NotChecked, `combined-pdf`; headline "Not checked: this PDF holds several runs ({csvs})" |
| R4 `Mismatch` with a name pick (lookup `found`) | Completed, Blocked, `BlockReason = csv-content-mismatch`, `OperatorMessage = CsvChoiceMessages.Mismatch(...)`, headline = message line 1; **full check not run** |
| R4 `Mismatch`, no name pick | Skipped `csv-not-found`, message "None of the {n} candidate CSVs matches this PDF." |
| R4 `Unavailable` with a name pick | Run the full check; if it returns Blocked → NotChecked `csv-unconfirmed`, with the original headline added to `Notes` |
| R4 `Unavailable`, no name pick | Skipped `csv-ambiguous` (as now) |

- [ ] **Step 1: Write the failing tests** in `VerificationPipelineTests`, reusing `ShadowApp`, `StartAsync`, `ProcessShadowOnce`, `ShadowEntry` and a fake `IPageInspectorFactory`:
  - `Shadow_NamePickConfirmedByContent_VerifiesWithChosenByNameContent`.
  - `Shadow_NamePickContentMismatch_BlocksWithOperatorMessage_AndDownloadStays`: asserts `Outcome == "Blocked"`, `ReasonCode == "csv-content-mismatch"`, a message containing "This PDF does not match the CSV it was most likely made from.", and download status 200.
  - `Shadow_NoNamePick_NoContentMatch_IsSkippedNotFound`.
  - `Shadow_ContentUnavailable_BlockedDowngradedToCsvUnconfirmed`.
  - `Shadow_CombinedPdf_IsNotCheckedCombined`.
  - `Shadow_OperatorCsv_SkipsContentPick`.

  In `CsvChoiceMessagesTests`: `Mismatch_HasThreeParts_WithEvidence`.
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~VerificationPipelineTests|FullyQualifiedName~CsvChoiceMessagesTests"`. Expected: the new tests fail.
- [ ] **Step 3: Implement in `ShadowProcessor.RunAsync`.** Open the staged PDF once with `_inspectors.Open(pdf)` for R4, resolve the candidates through `CermBrowser.ResolveCsvPath`, and put `CsvChoice` on every report, including the `Ended(...)` ones.
- [ ] **Step 4: Run the whole suite:** `dotnet test ConsoleApp1_vdp_sheetbuilder.Tests`. Expected: all pass (385 before this plan, plus the new tests).
- [ ] **Step 5: Commit** `feat(shadow): confirm self-picked CSVs by content; D1 block with operator message`.

### Task 6: Recheck with an operator-chosen CSV

**Files:**
- Modify:
  - `A/Services/Shadow/ShadowSpool.cs`: keep `inputs/{jobId}.pdf` when the published result's `ReasonCode` is `csv-content-mismatch`; the hourly cleanup deletes kept inputs older than `Shadow:KeepMismatchInputHours` (default 72); add `public ShadowStageResult Recheck(string jobId, string relativeCsv)`.
  - `A/Controllers/ShadowController.cs`: add `[HttpPost("jobs/{jobId}/recheck")]`.
- Test: `T/Shadow/ShadowSpoolTests.cs`, `T/Verification/VerificationPipelineTests.cs`

**Interfaces:**
- Produces: `POST /api/shadow/jobs/{jobId}/recheck`, body `{ "csvPath": "<relative to Cerm root>" }`, same `Allowed()` token guard as `jobs`.
  - **202:** queued; a new manifest with the same `JobId`, `CsvPath = csvPath`, `Attempts = 0`. Its result replaces the old one and has `ChosenBy = "operator"`.
  - **404:** no kept input for that job.
  - **400:** `CermBrowser.ResolveCsvPath(root, csvPath)` is null, or the file does not exist.

- [ ] **Step 1: Write the failing tests:**
  - `Spool_MismatchResult_KeepsInputPdf_OtherResultsDoNot`.
  - `Spool_KeptInput_RemovedAfterKeepHours`.
  - `Recheck_WithCandidateCsv_RequeuesAndResultHasChosenByOperator`.
  - `Recheck_NoKeptInput_Is404`.
  - `Recheck_PathOutsideCerm_Is400` (Review Focus 5): a theory over `"../x.csv"`, `"/etc/passwd"`, `"C/F/J/csv/x.txt"`.
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~ShadowSpoolTests|FullyQualifiedName~VerificationPipelineTests"`. Expected: the new tests fail.
- [ ] **Step 3: Implement the spool changes and the endpoint.**
- [ ] **Step 4: Run the whole suite.** Expected: all pass.
- [ ] **Step 5: Commit** `feat(shadow): recheck a CSV-mismatch job with an operator-chosen CSV`.

### Task 7: Show it in the Sheetbuilder panel and the daily report

**Files:**
- Modify:
  - `sheetbuilder-frontend/src/types/api.ts`: `VerificationReport.csvChoice?: CsvChoice | null`, `blockReason?: string | null`, plus `CsvChoice`, `CsvCandidate` and `ContentSample` types mirroring Task 5.
  - `sheetbuilder-frontend/src/components/features/VerificationPanel.tsx`: under "CSV used", add "Chosen by: {chosenBy}". When `operatorMessage` is set, render it as a callout, followed by the candidate list (path, score, `matched/sampled`).
  - `A/Services/ReportService.cs`: count completed Shadow results with `ReasonCode == "csv-content-mismatch"` as `ShadowCsvMismatch`, with its own heading "CSV does not match PDF" (verbatim), separate from the other would-block counts. Add `csv-unconfirmed` → "CSV not confirmed by its content" and `combined-pdf` → "PDF holds several runs" to the Not-checked reason labels.
- Test: `sheetbuilder-frontend/src/test/verification.test.tsx`, `T/Verification/ReportVerificationTests.cs`

- [ ] **Step 1: Write the failing tests:**
  - Frontend: `shows chosen-by and the mismatch message with candidates`.
  - Backend: `DailyReport_CountsCsvMismatchUnderOwnHeading`.
- [ ] **Step 2: Run** `npm test -- verification` and `--filter "FullyQualifiedName~ReportVerificationTests"`. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the whole backend suite, then `npm test`, `npm run lint` and `npm run build`. Expected: all pass, lint and build clean.
- [ ] **Step 5: Commit** `feat(ui,report): show CSV choice and the CSV-mismatch message`.

### Task 8: The Django `/sbcontrole/` tab shows the choice and offers recheck

Runs in `~/PRODUCTION/DJANGO-sbcontrole-wt` on `feature/sheetbuilder-controle`.

**Before starting:** that worktree has uncommitted `views.py` and template edits from earlier sessions, and from another agent. **Stop and ask Mike** how to handle them before changing anything there.

**Files:**
- Modify:
  - `sbcontrole/client.py`: add `recheck(job_id: str, csv_path: str) -> int` (returns the HTTP status), using the same base URL and token header as the existing calls.
  - `sbcontrole/views.py`: a POST view `recheck(request, job_id)`, staff only, CSRF-protected. It validates that `csv_path` is one of the job's `csvChoice.candidates` paths, calls `client.recheck`, and redirects to the detail page with a message.
  - `sbcontrole/urls.py`: `path("<str:job_id>/recheck/", views.recheck, name="recheck")`.
  - `sbcontrole/templates/sbcontrole/detail.html`: "Chosen by", the operator message, and the candidate list with a "Check with this CSV" button per candidate.
  - `sbcontrole/templates/sbcontrole/overzicht.html`: a "CSV ≠ PDF" badge for `reasonCode == "csv-content-mismatch"`.
- Test: `sbcontrole/tests/test_recheck.py`

- [ ] **Step 1: Write the failing tests:**
  - `test_recheck_posts_candidate_and_redirects` (client mocked).
  - `test_recheck_rejects_path_not_in_candidates` → 400, client not called.
  - `test_recheck_requires_staff`.
  - `test_detail_shows_operator_message_and_candidates`.
- [ ] **Step 2: Run `pytest sbcontrole/tests -q`.** Expected: the new tests fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run `pytest sbcontrole/tests -q`** (an explicit path; a bare `pytest` collects only one app). Expected: all pass.
- [ ] **Step 5: Commit** `feat(sbcontrole): show CSV choice and recheck with a chosen CSV`.

### Task 9: Acceptance run on the test server

**Files:** none in the repo. Scripts: `/private/tmp/claude-501/s/775231753558/scratchpad/run_shadow.py`. Baseline: the 2026-12-08 results in `Data/files/shadow-archive-*` and `scratchpad/baseline-2026-12-04`.

- [ ] **Step 1: Restart port 5003** from this branch, with the same environment as on 2026-12-08:
  - `ASPNETCORE_ENVIRONMENT=Development`
  - `ASPNETCORE_URLS=http://127.0.0.1:5003`
  - `Verification__Policy=Shadow`
  - `Shadow__ApiToken=local-acceptance`
  - `Shadow__DfNaarCsvEnabled=true`

  Archive the current `Data/files/shadow/results` first.
- [ ] **Step 2: Run `python3 -I run_shadow.py <results dir>`.** Expected: 18 Shadow results.
- [ ] **Step 3: Compare with the baseline.** Expected:
  - skipped results ≤ 2;
  - A20435 ×4, A23713 and A06616 have a verdict;
  - A10958 is verified, or blocked with the D1 message;
  - **no Blocked on a good pilot job**, except `csv-content-mismatch` results that are shown to Mike for a ruling.
- [ ] **Step 4: Report the before/after table to Mike.** Leave production (port 5002) untouched.
