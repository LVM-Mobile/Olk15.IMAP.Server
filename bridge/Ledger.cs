using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record Validation(string CatalogHash, LiveFiles.FileStamp[] Files, bool Cached, bool Relocated);
internal sealed record PublishedEntry(long RecordId, string Revision, Descriptor Descriptor, Validation Validation)
{
    internal Entry AsEntry() => new(RecordId, Revision, Descriptor.Digest, Descriptor.Size, Descriptor.Sent,
        Descriptor.Folder, Validation);
}
internal sealed record PublishedMailbox(string Policy, Generation Generation, PublishedEntry[] Rows);


internal sealed record Descriptor(uint Uid, long Arrived, long Sent, string Digest, int Size, string Folder)
{
    public string State => Digest.Length == 0 ? "unresolved" : "verified";
}
internal sealed record Generation(uint Validity, uint Next, Descriptor[] Items)
{
    public int Version => 2;
    public bool Conditional => true;
    public bool FailureDetails { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HealthV1 { get; init; }
}

internal sealed partial class Ledger : IDisposable
{
    private readonly SqliteConnection db;
    internal string InventoryPath => db.DataSource + ".blocks";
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
                CREATE INDEX IF NOT EXISTS pending_record ON items(record) WHERE active=2;
                CREATE TABLE IF NOT EXISTS verification(uid INTEGER PRIMARY KEY, sent INTEGER NOT NULL,
                  size INTEGER NOT NULL, folder TEXT NOT NULL, evidence TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS mailbox_snapshot(id INTEGER PRIMARY KEY CHECK(id=1), policy TEXT NOT NULL);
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

    public PublishedMailbox? ReadPublished()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT policy FROM mailbox_snapshot WHERE id=1";
        if (cmd.ExecuteScalar() is not string policy) return null;
        cmd.CommandText = "SELECT count(*) FROM items WHERE active=1";
        var expected = (long)cmd.ExecuteScalar()!;
        cmd.CommandText = "SELECT coalesce(max(uid),0)+1 FROM items";
        var next = checked((uint)(long)cmd.ExecuteScalar()!);
        cmd.CommandText = """
            SELECT i.uid,i.record,i.revision,i.digest,i.arrived,v.sent,v.size,v.folder,v.evidence
            FROM items i JOIN verification v ON v.uid=i.uid WHERE i.active=1 ORDER BY i.uid
            """;
        List<PublishedEntry> entries = [];
        using var rows = cmd.ExecuteReader();
        try
        {
            while (rows.Read())
            {
                var json = rows.GetString(8);
                if (json.Length > 2 * 1024 * 1024) throw new InvalidDataException("Inconsistent mailbox snapshot.");
                var evidence = JsonSerializer.Deserialize<Validation>(json);
                if (evidence == null || evidence.Files is not { Length: <= 4098 } ||
                    evidence.Files.Any(file => file == null || string.IsNullOrEmpty(file.Path)) ||
                    evidence.CatalogHash is not { Length: 64 } || !evidence.CatalogHash.All(Uri.IsHexDigit))
                    throw new InvalidDataException("Inconsistent mailbox evidence.");
                var descriptor = new Descriptor(checked((uint)rows.GetInt64(0)), rows.GetInt64(4), rows.GetInt64(5),
                    rows.GetString(3), rows.GetInt32(6), rows.GetString(7));
                if (string.IsNullOrEmpty(descriptor.Folder)) throw new InvalidDataException("Inconsistent mailbox snapshot.");
                if (descriptor.State == "unresolved")
                {
                    if (descriptor.Size != 0 || !rows.GetString(2).StartsWith("pending/")) throw new InvalidDataException("Inconsistent mailbox snapshot.");
                }
                else if (descriptor.Size <= 0 || descriptor.Size > 64 << 20 || descriptor.Digest.Length != 64 ||
                    evidence.Files.Length == 0) throw new InvalidDataException("Inconsistent mailbox snapshot.");
                entries.Add(new(rows.GetInt64(1), rows.GetString(2), descriptor, evidence));
            }
        }
        catch (JsonException error) { throw new InvalidDataException("Malformed ledger evidence.", error); }
        if (entries.Count != expected) throw new InvalidDataException("Inconsistent mailbox snapshot.");
        var items = entries.Select(x => x.Descriptor).ToArray();
        return new(policy, new(Validity, next, items), entries.ToArray());
    }

    public Generation Publish(IEnumerable<Entry> rows, string? policy = null, Action<Generation>? validate = null)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE items SET active=2 WHERE active=1";
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            UPDATE items SET active=1, revision=$rev WHERE record=$id AND digest=$digest AND active=2
              AND ($digest<>'' OR revision=$rev)
              AND (CASE WHEN $keep=1 AND EXISTS(SELECT 1 FROM verification v WHERE v.uid=items.uid)
                   THEN EXISTS(SELECT 1 FROM verification v WHERE v.uid=items.uid AND v.folder=$folder)
                   ELSE revision=$rev END);
            INSERT INTO items(record,revision,digest,arrived,active)
                SELECT $id,$rev,$digest,$now,1 WHERE changes()=0;
            SELECT uid,arrived FROM items WHERE record=$id AND active=1
            """;
        var id = cmd.Parameters.Add("$id", SqliteType.Integer);
        var rev = cmd.Parameters.Add("$rev", SqliteType.Text);
        var digest = cmd.Parameters.Add("$digest", SqliteType.Text);
        var folder = cmd.Parameters.Add("$folder", SqliteType.Text);
        var keep = cmd.Parameters.Add("$keep", SqliteType.Integer);
        using var verification = db.CreateCommand();
        verification.Transaction = tx;
        verification.CommandText = """
            INSERT INTO verification(uid,sent,size,folder,evidence) VALUES($uid,$sent,$size,$folder,$data)
            ON CONFLICT(uid) DO UPDATE SET sent=$sent,size=$size,folder=$folder,evidence=$data
            WHERE sent<>$sent OR size<>$size OR folder<>$folder OR evidence<>$data
            """;
        var verifyUid = verification.Parameters.Add("$uid", SqliteType.Integer);
        var verifySent = verification.Parameters.Add("$sent", SqliteType.Integer);
        var verifySize = verification.Parameters.Add("$size", SqliteType.Integer);
        var verifyFolder = verification.Parameters.Add("$folder", SqliteType.Text);
        var verifyData = verification.Parameters.Add("$data", SqliteType.Text);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        List<Descriptor> entries = [];
        foreach (var row in rows)
        {
            id.Value = row.RecordId;
            rev.Value = row.Revision;
            digest.Value = row.Digest;
            folder.Value = row.Folder;
            keep.Value = row.Validation != null ? 1 : 0;
            uint uid;
            long arrived;
            using (var found = cmd.ExecuteReader())
            {
                if (!found.Read()) throw new InvalidDataException();
                uid = checked((uint)found.GetInt64(0));
                arrived = found.GetInt64(1);
            }
            entries.Add(new(uid, arrived, row.Sent, row.Digest, row.Size, row.Folder));
            if (row.Validation is { } evidence)
            {
                verifyUid.Value = (long)uid;
                verifySent.Value = row.Sent;
                verifySize.Value = row.Size;
                verifyFolder.Value = row.Folder;
                verifyData.Value = JsonSerializer.Serialize(evidence);
                verification.ExecuteNonQuery();
            }
        }
        cmd.Parameters.Clear();
        cmd.CommandText = """
            UPDATE items SET active=0 WHERE active=2;
            DELETE FROM verification WHERE uid IN (SELECT uid FROM items WHERE active=0);
            DELETE FROM mailbox_snapshot;
            INSERT INTO mailbox_snapshot SELECT 1,$policy WHERE $policy IS NOT NULL;
            SELECT coalesce(max(uid),0)+1 FROM items
            """;
        cmd.Parameters.AddWithValue("$policy", (object?)policy ?? DBNull.Value);
        uint next = checked((uint)(long)cmd.ExecuteScalar()!);
        var generation = new Generation(Validity, next, entries.ToArray());
        validate?.Invoke(generation);
        if (policy != null) ReconcileRetries(tx, policy);
        tx.Commit();
        return generation;
    }

    // The RPC owner serializes this transaction with generation publication.
    internal void Bind(uint uid, Entry old, Entry value)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE items SET digest=$digest,revision=$revision
              WHERE uid=$uid AND record=$record AND active=1 AND revision=$old AND digest=$prior
            """;
        cmd.Parameters.AddWithValue("$uid", (long)uid);
        cmd.Parameters.AddWithValue("$record", old.RecordId);
        cmd.Parameters.AddWithValue("$old", old.Revision);
        cmd.Parameters.AddWithValue("$prior", old.Digest);
        cmd.Parameters.AddWithValue("$revision", value.Revision);
        cmd.Parameters.AddWithValue("$digest", value.Digest);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException();
        cmd.CommandText = """
            UPDATE verification SET size=$size,sent=$sent,evidence=$data WHERE uid=$uid AND folder=$folder
            """;
        cmd.Parameters.AddWithValue("$size", value.Size);
        cmd.Parameters.AddWithValue("$sent", value.Sent);
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(value.Validation));
        cmd.Parameters.AddWithValue("$folder", value.Folder);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException();
        tx.Commit();
    }

    public int RetiredCount()
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM items WHERE active=0";
        return checked((int)(long)command.ExecuteScalar()!);
    }

    public void Dispose() => db.Dispose();
}
