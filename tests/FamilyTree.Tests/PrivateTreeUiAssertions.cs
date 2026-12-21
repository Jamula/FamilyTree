using System.Text.RegularExpressions;
using FamilyTree.Domain;
using FamilyTree.Web;

internal static class PrivateTreeUiAssertions
{
    private static readonly Guid FamilyId = Guid.Parse("a14eb8ac-55b0-43f4-a3ef-17a998d9b806");
    private static readonly Guid BranchId = Guid.Parse("b4d811ec-ff03-43ae-8dcb-67ace405b568");

    public static void Run()
    {
        VerifyDepthAndKeyboardControls();
        VerifyRelationshipToggles();
        VerifyKeyboardSemanticsAndHiddenMarkup();
        VerifyMembershipControls();
        VerifyUnavailableContentIsGeneric();
    }

    private static void VerifyDepthAndKeyboardControls()
    {
        var tree = CreateDeepTree();
        var depthZero = Render(tree, 0, 0);
        Ensure(depthZero.Contains("Synthetic person 8", StringComparison.Ordinal) &&
            !depthZero.Contains("Synthetic person 7", StringComparison.Ordinal) &&
            !depthZero.Contains("Synthetic person 9", StringComparison.Ordinal),
            "depth zero renders only the synthetic center person");

        var depthOne = Render(tree, 1, 1);
        Ensure(depthOne.Contains("Synthetic person 7", StringComparison.Ordinal) &&
            depthOne.Contains("Synthetic person 9", StringComparison.Ordinal) &&
            !depthOne.Contains("Synthetic person 6", StringComparison.Ordinal) &&
            !depthOne.Contains("Synthetic person 10", StringComparison.Ordinal),
            "depth one renders only one synthetic generation in either direction");

        var depthEight = Render(tree, 8, 8);
        var recenterButtons = Regex.Matches(depthEight,
            "<button type='submit'>Center on Synthetic person \\d+</button>");
        Ensure(recenterButtons.Count == 17 &&
            depthEight.Contains("<label for='above'>Generations above</label><select id='above'",
                StringComparison.Ordinal) &&
            depthEight.Contains("<label for='below'>Generations below</label><select id='below'",
                StringComparison.Ordinal) &&
            depthEight.Contains("Update depth</button>", StringComparison.Ordinal) &&
            depthEight.Contains(":focus-visible", StringComparison.Ordinal),
            "depth eight exposes keyboard-operable recenter buttons and labelled depth controls");
        Ensure(Regex.Matches(depthEight, "id='current-center'").Count == 1 &&
            depthEight.Contains("id='current-center' tabindex='-1' autofocus", StringComparison.Ordinal) &&
            Regex.Matches(depthEight, "name='query'").Count == 1,
            "tree recenter focuses the named current center and renders one search form");
        var neighbor = Guid.Parse("00000000-0000-0000-0000-000000000008");
        var descendant = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var edgeToCenter = Guid.Parse("10000000-0000-0000-0000-000000000008");
        var edgeFromCenter = Guid.Parse("10000000-0000-0000-0000-000000000009");
        Ensure(!depthZero.Contains(neighbor.ToString("D"), StringComparison.Ordinal) &&
            !depthZero.Contains(descendant.ToString("D"), StringComparison.Ordinal) &&
            !depthZero.Contains(edgeToCenter.ToString("D"), StringComparison.Ordinal) &&
            !depthZero.Contains(edgeFromCenter.ToString("D"), StringComparison.Ordinal) &&
            depthZero.Contains("No visible relationships.", StringComparison.Ordinal) &&
            depthZero.Contains("Current center: Synthetic person 8", StringComparison.Ordinal),
            "depth zero omits neighboring people and edges from markup, including identifiers");
    }

    private static void VerifyKeyboardSemanticsAndHiddenMarkup()
    {
        var html = Render(CreateKeyboardLeakTree(), 1, 1, spouses: false, siblings: false);
        var skip = html.IndexOf("<a class='skip' href='#visible-people'>Skip to visible people</a>",
            StringComparison.Ordinal);
        var diagram = html.IndexOf("<svg ", StringComparison.Ordinal);
        var people = html.IndexOf("<h2 id='visible-people' tabindex='-1'>", StringComparison.Ordinal);
        var relationships = html.IndexOf("<h2 id='visible-relationships'>Visible relationships</h2>",
            StringComparison.Ordinal);
        Ensure(html.Contains("Current center: Synthetic center", StringComparison.Ordinal) &&
            html.IndexOf("id='current-center'", StringComparison.Ordinal) < diagram &&
            skip >= 0 && skip < diagram && diagram < people && people < relationships &&
            html.Contains(".skip:focus{position:static}", StringComparison.Ordinal) &&
            html.Contains("min-height:44px;min-width:44px", StringComparison.Ordinal),
            "skip link precedes the diagram and touch targets stay at least 44px");
        var search = PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(true, [], true), "token", FamilyId, BranchId,
            "Synthetic", [], 1, 1, tree: CreateKeyboardLeakTree());
        Ensure(search.Contains("value='Synthetic'", StringComparison.Ordinal) &&
            search.Contains("autofocus>No authorized people matched this search.", StringComparison.Ordinal) &&
            !search.Contains("id='current-center' tabindex='-1' autofocus", StringComparison.Ordinal) &&
            Regex.Matches(search, "name='query'").Count == 1,
            "search preserves its text and focuses the result without stealing focus to the restored tree");
        Ensure(!html.Contains("Use a person link", StringComparison.Ordinal) &&
            html.Contains("no person links", StringComparison.Ordinal) &&
            html.Contains("aria-describedby='diagram-instructions'", StringComparison.Ordinal) &&
            html.Contains("aria-label='Scrollable family diagram, visual summary only'",
                StringComparison.Ordinal) &&
            !html.Contains("tabindex='0' aria-label='Center on", StringComparison.Ordinal),
            "private diagram does not expose person links that are not rendered");
        Ensure(html.Contains("<button type='submit'>Center on Synthetic center</button>",
                StringComparison.Ordinal) &&
            html.Contains("<button type='submit'>Center on Synthetic parent</button>",
                StringComparison.Ordinal) &&
            html.Contains("<button type='submit'>Center on Synthetic child</button>",
                StringComparison.Ordinal) &&
            html.Contains("aria-label='Center on Synthetic center'", StringComparison.Ordinal) &&
            html.Contains("aria-current='true'", StringComparison.Ordinal) &&
            html.Contains("Synthetic center (current center)", StringComparison.Ordinal) &&
            html.Contains("<label for='tree-search'>Search visible people</label>",
                StringComparison.Ordinal) &&
            html.Contains("<label for='tree-spouses'>Spouses and partners</label>",
                StringComparison.Ordinal),
            "visible people have named keyboard recenter controls and labelled fields");
        Ensure(html.Contains(">Parent</td><td>Synthetic parent</td><td>Synthetic center</td>",
                StringComparison.Ordinal) &&
            html.Contains(">Parent</td><td>Synthetic center</td><td>Synthetic child</td>",
                StringComparison.Ordinal) &&
            !html.Contains(">Spouse</td>", StringComparison.Ordinal) &&
            !html.Contains(">Friend</td>", StringComparison.Ordinal) &&
            !html.Contains(">Sibling</td>", StringComparison.Ordinal),
            "relationship alternative lists only edges drawn for the selected toggles");
        Ensure(!html.Contains("Synthetic hidden friend", StringComparison.Ordinal) &&
            !html.Contains("Synthetic far ancestor", StringComparison.Ordinal) &&
            !html.Contains("Synthetic sibling", StringComparison.Ordinal) &&
            !html.Contains("Synthetic partner", StringComparison.Ordinal) &&
            !html.Contains(HiddenPersonId.ToString("D"), StringComparison.Ordinal) &&
            !html.Contains(HiddenEdgeId.ToString("D"), StringComparison.Ordinal) &&
            !html.Contains(FarPersonId.ToString("D"), StringComparison.Ordinal) &&
            !html.Contains(FarEdgeId.ToString("D"), StringComparison.Ordinal) &&
            !html.Contains("aria-hidden", StringComparison.Ordinal),
            "unauthorized people and edges are absent from markup, not merely hidden");
        AssertNamedReachableControls(html);
    }

    private static void VerifyRelationshipToggles()
    {
        var tree = CreateRelationshipToggleTree();
        var withoutSiblings = Render(tree, 1, 1, spouses: false, siblings: false);
        Ensure(!withoutSiblings.Contains("Synthetic sibling", StringComparison.Ordinal),
            "hiding siblings excludes a sibling reachable through their shared parent");

        var withSiblings = Render(tree, 1, 1, spouses: false, siblings: true);
        Ensure(withSiblings.Contains("Synthetic sibling", StringComparison.Ordinal),
            "showing siblings includes the authorized shared-parent sibling");

        var withoutSpouses = Render(tree, 1, 1, spouses: false, siblings: true);
        Ensure(!withoutSpouses.Contains("Synthetic partner", StringComparison.Ordinal),
            "hiding spouses excludes a partner reachable through their shared child");

        var withSpouses = Render(tree, 1, 1, spouses: true, siblings: false);
        Ensure(withSpouses.Contains("Synthetic partner", StringComparison.Ordinal),
            "showing spouses includes the authorized partner without enabling sibling branches");
    }

    private static void VerifyMembershipControls()
    {
        var html = PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(true, Array.Empty<string>(), true,
                new HashSet<PrivateTreeMembershipAction>
                {
                    PrivateTreeMembershipAction.Invite,
                    PrivateTreeMembershipAction.AcceptInvitation,
                    PrivateTreeMembershipAction.ApproveMember,
                    PrivateTreeMembershipAction.RevokeMember
                }),
            "synthetic-csrf-token", FamilyId, BranchId, null, null, 1, 1,
            tree: CreateDeepTree());
        Ensure(html.Contains("<section aria-labelledby='membership-controls'>",
                StringComparison.Ordinal) &&
            html.Contains("<label for='membership-invite'>Principal ID</label>",
                StringComparison.Ordinal) &&
            html.Contains("<label for='membership-accept'>Invitation ID</label>",
                StringComparison.Ordinal) &&
            html.Contains("<label for='membership-approve'>Member ID</label>",
                StringComparison.Ordinal) &&
            html.Contains("<label for='membership-revoke'>Member ID</label>",
                StringComparison.Ordinal) &&
            html.Contains("name='confirmRevoke' type='checkbox' value='true' required",
                StringComparison.Ordinal),
            "membership forms are labelled, keyboard-submittable, and require explicit revoke confirmation");

        var unsupported = PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(true, Array.Empty<string>(), true),
            "synthetic-csrf-token", FamilyId, BranchId, null, null, 1, 1,
            tree: CreateDeepTree());
        Ensure(!unsupported.Contains("Membership controls", StringComparison.Ordinal),
            "membership forms are absent without API-advertised capabilities");

        var inviteOnly = PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(true, Array.Empty<string>(), true,
                new HashSet<PrivateTreeMembershipAction>
                {
                    PrivateTreeMembershipAction.Invite
                }),
            "synthetic-csrf-token", FamilyId, BranchId, null, null, 1, 1);
        Ensure(inviteOnly.Contains("Principal ID", StringComparison.Ordinal) &&
            !inviteOnly.Contains("Invitation ID", StringComparison.Ordinal) &&
            !inviteOnly.Contains("Approve member", StringComparison.Ordinal) &&
            !inviteOnly.Contains("Revoke member", StringComparison.Ordinal),
            "only operations explicitly listed by the API receive controls");
    }

    private static void VerifyUnavailableContentIsGeneric()
    {
        var tree = CreateDeepTree();
        var unavailable = PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(true, Array.Empty<string>(), true),
            "synthetic-csrf-token", FamilyId, BranchId, "Secret query",
            [new AuthorizedPersonSummary(tree.CenterPersonId, "Synthetic person 8")],
            4, 4, unavailable: true);
        Ensure(unavailable.Contains("Private records are unavailable", StringComparison.Ordinal) &&
            !unavailable.Contains("Secret query", StringComparison.Ordinal) &&
            !unavailable.Contains("Synthetic person 8", StringComparison.Ordinal) &&
            !unavailable.Contains(tree.CenterPersonId.ToString("D"), StringComparison.Ordinal),
            "unavailable UI does not render private search terms or person identifiers");
    }

    private static string Render(AuthorizedTreeProjection tree, int above, int below,
        bool spouses = true, bool siblings = true, bool social = false) =>
        PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(true, Array.Empty<string>(), true),
            "synthetic-csrf-token", FamilyId, BranchId, null, null, above, below,
            tree: tree, spouses: spouses, siblings: siblings, social: social);

    private static readonly Guid HiddenPersonId = Guid.Parse("00000000-0000-0000-0000-000000000199");
    private static readonly Guid HiddenEdgeId = Guid.Parse("10000000-0000-0000-0000-000000000199");
    private static readonly Guid FarPersonId = Guid.Parse("00000000-0000-0000-0000-000000000198");
    private static readonly Guid FarEdgeId = Guid.Parse("10000000-0000-0000-0000-000000000198");

    private static AuthorizedTreeProjection CreateKeyboardLeakTree()
    {
        var center = Guid.Parse("00000000-0000-0000-0000-000000000101");
        var parent = Guid.Parse("00000000-0000-0000-0000-000000000102");
        var tree = CreateRelationshipToggleTree();
        return tree with
        {
            Nodes = tree.Nodes.Concat(
            [
                new AuthorizedTreeNode(HiddenPersonId, "Synthetic hidden friend", 0),
                new AuthorizedTreeNode(FarPersonId, "Synthetic far ancestor", -3)
            ]).ToArray(),
            Edges = tree.Edges.Concat(
            [
                new AuthorizedTreeEdge(HiddenEdgeId, center, HiddenPersonId, RelationKind.Friend),
                new AuthorizedTreeEdge(FarEdgeId, FarPersonId, parent, RelationKind.Parent)
            ]).ToArray()
        };
    }

    private static void AssertNamedReachableControls(string html)
    {
        var buttons = Regex.Matches(html, "<button\\b([^>]*)>(.*?)</button>", RegexOptions.Singleline);
        Ensure(buttons.Count > 0, "page exposes at least one keyboard button");
        foreach (Match button in buttons)
        {
            var attrs = button.Groups[1].Value;
            var text = button.Groups[2].Value.Trim();
            Ensure(attrs.Contains("type='submit'", StringComparison.Ordinal) &&
                text.Length > 0 &&
                !attrs.Contains("disabled", StringComparison.Ordinal) &&
                !attrs.Contains("aria-hidden", StringComparison.Ordinal) &&
                !attrs.Contains("tabindex", StringComparison.Ordinal) &&
                !attrs.Contains(" hidden", StringComparison.Ordinal),
                "button is a named keyboard control: " + button.Value);
        }

        foreach (Match input in Regex.Matches(html, "<input\\b([^>]*)>"))
        {
            var attrs = input.Groups[1].Value;
            if (attrs.Contains("type='hidden'", StringComparison.Ordinal))
                continue;
            Ensure(HasAccessibleName(html, attrs),
                "visible input has an accessible name: " + input.Value);
        }

        foreach (Match select in Regex.Matches(html, "<select\\b([^>]*)>"))
            Ensure(HasAccessibleName(html, select.Groups[1].Value),
                "select has an accessible name: " + select.Value);

        foreach (Match anchor in Regex.Matches(html, "<a\\b([^>]*)>(.*?)</a>", RegexOptions.Singleline))
        {
            var attrs = anchor.Groups[1].Value;
            var text = anchor.Groups[2].Value.Trim();
            var named = text.Length > 0 || attrs.Contains("aria-label='", StringComparison.Ordinal);
            Ensure(attrs.Contains("href=", StringComparison.Ordinal) && named &&
                !attrs.Contains("aria-hidden", StringComparison.Ordinal) &&
                !attrs.Contains("tabindex='-1'", StringComparison.Ordinal),
                "link is keyboard reachable and named: " + anchor.Value);
        }

        var regions = Regex.Matches(html, "<div\\b([^>]*tabindex='0'[^>]*)>");
        Ensure(regions.Count == 1 &&
            regions[0].Groups[1].Value.Contains("aria-label='", StringComparison.Ordinal),
            "focusable diagram region has an accessible name");
    }

    private static bool HasAccessibleName(string html, string attrs)
    {
        if (attrs.Contains("aria-label='", StringComparison.Ordinal))
            return true;
        var id = Regex.Match(attrs, "id='([^']+)'");
        if (!id.Success)
            return false;
        var label = Regex.Match(html,
            "<label for='" + Regex.Escape(id.Groups[1].Value) + "'>([^<]+)</label>");
        return label.Success && label.Groups[1].Value.Trim().Length > 0;
    }

    private static AuthorizedTreeProjection CreateRelationshipToggleTree()
    {
        var center = Guid.Parse("00000000-0000-0000-0000-000000000101");
        var parent = Guid.Parse("00000000-0000-0000-0000-000000000102");
        var sibling = Guid.Parse("00000000-0000-0000-0000-000000000103");
        var child = Guid.Parse("00000000-0000-0000-0000-000000000104");
        var partner = Guid.Parse("00000000-0000-0000-0000-000000000105");
        return new AuthorizedTreeProjection(center,
            [
                new(center, "Synthetic center", 0),
                new(parent, "Synthetic parent", -1),
                new(sibling, "Synthetic sibling", 0),
                new(child, "Synthetic child", 1),
                new(partner, "Synthetic partner", 0)
            ],
            [
                new(Guid.NewGuid(), parent, center, RelationKind.Parent),
                new(Guid.NewGuid(), parent, sibling, RelationKind.Parent),
                new(Guid.NewGuid(), center, child, RelationKind.Parent),
                new(Guid.NewGuid(), partner, child, RelationKind.Parent),
                new(Guid.NewGuid(), center, partner, RelationKind.Spouse)
            ],
            []);
    }

    private static AuthorizedTreeProjection CreateDeepTree()
    {
        var personIds = Enumerable.Range(0, 17)
            .Select(index => Guid.Parse($"00000000-0000-0000-0000-{index + 1:D12}"))
            .ToArray();
        var nodes = personIds.Select((personId, index) =>
            new AuthorizedTreeNode(personId, $"Synthetic person {index}", index - 8))
            .ToArray();
        var edges = Enumerable.Range(0, 16)
            .Select(index => new AuthorizedTreeEdge(
                Guid.Parse($"10000000-0000-0000-0000-{index + 1:D12}"),
                personIds[index],
                personIds[index + 1],
                RelationKind.Parent))
            .ToArray();
        return new AuthorizedTreeProjection(personIds[8], nodes, edges, []);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"Private tree UI assertion failed: {message}");
    }
}
