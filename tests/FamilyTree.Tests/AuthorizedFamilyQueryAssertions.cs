using System.Runtime.CompilerServices;
using System.Text.Json;
using FamilyTree.Domain;

internal static class AuthorizedFamilyQueryAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        var viewer = Guid.NewGuid();
        var memberFamily = Guid.NewGuid();
        var otherFamily = Guid.NewGuid();
        var publicMember = new Person(Guid.NewGuid(), "Ada Fictional");
        var hiddenMember = new Person(Guid.NewGuid(), "Ada Hidden");
        var otherTenant = new Person(Guid.NewGuid(), "Ada Other Family");
        var noFieldGrant = new Person(Guid.NewGuid(), "Ada Redacted");
        var photoOnly = new Person(Guid.NewGuid(), "Synthetic Photo");
        var named = new Person(Guid.NewGuid(), "Synthetic Named");
        var people = new[] { publicMember, hiddenMember, otherTenant, noFieldGrant, photoOnly, named };
        var grants = new[] {
            new ScopedFamilyGrant(viewer, memberFamily, MembershipState.Active,
                new HashSet<Guid> { publicMember.Id, noFieldGrant.Id, photoOnly.Id, named.Id },
                new HashSet<Guid>()),
            new ScopedFamilyGrant(viewer, otherFamily, MembershipState.Active,
                new HashSet<Guid> { otherTenant.Id },
                new HashSet<Guid>())
        };
        var fields = new FieldPrivacyPolicy(memberFamily, new[] {
            new FamilyFieldGrant(viewer, memberFamily, publicMember.Id,
                MembershipState.Active, new HashSet<ProfileField> { ProfileField.DisplayName }),
            new FamilyFieldGrant(viewer, memberFamily, noFieldGrant.Id,
                MembershipState.Active, new HashSet<ProfileField> { ProfileField.Contact }),
            // Explicit field grants must not rescue a person outside this family's
            // membership scope: authorization and field checks are independent.
            new FamilyFieldGrant(viewer, memberFamily, hiddenMember.Id,
                MembershipState.Active, new HashSet<ProfileField> { ProfileField.DisplayName }),
            new FamilyFieldGrant(viewer, memberFamily, otherTenant.Id,
                MembershipState.Active, new HashSet<ProfileField> { ProfileField.DisplayName }),
            new FamilyFieldGrant(viewer, memberFamily, photoOnly.Id,
                MembershipState.Active, new HashSet<ProfileField> { ProfileField.Photograph, ProfileField.Contact }),
            new FamilyFieldGrant(viewer, memberFamily, named.Id,
                MembershipState.Active, new HashSet<ProfileField> {
                    ProfileField.DisplayName, ProfileField.Photograph, ProfileField.Contact })
        });
        var auth = new MembershipScopedAuthorization(memberFamily, grants);
        var result = AuthorizedFamilyQuery.SearchAsync(viewer, people, "Ada", auth, fields)
            .GetAwaiter().GetResult();
        Check(result.Count == 1 && result[0].PersonId == publicMember.Id,
            "search must not enumerate hidden, cross-family or field-redacted persons");
        Check(typeof(AuthorizedPersonSummary).GetProperties().Select(p => p.Name)
            .ToHashSet().SetEquals(new[] { "PersonId", "DisplayName" }),
            "search output must exclude sensitive fields");
        var splitFamilyFields = new FieldPrivacyPolicy(otherFamily, new[] {
            new FamilyFieldGrant(viewer, otherFamily, otherTenant.Id,
                MembershipState.Active, new HashSet<ProfileField> { ProfileField.DisplayName })
        });
        Check(AuthorizedFamilyQuery.SearchAsync(viewer, people, "Ada", auth,
              splitFamilyFields).GetAwaiter().GetResult().Count == 0 &&
              AuthorizedFamilyQuery.GetAsync(viewer, otherTenant.Id, people, auth,
              splitFamilyFields).GetAwaiter().GetResult() is null,
              "cannot combine membership and field grants from different families");
        Check(AuthorizedFamilyQuery.SearchAsync(Guid.NewGuid(), people, "Ada", auth, fields)
            .GetAwaiter().GetResult().Count == 0, "unknown principal denied");
        Check(AuthorizedFamilyQuery.GetAsync(viewer, hiddenMember.Id, people, auth, fields)
            .GetAwaiter().GetResult() is null &&
              AuthorizedFamilyQuery.GetAsync(viewer, noFieldGrant.Id, people, auth, fields)
            .GetAwaiter().GetResult() is null &&
              AuthorizedFamilyQuery.GetAsync(viewer, photoOnly.Id, people, auth, fields)
            .GetAwaiter().GetResult() is null &&
              AuthorizedFamilyQuery.GetAsync(viewer, Guid.NewGuid(), people, auth, fields)
            .GetAwaiter().GetResult() is null,
            "hidden, contact-only, photo-only, and unknown lookups return identical null");
        var namedResult = AuthorizedFamilyQuery.GetAsync(viewer, named.Id, people, auth, fields)
            .GetAwaiter().GetResult();
        var namedJson = JsonSerializer.Serialize(namedResult);
        Check(namedResult is not null && namedResult.PersonId == named.Id &&
              namedResult.DisplayName == named.DisplayName &&
              !namedJson.Contains("Photograph", StringComparison.Ordinal) &&
              !namedJson.Contains("Contact", StringComparison.Ordinal) &&
              !namedJson.Contains("IsLiving", StringComparison.Ordinal),
            "display-name grant does not serialize media, contact, or living status");
        Check(AuthorizedFamilyQuery.SearchAsync(viewer, people, "Synthetic", auth, fields)
            .GetAwaiter().GetResult().Select(person => person.PersonId).ToHashSet()
            .SetEquals(new[] { named.Id }),
            "photo-only names are not searchable without a display-name grant");
        Check(AuthorizedFamilyQuery.SearchAsync(viewer, people, "Photo", auth, fields)
            .GetAwaiter().GetResult().Count == 0 &&
              AuthorizedFamilyQuery.SearchAsync(viewer, people, "Hidden", auth, fields)
            .GetAwaiter().GetResult().Count == 0 &&
              AuthorizedFamilyQuery.SearchAsync(viewer, people, "Unknown", auth, fields)
            .GetAwaiter().GetResult().Count == 0,
            "denied and unknown searches are both empty");
        Check(AuthorizedFamilyQuery.SearchAsync(viewer, people, "A", auth, fields)
            .GetAwaiter().GetResult().Count == 0, "one-character enumeration denied");
        Check(AuthorizedFamilyQuery.SearchAsync(viewer, people, new string('x', 81), auth, fields)
            .GetAwaiter().GetResult().Count == 0, "oversized search rejected");
        Console.WriteLine("PASS authorized search and enumeration/privacy negative tests");
    }

    private static void Check(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }
}
