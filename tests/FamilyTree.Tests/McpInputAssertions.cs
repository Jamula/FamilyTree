using System.Runtime.CompilerServices;
using FamilyTree.Mcp;
internal static class McpInputAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        Deny(() => DemoProposalQueue.Stage("arbitrary", "valid"), "unknown kind");
        Deny(() => DemoProposalQueue.Stage("person", ""), "blank draft");
        Deny(() => DemoProposalQueue.Stage("person", new string('x', 257)),
            "oversize draft");
        Deny(() => DemoProposalQueue.Stage("person", "line\ncontrol"),
            "control character");
        Deny(() => DemoProposalQueue.Stage("person", "bad\uD800name"),
            "unpaired surrogate");
        var paired = DemoProposalQueue.Stage("person", "ok\uD842\uDFB7");
        Check(paired.Summary == "ok\uD842\uDFB7" && !paired.Approved,
            "a valid surrogate pair remains inert draft text");
        Console.WriteLine("PASS synthetic MCP draft input bounds");
    }
    private static void Check(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }
    private static void Deny(Action action, string reason)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new Exception(reason);
    }
}