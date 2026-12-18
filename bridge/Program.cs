using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Olk15.Profile;

if (args is ["--inventory-test-data", ..])
    return InventoryCommand.Run(args);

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
if (!OperatingSystem.IsMacOS() || (!test && args is not ([_, _] or [_, _, "--reconstruct"])))
{
    Console.Error.WriteLine("macOS: Bridge --probe CATALOG | Bridge CATALOG ACCOUNT_ID [--reconstruct]");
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
    int retired = test ? ledger.RetiredCount() : 0;
    IMailbox mailbox = test ? new TestMailbox(ledger) : new Mailbox(catalog, account, args.Length == 3, ledger);
    await mailbox.IndexAsync();
    if (args is ["--test-data-check"])
    {
        Console.Error.WriteLine($"Existing test UIDs retired in preview: {ledger.RetiredCount() - retired}");
        return 0;
    }
    using var server = X509Certificate2.CreateFromPem(File.ReadAllText($"{home}/server/cert.pem"));
    using var reader = X509Certificate2.CreateFromPemFile($"{home}/reader.pem", $"{home}/reader.key");
    using var client = new TcpClient { NoDelay=true };
    int port = test ? 19995 : int.Parse(Environment.GetEnvironmentVariable("OLK15_BRIDGE_PORT") ?? "19994");
    await client.ConnectAsync("127.0.0.1", port);
    using var stream = new SslStream(client.GetStream(),false,(_, peer, _, _) =>
        peer != null && peer.GetRawCertData().AsSpan().SequenceEqual(server.RawData) &&
        DateTime.Now >= server.NotBefore && DateTime.Now <= server.NotAfter);
    await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
        TargetHost = "localhost", ClientCertificates = [reader], EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
    });
    Console.Error.WriteLine("Reader connected. Keep this process running.");
    // IndexAsync returns the same immutable buffer until a generation changes.
    byte[]? sentIndex = null;
    byte[] unchanged = [1];
    var request = new byte[8];
    var frame = new byte[16*1024];
    while (true)
    {
        await stream.ReadExactlyAsync(request);
        uint validity = BinaryPrimitives.ReadUInt32BigEndian(request);
        uint uid = BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(4));
        ReadOnlyMemory<byte> response;
        if (validity == 0 && uid <= 1)
        {
            var current = await mailbox.IndexAsync();
            response = uid == 1 && ReferenceEquals(sentIndex,current) ? unchanged : current;
            sentIndex = current;
        }
        else response = mailbox.Fetch(validity,uid);
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)response.Length);
        if (response.Length <= frame.Length-4)
        {
            response.CopyTo(frame.AsMemory(4));
            try { await stream.WriteAsync(frame.AsMemory(0,response.Length+4)); }
            finally { Array.Clear(frame,4,response.Length); }
        }
        else
        {
            await stream.WriteAsync(frame.AsMemory(0,4));
            await stream.WriteAsync(response);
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
    if (error is AuthenticationException) Console.Error.WriteLine(error.InnerException?.Message ?? error.Message);
    Console.Error.WriteLine($"Reader stopped ({error.GetType().Name}). Check the catalog, account binding and Docker service.");
    return 1;
}
