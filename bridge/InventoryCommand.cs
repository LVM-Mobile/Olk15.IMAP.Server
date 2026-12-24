using System.Text;
using System.Text.Json;
using Olk15.Profile;

internal static class InventoryCommand
{
    internal static async Task<int> RunAsync(string[] args)
    {
        bool live = args[0] == "--inventory-live";
        if (!OperatingSystem.IsMacOS() || (live ? args.Length != 3 : args.Length > 2) ||
            (args.Length > 1 && (!long.TryParse(args[^1], out var id) || id < 1)))
        {
            Console.Error.WriteLine("macOS: --inventory-test-data [ACCOUNT_ID] | --inventory-live DATA_ROOT ACCOUNT_ID");
            return 2;
        }
        long? account = args.Length > 1 ? long.Parse(args[^1]) : null;
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string root = live ? Path.GetFullPath(args[1]) : TestMailbox.Root;
            string source = Path.Combine(root, live ? "Outlook.sqlite" : "Outlook.copy.sqlite");
            using (LiveFiles.OpenTestFile(source)) { }
            if (live) Console.Error.WriteLine("Capturing the SQLite catalog...");
            using var snapshot = live ? await MacCatalogCapture.CreateAsync(source, stop.Token) : null;
            if (live) Console.Error.WriteLine("Indexing attachment headers and scanning messages...");
            var report = RecoveryInventory.Scan(root, snapshot?.DatabasePath ?? source, account, stop.Token, live);
            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            // Preserve aggregate evidence while preventing use as a complete diagnostic report.
            return report.StructureReasonsComplete ? 0 : 2;
        }
        catch (Exception) when (stop.IsCancellationRequested) { return 130; }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Inventory failed ({error.GetType().Name}). Check the catalog and account selection.");
            return 1;
        }
    }
}
