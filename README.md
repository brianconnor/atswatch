# AtsWatch

Polls company job boards directly through the public Greenhouse, Lever and Ashby APIs,
filters for senior remote .NET roles, and reports **only what is new since the last run**.

The point is not that it finds postings no one else has. It is that you read each posting
exactly once, on the day it goes up, from companies you chose — instead of re-scanning four
job boards that recycle the same reqs behind staffing-firm reposts.

## The endpoints

All three are unauthenticated and unpaginated. One GET returns the whole board.

```
https://boards-api.greenhouse.io/v1/boards/{token}/jobs?content=false
https://api.lever.co/v0/postings/{token}?mode=json
https://api.ashbyhq.com/posting-api/job-board/{token}
```

The `token` is the slug in a company's public board URL — `job-boards.greenhouse.io/zinnia`
means the token is `zinnia`.

Remote detection differs by platform, and this matters more than it sounds:

| ATS        | remote signal                                                        | country signal                           | quality |
| ---------- | -------------------------------------------------------------------- | ---------------------------------------- | ------- |
| Lever      | `workplaceType` enum (`remote`/`hybrid`)                             | `country`, ISO-2 (`US`, `IN`, `ZA`)      | clean   |
| Ashby      | `workplaceType` (`Remote`/`Hybrid`/`OnSite`), `isRemote` as fallback | `address.postalAddress.addressCountry`   | clean   |
| Greenhouse | none — inferred from the location string                             | none — inferred from the location string | noisy   |

That Greenhouse gap is the same reason Built In's "remote" filter returns hybrid roles.
`Config.InferRemote` handles it with regexes you can tune in `config.json`, in this order:

1. `onsiteLocationPatterns` → **Hybrid**. First, deliberately: "Remote - Austin, TX (Hybrid)"
   is a hybrid role that happens to say "remote".
2. `remoteLocationPatterns` → **Remote**.
3. `ambiguousLocationPatterns` → **Unknown**, which `remoteOnly` keeps. A country with no
   city — "United States", "North America", "Multiple Locations" — is the commonest way a
   Greenhouse board lists a fully remote US role, and treating it as onsite silently
   discards exactly the postings you want. Anchor these with `^...$`.
4. Anything else → **Onsite**, dropped.

Country is a separate gate, and it is the one that does the most work. A London or
Bengaluru role is often _correctly_ flagged remote by the platform, so the remote test
alone waves it straight through — it is the right answer to the wrong question. Two rules
run before the remote check:

- `allowedCountries` — exact match against Lever's and Ashby's structured country field.
- `locationExcludes` — regexes against the location text, the only option on Greenhouse.

Watch the `locationExcludes` patterns for US collisions. `\bengland\b` was in there until
it turned out NetBrain posts `"New England | Remote"`, which is Massachusetts. `,\s*on\b`
catches `"Toronto, ON"` without touching `"Ontario, California"`.

## Build and first run

```powershell
dotnet build -c Release

# The curated lists are gitignored. Start from the shipped examples:
Copy-Item companies.example.csv companies.csv
Copy-Item slugs.example.txt slugs.txt

dotnet run -- discover --slugs slugs.txt --out discovered.csv
# review discovered.csv, fix any row tagged CHECK NAME, append the good rows to companies.csv
dotnet run -- watch
```

`companies.example.csv` ships with eight boards spanning all three platforms, enough to
show the schema and prove a `watch` run end to end. Curating the real list is the actual
work: `companies.csv` and `slugs.txt` are gitignored, because a target list is personal.
Edit the copies in the **project root**, not the ones in `bin\Debug\net8.0\` — the build
copies the project-root files over them on every run.

`discover` probes every slug against all three platforms. A 404 just means "not this ATS",
so guessing slugs costs nothing. ~3 requests per slug at 1.1s spacing — 100 slugs is about
six minutes.

`watch` seeds history on its first run (everything is "new" exactly once), then reports only
genuinely new postings on every run after. `--all` re-prints everything currently matching.

## Scheduling it

**Always pass `--data`.** Without it, paths default to the exe's own folder, so the Release
build keeps a different `atswatch.db` and a different `companies.csv` than your `dotnet run`
Debug runs — a scheduled task then re-seeds history, reports every posting as new, and does
it using whatever config was current the last time you built Release.

Point the task at `run-watch.ps1` rather than at the exe. It polls, then regenerates the
roundup (below), and it takes `--data` from its own location so there is no machine path
to keep in sync:

```powershell
$ps1 = "C:\Projects\AtsWatch\run-watch.ps1"
schtasks /Create /SC DAILY /ST 06:50 /TN "AtsWatch" `
  /TR "powershell -NoProfile -ExecutionPolicy Bypass -File '$ps1'"
```

The database sits at `C:\Projects\AtsWatch\atswatch.db`, shared with your manual runs — so
test with `dotnet run -- watch --data C:\Projects\AtsWatch` too, or you will be looking at
two different histories without realising it.

## Reading what it finds

A run that finds nothing new **writes no file**. A folder of header-only CSVs is noise, and
there is a sharper reason: `WriteDigest` overwrites unconditionally, so a second run on a day
that already produced a digest would otherwise replace that morning's rows with a bare header.

Digests that do get written land in `digests\digest-YYYY-MM-DD.csv`. Rather than opening each
one, merge them:

```powershell
py tools\roundup.py
```

That writes `digests\roundup.html` — every job across every digest still in the folder, newest
posting first, titles hyperlinked, with the source file on each row — and `roundup.csv` with the
same rows plus a `source_file` column. `run-watch.ps1` does this for you after each poll.

Two details that earn their keep. It globs `digest-*.csv` and never `*.csv`, because it writes
`roundup.csv` into that same folder and a wider glob would read its own output and double every
row. And `age_days` is **recomputed** from `posted_at` rather than copied, since the stored value
was only correct on the day its digest was written — which is how a req posted 867 days ago
stopped looking fresh inside its own file.

Then the routine is: open one page, follow the links worth following, delete the digests you have
finished with, and the next roundup reflects that. The folder is the state.

## Tuning

Everything lives in `config.json`, no rebuild needed:

- `titleIncludes` / `titleExcludes` — regexes against the job title
- `titleRequiresSeniority` — set `false` to widen beyond Senior/Staff/Principal/Lead/Architect
- `remoteOnly` — `Remote` and `Unknown` are kept, `Hybrid` and `Onsite` dropped.
  Unknown is deliberately kept: a missed remote role costs more than a wasted glance.
- `requestDelayMs` — 1100ms. Be polite; these are free, undocumented endpoints and the
  only thing that gets them locked down is people hammering them.

After editing `config.json`, run both test suites (see **Testing** below) before a live run.
A regex typo otherwise shows up as a quiet empty digest rather than an error.

## Field names — verified live 2026-10-12

All three were checked against real board responses (netbrain, smarsh/alloy, opengov).
These are observed, not documented:

- **Greenhouse** — `id` (number), `title`, `location.name`, `absolute_url`, `updated_at`,
  `first_published`, and `company_name` on every job. No remote flag, no country.
  Location arrives pipe-delimited: `"United States | Remote"`, `"Denver, CO | Remote"`,
  `"Toronto, ON | Hybrid"`, `"Boston, Massachusetts"`.
- **Lever** — `id`, `text` (the title), `categories.location`, `categories.allLocations`,
  `workplaceType`, `country` (ISO-2), `hostedUrl`, `createdAt` (epoch **milliseconds**).
  Location format: `"US - Remote"`, `"India - Bengaluru"`.
- **Ashby** — `id`, `title`, `location`, `isRemote`, `workplaceType`, `jobUrl`, `applyUrl`,
  `publishedAt`, `address.postalAddress.{addressCountry,addressRegion,addressLocality}`,
  `secondaryLocations`, `employmentType`, `department`, `team`.
  Location format: `"US | Illinois | Chicago"`.

The parsers still probe every field with `TryGetProperty` rather than binding to DTOs, so
if a platform renames something the column goes blank instead of taking the run down. If a
column empties out for a whole platform, that is the field name to fix in
`AtsClient.Parse*`.

Two things worth knowing about `discover`:

- Greenhouse hits come back with the **real company name** from `company_name`. Lever and
  Ashby publish no company name anywhere in the payload, so those rows are the slug and
  get tagged `CHECK NAME`.
- **A slug on two platforms is usually two different companies.** `alloy` is Alloy
  (identity/fraud fintech) on Greenhouse and Alloy.ai (supply-chain intelligence) on Lever.
  `discover` now warns when a slug hits more than one platform with jobs.

## What the first live run taught us (2026-10-12)

26 boards, 1,169 postings fetched, 22 matched. Of those 22, fifteen were Temporal (a Go
shop) and **not one was a .NET role**. Across all 1,169 there was exactly one — iCapital's
".NET Application and Solutions Architect", based in Colorado Springs / Salt Lake City /
Toronto, so not remote.

The instinct is to blame the filter. We checked instead: the filter was graded against
73 real (title, location) pairs pulled live off those boards, and it scored **13/13 recall
and 13/13 precision** after two small fixes. The 22 was an honest reading. Those companies
simply are not posting senior remote .NET work.

The lesson is about the target list, not the code. Vertical adjacency predicted
_relevance_ but not _availability_ — the regtech boards are small and mostly sales reqs,
and the fintech ones are NYC-onsite shops. The axis that matters is **remote-first and/or
a large .NET estate**, which selects completely different companies — tooling vendors whose
own product is .NET, and shops that are remote-first by charter. `slugs.example.txt` is
grouped on that axis.

### SQL Server roles (added 2026-10-12)

Database-side roles are in scope too — plenty of good .NET-adjacent roles carry no .NET in
the title at all. The include list had **no** `SQL`,
`Database` or `DBA` term, so 11 of 27 representative SQL Server titles were being dropped
silently: "Senior Database Engineer", "Senior SQL Server DBA", "Senior Database Architect",
"Lead Database Administrator" and more. Only the ones containing "Developer" survived, by
accident. Now 24 of 27 pass.

`\bSQL\b` is deliberately word-bounded: it matches `SQL Server` and `T-SQL` but **not**
`NoSQL`, `MySQL`, `PostgreSQL` or `GraphQL`, which are different databases. `MSSQL` is
listed separately because the word boundary excludes it.

The bare `Analyst` exclude was narrowed to the business-side forms (Business, Financial,
Product, Data, Marketing, Security, Operations, Research) so that it stops eating
"Senior Database Analyst".

Still dropped, and this is a judgement call rather than a bug: `Database Administrator` and
`SQL Server DBA` carry no seniority token, so `titleRequiresSeniority` rejects them. DBA
titles often omit "Senior" even for senior work. Set `titleRequiresSeniority` to `false` if
you would rather see them and filter by hand.

Two further filter fixes came out of the grading:

- `titleIncludes` missed bare `Staff Engineer` / `Senior Engineer` / `Sr. Staff Engineer`
  — Betterment's whole engineering ladder is titled that way. Added, along with
  `Developer`, which also catches "Lead Engineer".
- Widening the includes moved all the precision onto `titleExcludes`, so that list now
  carries the adjacent lanes (DevOps, SRE, Security, Network, Infrastructure, Data,
  ML/AI, Solutions/Support Engineer) and the stacks that are out of scope here (Rust, Go, Scala,
  Ruby, Python, Salesforce). **Java is deliberately absent** — ".NET / Java" is a real
  posting shape and excluding Java would throw those away.

## Testing

```powershell
py tools\regex_check.py   # 61 synthetic assertions: do the regexes do what they say
py tools\grade.py         # 99 REAL postings: is the filter actually any good
```

`regex_check.py` catches typos. `grade.py` is the one that matters — it scores recall and
precision against titles and locations copied off live boards, and prints every miss and
false positive by name. Re-run both after any `config.json` edit. When you see a digest row
that should not be there, or hear about a role the digest missed, add it to
`tools/real_titles.py` with the verdict you wanted; that is how the filter gets better
instead of just getting fiddled with.

## Known limits

- **Roman-numeral levels fall through.** "Software Engineer IV" is a senior role at plenty
  of companies, but it carries no Senior/Staff/Principal/Lead token so `titleRequiresSeniority`
  drops it. Adding `\bI{2,}V?\b|\bIV\b|\bV\b` to `seniorityPatterns` would also pull in
  "Engineer II", which is not what you want. Left alone deliberately.
- **The title filter is knowingly loose on stack.** `Software Engineer` is in
  `titleIncludes`, so "Senior Software Engineer (Java)" and "Senior Software Engineer,
  Golang" both survive. That is the right trade for now: a lot of .NET shops post
  stack-agnostic titles, and excluding `Java` would also kill "Senior .NET / Java Engineer".
  If the noise gets tiring, drop `Software Engineer` from `titleIncludes` and let
  `\.NET`/`dotnet`/`C#`/`Backend` carry it — you will lose some real ones.
- **Aggregators pollute the results.** `jobgether`, `bairesdev` and similar are brokers, not
  employers — a posting of theirs tells you nothing about who is actually hiring. Keep them
  out of `companies.csv`.
- **Greenhouse `?content=false`** keeps responses small. Flip to `true` if you want to grep
  descriptions for "C#" where the title does not say it — but note the content field is
  HTML-escaped and needs unescaping before parsing.
- This finds postings. It does not get you referred, which the evidence says matters more.
  Treat the digest as a trigger for "do I know anyone there", not as an application queue.
