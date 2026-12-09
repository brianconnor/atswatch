#!/usr/bin/env python3
r"""
Every job still sitting in digests\, on one page.

    py tools\roundup.py
    py tools\roundup.py --data C:\Projects\AtsWatch
    py tools\roundup.py --quiet

WHY THIS EXISTS

`watch` writes one digest per run, which is the right shape for the poller and the
wrong shape for reading. After a fortnight you have a folder of small CSVs and no
way to see what is in them without opening each one. This merges whatever is in the
folder RIGHT NOW into a single page and a single CSV, and then gets out of the way.

The workflow it is built for: read the page, follow the links you care about, delete
the digest files you have finished with, re-run this. The folder is the state. There
is no database, no "seen" flag and nothing to keep in sync -- delete a file and its
jobs are gone from the next roundup. That is the whole design.

WHAT IT READS

Only `digest-*.csv`. Deliberately NOT `*.csv`: this script writes `roundup.csv` into
the same folder, and a `*.csv` glob would eat its own output on the second run and
double every row. If digest filenames ever change, change DIGEST_GLOB -- do not
widen it.

TWO THINGS IT FIXES ON THE WAY THROUGH

  age_days is RECOMPUTED from posted_at. The value stored in a digest was correct on
  the day that digest was written and has been drifting ever since; a req from the
  19 November file still claims the age it had on 19 November. The roundup shows what
  the age actually is today, because that is the number that decides whether a
  posting is worth an afternoon.

  Duplicates are collapsed on URL. `watch` only reports new postings so this is rare,
  but a `--all` run or a company moving between ATS platforms can produce two rows
  for one job. The FIRST sighting wins, so a job stays attributed to the oldest file
  that mentions it -- delete that file and the next roundup re-attributes it to
  whichever file still has it.

Output is UTF-8 with NO byte-order mark, per hard rule 1 in CLAUDE.md.
"""

from __future__ import annotations

import argparse
import csv
import html
import sys
from datetime import date, datetime
from pathlib import Path

#: Input files. Never widen this to "*.csv" -- see the module docstring.
DIGEST_GLOB = "digest-*.csv"

OUT_HTML = "roundup.html"
OUT_CSV = "roundup.csv"

#: Digest column order, as WriteDigest in Program.cs emits it.
DIGEST_COLUMNS = ["company", "title", "location", "remote",
                  "posted_at", "age_days", "ats", "url"]

#: The roundup CSV adds where the row came from, so a row in Google Sheets can still
#: be traced back to the file you would delete to remove it.
CSV_COLUMNS = DIGEST_COLUMNS + ["source_file"]


def parse_date(value: str) -> date | None:
    """A digest's posted_at, or None when the board published no date."""
    value = (value or "").strip()
    if not value:
        return None
    try:
        return datetime.strptime(value[:10], "%Y-%m-%d").date()
    except ValueError:
        return None


def read_digests(folder: Path) -> tuple[list[dict], list[tuple[str, int]], int]:
    """Merge every digest in *folder*.

    Returns the deduped rows, a (filename, kept_count) list in filename order, and
    the number of duplicate rows collapsed.
    """
    today = date.today()
    seen: dict[str, dict] = {}
    per_file: dict[str, int] = {}
    duplicates = 0

    for path in sorted(folder.glob(DIGEST_GLOB)):
        per_file.setdefault(path.name, 0)
        with path.open(encoding="utf-8-sig", newline="") as fh:
            for raw in csv.DictReader(fh):
                url = (raw.get("url") or "").strip()
                if not url:
                    continue
                if url in seen:
                    duplicates += 1
                    continue
                posted = parse_date(raw.get("posted_at", ""))
                seen[url] = {
                    "company": (raw.get("company") or "").strip(),
                    "title": (raw.get("title") or "").strip(),
                    "location": (raw.get("location") or "").strip(),
                    "remote": (raw.get("remote") or "").strip(),
                    "posted_at": posted.isoformat() if posted else "",
                    # Recomputed, not copied -- the stored value is stale by design.
                    "age_days": str((today - posted).days) if posted else "",
                    "ats": (raw.get("ats") or "").strip(),
                    "url": url,
                    "source_file": path.name,
                    "_posted": posted,
                }
                per_file[path.name] += 1

    rows = sorted(
        seen.values(),
        key=lambda r: (r["_posted"] is not None, r["_posted"] or date.min, r["company"]),
        reverse=True,
    )
    files = [(name, per_file[name]) for name in sorted(per_file, reverse=True)]
    return rows, files, duplicates


def write_csv(path: Path, rows: list[dict]) -> None:
    # newline="" plus plain "utf-8" gives UTF-8 with no BOM. Never "utf-8-sig" here.
    with path.open("w", encoding="utf-8", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=CSV_COLUMNS, extrasaction="ignore")
        writer.writeheader()
        writer.writerows(rows)


def write_html(path: Path, rows: list[dict], files: list[tuple[str, int]],
               duplicates: int) -> None:
    e = html.escape
    generated = datetime.now().strftime("%Y-%m-%d %H:%M")

    dated = [r for r in rows if r["_posted"]]
    span = ""
    if dated:
        span = (f"{min(r['_posted'] for r in dated).isoformat()} to "
                f"{max(r['_posted'] for r in dated).isoformat()}")

    file_rows = "\n".join(
        f"<tr><td class='mono'>{e(name)}</td><td class='num'>{count}</td></tr>"
        for name, count in files
    ) or "<tr><td colspan='2' class='empty'>no digest files</td></tr>"

    job_rows = []
    for r in rows:
        age = r["age_days"]
        age_cell = f"{age}d" if age else "&mdash;"
        job_rows.append(
            "<tr>"
            f"<td class='num age'>{age_cell}</td>"
            f"<td class='mono'>{e(r['posted_at']) or '&mdash;'}</td>"
            f"<td>{e(r['company'])}</td>"
            f"<td class='title'><a href='{e(r['url'])}' target='_blank' "
            f"rel='noopener noreferrer'>{e(r['title'])}</a></td>"
            f"<td class='loc'>{e(r['location'])}</td>"
            f"<td class='mono'>{e(r['remote'])}</td>"
            f"<td class='mono'>{e(r['ats'])}</td>"
            f"<td class='mono src'>{e(r['source_file'])}</td>"
            "</tr>"
        )
    body_rows = "\n".join(job_rows) or (
        "<tr><td colspan='8' class='empty'>No jobs. Either every digest has been "
        "cleared, or watch has not found anything new yet.</td></tr>")

    dup_note = (f" &middot; {duplicates} duplicate row"
                f"{'' if duplicates == 1 else 's'} collapsed") if duplicates else ""

    doc = f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>AtsWatch roundup</title>
<style>
  :root {{
    --bg:#fbfcfd; --card:#fff; --sunken:#f1f5f8; --fg:#16202b; --muted:#5c6b7a;
    --faint:#8392a1; --rule:#dde5eb; --firm:#c3d0da; --accent:#0b6d70;
    color-scheme: light;
  }}
  @media (prefers-color-scheme: dark) {{
    :root {{
      --bg:#0f151a; --card:#161e25; --sunken:#1b252e; --fg:#dde6ed; --muted:#9aaab8;
      --faint:#6e8090; --rule:#26323d; --firm:#384654; --accent:#4ec9c4;
      color-scheme: dark;
    }}
  }}
  * {{ box-sizing: border-box; }}
  body {{
    margin:0; background:var(--bg); color:var(--fg); line-height:1.5;
    font:15px/1.5 "Segoe UI", system-ui, -apple-system, sans-serif;
    padding: 2rem max(16px, env(safe-area-inset-right,0px)) 4rem
             max(16px, env(safe-area-inset-left,0px));
  }}
  .wrap {{ max-width: 1240px; margin: 0 auto; }}
  h1 {{ font-size:1.6rem; margin:0 0 .3rem; letter-spacing:-.02em; }}
  .meta {{ color:var(--faint); font-size:.82rem; margin:0 0 1.8rem;
           font-family: Consolas, "SF Mono", monospace; }}
  h2 {{ font-size:.72rem; letter-spacing:.11em; text-transform:uppercase;
        color:var(--faint); margin:2rem 0 .6rem; font-weight:600;
        font-family: Consolas, "SF Mono", monospace; }}
  .files {{ max-width:460px; }}
  .hint {{ color:var(--muted); font-size:.85rem; margin:.6rem 0 0; max-width:62ch; }}
  .scroll {{ overflow-x:auto; border:1px solid var(--rule); border-radius:6px;
             background:var(--card); }}
  table {{ border-collapse:collapse; width:100%; font-size:.875rem; }}
  th {{ text-align:left; background:var(--sunken); color:var(--faint);
        font-family: Consolas, "SF Mono", monospace; font-size:.68rem;
        letter-spacing:.08em; text-transform:uppercase; font-weight:600;
        padding:.55rem .8rem; border-bottom:1px solid var(--firm);
        position:sticky; top:0; white-space:nowrap; }}
  td {{ padding:.5rem .8rem; border-bottom:1px solid var(--rule);
        vertical-align:top; }}
  tr:last-child td {{ border-bottom:none; }}
  tr:hover td {{ background:var(--sunken); }}
  .mono {{ font-family: Consolas, "SF Mono", monospace; font-size:.8rem;
           white-space:nowrap; color:var(--muted); }}
  .num {{ text-align:right; font-variant-numeric:tabular-nums;
          font-family: Consolas, "SF Mono", monospace; font-size:.8rem;
          white-space:nowrap; }}
  .age {{ color:var(--muted); }}
  .title {{ min-width:19rem; }}
  .title a {{ color:var(--accent); text-decoration:none; font-weight:500; }}
  .title a:hover {{ text-decoration:underline; }}
  .loc {{ color:var(--muted); min-width:11rem; }}
  .src {{ color:var(--faint); font-size:.75rem; }}
  .empty {{ color:var(--faint); text-align:center; padding:2rem; font-style:italic; }}
  a:focus-visible {{ outline:2px solid var(--accent); outline-offset:2px; }}
</style>
</head>
<body>
<div class="wrap">
  <h1>AtsWatch roundup</h1>
  <p class="meta">{len(rows)} job{'' if len(rows) == 1 else 's'} across
     {len(files)} digest file{'' if len(files) == 1 else 's'}{dup_note}<br>
     {('posted ' + e(span) + ' &middot; ') if span else ''}generated {generated}</p>

  <h2>Source files</h2>
  <div class="scroll files">
    <table>
      <thead><tr><th>file</th><th class="num">jobs</th></tr></thead>
      <tbody>
{file_rows}
      </tbody>
    </table>
  </div>
  <p class="hint">Delete a file from <code>digests\\</code> once you have worked
     through its jobs, then re-run <code>py tools\\roundup.py</code>. The folder is
     the state &mdash; nothing else tracks what you have read.</p>

  <h2>All jobs &mdash; newest posting first</h2>
  <div class="scroll">
    <table>
      <thead>
        <tr><th class="num">age</th><th>posted</th><th>company</th><th>title</th>
            <th>location</th><th>remote</th><th>ats</th><th>source</th></tr>
      </thead>
      <tbody>
{body_rows}
      </tbody>
    </table>
  </div>
</div>
</body>
</html>
"""
    path.write_text(doc, encoding="utf-8", newline="")


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--data", default=None,
                    help="project folder holding digests\\ (default: the repo root)")
    ap.add_argument("--digests", default=None,
                    help="digest folder directly, overriding --data")
    ap.add_argument("--quiet", action="store_true",
                    help="write the files and print nothing but the paths")
    a = ap.parse_args(argv)

    if a.digests:
        folder = Path(a.digests)
    else:
        root = Path(a.data) if a.data else Path(__file__).resolve().parent.parent
        folder = root / "digests"

    if not folder.is_dir():
        print(f"no such folder: {folder}", file=sys.stderr)
        return 2

    rows, files, duplicates = read_digests(folder)

    html_path = folder / OUT_HTML
    csv_path = folder / OUT_CSV
    write_csv(csv_path, rows)
    write_html(html_path, rows, files, duplicates)

    if a.quiet:
        print(html_path)
        print(csv_path)
        return 0

    print(f"{len(rows)} job(s) across {len(files)} digest file(s)"
          + (f", {duplicates} duplicate(s) collapsed" if duplicates else ""))
    for name, count in files:
        print(f"  {name:<28}{count:>4}")
    print()
    print(f"  {html_path}  ({html_path.stat().st_size:,} bytes)")
    print(f"  {csv_path}  ({csv_path.stat().st_size:,} bytes)")
    if rows:
        print()
        print("  newest:")
        for r in rows[:5]:
            age = f"{r['age_days']}d" if r["age_days"] else "  ?"
            print(f"    {age:>5}  {r['company'][:20]:<20} {r['title'][:46]}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
