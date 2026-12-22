using FamilyTree.Domain;

internal static class TreeProjectionAssertions
{
    public static async Task RunAsync()
    {
        var viewer = Guid.NewGuid();
        var center = new Person(Guid.NewGuid(), "Center");
        var father = new Person(Guid.NewGuid(), "Father");
        var mother = new Person(Guid.NewGuid(), "Mother");
        var sibling = new Person(Guid.NewGuid(), "Sibling");
        var child = new Person(Guid.NewGuid(), "Child");
        var spouse = new Person(Guid.NewGuid(), "Spouse");
        var friend = new Person(Guid.NewGuid(), "Friend");
        var secret = new Person(Guid.NewGuid(), "Hidden");
        var people = new[] { center, father, mother, sibling, child, spouse, friend, secret };
        var links = new[]
        {
            Relationship.Create(father.Id, center.Id, RelationKind.Parent),
            Relationship.Create(mother.Id, center.Id, RelationKind.Parent),
            Relationship.Create(father.Id, sibling.Id, RelationKind.Parent),
            Relationship.Create(center.Id, child.Id, RelationKind.Parent),
            Relationship.Create(center.Id, spouse.Id, RelationKind.Spouse),
            Relationship.Create(center.Id, friend.Id, RelationKind.Friend),
            Relationship.Create(center.Id, friend.Id, RelationKind.Neighbor),
            Relationship.Create(secret.Id, father.Id, RelationKind.Parent),
            Relationship.Create(center.Id, secret.Id, RelationKind.Friend)
        };
        var auth = new SyntheticAuthorization(people.Where(p => p.Id != secret.Id).Select(p => p.Id));
        var defaultTree = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(), auth);
        var verifiedTree = defaultTree ?? throw new InvalidOperationException("authorized center must be visible");
        var defaultIds = verifiedTree.Nodes.Select(x => x.Person.Id).ToHashSet();
        Ensure(defaultIds.SetEquals(new[] {center.Id, father.Id, mother.Id, child.Id, sibling.Id, spouse.Id }),
            "default tree must show direct family, sibling, spouse, but no social contacts");
        Ensure(verifiedTree.Relationships.All(e => defaultIds.Contains(e.FromPersonId) && defaultIds.Contains(e.ToPersonId)),
            "tree links must have authorized endpoints");
        Ensure(!defaultIds.Contains(secret.Id), "hidden people must never appear in nodes");
        Ensure(verifiedTree.Relationships.All(e => e.FromPersonId != secret.Id && e.ToPersonId != secret.Id),
            "hidden people must never leak through edges");
        Ensure(verifiedTree.Nodes.Single(x => x.Person.Id == father.Id).Generation == -1,
            "ancestor must be positioned above center");
        Ensure(verifiedTree.Nodes.Single(x => x.Person.Id == child.Id).Generation == 1,
            "descendant must be positioned below center");
        Ensure(verifiedTree.Nodes.Single(x => x.Person.Id == sibling.Id).Generation == 0,
            "sibling must stay in same generation");

        var zeroDepthSiblings = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(0, 0, false, true, false), auth);
        var verifiedSiblings = zeroDepthSiblings ?? throw new InvalidOperationException("authorized zero-depth tree must exist");
        Ensure(verifiedSiblings.Nodes.Select(x => x.Person.Id)
            .ToHashSet().SetEquals(new[] {center.Id, sibling.Id}),
            "zero-depth sibling view must exclude the out-of-depth parent");
        Ensure(verifiedSiblings.InferredSiblingConnections.Any(e =>
            (e.FirstPersonId == center.Id && e.SecondPersonId == sibling.Id)
            || (e.FirstPersonId == sibling.Id && e.SecondPersonId == center.Id)),
            "inferred sibling link must remain visible without leaking the parent");
        Ensure(!Mentions(verifiedSiblings, father.Id, father.DisplayName) &&
            !Mentions(verifiedSiblings, mother.Id, mother.DisplayName),
            "out-of-depth parents must not appear as a person id, name, or edge");

        var social = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(0, 0, false, false, true), auth);
        Ensure(social is not null && social.Nodes.Select(x => x.Person.Id)
            .ToHashSet().SetEquals(new[] {center.Id, friend.Id}),
            "social-only tree must respect all relation toggles and zero depth");
        Ensure(social!.Relationships.Count(e => e.ToPersonId == friend.Id) == 2,
            "distinct friend and neighbor links must both be preserved");
        var hiddenCenter = await PersonTreeProjector.ProjectAsync(
            viewer, secret.Id, people, links, new(), auth);
        var unknownCenter = await PersonTreeProjector.ProjectAsync(
            viewer, Guid.NewGuid(), people, links, new(), auth);
        Ensure(hiddenCenter is null && unknownCenter is null && hiddenCenter == unknownCenter,
            "unknown and forbidden centers should both return no graph");
        Ensure(await PersonTreeProjector.ProjectAsync(viewer, secret.Id, people, links, new(), auth) is null,
            "unknown and hidden centers should both return no graph");
        Ensure(await PersonTreeProjector.ProjectAsync(viewer, Guid.NewGuid(), people, links, new(), auth) is null,
            "unknown centers should return no graph");
        Ensure(typeof(PersonTreeProjection).GetProperties().Select(p => p.Name).All(name =>
                name is not ("Status" or "Message" or "Count" or "Elapsed" or "Timing" or "Reason")),
            "projection return has no status, message, count, or timing side channel");
        var spousesOff = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(4, 4, false, true, false), auth);
        Ensure(spousesOff is not null && spousesOff.Nodes.All(n => n.Person.Id != spouse.Id) &&
            spousesOff.Relationships.All(e => e.Kind is not (RelationKind.Spouse or RelationKind.Partner)) &&
            spousesOff.Nodes.Any(n => n.Person.Id == father.Id),
            "spouse toggle removes spouse nodes and edges rather than hiding them");
        var siblingsOff = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(4, 4, true, false, false), auth);
        Ensure(siblingsOff is not null && siblingsOff.Nodes.All(n => n.Person.Id != sibling.Id) &&
            siblingsOff.InferredSiblingConnections.Count == 0 &&
            siblingsOff.Relationships.All(e => e.Kind != RelationKind.Sibling),
            "sibling toggle removes sibling nodes, inferred links, and sibling edges");
        auth.DeniedRelationships.Add(links[4].Id);
        var withoutMarriage = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new(), auth);
        Ensure(withoutMarriage is not null && withoutMarriage.Nodes.All(x => x.Person.Id != spouse.Id),
            "relationship-level denial must hide an otherwise authorized person from traversal");
        await AssertDepthPrivacyAsync();
        Console.WriteLine("PASS 11 person-tree authorization and traversal assertions");
    }

    private static async Task AssertDepthPrivacyAsync()
    {
        var viewer = Guid.NewGuid();
        var center = new Person(Guid.NewGuid(), "Synthetic Center");
        var up = Enumerable.Range(0, 9)
            .Select(i => new Person(Guid.NewGuid(), $"Synthetic Ancestor {i + 1}"))
            .ToArray();
        var down = Enumerable.Range(0, 9)
            .Select(i => new Person(Guid.NewGuid(), $"Synthetic Descendant {i + 1}"))
            .ToArray();
        var spouse = new Person(Guid.NewGuid(), "Synthetic Spouse");
        var friend = new Person(Guid.NewGuid(), "Synthetic Friend");
        var people = up.Concat(down).Append(center).Append(spouse).Append(friend).ToArray();
        var links = new List<Relationship>
        {
            Relationship.Create(up[0].Id, center.Id, RelationKind.Parent),
            Relationship.Create(center.Id, down[0].Id, RelationKind.Parent),
            Relationship.Create(center.Id, spouse.Id, RelationKind.Spouse),
            Relationship.Create(center.Id, friend.Id, RelationKind.Friend),
            Relationship.Create(up[3].Id, up[4].Id, RelationKind.Spouse),
            Relationship.Create(up[7].Id, up[8].Id, RelationKind.Spouse)
        };
        for (var i = 1; i < up.Length; i++)
            links.Add(Relationship.Create(up[i].Id, up[i - 1].Id, RelationKind.Parent));
        for (var i = 1; i < down.Length; i++)
            links.Add(Relationship.Create(down[i - 1].Id, down[i].Id, RelationKind.Parent));
        var auth = new SyntheticAuthorization(people.Select(p => p.Id));

        var defaults = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(), auth);
        var verifiedDefaults = defaults ?? throw new InvalidOperationException("default depth must project");
        var defaultIds = verifiedDefaults.Nodes.Select(n => n.Person.Id).ToHashSet();
        Ensure(defaultIds.Contains(up[3].Id) && !defaultIds.Contains(up[4].Id) &&
            defaultIds.Contains(down[3].Id) && !defaultIds.Contains(down[4].Id) &&
            defaultIds.Contains(spouse.Id) && !defaultIds.Contains(friend.Id) &&
            verifiedDefaults.Nodes.Single(n => n.Person.Id == up[3].Id).Generation == -4 &&
            verifiedDefaults.Nodes.Single(n => n.Person.Id == down[3].Id).Generation == 4,
            "defaults remain 4/4, include spouses, and exclude social and the next generation");
        Ensure(!Mentions(verifiedDefaults, up[4].Id, up[4].DisplayName),
            "ancestor outside default depth must not reappear as a spouse");

        var aboveOnly = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(8, 0, true, false, false), auth);
        var verifiedAbove = aboveOnly ?? throw new InvalidOperationException("depth 8 above must project");
        var aboveIds = verifiedAbove.Nodes.Select(n => n.Person.Id).ToHashSet();
        Ensure(aboveIds.Contains(up[7].Id) && !aboveIds.Contains(up[8].Id) &&
            down.All(person => !aboveIds.Contains(person.Id)) && aboveIds.Contains(spouse.Id) &&
            !Mentions(verifiedAbove, up[8].Id, up[8].DisplayName),
            "eight ancestors stay independent of descendants and do not reveal the ninth");

        var belowOnly = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(0, 8, false, false, false), auth);
        var verifiedBelow = belowOnly ?? throw new InvalidOperationException("depth 8 below must project");
        var belowIds = verifiedBelow.Nodes.Select(n => n.Person.Id).ToHashSet();
        Ensure(belowIds.Contains(down[7].Id) && !belowIds.Contains(down[8].Id) &&
            up.All(person => !belowIds.Contains(person.Id)) && !belowIds.Contains(spouse.Id),
            "eight descendants stay independent of ancestors");
        links.Add(Relationship.Create(center.Id, down[0].Id, RelationKind.Spouse));
        links.Add(Relationship.Create(center.Id, down[0].Id, RelationKind.Friend));
        links.Add(Relationship.Create(down[0].Id, down[1].Id, RelationKind.Spouse));
        var noDescendantReentry = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(0, 0, true, true, true), auth);
        Ensure(noDescendantReentry is not null &&
            !Mentions(noDescendantReentry, down[0].Id, down[0].DisplayName),
            "descendant outside requested depth must not reappear as a spouse or social contact");
        var limitedBelow = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, people, links, new TreeOptions(0, 1, true, false, false), auth);
        Ensure(limitedBelow is not null && limitedBelow.Nodes.Any(n => n.Person.Id == down[0].Id) &&
            !Mentions(limitedBelow, down[1].Id, down[1].DisplayName),
            "spouse toggle must not pull a descendant past the requested depth");
        await ExpectDepthRejectedAsync(viewer, center.Id, people, links, auth, new TreeOptions(9, 0));
        await ExpectDepthRejectedAsync(viewer, center.Id, people, links, auth, new TreeOptions(0, 9));

        var parent = new Person(Guid.NewGuid(), "Synthetic Parent");
        var sibling = new Person(Guid.NewGuid(), "Synthetic Sibling");
        var partner = new Person(Guid.NewGuid(), "Synthetic Partner");
        var child = new Person(Guid.NewGuid(), "Synthetic Child");
        var hidden = new Person(Guid.NewGuid(), "Synthetic Hidden");
        var parentEdge = Relationship.Create(parent.Id, center.Id, RelationKind.Parent, parent.DisplayName);
        var siblingParentEdge = Relationship.Create(parent.Id, sibling.Id, RelationKind.Parent);
        var spouseEdge = Relationship.Create(center.Id, parent.Id, RelationKind.Spouse);
        var parentFriendEdge = Relationship.Create(center.Id, parent.Id, RelationKind.Friend);
        var explicitSiblingEdge = Relationship.Create(parent.Id, center.Id, RelationKind.Sibling);
        var partnerEdge = Relationship.Create(center.Id, partner.Id, RelationKind.Partner);
        var childEdge = Relationship.Create(center.Id, child.Id, RelationKind.Parent);
        var childFriendEdge = Relationship.Create(center.Id, child.Id, RelationKind.Neighbor);
        var hiddenEdge = Relationship.Create(center.Id, hidden.Id, RelationKind.Parent);
        var lateralPeople = new[] { center, parent, sibling, partner, child, hidden };
        var lateralLinks = new Relationship[]
        {
            parentEdge, siblingParentEdge, spouseEdge, parentFriendEdge, explicitSiblingEdge,
            partnerEdge, childEdge, childFriendEdge, hiddenEdge
        };
        var lateralAuth = new SyntheticAuthorization(
            lateralPeople.Where(person => person.Id != hidden.Id).Select(person => person.Id));
        var reintroduced = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, lateralPeople, lateralLinks,
            new TreeOptions(0, 1, true, true, true), lateralAuth);
        var verified = reintroduced ?? throw new InvalidOperationException("authorized center must project");
        Ensure(!Mentions(verified, parent.Id, parent.DisplayName) &&
            !Mentions(verified, hidden.Id, hidden.DisplayName) &&
            verified.Nodes.Any(n => n.Person.Id == sibling.Id) &&
            verified.Nodes.Any(n => n.Person.Id == partner.Id) &&
            verified.Nodes.Any(n => n.Person.Id == child.Id) &&
            verified.Relationships.Any(e => e.Id == partnerEdge.Id) &&
            verified.Relationships.Any(e => e.Id == childFriendEdge.Id) &&
            verified.InferredSiblingConnections.Any(e =>
                (e.FirstPersonId == center.Id && e.SecondPersonId == sibling.Id) ||
                (e.FirstPersonId == sibling.Id && e.SecondPersonId == center.Id)),
            "toggles must not reintroduce an out-of-depth parent id, name, or edge");

        var socialOff = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, lateralPeople, lateralLinks,
            new TreeOptions(0, 1, true, true, false), lateralAuth);
        Ensure(socialOff is not null && socialOff.Nodes.Any(n => n.Person.Id == child.Id) &&
            socialOff.Relationships.Any(e => e.Id == childEdge.Id) &&
            socialOff.Relationships.All(e => e.Id != childFriendEdge.Id &&
                e.Kind is not (RelationKind.Friend or RelationKind.Neighbor or
                    RelationKind.Mentor or RelationKind.Other)) &&
            !Mentions(socialOff, parent.Id, parent.DisplayName),
            "social toggle removes social edges instead of marking them hidden");
        var partnersOff = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, lateralPeople, lateralLinks,
            new TreeOptions(1, 0, false, false, false), lateralAuth);
        Ensure(partnersOff is not null && partnersOff.Nodes.Any(n => n.Person.Id == parent.Id) &&
            partnersOff.Nodes.All(n => n.Person.Id != partner.Id) &&
            partnersOff.Relationships.Any(e => e.Id == parentEdge.Id) &&
            partnersOff.Relationships.All(e => e.Kind is not (RelationKind.Spouse or RelationKind.Partner)),
            "spouse toggle removes partner nodes while an in-depth parent edge remains");
        lateralAuth.DeniedRelationships.Add(childFriendEdge.Id);
        var deniedEdge = await PersonTreeProjector.ProjectAsync(
            viewer, center.Id, lateralPeople, lateralLinks,
            new TreeOptions(0, 1, true, true, true), lateralAuth);
        Ensure(deniedEdge is not null && deniedEdge.Nodes.Any(n => n.Person.Id == child.Id) &&
            deniedEdge.Relationships.Any(e => e.Id == childEdge.Id) &&
            deniedEdge.Relationships.All(e => e.Id != childFriendEdge.Id &&
                e.FromPersonId != hidden.Id && e.ToPersonId != hidden.Id),
            "an edge is omitted unless both people and the relationship are authorized");
    }

    private static async Task ExpectDepthRejectedAsync(Guid viewer, Guid centerId,
        IReadOnlyList<Person> people, IReadOnlyList<Relationship> links,
        IFamilyAuthorization auth, TreeOptions options)
    {
        var rejected = false;
        try
        {
            await PersonTreeProjector.ProjectAsync(viewer, centerId, people, links, options, auth);
        }
        catch (ArgumentOutOfRangeException)
        {
            rejected = true;
        }
        Ensure(rejected, "depth outside 0-8 is rejected without projecting a partial graph");
    }

    private static bool Mentions(PersonTreeProjection tree, Guid personId, string name) =>
        tree.Nodes.Any(n => n.Person.Id == personId || n.Person.DisplayName == name) ||
        tree.Relationships.Any(e => e.FromPersonId == personId || e.ToPersonId == personId ||
            (e.Label?.Contains(name, StringComparison.Ordinal) ?? false)) ||
        tree.InferredSiblingConnections.Any(e =>
            e.FirstPersonId == personId || e.SecondPersonId == personId);

    private static void Ensure(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }

    private sealed class SyntheticAuthorization(IEnumerable<Guid> personIds) : IFamilyAuthorization
    {
        private readonly HashSet<Guid> _persons = personIds.ToHashSet();
        public HashSet<Guid> DeniedRelationships { get; } = new();
        public Task<bool> CanSeePersonAsync(Guid viewerId, Guid personId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_persons.Contains(personId));
        public Task<bool> CanSeeRelationshipAsync(Guid viewerId, Relationship relationship,
            CancellationToken cancellationToken = default)
            => Task.FromResult(!DeniedRelationships.Contains(relationship.Id));
    }
}
