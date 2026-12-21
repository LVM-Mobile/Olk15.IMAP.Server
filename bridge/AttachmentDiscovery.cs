using Microsoft.Data.Sqlite;
using Olk15.Profile;
using System.Diagnostics;
using System.Text.Json;

// Checkpoints are hints only. A complete new traversal establishes uniqueness.
// Serialize task selection across foreground and idle retries. The worker owns its own connection.
internal sealed class AttachmentDiscovery(string root, string database)
{
    private Task<AttachmentIndex>? worker;
    private long retryAt;
    private FileSystemWatcher? watcher;
    private int dirty;

    private void Watch()
    {
        string folder = Path.Combine(root, "Message Attachments");
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new IOException();
        watcher?.Dispose();
        watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true };
        watcher.Created += Changed;
        watcher.Changed += Changed;
        watcher.Renamed += Changed;
        watcher.Deleted += Changed;
        watcher.Error += (_, _) => Interlocked.Exchange(ref dirty, 1);
        watcher.EnableRaisingEvents = true;

        void Changed(object sender, FileSystemEventArgs args) => Interlocked.Exchange(ref dirty, 1);
    }


    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    internal AttachmentIndex Get()
    {
        if (worker is { IsCompletedSuccessfully: true } && Volatile.Read(ref dirty) != 0)
            worker = null;
        if (worker == null && Environment.TickCount64 >= retryAt)
        {
            Interlocked.Exchange(ref dirty, 0);
            worker = Task.Run(Build);
        }
        if (worker is { IsCompletedSuccessfully: true }) return worker.Result;
        if (worker is { IsFaulted: true })
        {
            Console.Error.WriteLine($"stage=discovery error={worker.Exception!.GetBaseException().GetType().Name}");
            worker = null;
            retryAt = Environment.TickCount64 + 5000;
        }
        throw new IOException("Attachment discovery pending.");
    }

    // A completed inventory lets a waiting FETCH proceed ahead of its timer.
    // If dirty, Get will begin a fresh traversal instead of using stale paths.
    internal bool Completed => Volatile.Read(ref worker) is { IsCompletedSuccessfully: true };
    internal bool IsCurrent => Volatile.Read(ref dirty) == 0;

    private AttachmentIndex Build()
    {
        var timer = Stopwatch.StartNew();
        Watch();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA trusted_schema=OFF;
            CREATE TABLE IF NOT EXISTS blocks(path TEXT PRIMARY KEY, stamp TEXT NOT NULL, block TEXT NOT NULL);
            SELECT path,stamp,block FROM blocks
            """;
        var known = new Dictionary<string, (string Stamp, string Block)>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) known.Add(rows.GetString(0), (rows.GetString(1), rows.GetString(2)));
        cmd.CommandText = "INSERT OR REPLACE INTO blocks VALUES($path,$stamp,$block)";
        var key = cmd.Parameters.Add("$path", SqliteType.Text);
        var stamp = cmd.Parameters.Add("$stamp", SqliteType.Text);
        var block = cmd.Parameters.Add("$block", SqliteType.Text);
        var index = new AttachmentIndex(root);
        int visited = 0, reads = 0;
        var seen = new Dictionary<string, LiveFiles.FileStamp>();
        foreach (var path in AttachmentIndex.Paths(root))
        {
            visited++;
            using var input = LiveFiles.OpenBlock(root, path, out var file);
            seen.Add(path, file);
            var json = JsonSerializer.Serialize(file);
            string id;
            if (known.TryGetValue(file.Path, out var saved) && saved.Stamp == json) id = saved.Block;
            else
            {
                reads++;
                id = AttachmentIndex.ReadId(input) ?? "";
                // The second pass validates the complete set and every pinned stamp
                // before any of these provisional checkpoint entries become usable.
                cmd.Transaction ??= db.BeginTransaction();
                key.Value = file.Path;
                stamp.Value = json;
                block.Value = id;
                cmd.ExecuteNonQuery();
                if (reads % 256 == 0) Commit();
            }
            if (id.Length > 0) index.Add(path, id);
        }
        Commit();
        foreach (var path in AttachmentIndex.Paths(root))
            if (!seen.Remove(path, out var file) || file != LiveFiles.Stamp(root, path)) throw new IOException();
        if (!IsCurrent || seen.Count != 0) throw new IOException();
        Console.Error.WriteLine($"stage=discovery elapsed_ms={timer.ElapsedMilliseconds} visits={visited * 2} files={visited} headers={reads} unique={index.UniqueBlocks}");
        return index;

        void Commit()
        {
            using var tx = cmd.Transaction;
            tx?.Commit();
            cmd.Transaction = null;
        }
    }
}
