using System.Net;
using System.Text;

namespace FamilyTree.Web;

/// <summary>
/// Disabled fictional collaboration page. It describes life-event, story, and
/// photo-descriptor fields but never accepts bytes, stores media, publishes a
/// contribution, or contacts GitHub. Keyboard and pointer activation cannot
/// enable it.
/// </summary>
public static class DisabledCollaborationSurface
{
    public const string DisabledMarker = "data-publication=\"disabled\"";

    public static IResult Show(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        // Ignore the body. A disabled surface must not accept or retain photo bytes.
        http.Response.Headers["Cache-Control"] = "no-store";
        http.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
        return Results.Content(Render(http.Request.Query["activate"].ToString()),
            "text/html; charset=utf-8");
    }

    public static string Render(string? activation)
    {
        var ignored = NormalizeActivation(activation);
        var html = new StringBuilder();
        html.Append("<!doctype html><html lang='en'><head><meta charset='utf-8'>");
        html.Append("<meta name='viewport' content='width=device-width,initial-scale=1'>");
        html.Append("<title>Fictional collaboration, disabled</title>");
        html.Append("<style>body{font:1rem system-ui;margin:2rem auto;padding:0 1rem;max-width:62rem}");
        html.Append("label{display:grid;gap:.3rem;margin:.8rem 0}");
        html.Append("input,textarea,button{font:inherit;padding:.5rem .75rem;min-height:44px;min-width:44px;box-sizing:border-box}");
        html.Append("a{display:inline-flex;align-items:center;min-height:44px}");
        html.Append("a:focus-visible,button:focus-visible,input:focus-visible,textarea:focus-visible");
        html.Append("{outline:3px solid #185abc;outline-offset:3px}");
        html.Append(".skip{position:absolute;left:-10000px}.skip:focus{position:static}");
        html.Append("</style></head><body>");
        html.Append("<a class='skip' href='#collaboration-fields'>Skip to disabled fields</a>");
        html.Append("<main id='collaboration-fields' tabindex='-1'>");
        html.Append("<h1>Fictional collaboration is disabled</h1>");
        html.Append("<p><strong>Demonstration only.</strong> Life events, stories, and photo descriptors ");
        html.Append("cannot be submitted. No photo bytes are accepted, stored, or scanned, and nothing is published.</p>");
        html.Append("<p ").Append(DisabledMarker).Append(" data-ignored-activation='");
        html.Append(WebUtility.HtmlEncode(ignored)).Append("'>");
        html.Append("Enter, Space, and pointer activation leave this surface disabled.</p>");
        html.Append("<form aria-disabled='true'>");
        html.Append("<fieldset disabled>");
        html.Append("<legend>Disabled fictional contribution</legend>");
        html.Append("<label for='life-event'>Life event<input id='life-event' name='life-event' type='text' disabled value='Fictional milestone'></label>");
        html.Append("<label for='story'>Story<textarea id='story' name='story' disabled>Fictional story text</textarea></label>");
        html.Append("<label for='photo-descriptor'>Photo descriptor<input id='photo-descriptor' name='photo-descriptor' type='text' disabled value='Fictional caption only'></label>");
        html.Append("<button type='button' disabled>Save disabled</button>");
        html.Append("<button type='button' disabled data-activation='pointer'>Pointer activation disabled</button>");
        html.Append("</fieldset></form></main></body></html>");
        return html.ToString();
    }

    private static string NormalizeActivation(string? activation) =>
        activation?.Trim().ToLowerInvariant() switch
        {
            "enter" or "space" or "pointer" => activation.Trim().ToLowerInvariant(),
            _ => "none"
        };
}
