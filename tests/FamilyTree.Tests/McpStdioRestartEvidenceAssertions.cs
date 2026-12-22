using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class McpStdioRestartEvidenceAssertions
{
    private const string ProbeName = "Fictional Restart Probe";

    [ModuleInitializer]
    internal static void Run()
    {
        var root = FindRepoRoot();
        var dll = EnsureServerBuilt(root);
        using (var first = StartServer(dll))
        {
            try
            {
                var tools = Handshake(first);
                CheckPeople(CallTool(first, tools, "listdemopeople",
                    new JsonObject { ["limit"] = 32 }));
                CheckPending(CallTool(first, tools, "proposedemoperson",
                    new JsonObject { ["displayName"] = ProbeName }));
                CheckDraft(CallTool(first, tools, "listdemodrafts", new JsonObject()), present: true);
            }
            finally
            {
                Stop(first);
            }
        }

        using (var second = StartServer(dll))
        {
            try
            {
                var tools = Handshake(second);
                CheckDraft(CallTool(second, tools, "listdemodrafts", new JsonObject()), present: false);
                CheckPeople(CallTool(second, tools, "listdemopeople", new JsonObject()));
            }
            finally
            {
                Stop(second);
            }
        }

        Console.WriteLine("PASS MCP stdio ListDemoPeople and restart drops in-memory drafts");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Join(dir.FullName, "FamilyTree.slnx")))
            dir = dir.Parent;
        return dir?.FullName ??
               throw new InvalidOperationException("MCP stdio evidence could not find the repository root.");
    }

    private static string EnsureServerBuilt(string root)
    {
        var configuration = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        var alternate = configuration == "Release" ? "Debug" : "Release";
        var dll = DllPath(root, configuration);
        if (File.Exists(dll))
            return dll;
        dll = DllPath(root, alternate);
        if (File.Exists(dll))
            return dll;
        dll = DllPath(root, configuration);

        using var build = Process.Start(new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"build \"{Path.Join(root, "src", "FamilyTree.Mcp", "FamilyTree.Mcp.csproj")}\" --configuration {configuration} --nologo -v q",
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("MCP stdio evidence could not start a build.");
        build.OutputDataReceived += (_, _) => { };
        build.ErrorDataReceived += (_, _) => { };
        build.BeginOutputReadLine();
        build.BeginErrorReadLine();
        if (!build.WaitForExit(120000))
        {
            try { build.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw new InvalidOperationException("MCP stdio evidence server is not built.");
        }
        if (build.ExitCode != 0 || !File.Exists(dll))
            throw new InvalidOperationException("MCP stdio evidence server is not built.");
        return dll;
    }

    private static McpStdioSession StartServer(string dll)
    {
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"exec \"{dll}\"",
            WorkingDirectory = Path.GetDirectoryName(dll)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        start.Environment.Remove("ASPNETCORE_URLS");
        start.Environment.Remove("ASPNETCORE_HTTP_PORTS");
        foreach (var key in start.Environment.Keys.Where(IsInheritedProfilerVariable).ToArray())
            start.Environment.Remove(key);
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        var process = Process.Start(start) ??
                      throw new InvalidOperationException("MCP stdio process did not start.");
        var session = new McpStdioSession(process);
        if (!session.WaitUntilReading(TimeSpan.FromSeconds(20)))
            throw new InvalidOperationException(
                "MCP stdio server did not start reading. " + session.StderrHint());
        return session;
    }

    private static bool IsInheritedProfilerVariable(string key) =>
        key.Contains("PROFILER", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("COVERAGE", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("DiagnosticPort", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("MODIFIABLE_ASSEMBLIES", StringComparison.OrdinalIgnoreCase);

    private static string DllPath(string root, string configuration) =>
        Path.Join(root, "src", "FamilyTree.Mcp", "bin", configuration, "net11.0", "FamilyTree.Mcp.dll");

    private static Dictionary<string, string> Handshake(McpStdioSession session)
    {
        session.Send(1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "familytree-restart-evidence",
                ["version"] = "0.1.0"
            }
        });
        var initialized = session.Response(1);
        if (!initialized.TryGetProperty("serverInfo", out _))
            throw new InvalidOperationException("MCP initialize response was incomplete.");
        session.Notify("notifications/initialized");
        session.Send(2, "tools/list", new JsonObject());
        var tools = session.Response(2).GetProperty("tools");
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tool in tools.EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString() ?? "";
            names[new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray())] = name;
        }

        foreach (var required in new[] { "listdemopeople", "proposedemoperson", "listdemodrafts" })
        {
            if (!names.ContainsKey(required))
                throw new InvalidOperationException("A required fictional MCP tool was not discovered.");
        }

        return names;
    }

    private static JsonElement CallTool(
        McpStdioSession session,
        Dictionary<string, string> tools,
        string normalizedName,
        JsonObject arguments)
    {
        var id = session.NextId();
        session.Send(id, "tools/call", new JsonObject
        {
            ["name"] = tools[normalizedName],
            ["arguments"] = arguments
        });
        var result = session.Response(id);
        if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
            throw new InvalidOperationException("MCP tool call failed.");
        if (result.TryGetProperty("content", out var content))
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var type) &&
                    type.GetString() == "text" &&
                    block.TryGetProperty("text", out var text) &&
                    text.GetString() is string raw)
                    return JsonDocument.Parse(raw).RootElement.Clone();
            }
        }

        if (result.TryGetProperty("structuredContent", out var structured))
            return structured.Clone();
        throw new InvalidOperationException("MCP tool did not return fictional JSON.");
    }

    private static void CheckPeople(JsonElement people)
    {
        if (people.ValueKind != JsonValueKind.Array ||
            people.GetArrayLength() is < 1 or > 32)
            throw new InvalidOperationException("ListDemoPeople did not return a bounded fictional list.");
        foreach (var person in people.EnumerateArray())
        {
            if (!person.TryGetProperty("id", out _) || !person.TryGetProperty("name", out var name))
                throw new InvalidOperationException("ListDemoPeople omitted a fictional id or name.");
            if (name.GetString()?.Contains("Jamula", StringComparison.OrdinalIgnoreCase) == true)
                throw new InvalidOperationException("ListDemoPeople returned a non-synthetic name.");
        }
    }

    private static void CheckPending(JsonElement staged)
    {
        if (staged.GetProperty("Status").GetString() != "pending" ||
            staged.GetProperty("Approved").GetBoolean() ||
            staged.GetProperty("Persisted").GetBoolean() ||
            staged.GetProperty("Summary").GetString() != ProbeName)
            throw new InvalidOperationException("The stdio person draft was not pending and unpersisted.");
    }

    private static void CheckDraft(JsonElement drafts, bool present)
    {
        if (drafts.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("ListDemoDrafts did not return a list.");
        var found = drafts.EnumerateArray().Any(draft =>
            draft.GetProperty("Summary").GetString() == ProbeName &&
            !draft.GetProperty("Approved").GetBoolean() &&
            !draft.GetProperty("Persisted").GetBoolean());
        if (found != present)
            throw new InvalidOperationException(present
                ? "The in-memory draft was not listed."
                : "An in-memory draft survived process restart.");
    }

    private static void Stop(McpStdioSession session)
    {
        try { session.Process.StandardInput.Close(); }
        catch (InvalidOperationException) { }
        if (!session.Process.WaitForExit(2000))
        {
            try { session.Process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            session.Process.WaitForExit(2000);
        }
    }

    private sealed class McpStdioSession : IDisposable
    {
        private readonly Queue<string> _lines = new();
        private readonly StringBuilder _stderr = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly Task _reader;
        private int _nextId = 3;
        private bool _stdoutClosed;

        public McpStdioSession(Process process)
        {
            Process = process;
            process.ErrorDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data is null)
                    return;
                lock (_stderr)
                {
                    if (_stderr.Length < 800)
                        _stderr.Append(eventArgs.Data).Append(' ');
                }
            };
            process.BeginErrorReadLine();
            _reader = Task.Run(() =>
            {
                try
                {
                    while (Process.StandardOutput.ReadLine() is string line)
                    {
                        lock (_lines) _lines.Enqueue(line);
                        _signal.Release();
                    }
                }
                catch (ObjectDisposedException) { }
                catch (IOException) { }
                finally
                {
                    _stdoutClosed = true;
                    _signal.Release();
                }
            });
        }

        public Process Process { get; }

        public int NextId() => _nextId++;

        public bool WaitUntilReading(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                lock (_stderr)
                {
                    if (_stderr.ToString().Contains("reading messages", StringComparison.Ordinal))
                        return true;
                }

                if (Process.HasExited)
                    return false;
                Thread.Sleep(50);
            }

            return false;
        }

        public void Notify(string method) => Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        });

        public void Send(int id, string method, JsonObject parameters) => Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters
        });

        public JsonElement Response(int id)
        {
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                if (!_signal.Wait(TimeSpan.FromMilliseconds(250)))
                {
                    if (Process.HasExited && _stdoutClosed)
                        throw new InvalidOperationException("MCP stdio process exited early.");
                    continue;
                }

                string? line = null;
                lock (_lines)
                {
                    if (_lines.Count > 0)
                        line = _lines.Dequeue();
                }

                if (line is null)
                {
                    if (_stdoutClosed)
                        throw new InvalidOperationException("MCP stdout closed.");
                    continue;
                }

                if (line.Length == 0)
                    continue;
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using (document)
                {
                    if (!document.RootElement.TryGetProperty("id", out var messageId) ||
                        !MatchesId(messageId, id))
                        continue;
                    if (document.RootElement.TryGetProperty("error", out _))
                        throw new InvalidOperationException("MCP request failed.");
                    return document.RootElement.GetProperty("result").Clone();
                }
            }

            throw new InvalidOperationException(
                "MCP stdio response timed out. " + StderrHint());
        }

        internal string StderrHint()
        {
            lock (_stderr)
            {
                if (_stderr.Length == 0)
                    return "The server wrote no stderr.";
                var hint = _stderr.ToString().Replace(Environment.NewLine, " ");
                return hint.Length <= 500 ? hint : hint[..500];
            }
        }

        private static bool MatchesId(JsonElement messageId, int id)
        {
            if (messageId.ValueKind == JsonValueKind.Number && messageId.TryGetInt32(out var numeric))
                return numeric == id;
            return messageId.ValueKind == JsonValueKind.String &&
                   int.TryParse(messageId.GetString(), out var parsed) &&
                   parsed == id;
        }

        public void Dispose()
        {
            Process.Dispose();
            _reader.Wait(1000);
            _signal.Dispose();
        }

        private void Write(JsonObject message)
        {
            Process.StandardInput.WriteLine(message.ToJsonString());
            Process.StandardInput.Flush();
        }
    }
}
