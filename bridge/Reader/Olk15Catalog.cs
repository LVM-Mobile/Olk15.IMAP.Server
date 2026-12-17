using Microsoft.Data.Sqlite;

namespace Olk15.Reader;

/// <summary>Streams metadata from a trusted offline copy. Does not follow paths in the database.</summary>
public static class Olk15Catalog
{
    /// <summary>Use only a checkpointed offline snapshot that stays unchanged throughout enumeration.</summary>
    public static IEnumerable<MailRow> Read(string databasePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var db = CreateSnapshotConnection(databasePath);
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            PRAGMA trusted_schema = OFF;
            PRAGMA query_only = ON;
            SELECT count(*) FROM pragma_table_list
            WHERE schema = 'main' AND name = 'Mail' COLLATE NOCASE AND type = 'table';
            """;
        if (Convert.ToInt64(query.ExecuteScalar()) != 1)
            throw new InvalidDataException("Expected an ordinary Mail table.");

        query.CommandText = """
            SELECT Message_MessageID, Message_NormalizedSubject, Message_SenderAddressList,
                   Message_ToRecipientAddressList, Message_CCRecipientAddressList,
                   Message_TimeReceived, PathToDataFile
            FROM main.Mail
            """;
        using var rows = query.ExecuteReader();
        string? ReadText(int ordinal) => rows.IsDBNull(ordinal) ? null : rows.GetString(ordinal);

        while (rows.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new MailRow(ReadText(0), ReadText(1), ReadText(2), ReadText(3), ReadText(4),
                rows.IsDBNull(5) ? null : rows.GetInt64(5), ReadText(6));
        }
    }

    internal static SqliteConnection CreateSnapshotConnection(string databasePath)
    {
        string path = Path.GetFullPath(databasePath);
        if (!File.Exists(path)) throw new FileNotFoundException("Missing Outlook catalog.", path);
        if (File.Exists(path + "-wal") || File.Exists(path + "-journal"))
            throw new InvalidDataException("Use a consistent, checkpointed offline snapshot.");

        return new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(path, UriKind.Absolute).AbsoluteUri + "?immutable=1",
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
    }
}
