using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;

internal sealed record Descriptor(uint Uid, long Arrived, long Sent, string Digest, int Size, string Folder);
internal sealed record Generation(uint Validity, uint Next, Descriptor[] Items)
{
    public bool Conditional => true;
}

internal sealed class Ledger : IDisposable
{
    private readonly SqliteConnection db;
    public uint Validity { get; }

    public Ledger(string path, string identity, bool preview = false)
    {
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = preview ? ":memory:" : path, Pooling = false }.ToString());
        db.Open();
        try
        {
            if (preview && File.Exists(path))
            {
                using var source = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
                }.ToString());
                source.Open();
                source.BackupDatabase(db);
            }
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                PRAGMA trusted_schema=OFF;
                CREATE TABLE IF NOT EXISTS binding(id INTEGER PRIMARY KEY CHECK(id=1), stamp TEXT, validity INTEGER);
                CREATE TABLE IF NOT EXISTS items(uid INTEGER PRIMARY KEY AUTOINCREMENT, record INTEGER, revision TEXT,
                  digest TEXT, arrived INTEGER, active INTEGER);
                CREATE UNIQUE INDEX IF NOT EXISTS active_record ON items(record) WHERE active=1;
                INSERT OR IGNORE INTO binding VALUES(1,$stamp,$epoch);
                SELECT validity FROM binding WHERE stamp=$stamp
                """;
            cmd.Parameters.AddWithValue("$stamp", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
            cmd.Parameters.AddWithValue("$epoch", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (cmd.ExecuteScalar() is not long value)
                throw new InvalidOperationException("This instance is bound to another profile or account.");
            Validity = checked((uint)value);
        }
        catch { db.Dispose(); throw; }
    }

    // A legacy test ledger advertised 1. Preserve that generation on upgrade,
    // but give a replacement ledger its own persistent, nonzero generation.
    public uint TestValidity()
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            CREATE TABLE IF NOT EXISTS test_generation(id INTEGER PRIMARY KEY CHECK(id=1), validity INTEGER NOT NULL);
            INSERT OR IGNORE INTO test_generation VALUES(1,CASE WHEN EXISTS(SELECT 1 FROM items) THEN 1 ELSE $fresh END);
            SELECT validity FROM test_generation WHERE id=1
            """;
        cmd.Parameters.AddWithValue("$fresh",RandomNumberGenerator.GetInt32(2,int.MaxValue));
        return checked((uint)(long)cmd.ExecuteScalar()!);
    }

    public Generation Publish(IEnumerable<Entry> rows)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE items SET active=2 WHERE active=1";
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            UPDATE items SET active=1 WHERE record=$id AND revision=$rev AND digest=$digest AND active=2;
            INSERT INTO items(record,revision,digest,arrived,active)
                SELECT $id,$rev,$digest,$now,1 WHERE changes()=0;
            SELECT uid,arrived FROM items WHERE record=$id AND active=1
            """;
        var id = cmd.Parameters.Add("$id", SqliteType.Integer);
        var rev = cmd.Parameters.Add("$rev", SqliteType.Text);
        var digest = cmd.Parameters.Add("$digest", SqliteType.Text);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        List<Descriptor> entries = [];
        foreach (var row in rows)
        {
            id.Value = row.RecordId;
            rev.Value = row.Revision;
            digest.Value = row.Digest;
            using var found = cmd.ExecuteReader();
            if (!found.Read()) throw new InvalidDataException();
            entries.Add(new(checked((uint)found.GetInt64(0)), found.GetInt64(1), row.Sent,
                row.Digest, row.Size, row.Folder));
        }
        cmd.Parameters.Clear();
        cmd.CommandText = "UPDATE items SET active=0 WHERE active=2; SELECT coalesce(max(uid),0)+1 FROM items";
        uint next = checked((uint)(long)cmd.ExecuteScalar()!);
        tx.Commit();
        return new(Validity, next, entries.ToArray());
    }

    public int RetiredCount()
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM items WHERE active=0";
        return checked((int)(long)command.ExecuteScalar()!);
    }

    public void Dispose() => db.Dispose();
}
