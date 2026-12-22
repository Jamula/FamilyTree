using System.Runtime.CompilerServices;
using System.Text.Json;
using FamilyTree.Domain;

internal static class FieldRedactedTreeAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        var viewer=Guid.NewGuid();var family=Guid.NewGuid();var branch=Guid.NewGuid();
        var center=new Person(Guid.NewGuid(),"Fictional Center",IsLiving:true);
        var visible=new Person(Guid.NewGuid(),"Fictional Child",IsLiving:false);
        var secret=new Person(Guid.NewGuid(),"PRIVATE PERSON",IsLiving:false);
        var edge=Relationship.Create(center.Id,visible.Id,RelationKind.Parent);
        var hiddenEdge=Relationship.Create(center.Id,secret.Id,RelationKind.Parent);
        var social=Relationship.Create(center.Id,visible.Id,RelationKind.Other,"PRIVATE LABEL");
        var people=new[]{center,visible,secret};
        var relations=new[]{edge,hiddenEdge,social};
        var grants=new[]{
            new BranchVisibilityGrant(viewer,family,branch,MembershipState.Active,
                new HashSet<Guid>{center.Id,visible.Id,secret.Id},
                new HashSet<Guid>{edge.Id,hiddenEdge.Id,social.Id})
        };
        var fields=new FieldPrivacyPolicy(family,new[]{
            new FamilyFieldGrant(viewer,family,center.Id,MembershipState.Active,
                new HashSet<ProfileField>{ProfileField.DisplayName}),
            new FamilyFieldGrant(viewer,family,visible.Id,MembershipState.Active,
                new HashSet<ProfileField>{ProfileField.DisplayName}),
            new FamilyFieldGrant(viewer,family,secret.Id,MembershipState.Active,
                new HashSet<ProfileField>{ProfileField.Contact})
        });
        var view=FieldRedactedTreeQuery.ProjectAsync(viewer,family,branch,center.Id,
            people,relations,new TreeOptions(SocialConnections:true),grants,fields)
            .GetAwaiter().GetResult();
        Check(view is not null && view.Nodes.Select(n=>n.PersonId).ToHashSet()
            .SetEquals(new[]{center.Id,visible.Id}),"hidden field cannot reveal person");
        Check(view!.Edges.Select(e=>e.RelationshipId).ToHashSet()
            .SetEquals(new[]{edge.Id,social.Id}),"only fully authorized edges exposed");
        Check(!typeof(AuthorizedTreeNode).GetProperties().Any(x=>
            x.Name=="IsLiving"||x.Name=="BirthDate"||x.Name=="Contact"),
            "node DTO does not expose sensitive fields");
        Check(typeof(AuthorizedTreeNode).GetProperties().Select(p=>p.Name).ToHashSet()
            .SetEquals(new[]{"PersonId","DisplayName","Generation"}),
            "redacted node serializes only id, display name, and generation");
        Check(!typeof(AuthorizedTreeEdge).GetProperties().Any(x=>
            x.Name=="Label"),"relationship label redacted");
        Check(!typeof(AuthorizedTreeEdge).GetProperties().Any(x=>
            x.Name is "Label" or "IsLiving" or "Contact" or "Photograph" or "Media" or "BirthDate"),
            "redacted edge does not serialize labels, media, contacts, or dates");
        Check(typeof(AuthorizedTreeProjection).GetProperties().Select(p=>p.Name).All(name=>
            name is not ("Status" or "Message" or "Count" or "Elapsed" or "Timing" or "Reason")),
            "redacted projection has no status, message, count, or timing channel");
        var payload=JsonSerializer.Serialize(view);
        Check(!payload.Contains("PRIVATE LABEL",StringComparison.Ordinal)&&
            !payload.Contains("PRIVATE PERSON",StringComparison.Ordinal)&&
            !payload.Contains("IsLiving",StringComparison.Ordinal)&&
            !payload.Contains("true",StringComparison.OrdinalIgnoreCase)&&
            !payload.Contains("false",StringComparison.OrdinalIgnoreCase),
            "serialized redacted tree omits labels, living status, and hidden names");
        var denied=FieldRedactedTreeQuery.ProjectAsync(viewer,family,branch,secret.Id,
            people,relations,new TreeOptions(),grants,fields)
            .GetAwaiter().GetResult();
        var missing=FieldRedactedTreeQuery.ProjectAsync(viewer,family,branch,
            Guid.NewGuid(),people,relations,new TreeOptions(),grants,fields)
            .GetAwaiter().GetResult();
        Check(denied is null && missing is null,
            "denied and unknown centers non-enumerating");
        var wrongFieldScope=new FieldPrivacyPolicy(Guid.NewGuid(),[]);
        Check(FieldRedactedTreeQuery.ProjectAsync(viewer,family,branch,center.Id,
            people,relations,new TreeOptions(),grants,wrongFieldScope)
            .GetAwaiter().GetResult() is null,
            "cross-family field and branch grants cannot be combined");
        Check(FieldRedactedTreeQuery.ProjectAsync(viewer,family,Guid.NewGuid(),center.Id,
            people,relations,new TreeOptions(),grants,fields)
            .GetAwaiter().GetResult() is null,
            "wrong branch cannot see center");
        Check(FieldRedactedTreeQuery.ProjectAsync(Guid.NewGuid(),family,branch,center.Id,
            people,relations,new TreeOptions(),grants,fields)
            .GetAwaiter().GetResult() is null,
            "untrusted viewer denied");
        var depthCenter=new Person(Guid.NewGuid(),"Synthetic Center",IsLiving:true);
        var depthParent=new Person(Guid.NewGuid(),"Synthetic Parent",IsLiving:false);
        var depthSibling=new Person(Guid.NewGuid(),"Synthetic Sibling");
        var depthPartner=new Person(Guid.NewGuid(),"Synthetic Partner",IsLiving:false);
        var photoOnly=new Person(Guid.NewGuid(),"Synthetic Photo",IsLiving:false);
        var depthParentEdge=Relationship.Create(depthParent.Id,depthCenter.Id,RelationKind.Parent,
            "synthetic-contact@example.test");
        var depthSiblingEdge=Relationship.Create(depthParent.Id,depthSibling.Id,RelationKind.Parent);
        var depthSpouseEdge=Relationship.Create(depthCenter.Id,depthParent.Id,RelationKind.Spouse,
            "synthetic-photo-token");
        var depthPartnerEdge=Relationship.Create(depthCenter.Id,depthPartner.Id,RelationKind.Partner,
            "synthetic-photo-token");
        var photoEdge=Relationship.Create(depthCenter.Id,photoOnly.Id,RelationKind.Parent,
            "synthetic-photo-token");
        var depthPeople=new[]{depthCenter,depthParent,depthSibling,depthPartner,photoOnly};
        var depthRelations=new[]{depthParentEdge,depthSiblingEdge,depthSpouseEdge,depthPartnerEdge,photoEdge};
        var depthIds=depthPeople.Select(p=>p.Id).ToHashSet();
        var depthEdgeIds=depthRelations.Select(e=>e.Id).ToHashSet();
        var depthGrants=new[]{new BranchVisibilityGrant(viewer,family,branch,MembershipState.Active,
            depthIds,depthEdgeIds)};
        var depthFields=new FieldPrivacyPolicy(family,new[]{
            new FamilyFieldGrant(viewer,family,depthCenter.Id,MembershipState.Active,
                new HashSet<ProfileField>{ProfileField.DisplayName,ProfileField.Photograph,ProfileField.Contact}),
            new FamilyFieldGrant(viewer,family,depthParent.Id,MembershipState.Active,
                new HashSet<ProfileField>{ProfileField.DisplayName,ProfileField.Photograph,ProfileField.Contact}),
            new FamilyFieldGrant(viewer,family,depthSibling.Id,MembershipState.Active,
                new HashSet<ProfileField>{ProfileField.DisplayName}),
            new FamilyFieldGrant(viewer,family,depthPartner.Id,MembershipState.Active,
                new HashSet<ProfileField>{ProfileField.DisplayName,ProfileField.Photograph,ProfileField.Contact}),
            new FamilyFieldGrant(viewer,family,photoOnly.Id,MembershipState.Active,
                new HashSet<ProfileField>{ProfileField.Photograph,ProfileField.Contact})
        });
        var depthView=FieldRedactedTreeQuery.ProjectAsync(viewer,family,branch,depthCenter.Id,
            depthPeople,depthRelations,new TreeOptions(0,0,true,true,true),depthGrants,depthFields)
            .GetAwaiter().GetResult();
        Check(depthView is not null && depthView.Nodes.Select(n=>n.PersonId).ToHashSet()
            .SetEquals(new[]{depthCenter.Id,depthSibling.Id,depthPartner.Id}),
            "out-of-depth parent and photo-only person are omitted");
        Check(depthView!.Edges.All(e=>e.FromPersonId!=depthParent.Id && e.ToPersonId!=depthParent.Id &&
            e.FromPersonId!=photoOnly.Id && e.ToPersonId!=photoOnly.Id) &&
            depthView.SiblingConnections.Any(e=>
                (e.FirstPersonId==depthCenter.Id && e.SecondPersonId==depthSibling.Id) ||
                (e.FirstPersonId==depthSibling.Id && e.SecondPersonId==depthCenter.Id)),
            "inferred sibling remains without a parent id or edge");
        var depthPayload=JsonSerializer.Serialize(depthView);
        Check(depthPayload.Contains(depthPartner.DisplayName,StringComparison.Ordinal)&&
            !depthPayload.Contains(depthParent.DisplayName,StringComparison.Ordinal)&&
            !depthPayload.Contains(photoOnly.DisplayName,StringComparison.Ordinal)&&
            !depthPayload.Contains("synthetic-photo-token",StringComparison.Ordinal)&&
            !depthPayload.Contains("synthetic-contact@example.test",StringComparison.Ordinal)&&
            !depthPayload.Contains("IsLiving",StringComparison.Ordinal)&&
            !depthPayload.Contains("Photograph",StringComparison.Ordinal)&&
            !depthPayload.Contains("true",StringComparison.OrdinalIgnoreCase)&&
            !depthPayload.Contains("false",StringComparison.OrdinalIgnoreCase),
            "display-name grant does not serialize media, contact, or living status");
        Check(FieldRedactedTreeQuery.ProjectAsync(viewer,family,branch,photoOnly.Id,
            depthPeople,depthRelations,new TreeOptions(),depthGrants,depthFields)
            .GetAwaiter().GetResult() is null &&
            FieldRedactedTreeQuery.ProjectAsync(viewer,family,branch,Guid.NewGuid(),
            depthPeople,depthRelations,new TreeOptions(),depthGrants,depthFields)
            .GetAwaiter().GetResult() is null,
            "photo-only and unknown centers are both null");
        Console.WriteLine("PASS field-redacted graph DTO privacy and cross-scope tests");
    }
    static void Check(bool condition,string message)
    {if(!condition)throw new InvalidOperationException(message);}
}
