using System.Runtime.CompilerServices;
using FamilyTree.Web;
using Microsoft.AspNetCore.Http;

internal static class DisabledCollaborationSurfaceAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        foreach (var activation in new[] { "", "enter", "space", "pointer", "submit" })
        {
            var html = DisabledCollaborationSurface.Render(activation);
            Check(html.Contains(DisabledCollaborationSurface.DisabledMarker, StringComparison.Ordinal),
                "disabled marker");
            Check(html.Contains("aria-disabled='true'", StringComparison.Ordinal), "aria disabled");
            Check(html.Contains("<fieldset disabled>", StringComparison.Ordinal), "fieldset disabled");
            Check(html.Contains("min-height:44px", StringComparison.Ordinal), "target size");
            Check(html.Contains("focus-visible", StringComparison.Ordinal), "visible focus");
            Check(html.Contains("Skip to disabled fields", StringComparison.Ordinal), "skip link");
            Check(html.Contains("Life event", StringComparison.Ordinal) &&
                html.Contains("Story", StringComparison.Ordinal) &&
                html.Contains("Photo descriptor", StringComparison.Ordinal), "fictional fields");
            Check(!html.Contains("type='file'", StringComparison.Ordinal), "no photo bytes control");
            Check(!html.Contains("github.com", StringComparison.Ordinal), "no public submission");
            Check(!html.Contains("published contribution", StringComparison.Ordinal), "no publication");
            Check(html.Contains("data-ignored-activation='", StringComparison.Ordinal), "activation ignored");
        }

        foreach (var activation in new[] { "enter", "space", "pointer" })
        {
            var context = new DefaultHttpContext();
            context.Request.QueryString = new QueryString("?activate=" + activation);
            var result = DisabledCollaborationSurface.Show(context);
            Check(context.Response.Headers.CacheControl == "no-store", "no store");
            Check(context.Response.Headers.ContentSecurityPolicy.ToString()
                .Contains("form-action 'none'", StringComparison.Ordinal), "form action blocked");
            Check(result is not null, "disabled result");
            var html = DisabledCollaborationSurface.Render(activation);
            Check(html.Contains("data-ignored-activation='" + activation + "'", StringComparison.Ordinal),
                "named activation stays disabled");
        }

        Console.WriteLine("PASS disabled collaboration surface rejects keyboard and pointer activation");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
