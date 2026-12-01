using System.Text.Json;
using System.Text.RegularExpressions;

namespace AtsWatch;

public enum Ats { Greenhouse, Lever, Ashby }

public enum Remote { Unknown, Remote, Hybrid, Onsite }

/// <summary>One job posting, normalised across all three ATS platforms.</summary>
public sealed record Posting(
    string Company,
    Ats Ats,
    string Token,
    string ExternalId,
    string Title,
    string Location,
    Remote Remote,
    string Url,
    DateTimeOffset? PostedAt,
    string Country = "")
{
    /// <summary>Stable identity. ExternalId is unique within a board, so this is unique globally.</summary>
    public string Key => $"{Ats}:{Token}:{ExternalId}";
}

/// <summary>A board we poll. Token is the slug in the public board URL.</summary>
public sealed record Board(string Company, Ats Ats, string Token, string Vertical = "", string Notes = "")
{
    public static Board? ParseCsvLine(string line)
    {
        // Defensive: a stray BOM from a file saved by Excel or an older build would
        // otherwise end up glued to the front of the company name.
        line = line.TrimStart('﻿');
        var f = SplitCsv(line);
        if (f.Count < 3) return null;
        if (!Enum.TryParse<Ats>(f[1].Trim(), ignoreCase: true, out var ats)) return null;
        var token = f[2].Trim();
        if (token.Length == 0) return null;
        return new Board(
            f[0].Trim(), ats, token,
            f.Count > 3 ? f[3].Trim() : "",
            f.Count > 4 ? f[4].Trim() : "");
    }

    /// <summary>Minimal RFC-4180 reader: handles quoted fields and escaped quotes.</summary>
    public static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields;
    }

    public static string Escape(string? s)
    {
        s ??= "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n')
            ? "\"" + s.Replace("\"", "\"\"") + "\""
            : s;
    }
}

/// <summary>Filtering rules, loaded from config.json so they can be tuned without a rebuild.</summary>
public sealed class Config
{
    public List<string> TitleIncludes { get; set; } = new();
    public bool TitleRequiresSeniority { get; set; } = true;
    public List<string> SeniorityPatterns { get; set; } = new();
    public List<string> TitleExcludes { get; set; } = new();
    public bool RemoteOnly { get; set; } = true;
    public List<string> RemoteLocationPatterns { get; set; } = new();
    public List<string> OnsiteLocationPatterns { get; set; } = new();

    /// <summary>
    /// Location strings that say nothing either way — "United States", "North America",
    /// "Multiple Locations". A country with no city is the commonest way a Greenhouse board
    /// lists a fully remote US role, so these resolve to Unknown (kept) rather than Onsite
    /// (dropped). Anchor them with ^...$ or they will swallow real city rows.
    /// </summary>
    public List<string> AmbiguousLocationPatterns { get; set; } = new();

    /// <summary>
    /// Regexes against the location string that drop a posting outright. This is the only
    /// country filter Greenhouse allows, because it publishes no country field — a board
    /// will happily serve you "Remote | United Kingdom" and the remote signal is correct.
    /// Lever and Ashby are filtered by AllowedCountries instead, which is exact.
    /// </summary>
    public List<string> LocationExcludes { get; set; } = new();

    /// <summary>
    /// Countries to keep, matched case-insensitively against the whole field. Lever reports
    /// ISO-2 ("US"), Ashby reports a full name ("United States"), so list both spellings.
    /// A posting with no country value is never dropped by this — Greenhouse has none, and
    /// dropping those would discard most of the list. Empty list disables the check.
    /// </summary>
    public List<string> AllowedCountries { get; set; } = new();

    /// <summary>
    /// A posting older than this is flagged STALE in the console and carries its age in
    /// the digest. It is NOT dropped — that is your call. A req open eight or nine months
    /// is usually an evergreen pipeline listing, or filled and never closed, and either
    /// way it is a worse use of an afternoon than one posted last week.
    /// </summary>
    public int StaleAfterDays { get; set; } = 60;

    public int RequestDelayMs { get; set; } = 1100;
    public int MaxRetries { get; set; } = 4;

    private Regex[]? _inc, _sen, _exc, _rem, _ons, _amb, _locx;
    private HashSet<string>? _countries;
    private static Regex[] Build(List<string> pats) =>
        pats.Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Compiled)).ToArray();

    public static Config Load(string path)
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(path), opts)
                  ?? throw new InvalidOperationException($"could not parse {path}");
        cfg._inc = Build(cfg.TitleIncludes);
        cfg._sen = Build(cfg.SeniorityPatterns);
        cfg._exc = Build(cfg.TitleExcludes);
        cfg._rem = Build(cfg.RemoteLocationPatterns);
        cfg._ons = Build(cfg.OnsiteLocationPatterns);
        cfg._amb = Build(cfg.AmbiguousLocationPatterns);
        cfg._locx = Build(cfg.LocationExcludes);
        cfg._countries = new HashSet<string>(cfg.AllowedCountries, StringComparer.OrdinalIgnoreCase);
        return cfg;
    }

    public bool TitleMatches(string title)
    {
        if (_exc!.Any(r => r.IsMatch(title))) return false;
        if (!_inc!.Any(r => r.IsMatch(title))) return false;
        if (TitleRequiresSeniority && !_sen!.Any(r => r.IsMatch(title))) return false;
        return true;
    }

    /// <summary>
    /// Greenhouse exposes no remote flag, so for that platform this is all we have.
    /// Lever (workplaceType) and Ashby (isRemote) report it directly and are trusted first.
    /// </summary>
    public Remote InferRemote(string location)
    {
        if (string.IsNullOrWhiteSpace(location)) return Remote.Unknown;
        // Order matters. "Remote - Austin, TX (Hybrid)" is a hybrid role that says "remote",
        // so hybrid/onsite wins first; "Remote (United States)" must not fall through to
        // the ambiguous list and lose its clear signal.
        if (_ons!.Any(r => r.IsMatch(location))) return Remote.Hybrid;
        if (_rem!.Any(r => r.IsMatch(location))) return Remote.Remote;
        if (_amb!.Any(r => r.IsMatch(location))) return Remote.Unknown;
        return Remote.Onsite;
    }

    /// <summary>True when this posting is in a country you can actually work in.</summary>
    public bool CountryAllowed(Posting p)
    {
        if (_countries!.Count == 0) return true;
        if (p.Country.Length == 0) return true;        // Greenhouse: no field to judge by
        return _countries.Contains(p.Country.Trim());
    }

    public bool Keep(Posting p)
    {
        if (!TitleMatches(p.Title)) return false;
        // Both of these run before the remote check on purpose. A London or Bengaluru role
        // is often correctly flagged remote, so the remote test alone lets it straight
        // through — it is the right answer to the wrong question.
        if (_locx!.Any(r => r.IsMatch(p.Location))) return false;
        if (!CountryAllowed(p)) return false;
        if (!RemoteOnly) return true;
        // Unknown is kept deliberately: a missed remote role costs more than a wasted glance.
        return p.Remote is Remote.Remote or Remote.Unknown;
    }
}
