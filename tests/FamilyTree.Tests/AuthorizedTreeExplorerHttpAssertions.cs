using System.Net;
using System.Security.Cryptography;
using FamilyTree.Domain;
using FamilyTree.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

internal static class AuthorizedTreeExplorerHttpAssertions
{
    private sealed class Source(EncryptedLocalSnapshotStore store, Guid viewer,
        Guid family, Guid branch, BranchVisibilityGrant grant, FieldPrivacyPolicy fields)
        : ITrustedTreeReadSource
    {
        public async Task<TrustedTreeReadSnapshot?> LoadAsync(Guid principal, Guid tenant,
        Guid scope, Guid center, CancellationToken token)
        {
            if (principal != viewer || tenant != family || scope != branch) return null;
            var snapshot = await store.LoadAsync(token);
            return new(viewer, snapshot.FamilyId, branch, true,
                snapshot.People, snapshot.Relationships, [grant], fields);
        }
    }

    private sealed class Reader(PrivateTreeReadService service, Guid viewer, Guid family, Guid branch)
        : IAuthorizedTreeReader
    {
        public Task<AuthorizedTreeProjection?> ReadAsync(Guid center, TreeOptions options,
            CancellationToken token) => service.GetAsync(viewer, family, branch, center, options, token);
    }

    internal static async Task RunAsync()
    {
        var path = Path.Join(Path.GetTempPath(), "familytree-ui-" + Guid.NewGuid().ToString("N"));
        var viewer = Guid.NewGuid();
        var family = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var center = new Person(Guid.NewGuid(), "Fictional Center");
        var child = new Person(Guid.NewGuid(), "Fictional Child");
        var spouse = new Person(Guid.NewGuid(), "Fictional Partner");
        var friend = new Person(Guid.NewGuid(), "Fictional Friend");
        var hidden = new Person(Guid.NewGuid(), "Fictional Hidden");
        var parent = new Person(Guid.NewGuid(), "Fictional Parent");
        var sibling = new Person(Guid.NewGuid(), "Fictional Sibling");
        var parentEdge = Relationship.Create(center.Id, child.Id, RelationKind.Parent);
        var ancestorEdge = Relationship.Create(parent.Id, center.Id, RelationKind.Parent);
        var siblingEdge = Relationship.Create(parent.Id, sibling.Id, RelationKind.Parent);
        var spouseEdge = Relationship.Create(center.Id, spouse.Id, RelationKind.Spouse);
        var friendEdge = Relationship.Create(center.Id, friend.Id, RelationKind.Friend);
        var hiddenEdge = Relationship.Create(center.Id, hidden.Id, RelationKind.Parent);
        var deniedEdge = Relationship.Create(child.Id, spouse.Id, RelationKind.Mentor);
        var grant = new BranchVisibilityGrant(viewer, family, branch, MembershipState.Active,
            new HashSet<Guid> { center.Id, child.Id, spouse.Id, friend.Id, hidden.Id, parent.Id, sibling.Id },
            new HashSet<Guid> { parentEdge.Id, ancestorEdge.Id, siblingEdge.Id, spouseEdge.Id, friendEdge.Id, hiddenEdge.Id });
        var fields = new FieldPrivacyPolicy(family,
            new[] { center, child, spouse, friend, parent, sibling }.Select(p => new FamilyFieldGrant(
                viewer, family, p.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName })).ToArray());
        try
        {
            using var store = new EncryptedLocalSnapshotStore(path, RandomNumberGenerator.GetBytes(32));
            await store.SaveAsync(new LocalFamilySnapshot(family, 1,
                [center, child, spouse, friend, hidden, parent, sibling],
                [parentEdge, ancestorEdge, siblingEdge, spouseEdge, friendEdge, hiddenEdge, deniedEdge]));
            var reader = new Reader(new PrivateTreeReadService(
                new Source(store, viewer, family, branch, grant, fields)), viewer, family, branch);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.UseTestServer();
            await using var app = builder.Build();
            app.MapGet("/test-tree", (Delegate)(Func<HttpContext, Task<IResult>>)
                (http => AuthorizedTreeExplorer.ShowAsync(http, reader)));
            app.MapGet("/test-tree-dangling", (Delegate)(Func<HttpContext, Task<IResult>>)
                (http => AuthorizedTreeExplorer.ShowAsync(http, new DanglingReader())));
            await app.StartAsync();
            using var client = app.GetTestClient();
            var baseUrl = "/test-tree?center=" + center.Id;
            using var malformedCenter = await client.GetAsync("/test-tree?center=not-a-guid");
            using var emptyCenter = await client.GetAsync("/test-tree?center=" + Guid.Empty);
            Check(malformedCenter.StatusCode == HttpStatusCode.NotFound &&
                emptyCenter.StatusCode == malformedCenter.StatusCode,
                "malformed and empty center identifiers are rejected uniformly");
            using var initial = await client.GetAsync(baseUrl);
            var body = await initial.Content.ReadAsStringAsync();
            Check(initial.StatusCode == HttpStatusCode.OK &&
                initial.Headers.CacheControl?.NoStore == true &&
                initial.Headers.GetValues("Referrer-Policy").Single() == "no-referrer",
                "authorized response is non-cacheable and suppresses referrers");
            Check(body.Contains("Fictional Child", StringComparison.Ordinal) &&
                body.Contains("Fictional Partner", StringComparison.Ordinal) &&
                !body.Contains("Fictional Friend", StringComparison.Ordinal) &&
                !body.Contains("Fictional Hidden", StringComparison.Ordinal) &&
                !body.Contains(hidden.Id.ToString(), StringComparison.Ordinal) &&
                !body.Contains(hiddenEdge.Id.ToString(), StringComparison.Ordinal) &&
                !body.Contains(deniedEdge.Id.ToString(), StringComparison.Ordinal) &&
                !body.Contains(friend.Id.ToString(), StringComparison.Ordinal) &&
                !body.Contains(friendEdge.Id.ToString(), StringComparison.Ordinal) &&
                !body.Contains("Mentor connection", StringComparison.Ordinal) &&
                !body.Contains(">Friend</td>", StringComparison.Ordinal) &&
                !body.Contains("aria-hidden", StringComparison.Ordinal),
                "only authorized nodes and edges enter markup with default toggles");
            Check(body.Contains("<label for='center'>Center person<select id='center'", StringComparison.Ordinal) &&
                body.Contains("<label for='above'>Generations above<input id='above'", StringComparison.Ordinal) &&
                body.Contains("<label for='below'>Generations below<input id='below'", StringComparison.Ordinal) &&
                body.Contains("<label for='search'>Search visible people<input id='search'", StringComparison.Ordinal) &&
                body.Contains("aria-label='Center on Fictional Child'", StringComparison.Ordinal) &&
                body.Contains("aria-label='Center on Fictional Center'", StringComparison.Ordinal) &&
                body.Contains(">Center on Fictional Center</a> (current center)</td>", StringComparison.Ordinal) &&
                body.Contains("min-height:44px", StringComparison.Ordinal) &&
                body.Contains("id='visible-relationships'", StringComparison.Ordinal) &&
                body.Contains(">Parent</td><td>Fictional Parent</td><td>Fictional Center</td>", StringComparison.Ordinal) &&
                body.Contains(">Spouse</td><td>Fictional Center</td><td>Fictional Partner</td>", StringComparison.Ordinal) &&
                body.Contains("Parent connection between visible people: Fictional Parent and Fictional Center",
                    StringComparison.Ordinal),
                "keyboard links have accessible names and visible edges are named in text");
            Check(body.Contains("name='above' type='number' min='0' max='8' value='4'", StringComparison.Ordinal) &&
                body.Contains("name='below' type='number' min='0' max='8' value='4'", StringComparison.Ordinal) &&
                body.Contains("&amp;above=4&amp;below=4&amp;spouses=yes&amp;siblings=yes&amp;social=no", StringComparison.Ordinal) &&
                body.Contains("id='social'", StringComparison.Ordinal) &&
                body.Contains("value='no' selected", StringComparison.Ordinal) &&
                body.Contains("tabindex='0'", StringComparison.Ordinal) &&
                body.Contains("touch-action:pan-x pan-y pinch-zoom", StringComparison.Ordinal) &&
                body.Contains("Arrow keys scroll the focused diagram.", StringComparison.Ordinal) &&
                body.Contains("The visible people and relationship tables are the screen-reader alternative.", StringComparison.Ordinal) &&
                body.Contains(">current center</text>", StringComparison.Ordinal) &&
                !body.Contains("<script", StringComparison.OrdinalIgnoreCase),
                "default depth and keyboard navigation rendered");
            var skip = body.IndexOf("<a class='skip' href='#visible-people'>Skip to visible people</a>", StringComparison.Ordinal);
            var diagram = body.IndexOf("<svg ", StringComparison.Ordinal);
            var target = body.IndexOf("<h2 id='visible-people' tabindex='-1'>Visible people</h2>", StringComparison.Ordinal);
            var listLink = body.IndexOf(">Center on Fictional Child</a></td>", StringComparison.Ordinal);
            Check(skip >= 0 && skip < diagram && diagram < target && target < listLink &&
                body.Contains(".skip:focus{position:static}", StringComparison.Ordinal),
                "keyboard bypass precedes the diagram and targets the focusable people list");

            using var social = await client.GetAsync(baseUrl + "&spouses=yes&social=yes");
            var socialBody = await social.Content.ReadAsStringAsync();
            Check(socialBody.Contains("Fictional Child", StringComparison.Ordinal) &&
                socialBody.Contains("Fictional Partner", StringComparison.Ordinal) &&
                socialBody.Contains("Fictional Friend", StringComparison.Ordinal) &&
                socialBody.Contains("Friend connection between visible people: Fictional Center and Fictional Friend",
                    StringComparison.Ordinal) &&
                socialBody.Contains(">Friend</td><td>Fictional Center</td><td>Fictional Friend</td>",
                    StringComparison.Ordinal) &&
                !socialBody.Contains("Mentor connection", StringComparison.Ordinal) &&
                !socialBody.Contains(hidden.Id.ToString(), StringComparison.Ordinal) &&
                !socialBody.Contains(hiddenEdge.Id.ToString(), StringComparison.Ordinal) &&
                !socialBody.Contains(deniedEdge.Id.ToString(), StringComparison.Ordinal) &&
                !socialBody.Contains("Fictional Hidden", StringComparison.Ordinal),
                "social and spouse views include allowed edges but exclude denied relationship");
            var options = "&above=0&below=8&spouses=no&siblings=no&social=yes";
            using var changed = await client.GetAsync(baseUrl + options);
            var changedBody = await changed.Content.ReadAsStringAsync();
            Check(changedBody.Contains("Fictional Friend", StringComparison.Ordinal) &&
                !changedBody.Contains("Fictional Partner", StringComparison.Ordinal) &&
                !changedBody.Contains("Fictional Sibling", StringComparison.Ordinal) &&
                changedBody.Contains("&amp;above=0&amp;below=8&amp;spouses=no&amp;siblings=no&amp;social=yes", StringComparison.Ordinal),
                "depth boundaries and toggles flow into projection and recenter links");
            using var siblingView = await client.GetAsync(baseUrl + "&above=0&below=0&spouses=no&siblings=yes");
            var siblingBody = await siblingView.Content.ReadAsStringAsync();
            Check(siblingBody.Contains("Fictional Sibling", StringComparison.Ordinal) &&
                !siblingBody.Contains("Fictional Parent", StringComparison.Ordinal) &&
                !siblingBody.Contains(parent.Id.ToString(), StringComparison.Ordinal),
                "sibling toggle works without disclosing the out-of-depth parent");
            using var recentered = await client.GetAsync("/test-tree?center=" + child.Id + options);
            var recenteredBody = await recentered.Content.ReadAsStringAsync();
            Check(recenteredBody.Contains("value='" + child.Id + "' selected", StringComparison.Ordinal),
                "selected authorized center persists on reload");
            using var reverse = await client.GetAsync("/test-tree?center=" + child.Id + "&above=8&below=0");
            Check((await reverse.Content.ReadAsStringAsync()).Contains("Fictional Center", StringComparison.Ordinal),
                "ancestor and descendant depths are independent");
            using var searched = await client.GetAsync(baseUrl + "&search=Child");
            var searchedBody = await searched.Content.ReadAsStringAsync();
            Check(searchedBody.Contains(">Center on Fictional Child</a></td>", StringComparison.Ordinal) &&
                !searchedBody.Contains(">Center on Fictional Partner</a></td>", StringComparison.Ordinal) &&
                searchedBody.Contains("href='#visible-people'", StringComparison.Ordinal) &&
                searchedBody.Contains("id='visible-people' tabindex='-1'", StringComparison.Ordinal) &&
                searchedBody.Contains("&amp;search=Child", StringComparison.Ordinal),
                "search filters only the already authorized visible list and survives recenter links");
            using var spacedSearch = await client.GetAsync(baseUrl + "&search=Fictional%20Child");
            var spacedBody = await spacedSearch.Content.ReadAsStringAsync();
            Check(spacedBody.Contains("&amp;search=Fictional%20Child", StringComparison.Ordinal) &&
                spacedBody.Contains("aria-label='Center on Fictional Center' aria-current='true'", StringComparison.Ordinal),
                "search terms are encoded in SVG and list recenter links and current center is marked");
            using var emptySearch = await client.GetAsync(baseUrl + "&search=not-matched");
            var emptyBody = await emptySearch.Content.ReadAsStringAsync();
            Check(emptyBody.Contains("No visible people matched this search.", StringComparison.Ordinal) &&
                emptyBody.Contains("role='status'", StringComparison.Ordinal) &&
                emptyBody.Contains("Fictional Center", StringComparison.Ordinal),
                "empty search is announced without hiding the authorized diagram");
            using var dangling = await client.GetAsync(
                "/test-tree-dangling?center=" + DanglingReader.CenterId);
            var danglingBody = await dangling.Content.ReadAsStringAsync();
            Check(dangling.StatusCode == HttpStatusCode.OK &&
                danglingBody.Contains("Fictional Lone Center", StringComparison.Ordinal) &&
                danglingBody.Contains("No visible relationships.", StringComparison.Ordinal) &&
                !danglingBody.Contains(DanglingReader.MissingId.ToString(), StringComparison.Ordinal) &&
                !danglingBody.Contains(DanglingReader.MissingEdgeId.ToString(), StringComparison.Ordinal) &&
                !danglingBody.Contains(DanglingReader.OtherEdgeId.ToString(), StringComparison.Ordinal),
                "edges or sibling links to people outside the projection are omitted from markup");
            using var denied = await client.GetAsync("/test-tree?center=" + hidden.Id);
            using var unknown = await client.GetAsync("/test-tree?center=" + Guid.NewGuid());
            var deniedBody = await denied.Content.ReadAsStringAsync();
            var unknownBody = await unknown.Content.ReadAsStringAsync();
            var deniedHeaders = string.Join(" ", denied.Headers.Select(header =>
                header.Key + "=" + string.Join(",", header.Value)));
            var unknownHeaders = string.Join(" ", unknown.Headers.Select(header =>
                header.Key + "=" + string.Join(",", header.Value)));
            Check(denied.StatusCode == HttpStatusCode.NotFound && unknown.StatusCode == denied.StatusCode &&
                deniedBody == unknownBody && deniedHeaders == unknownHeaders &&
                !deniedBody.Contains(hidden.Id.ToString(), StringComparison.Ordinal) &&
                !deniedBody.Contains(hiddenEdge.Id.ToString(), StringComparison.Ordinal) &&
                !deniedBody.Contains("Fictional Hidden", StringComparison.Ordinal) &&
                !deniedHeaders.Contains(hidden.Id.ToString(), StringComparison.OrdinalIgnoreCase),
                "forbidden and unknown centers have identical responses");
            await app.StopAsync();
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
        Console.WriteLine("PASS authorized tree UI with persisted synthetic data and privacy filtering");
    }

    private sealed class DanglingReader : IAuthorizedTreeReader
    {
        internal static readonly Guid CenterId = Guid.Parse("00000000-0000-0000-0000-0000000000aa");
        internal static readonly Guid MissingId = Guid.Parse("00000000-0000-0000-0000-0000000000bb");
        internal static readonly Guid MissingEdgeId = Guid.Parse("10000000-0000-0000-0000-0000000000bb");
        internal static readonly Guid OtherEdgeId = Guid.Parse("10000000-0000-0000-0000-0000000000cc");

        public Task<AuthorizedTreeProjection?> ReadAsync(Guid center, TreeOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult(center == CenterId
                ? new AuthorizedTreeProjection(CenterId,
                    [new AuthorizedTreeNode(CenterId, "Fictional Lone Center", 0)],
                    [
                        new AuthorizedTreeEdge(MissingEdgeId, MissingId, CenterId, RelationKind.Parent),
                        new AuthorizedTreeEdge(OtherEdgeId, CenterId, MissingId, RelationKind.Spouse)
                    ],
                    [
                        new InferredSiblingConnection(MissingId, CenterId),
                        new InferredSiblingConnection(CenterId, MissingId)
                    ])
                : null);
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
