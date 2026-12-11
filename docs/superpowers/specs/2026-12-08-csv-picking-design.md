# Picking the right CSV for a VDP PDF

Date: 2026-12-08 · Branch: `feature/csv-verification` (from `0935d80`) · Builds on `2026-12-04-verifier-real-job-layouts-design.md`

## Why

Shadow can only judge a job once it knows which CSV the PDF was made from. In the Shadow runs on 2026-12-04 and 2026-12-08 (18 real PDFs, uploaded without a chosen CSV), **9 of 18 jobs were skipped because no CSV was picked**. Reading barcodes was never the problem. Both runs gave the same skips: the new verifier code didn't touch `CsvLocator`.

How `CsvLocator.Locate` picks a CSV now:

1. Take the job number from the start of the file name (`A20435`, `975594`).
2. Collect every `.csv` in `<job folder>/csv/` of **every** job folder whose name starts with that number.
3. If the name has a VDP number (`VDP1`, `VDP-2`, `VDP_3`), keep the CSVs with the same number. Otherwise keep the only CSV, or the CSVs without a number.
4. Exactly one left → found. More → `ambiguous`. None → `not-found`.

It ignores the rest of the file name and where the PDF sits on Cerm, and it never looks inside the CSV.

## The failures, from the real Cerm folders

| Job (PDF) | `csv/` contents | Result now | Root cause |
|---|---|---|---|
| A20435 677245 BLAUW VDP1 / VDP2, A20435 677251 GROEN VDP1 / VDP2 (4 PDFs) | Two job folders `A20435_677245` and `A20435_677251`, each with `… VDP_1.csv` and `… VDP_2.csv` | ambiguous | VDP number matches in both job folders; the order number `677245` / `677251` in the name is ignored |
| A23713_01 Maandstickers | `…_lijst_gesorteerd_OPERATOR_VDP.csv`, `…_lijst_proef.csv` | ambiguous | Proof CSV counts as a candidate |
| A06616_01 668484 VDP 12x924 | `668484_proef.csv`, `…_combi H80 P150 VDP.csv`, `…_H80 VDP.csv`, `…_P150 VDP.csv` | ambiguous | Proof CSV counts; nothing in the PDF name points to H80 / P150 / combi |
| A10958_01 300xCandle250ml_VDP4_9x927 HERSTEL | `A10958_671223-HERSTEL VDP 1.csv` | not-found | VDP number in the PDF (4) differs from the CSV (1); `HERSTEL` is ignored |
| A023129 Kerstman (old upload name) | `A23129_678834 VDP.csv` | not-found | Leading zero after the letter: `A023129` ≠ `A23129` |
| A20668_01 COMBI 18x954 (no VDP number) | `A20668_COMBI VDP_1.csv`, `A20668_COMBI VDP_2.csv` | not-found | The PDF most likely holds both runs; no single CSV belongs to it |
| A23556_01 VDP_35x980 | no `csv/` folder | not-found | Correct: there is no CSV |

## Goals

1. Turn skips that have a single right answer into a picked CSV: A20435 ×4, A23713, A06616, A10958, A023129.
2. **A Blocked on a CSV that Shadow picked itself always says so.** The operator sees that the CSV was picked automatically, which CSV it was, and what to do. A wrong guess must never look like an unexplained broken job.
3. Every report says **how** the CSV was chosen, so a verdict can be traced back.
4. Where no single CSV fits, say why ("combined PDF", "no CSV on Cerm", "candidates: …") instead of only "pick one".
5. The upload screen's CSV suggestion (`GET /api/verification/locate`) uses the same rules R0–R3, so operators see the same choice Shadow makes.

## Non-goals

- Learning from operator picks (remembering "this name pattern → that CSV"). Only worth it if R0–R4 leave a long tail.
- Verifying a combined PDF against several CSVs at once. It's recognised (R4) and reported; checking it is later work.
- Looking for CSVs outside `<job folder>/csv/` (`excel/`, `aangeleverd/`).

## Design: narrow down step by step, then confirm by content

The steps run in order. Each one may only **narrow** the candidate list. A step that would leave zero candidates is skipped, and the list stays as it was.

### R0: normalise the name

- Remove the copy suffix `(1)` (already done), `-vdp` and the extension.
- Job number: if it is a letter followed by `0` and 6 digits (`A023129`), also try it without the zero (`A23129`). Use the variant that finds a job folder; if both do, keep both and let R1 decide.
- Split the rest into **tokens**: separate on space, `_`, `-` and `+`, uppercase everything. Remove the job number, format tokens (`20x960`, `190x65`) and noise words (`VDP`, `01`).
  - Example: `A20435 677245 BLAUW VDP1  20x960-vdp.pdf` gives job `A20435`, run `1` and tokens `{677245, BLAUW}`.

### R1: choose the job folder

When several job folders match the job number, pick one by these signals, strongest first:

1. **The folder that contains this PDF**, or its `.ai`/`.eps` with the same base name. Prepress writes `-vdp.pdf` into the job folder itself; every pilot PDF was found that way. This costs one live directory listing per candidate folder, behind the existing lookup timeout.
2. **An order number in the name** (a 6-digit token) that appears in the folder name (`A20435_677245`).

If neither signal decides, keep every folder.

Fixes: A20435 ×4.

### R2: drop non-candidates

Drop CSVs whose name contains a configured word: `Verification:CsvIgnoreWords`, default `["proef", "proof", "test"]`, whole tokens, case-insensitive.

Fixes: A23713; narrows A06616 from 4 to 3.

### R3: score on the name

For each remaining CSV, add up:

| Signal | Points |
|---|---|
| VDP number equal to the PDF's | +3 |
| VDP number present and different | −3 |
| Each shared distinctive token (`BLAUW`, `H80`, `HERSTEL`, `COMBI`) | +2 |
| Each token of the CSV missing from the PDF name, if that token sets this CSV apart from the other candidates | −1 |

A token that appears in **every** candidate scores nothing, because it can't tell them apart.

- **Winner:** the top score is at least 2 above the next one, and every CSV whose VDP number differs from the PDF's is out of the race. The winner goes on to R4 for confirmation.
- **No winner:** all candidates that are left go to R4 to decide.

The VDP-number rule changes from a **filter** into a **score**. That lets A10958 (VDP4 PDF, `HERSTEL VDP 1` CSV) through to R4 on its shared `HERSTEL`, instead of ending as not-found.

### R4: confirm or decide by content (Shadow only)

R4 needs the PDF, so it runs in Shadow, after the upload. The upload screen stops at R3 and shows the candidates.

For each candidate CSV (at most `Verification:ContentCheckMaxCandidates`, default 5):

1. **Shape:** the lane count in the CSV header against the lane count found on page 1 (`PdfPageInspector.Discover`).
2. **Sample:** read pages 1, 2 and the last page (`PdfPageInspector.Read`) and collect the barcode and printed values found. **Match** = at least 80 % of the sampled values appear in this CSV, in the same lane.
3. **Size:** the row count against the page count, as a hint only, not a filter. Inloop and uitloop rows make an exact comparison unreliable.

What happens next:

| Content result | What Shadow does |
|---|---|
| Exactly one candidate matches | Use it; `chosenBy = content` (or `name+content` when R3 had a winner) |
| R3 winner matches | Use it; `chosenBy = name+content` |
| R3 winner does not match, another candidate does | Use the one that matches; `chosenBy = content`, and the report notes "name pointed to X" |
| Several match | `Skipped / csv-ambiguous`, candidates listed |
| The sample splits between candidates (pages 1–2 match CSV A, last page matches CSV B) | `Not checked / combined-pdf`, the CSVs listed |
| None match, R3 had a winner | `Blocked / csv-content-mismatch` with an operator message (**D1**) |
| None match, no R3 winner | `Skipped / csv-not-found`: "none of the N candidates matches this PDF", candidates listed |

Cost: 3 pages read per job plus reading each candidate CSV. That's small next to the full check, which reads every page.

Expected to settle A06616 (H80 / P150 / combi) and A10958, and to report A20668 COMBI as `combined-pdf`.

### R5: record how the CSV was chosen

Add to `JobVerificationEntity` (`Data/Entities/JobVerificationEntity.cs`) and to the report JSON:

- `chosenBy`: one of `operator` (CSV given at upload), `folder`, `name`, `content`, `name+content`;
- `candidates`: the paths considered, with each one's R3 score and R4 result.

Show `chosenBy` in the verification panel and in the Django `/sbcontrole/` tab, next to the CSV path.

## The safety rule

**A Blocked verdict on a CSV that Shadow picked itself is never silent about it.** Every such Blocked carries the operator message from D1: which CSV was picked, how (`chosenBy`), and what to do.

- A CSV chosen by the operator (`csvPath` at upload) is checked exactly as now.
- A CSV confirmed by R4 is checked as now. A Blocked from the full check still names the CSV and `chosenBy`.
- A CSV that R4 rejected (no content match) gives `Blocked / csv-content-mismatch` with the D1 message. The full check is not run on it, because its verdict on the wrong CSV would only add noise.
- A CSV picked by name or folder only, with R4 unavailable (for example the page reads time out), is verified. A Blocked verdict is **downgraded** to `Not checked / csv-unconfirmed`, with the would-be reasons kept in the report. Without content evidence there is nothing concrete to show the operator.

This rule is what keeps a wrong guess from looking like an unexplained broken job. The A20668 COMBI_VDP_2 verdict that changed between runs on 2026-12-04 shows why it matters.

## Decisions

**D1: a CSV picked with confidence by R0–R3 that R4 finds no match for. Decided 2026-12-08 (Mike): block, and give the operator a message with the explanation.**

Verdict: `Blocked`, reason code `csv-content-mismatch`. In Shadow this stays advisory like every Shadow verdict: the job and its download are not affected. Once the policy makes verdicts binding, it blocks.

The operator message must answer three questions:

1. **What was checked:** "This PDF does not match the CSV it was most likely made from."
2. **Which CSV, and why that one:** the path, `chosenBy`, and the name signals (for example "same VDP number 2, shared word BLAUW"). Plus the evidence: "0 of 14 sampled values from pages 1, 2 and 412 found in this CSV."
3. **What to do:** "Either the PDF was made from another CSV, or the PDF is wrong. Choose the right CSV to check again, or have prepress look at the PDF." Below the message, the other candidates are listed, each with its sample match.

Choosing a CSV from that list starts a new check with `chosenBy = operator`. A Blocked on an operator-chosen CSV is a normal Blocked.

Where the message appears: the verification panel (Sheetbuilder frontend), the Shadow entry in the Django `/sbcontrole/` tab, and the daily report under its own heading "CSV does not match PDF". There it is counted separately from Blocked verdicts on a confirmed CSV, so the noise from R0–R3 picks can be measured.

Why block instead of Not checked: a PDF that matches none of its candidates is exactly what this check is for. Either the wrong PDF or the wrong CSV is about to go to print, and that should not go unnoticed. The message keeps the operator from mistaking a wrong guess for a broken job.

**D2: the ignore-word list.** It lives in settings, so prepress can add words without a deploy. Default: `proef, proof, test`.

**D3: the zero-padded job number** (`A023129`). Proposed: try both forms (R0). Alternative: fix it at the source, in the NumGen / df_naar_csv naming.

## Changes

| File | Change |
|---|---|
| `Services/Verification/CsvLocator.cs` | Split into steps R0–R3, which return a candidate list with scores; `Locate` keeps its current result type plus `ChosenBy` and `Candidates` |
| `Services/Verification/CsvNameTokens.cs` (new) | R0 normalising and token splitting, pure functions |
| `Services/Verification/CsvContentMatcher.cs` (new) | R4: shape, sample and size checks over `IPageInspector` and `VerificationCsv` |
| `Services/Shadow/ShadowProcessor.cs` | Call R4 when there's more than one candidate or a name-picked CSV; apply the safety rule; `csv-content-mismatch` verdict with the D1 message; write `chosenBy` and `candidates` |
| Verification panel (frontend), report PDF | D1 message with the candidate list and "choose this CSV" (new check with `chosenBy = operator`); daily report heading "CSV does not match PDF" |
| `Services/Verification/VerificationOptions.cs` | `CsvIgnoreWords`, `ContentCheckMaxCandidates`, `ContentMatchThreshold` (0.8) |
| `Controllers/VerificationController.cs` | `locate` returns the scored candidates (R0–R3) |
| Report, panel, Django tab | Show `chosenBy` and the candidates |

## Testing

1. **Unit tests per step** on an in-memory `CermFs`, copying the real folder layouts in the table above. The 7 rows become 7 named test cases.
2. **R4 against the realjobs fixtures** (`~/PRODUCTION/SHEETBUILDER/realjobs-fixtures`), including the negative CSVs:
   - `neg-a20435-blauw-with-groen.csv` must **not** match the BLAUW PDF;
   - `neg-a06616-sibling-csv.csv` must not be picked over the right A06616 CSV.
3. **Safety rule and D1:**
   - A name-picked CSV that fails R4 ends as `Blocked / csv-content-mismatch`, with the message (CSV, `chosenBy`, sample evidence, other candidates). It never ends as a plain Blocked from the full check.
   - With R4 unavailable, a would-be Blocked is downgraded to `Not checked / csv-unconfirmed`.
   - Choosing another CSV from the message starts a new check with `chosenBy = operator`.
   - In Shadow the download stays available in every case.
4. **Acceptance:** run the 18 pilot PDFs again on the test server (`scratchpad/run_shadow.py`, uploads without a CSV) and compare with the 2026-12-08 baseline.
   - Expected: skips drop from 9 to at most 2 (A23556 without a CSV; possibly A06616 if the content doesn't decide).
   - A20668 COMBI is reported as `combined-pdf` when its PDF is on Cerm.
   - No Blocked on the good pilot jobs.
   - Every negative fixture CSV, offered as the only candidate, ends as `csv-content-mismatch`.

## Rollout

1. R0–R2 and R5 first. These are pure name and folder rules with low risk, and they fix 5 of the 9 skips.
2. Then R3, R4 and the safety rule, behind `Verification:ContentPickEnabled` (default on in Shadow).
3. The upload screen gets the R0–R3 suggestion at the same time as step 1, so operators and Shadow agree.
