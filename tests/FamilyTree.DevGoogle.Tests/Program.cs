using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Text.Json;
using FamilyTree.DevGoogle;
using DevGoogleProgram = FamilyTree.DevGoogle.Program;

if (args.Length > 0 && args[0] == "--child-check")
{
    var okay = Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is null &&
        Environment.GetEnvironmentVariable("DOTNET_Kestrel__Endpoints__Evil__Url") is null &&
        Environment.GetEnvironmentVariable("FAMILYTREE_OIDC_MICROSOFT_CLIENT_SECRET") is null &&
        Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") is null &&
        Environment.GetEnvironmentVariable("FAMILYTREE_OIDC_GOOGLE_CLIENT_SECRET") == "fictional-secret" &&
        args.Skip(1).SequenceEqual(new[] { "--urls", "https://localhost:5182", "--contentRoot", Environment.CurrentDirectory });
    return okay ? 0 : 1;
}
if (args.Length > 0 && args[0] == "--child-exit-fail")
    return 7;
if (args.Length > 0 && args[0] == "--child-sleep")
{
    await Task.Delay(TimeSpan.FromSeconds(30));
    return 0;
}

var credentials = new Credentials("fictional-client-id", "fictional-secret");
Check(!credentials.ToString()!.Contains("fictional"), "credentials do not stringify");
foreach (var value in new[] { "", " ", " padded ", "line\nbreak", new string('x', 1001) })
{
    ExpectFailure(() => new Credentials(value, "valid"), "invalid client id");
    ExpectFailure(() => new Credentials("valid", value), "invalid secret");
}

// CredentialPayloadCodec cross-platform tests
{
    var encoded = CredentialPayloadCodec.Serialize(credentials);
    var decoded = CredentialPayloadCodec.Deserialize(encoded);
    Check(decoded.ClientId == credentials.ClientId && decoded.ClientSecret == credentials.ClientSecret, "payload round trip");
    ExpectFailure(() => CredentialPayloadCodec.Deserialize([]), "empty payload rejected");
    ExpectFailure(() => CredentialPayloadCodec.Deserialize(new byte[CredentialPayloadCodec.MaxBlobBytes + 1]), "oversized payload rejected");
    ExpectFailure(() => CredentialPayloadCodec.Deserialize(Encoding.UTF8.GetBytes("[\"only-one\"]")), "single-element payload rejected");
    ExpectFailure(() => CredentialPayloadCodec.Deserialize(Encoding.UTF8.GetBytes("null")), "null payload rejected");
    // Escaped control-free multibyte characters exceeding 2560 bytes when serialized
    var largeCreds = new Credentials(new string('\u00E9', 900), new string('\u00E9', 900));
    ExpectFailure(() => CredentialPayloadCodec.Serialize(largeCreds), "oversized serialized payload rejected");
}

// Path safety tests (JoinChildPath / ResolveSiblingApiPath)
{
    var joined = ApiLauncher.JoinChildPath("base", "sub", "file.exe");
    Check(joined == Path.Join("base", "sub", "file.exe"), "JoinChildPath joins relative segments");
    ExpectFailure(() => ApiLauncher.JoinChildPath("", "sub"), "blank base rejected");
    ExpectFailure(() => ApiLauncher.JoinChildPath("base", ""), "blank segment rejected");
    ExpectFailure(() => ApiLauncher.JoinChildPath("base", "."), "dot segment rejected");
    ExpectFailure(() => ApiLauncher.JoinChildPath("base", ".."), "dot-dot segment rejected");
    ExpectFailure(() => ApiLauncher.JoinChildPath("base", "/rooted"), "rooted unix segment rejected");
    ExpectFailure(() => ApiLauncher.JoinChildPath("base", "a/b"), "nested slash segment rejected");
    ExpectFailure(() => ApiLauncher.JoinChildPath("base", "a\\b"), "nested backslash segment rejected");
    ExpectFailure(() => ApiLauncher.ResolveSiblingApiPath(""), "blank base directory rejected");
    ExpectFailure(() => ApiLauncher.ResolveSiblingApiPath(Path.GetPathRoot(Environment.CurrentDirectory)!), "root directory without parent rejected");
    var sampleDir = Path.Join(Path.GetTempPath(), "FamilyTree.DevGoogle.Sample", "FamilyTree.DevGoogle");
    var siblingApi = ApiLauncher.ResolveSiblingApiPath(sampleDir);
    Check(siblingApi == Path.Join(Path.GetTempPath(), "FamilyTree.DevGoogle.Sample", "FamilyTree.Api", "FamilyTree.Api.dll"),
        "ResolveSiblingApiPath locates sibling API dll");
}

// Program.RunAsync, ExecuteCommandAsync, ReadHidden cross-platform tests
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    Check(await DevGoogleProgram.RunAsync(["--help"], true, _ => Task.FromResult(99), stdout, stderr) == 0 &&
          stdout.ToString().Contains("FamilyTree Google developer launcher", StringComparison.Ordinal), "help exits 0");
}
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    Check(await DevGoogleProgram.RunAsync(["-h"], false, _ => Task.FromResult(99), stdout, stderr) == 0, "short help exits 0");
}
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    Check(await DevGoogleProgram.RunAsync(["unknown"], true, _ => Task.FromResult(99), stdout, stderr) == 2 &&
          stderr.ToString().Contains("FamilyTree Google developer launcher", StringComparison.Ordinal), "invalid arg exits 2");
}
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    Check(await DevGoogleProgram.RunAsync(["status"], false, _ => Task.FromResult(99), stdout, stderr) == 1 &&
          stderr.ToString().Contains("Windows Credential Manager", StringComparison.Ordinal), "non-Windows exits 1");
}

Exception[] handledExceptions =
[
    new ArgumentException("fictional-secret-arg"),
    new InvalidOperationException("fictional-secret-invalid"),
    new IOException("fictional-secret-io"),
    new JsonException("fictional-secret-json"),
    new NotSupportedException("fictional-secret-notsupported"),
    new OperationCanceledException("fictional-secret-cancel"),
    new SecurityException("fictional-secret-security"),
    new UnauthorizedAccessException("fictional-secret-unauth"),
    new Win32Exception(5, "fictional-secret-win32")
];
foreach (var ex in handledExceptions)
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    var code = await DevGoogleProgram.RunAsync(["status"], true, _ => Task.FromException<int>(ex), stdout, stderr);
    var errText = stderr.ToString();
    Check(code == 1 && errText.Contains("No details were logged", StringComparison.Ordinal) &&
          !errText.Contains("fictional-secret", StringComparison.Ordinal),
        $"sanitized failure for {ex.GetType().Name}");
}

// ExecuteCommandAsync lifecycle tests
{
    var fakeStore = new InMemoryCredentialStore();
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();

    Check(await DevGoogleProgram.ExecuteCommandAsync("status", fakeStore, () => false, _ => "", _ => Task.FromResult(0), stdout, stderr) == 1,
        "status returns 1 when unconfigured");
    Check(await DevGoogleProgram.ExecuteCommandAsync("start", fakeStore, () => false, _ => "", _ => Task.FromResult(0), stdout, stderr) == 1,
        "start returns 1 when unconfigured");
    Check(await DevGoogleProgram.ExecuteCommandAsync("remove", fakeStore, () => false, _ => "", _ => Task.FromResult(0), stdout, stderr) == 0,
        "remove returns 0 when already absent");

    var redirectedFailed = false;
    try
    {
        await DevGoogleProgram.ExecuteCommandAsync("setup", fakeStore, () => true, _ => "", _ => Task.FromResult(0), stdout, stderr);
    }
    catch (InvalidOperationException) { redirectedFailed = true; }
    Check(redirectedFailed, "setup rejects redirected console");

    var answers = new Queue<string>(["fictional-id-1", "fictional-secret-1"]);
    Check(await DevGoogleProgram.ExecuteCommandAsync("setup", fakeStore, () => false, _ => answers.Dequeue(), _ => Task.FromResult(0), stdout, stderr) == 0,
        "setup saves credentials");
    Check(fakeStore.Read()?.ClientId == "fictional-id-1", "setup persisted credentials");
    Check(await DevGoogleProgram.ExecuteCommandAsync("setup", fakeStore, () => false, _ => throw new Exception("should not prompt"), _ => Task.FromResult(0), stdout, stderr) == 0,
        "setup is idempotent when already configured");
    Check(await DevGoogleProgram.ExecuteCommandAsync("status", fakeStore, () => false, _ => "", _ => Task.FromResult(0), stdout, stderr) == 0,
        "status returns 0 when configured");

    var updateAnswers = new Queue<string>(["fictional-id-2", "fictional-secret-2"]);
    Check(await DevGoogleProgram.ExecuteCommandAsync("update", fakeStore, () => false, _ => updateAnswers.Dequeue(), _ => Task.FromResult(0), stdout, stderr) == 0,
        "update replaces credentials");
    Check(fakeStore.Read()?.ClientId == "fictional-id-2", "update persisted new credentials");

    Credentials? launchedWith = null;
    Check(await DevGoogleProgram.ExecuteCommandAsync("start", fakeStore, () => false, _ => "", c => { launchedWith = c; return Task.FromResult(0); }, stdout, stderr) == 0 &&
          launchedWith?.ClientId == "fictional-id-2", "start invokes launcher with stored credentials");

    Check(await DevGoogleProgram.ExecuteCommandAsync("remove", fakeStore, () => false, _ => "", _ => Task.FromResult(0), stdout, stderr) == 0 &&
          fakeStore.Read() is null, "remove clears stored credentials");
}

// ReadHidden cross-platform tests
{
    static ConsoleKeyInfo Key(char c, ConsoleKey k = ConsoleKey.A) => new(c, k, false, false, false);
    var keys = new Queue<ConsoleKeyInfo>([
        Key('\b', ConsoleKey.Backspace),
        Key('a'), Key('b'),
        Key('\b', ConsoleKey.Backspace),
        Key('c'),
        Key('\r', ConsoleKey.Enter)
    ]);
    using var stdout = new StringWriter();
    Check(DevGoogleProgram.ReadHidden("Prompt: ", () => keys.Dequeue(), stdout) == "ac", "ReadHidden handles backspace and enter");

    var escKeys = new Queue<ConsoleKeyInfo>([Key('\x1b', ConsoleKey.Escape)]);
    var cancelled = false;
    try { DevGoogleProgram.ReadHidden("Prompt: ", () => escKeys.Dequeue(), stdout); }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled, "ReadHidden cancels on Escape");

    var ctrlKeys = new Queue<ConsoleKeyInfo>([Key('\t', ConsoleKey.Tab)]);
    ExpectFailure(() => DevGoogleProgram.ReadHidden("Prompt: ", () => ctrlKeys.Dequeue(), stdout), "ReadHidden rejects control chars");

    var paddedKeys = new Queue<ConsoleKeyInfo>([Key(' '), Key('a'), Key('\r', ConsoleKey.Enter)]);
    ExpectFailure(() => DevGoogleProgram.ReadHidden("Prompt: ", () => paddedKeys.Dequeue(), stdout), "ReadHidden rejects padded input");

    var emptyKeys = new Queue<ConsoleKeyInfo>([Key('\r', ConsoleKey.Enter)]);
    ExpectFailure(() => DevGoogleProgram.ReadHidden("Prompt: ", () => emptyKeys.Dequeue(), stdout), "ReadHidden rejects empty input");

    var tooLongKeys = new Queue<ConsoleKeyInfo>(Enumerable.Repeat(Key('x'), 1001));
    ExpectFailure(() => DevGoogleProgram.ReadHidden("Prompt: ", () => tooLongKeys.Dequeue(), stdout), "ReadHidden rejects >1000 chars");
}

var poison = new Dictionary<string, string>
{
    ["ASPNETCORE_URLS"] = "http://0.0.0.0:1234",
    ["DOTNET_Kestrel__Endpoints__Evil__Url"] = "http://0.0.0.0:1234",
    ["ASPNETCORE_FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "fictional-other",
    ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_SECRET"] = "fictional-other-secret",
    ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "https://example.invalid",
    ["ASPNETCORE_CONTENTROOT"] = "hostile",
    ["DOTNET_ENVIRONMENT"] = "Development",
    ["Kestrel__Endpoints__Evil__Url"] = "http://0.0.0.0:1234",
    ["Logging__LogLevel__Default"] = "Trace",
    ["EXTRA_CONFIG"] = "hostile"
};
foreach (var pair in poison) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
var root = Environment.CurrentDirectory;
var start = ApiLauncher.CreateStartInfo("dotnet", "api.dll", root, "windows", "profile", "roaming", "local", credentials);
Check(start.ArgumentList.SequenceEqual(new[] { "api.dll", "--urls", "https://localhost:5182", "--contentRoot", root }), "fixed launch arguments");
Check(!start.ArgumentList.Any(x => x.Contains("fictional")), "arguments contain no credentials");
Check(start.WorkingDirectory == root && start.RedirectStandardOutput && start.RedirectStandardError && !start.UseShellExecute, "isolated process and output");
foreach (var pair in poison.Where(p => p.Key is not ("DOTNET_ENVIRONMENT" or "Logging__LogLevel__Default")))
    Check(!start.Environment.ContainsKey(pair.Key), "hostile configuration removed");
Check(start.Environment["DOTNET_ENVIRONMENT"] == "Production", "production host environment");
Check(start.Environment["Logging__LogLevel__Default"] == "None", "logging disabled");
Check(start.Environment["AllowedHosts"] == "localhost", "host filtering");
Check(start.Environment["FAMILYTREE_OTLP_ENABLED"] == "false", "telemetry disabled");
var emptyWindowsStart = ApiLauncher.CreateStartInfo("dotnet", "api.dll", root, "", "profile", "roaming", "local", credentials);
Check(emptyWindowsStart.Environment["PATH"] == "System32", "empty windows path falls back to System32");

var runtimeTestRoot = Path.Join(Path.GetTempPath(), "FamilyTree.DevGoogle.Tests-" + Guid.NewGuid().ToString("N"));
var machineRoot = Path.Join(runtimeTestRoot, "program-files");
var userRoot = Path.Join(runtimeTestRoot, "local");
var machineRuntime = Path.Join(machineRoot, "dotnet", "dotnet.exe");
var userRuntime = Path.Join(userRoot, "Microsoft", "dotnet", "dotnet.exe");
try
{
    ExpectFailure(() => ApiLauncher.FindDotnet(machineRoot, userRoot), "missing runtime rejected");
    Directory.CreateDirectory(Path.GetDirectoryName(userRuntime)!);
    File.WriteAllText(userRuntime, "");
    ExpectFailure(() => ApiLauncher.FindDotnet(machineRoot, userRoot), "incomplete user runtime rejected");
    AddFrameworks(Path.GetDirectoryName(userRuntime)!, "10.0.0");
    ExpectFailure(() => ApiLauncher.FindDotnet(machineRoot, userRoot), "old user runtime rejected");
    AddFrameworks(Path.GetDirectoryName(userRuntime)!, "11.0.0");
    Check(ApiLauncher.FindDotnet(machineRoot, userRoot) == userRuntime, "per-user runtime selected");
    Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(userRuntime)!, "shared", "Microsoft.AspNetCore.App", "11.0.1"));
    ExpectFailure(() => ApiLauncher.FindDotnet(machineRoot, userRoot), "incompatible user framework patches rejected");
    Directory.CreateDirectory(Path.GetDirectoryName(machineRuntime)!);
    File.WriteAllText(machineRuntime, "");
    AddFrameworks(Path.GetDirectoryName(machineRuntime)!, "11.0.1");
    Check(ApiLauncher.FindDotnet(machineRoot, userRoot) == machineRuntime, "newest compatible runtime selected");
    Directory.Delete(Path.Join(Path.GetDirectoryName(userRuntime)!, "shared", "Microsoft.AspNetCore.App", "11.0.1"));
    Check(ApiLauncher.FindDotnet(machineRoot, userRoot) == machineRuntime, "newer machine runtime preferred");
    Directory.Delete(Path.Join(Path.GetDirectoryName(userRuntime)!, "shared", "Microsoft.AspNetCore.App", "11.0.0"));
    Check(ApiLauncher.FindDotnet(machineRoot, userRoot) == machineRuntime, "compatible machine runtime selected");
    // Same AspNetCore patch, higher NETCore patch wins, and non-version folders are ignored
    Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(userRuntime)!, "shared", "Microsoft.AspNetCore.App", "11.0.1"));
    Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(userRuntime)!, "shared", "Microsoft.NETCore.App", "11.0.1"));
    Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(userRuntime)!, "shared", "Microsoft.NETCore.App", "not-a-version"));
    Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(machineRuntime)!, "shared", "Microsoft.NETCore.App", "11.0.2"));
    Check(ApiLauncher.FindDotnet(machineRoot, userRoot) == machineRuntime, "higher NETCore patch wins when AspNetCore patch ties");
}
finally { if (Directory.Exists(runtimeTestRoot)) Directory.Delete(runtimeTestRoot, recursive: true); }

var dotnet = Environment.ProcessPath ?? throw new Exception("No runtime executable.");
if (Path.GetFileNameWithoutExtension(dotnet).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
{
    var assembly = typeof(Credentials).Assembly.Location;
    var cli = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true };
    cli.ArgumentList.Add(assembly);
    cli.ArgumentList.Add("fictional-argument-secret");
    using var p = Process.Start(cli) ?? throw new Exception("Could not start launcher.");
    var output = await p.StandardOutput.ReadToEndAsync() + await p.StandardError.ReadToEndAsync();
    await p.WaitForExitAsync();
    Check(p.ExitCode == 2 && !output.Contains("fictional-argument-secret"), "invalid arguments are never echoed");

    if (!OperatingSystem.IsWindows())
    {
        var unsupported = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true };
        unsupported.ArgumentList.Add(assembly);
        unsupported.ArgumentList.Add("start");
        using var p2 = Process.Start(unsupported) ?? throw new Exception("Could not start launcher.");
        var result = await p2.StandardOutput.ReadToEndAsync() + await p2.StandardError.ReadToEndAsync();
        await p2.WaitForExitAsync();
        Check(p2.ExitCode == 1 && result.Contains("Windows") && !result.Contains("fictional"), "non-Windows fails closed");
    }

    var testAssembly = System.Reflection.Assembly.GetExecutingAssembly().Location;
    var child = ApiLauncher.CreateStartInfo(dotnet, testAssembly, root,
        Environment.GetEnvironmentVariable("SystemRoot") ?? "", root, root, root, credentials);
    child.ArgumentList.Insert(1, "--child-check");
    using (var stdout = new StringWriter())
    using (var stderr = new StringWriter())
    {
        var exit0 = await ApiLauncher.RunProcessAsync(child, CancellationToken.None, stdout, stderr);
        Check(exit0 == 0 && stdout.ToString().Contains("Starting local API", StringComparison.Ordinal),
            "RunProcessAsync succeeds and passes only intended settings");
    }

    var failChild = ApiLauncher.CreateStartInfo(dotnet, testAssembly, root,
        Environment.GetEnvironmentVariable("SystemRoot") ?? "", root, root, root, credentials);
    failChild.ArgumentList.Insert(1, "--child-exit-fail");
    using (var stdout = new StringWriter())
    using (var stderr = new StringWriter())
    {
        var exit1 = await ApiLauncher.RunProcessAsync(failChild, CancellationToken.None, stdout, stderr);
        Check(exit1 == 1 && stderr.ToString().Contains("API stopped", StringComparison.Ordinal),
            "RunProcessAsync maps non-zero child exit code to 1");
    }

    var sleepChild = ApiLauncher.CreateStartInfo(dotnet, testAssembly, root,
        Environment.GetEnvironmentVariable("SystemRoot") ?? "", root, root, root, credentials);
    sleepChild.ArgumentList.Insert(1, "--child-sleep");
    using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250)))
    using (var stdout = new StringWriter())
    using (var stderr = new StringWriter())
    {
        var cancelExit = await ApiLauncher.RunProcessAsync(sleepChild, cts.Token, stdout, stderr);
        Check(cancelExit == 0, "RunProcessAsync terminates child cleanly on cancellation");
    }
}
else
    throw new Exception("Run tests via dotnet, not an apphost.");

if (args.Length == 2 && args[0] == "--integration-api")
    await TestApi(args[1], credentials);
if (OperatingSystem.IsWindows()) TestWindowsStore();
else Console.WriteLine("Windows Credential Manager lifecycle tests skipped on this platform.");
Console.WriteLine("Launcher tests passed.");
return 0;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void AddFrameworks(string root, string version)
{
    foreach (var framework in new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App" })
        Directory.CreateDirectory(Path.Join(root, "shared", framework, version));
}

static void ExpectFailure(Action action, string message)
{
    try { action(); }
    catch (InvalidOperationException) { return; }
    throw new Exception(message);
}

static async Task TestApi(string api, Credentials credentials)
{
    var parent = Path.Join(AppContext.BaseDirectory, "isolation-" + Guid.NewGuid().ToString("N"));
    var content = Path.Join(parent, "empty");
    var hostile = Path.Join(parent, "hostile");
    Directory.CreateDirectory(content);
    Directory.CreateDirectory(hostile);
    await File.WriteAllTextAsync(Path.Join(hostile, "appsettings.json"),
        """{"Kestrel":{"Endpoints":{"Evil":{"Url":"http://0.0.0.0:5183"}}},"FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID":"bad"}""");
    Environment.SetEnvironmentVariable("ASPNETCORE_CONTENTROOT", hostile);
    var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var start = ApiLauncher.CreateStartInfo(Environment.ProcessPath!, Path.GetFullPath(api), content,
        Environment.GetEnvironmentVariable("SystemRoot") ?? "", profile,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), credentials);
    if (!OperatingSystem.IsWindows()) start.Environment["HOME"] = profile;
    try
    {
        using var process = Process.Start(start) ?? throw new Exception("Could not start API.");
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
            HttpResponseMessage? response = null;
            for (var i = 0; i < 50 && response is null && !process.HasExited; i++)
            {
                try { response = await client.GetAsync("https://localhost:5182/auth/providers"); }
                catch (HttpRequestException) { await Task.Delay(100); }
            }
            Check(response is not null && response.StatusCode == HttpStatusCode.OK, "API started on localhost HTTPS");
            using (response)
            {
                var body = await response!.Content.ReadAsStringAsync();
                Check(body.Contains("google") && !body.Contains("microsoft") && !body.Contains("fictional"), "only Google is configured without credential disclosure");
            }
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(x => x.Port == 5182).ToArray();
            Check(listeners.Length > 0 && listeners.All(x => IPAddress.IsLoopback(x.Address)), "listeners restricted to loopback");
            Check(!IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x => x.Port == 5183), "hostile content root not loaded");
            using var badHost = new HttpRequestMessage(HttpMethod.Get, "https://localhost:5182/health");
            badHost.Headers.Host = "example.invalid";
            using var denied = await client.SendAsync(badHost);
            Check(denied.StatusCode == HttpStatusCode.BadRequest, "foreign host denied");
            using var microsoft = await client.GetAsync("https://localhost:5182/auth/login/microsoft");
            Check(microsoft.StatusCode == HttpStatusCode.NotFound, "Microsoft is not enabled");
            using var records = await client.GetAsync("https://localhost:5182/api/v1/people");
            Check(records.StatusCode == HttpStatusCode.NotImplemented, "private records remain unavailable");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
        }
    }
    finally { Directory.Delete(parent, recursive: true); }
}

[SupportedOSPlatform("windows")]
static void TestWindowsStore()
{
    var store = new WindowsCredentialStore("FamilyTree.DevGoogle.Tests." + Guid.NewGuid().ToString("N"));
    try
    {
        Check(store.Read() is null, "store initially empty");
        store.Remove();
        var first = new Credentials("fictional-id-one", "fictional-secret-one");
        store.Write(first);
        var read = store.Read();
        Check(read?.ClientId == first.ClientId && read.ClientSecret == first.ClientSecret, "store round trip");
        var replacement = new Credentials("fictional-id-two", "fictional-secret-two");
        store.Write(replacement);
        read = store.Read();
        Check(read?.ClientId == replacement.ClientId && read.ClientSecret == replacement.ClientSecret, "store update");
        store.Remove();
        store.Remove();
        Check(store.Read() is null, "store removal idempotent");
    }
    finally { store.Remove(); }
}

sealed class InMemoryCredentialStore : ICredentialStore
{
    private Credentials? _current;
    public Credentials? Read() => _current;
    public void Write(Credentials values) => _current = values;
    public void Remove() => _current = null;
}
