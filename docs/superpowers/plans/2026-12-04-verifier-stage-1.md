# Sheetbuilder 2 Stage 1 verifier implementation plan

Date 2026-12-04 · Worktree `SHEETBUILDER-2-verify` · Branch `feature/csv-verification` · Baseline `cfcaab9`

**Status** — Ready for implementation review. All tasks below are pending. The [Stage 1 design](../specs/2026-12-04-verifier-real-job-layouts-design.md) remains the source for intended behavior. This plan adds the report-only rollout and calls out the decisions that need review. Work starts in this isolated worktree.

## Goal and scope

Make the existing Rolls verifier usable on real NumGen-family jobs. Correctly identify supported CSV layouts, detect the barcode symbology per physical lane, and accept a lane verified by printed values. Report unsupported and inconclusive checks with a reason. Preserve detection of wrong CSVs, wrong columns, wrong lanes and wrong values.

Add a server-side **Shadow** policy that records findings for new Sheetbuilder jobs. Operators receive the ordinary output as soon as imposition and output registration finish. An advisory `Blocked` outcome means **Would block** in monitoring. It never changes the job state or its download.

Stage 2 owns full `df_naar_csv` roll and closing-label verification, vector geometry and additional decoder research. qpdf and the Django VDP Check tab are separate work. Keep iText, existing imposition options, output bytes, and source-page numbering.

## Decisions (Mike, 2026-12-04, after the Claude review)

- **D-A: a Django tab for Shadow results.** It replaces the line "Add no Django tab or public shadow report endpoint in Stage 1" in Task 4.
  - Sheetbuilder gets a read API, `GET /api/shadow/jobs` and `GET /api/shadow/jobs/{jobId}`. It accepts loopback requests only, needs the header `X-Shadow-Token` = `Shadow:ApiToken`, and has `[DisableCors]`.
  - Django gets a new app, `sbcontrole`, on its own branch `feature/sheetbuilder-controle` from `main`, behind `@login_required` (Task 6 below).
- **D-B: first production deploy = Shadow for all new jobs, Enforce off.** The code default becomes `Verification:Policy = Shadow`, so a deploy without settings never blocks. Enforce is only switched on explicitly, after reviewing the pilot. Tests that expect Enforce set it explicitly.
- **D-C: MSI and Laetus Pharmacode stay out of Stage 1.** The discovery list has 14 types. Both move to Stage 2 with geometry detection.
- Full review: `~/.claude/plans/plan-for-stage-1-foamy-fairy.md`.

## Read first

In this plan, backend paths are relative to `ConsoleApp1_vdp_sheetbuilder/ConsoleApp1_vdp_sheetbuilder/`, backend tests to the adjacent `ConsoleApp1_vdp_sheetbuilder.Tests/`, and frontend paths to `sheetbuilder-frontend/`. Read `AGENTS.md`, `AGENT-context.md` and the design before implementation.

| Area | Current entry points |
|---|---|
| CSV and rolls | `Services/Verification/{VerificationCsv,RollStructure,RowSelector,RollTextCheck}.cs` |
| PDF evidence | `Services/Verification/{CsvVerifier,IPageInspector,PdfPageInspector,VerificationReport}.cs` |
| Foreground processing and output | `Services/{PdfProcessingService,ProgressService,JobFileStorage,FileCleanupService}.cs`, `Controllers/PdfController.cs` |
| CSV resolution | `Services/Verification/{CsvLocator,CermJobIndex,CermBrowser,CermScope}.cs`, `Controllers/VerificationController.cs` |
| Storage and reports | `Services/Verification/JobVerificationStore.cs`, `Data/{SheetBuilderDbContext,DatabaseInitializer}.cs`, `Services/{ReportService,DailyReportService}.cs`, `Models/ReportModels.cs` |
| Frontend | `src/components/features/{ProcessingForm,ProcessingResults,VerificationPanel}.tsx`, `src/types/api.ts`, `src/services/api-client.ts`, `src/test/verification.test.tsx` |

Baseline recorded in the design: 24 iText imposition comparisons (11,079 sheets) produced zero pixel differences. The existing verifier falsely blocked 10 of 17 good jobs. The intentional BLAUW PDF/GROEN CSV swap was blocked. Treat those numbers as historical evidence. Capture a fresh baseline in Task 0.

## Task 0 — Freeze the test baseline

- [ ] Record the branch, checkout status, SDK and frontend runtime. Preserve the existing untracked design.
- [ ] Run the existing xUnit and Vitest suites. Record pass, failure and skip counts. The design records 303 backend and 59 frontend tests.
- [ ] Use `Verification/RealJobAcceptanceTests.cs` as the opt-in harness. Inventory the 17 December PDF/CSV pairs by stable local fixture aliases, with a matching expected-outcome manifest. Keep the existing November fixtures and negative controls. Missing configured pairs fail the acceptance run.
- [ ] Keep customer binaries, CSV values and fixture paths local. Use `SHEETBUILDER_REAL_JOBS` with a private fixture folder. Prepare derived negative CSVs there. Use an isolated SQLite database and private job storage for pipeline tests.

## Task 1 — Recognize the layout before selecting rows

- [ ] Replace the fixed triplets in `VerificationCsv` with per-lane column indices. Match trimmed, case-insensitive names. Group by numeric `_k` suffix and order lanes numerically from 1 without gaps. Use `Kolom_k`, then the lowest numbered `kolom<digits>_k` as the Value. Use `pdf_k` for background and `omschrijving_k` for existing roll text. Use `url_k` for barcode payload when the column exists, otherwise Value. Keep other named cells for corroboration and mismatch diagnostics. Resolve ambiguous duplicate roles as unsupported with a reason.
- [ ] Keep the existing 1-based row and lane contract and preserve UTF-8 BOM, semicolon/comma parsing, quoted cells and embedded separators, and interior blank rows. Test reordered headers, extra columns, gaps, ambiguous roles and an empty or malformed CSV. Keep leading zeros and raw values.
- [ ] Return a typed layout result usable by both `PdfProcessingService` and the direct acceptance harness. A readable unsupported layout is `NotChecked` with a reason. Recognize `df_naar_csv` with `pdf`, `omschrijving`, `Artnr`, `sluitbarcode` and optional `etiketnummer` per lane, and exit before `RowSelector`. A selected CSV that is missing, malformed or unreadable retains the existing `Blocked` outcome in Enforce. A job supplied without a CSV retains its separate `NotChecked` reason.
- [ ] Keep roll analysis, row selection and roll-text verification for the supported NumGen layouts. Run `VerificationCsvTests`, `RowSelectorTests`, `RollStructureTests`, roll-text tests and the invalid-CSV pipeline cases.

## Task 2 — Determine types and verify evidence per physical lane

- [ ] Select up to the first ten uncovered rows **per lane** from the existing Rolls selection. Cache the union of discovery pages. Staggered lane coverage can increase that union beyond ten. Record the actual page count and measure runtime.
- [ ] Extend the inspector so discovery renders a page once at 200 dpi, then runs a separate reader for each approved format. Preserve position, rotation and symbology, including collocated candidates through discovery. For normal scans use the union of determined types, with a bounded broad diagnostic pass where evidence is unresolved or suspicious. For the existing 300 dpi crop retry, render once per page and apply the relevant lane's format list to each crop. Give an empty format list explicit semantics. Keep GS1 canonicalization limited to recognized GS1 AI syntax. Preserve case, punctuation, URL payloads and leading zeros elsewhere.
- [ ] Confirm a type only when the expected payload matches in the correct physical band on at least three distinct discovery rows. If only one or two such rows exist, require a match on every one. Use physical bands and ordered positional evidence. A value from another band cannot qualify a lane or move its boundary. Add a fixture with mixed symbologies and staggered coverage.
- [ ] Use the 14-type discovery list in the design. MSI and Laetus Pharmacode are excluded (D-C): they produced 3–10 false reads per page in the recorded benchmark. Keep Code 32/PZN conversion and alternative decoding outside this implementation.
- [ ] In `CsvVerifier`, compare each confidently decoded variable symbol with its expected column. Keep evidence of a wrong lane, wrong column, wrong value or recurring wrong type even when the expected payload never qualified a format, and even when the printed value is correct. Preserve the current distinction between sporadic misreads and recurring wrong evidence. Keep fixed-artwork confirmation scoped to supplementary artwork.
- [ ] Retain positioned text needed for whole and split values. Require all split parts on the same row and within the same lane. Detect readable wrong text at an established variable-text position or a match to another lane's expected value. Distinguish unreadable text from a detected wrong value. Allow a text-only lane to verify.
- [ ] Keep the ownership check ahead of lane outcomes. Use the first selected label row. Accept a full expected value or its matched parts and use distinctive non-PDF cells as corroboration. A common artwork string, shared date, filename or one shared fragment alone is insufficient. Verify against a same-row-count wrong CSV that shares static cells. Preserve the BLAUW/GROEN negative control.
- [ ] Run `CsvVerifierTests` and inspector tests with exact outcomes for swapped lanes, wrong URL column, fully wrong barcode with correct text, intermittent unread, crop retries, fixed artwork, text-only with a wrong digit, and repeated parallel runs. Update tests whose old expectation was that every never-read lane blocks.

## Task 3 — Publish evidence and preserve existing contracts

- [ ] Add optional per-lane `Symbologies`, `VerifiedBy` (`Barcode`, `Text`, `Both`, `NotChecked`) and `NotCheckedReason`, and an optional job-level reason. Use stable reason codes for aggregation and separate display text. A lane with no applicable sampled label rows is excluded from coverage scoring.
- [ ] Aggregate outcomes in this order: detected discrepancy or another existing blocking check → `Blocked`; all applicable lanes verified → `Passed` or existing `PassedWithWarnings`; mixed verified and unverified lanes → `PassedWithWarnings` with lane reasons; no lane verified after ownership succeeds → `NotChecked`. Preserve existing roll warnings, fixed-artwork confirmation and override behavior in Enforce.
- [ ] Update `VerificationPanel` and TypeScript types to show evidence and reasons. Extend `ReportService`/`ReportModels` for the `NotChecked` breakdown (Off, no CSV, unknown layout, unsupported `df_naar_csv`, inconclusive evidence). Old stored report JSON, existing overrides and `Quick`/`Full` input normalization stay readable. Test old and new JSON, reason aggregation and frontend rendering.

## Task 4 — Deliver Shadow as a server policy

**Policy.** Keep `VerificationMode` as the existing Off/Rolls input. Add a server-side policy `Enforce` or `Shadow`. Preserve the existing default behavior where the verifier is already used and require explicit opt-in for Shadow. Record the effective policy when reserving a job and include it in duplicate/cache identity. A Shadow cohort runs Rolls for each new successful imposition through either API entry point, including clients that send Off or omit the setting. The server flag is the cohort opt-out. Exclude old jobs and orders that never reach Sheetbuilder. Record coverage gaps such as missing or ambiguous CSVs.

- [ ] Branch in `PdfProcessingService.ImposeAsync`, the shared path for the synchronous and progress endpoints. For Shadow, retain the regular output registration under the job ID with an unlocked neutral report and normal URL. Keep the advisory result out of `PdfProcessingResponse.Verification`, `JobVerification.Outcome`, SSE/progress completion and override/fixed-confirmation routes. Review duplicate responses and `PdfController.DownloadJob`, which currently derives both file identity and the lock from the regular store. Preserve download restoration after restart and fail-closed handling for existing Enforce jobs.
- [ ] After a successful imposition, stage the **original VDP upload** before the existing source cleanup. Use a private subdirectory on the `JobFileStorage.Root` filesystem. Transfer file ownership by same-filesystem move and publish a ready manifest by atomic rename only after the output is registered. Key the manifest by the generated job ID and retain original file name, effective policy, timestamps, and any supplied CSV reference. Keep scheduling bounded and local on the processing path. Capture stage failures with structured job-ID events and a best-effort advisory status. The output follows the normal success path even when staging fails.
- [ ] Add one registered ASP.NET `BackgroundService` using a fresh DI scope for each attempt. Use the filesystem spool for durable ready/running/terminal records and separate advisory report storage. Claim atomically by job ID, with a lease/claim token and conditional publish so an expired worker cannot overwrite a newer result. Resume ready work on startup, reclaim expired claims, cap retries with backoff and expire abandoned manifests. Publish terminal reports atomically before deleting private inputs. Bound concurrency to one job and one inspector at rollout, use a spool capacity and retention limit, and clean staging orphans without affecting active work or normal output. Use cooperative cancellation between pages and bound in-flight share reads. Size limits and retention settings against the isolated acceptance workload before pilot.
- [ ] Move network-dependent CSV discovery out of the Shadow request path. Check both endpoints' `ResolveVerification` behavior and `ProcessingForm` automatic CSV lookup. Use an allowed explicit CSV when supplied and valid. For implicit lookup, call the existing `CsvLocator` and Cerm index from the worker and require a unique match. Canonicalize through the allowed Cerm root, including symlinks, and snapshot the selected CSV privately with its relative identity before verifying. Report invalid explicit selection distinctly rather than silently switching to a different candidate. Distinguish missing/ambiguous CSV from an unavailable share, and use bounded retries for transient errors.
- [ ] Track `Queued`, `Running`, `Completed`, `Skipped` and `Failed` independently of the verification outcome. In daily reporting include eligible jobs, scheduled jobs, coverage by reason, queue age, failures, retries, and `Would block` counts. Account for both API entry points independently of the progress-only job-history creation. Expose the results only through the loopback-and-token read API (D-A); the Django tab reads them server-side. Keep source files and decoded values out of the web root and routine logs.
- [ ] Integration-test a deliberately paused worker. For both upload APIs, assert normal completion and HTTP 200 on the exact output before, during and after a genuine advisory `Blocked`. Verify duplicate uploads, progress/SSE and download after process restart. Repeat with failed enqueue, full spool, missing/ambiguous/invalid CSV, share outage, verifier exception and stale retry. Test duplicate claims, cancellation and retention. Keep the Enforce HTTP 423 and override positive controls.

## Task 5 — Acceptance and rollout

- [ ] Use the complete [job-by-job acceptance matrix](../specs/2026-12-04-verifier-real-job-layouts-design.md#acceptance). Verify the following high-signal cases explicitly and report exact outcomes.

| Case | Expected |
|---|---|
| A20435 BLAUW/GROEN correct pairs and swapped pair | Correct pairs pass. Swap is `Blocked`. |
| COMBI VDP_1/VDP_2, A23758 | Existing warnings preserved. |
| Quirlsberg / A24775 | Code 39 verified. Row-shifted CSV is `Blocked`. |
| A20975 | Text-only verified. Wrong digit and lane swap are `Blocked`. |
| A06616, Maandstickers / A23713 | Supported layout. A06616 verifies split text. |
| Kerstman / A23129 | QR payload uses `url_k`. A QR wired to `Kolom_k` is `Blocked`. |
| Five `df_naar_csv` jobs including Seed labels | `NotChecked`, with the layout reason. No roll selection. |
| Correct text with wrong barcode, or wrong CSV with shared static text | `Blocked`. |
| Shadow with a real mismatch, across both API paths | Report says `Would block`. Job remains complete and its download stays available. |

- [ ] Run targeted xUnit tests during each task. At acceptance run `dotnet test ConsoleApp1_vdp_sheetbuilder.sln` from `ConsoleApp1_vdp_sheetbuilder/` and `npm run test:run`, `npm run lint`, `npm run build` from `sheetbuilder-frontend/`. Run the real-job harness with local fixture pairs and record every unexpected result before proposing release.
- [ ] Repeat the iText regression against the same production references at the established zero-changed-pixels threshold. Record coverage, runtimes, peak memory and queued bytes, including large and rotated jobs. Confirm that PDF rendering and share lookup happen in the shadow worker, and that failures leave normal output available.
- [ ] Rollout list:
  - rebuild the frontend bundle and copy it into Django `static/sheetbuilder/` (update the hash in `templates/sheetbuilder/index.html`);
  - set `Verification__Policy=Shadow` and `Shadow__ApiToken` in `com.sheetbuilder.backend.plist`, and the same token in Django;
  - move the production checkout from `feature/job-history-reporting` to this branch.
  Each step only with Mike's go-ahead.
- [ ] Pilot in the isolated Sheetbuilder test environment first. Present the acceptance results and the MSI/Pharmacode decision for review. Production activation needs a separate go-ahead. For a production pilot, enable Shadow for new eligible jobs only and check scheduled/terminal coverage plus false positives and resource use. Agree how existing queued work will drain when the flag is turned off. Any move to enforcement requires its own decision after reviewing the pilot.

## Task 6 — Django tab "Sheetbuilder controle" (D-A)

Repo `Django-l02-app03`, own branch `feature/sheetbuilder-controle` from `main`, own worktree (separate from `feature/vdpcheck`). The tab goes live only once Task 4 runs in production, and it does not block Tasks 0–5.

- [ ] New app `sbcontrole`:
  - URL `/sbcontrole/` with views `overzicht` (filters: period, result, "Zou blokkeren" only) and `detail/<job_id>`, both `@login_required`;
  - a nav link in `templates/base.html`;
  - Dutch display text: "Zou blokkeren", "Niet gecontroleerd: …", "Geslaagd".
- [ ] `sbcontrole/client.py` with `jobs(**filters)` and `job(job_id)`:
  - fetches from `settings.SHEETBUILDER_SHADOW_API` (default `http://127.0.0.1:5002`), with header `X-Shadow-Token` = `settings.SHEETBUILDER_SHADOW_TOKEN` (from env) and a 5 s timeout;
  - any error becomes a visible "Sheetbuilder niet bereikbaar" message, never a 500.
- [ ] Read-only in Stage 1: no override or confirm actions.
- [ ] Tests with an explicit path (`uv run pytest sbcontrole/ -v`): list and detail against a mocked client, unreachable API → message, login required, token sent.
