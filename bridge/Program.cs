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
    int port = test ? 19995 : int.Parse(Environment.GetEnvironmentVariable("OLK15_BRIDGE_PORT") ?? "19994");
    bool reconnect = !test && Environment.GetEnvironmentVariable("OLK15_DESKTOP_RECONNECT") == "1";
    await ReaderRelay.RunAsync(mailbox, home, port, reconnect);
    return 0;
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
