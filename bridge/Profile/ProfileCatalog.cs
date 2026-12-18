using Microsoft.Data.Sqlite;
using Olk15.Reader;

namespace Olk15.Profile;

public sealed record AccountSummary(long? AccountId, long Messages, long Folders);

public sealed record ProfileSummary(IReadOnlyList<AccountSummary> Accounts, long Blocks,
    long UnlinkedToMail, long OwnershipLinks);

public sealed class ProfileRecord
{
    internal ProfileRecord(long id, long account, long folder, string? path, string? internetId,
        bool? hasAttachments, IReadOnlyList<long>? hierarchy)
    {
        RecordId = id;
        AccountId = account;
        FolderId = folder;
        CachePath = path;
        InternetId = internetId;
        HasAttachments = hasAttachments;
        FolderChain = hierarchy;
    }

    public long RecordId { get; }
    public long AccountId { get; }
    public long FolderId { get; }
    public IReadOnlyList<long>? FolderChain { get; }
    public bool? HasAttachments { get; }
    public bool? PartiallyDownloaded { get; internal set; }
    public long? SentUnixSeconds { get; internal set; }
    public int NativeSources { get; internal set; }
    public int DetachedParts { get; internal set; }
    public bool HasCacheLink => CachePath != null;
    public bool Ambiguous { get; internal set; }
    internal bool DuplicateRecord { get; set; }
    internal string? CachePath { get; }
    internal string? InternetId { get; }
    internal (string From, string To, string Cc)? CacheAddresses { get; set; }
    internal long? MessageSize { get; set; }
    internal List<(Olk15Kind Kind, string Path, string BlockId)> Files { get; } = [];
}

/// <summary>Reads trusted, static classic catalogs. Does not follow catalog paths.</summary>
public static class ProfileCatalog
{
    private const int Source = 0x4D537263;
    private const int Attachment = 0x41747463;

    private static SqliteConnection Open(string path)
    {
        var db = Olk15Catalog.CreateSnapshotConnection(path);
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                PRAGMA trusted_schema=OFF;
                PRAGMA query_only=ON;
                PRAGMA temp_store=MEMORY;
                SELECT count(*) FROM pragma_table_list WHERE schema='main' AND type='table'
                  AND name IN ('Mail','Folders','Blocks','Mail_OwnedBlocks')
                """;
            if ((long)cmd.ExecuteScalar()! != 4)
                throw new InvalidDataException("Unsupported classic catalog tables.");
            cmd.CommandText = """
                SELECT m.Record_RecordID, m.Record_AccountUID, m.Record_FolderID, m.PathToDataFile,
                  m.Message_MessageID, m.Message_HasAttachment, f.Record_RecordID, f.Record_AccountUID,
                  f.Folder_ParentID, o.Record_RecordID, o.BlockID, o.BlockTag, b.BlockID, b.BlockTag,
                  b.PathToDataFile FROM Mail m, Folders f, Mail_OwnedBlocks o, Blocks b LIMIT 0
                """;
            cmd.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public static ProfileSummary Probe(string databasePath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var db = Open(databasePath);
        using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Record_AccountUID, count(*), count(DISTINCT Record_FolderID)
            FROM Mail GROUP BY Record_AccountUID ORDER BY Record_AccountUID
            """;
        List<AccountSummary> accounts = [];
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
                accounts.Add(new(rows.IsDBNull(0) ? null : rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2)));
        cmd.CommandText = """
            SELECT (SELECT count(*) FROM Blocks),
              (SELECT count(*) FROM Blocks WHERE BlockID NOT IN
                (SELECT BlockID FROM Mail_OwnedBlocks WHERE BlockID IS NOT NULL)),
              (SELECT count(*) FROM Mail_OwnedBlocks)
            """;
        using var counts = cmd.ExecuteReader();
        counts.Read();
        return new(accounts, counts.GetInt64(0), counts.GetInt64(1), counts.GetInt64(2));
    }

    public static IEnumerable<ProfileRecord> Read(string databasePath, long accountId,
        CancellationToken token = default) => ReadCore(databasePath, accountId, null, token);

    /// <summary>Opt in to catalog envelope recovery for the listed relative paths in a trusted snapshot.</summary>
    public static IEnumerable<ProfileRecord> ReadForCache(string databasePath, long accountId,
        IReadOnlySet<string> cachePaths, CancellationToken token = default)
        => ReadCore(databasePath, accountId, cachePaths, token);

    /// <summary>For partial fixtures: select native-source owners and available caches only.
    /// Ownership and uniqueness checks still include every account in the catalog.</summary>
    public static IEnumerable<ProfileRecord> ReadAvailable(string databasePath, long accountId,
        IReadOnlySet<string> cachePaths, CancellationToken token = default)
        => ReadCore(databasePath, accountId, cachePaths, token, true);

    internal static (long DuplicateRows, long UnownedSources) InventoryCounts(string catalog, long account, CancellationToken token)
    {
        using var db = Open(catalog);
        using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$source", Source);
        cmd.CommandText = """
            SELECT (SELECT count(*) - count(DISTINCT Record_RecordID) FROM Mail WHERE Record_AccountUID=$account),
                   (SELECT count(*) FROM Blocks WHERE BlockTag=$source AND BlockID NOT IN
                        (SELECT BlockID FROM Mail_OwnedBlocks WHERE BlockID IS NOT NULL))
            """;
        using var row = cmd.ExecuteReader();
        row.Read();
        return (row.GetInt64(0), row.GetInt64(1));
    }

    internal static IEnumerable<ProfileRecord> ReadInventory(string catalog, long account, CancellationToken token)
        => ReadCore(catalog, account, null, token, inventory: true);

    private static IEnumerable<ProfileRecord> ReadCore(string databasePath, long accountId,
        IReadOnlySet<string>? cachePaths, CancellationToken token, bool availableOnly = false, bool inventory = false)
    {
        token.ThrowIfCancellationRequested();
        using var db = Open(databasePath);
        using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.CommandText = """
            SELECT Record_RecordID, Folder_ParentID FROM Folders WHERE Record_AccountUID=$account
            """;
        Dictionary<long, long?> parents = [];
        using (var folders = cmd.ExecuteReader())
            while (folders.Read())
                parents.Add(folders.GetInt64(0), folders.IsDBNull(1) ? null : folders.GetInt64(1));

        cmd.CommandText = "SELECT name FROM pragma_table_info('Mail')";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var schema = cmd.ExecuteReader())
            while (schema.Read()) columns.Add(schema.GetString(0));

        bool hasPartial = columns.Contains("Message_PartiallyDownloaded");
        bool hasSent = columns.Contains("Message_TimeSent");
        string partial = hasPartial && (inventory || hasSent) ? "m.Message_PartiallyDownloaded" : "NULL";
        string sent = hasSent && (inventory || hasPartial) ? "m.Message_TimeSent" : "NULL";
        bool withEnvelope = (inventory || cachePaths != null) &&
            columns.IsSupersetOf(["Message_SenderAddressList", "Message_ToRecipientAddressList",
                "Message_CCRecipientAddressList", "Message_Hidden", "Message_IsOutgoingMessage", "Message_Size"]);
        string envelopeColumns = withEnvelope ? """
            m.Message_Size,
            CASE WHEN m.Message_Hidden=0 AND m.Message_IsOutgoingMessage=0 THEN m.Message_SenderAddressList END,
            CASE WHEN m.Message_Hidden=0 AND m.Message_IsOutgoingMessage=0 THEN m.Message_ToRecipientAddressList END,
            CASE WHEN m.Message_Hidden=0 AND m.Message_IsOutgoingMessage=0 THEN m.Message_CCRecipientAddressList END
            """ : "NULL, NULL, NULL, NULL";
        // Restrict the keys that need counting, never the set of possible owners.
        string subset = "", blockFilter = "", pathFilter = "", mailFilter = "";
        if (availableOnly)
        {
            ArgumentNullException.ThrowIfNull(cachePaths);
            db.CreateFunction<string?, bool>("cache_present", path =>
                path != null && cachePaths.Contains(Uri.UnescapeDataString(path)), isDeterministic: true);
            cmd.Parameters.AddWithValue("$source", Source);
            subset = """
                selected AS MATERIALIZED (
                    SELECT Record_RecordID FROM Mail WHERE Record_AccountUID=$account AND cache_present(PathToDataFile)
                    UNION SELECT Record_RecordID FROM Mail_OwnedBlocks WHERE BlockTag=$source
                ),
                wanted AS MATERIALIZED (
                    SELECT DISTINCT BlockID FROM Mail_OwnedBlocks WHERE Record_RecordID IN (SELECT * FROM selected)
                ),
                """;
            blockFilter = "WHERE BlockID IN (SELECT BlockID FROM wanted)";
            pathFilter = "WHERE PathToDataFile IN (SELECT PathToDataFile FROM Blocks WHERE BlockID IN (SELECT BlockID FROM wanted))";
            mailFilter = "AND m.Record_RecordID IN (SELECT Record_RecordID FROM selected)";
        }
        cmd.CommandText = $"""
            WITH {subset} owners AS (SELECT BlockID, count(*) AS n FROM Mail_OwnedBlocks {blockFilter} GROUP BY BlockID),
                 paths AS (SELECT PathToDataFile, count(*) AS n FROM Blocks {pathFilter} GROUP BY PathToDataFile),
                 ids AS (SELECT BlockID, count(*) AS n FROM Blocks {blockFilter} GROUP BY BlockID),
                 records AS (SELECT Record_RecordID, count(*) AS n FROM Mail GROUP BY Record_RecordID)
            SELECT m.Record_RecordID, m.Record_FolderID, m.PathToDataFile,
              m.Message_MessageID, m.Message_HasAttachment, o.Record_RecordID, o.BlockTag,
              b.BlockTag, b.PathToDataFile, owners.n, paths.n, ids.n, records.n, hex(o.BlockID),
              {partial}, {sent},
              {envelopeColumns}
            FROM Mail m LEFT JOIN Mail_OwnedBlocks o ON m.Record_RecordID=o.Record_RecordID
              LEFT JOIN Blocks b ON o.BlockID=b.BlockID
              LEFT JOIN owners ON o.BlockID=owners.BlockID
              LEFT JOIN paths ON b.PathToDataFile=paths.PathToDataFile
              LEFT JOIN ids ON b.BlockID=ids.BlockID
              LEFT JOIN records ON m.Record_RecordID=records.Record_RecordID
            WHERE m.Record_AccountUID=$account {mailFilter}
            ORDER BY m.Record_RecordID, o.BlockTag, o.BlockID
            """;
        using var rows = cmd.ExecuteReader();
        ProfileRecord? current = null;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            long id = rows.GetInt64(0);
            if (current?.RecordId != id)
            {
                if (current != null) yield return current;
                long folder = rows.IsDBNull(1) ? 0 : rows.GetInt64(1);
                current = new(id, accountId, folder, rows.IsDBNull(2) ? null : rows.GetString(2),
                    rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetBoolean(4),
                    rows.IsDBNull(1) ? null : Hierarchy(folder, parents))
                {
                    PartiallyDownloaded = rows.IsDBNull(14) ? null : rows.GetBoolean(14),
                    SentUnixSeconds = rows.IsDBNull(15) ? null : rows.GetInt64(15),
                    MessageSize = rows.IsDBNull(16) ? null : rows.GetInt64(16)
                };
                if (withEnvelope && rows.GetInt64(12) == 1 && current.CachePath is { } path &&
                    (inventory || cachePaths!.Contains(Uri.UnescapeDataString(path))) &&
                    !rows.IsDBNull(17) && !rows.IsDBNull(18))
                    current.CacheAddresses = (rows.GetString(17), rows.GetString(18),
                        rows.IsDBNull(19) ? "" : rows.GetString(19));
            }
            if (rows.GetInt64(12) != 1) current.DuplicateRecord = current.Ambiguous = true;
            if (rows.IsDBNull(5)) continue;
            if (rows.IsDBNull(6) || rows.IsDBNull(7) || rows.IsDBNull(8) ||
                rows.GetInt64(6) != rows.GetInt64(7) || rows.GetInt64(9) != 1 || rows.GetInt64(10) != 1 ||
                rows.GetInt64(11) != 1)
            {
                current.Ambiguous = true;
                continue;
            }
            switch (rows.GetInt64(6))
            {
                case Source:
                    if (++current.NativeSources > 1) current.Ambiguous = true;
                    current.Files.Add((Olk15Kind.MessageSource, rows.GetString(8), rows.GetString(13)));
                    break;
                case Attachment:
                    current.DetachedParts++;
                    current.Files.Add((Olk15Kind.Attachment, rows.GetString(8), rows.GetString(13)));
                    break;
                default:
                    current.Ambiguous = true;
                    break;
            }
        }
        token.ThrowIfCancellationRequested();
        if (current != null) yield return current;
    }

    private static long[]? Hierarchy(long id, Dictionary<long, long?> parents)
    {
        var chain = new Stack<long>();
        HashSet<long> seen = [];
        while (id > 0)
        {
            if (!seen.Add(id) || !parents.TryGetValue(id, out var parent)) return null;
            chain.Push(id);
            if (parent == null) break;
            id = parent.Value;
        }
        return chain.Count == 0 ? null : chain.ToArray();
    }
}
