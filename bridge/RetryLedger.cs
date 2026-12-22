using System.Security.Cryptography;

internal sealed record RetryFailure(string Fingerprint, string Issue, int Attempts, long? NextAt);

internal sealed partial class Ledger
{
    private int[] missing = [], unavailable = [], timeout = [], discovery = [];

    private static int[] Schedule(string name, params int[] defaults)
    {
        var value = Environment.GetEnvironmentVariable("OLK15_RETRY_" + name);
        if (value == null) return defaults;
        var parts = value.Split(',');
        if (parts.Length > 10) throw new InvalidDataException("Too many retry delays");
        var delays = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], out delays[i]) || delays[i] is < 1 or > 604800 ||
                i > 0 && delays[i] < delays[i-1]) throw new InvalidDataException("Invalid retry delay");
        return delays;
    }

    internal void InitRetries()
    {
        missing = Schedule("MISSING", 300, 1800, 7200, 86400);
        unavailable = Schedule("UNAVAILABLE", 5, 15, 60, 300);
        timeout = Schedule("TIMEOUT", 10, 60, 300, 1800);
        discovery = Schedule("DISCOVERY", 2, 5, 15, 30);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS retries(uid INTEGER PRIMARY KEY, fingerprint TEXT, issue TEXT,
              attempts INTEGER, first_at INTEGER, last_at INTEGER, next_at INTEGER);
            CREATE INDEX IF NOT EXISTS retries_due ON retries(next_at,uid) WHERE next_at IS NOT NULL
            """;
        cmd.ExecuteNonQuery();
    }

    internal RetryFailure? Failure(uint uid)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT fingerprint,issue,attempts,next_at FROM retries WHERE uid=$uid";
        cmd.Parameters.AddWithValue("$uid", (long)uid);
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2),
            rows.IsDBNull(3) ? null : rows.GetInt64(3)) : null;
    }

    internal RetryFailure Fail(uint uid, string fingerprint, string issue, long now)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT fingerprint,attempts,issue FROM retries WHERE uid=$uid";
        cmd.Parameters.AddWithValue("$uid", (long)uid);
        int attempts = 1;
        using (var rows = cmd.ExecuteReader())
        {
            if (rows.Read()) attempts = rows.GetString(0) == fingerprint && rows.GetString(2) == issue ? checked(rows.GetInt32(1) + 1) : 1;
        }
        int[] delays = issue switch
        {
            "MissingPart" or "MissingFile" or "NoSource" or "AmbiguousBlock" => missing,
            "Inaccessible" or "Unavailable" => unavailable,
            "Discovery" => discovery,
            "Timeout" => timeout,
            _ => []
        };
        long? nextAt = delays.Length == 0 ? null : now + Math.Max(1,
            (delays[Math.Min(attempts, delays.Length) - 1] * RandomNumberGenerator.GetInt32(80, 121) + 50) / 100);
        cmd.CommandText = """
            INSERT INTO retries(uid,fingerprint,issue,attempts,first_at,last_at,next_at)
              VALUES($uid,$fingerprint,$issue,$attempts,$now,$now,$next)
            ON CONFLICT(uid) DO UPDATE SET fingerprint=excluded.fingerprint,issue=excluded.issue,
              attempts=excluded.attempts,last_at=excluded.last_at,next_at=excluded.next_at,
              first_at=CASE WHEN retries.fingerprint=excluded.fingerprint THEN retries.first_at ELSE excluded.first_at END
            """;
        cmd.Parameters.AddWithValue("$fingerprint", fingerprint);
        cmd.Parameters.AddWithValue("$issue", issue);
        cmd.Parameters.AddWithValue("$attempts", attempts);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$next", (object?)nextAt ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return new(fingerprint, issue, attempts, nextAt);
    }

    // A deferred mapping must yield the queue without losing its retry history.
    internal void PostponeRetry(uint uid, long next)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE retries SET next_at=$next WHERE uid=$uid AND next_at IS NOT NULL";
        cmd.Parameters.AddWithValue("$uid", (long)uid);
        cmd.Parameters.AddWithValue("$next", next);
        cmd.ExecuteNonQuery();
    }

    internal void ClearFailure(uint uid)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM retries WHERE uid=$uid";
        cmd.Parameters.AddWithValue("$uid", (long)uid);
        cmd.ExecuteNonQuery();
    }

    internal HashSet<long> FailedRecords()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT i.record FROM retries r JOIN items i ON i.uid=r.uid WHERE i.active=1";
        using var rows = cmd.ExecuteReader();
        HashSet<long> ids = [];
        while (rows.Read()) ids.Add(rows.GetInt64(0));
        return ids;
    }

    internal string RetryPrefix(string policy) => $"{typeof(Mailbox).Module.ModuleVersionId}/{policy}/";

    // Run inside publication so a crash cannot strand a repaired message behind an old UID.
    private void ReconcileRetries(Microsoft.Data.Sqlite.SqliteTransaction tx, string policy)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO retries(uid,fingerprint,issue,attempts,first_at,last_at,next_at)
              SELECT current.uid,'','Changed',0,$now,$now,0 FROM retries r
              JOIN items old ON old.uid=r.uid AND old.active=0
              JOIN items current ON current.record=old.record AND current.active=1;
            DELETE FROM retries WHERE NOT EXISTS(SELECT 1 FROM items WHERE uid=retries.uid AND active=1);
            UPDATE retries SET next_at=0 WHERE fingerprint<>'' AND instr(fingerprint,$prefix)<>1;
            """;
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$prefix", RetryPrefix(policy));
        cmd.ExecuteNonQuery();
    }

    internal uint? DueRetry(long now)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT r.uid FROM retries r JOIN items i ON i.uid=r.uid AND i.active=1
            WHERE r.next_at IS NOT NULL AND r.next_at<=$now ORDER BY r.next_at,r.uid LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$now", now);
        return cmd.ExecuteScalar() is long uid ? checked((uint)uid) : null;
    }

    internal string RetryStats(long now)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT count(*),
              coalesce(sum(CASE WHEN r.uid IS NULL AND i.digest<>'' THEN 1 ELSE 0 END),0),
              coalesce(sum(CASE WHEN (r.uid IS NULL AND i.digest='') OR r.next_at<=$now THEN 1 ELSE 0 END),0),
              coalesce(sum(CASE WHEN r.next_at>$now THEN 1 ELSE 0 END),0),
              coalesce(sum(CASE WHEN r.uid IS NOT NULL AND r.next_at IS NULL THEN 1 ELSE 0 END),0),
              coalesce(max(CASE WHEN r.uid IS NOT NULL THEN max(0,$now-r.first_at) END),0),
              coalesce(sum(CASE WHEN r.next_at<=$now THEN 1 ELSE 0 END),0)
            FROM items i
            LEFT JOIN retries r ON r.uid=i.uid
            WHERE i.active=1
            """;
        cmd.Parameters.AddWithValue("$now", now);
        using var rows = cmd.ExecuteReader();
        rows.Read();
        return FormattableString.Invariant($"active={rows.GetInt64(0)} verified={rows.GetInt64(1)} pending={rows.GetInt64(2)} deferred={rows.GetInt64(3)} quarantined={rows.GetInt64(4)} oldest_seconds={rows.GetInt64(5)} due={rows.GetInt64(6)}");
    }
}
