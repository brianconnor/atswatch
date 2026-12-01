using System.Net;
using System.Text.Json;

namespace AtsWatch;

/// <summary>
/// Fetches public job-board JSON from Greenhouse, Lever and Ashby.
///
/// All three are unauthenticated and unpaginated: one GET returns the whole board.
/// Parsing is deliberately defensive — every field is probed with TryGetProperty rather
/// than bound to a DTO, so a renamed or missing field degrades to a blank value instead
/// of throwing and killing the run. Verify the field names on your first live run.
/// </summary>
public sealed class AtsClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Config _cfg;
    private DateTimeOffset _nextAllowed = DateTimeOffset.MinValue;

    public AtsClient(Config cfg)
    {
        _cfg = cfg;
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        { Timeout = TimeSpan.FromSeconds(45) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AtsWatch/1.0 (personal job search)");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public static string Url(Ats ats, string token) => ats switch
    {
        Ats.Greenhouse => $"https://boards-api.greenhouse.io/v1/boards/{token}/jobs?content=false",
        Ats.Lever      => $"https://api.lever.co/v0/postings/{token}?mode=json",
        Ats.Ashby      => $"https://api.ashbyhq.com/posting-api/job-board/{token}",
        _ => throw new ArgumentOutOfRangeException(nameof(ats))
    };

    /// <summary>Politely paced GET with exponential backoff on 429/5xx. Returns null on a hard failure.</summary>
    private async Task<string?> GetAsync(string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt <= _cfg.MaxRetries; attempt++)
        {
            var wait = _nextAllowed - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _nextAllowed = DateTimeOffset.UtcNow.AddMilliseconds(_cfg.RequestDelayMs);

            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if (resp.IsSuccessStatusCode)
                    return await resp.Content.ReadAsStringAsync(ct);

                // 404 means "this company does not use this ATS" — a normal answer during discovery.
                if (resp.StatusCode == HttpStatusCode.NotFound) return null;

                bool retryable = (int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500;
                if (!retryable || attempt == _cfg.MaxRetries) return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;                      // a real cancel should stop the run
            }
            catch (Exception ex)
            {
                // Timeouts and transport faults are expected against free public endpoints.
                // On the last attempt give up quietly rather than taking the whole run down.
                if (attempt == _cfg.MaxRetries)
                {
                    Console.Error.WriteLine($"  !! {url}: {ex.GetType().Name} — giving up");
                    return null;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
        }
        return null;
    }

    public async Task<IReadOnlyList<Posting>> FetchAsync(Board board, CancellationToken ct = default)
    {
        var body = await GetAsync(Url(board.Ats, board.Token), ct);
        if (body is null) return Array.Empty<Posting>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            return board.Ats switch
            {
                Ats.Greenhouse => ParseGreenhouse(doc.RootElement, board),
                Ats.Lever      => ParseLever(doc.RootElement, board),
                Ats.Ashby      => ParseAshby(doc.RootElement, board),
                _ => Array.Empty<Posting>()
            };
        }
        catch (JsonException)
        {
            Console.Error.WriteLine($"  !! {board.Company} ({board.Ats}/{board.Token}): response was not valid JSON");
            return Array.Empty<Posting>();
        }
    }

    /// <summary>
    /// Probe all three platforms for a slug. Used by the discover command.
    ///
    /// Name resolution: Greenhouse stamps every job with "company_name", so for that
    /// platform the real display name comes back for free and you never hand-type it.
    /// Lever and Ashby publish no company name anywhere in the board payload, so those
    /// come back empty and you fill them in yourself.
    /// </summary>
    public async Task<List<(Ats Ats, int JobCount, string Name)>> ProbeAsync(string slug, CancellationToken ct = default)
    {
        var hits = new List<(Ats, int, string)>();
        foreach (var ats in new[] { Ats.Greenhouse, Ats.Lever, Ats.Ashby })
        {
            var body = await GetAsync(Url(ats, slug), ct);
            if (body is null) continue;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                int n = -1;
                string name = "";

                switch (ats)
                {
                    case Ats.Greenhouse:
                        if (root.TryGetProperty("jobs", out var gj) && gj.ValueKind == JsonValueKind.Array)
                        {
                            n = gj.GetArrayLength();
                            if (n > 0) name = Str(gj[0], "company_name");
                        }
                        break;
                    case Ats.Lever:
                        if (root.ValueKind == JsonValueKind.Array) n = root.GetArrayLength();
                        break;
                    case Ats.Ashby:
                        if (root.TryGetProperty("jobs", out var aj) && aj.ValueKind == JsonValueKind.Array)
                            n = aj.GetArrayLength();
                        break;
                }

                if (n >= 0) hits.Add((ats, n, name));
            }
            catch (JsonException) { /* not this ATS */ }
        }
        return hits;
    }

    // ---------- parsers ----------

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    private static DateTimeOffset? Date(JsonElement e, params string[] names)
    {
        foreach (var n in names)
        {
            if (!e.TryGetProperty(n, out var v)) continue;
            if (v.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(v.GetString(), out var d)) return d;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms))
                return DateTimeOffset.FromUnixTimeMilliseconds(ms);   // Lever uses epoch millis
        }
        return null;
    }

    private List<Posting> ParseGreenhouse(JsonElement root, Board b)
    {
        var list = new List<Posting>();
        if (!root.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array) return list;
        foreach (var j in jobs.EnumerateArray())
        {
            var id = j.TryGetProperty("id", out var idv)
                ? (idv.ValueKind == JsonValueKind.Number ? idv.GetInt64().ToString() : idv.GetString() ?? "")
                : "";
            var loc = j.TryGetProperty("location", out var lo) && lo.ValueKind == JsonValueKind.Object
                ? Str(lo, "name") : "";
            // Greenhouse publishes neither a remote flag nor a country — the location text
            // is the only signal for both. Verified live: location strings arrive as
            // "United States | Remote", "Denver, CO | Remote", "Toronto, ON | Hybrid".
            list.Add(new Posting(b.Company, Ats.Greenhouse, b.Token, id,
                Str(j, "title"), loc, _cfg.InferRemote(loc),
                Str(j, "absolute_url"), Date(j, "updated_at", "first_published")));
        }
        return list;
    }

    private List<Posting> ParseLever(JsonElement root, Board b)
    {
        var list = new List<Posting>();
        if (root.ValueKind != JsonValueKind.Array) return list;
        foreach (var j in root.EnumerateArray())
        {
            var loc = j.TryGetProperty("categories", out var cat) && cat.ValueKind == JsonValueKind.Object
                ? Str(cat, "location") : "";
            // Lever is the only one of the three with a clean enum: remote | hybrid | on-site.
            var remote = Str(j, "workplaceType").ToLowerInvariant() switch
            {
                "remote" => Remote.Remote,
                "hybrid" => Remote.Hybrid,
                "onsite" or "on-site" => Remote.Onsite,
                _ => _cfg.InferRemote(loc)
            };
            // Verified live: "country" is ISO-2 ("US", "IN", "ZA"). Smarsh carries a
            // "South Africa - Remote" posting with workplaceType "remote", which is why
            // the country field matters and the remote flag alone is not enough.
            list.Add(new Posting(b.Company, Ats.Lever, b.Token, Str(j, "id"),
                Str(j, "text"), loc, remote,
                Str(j, "hostedUrl"), Date(j, "createdAt"), Str(j, "country")));
        }
        return list;
    }

    private List<Posting> ParseAshby(JsonElement root, Board b)
    {
        var list = new List<Posting>();
        if (!root.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array) return list;
        foreach (var j in jobs.EnumerateArray())
        {
            var loc = Str(j, "location");

            // Ashby publishes BOTH isRemote and workplaceType. workplaceType is strictly
            // better — "OnSite" / "Remote" / "Hybrid" — because isRemote collapses hybrid
            // into false. Prefer it and keep isRemote as the fallback.
            var remote = Str(j, "workplaceType").ToLowerInvariant() switch
            {
                "remote" => Remote.Remote,
                "hybrid" => Remote.Hybrid,
                "onsite" or "on-site" => Remote.Onsite,
                _ => j.TryGetProperty("isRemote", out var ir) && ir.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? (ir.GetBoolean() ? Remote.Remote : Remote.Onsite)
                        : _cfg.InferRemote(loc)
            };

            // address.postalAddress.addressCountry, a full name ("United States").
            var country = "";
            if (j.TryGetProperty("address", out var addr) && addr.ValueKind == JsonValueKind.Object &&
                addr.TryGetProperty("postalAddress", out var pa) && pa.ValueKind == JsonValueKind.Object)
                country = Str(pa, "addressCountry");

            var url = Str(j, "jobUrl");
            if (url.Length == 0) url = Str(j, "applyUrl");
            list.Add(new Posting(b.Company, Ats.Ashby, b.Token, Str(j, "id"),
                Str(j, "title"), loc, remote, url, Date(j, "publishedAt", "updatedAt"), country));
        }
        return list;
    }

    public void Dispose() => _http.Dispose();
}
