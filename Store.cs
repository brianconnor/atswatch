using Microsoft.Data.Sqlite;

namespace AtsWatch;

/// <summary>
/// SQLite history. The only thing that matters here is FirstSeen: a posting is "new"
/// the first run it appears, and never again. That is what turns four noisy job boards
/// into a thirty-second morning read.
/// </summary>
public sealed class Store : IDisposable
{
    private readonly SqliteConnection _db;

    public Store(string path)
    {
        _db = new SqliteConnection($"Data Source={path}");
        _db.Open();
        Exec("""
            CREATE TABLE IF NOT EXISTS postings (
                key        TEXT PRIMARY KEY,
                company    TEXT NOT NULL,
                ats        TEXT NOT NULL,
                token      TEXT NOT NULL,
                title      TEXT NOT NULL,
                location   TEXT NOT NULL,
                remote     TEXT NOT NULL,
                url        TEXT NOT NULL,
                posted_at  TEXT,
                first_seen TEXT NOT NULL,
                last_seen  TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_first_seen ON postings(first_seen);
            CREATE TABLE IF NOT EXISTS runs (
                started_at TEXT PRIMARY KEY,
                boards     INTEGER NOT NULL,
                fetched    INTEGER NOT NULL,
                kept       INTEGER NOT NULL,
                new_count  INTEGER NOT NULL
            );
            """);
    }

    private void Exec(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Upserts every posting; returns only the ones never seen before.</summary>
    public List<Posting> UpsertAndReturnNew(IEnumerable<Posting> postings, DateTimeOffset now)
    {
        var fresh = new List<Posting>();
        var stamp = now.ToString("O");
        using var tx = _db.BeginTransaction();

        using var sel = _db.CreateCommand();
        sel.Transaction = tx;
        sel.CommandText = "SELECT 1 FROM postings WHERE key = $k";
        var selK = sel.CreateParameter(); selK.ParameterName = "$k"; sel.Parameters.Add(selK);

        using var ins = _db.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO postings (key, company, ats, token, title, location, remote, url, posted_at, first_seen, last_seen)
            VALUES ($k, $c, $a, $tk, $t, $l, $r, $u, $p, $f, $f)
            ON CONFLICT(key) DO UPDATE SET last_seen = $f, title = $t, location = $l, remote = $r, url = $u;
            """;
        foreach (var n in new[] { "$k", "$c", "$a", "$tk", "$t", "$l", "$r", "$u", "$p", "$f" })
        {
            var p = ins.CreateParameter(); p.ParameterName = n; ins.Parameters.Add(p);
        }

        foreach (var p in postings)
        {
            selK.Value = p.Key;
            bool existed = sel.ExecuteScalar() is not null;

            ins.Parameters["$k"].Value = p.Key;
            ins.Parameters["$c"].Value = p.Company;
            ins.Parameters["$a"].Value = p.Ats.ToString();
            ins.Parameters["$tk"].Value = p.Token;
            ins.Parameters["$t"].Value = p.Title;
            ins.Parameters["$l"].Value = p.Location;
            ins.Parameters["$r"].Value = p.Remote.ToString();
            ins.Parameters["$u"].Value = p.Url;
            ins.Parameters["$p"].Value = (object?)p.PostedAt?.ToString("O") ?? DBNull.Value;
            ins.Parameters["$f"].Value = stamp;
            ins.ExecuteNonQuery();

            if (!existed) fresh.Add(p);
        }

        tx.Commit();
        return fresh;
    }

    public void RecordRun(DateTimeOffset started, int boards, int fetched, int kept, int newCount)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO runs VALUES ($s, $b, $f, $k, $n)";
        cmd.Parameters.AddWithValue("$s", started.ToString("O"));
        cmd.Parameters.AddWithValue("$b", boards);
        cmd.Parameters.AddWithValue("$f", fetched);
        cmd.Parameters.AddWithValue("$k", kept);
        cmd.Parameters.AddWithValue("$n", newCount);
        cmd.ExecuteNonQuery();
    }

    public bool IsFirstRun()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM runs";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) == 0;
    }

    public void Dispose() => _db.Dispose();
}
