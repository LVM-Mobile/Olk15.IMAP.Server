using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

if (args is not (["probe", _] or ["bind" or "serve", _, _] or ["bind" or "serve", _, _, "--allow-partial"]))
{
    Console.Error.WriteLine("Pst probe FILE | Pst bind|serve FILE INSTANCE [--allow-partial]");
    return 2;
}

try
{
    if (args[0] == "probe")
    {
        using var preview = Open(args[1]);
        return preview.Accepted == 0 ? 3 : 0;
    }
    if (!System.Text.RegularExpressions.Regex.IsMatch(args[2], @"\A[a-z0-9][a-z0-9-]{0,31}\z")) return 2;
    string? root = Environment.GetEnvironmentVariable("PST_STATE_ROOT");
    if (string.IsNullOrEmpty(root)) root = Path.GetFullPath(".local");
    if (!Path.IsPathFullyQualified(root)) return 2;
    string home = Path.Combine(root, "pst-" + args[2]);
    if (!CredentialsReady(home))
    {
        Console.Error.WriteLine("Missing, expired or mismatched credentials. Run python3 init.py --pst INSTANCE and restart Compose.");
        return 2;
    }
    using var owner = new FileStream(Path.Combine(home, "reader.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);
    using var mailbox = Open(args[1]);
    mailbox.Bind(Path.Combine(home, "manifest.json"), args[0] == "bind", args.Length == 4);
    if (args[0] == "serve")
    {
        int port = int.Parse(Environment.GetEnvironmentVariable("PST_RELAY_PORT") ?? "39994");
        await ReaderRelay.RunAsync(mailbox, home, port, reconnect: true);
    }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"PST reader stopped ({error.GetType().Name}). Check source, exclusions and instance binding.");
    return 1;
}

static PstMailbox Open(string path)
{
    var box = new PstMailbox(path);
    Console.WriteLine($"reconstructed={box.Accepted} unsupported={box.Unsupported} conversion_failures={box.ConversionFailures} search_folders={box.SearchFolders}");
    return box;
}

static bool CredentialsReady(string home)
{
    try
    {
        using var reader = X509Certificate2.CreateFromPemFile(
            Path.Combine(home, "reader.pem"), Path.Combine(home, "reader.key"));
        using var server = X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(home, "server", "cert.pem")));
        using var trustedReader = X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(home, "server", "reader.pem")));
        var now = DateTime.UtcNow;
        return reader.RawData.AsSpan().SequenceEqual(trustedReader.RawData) &&
            now >= reader.NotBefore.ToUniversalTime() && now < reader.NotAfter.ToUniversalTime() &&
            now >= server.NotBefore.ToUniversalTime() && now < server.NotAfter.ToUniversalTime();
    }
    catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
    {
        return false;
    }
}
