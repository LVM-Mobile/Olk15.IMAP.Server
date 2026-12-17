using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Olk15.Profile;

/// <summary>Experimental macOS catalog capture only. External files remain live.</summary>
public sealed class MacCatalogCapture : IDisposable
{
    private readonly DirectoryInfo work;
    private MacCatalogCapture(DirectoryInfo work) => this.work = work;
    public string DatabasePath => Path.Combine(work.FullName, "capture.sqlite");

    // Refuse to run if macOS cannot enforce the sandbox. Never fall back to an
    // unprotected sqlite3 process. The destination directory is fresh and private.
    private const string Policy = """
        (version 1)
        (allow default)
        (deny file-write*)
        (allow file-write* (subpath (param "STAGE")))
        """;

    public static async Task<MacCatalogCapture> CreateAsync(string databasePath,
        CancellationToken token = default)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        string source = Path.GetFullPath(databasePath);
        if (!File.Exists(source)) throw new FileNotFoundException("Missing catalog.");
        if (File.Exists(source + "-journal"))
            throw new InvalidDataException("Rollback journal present. Retry after the writer finishes.");
        if (File.Exists(source + "-wal") != File.Exists(source + "-shm"))
            throw new InvalidDataException("Incomplete WAL sidecars. Retry after the writer finishes.");
        var capture = new MacCatalogCapture(Directory.CreateTempSubdirectory("olk15-"));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            // Seatbelt evaluates physical paths, while TMPDIR normally begins with /var.
            string stage = capture.work.FullName;
            if (stage.StartsWith("/var/", StringComparison.Ordinal)) stage = "/private" + stage;
            var start = new ProcessStartInfo("/usr/bin/sandbox-exec")
            {
                UseShellExecute = false,
                WorkingDirectory = capture.work.FullName,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                ArgumentList =
                {
                    "-D", "STAGE=" + stage, "-p", Policy,
                    "/usr/bin/sqlite3", "-batch", "-bail", "-init", "/dev/null", "-readonly",
                    source, "PRAGMA trusted_schema=OFF", ".backup main capture.sqlite"
                }
            };
            start.Environment.Clear();
            long initialWal = WalLength(source);
            using var process = Process.Start(start) ?? throw new IOException("Cannot start catalog helper.");
            var drain = Task.WhenAll(process.StandardError.BaseStream.CopyToAsync(Stream.Null),
                process.StandardOutput.BaseStream.CopyToAsync(Stream.Null));
            try
            {
                var exit = process.WaitForExitAsync(timeout.Token);
                while (!exit.IsCompleted)
                {
                    await Task.WhenAny(exit, Task.Delay(250, timeout.Token)).ConfigureAwait(false);
                    if (WalLength(source) - initialWal > 64L * 1024 * 1024)
                        throw new IOException("Catalog WAL growth exceeded the capture budget.");
                }
                await exit.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (error is not OperationCanceledException) throw;
                throw new TimeoutException("Catalog capture deadline exceeded.");
            }
            await drain.ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(capture.DatabasePath))
                throw new IOException("Protected catalog capture failed. Use an offline copy.");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = capture.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false
            }.ToString()))
            {
                db.Open();
                using var interrupt = timeout.Token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
                using var cmd = db.CreateCommand();
                cmd.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA journal_mode=DELETE";
                if (cmd.ExecuteScalar() as string != "delete")
                    throw new InvalidDataException("Cannot finalize private catalog.");
                cmd.CommandText = "PRAGMA quick_check";
                if (cmd.ExecuteScalar() as string != "ok")
                    throw new InvalidDataException("Invalid private catalog.");
            }
            ProfileCatalog.Probe(capture.DatabasePath, timeout.Token);
            return capture;
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    private static long WalLength(string source)
    {
        var wal = new FileInfo(source + "-wal");
        return wal.Exists ? wal.Length : 0;
    }

    public void Dispose()
    {
        if (Directory.Exists(work.FullName)) work.Delete(true);
    }
}
