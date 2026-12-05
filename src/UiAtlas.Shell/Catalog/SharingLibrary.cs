using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UiAtlas.Shell.Catalog;

internal sealed record MapRepository(string Name, string Visibility, bool CanPublish);
internal sealed record MapReceipt(string Repository, string Application, string Revision, bool Editable, string MapId, DateTimeOffset InstalledAt, string? DraftRef = null);
internal sealed record SharingLibrary(string? Account, MapRepository[] Repositories, MapReceipt[] Receipts)
{
    internal static SharingLibrary Empty => new(null, [], []);
}

internal sealed class SharingStore(string catalogRoot)
{
    private readonly string _path = Path.Combine(catalogRoot, "github-sharing-v1.json");
    public SharingLibrary Read()
    {
        if (!File.Exists(_path)) return SharingLibrary.Empty;
        using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<SharingLibrary>(file) ?? throw new InvalidDataException("The sharing library could not be read.");
    }

    public void Update(Func<SharingLibrary, SharingLibrary> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var lease = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var updated = change(Read());
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Create(temporary)) JsonSerializer.Serialize(output, updated);
            File.Move(temporary, _path, true);
        }
        finally { File.Delete(temporary); }
    }
}

internal static class GitHubCredentials
{
    public static async Task<string> Token(string account, CancellationToken token)
    {
        CheckAccount(account);
        var result = await Git(["credential-manager", "get"], $"protocol=https\nhost=github.com\nusername={account}\n\n", token);
        return result.Split('\n').Select(s => s.TrimEnd('\r')).FirstOrDefault(s => s.StartsWith("password=", StringComparison.Ordinal))?[9..]
            ?? throw new IOException("Sign in again to access this GitHub account.");
    }

    public static async Task Login(string account, CancellationToken token)
    {
        CheckAccount(account);
        await Git(["credential-manager", "github", "login", "--browser", "--username", account], null, token);
    }

    private static void CheckAccount(string account)
    {
        if (!Regex.IsMatch(account, @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}\z"))
            throw new ArgumentException("Enter a GitHub username.");
    }

    private static async Task<string> Git(string[] arguments, string? input, CancellationToken token)
    {
        var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath(),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (input is not null) start.Environment["GCM_INTERACTIVE"] = "never";
        using var process = Process.Start(start) ?? throw new IOException("Install Git for Windows with Git Credential Manager.");
        using var cancel = token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        if (input is not null) await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        await process.WaitForExitAsync(token);
        await error;
        var result = await output;
        if (process.ExitCode != 0) throw new IOException("Git Credential Manager could not authenticate. Check Git for Windows and sign in again.");
        return result;
    }
}
