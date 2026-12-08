using System.Text;

namespace AtsWatch;

internal static class Enc
{
    /// <summary>
    /// UTF-8 with NO byte-order mark. Encoding.UTF8 emits one, and a BOM landing in the
    /// middle of companies.csv — which is exactly what happens when you append rows from
    /// discovered.csv — silently corrupts that row's first field.
    /// </summary>
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "watch";

        // --data is the one knob that matters for scheduling. Without it everything
        // defaults to the exe's own folder, which means a Debug run and a Release run
        // keep SEPARATE databases and SEPARATE copies of companies.csv — so a scheduled
        // task pointed at the Release exe re-seeds history and reports every posting as
        // new again, using whatever config was current the last time you built Release.
        // Point --data at the project folder and there is one source of truth.
        var dir = Arg(args, "--data") ?? AppContext.BaseDirectory;
        if (!Directory.Exists(dir)) { Console.Error.WriteLine($"--data folder not found: {dir}"); return 2; }

        var cfgPath = Arg(args, "--config") ?? Path.Combine(dir, "config.json");
        var dbPath = Arg(args, "--db") ?? Path.Combine(dir, "atswatch.db");

        if (!File.Exists(cfgPath)) { Console.Error.WriteLine($"missing config: {cfgPath}"); return 2; }
        var cfg = Config.Load(cfgPath);

        return cmd switch
        {
            "watch"    => await Watch(args, cfg, dir, dbPath),
            "discover" => await Discover(args, cfg, dir),
            _          => Usage()
        };
    }

    private static int Usage()
    {
        Console.WriteLine("""
            AtsWatch — polls company job boards directly and reports only what is new.

              watch     [--data DIR] [--companies companies.csv] [--out digest.csv]
                        [--db atswatch.db] [--config config.json] [--all]
              discover  [--data DIR] [--slugs slugs.txt] [--out discovered.csv]

            discover probes Greenhouse, Lever and Ashby for each slug and tells you which
            one a company uses. watch fetches every known board, filters, and diffs against
            history so you only ever read a posting once.

            --data sets the folder holding config.json, companies.csv, atswatch.db and the
            digests\ output folder. Defaults to the exe's folder. ALWAYS pass it from a
            scheduled task, pointed at the project folder, or Debug and Release runs will
            keep separate histories:

              AtsWatch.exe watch --data C:\Projects\AtsWatch
            """);
        return 1;
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    // ------------------------------------------------------------------ watch

    private static async Task<int> Watch(string[] args, Config cfg, string dir, string dbPath)
    {
        var companies = Arg(args, "--companies") ?? Path.Combine(dir, "companies.csv");
        var outPath = Arg(args, "--out") ?? Path.Combine(dir, "digests", $"digest-{DateTime.Now:yyyy-MM-dd}.csv");
        bool showAll = args.Contains("--all", StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(companies)) { Console.Error.WriteLine($"missing company list: {companies}"); return 2; }

        var boards = File.ReadAllLines(companies)
            .Skip(1)
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#'))
            .Select(Board.ParseCsvLine)
            .Where(b => b is not null)
            .Select(b => b!)
            .ToList();

        if (boards.Count == 0) { Console.Error.WriteLine("no usable rows in company list"); return 2; }

        var started = DateTimeOffset.Now;
        Console.WriteLine($"AtsWatch  {started:yyyy-MM-dd HH:mm}  —  {boards.Count} boards");

        using var client = new AtsClient(cfg);
        using var store = new Store(dbPath);
        bool first = store.IsFirstRun();

        var all = new List<Posting>();
        int fetched = 0, failed = 0;
        foreach (var b in boards)
        {
            var jobs = await client.FetchAsync(b);
            if (jobs.Count == 0) failed++;
            fetched += jobs.Count;
            var keep = jobs.Where(cfg.Keep).ToList();
            all.AddRange(keep);
            Console.WriteLine($"  {b.Company,-32} {b.Ats,-11} {jobs.Count,4} jobs  {keep.Count,3} match");
        }

        // Same role listed on two boards (rare, but happens with acquisitions) collapses here.
        var deduped = all
            .GroupBy(p => (p.Company, p.Title.Trim().ToLowerInvariant(), p.Location.Trim().ToLowerInvariant()))
            .Select(g => g.First())
            .ToList();

        var fresh = store.UpsertAndReturnNew(deduped, started);
        store.RecordRun(started, boards.Count, fetched, deduped.Count, fresh.Count);

        var report = showAll || first ? deduped : fresh;
        Console.WriteLine();
        if (first)
            Console.WriteLine($"first run — seeding history with all {deduped.Count} matches; from tomorrow you'll only see new ones");
        Console.WriteLine($"{fetched} postings fetched, {deduped.Count} match your filters, {fresh.Count} NEW"
                          + (failed > 0 ? $"  ({failed} board(s) returned nothing — check those tokens)" : ""));

        // A run that finds nothing new writes NO FILE. Two reasons, and the second is
        // the one that actually matters:
        //
        //   1. A header-only digest is noise. It has to be opened and deleted by hand,
        //      and after a quiet fortnight the folder is mostly empty files.
        //   2. WriteDigest ends in an unconditional File.WriteAllText. `report` is
        //      `fresh` unless --all is passed, and `fresh` is empty on any second run
        //      of the same day because the first run already upserted those rows. So
        //      running watch twice in one day USED TO OVERWRITE the morning's digest
        //      with a bare header, losing every posting it had found.
        //
        // Skipping the write fixes both. An existing digest for today is left alone.
        if (report.Count == 0)
        {
            Console.WriteLine("no new postings — no digest written"
                              + (File.Exists(outPath)
                                 ? $"  ({Path.GetFileName(outPath)} left untouched)"
                                 : ""));
        }
        else
        {
            WriteDigest(outPath, report.OrderByDescending(p => p.PostedAt ?? DateTimeOffset.MinValue).ToList());
            Console.WriteLine($"digest -> {outPath}");
        }

        // Freshest first. A req posted last week is worth an afternoon; one open since
        // January usually is not, so the age is shown rather than buried in the CSV.
        var ordered = report.OrderByDescending(p => p.PostedAt ?? DateTimeOffset.MinValue).Take(40).ToList();
        Console.WriteLine();
        foreach (var p in ordered)
        {
            var age = AgeDays(p);
            var tag = age is null ? "   ?" : $"{age,3}d";
            var mark = age > cfg.StaleAfterDays ? " STALE" : "      ";
            Console.WriteLine($"  {tag}{mark}  {p.Company,-22} {Trunc(p.Title, 44),-44} {Trunc(p.Location, 20),-20} {p.Url}");
        }
        if (report.Count > 40) Console.WriteLine($"  ... and {report.Count - 40} more in the CSV");

        var fresh_ = report.Count(p => AgeDays(p) is int a && a <= cfg.StaleAfterDays);
        if (report.Count > 0)
            Console.WriteLine($"\n  {fresh_} posted in the last {cfg.StaleAfterDays} days, "
                              + $"{report.Count - fresh_} older than that or undated");

        return 0;
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    /// <summary>Days since the posting went up, or null when the board published no date.</summary>
    private static int? AgeDays(Posting p) =>
        p.PostedAt is null ? null : (int)(DateTimeOffset.Now - p.PostedAt.Value).TotalDays;

    private static void WriteDigest(string path, List<Posting> rows)
    {
        // --out may name a digests\ folder that does not exist yet.
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        var sb = new StringBuilder();
        sb.AppendLine("company,title,location,remote,posted_at,age_days,ats,url");
        foreach (var p in rows)
            sb.AppendLine(string.Join(',',
                Board.Escape(p.Company), Board.Escape(p.Title), Board.Escape(p.Location),
                p.Remote, p.PostedAt?.ToString("yyyy-MM-dd") ?? "",
                AgeDays(p)?.ToString() ?? "", p.Ats, Board.Escape(p.Url)));
        File.WriteAllText(path, sb.ToString(), Enc.Utf8NoBom);
    }

    // --------------------------------------------------------------- discover

    private static async Task<int> Discover(string[] args, Config cfg, string dir)
    {
        var slugsPath = Arg(args, "--slugs") ?? Path.Combine(dir, "slugs.txt");
        var outPath = Arg(args, "--out") ?? Path.Combine(dir, "discovered.csv");
        if (!File.Exists(slugsPath)) { Console.Error.WriteLine($"missing slug list: {slugsPath}"); return 2; }

        var slugs = File.ReadAllLines(slugsPath)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0 && !s.StartsWith('#'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Console.WriteLine($"probing {slugs.Count} slugs across 3 platforms ({slugs.Count * 3} requests, ~{slugs.Count * 3 * cfg.RequestDelayMs / 1000}s)");
        using var client = new AtsClient(cfg);

        var sb = new StringBuilder();
        sb.AppendLine("company,ats,token,vertical,notes");
        int found = 0;
        foreach (var slug in slugs)
        {
            var hits = await client.ProbeAsync(slug);
            foreach (var (ats, n, name) in hits)
            {
                found++;
                // Greenhouse hands us the real display name; the others need you to type it.
                var company = name.Length > 0 ? name : slug;
                var note = n == 0
                    ? "EMPTY BOARD at discovery — probably stale, drop it"
                    : $"{n} jobs at discovery";
                if (name.Length == 0) note += "; CHECK NAME";
                sb.AppendLine($"{Board.Escape(company)},{ats},{Board.Escape(slug)},,{Board.Escape(note)}");
                Console.WriteLine($"  HIT  {slug,-24} {ats,-11} {n,4} jobs  {(name.Length > 0 ? name : "(name unresolved)")}");
            }
            if (hits.Count == 0) Console.WriteLine($"       {slug,-24} —");
            // A slug living on two platforms is usually two DIFFERENT companies, not one
            // company with two boards. "alloy" is Alloy (identity/fraud) on Greenhouse and
            // Alloy.ai (supply chain) on Lever. Check before you keep both.
            if (hits.Count(h => h.JobCount > 0) > 1)
                Console.WriteLine($"       ^^ \"{slug}\" hit {hits.Count} platforms — likely different companies sharing a slug; verify each");
        }

        File.WriteAllText(outPath, sb.ToString(), Enc.Utf8NoBom);
        Console.WriteLine($"\n{found} board(s) found -> {outPath}");
        Console.WriteLine("review it, fix the company names, then append the good rows to companies.csv");
        return 0;
    }
}
