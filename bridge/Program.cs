using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Olk15.Profile;

if (args is ["--inventory-test-data" or "--inventory-live", ..])
    return await InventoryCommand.RunAsync(args);

if (OperatingSystem.IsMacOS() && args is ["--check-test-recovery"])
{
    TestInventory.CheckRecovery();
    return 0;
}

if (OperatingSystem.IsMacOS() && args is ["--audit-test-data"])
{
    TestInventory.Run();
    return 0;
}

bool test = args is ["--test-data"] or ["--test-data-check"];
if (!OperatingSystem.IsMacOS() || (!test && args is not ([_, _] or [_, _, "--reconstruct"] or [_, _, "--reconstruct", "--verified-cache"])))
{
    Console.Error.WriteLine("macOS: Bridge --probe CATALOG | Bridge CATALOG ACCOUNT_ID [--reconstruct [--verified-cache]]");
    return 2;
}

try
{
    if (args[0] == "--probe")
    {
        using var copy = await MacCatalogCapture.CreateAsync(args[1]);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(ProfileCatalog.Probe(copy.DatabasePath)));
        return 0;
    }
    string home = test ? ".local" : ".local/live";
    // A competing reader can retire active UIDs and displace the bridge connection.
    using var testLock = args is ["--test-data"]
        ? new FileStream(".local/test-reader.lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)
        : null;
    string catalog = test ? TestMailbox.Catalog : Path.GetFullPath(args[0]);
    long account = test ? 0 : long.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
    string ledgerPath = test ? TestMailbox.LedgerPath :
        Environment.GetEnvironmentVariable("OLK15_DESKTOP_LEDGER") ?? $"{home}/uids.sqlite";
    using var ledger = new Ledger(ledgerPath, $"{catalog}\n{account}", args is ["--test-data-check"]);
    if (!test) ledger.InitRetries();
    int retired = test ? ledger.RetiredCount() : 0;
    IMailbox mailbox = test ? new TestMailbox(ledger) : new Mailbox(catalog, account, args.Length >= 3, ledger, args.Length == 4);
    await mailbox.IndexAsync();
    if (args is ["--test-data-check"])
    {
        Console.Error.WriteLine($"Existing test UIDs retired in preview: {ledger.RetiredCount() - retired}");
        return 0;
    }
    using var server = X509Certificate2.CreateFromPem(File.ReadAllText($"{home}/server/cert.pem"));
    using var reader = X509Certificate2.CreateFromPemFile($"{home}/reader.pem", $"{home}/reader.key");
    int port = test ? 19995 : int.Parse(Environment.GetEnvironmentVariable("OLK15_BRIDGE_PORT") ?? "19994");
    bool reconnect = !test && Environment.GetEnvironmentVariable("OLK15_DESKTOP_RECONNECT") == "1";
    int retryMs = 500;
    string stage = "connect";
    var timer = new System.Diagnostics.Stopwatch();
    while (true)
    {
        try { await ServeRelayAsync(); }
        catch (Exception error) when (reconnect && (error is IOException or SocketException or AuthenticationException or OperationCanceledException))
        {
            Console.Error.WriteLine($"stage={stage} elapsed_ms={timer.ElapsedMilliseconds} error={error.GetType().Name} retry_ms={retryMs}");
            await Task.Delay(retryMs);
            retryMs = Math.Min(8000, retryMs * 2);
        }
    }

    static void Schedule(Mailbox live, uint? foreground)
    {
        try { live.Schedule(foreground); }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException or
            Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"stage=retry error={e.GetType().Name}");
        }
    }

    async ValueTask<ReadOnlyMemory<byte>> FetchSafelyAsync(uint validity, uint uid)
    {
        try { return await mailbox.FetchAsync(validity, uid); }
        catch (Exception error) when (error is IOException or InvalidDataException or FormatException or
            Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"stage=fetch error={error.GetType().Name}");
            return default;
        }
    }

    async Task ServeRelayAsync()
    {
        using var client = new TcpClient { NoDelay=true };
        stage = "connect";
        timer.Restart();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.ConnectAsync("127.0.0.1", port, timeout.Token);
        Console.Error.WriteLine($"stage=connect elapsed_ms={timer.ElapsedMilliseconds}");
        stage = "tls";
        timer.Restart();
        using var stream = new SslStream(client.GetStream(),false,(_, peer, _, _) =>
            peer != null && peer.GetRawCertData().AsSpan().SequenceEqual(server.RawData) &&
            DateTime.Now >= server.NotBefore && DateTime.Now <= server.NotAfter);
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
            TargetHost = "localhost", ClientCertificates = [reader], EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, timeout.Token);
        Console.Error.WriteLine($"stage=tls elapsed_ms={timer.ElapsedMilliseconds}");
        stage = "rpc";
        timer.Restart();
        Console.Error.WriteLine("Reader connected. Keep this process running.");
        // IndexAsync returns the same immutable buffer until a generation changes.
        byte[]? sentIndex = null;
        byte[] unchanged = [1];
        // Distinguish protocol 2 from the legacy one-byte ping reply.
        byte[] ready = [0x82];
        bool detailed = false, progress = false;
        byte[] degraded = [0x83];
        var request = new byte[8];
        var frame = new byte[16*1024];
        while (true)
        {
            using (var idle = new CancellationTokenSource())
            {
                if (reconnect) idle.CancelAfter(TimeSpan.FromMinutes(3));
                var read = stream.ReadExactlyAsync(request, idle.Token).AsTask();
                if (mailbox is Mailbox live)
                {
                    do
                    {
                        if (!read.IsCompleted) await Task.WhenAny(read, Task.Delay(1000, idle.Token));
                        if (idle.IsCancellationRequested) break;
                        if (!read.IsCompleted) Schedule(live, null);
                    } while (!read.IsCompleted);
                }
                await read;
            }
            retryMs = 500;
            uint validity = BinaryPrimitives.ReadUInt32BigEndian(request);
            uint uid = BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(4));
            // Index and heartbeat requests can publish a replacement generation.
            // Dispatch their retries after publication so they use the new mappings.
            bool publishes = validity == 0 && uid <= 2;
            if (!publishes && mailbox is Mailbox owner)
                Schedule(owner, validity == ledger.Validity ? uid : null);
            ReadOnlyMemory<byte> response;
            uint flags = 0;
            if (validity == 0 && uid == 2)
            {
                response = mailbox is Mailbox { Degraded: true } ? degraded : ready;
            }
            else if (validity == 0 && uid == 5 && mailbox is Mailbox diagnostics)
            {
                response = System.Text.Encoding.ASCII.GetBytes(diagnostics.Diagnostics());
            }
            else if (validity == 0 && uid == 6 && mailbox is Mailbox)
            {
                progress = true;
                response = ready;
            }
            else if (validity == 0 && uid == 4 && mailbox is Mailbox)
            {
                detailed = true;
                response = ready;
            }
            else if (validity == 0 && uid == 3 && mailbox is Mailbox active)
            {
                response = System.Text.Encoding.ASCII.GetBytes(active.Status());
            }
            else if (validity == 0 && uid <= 1)
            {
                var current = await mailbox.IndexAsync();
                response = uid == 1 && ReferenceEquals(sentIndex,current) ? unchanged : current;
                sentIndex = current;
            }
            else
            {
                var fetch = FetchSafelyAsync(validity, uid);
                if (progress && !fetch.IsCompleted)
                {
                    var work = fetch.AsTask();
                    // A broken progress write must end the session. Wait for the
                    // sole ledger owner before accepting requests on another relay.
                    try
                    {
                        using var ticks = new PeriodicTimer(TimeSpan.FromSeconds(2));
                        while (!work.IsCompleted)
                        {
                            var tick = ticks.WaitForNextTickAsync().AsTask();
                            if (await Task.WhenAny(work, tick) == work) break;
                            BinaryPrimitives.WriteUInt32BigEndian(frame,
                                mailbox is Mailbox { Degraded: true } ? 0x40000083u : 0x40000082u);
                            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                            await stream.WriteAsync(frame.AsMemory(0, 4), deadline.Token);
                        }
                    }
                    finally { response = await work; }
                }
                else response = await fetch;
                if (!response.IsEmpty)
                {
                    // Protocol 2 binds exact wire length and SHA-256 even for a pinned unresolved view.
                    BinaryPrimitives.WriteUInt32BigEndian(frame, checked((uint)response.Length + 32));
                    System.Security.Cryptography.SHA256.HashData(response.Span, frame.AsSpan(4,32));
                    using var writeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
                    await stream.WriteAsync(frame.AsMemory(0,36), writeTimeout.Token);
                    await stream.WriteAsync(response, writeTimeout.Token);
                    continue;
                }
                if (mailbox is Mailbox failed)
                {
                    response = failed.FailureFrame;
                    if (detailed && failed.FailureDetails.Length is > 0 and <= 4096)
                    {
                        flags = 0x80000000;
                        response = failed.FailureDetails;
                    }
                }
            }
            using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
            BinaryPrimitives.WriteUInt32BigEndian(frame, flags | (uint)response.Length);
            if (response.Length <= frame.Length-4)
            {
                response.CopyTo(frame.AsMemory(4));
                try { await stream.WriteAsync(frame.AsMemory(0,response.Length+4), sendTimeout.Token); }
                finally { Array.Clear(frame,4,response.Length); }
            }
            else
            {
                await stream.WriteAsync(frame.AsMemory(0,4), sendTimeout.Token);
                await stream.WriteAsync(response, sendTimeout.Token);
            }
            // Advance due catalog work even between syncs. Acknowledge the
            // heartbeat first and keep publication on the single RPC owner.
            if (publishes && mailbox is Mailbox publisher)
            {
                if (uid == 2) await mailbox.IndexAsync();
                Schedule(publisher, null);
            }
        }
    }
}
catch (EmptyMailboxException)
{
    Console.Error.WriteLine("No eligible messages. No IMAP generation published.");
    return 3;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Reader stopped ({error.GetType().Name}). Check the catalog, account binding and Docker service.");
    return 1;
}
