# CLAUDE.md — AtsWatch

.NET 8 console app. Polls company job boards directly (Greenhouse, Lever, Ashby
public JSON APIs), filters postings against a regex config, diffs against SQLite
history, and writes a daily digest CSV of only what is new.

The point is to read each posting exactly once. Aggregators re-surface the same job
for weeks; this does not.

C# / .NET 8, `Nullable` and `ImplicitUsings` enabled, single dependency
(`Microsoft.Data.Sqlite`). Windows, PowerShell. Built in Visual Studio.

---

## How to run

```powershell
dotnet run -- watch --data C:\Projects\AtsWatch
dotnet run -- discover --data C:\Projects\AtsWatch --slugs slugs.txt --out discovered.csv

.\run-watch.ps1              # poll, then refresh the roundup — what the schedule runs
.\run-watch.ps1 -All         # same, but report every match rather than only new ones
py tools\roundup.py          # refresh the roundup on its own
```

**Always pass `--data C:\Projects\AtsWatch`.** This is the one real footgun in the
project and it is documented in `Program.cs`: without it, paths default to the exe's
own folder, so a Debug run and a Release run keep **separate databases and separate
copies of `companies.csv`**. A scheduled task pointed at the Release exe then
re-seeds history and reports every posting as new again, using whatever config was
current the last time Release was built.

`watch` is the default verb if none is given. `--all` shows everything rather than
only new rows. `discover` probes all three ATS platforms for each slug and reports
which one a company actually uses.

## Layout

```
Program.cs      entry point, verb dispatch, watch/discover orchestration
AtsClient.cs    board fetching and per-ATS JSON parsing
Models.cs       Board, Posting, Config, and the title/location matching logic
Store.cs        SQLite: postings table (dedupe key) + runs table (history)
config.json     THE FILTER. Regex include/exclude for titles and locations.
companies.csv   the boards to poll: company, ats, token, vertical, notes
atswatch.db     posting history. Deleting it makes everything look new again.
digests/        digest-YYYY-MM-DD.csv, one per run (+ the generated roundup)
tools/          calibration harness and roundup (Python) — see below
run-watch.ps1   poll + refresh the roundup; point the scheduled task at THIS
```

## Reading the digests

`watch` writes one digest per run, which is the right shape for the poller and the
wrong shape for a human. Two rules keep that folder usable.

**A run that finds nothing new writes NO FILE.** This is not only tidiness. Before
2026-12-08 `WriteDigest` ended in an unconditional `File.WriteAllText`, and `report`
is `fresh` unless `--all` is passed — so a SECOND run on a day that already produced
a digest overwrote the morning's rows with a bare header and lost them. The guard in
`Watch` now skips the write when `report.Count == 0` and leaves any existing file
alone. Do not "simplify" it back into an unconditional write.

**`tools/roundup.py` merges the folder into one page.**

```powershell
py tools\roundup.py                  # regenerate the page
.\run-watch.ps1 -RoundupOnly         # same, via the wrapper, skipping the 80s poll
```

Writes `digests\roundup.html` (every job, newest posting first, titles hyperlinked,
with the source file on each row) and `digests\roundup.csv` (the same rows plus a
`source_file` column, for Google Sheets). Both are regenerated from scratch on every
run, and `digests/` is already gitignored so neither ever travels with the repo.

The workflow it serves: read the page, follow the links, delete the digest files you
have finished with, re-run. **The folder is the state.** There is no database, no
"seen" flag, nothing to keep in sync.

**Nothing refreshes the roundup on its own.** `watch` knows nothing about Python, by
design, so the page goes stale two ways: new digests do not appear, and `age_days`
drifts by a day every day — which defeats the recomputation that is the column's
whole point. `run-watch.ps1` is the fix: it runs the poll and then the roundup, and
the scheduled task should point at it rather than at `AtsWatch.exe`. It derives its
paths from `$PSScriptRoot`, so there is no machine-specific path to keep in sync, and
it treats the roundup as a convenience — a missing `py` warns and still exits 0,
because a successful poll must not be reported as a failed scheduled task.

**It verifies by timestamp, not by exit code,** and that is not belt-and-braces. On
this machine `py` resolves to a Microsoft Store app execution alias under
`WindowsApps` — a zero-length reparse point. Called by name it works; called by
the absolute path `(Get-Command py).Source` returns, it does nothing and still
returns 0. An earlier wrapper resolved `.Source` and reported "refreshed" on three
consecutive runs without once writing the page. So: invoke the interpreter **by
name**, and prove the work happened by comparing `roundup.html`'s `LastWriteTimeUtc`
before and after. An exit code from a Store alias is not evidence.

Two things it does deliberately:

- **It globs `digest-*.csv`, never `*.csv`.** It writes `roundup.csv` into the same
  folder, so a `*.csv` glob would read its own output on the second run and double
  every row. If digest filenames ever change, change `DIGEST_GLOB` — do not widen it.
- **`age_days` is recomputed from `posted_at`, not copied.** The stored value was
  correct the day its digest was written and has drifted since; a req from the
  November file still claims its November age. The roundup shows the real age today,
  which is the number that decides whether a posting is worth an afternoon. It is
  also how the 2024-07-24 req in `digest-2026-11-19.csv` became visible as a req open
  for well over a year rather than one that looked fresh in its own file.

---

## config.json is never edited blind

This is the most important workflow in the repo. `config.json` holds ~24 title
include patterns, ~40 title excludes, plus location logic. A careless pattern either
floods the digest with noise or — much worse — silently filters out the exact role
you want to see, and you never learn it existed.

So there is a calibration harness:

- **`tools/real_titles.py`** — a labeled set of real `(title, location, want)` triples
  pulled live from the boards in `companies.csv`, concentrated at the decision
  boundary plus a sample of the noise the filter must reject. `want: True` means
  the row should be surfaced. Invented titles tell you whether a regex compiles; these
  tell you whether the filter is any good.
- **`tools/regex_check.py`** — ports `Config.TitleMatches` / `InferRemote` to Python
  so patterns can be exercised without a .NET SDK build. .NET and Python share
  identical semantics for every construct used here (`\b`, `\.`, `?`, `[]`).
- **`tools/grade.py`** — scores the current `config.json` against the calibration set.

**The required loop for any config.json change:**

```powershell
py tools\grade.py          # before
# edit config.json
py tools\grade.py          # after — compare false negatives and false positives
```

A change that adds a false negative is a regression even if it cleans up noise.
Report both numbers, not just the one that improved.

### Editing config.json mechanically

**Patterns are packed several per line.** Anchoring an edit on a single pattern
string fails; anchor on the full line. A previous attempt to insert after
`"Back-end",` did not match for exactly this reason.

Back up first (`config.json.bak-YYYYMMDD`) and report byte counts before and after.
Same for `companies.csv`.

### Exclude decisions (two pending, one resolved)

Each pending row currently blocks exactly one legitimate API-specialty title. These
are **human decisions** — present the tradeoff, don't resolve it:

| Exclude pattern | What it wrongly blocks | Status |
|---|---|---|
| `"Solutions? Engineer"` | Integration Solutions Engineer | Pending |
| `"Security"` (unanchored) | API Security Engineer | **Resolved 2026-12-01 — removed.** Bare `"Security"` was redundant as a noise filter: pure-security titles (Senior Security Engineer, Principal Security Engineer, Senior Cloud Security Engineer) match no `titleIncludes` pattern and are rejected anyway, and `"Security Analyst"` stays in the excludes. Removing it recovers API Security Engineer with no new false positives (grade.py: missed 3→2, false positives 0→0). `"Senior Security Engineer" @ Remote - US` (want False) was added to the calibration set to pin this. Caveat: pure-security titles are now rejected only by absence from `titleIncludes`, so a future broad include could let them through — grade.py will catch it. |
| `"Infrastructure"` | API Infrastructure Engineer | Pending |

---

## Hard rules

0. **Keep `run-watch.ps1` to 7-bit ASCII.** PowerShell 5.1 reads a BOM-less file as
   Windows-1252, not UTF-8. A UTF-8 em-dash arrives as three bytes whose last is
   `0x94` = U+201D, a right curly quote — and **PowerShell honours curly quotes as
   string delimiters**. On 2026-12-08 an em-dash inside a `Write-Warning` string
   terminated that string early, derailed the parse of everything after it, and the
   roundup step silently stopped running while the script still printed "refreshed".
   It cost four debugging rounds. Use `--` in any `.ps1` here, never an em-dash.
1. **Write CSV as UTF-8 with NO byte-order mark.** Use `Enc.Utf8NoBom` in
   `Program.cs`, never `Encoding.UTF8` — that one emits a BOM, and a BOM landing
   mid-file (which is what happens when appending rows from `discovered.csv` to
   `companies.csv`) silently corrupts that row's first field.
2. **These are public endpoints on other companies' infrastructure.** Respect
   `requestDelayMs` (1100) and `maxRetries` (4). Do not parallelize the fetch loop,
   do not lower the delay, do not add a retry storm.
3. **Never delete or rebuild `atswatch.db` casually.** It is the only thing
   preventing every posting from being reported as new. If a schema change is
   needed, migrate; don't drop.
4. **The maintainer decides which patterns go in the filter.** Propose, show the grade.py
   impact, and let him choose.

## Known characteristics of each ATS

Documented in `AtsClient.cs`; the summary matters when changing the parsers:

- **Greenhouse** — stamps every job with `company_name`, so the company name is
  recoverable from the payload. Publishes **neither a remote flag nor a country**;
  remote status has to be inferred from free-text location.
- **Lever** — the only one of the three with a clean enum: `remote | hybrid | on-site`.
  Uses epoch **milliseconds** for timestamps.
- **Ashby** — publishes no company name anywhere in the board payload, so the name
  must come from `companies.csv`.

Location inference is therefore unavoidably heuristic for two of three platforms.
That is why `ambiguousLocationPatterns` exists (`"United States"`, `"Global"`,
`"Multiple Locations"` and friends) — those are treated as needing a human look
rather than auto-rejected.

## Git: branch, then pull request

Public repo: https://github.com/brianconnor/atswatch. `main` is the published
history and tracks `origin/main`.

**Never commit straight to `main`.** Branch, make the change there, open a pull
request, merge. That holds even for a one-line fix and even though the maintainer is
the only reviewer — the PR diff is the record of what changed and why.

```powershell
git checkout -b fix/short-description
git add CLAUDE.md config.json
git commit -m "What changed and why"
git push -u origin fix/short-description
```

**Stage files by name. Never `git add -A`.** The curated inputs — `companies.csv`,
`slugs*.txt`, `discovered*.csv`, `JOB_SEARCH.txt` — are personal and gitignored for
that reason; `companies.example.csv` and `slugs.example.txt` ship in their place. A
blanket `git add -A` re-added `companies.csv` into a commit twice during the initial
publish, because the instruction to untrack it was sitting in a code comment instead
of in the executable steps. So: **when a new file holds anything personal, put its
`.gitignore` rule in place BEFORE staging anything**, and verify it with
`git check-ignore -v <file>`. That is the whole lesson from that incident.

**This repo squash-merges, so a merged branch's commits never appear in `main`.**
GitHub rewrites them into one new commit. Branching again from the old branch therefore
builds on a commit that is not in main's history, and the next pull request reports
"Can't automatically merge" because both sides add the same files from unrelated
commits. It happened twice on 2026-12-08 -- `chore/harvest-config-and-calibration-lane`
and then `fix/roundup-wrapper`. **After every merge, before branching again:**

```powershell
git checkout main
git pull
git branch -D <merged-branch>          # -d refuses: a squash merge is not an ancestor
git push origin --delete <merged-branch>
```

To recover a branch already built on the wrong base, rebuild it rather than rebase it:

```powershell
git fetch origin
git checkout -b <name>-2 origin/main
git checkout <old-commit> -- <the files>
```

**Agents: do not run git in this repo if your shell cannot delete files.** git
removes its own `.lock` files as it works, so `commit`, `pull` and `stash` leave
`.git/*.lock` behind on a no-delete mount, and every later git command then fails
with "File exists". Report the commands for the maintainer to run instead.
