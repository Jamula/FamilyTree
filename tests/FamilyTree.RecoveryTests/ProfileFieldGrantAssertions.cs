using System.Security.Cryptography;
using FamilyTree.Domain;
using FamilyTree.Persistence;

internal static class ProfileFieldGrantAssertions
{
    public static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "familytree-fields-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "synthetic.sqlite");
        var familyKey = RandomNumberGenerator.GetBytes(32);
        var familyId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var memberId = Guid.NewGuid();
        var outsiderId = Guid.NewGuid();
        var person = new Person(Guid.NewGuid(), "Fictional Field Person");
        var branchId = Guid.NewGuid();
        try
        {
            using (var store = new SqliteFamilyStore(databasePath, familyKey))
            {
                store.CreateFictionalFamily(familyId, adminId);
                var invitation = store.IssueInvitation(
                    familyId, adminId, memberId, DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow);
                store.AcceptInvitation(familyId, memberId, invitation, DateTimeOffset.UtcNow);
                store.ApproveMember(familyId, adminId, memberId);
                var proposal = store.ProposePerson(familyId, memberId, person);
                store.ReviewPerson(familyId, adminId, proposal, approve: true);
            }

            var grants = new SqliteGraphGrantStore(databasePath);
            grants.GrantPerson(familyId, branchId, adminId, memberId, person.Id);
            grants.GrantDisplayName(familyId, branchId, adminId, memberId, person.Id);
            ExpectDenied(() => grants.GrantProfileField(
                familyId, branchId, memberId, memberId, person.Id, ProfileField.BirthDate),
                "a member cannot grant a restricted field");
            ExpectDenied(() => grants.GrantProfileField(
                familyId, branchId, adminId, outsiderId, person.Id, ProfileField.BirthDate),
                "an outsider cannot receive a field grant");
            Expect<ArgumentException>(() => grants.GrantProfileField(
                familyId, branchId, adminId, memberId, person.Id, ProfileField.DisplayName),
                "display name uses its own grant");

            grants.GrantProfileField(familyId, branchId, adminId, memberId, person.Id, ProfileField.BirthDate);
            grants.GrantProfileField(familyId, branchId, adminId, memberId, person.Id, ProfileField.LifeEvent);
            using (var store = new SqliteFamilyStore(databasePath, familyKey))
            {
                var request = store.LoadAuthorizedGedcomExportRequest(memberId, familyId, branchId);
                Check(request is not null, "a granted member can export the authorized person");
                Check(request!.TrustedFieldPolicy.CanRead(memberId, person.Id, ProfileField.BirthDate),
                    "a persisted birth-date grant is reloaded");
                Check(request.TrustedFieldPolicy.CanRead(memberId, person.Id, ProfileField.LifeEvent),
                    "a persisted life-event grant is reloaded");
                Check(!request.TrustedFieldPolicy.CanRead(memberId, person.Id, ProfileField.Contact) &&
                      !request.TrustedFieldPolicy.CanRead(memberId, person.Id, ProfileField.Photograph) &&
                      !request.TrustedFieldPolicy.CanRead(memberId, person.Id, ProfileField.MinorDetails),
                    "contact, photograph, and minor details stay denied without grants");
                Check(request.People.Single().Events is null, "missing import metadata adds no dates");
            }

            grants.RevokeProfileField(familyId, branchId, adminId, memberId, person.Id, ProfileField.BirthDate);
            using (var store = new SqliteFamilyStore(databasePath, familyKey))
            {
                var request = store.LoadAuthorizedGedcomExportRequest(memberId, familyId, branchId);
                Check(request is not null &&
                      !request.TrustedFieldPolicy.CanRead(memberId, person.Id, ProfileField.BirthDate) &&
                      request.TrustedFieldPolicy.CanRead(memberId, person.Id, ProfileField.LifeEvent),
                    "revoking one field leaves the other grant intact");
            }

            grants.RevokePerson(familyId, branchId, adminId, memberId, person.Id);
            grants.GrantPerson(familyId, branchId, adminId, memberId, person.Id);
            grants.GrantDisplayName(familyId, branchId, adminId, memberId, person.Id);
            using (var store = new SqliteFamilyStore(databasePath, familyKey))
            {
                var request = store.LoadAuthorizedGedcomExportRequest(memberId, familyId, branchId);
                Check(request is not null &&
                      !request.TrustedFieldPolicy.CanRead(memberId, person.Id, ProfileField.LifeEvent),
                    "removing person visibility removes field grants");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(familyKey);
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void ExpectDenied(Action action, string reason)
    {
        try
        {
            action();
            throw new InvalidOperationException(reason);
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void Expect<TException>(Action action, string reason) where TException : Exception
    {
        try
        {
            action();
            throw new InvalidOperationException(reason);
        }
        catch (TException)
        {
        }
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
    }
}
