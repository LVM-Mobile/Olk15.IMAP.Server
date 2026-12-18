using System.Text;
using System.Text.Json;
using Olk15.Profile;

internal static class InventoryCommand
{
    internal static int Run(string[] args)
    {
        long id = 0;
        if (!OperatingSystem.IsMacOS() || args.Length > 2 ||
            (args.Length == 2 && (!long.TryParse(args[1], out id) || id < 1)))
        {
            Console.Error.WriteLine("macOS: --inventory-test-data [positive account ID]");
            return 2;
        }
        long? account = args.Length == 2 ? id : null;
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var report = RecoveryInventory.Scan(TestMailbox.Root, account, stop.Token);
            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception) when (stop.IsCancellationRequested) { return 130; }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Inventory failed ({error.GetType().Name}). Check the offline fixture and account selection.");
            return 1;
        }
    }
}
