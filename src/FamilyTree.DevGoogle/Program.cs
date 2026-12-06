using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using System.Text.Json;

namespace FamilyTree.DevGoogle;

internal interface ICredentialStore
{
    Credentials? Read();
    void Write(Credentials values);
    void Remove();
}

internal static class Program
{
    private const string Usage = """
        FamilyTree Google developer launcher (Windows only)
          setup   Configure credentials if not already present.
          update  Replace both credentials.
          status  Check whether credentials are present.
          remove  Remove credentials.
          start   Start the sibling FamilyTree.Api package on https://localhost:5182.

        Publish the API to a sibling directory named FamilyTree.Api and this
        launcher to FamilyTree.DevGoogle. Install the .NET runtime and a trusted
        ASP.NET Core HTTPS development certificate for the current user.
        Register https://localhost:5182/auth/callback/google with Google.
        Input requires an interactive console; do not record the screen or use
        a terminal that records keystrokes. Credentials are stored per user in
        Windows Credential Manager. Sign-in does not grant family access.
        """;

    private static Task<int> Main(string[] args) =>
        RunAsync(
            args,
            OperatingSystem.IsWindows(),
            command => OperatingSystem.IsWindows()
                ? RunWindows(command)
                : throw new PlatformNotSupportedException(),
            Console.Out,
            Console.Error);

    internal static async Task<int> RunAsync(
        string[] args,
        bool isWindows,
        Func<string, Task<int>> runWindows,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            stdout.WriteLine(Usage);
            return 0;
        }
        if (args.Length != 1 || args[0] is not ("setup" or "update" or "status" or "remove" or "start"))
        {
            stderr.WriteLine(Usage);
            return 2;
        }
        if (!isWindows)
        {
            stderr.WriteLine("Windows Credential Manager and Windows are required.");
            return 1;
        }
        try
        {
            return await runWindows(args[0]);
        }
        catch (ArgumentException) { return ReportFailure(stderr); }
        catch (InvalidOperationException) { return ReportFailure(stderr); }
        catch (IOException) { return ReportFailure(stderr); }
        catch (JsonException) { return ReportFailure(stderr); }
        catch (NotSupportedException) { return ReportFailure(stderr); }
        catch (OperationCanceledException) { return ReportFailure(stderr); }
        catch (SecurityException) { return ReportFailure(stderr); }
        catch (UnauthorizedAccessException) { return ReportFailure(stderr); }
        catch (Win32Exception) { return ReportFailure(stderr); }
    }

    private static int ReportFailure(TextWriter stderr)
    {
        stderr.WriteLine("Operation failed. No details were logged; check the credential store, API package, runtime and HTTPS development certificate.");
        return 1;
    }

    [SupportedOSPlatform("windows")]
    private static Task<int> RunWindows(string command) =>
        ExecuteCommandAsync(
            command,
            new WindowsCredentialStore(),
            () => Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected,
            prompt => ReadHidden(prompt, () => Console.ReadKey(intercept: true), Console.Out),
            ApiLauncher.RunAsync,
            Console.Out,
            Console.Error);

    internal static async Task<int> ExecuteCommandAsync(
        string command,
        ICredentialStore store,
        Func<bool> isConsoleRedirected,
        Func<string, string> readHidden,
        Func<Credentials, Task<int>> launchApi,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (command == "remove")
        {
            store.Remove();
            stdout.WriteLine("Credentials removed or already absent.");
            return 0;
        }
        var current = store.Read();
        if (command == "status" || (command == "setup" && current is not null))
        {
            stdout.WriteLine(current is null ? "Credentials are not configured." : "Credentials are configured.");
            return current is null ? 1 : 0;
        }
        if (command is "setup" or "update")
        {
            if (isConsoleRedirected())
                throw new InvalidOperationException();
            var id = readHidden("Google client ID: ");
            var secret = readHidden("Google client secret: ");
            store.Write(new Credentials(id, secret));
            stdout.WriteLine("Credentials saved.");
            return 0;
        }
        if (current is null)
        {
            stderr.WriteLine("Credentials are not configured.");
            return 1;
        }
        return await launchApi(current);
    }

    internal static string ReadHidden(string prompt, Func<ConsoleKeyInfo> readKey, TextWriter stdout)
    {
        stdout.Write(prompt);
        var value = new System.Text.StringBuilder();
        while (true)
        {
            var key = readKey();
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException();
            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0) value.Length--;
            }
            else if (!char.IsControl(key.KeyChar) && value.Length < 1000)
                value.Append(key.KeyChar);
            else
                throw new InvalidOperationException();
        }
        stdout.WriteLine();
        var result = value.ToString();
        if (string.IsNullOrWhiteSpace(result) || result != result.Trim())
            throw new InvalidOperationException();
        return result;
    }
}
