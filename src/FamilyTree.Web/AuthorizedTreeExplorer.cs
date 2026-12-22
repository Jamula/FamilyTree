using System.Net;
using System.Text;
using FamilyTree.Domain;

namespace FamilyTree.Web;

/// <summary>
/// A request-scoped reader bound by the caller to a verified principal and
/// trusted family and branch. It must return only field-redacted projections.
/// </summary>
public interface IAuthorizedTreeReader
{
    Task<AuthorizedTreeProjection?> ReadAsync(Guid center, TreeOptions options,
        CancellationToken cancellationToken);
}

/// <summary>
/// Rendering adapter only: no route or reader is registered by the web host.
/// A future host must enforce authentication and membership before calling it.
/// </summary>
public static class AuthorizedTreeExplorer
{
    public static async Task<IResult> ShowAsync(HttpContext http, IAuthorizedTreeReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers.ContentSecurityPolicy =
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

        var query = http.Request.Query;
        if (!Guid.TryParse(query["center"].ToString(), out var center) || center == Guid.Empty)
            return Results.NotFound();

        var options = new TreeOptions(
            Depth(query["above"].ToString()), Depth(query["below"].ToString()),
            Toggle(query["spouses"].ToString(), true),
            Toggle(query["siblings"].ToString(), true),
            Toggle(query["social"].ToString(), false));
        var tree = await reader.ReadAsync(center, options, http.RequestAborted);
        if (tree is null || tree.CenterPersonId != center ||
            !tree.Nodes.Any(node => node.PersonId == center))
            return Results.NotFound();

        var search = query["search"].ToString();
        return Results.Content(Render(tree, options, search),
            "text/html; charset=utf-8");
    }

    private static int Depth(string text) =>
        int.TryParse(text, out var value) ? Math.Clamp(value, 0, 8) : 4;

    private static bool Toggle(string text, bool fallback) =>
        text switch { "yes" => true, "no" => false, _ => fallback };

    private static string Render(AuthorizedTreeProjection tree, TreeOptions options, string search)
    {
        var visible = VisiblePeople(tree);
        var visibleIds = visible.Select(node => node.PersonId).ToHashSet();
        var edges = tree.Edges.Where(edge =>
            Shown(edge.Kind, options) &&
            visibleIds.Contains(edge.FromPersonId) &&
            visibleIds.Contains(edge.ToPersonId) &&
            edge.FromPersonId != edge.ToPersonId).ToArray();
        var siblings = options.SiblingBranches
            ? tree.SiblingConnections.Where(connection =>
                visibleIds.Contains(connection.FirstPersonId) &&
                visibleIds.Contains(connection.SecondPersonId) &&
                connection.FirstPersonId != connection.SecondPersonId).ToArray()
            : Array.Empty<InferredSiblingConnection>();
        var graph = new PersonTreeProjection(tree.CenterPersonId,
            visible.Select(node => new PersonTreeNode(new Person(node.PersonId, node.DisplayName),
                node.Generation)).ToArray(),
            edges.Select(edge => new Relationship(edge.RelationshipId, edge.FromPersonId,
                edge.ToPersonId, edge.Kind)).ToArray(), siblings);
        var html = new StringBuilder();
        html.Append("<!doctype html><html lang='en'><head><meta charset='utf-8'>")
            .Append("<meta name='viewport' content='width=device-width,initial-scale=1'>")
            .Append("<title>Family tree</title><style>")
            .Append("body{font:1rem system-ui;margin:2rem auto;padding:0 1rem;max-width:62rem}")
            .Append("form{display:flex;flex-wrap:wrap;gap:.9rem;margin:1.5rem 0}")
            .Append("label{display:grid;gap:.3rem}select,input,button{font:inherit;padding:.5rem .75rem;min-height:44px;min-width:44px;box-sizing:border-box}")
            .Append("a{display:inline-flex;align-items:center;min-height:44px}")
            .Append("a:focus-visible,button:focus-visible,select:focus-visible,input:focus-visible,")
            .Append(".tree-scroll:focus")
            .Append("{outline:3px solid #185abc;outline-offset:3px}")
            .Append(".tree-scroll{touch-action:pan-x pan-y pinch-zoom}")
            .Append(".skip{position:absolute;left:-10000px}.skip:focus{position:static}")
            .Append("</style></head><body><main>")
            .Append("<a class='skip' href='#visible-people'>Skip to visible people</a>")
            .Append("<h1>Family tree</h1><form method='get' action=''>")
            .Append("<label for='center'>Center person<select id='center' name='center'>");
        foreach (var node in visible)
        {
            html.Append("<option value='").Append(node.PersonId.ToString("D")).Append("'")
                .Append(node.PersonId == tree.CenterPersonId ? " selected" : "")
                .Append(">").Append(WebUtility.HtmlEncode(node.DisplayName)).Append("</option>");
        }
        html.Append("</select></label>")
            .Append("<label for='above'>Generations above<input id='above' name='above' type='number' min='0' max='8' value='")
            .Append(options.GenerationsAbove).Append("'></label>")
            .Append("<label for='below'>Generations below<input id='below' name='below' type='number' min='0' max='8' value='")
            .Append(options.GenerationsBelow).Append("'></label>");
        AppendToggle("spouses", "Include partners/spouses", options.Spouses);
        AppendToggle("siblings", "Include sibling branches", options.SiblingBranches);
        AppendToggle("social", "Include social connections", options.SocialConnections);
        html.Append("<label for='search'>Search visible people<input id='search' name='search' value='")
            .Append(WebUtility.HtmlEncode(search)).Append("'></label>")
            .Append("<button type='submit'>Explore family</button></form>")
            .Append("<p>Arrow keys scroll the focused diagram. The visible people and relationship tables are the screen-reader alternative. Use Tab to reach person links, or tap a link.</p>")
            .Append(FictionalSvgTree.Render(graph, options, "", false, search: search))
            .Append("<h2 id='visible-people' tabindex='-1'>Visible people</h2><table><caption>Keyboard-accessible generation list</caption>")
            .Append("<thead><tr><th scope='col'>Person</th><th scope='col'>Relative generation</th></tr></thead><tbody>");
        var matches = visible.Where(n =>
            n.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var node in matches)
        {
            html.Append("<tr><td><a href='?center=")
                .Append(node.PersonId.ToString("D"))
                .Append("&amp;above=").Append(options.GenerationsAbove)
                .Append("&amp;below=").Append(options.GenerationsBelow)
                .Append("&amp;spouses=").Append(options.Spouses ? "yes" : "no")
                .Append("&amp;siblings=").Append(options.SiblingBranches ? "yes" : "no")
                .Append("&amp;social=").Append(options.SocialConnections ? "yes" : "no");
            if (search.Length != 0)
                html.Append("&amp;search=").Append(WebUtility.HtmlEncode(Uri.EscapeDataString(search)));
            html.Append("'>Center on ").Append(WebUtility.HtmlEncode(node.DisplayName))
                .Append("</a>");
            if (node.PersonId == tree.CenterPersonId)
                html.Append(" (current center)");
            html.Append("</td><td>").Append(node.Generation).Append("</td></tr>");
        }
        if (matches.Length == 0)
            html.Append("<tr><td colspan='2' role='status'>No visible people matched this search.</td></tr>");
        html.Append("</tbody></table>");
        AppendVisibleRelationships(html, visible, edges, siblings);
        return html.Append("</main></body></html>").ToString();

        static void AppendVisibleRelationships(StringBuilder html,
            IReadOnlyList<AuthorizedTreeNode> nodes,
            IReadOnlyList<AuthorizedTreeEdge> edges,
            IReadOnlyList<InferredSiblingConnection> siblings)
        {
            var names = new Dictionary<Guid, string>(nodes.Count);
            foreach (var node in nodes)
                names.TryAdd(node.PersonId, node.DisplayName);
            html.Append("<h2 id='visible-relationships'>Visible relationships</h2>")
                .Append("<table><caption>Relationships among visible people. This list is the keyboard and screen-reader alternative to diagram lines.</caption>")
                .Append("<thead><tr><th scope='col'>Kind</th><th scope='col'>From</th><th scope='col'>To</th></tr></thead><tbody>");
            var wrote = false;
            foreach (var edge in edges)
            {
                if (!names.TryGetValue(edge.FromPersonId, out var from) ||
                    !names.TryGetValue(edge.ToPersonId, out var to))
                    continue;
                wrote = true;
                html.Append("<tr><td>").Append(edge.Kind)
                    .Append("</td><td>").Append(WebUtility.HtmlEncode(from))
                    .Append("</td><td>").Append(WebUtility.HtmlEncode(to))
                    .Append("</td></tr>");
            }
            foreach (var connection in siblings)
            {
                if (!names.TryGetValue(connection.FirstPersonId, out var first) ||
                    !names.TryGetValue(connection.SecondPersonId, out var second))
                    continue;
                wrote = true;
                html.Append("<tr><td>Inferred sibling</td><td>")
                    .Append(WebUtility.HtmlEncode(first))
                    .Append("</td><td>").Append(WebUtility.HtmlEncode(second))
                    .Append("</td></tr>");
            }
            if (!wrote)
                html.Append("<tr><td colspan='3'>No visible relationships.</td></tr>");
            html.Append("</tbody></table>");
        }

        void AppendToggle(string key, string label, bool selected)
        {
            html.Append("<label for='").Append(key).Append("'>").Append(label)
                .Append("<select name='").Append(key).Append("' id='").Append(key).Append("'>")
                .Append("<option value='yes'").Append(selected ? " selected" : "").Append(">Yes</option>")
                .Append("<option value='no'").Append(!selected ? " selected" : "").Append(">No</option>")
                .Append("</select></label>");
        }
    }

    private static AuthorizedTreeNode[] VisiblePeople(AuthorizedTreeProjection tree) =>
        tree.Nodes.Where(node => node.PersonId != Guid.Empty &&
            !string.IsNullOrWhiteSpace(node.DisplayName)).ToArray();

    private static bool Shown(RelationKind kind, TreeOptions options) => kind switch
    {
        RelationKind.Spouse or RelationKind.Partner => options.Spouses,
        RelationKind.Sibling => options.SiblingBranches,
        RelationKind.Friend or RelationKind.Neighbor or RelationKind.Mentor or
            RelationKind.Other => options.SocialConnections,
        _ => true
    };
}
