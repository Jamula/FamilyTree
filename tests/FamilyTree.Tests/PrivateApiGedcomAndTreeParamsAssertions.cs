using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FamilyTree.Api;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using FamilyTree.ServiceDefaults;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

internal static class PrivateApiGedcomAndTreeParamsAssertions
{
    private const string Authority = "https://accounts.google.com";
    private const string OwnerSubject = "synthetic-gedcom-api-owner";
    private const string AuthorSubject = "synthetic-gedcom-api-author";
    private const string ReviewerSubject = "synthetic-gedcom-api-reviewer";
    private const string OutsiderSubject = "synthetic-gedcom-api-outsider";

    [ModuleInitializer]
    internal static void Run()
    {
        // Keep HTTP/Kestrel integration off module initializers to avoid CLR
        // loader-lock deadlocks; RunAsync() is invoked after startup completes.
        AssertUnitHelpersAndDisabledSingletons();
        AssertSnapshotReaderAndScopedGedcomEdgeBranches();
        AssertLegacyGedcomRelationshipVisibility();
    }

    internal static async Task RunAsync()
    {
        await AssertDefaultOffGedcomAndVisibilityRoutesAsync();
        await AssertEndToEndTreeParamsGedcomAndTelemetryAsync();
        Console.WriteLine("PASS private API tree query parameters, GEDCOM preview/moderation/export, visibility grants, and bounded telemetry assertions");
    }

    private static void AssertUnitHelpersAndDisabledSingletons()
    {
        // VerifiedGedcomActorContext guards and nested scope restoration
        var actorCtx = new VerifiedGedcomActorContext();
        Check(actorCtx.Current == Guid.Empty, "actor context starts empty");
        Expect<UnauthorizedAccessException>(() => actorCtx.Enter(Guid.Empty),
            "empty verified principal rejected");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var outerScope = actorCtx.Enter(first);
        Check(actorCtx.Current == first, "outer actor scope applied");
        using (var innerScope = actorCtx.Enter(second))
            Check(actorCtx.Current == second, "inner actor scope overrides outer");
        Check(actorCtx.Current == first, "inner dispose restores outer actor");
        outerScope.Dispose();
        outerScope.Dispose(); // idempotent double-dispose
        Check(actorCtx.Current == Guid.Empty, "outer dispose clears actor context");

        // TryReadTreeOptions defaults, valid bounds, and invalid inputs
        var defaultCtx = new DefaultHttpContext();
        Check(PrivateApiEndpoints.TryReadTreeOptions(defaultCtx, out var defaults) &&
            defaults.GenerationsAbove == 4 && defaults.GenerationsBelow == 4 &&
            defaults.Spouses && defaults.SiblingBranches && !defaults.SocialConnections,
            "empty query string uses TreeOptions defaults");

        var customCtx = new DefaultHttpContext();
        customCtx.Request.QueryString = new QueryString(
            "?above=0&below=8&spouses=false&siblings=false&social=true");
        Check(PrivateApiEndpoints.TryReadTreeOptions(customCtx, out var custom) &&
            custom.GenerationsAbove == 0 && custom.GenerationsBelow == 8 &&
            !custom.Spouses && !custom.SiblingBranches && custom.SocialConnections,
            "valid tree query parameters parsed cleanly");

        foreach (var badQuery in new[]
        {
            "?above=-1",
            "?above=9",
            "?above=abc",
            "?above=1&above=2",
            "?below=9",
            "?below=xyz",
            "?spouses=yes",
            "?spouses=true&spouses=false",
            "?siblings=1",
            "?social=maybe"
        })
        {
            var badCtx = new DefaultHttpContext();
            badCtx.Request.QueryString = new QueryString(badQuery);
            Check(!PrivateApiEndpoints.TryReadTreeOptions(badCtx, out _),
                $"invalid tree query rejected: {badQuery}");
        }

        // TryParseResolutions valid & invalid inputs
        Check(PrivateApiGedcomEndpoints.TryParseResolutions(null, out var emptyRes) &&
            emptyRes.Count == 0, "null resolutions accepted as empty");
        Check(PrivateApiGedcomEndpoints.TryParseResolutions([], out var emptyList) &&
            emptyList.Count == 0, "empty resolutions accepted");
        Check(PrivateApiGedcomEndpoints.TryParseResolutions(
            [new("@I1@", Guid.NewGuid().ToString("D"), "MergeIntoExisting"),
             new("@I2@", null, "SkipIncoming"),
             new("@I3@", null, "CreateNew")], out var validRes) && validRes.Count == 3,
            "valid resolutions parsed");
        Check(!PrivateApiGedcomEndpoints.TryParseResolutions([null!], out _),
            "null resolution element rejected");
        Check(!PrivateApiGedcomEndpoints.TryParseResolutions(
            [new("", null, "CreateNew")], out _), "blank incoming pointer rejected");
        Check(!PrivateApiGedcomEndpoints.TryParseResolutions(
            [new("@I1@", null, "UnknownAction")], out _), "unknown resolution action rejected");

        // TryReadGedcomJsonAsync edge cases (ContentLength > 384KiB, streaming > 384KiB, empty, invalid JSON)
        var clOversized = new DefaultHttpContext();
        clOversized.Request.ContentLength = 400_000;
        clOversized.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        Check(PrivateApiGedcomEndpoints.TryReadGedcomJsonAsync<PrivateApiGedcomEndpoints.GedcomPreviewRequest>(
            clOversized).GetAwaiter().GetResult() is null,
            "oversized Content-Length rejected");

        var streamOversized = new DefaultHttpContext();
        streamOversized.Request.Body = new MemoryStream(
            Encoding.UTF8.GetBytes("{\"gedcomText\":\"" + new string('a', 395_000) + "\"}"));
        Check(PrivateApiGedcomEndpoints.TryReadGedcomJsonAsync<PrivateApiGedcomEndpoints.GedcomPreviewRequest>(
            streamOversized).GetAwaiter().GetResult() is null,
            "oversized streaming body rejected");

        var emptyBody = new DefaultHttpContext();
        emptyBody.Request.Body = new MemoryStream();
        Check(PrivateApiGedcomEndpoints.TryReadGedcomJsonAsync<PrivateApiGedcomEndpoints.GedcomPreviewRequest>(
            emptyBody).GetAwaiter().GetResult() is null, "empty GEDCOM body rejected");

        var malformedBody = new DefaultHttpContext();
        malformedBody.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{not-json"));
        Check(PrivateApiGedcomEndpoints.TryReadGedcomJsonAsync<PrivateApiGedcomEndpoints.GedcomPreviewRequest>(
            malformedBody).GetAwaiter().GetResult() is null, "malformed GEDCOM JSON rejected");

        // Disabled DI singletons fail closed
        var disabledBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        disabledBuilder.Configuration.Sources.Clear();
        Check(!PrivateApiComposition.Configure(disabledBuilder, []),
            "private API disabled by default");
        using var sp = disabledBuilder.Services.BuildServiceProvider();
        Expect<InvalidOperationException>(() => sp.GetRequiredService<VerifiedGedcomActorContext>(),
            "disabled GEDCOM actor context fails closed");
        Expect<InvalidOperationException>(() => sp.GetRequiredService<SqliteReviewedGedcomImportProvider>(),
            "disabled GEDCOM import provider fails closed");
    }

    private static void AssertSnapshotReaderAndScopedGedcomEdgeBranches()
    {
        var dir = Path.Join(Path.GetTempPath(), "familytree-snap-edge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Join(dir, "snap.sqlite");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var store = new SqliteFamilyStore(dbPath, key);
            var fam = Guid.NewGuid();
            var branch = Guid.NewGuid();
            var admin = Guid.NewGuid();
            var member = Guid.NewGuid();
            store.CreateFictionalFamily(fam, admin);
            var now = DateTimeOffset.UtcNow;
            var inv = store.IssueInvitation(fam, admin, member, now.AddDays(1), now);
            store.AcceptInvitation(fam, member, inv, now);
            store.ApproveMember(fam, admin, member);

            // Empty-GUID & missing-visibility-table guards
            Check(store.LoadAuthorizedTreeSnapshot(Guid.Empty, fam, branch, Guid.NewGuid(), new TreeOptions()) is null,
                "empty viewer tree snapshot null");
            Check(store.LoadAuthorizedTreeSnapshot(admin, Guid.Empty, branch, Guid.NewGuid(), new TreeOptions()) is null,
                "empty family tree snapshot null");
            Check(store.LoadAuthorizedTreeSnapshot(admin, fam, Guid.Empty, Guid.NewGuid(), new TreeOptions()) is null,
                "empty branch tree snapshot null");
            Check(store.LoadAuthorizedTreeSnapshot(admin, fam, branch, Guid.Empty, new TreeOptions()) is null,
                "empty center tree snapshot null");
            Check(store.LoadAuthorizedTreeSnapshot(admin, fam, branch, Guid.NewGuid(), new TreeOptions()) is null,
                "tree snapshot before visibility tables null");
            Check(store.LoadAuthorizedGedcomPreviewCandidates(Guid.Empty, fam, branch) is null &&
                store.LoadAuthorizedGedcomPreviewCandidates(admin, Guid.Empty, branch) is null &&
                store.LoadAuthorizedGedcomPreviewCandidates(admin, fam, Guid.Empty) is null,
                "empty ID preview candidates null");
            Check(store.LoadAuthorizedGedcomPreviewCandidates(admin, fam, branch)!.Count == 0,
                "preview candidates before visibility tables empty");
            Check(store.LoadAuthorizedGedcomExportRequest(Guid.Empty, fam, branch) is null &&
                store.LoadAuthorizedGedcomExportRequest(admin, Guid.Empty, branch) is null &&
                store.LoadAuthorizedGedcomExportRequest(admin, fam, Guid.Empty) is null &&
                store.LoadAuthorizedGedcomExportRequest(admin, fam, branch) is null,
                "empty ID or missing tables export request null");

            // Scoped GEDCOM staging/approval negative branches
            var validBytes = Encoding.UTF8.GetBytes("0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME Fictional /Alpha/\n0 @I2@ INDI\n1 NAME Fictional /Beta/\n1 ASSO @I1@\n2 ROLE FRIEND\n0 TRLR\n");
            Expect<InvalidOperationException>(() => store.StageScopedGedcomImport(fam, branch, member, ReadOnlyMemory<byte>.Empty, []),
                "empty GEDCOM rejected");
            Expect<InvalidOperationException>(() => store.StageScopedGedcomImport(fam, branch, member, new byte[GedcomInteroperability.MaxBytes + 1], []),
                "oversized GEDCOM rejected");
            // No gedcom_branch_authority table yet
            Expect<UnauthorizedAccessException>(() => store.StageScopedGedcomImport(fam, branch, member, validBytes, []),
                "staging without authority table rejected");

            var actor = admin;
            using var gedcomProv = new SqliteReviewedGedcomImportProvider(dbPath, key, () => actor);
            gedcomProv.GrantBranchAuthority(fam, branch, member, canSubmit: true, canReview: false);
            gedcomProv.GrantBranchAuthority(fam, branch, admin, canSubmit: false, canReview: true);

            // Invalid GEDCOM rejected on stage
            Expect<InvalidOperationException>(() => store.StageScopedGedcomImport(fam, branch, member, Encoding.UTF8.GetBytes("0 INVALID"), []),
                "invalid GEDCOM rejected on scoped stage");
            // Missing CreatePerson / Propose scoped grants
            Expect<UnauthorizedAccessException>(() => store.StageScopedGedcomImport(fam, branch, member, validBytes, []),
                "scoped stage requires CreatePerson");
            store.GrantScopedPersonPermission(fam, branch, admin, member, SqliteFamilyStore.ScopedPersonPermission.CreatePerson);
            Expect<UnauthorizedAccessException>(() => store.StageScopedGedcomImport(fam, branch, member, validBytes, []),
                "scoped stage with links requires Propose");
            store.GrantScopedRelationshipPermission(fam, branch, admin, member, SqliteFamilyStore.ScopedRelationshipPermission.Propose);

            // Stage valid social GEDCOM in scoped mode
            var propId = store.StageScopedGedcomImport(fam, branch, member, validBytes, []);
            actor = admin;
            var material = gedcomProv.ReadForReviewAsync(propId).GetAwaiter().GetResult();

            Expect<ArgumentException>(() => store.ApproveScopedGedcomImport(fam, branch, admin, propId, " "),
                "blank binding rejected");
            Expect<UnauthorizedAccessException>(() => store.ApproveScopedGedcomImport(fam, branch, admin, Guid.NewGuid(), material.PayloadBinding),
                "unknown proposal rejected");
            gedcomProv.GrantBranchAuthority(fam, branch, member, canSubmit: true, canReview: true);
            Expect<UnauthorizedAccessException>(() => store.ApproveScopedGedcomImport(fam, branch, member, propId, material.PayloadBinding),
                "self-approval rejected");
            Expect<InvalidDataException>(() => store.ApproveScopedGedcomImport(fam, branch, admin, propId, "wrong-binding"),
                "mismatched binding rejected");

            // Reviewer missing ReviewPerson / Review scoped permissions
            Expect<UnauthorizedAccessException>(() => store.ApproveScopedGedcomImport(fam, branch, admin, propId, material.PayloadBinding),
                "scoped approve requires ReviewPerson");
            store.GrantScopedPersonPermission(fam, branch, admin, admin, SqliteFamilyStore.ScopedPersonPermission.ReviewPerson);
            Expect<UnauthorizedAccessException>(() => store.ApproveScopedGedcomImport(fam, branch, admin, propId, material.PayloadBinding),
                "scoped approve with links requires Review");
            store.GrantScopedRelationshipPermission(fam, branch, admin, admin, SqliteFamilyStore.ScopedRelationshipPermission.Review);

            // Approve succeeds, then replay fails as non-pending; verify scoped person audit allows UndoScopedPerson!
            store.ApproveScopedGedcomImport(fam, branch, admin, propId, material.PayloadBinding);
            Expect<InvalidOperationException>(() => store.ApproveScopedGedcomImport(fam, branch, admin, propId, material.PayloadBinding),
                "replayed scoped approve rejected");
            store.GrantScopedPersonPermission(fam, branch, admin, admin, SqliteFamilyStore.ScopedPersonPermission.UndoPerson);
            store.GrantScopedRelationshipPermission(fam, branch, admin, admin, SqliteFamilyStore.ScopedRelationshipPermission.Undo);
            // Verify UndoScopedPerson succeeds on a scoped GEDCOM-imported person (requires proposed+approved audit rows)
            var soloGedcom = Encoding.UTF8.GetBytes("0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME Fictional Solo /Undo/\n0 TRLR\n");
            var soloProp = store.StageScopedGedcomImport(fam, branch, member, soloGedcom, []);
            var soloMat = gedcomProv.ReadForReviewAsync(soloProp).GetAwaiter().GetResult();
            store.ApproveScopedGedcomImport(fam, branch, admin, soloProp, soloMat.PayloadBinding);
            Guid soloSpId;
            using (var con = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                con.Open();
                using var cmd = con.CreateCommand();
                cmd.CommandText = "SELECT id FROM scoped_person_proposals WHERE family_id=$f AND state='Approved' ORDER BY rowid DESC LIMIT 1;";
                cmd.Parameters.AddWithValue("$f", fam.ToString("D"));
                soloSpId = Guid.Parse((string)cmd.ExecuteScalar()!);
            }
            store.UndoScopedPerson(fam, branch, admin, soloSpId);

            // Verify spouse -> social 2-hop expansion at above=0&below=0&siblings=false&spouses=true&social=true
            var grants = new SqliteGraphGrantStore(dbPath);
            var existingP = store.ProposeScopedPerson(fam, branch, member, "Fictional Merge Target", isLiving: true);
            var existingPersonId = store.ListScopedPendingPeoplePage(fam, branch, admin).Entries.Single(e => e.ProposalId == existingP).Person.Id;
            store.ReviewScopedPerson(fam, branch, admin, existingP, approve: true);
            var spouseP = store.ProposeScopedPerson(fam, branch, member, "Fictional Hop Spouse", isLiving: true);
            var spouseHopId = store.ListScopedPendingPeoplePage(fam, branch, admin).Entries.Single(e => e.ProposalId == spouseP).Person.Id;
            store.ReviewScopedPerson(fam, branch, admin, spouseP, approve: true);
            var socialP = store.ProposeScopedPerson(fam, branch, member, "Fictional Spouse Friend", isLiving: true);
            var socialHopId = store.ListScopedPendingPeoplePage(fam, branch, admin).Entries.Single(e => e.ProposalId == socialP).Person.Id;
            store.ReviewScopedPerson(fam, branch, admin, socialP, approve: true);
            foreach (var p in new[] { existingPersonId, spouseHopId, socialHopId })
            {
                grants.GrantPerson(fam, branch, admin, member, p);
                grants.GrantDisplayName(fam, branch, admin, member, p);
                grants.GrantPerson(fam, branch, admin, admin, p);
                grants.GrantDisplayName(fam, branch, admin, admin, p);
            }
            var relSp = store.ProposeScopedRelationship(fam, branch, member, existingPersonId, spouseHopId, RelationKind.Spouse, AssociationCategory.Genealogical, "Archive");
            store.ReviewScopedRelationship(fam, branch, admin, relSp, approve: true);
            var relSpId = store.ListScopedRelationshipsForUndo(fam, branch, admin).Entries.Single(e => e.ProposalId == relSp).Provenance!.Link.Id;
            store.GrantScopedRelationshipVisibility(fam, branch, admin, member, relSpId);
            var relFr = store.ProposeScopedRelationship(fam, branch, member, spouseHopId, socialHopId, RelationKind.Friend, AssociationCategory.Social, "Letters");
            store.ReviewScopedRelationship(fam, branch, admin, relFr, approve: true);
            var relFrId = store.ListScopedRelationshipsForUndo(fam, branch, admin).Entries.Single(e => e.ProposalId == relFr).Provenance!.Link.Id;
            store.GrantScopedRelationshipVisibility(fam, branch, admin, member, relFrId);
            var twoHopOpts = new TreeOptions(0, 0, Spouses: true, SiblingBranches: false, SocialConnections: true);
            var twoHopSnap = store.LoadAuthorizedTreeSnapshot(member, fam, branch, existingPersonId, twoHopOpts);
            Check(twoHopSnap is not null && twoHopSnap.People.Any(p => p.Id == socialHopId),
                "spouse+social snapshot includes 2-hop social neighbor of spouse at depth 0/0");

            // Revoke admin visibility on existingPersonId before merge-visibility test below
            grants.RevokePerson(fam, branch, admin, admin, existingPersonId);

            var mergeGedcom = Encoding.UTF8.GetBytes("0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME Fictional Merge /Target/\n1 DEAT Y\n0 TRLR\n");
            var mergeProp = store.StageScopedGedcomImport(fam, branch, member, mergeGedcom,
                [new("@I1@", existingPersonId.ToString("D"), GedcomConflictResolutionAction.MergeIntoExisting)]);
            grants.GrantPerson(fam, branch, admin, admin, existingPersonId);
            grants.GrantDisplayName(fam, branch, admin, admin, existingPersonId);
            var mergeMaterial = gedcomProv.ReadForReviewAsync(mergeProp).GetAwaiter().GetResult();
            // Revoke reviewer visibility on merge target -> approve must fail closed!
            grants.RevokePerson(fam, branch, admin, admin, existingPersonId);
            Expect<UnauthorizedAccessException>(() => store.ApproveScopedGedcomImport(fam, branch, admin, mergeProp, mergeMaterial.PayloadBinding),
                "merge without reviewer visibility denied");
            grants.GrantPerson(fam, branch, admin, admin, existingPersonId);
            grants.GrantDisplayName(fam, branch, admin, admin, existingPersonId);
            store.ApproveScopedGedcomImport(fam, branch, admin, mergeProp, mergeMaterial.PayloadBinding);

            // Stale digest rejection: stage then revoke member's visibility on existingPersonId
            var staleProp = store.StageScopedGedcomImport(fam, branch, member, mergeGedcom,
                [new("@I1@", existingPersonId.ToString("D"), GedcomConflictResolutionAction.MergeIntoExisting)]);
            var staleMat = gedcomProv.ReadForReviewAsync(staleProp).GetAwaiter().GetResult();
            grants.RevokePerson(fam, branch, admin, member, existingPersonId);
            Expect<InvalidOperationException>(() => store.ApproveScopedGedcomImport(fam, branch, admin, staleProp, staleMat.PayloadBinding),
                "stale candidates digest rejected");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertLegacyGedcomRelationshipVisibility()
    {
        var directory = Path.Join(Path.GetTempPath(), "familytree-legacy-gedcom-grants-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Join(directory, "family.sqlite");
        var backup = Path.Join(directory, "backup.ftbak");
        var restored = Path.Join(directory, "restored.sqlite");
        var key = RandomNumberGenerator.GetBytes(32);
        var backupKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var store = new SqliteFamilyStore(database, key);
            var family = Guid.NewGuid();
            var branch = Guid.NewGuid();
            var otherBranch = Guid.NewGuid();
            var admin = Guid.NewGuid();
            var recipient = Guid.NewGuid();
            store.CreateFictionalFamily(family, admin);
            var now = DateTimeOffset.UtcNow;
            var invitation = store.IssueInvitation(family, admin, recipient, now.AddDays(1), now);
            store.AcceptInvitation(family, recipient, invitation, now);
            store.ApproveMember(family, admin, recipient);
            var actor = admin;
            using var provider = new SqliteReviewedGedcomImportProvider(database, key, () => actor);
            provider.GrantBranchAuthority(family, branch, recipient, true, false);
            provider.GrantBranchAuthority(family, branch, admin, false, true);
            actor = recipient;
            var source = Encoding.UTF8.GetBytes("""
                0 HEAD
                1 GEDC
                2 VERS 7.0
                0 @I1@ INDI
                1 NAME Fictional /Parent/
                1 FAMS @F1@
                0 @I2@ INDI
                1 NAME Fictional /Child/
                1 FAMC @F1@
                2 PEDI FOSTER
                0 @F1@ FAM
                1 HUSB @I1@
                1 CHIL @I2@
                0 TRLR
                """);
            var proposal = provider.StageAsync(family, branch, source).GetAwaiter().GetResult();
            actor = admin;
            var material = provider.ReadForReviewAsync(proposal).GetAwaiter().GetResult();
            var plan = JsonSerializer.Deserialize<GedcomImportCommitPlan>(material.CanonicalPayload,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            provider.ApproveAsync(proposal, material.PayloadBinding).GetAwaiter().GetResult();
            var parent = plan.PeopleToAdd.Single(p => p.SourcePointer == "@I1@").PersonId;
            var child = plan.PeopleToAdd.Single(p => p.SourcePointer == "@I2@").PersonId;
            var relationship = plan.RelationshipsToAdd.Single().RelationshipId;
            var grants = new SqliteGraphGrantStore(database);
            foreach (var person in new[] { parent, child })
            {
                grants.GrantPerson(family, branch, admin, recipient, person);
                grants.GrantDisplayName(family, branch, admin, recipient, person);
            }
            Check(store.LoadAuthorizedTreeSnapshot(recipient, family, branch, parent, new TreeOptions())!.Relationships.Count == 0,
                "legacy GEDCOM person-only tree hides edges without a visibility table");
            Expect<UnauthorizedAccessException>(() => store.GrantLegacyGedcomRelationshipVisibility(family, branch,
                recipient, recipient, relationship), "legacy GEDCOM visibility grant requires active administrator");
            Expect<UnauthorizedAccessException>(() => store.GrantLegacyGedcomRelationshipVisibility(family, otherBranch,
                admin, recipient, relationship), "legacy GEDCOM visibility grant rejects wrong branch");
            Expect<UnauthorizedAccessException>(() => store.GrantLegacyGedcomRelationshipVisibility(family, branch,
                admin, recipient, Guid.NewGuid()), "legacy GEDCOM visibility grant rejects unknown relationship");
            grants.RevokeDisplayName(family, branch, admin, recipient, child);
            Expect<UnauthorizedAccessException>(() => store.GrantLegacyGedcomRelationshipVisibility(family, branch,
                admin, recipient, relationship), "legacy GEDCOM visibility grant requires both visible endpoints");
            grants.GrantDisplayName(family, branch, admin, recipient, child);
            store.GrantLegacyGedcomRelationshipVisibility(family, branch, admin, recipient, relationship);
            store.GrantLegacyGedcomRelationshipVisibility(family, branch, admin, recipient, relationship);
            Check(store.LoadAuthorizedTreeSnapshot(recipient, family, branch, parent, new TreeOptions())!.Relationships.Count == 1,
                "legacy GEDCOM explicit relationship grant reveals edge");
            var request = store.LoadAuthorizedGedcomExportRequest(recipient, family, branch)!;
            var export = GedcomAuthorizedExporter.ExportAuthorizedAsync(request).GetAwaiter().GetResult();
            Check(export.GedcomText.Contains("PEDI FOSTER", StringComparison.Ordinal),
                "legacy GEDCOM explicit relationship grant reveals pedigree");
            SqliteRecovery.CreateBackup(database, backup, backupKey);
            SqliteRecovery.Restore(backup, restored, backupKey);
            using (var restoredStore = new SqliteFamilyStore(restored, key))
                Check(restoredStore.LoadAuthorizedTreeSnapshot(recipient, family, branch, parent, new TreeOptions())!.Relationships.Count == 1,
                    "legacy GEDCOM relationship visibility survives backup and restore");
            grants.RevokePerson(family, branch, admin, recipient, child);
            Check(store.LoadAuthorizedTreeSnapshot(recipient, family, branch, parent, new TreeOptions())!.Relationships.Count == 0,
                "legacy GEDCOM revoked endpoint hides previously granted edge");
            grants.GrantPerson(family, branch, admin, recipient, child);
            grants.GrantDisplayName(family, branch, admin, recipient, child);
            Check(store.LoadAuthorizedTreeSnapshot(recipient, family, branch, parent, new TreeOptions())!.Relationships.Count == 1,
                "legacy GEDCOM edge reappears only after both endpoint grants return");
            store.RevokeLegacyGedcomRelationshipVisibility(family, branch, admin, recipient, relationship);
            store.RevokeLegacyGedcomRelationshipVisibility(family, branch, admin, recipient, relationship);
            Check(store.LoadAuthorizedTreeSnapshot(recipient, family, branch, parent, new TreeOptions())!.Relationships.Count == 0,
                "legacy GEDCOM relationship revocation is idempotent and hides edge");
            store.GrantLegacyGedcomRelationshipVisibility(family, branch, admin, recipient, relationship);
            store.RevokeMember(family, admin, recipient);
            Check(store.LoadAuthorizedTreeSnapshot(recipient, family, branch, parent, new TreeOptions()) is null,
                "legacy GEDCOM membership revocation hides graph");
            invitation = store.IssueInvitation(family, admin, recipient, now.AddDays(1), now);
            store.AcceptInvitation(family, recipient, invitation, now);
            store.ApproveMember(family, admin, recipient);
            foreach (var person in new[] { parent, child })
            {
                grants.GrantPerson(family, branch, admin, recipient, person);
                grants.GrantDisplayName(family, branch, admin, recipient, person);
            }
            Check(store.LoadAuthorizedTreeSnapshot(recipient, family, branch, parent, new TreeOptions())!.Relationships.Count == 0,
                "legacy GEDCOM membership revocation clears relationship grant permanently");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(backupKey);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task AssertDefaultOffGedcomAndVisibilityRoutesAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>());
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

        await using var app = ApiApplication.Build(builder);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses
            .Single(a => a.StartsWith("http://127.0.0.1:", StringComparison.Ordinal));
        using (var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false
        }) { BaseAddress = new Uri(address) })
        {
            using (var cap = await client.GetAsync("/api/v1/capabilities"))
            {
                var json = await cap.Content.ReadFromJsonAsync<JsonElement>();
                Check(cap.StatusCode == HttpStatusCode.OK &&
                    !json.GetProperty("privateApi").GetBoolean() &&
                    json.GetProperty("gedcomCapabilities").GetArrayLength() == 0,
                    "default-off capabilities advertise empty gedcomCapabilities");
            }

            var f = Guid.NewGuid();
            var b = Guid.NewGuid();
            var id = Guid.NewGuid();
            var routes = new (HttpMethod Method, string Path)[]
            {
                (HttpMethod.Post, $"/api/v1/families/{f:D}/branches/{b:D}/people/{id:D}/visibility"),
                (HttpMethod.Delete, $"/api/v1/families/{f:D}/branches/{b:D}/people/{id:D}/visibility/{id:D}"),
                (HttpMethod.Post, $"/api/v1/families/{f:D}/branches/{b:D}/gedcom/authority"),
                (HttpMethod.Delete, $"/api/v1/families/{f:D}/branches/{b:D}/gedcom/authority/{id:D}"),
                (HttpMethod.Post, $"/api/v1/families/{f:D}/branches/{b:D}/gedcom/relationships/{id:D}/visibility"),
                (HttpMethod.Delete, $"/api/v1/families/{f:D}/branches/{b:D}/gedcom/relationships/{id:D}/visibility/{id:D}"),
                (HttpMethod.Post, $"/api/v1/families/{f:D}/branches/{b:D}/gedcom/import/preview"),
                (HttpMethod.Post, $"/api/v1/families/{f:D}/branches/{b:D}/gedcom/import/proposals"),
                (HttpMethod.Get, $"/api/v1/families/{f:D}/branches/{b:D}/gedcom/import/proposals/{id:D}"),
                (HttpMethod.Post, $"/api/v1/families/{f:D}/branches/{b:D}/gedcom/import/proposals/{id:D}/review"),
                (HttpMethod.Get, $"/api/v1/families/{f:D}/branches/{b:D}/gedcom/export")
            };
            foreach (var (method, path) in routes)
            {
                using var req = new HttpRequestMessage(method, path);
                req.Headers.TryAddWithoutValidation("Cookie", "__Host-FamilyTreeSession=forged");
                if (method == HttpMethod.Post)
                    req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var resp = await client.SendAsync(req);
                Check(resp.StatusCode == HttpStatusCode.NotImplemented &&
                    (await resp.Content.ReadAsStringAsync()).Length == 0 &&
                    resp.Headers.CacheControl?.NoStore == true,
                    $"default-off returns empty 501 for {method} {path}");
            }
        }
        await app.StopAsync();
    }

    private static async Task AssertEndToEndTreeParamsGedcomAndTelemetryAsync()
    {
        var directory = Path.Join(Path.GetTempPath(), "familytree-gedcom-api-" + Guid.NewGuid().ToString("N"));
        PrivateApiComposition.EnsurePrivateDirectory(directory);
        var encryptionKey = RandomNumberGenerator.GetBytes(32);
        var identityKey = RandomNumberGenerator.GetBytes(32);
        var certPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var certPath = Path.Join(directory, "data-protection.pfx");
        var provider = new InteractiveOidc.Provider("google", "GoogleOidc",
            Authority, "synthetic-client", "synthetic-secret", "/auth/callback/google");

        var recordedInstruments = new HashSet<string>(StringComparer.Ordinal);
        var recordedTagValues = new List<string>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == FamilyTelemetry.SourceName)
                listener.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            lock (recordedInstruments)
            {
                recordedInstruments.Add(instrument.Name);
                foreach (var tag in tags)
                    recordedTagValues.Add($"{tag.Key}={tag.Value}");
            }
        });
        meterListener.Start();

        try
        {
            CreateSyntheticCertificate(certPath, certPassword);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development
            });
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FAMILYTREE_PRIVATE_API_ENABLED"] = "true",
                ["FAMILYTREE_PRIVATE_API_DATA_DIRECTORY"] = directory,
                ["FAMILYTREE_PRIVATE_API_ENCRYPTION_KEY"] = Convert.ToBase64String(encryptionKey),
                ["FAMILYTREE_PRIVATE_API_IDENTITY_KEY"] = Convert.ToBase64String(identityKey),
                ["FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE"] = certPath,
                ["FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE_PASSWORD"] = certPassword,
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER"] = "google",
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER"] = Authority,
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT"] = OwnerSubject,
                ["FAMILYTREE_OIDC_GOOGLE_CLIENT_ID"] = "synthetic-client",
                ["FAMILYTREE_OIDC_GOOGLE_CLIENT_SECRET"] = "synthetic-secret"
            });
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, 0);
                options.Listen(IPAddress.Loopback, 0,
                    listen => listen.UseHttps(certPath, certPassword));
            });

            SqliteReviewedGedcomImportProvider? registeredGedcom = null;
            VerifiedGedcomActorContext? registeredActorContext = null;
            await using (var app = ApiApplication.Build(builder))
            {
                await app.StartAsync();
                registeredGedcom = app.Services.GetRequiredService<SqliteReviewedGedcomImportProvider>();
                registeredActorContext = app.Services.GetRequiredService<VerifiedGedcomActorContext>();
                var addresses = app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses;
                var httpsUri = new Uri(addresses.Single(a => a.StartsWith("https://127.0.0.1:", StringComparison.Ordinal)));
                var origin = httpsUri.GetLeftPart(UriPartial.Authority);
                using (var client = new HttpClient(new HttpClientHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    ServerCertificateCustomValidationCallback =
                        HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                }) { BaseAddress = httpsUri })
                {
                    // Verify capabilities over HTTPS advertise gedcomCapabilities
                    using (var cap = await client.GetAsync("/api/v1/capabilities"))
                    {
                        var json = await cap.Content.ReadFromJsonAsync<JsonElement>();
                        var caps = json.GetProperty("gedcomCapabilities")
                            .EnumerateArray().Select(x => x.GetString()).ToHashSet();
                        Check(cap.StatusCode == HttpStatusCode.OK &&
                            caps.SetEquals([
                                "authority-grant", "authority-revoke",
                                "import-preview", "import-stage", "import-review",
                                "import-approve", "import-reject", "export"
                            ]), "HTTPS loopback advertises complete GEDCOM capabilities");
                    }

                    var ownerCookie = await CreateCookieAsync(app, provider, OwnerSubject);
                    var authorCookie = await CreateCookieAsync(app, provider, AuthorSubject);
                    var reviewerCookie = await CreateCookieAsync(app, provider, ReviewerSubject);
                    var outsiderCookie = await CreateCookieAsync(app, provider, OutsiderSubject);

                    var ownerCsrf = await GetCsrfAsync(client, ownerCookie);
                    var authorCsrf = await GetCsrfAsync(client, authorCookie);
                    var reviewerCsrf = await GetCsrfAsync(client, reviewerCookie);
                    var outsiderCsrf = await GetCsrfAsync(client, outsiderCookie);

                    var ownerId = await RegisterPrincipalAsync(client, origin, ownerCsrf, ownerCookie);
                    var authorId = await RegisterPrincipalAsync(client, origin, authorCsrf, authorCookie);
                    var reviewerId = await RegisterPrincipalAsync(client, origin, reviewerCsrf, reviewerCookie);
                    _ = await RegisterPrincipalAsync(client, origin, outsiderCsrf, outsiderCookie);

                    // Bootstrap Family A (scoped mode: multi-gen tree params + scoped GEDCOM export)
                    Guid scopedFamilyId;
                    using (var boot = await SendWriteAsync(client, origin, HttpMethod.Post, "/api/v1/admin/bootstrap", ownerCsrf, ownerCookie))
                    {
                        Check(boot.StatusCode == HttpStatusCode.OK, "bootstrap owner family");
                        scopedFamilyId = (await boot.Content.ReadFromJsonAsync<JsonElement>())
                            .GetProperty("familyId").GetGuid();
                    }
                    await JoinViaHttpAsync(client, origin, scopedFamilyId, ownerCsrf, ownerCookie, authorId, authorCsrf, authorCookie);
                    await JoinViaHttpAsync(client, origin, scopedFamilyId, ownerCsrf, ownerCookie, reviewerId, reviewerCsrf, reviewerCookie);

                    var branchId = Guid.Parse("00000000-0000-0000-0000-000000000303");
                    var branchPath = $"/api/v1/families/{scopedFamilyId:D}/branches/{branchId:D}";

                    // Grant scoped permissions
                    foreach (var (rec, perm) in new[] { (authorId, "CreatePerson"), (reviewerId, "ReviewPerson") })
                        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/permissions/people",
                            ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = rec, permission = perm }))
                            == HttpStatusCode.NoContent, $"grant {perm}");
                    foreach (var (rec, perm) in new[] { (authorId, "Propose"), (reviewerId, "Review"), (ownerId, "Undo") })
                        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/permissions/relationships",
                            ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = rec, permission = perm }))
                            == HttpStatusCode.NoContent, $"grant {perm}");

                    // Create grandparent -> parent -> child + spouse + friend + hidden
                    var gpId = await CreateScopedPersonAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Grandparent Elm");
                    var pId = await CreateScopedPersonAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Parent Oak");
                    var cId = await CreateScopedPersonAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Child Pine");
                    var spouseId = await CreateScopedPersonAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Spouse Birch");
                    var friendId = await CreateScopedPersonAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Friend Hazel");
                    var hiddenId = await CreateScopedPersonAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Hidden Secret");

                    // Test person visibility grant/revoke edge cases
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{branchPath}/people/{pId:D}/visibility",
                        ownerCsrf, ownerCookie, new StringContent("{bad", Encoding.UTF8, "application/json")),
                        "malformed visibility body denied");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{branchPath}/people/{pId:D}/visibility",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = Guid.Empty, displayName = true })),
                        "empty recipient visibility denied");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{branchPath}/people/{pId:D}/visibility",
                        authorCsrf, authorCookie, JsonContent.Create(new { recipientPrincipalId = authorId, displayName = true })),
                        "non-admin visibility grant denied");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Delete, $"{branchPath}/people/{pId:D}/visibility/{authorId:D}",
                        authorCsrf, authorCookie), "non-admin visibility revoke denied");

                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/people/{pId:D}/visibility",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId, displayName = false }))
                        == HttpStatusCode.NoContent, "grant person visibility without displayName");
                    await AssertEmptyNotFoundAsync(await SendGetAsync(client, $"{branchPath}/tree/{pId:D}", authorCookie),
                        "tree denied without displayName grant");
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Delete, $"{branchPath}/people/{pId:D}/visibility/{authorId:D}",
                        ownerCsrf, ownerCookie) == HttpStatusCode.NoContent, "revoke person visibility");

                    foreach (var rec in new[] { ownerId, authorId, reviewerId })
                        foreach (var pid in new[] { gpId, pId, cId, spouseId, friendId })
                            Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/people/{pid:D}/visibility",
                                ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = rec, displayName = true }))
                                == HttpStatusCode.NoContent, "grant person+displayName visibility");

                    // Export fails closed (404) when viewer has no visible people on a branch
                    await AssertEmptyNotFoundAsync(await SendGetAsync(client,
                        $"/api/v1/families/{scopedFamilyId:D}/branches/{Guid.NewGuid():D}/gedcom/export", authorCookie),
                        "export with zero visible people returns empty 404");

                    // Export works on scoped family even with 0 relationships
                    using (var noRelExport = await SendGetAsync(client, $"{branchPath}/gedcom/export", authorCookie))
                        Check(noRelExport.StatusCode == HttpStatusCode.OK,
                            "scoped family GEDCOM export succeeds with 0 relationships");

                    // Add parent/spouse/social links & grant visibility
                    var r1 = await CreateScopedRelationshipAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, gpId, pId, "Parent", "Genealogical", "Archive 1", null);
                    var r2 = await CreateScopedRelationshipAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, pId, cId, "Parent", "Genealogical", "Archive 2", null);
                    var rSpouse = await CreateScopedRelationshipAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, pId, spouseId, "Spouse", "Genealogical", "Archive 3", null);
                    var rFriend = await CreateScopedRelationshipAsync(client, origin, branchPath, authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, pId, friendId, "Friend", "Social", "Archive 4", "Close friend");
                    foreach (var rid in new[] { r1, r2, rSpouse, rFriend })
                        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/relationships/{rid:D}/visibility",
                            ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId }))
                            == HttpStatusCode.NoContent, "grant rel visibility");

                    // Test tree projection query params on live endpoint
                    await AssertEmptyNotFoundAsync(await SendGetAsync(client, $"{branchPath}/tree/{pId:D}?above=9", authorCookie),
                        "out-of-bounds above=9 denied");
                    using (var t0 = await SendGetAsync(client, $"{branchPath}/tree/{pId:D}?above=0&below=0&spouses=false&siblings=false&social=false", authorCookie))
                    {
                        var tree = (await t0.Content.ReadFromJsonAsync<AuthorizedTreeProjection>())!;
                        Check(t0.StatusCode == HttpStatusCode.OK && tree.Nodes.Count == 1 && tree.Edges.Count == 0,
                            "depth 0/0 with toggles false returns center only");
                    }
                    using (var tNoSocial = await SendGetAsync(client, $"{branchPath}/tree/{pId:D}?above=1&below=1&spouses=true&siblings=true&social=false", authorCookie))
                    {
                        var tree = (await tNoSocial.Content.ReadFromJsonAsync<AuthorizedTreeProjection>())!;
                        var ids = tree.Nodes.Select(n => n.PersonId).ToHashSet();
                        Check(tNoSocial.StatusCode == HttpStatusCode.OK &&
                            ids.SetEquals([gpId, pId, cId, spouseId]) && !ids.Contains(friendId),
                            "social=false omits friend node and edge");
                    }
                    using (var tSocial = await SendGetAsync(client, $"{branchPath}/tree/{pId:D}?above=1&below=1&spouses=true&siblings=true&social=true", authorCookie))
                    {
                        var tree = (await tSocial.Content.ReadFromJsonAsync<AuthorizedTreeProjection>())!;
                        var ids = tree.Nodes.Select(n => n.PersonId).ToHashSet();
                        Check(tSocial.StatusCode == HttpStatusCode.OK &&
                            ids.SetEquals([gpId, pId, cId, spouseId, friendId]) && !ids.Contains(hiddenId),
                            "social=true includes friend while never leaking hidden person");
                    }

                    // Scoped GEDCOM export includes visible people + scoped links + sidecar, never hidden person
                    using (var scopedExport = await SendGetAsync(client, $"{branchPath}/gedcom/export", authorCookie))
                    {
                        var json = await scopedExport.Content.ReadFromJsonAsync<JsonElement>();
                        var gedcomText = json.GetProperty("gedcomText").GetString()!;
                        var sidecarJson = json.GetProperty("sidecarJson").GetString()!;
                        Check(scopedExport.StatusCode == HttpStatusCode.OK &&
                            gedcomText.Contains("Fictional Parent Oak", StringComparison.Ordinal) &&
                            gedcomText.Contains("Fictional Friend Hazel", StringComparison.Ordinal) &&
                            !gedcomText.Contains("Fictional Hidden Secret", StringComparison.Ordinal) &&
                            GedcomAuthorizedExporter.ParseSidecar(sidecarJson).SocialLinks.Count == 1,
                            "scoped GEDCOM export produces valid GEDCOM 7 + sidecar with zero hidden data");
                    }

                    // Scoped-mode family GEDCOM staging, independent approval, default-hidden enforcement, and ADOPTED pedigree round-trip!
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/permissions/people",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = ownerId, permission = "ReviewPerson" }))
                        == HttpStatusCode.NoContent, "grant owner ReviewPerson for scoped GEDCOM review");
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/permissions/relationships",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = ownerId, permission = "Review" }))
                        == HttpStatusCode.NoContent, "grant owner Review for scoped GEDCOM review");
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/gedcom/authority",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId, canSubmit = true, canReview = false }))
                        == HttpStatusCode.NoContent, "grant GEDCOM submit authority on scoped family");
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/gedcom/authority",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = ownerId, canSubmit = false, canReview = true }))
                        == HttpStatusCode.NoContent, "grant GEDCOM review authority on scoped family");

                    const string scopedAdoptedGedcom = """
                        0 HEAD
                        1 GEDC
                        2 VERS 7.0
                        0 @I1@ INDI
                        1 NAME Fictional Scoped /Parent/
                        1 FAMS @F1@
                        0 @I2@ INDI
                        1 NAME Fictional Scoped /Adoptee/
                        1 FAMC @F1@
                        2 PEDI ADOPTED
                        0 @F1@ FAM
                        1 HUSB @I1@
                        1 CHIL @I2@
                        0 TRLR
                        """;
                    Guid scopedGedcomProposalId;
                    using (var scopedStage = await SendWriteAsync(client, origin, HttpMethod.Post, $"{branchPath}/gedcom/import/proposals",
                        authorCsrf, authorCookie, JsonContent.Create(new { gedcomText = scopedAdoptedGedcom })))
                    {
                        Check(scopedStage.StatusCode == HttpStatusCode.OK, "stage GEDCOM import directly in API-created scoped family");
                        scopedGedcomProposalId = (await scopedStage.Content.ReadFromJsonAsync<JsonElement>())
                            .GetProperty("proposalId").GetGuid();
                    }
                    string scopedBinding;
                    Guid scopedParentId, scopedAdopteeId, scopedAdoptedRelId;
                    using (var scopedRead = await SendGetAsync(client, $"{branchPath}/gedcom/import/proposals/{scopedGedcomProposalId:D}", ownerCookie))
                    {
                        var json = await scopedRead.Content.ReadFromJsonAsync<JsonElement>();
                        scopedBinding = json.GetProperty("payloadBinding").GetString()!;
                        var planEl = JsonDocument.Parse(json.GetProperty("canonicalPayload").GetString()!).RootElement;
                        var added = planEl.GetProperty("peopleToAdd").EnumerateArray().ToArray();
                        scopedParentId = added.Single(x => x.GetProperty("sourcePointer").GetString() == "@I1@").GetProperty("personId").GetGuid();
                        scopedAdopteeId = added.Single(x => x.GetProperty("sourcePointer").GetString() == "@I2@").GetProperty("personId").GetGuid();
                        scopedAdoptedRelId = planEl.GetProperty("relationshipsToAdd")[0].GetProperty("relationshipId").GetGuid();
                    }
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/gedcom/import/proposals/{scopedGedcomProposalId:D}/review",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { approve = true, payloadBinding = scopedBinding }))
                        == HttpStatusCode.NoContent, "independent admin approves scoped GEDCOM import");

                    // Imported people and relationships stay default-hidden until explicit visibility grants
                    await AssertEmptyNotFoundAsync(await SendGetAsync(client, $"{branchPath}/tree/{scopedParentId:D}", authorCookie),
                        "scoped GEDCOM imported person stays hidden before explicit visibility grant");
                    foreach (var rec in new[] { ownerId, authorId })
                        foreach (var pid in new[] { scopedParentId, scopedAdopteeId })
                            Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/people/{pid:D}/visibility",
                                ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = rec, displayName = true }))
                                == HttpStatusCode.NoContent, "grant visibility to scoped GEDCOM imported people");
                    // Without relationship visibility grant, tree shows 1 node and 0 edges
                    using (var beforeRelGrantTree = await SendGetAsync(client, $"{branchPath}/tree/{scopedParentId:D}?above=4&below=4", authorCookie))
                    {
                        var tree = (await beforeRelGrantTree.Content.ReadFromJsonAsync<AuthorizedTreeProjection>())!;
                        Check(beforeRelGrantTree.StatusCode == HttpStatusCode.OK && tree.Nodes.Count == 1 && tree.Edges.Count == 0,
                            "scoped GEDCOM relationship stays hidden until explicit relationship visibility grant");
                    }
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/relationships/{scopedAdoptedRelId:D}/visibility",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId }))
                        == HttpStatusCode.NoContent, "grant visibility to scoped GEDCOM imported relationship");
                    using (var afterRelGrantTree = await SendGetAsync(client, $"{branchPath}/tree/{scopedParentId:D}?above=4&below=4", authorCookie))
                    {
                        var tree = (await afterRelGrantTree.Content.ReadFromJsonAsync<AuthorizedTreeProjection>())!;
                        Check(afterRelGrantTree.StatusCode == HttpStatusCode.OK && tree.Nodes.Count == 2 && tree.Edges.Count == 1,
                            "scoped GEDCOM imported relationship appears in tree once explicitly granted");
                    }
                    using (var scopedPedigreeExport = await SendGetAsync(client, $"{branchPath}/gedcom/export", authorCookie))
                    {
                        var json = await scopedPedigreeExport.Content.ReadFromJsonAsync<JsonElement>();
                        var text = json.GetProperty("gedcomText").GetString()!;
                        Check(scopedPedigreeExport.StatusCode == HttpStatusCode.OK &&
                            text.Contains("2 PEDI ADOPTED", StringComparison.Ordinal),
                            "scoped GEDCOM export preserves non-birth ADOPTED pedigree");
                    }

                    // Clean Family B for GEDCOM preview -> stage -> review -> approve & reject -> export + branch isolation & FOSTER pedigree
                    var gedcomFamilyId = Guid.NewGuid();
                    var gedcomBranchId = Guid.Parse("00000000-0000-0000-0000-000000000404");
                    var gedcomBranchPath = $"/api/v1/families/{gedcomFamilyId:D}/branches/{gedcomBranchId:D}";
                    var store = app.Services.GetRequiredService<SqliteFamilyStore>();
                    store.CreateFictionalFamily(gedcomFamilyId, ownerId);
                    await JoinViaHttpAsync(client, origin, gedcomFamilyId, ownerCsrf, ownerCookie, authorId, authorCsrf, authorCookie);
                    var existingVisible = new Person(Guid.NewGuid(), "Fictional Cedar Existing");
                    var ep = store.ProposePerson(gedcomFamilyId, authorId, existingVisible);
                    store.ReviewPerson(gedcomFamilyId, ownerId, ep, approve: true);
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/people/{existingVisible.Id:D}/visibility",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId, displayName = true }))
                        == HttpStatusCode.NoContent, "grant existing visible person");
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/people/{existingVisible.Id:D}/visibility",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = ownerId, displayName = true }))
                        == HttpStatusCode.NoContent, "grant existing visible person to owner");

                    // GEDCOM authority grant/revoke error & success paths
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/authority",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = Guid.Empty, canSubmit = true, canReview = false })),
                        "empty recipient authority rejected");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/authority",
                        authorCsrf, authorCookie, JsonContent.Create(new { recipientPrincipalId = authorId, canSubmit = true, canReview = false })),
                        "non-admin authority grant denied");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Delete, $"{gedcomBranchPath}/gedcom/authority/{authorId:D}",
                        authorCsrf, authorCookie), "non-admin authority revoke denied");
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/authority",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId, canSubmit = true, canReview = false }))
                        == HttpStatusCode.NoContent, "grant GEDCOM submit authority");
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Delete, $"{gedcomBranchPath}/gedcom/authority/{authorId:D}",
                        ownerCsrf, ownerCookie) == HttpStatusCode.NoContent, "revoke GEDCOM authority");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals",
                        authorCsrf, authorCookie, JsonContent.Create(new { gedcomText = "0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME Fictional /One/\n0 TRLR\n" })),
                        "stage denied without authority");
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/authority",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId, canSubmit = true, canReview = false }))
                        == HttpStatusCode.NoContent, "re-grant submit");
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/authority",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = ownerId, canSubmit = false, canReview = true }))
                        == HttpStatusCode.NoContent, "grant review");

                    // Preview paths
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/preview",
                        outsiderCsrf, outsiderCookie, JsonContent.Create(new { gedcomText = "0 HEAD" })),
                        "outsider GEDCOM preview denied");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/preview",
                        authorCsrf, authorCookie, new StringContent("{}", Encoding.UTF8, "application/json")),
                        "missing gedcomText rejected");
                    using (var invalidPreview = await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/preview",
                        authorCsrf, authorCookie, JsonContent.Create(new { gedcomText = "0 BAD_GEDCOM" })))
                        Check(invalidPreview.StatusCode == HttpStatusCode.UnprocessableEntity, "invalid GEDCOM returns 422");
                    using (var emptyPreview = await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/preview",
                        authorCsrf, authorCookie, JsonContent.Create(new { gedcomText = "" })))
                        Check(emptyPreview.StatusCode == HttpStatusCode.UnprocessableEntity, "empty GEDCOM returns 422 bounds exceeded");

                    const string gedcomDoc = """
                        0 HEAD
                        1 GEDC
                        2 VERS 7.0
                        0 @I1@ INDI
                        1 NAME Fictional Cedar /Existing/
                        1 FAMS @F1@
                        0 @I2@ INDI
                        1 NAME Fictional Cedar /Partner/
                        1 FAMS @F1@
                        0 @I3@ INDI
                        1 NAME Fictional Cedar /FosterChild/
                        1 FAMC @F1@
                        2 PEDI FOSTER
                        0 @F1@ FAM
                        1 HUSB @I1@
                        1 WIFE @I2@
                        1 CHIL @I3@
                        0 TRLR
                        """;
                    using (var validPreview = await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/preview",
                        authorCsrf, authorCookie, JsonContent.Create(new { gedcomText = gedcomDoc })))
                    {
                        var json = await validPreview.Content.ReadFromJsonAsync<JsonElement>();
                        Check(validPreview.StatusCode == HttpStatusCode.OK &&
                            json.GetProperty("valid").GetBoolean() &&
                            json.GetProperty("matches").GetArrayLength() == 1,
                            "valid GEDCOM preview reconciles against visible candidate");
                    }

                    // Stage validation errors
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals",
                        authorCsrf, authorCookie, JsonContent.Create(new { gedcomText = "" })),
                        "empty stage rejected");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals",
                        authorCsrf, authorCookie, JsonContent.Create(new
                        {
                            gedcomText = gedcomDoc,
                            resolutions = new[] { new { incomingPointer = "@I1@", targetCandidateId = (string?)null, action = "BadAction" } }
                        })), "invalid resolution action rejected");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals",
                        authorCsrf, authorCookie, JsonContent.Create(new { gedcomText = gedcomDoc })),
                        "unresolved reconciliation conflict rejected");

                    var validStagePayload = new
                    {
                        gedcomText = gedcomDoc,
                        resolutions = new[]
                        {
                            new { incomingPointer = "@I1@", targetCandidateId = existingVisible.Id.ToString("D"), action = "MergeIntoExisting" }
                        }
                    };
                    Guid rejectProposalId;
                    using (var stage1 = await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals",
                        authorCsrf, authorCookie, JsonContent.Create(validStagePayload)))
                    {
                        Check(stage1.StatusCode == HttpStatusCode.OK, "stage proposal 1");
                        rejectProposalId = (await stage1.Content.ReadFromJsonAsync<JsonElement>())
                            .GetProperty("proposalId").GetGuid();
                    }

                    var wrongBranchPath = $"/api/v1/families/{gedcomFamilyId:D}/branches/{Guid.NewGuid():D}";
                    await AssertEmptyNotFoundAsync(await SendGetAsync(client, $"{wrongBranchPath}/gedcom/import/proposals/{rejectProposalId:D}", ownerCookie),
                        "proposal read on mismatched branch denied");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{wrongBranchPath}/gedcom/import/proposals/{rejectProposalId:D}/review",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { approve = false, payloadBinding = "any" })),
                        "proposal review on mismatched branch denied");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals/{rejectProposalId:D}/review",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { approve = (bool?)null, payloadBinding = "" })),
                        "incomplete review payload denied");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals/{rejectProposalId:D}/review",
                        authorCsrf, authorCookie, JsonContent.Create(new { approve = true, payloadBinding = "any" })),
                        "submitter self-approval denied");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals/{rejectProposalId:D}/review",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { approve = false, payloadBinding = "wrong-binding" })),
                        "wrong payloadBinding denied");

                    string binding1;
                    using (var read1 = await SendGetAsync(client, $"{gedcomBranchPath}/gedcom/import/proposals/{rejectProposalId:D}", ownerCookie))
                    {
                        Check(read1.StatusCode == HttpStatusCode.OK, "read proposal 1 for review");
                        binding1 = (await read1.Content.ReadFromJsonAsync<JsonElement>())
                            .GetProperty("payloadBinding").GetString()!;
                    }
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals/{rejectProposalId:D}/review",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { approve = false, payloadBinding = binding1 }))
                        == HttpStatusCode.NoContent, "independent moderator rejects proposal 1");

                    Guid approveProposalId;
                    using (var stage2 = await SendWriteAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals",
                        authorCsrf, authorCookie, JsonContent.Create(validStagePayload)))
                    {
                        Check(stage2.StatusCode == HttpStatusCode.OK, "stage proposal 2");
                        approveProposalId = (await stage2.Content.ReadFromJsonAsync<JsonElement>())
                            .GetProperty("proposalId").GetGuid();
                    }
                    string binding2;
                    Guid[] importedIds, importedRelationshipIds;
                    Guid[] fosterRelationshipIds;
                    using (var read2 = await SendGetAsync(client, $"{gedcomBranchPath}/gedcom/import/proposals/{approveProposalId:D}", ownerCookie))
                    {
                        var json = await read2.Content.ReadFromJsonAsync<JsonElement>();
                        binding2 = json.GetProperty("payloadBinding").GetString()!;
                        var planDoc = JsonDocument.Parse(json.GetProperty("canonicalPayload").GetString()!).RootElement;
                        importedIds = planDoc.GetProperty("peopleToAdd").EnumerateArray()
                            .Select(x => x.GetProperty("personId").GetGuid()).ToArray();
                        var plannedRelationships = planDoc.GetProperty("relationshipsToAdd").EnumerateArray().ToArray();
                        importedRelationshipIds = plannedRelationships.Select(x => x.GetProperty("relationshipId").GetGuid()).ToArray();
                        fosterRelationshipIds = plannedRelationships.Where(x => x.GetProperty("label").GetString() == "Foster")
                            .Select(x => x.GetProperty("relationshipId").GetGuid()).ToArray();
                    }
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals/{approveProposalId:D}/review",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { approve = true, payloadBinding = binding2 }))
                        == HttpStatusCode.NoContent, "independent moderator approves proposal 2");

                    foreach (var pid in importedIds)
                        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/people/{pid:D}/visibility",
                            ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId, displayName = true }))
                            == HttpStatusCode.NoContent, "grant visibility to imported people on branch 1");

                    using (var hiddenTree = await SendGetAsync(client,
                        $"{gedcomBranchPath}/tree/{existingVisible.Id:D}?above=4&below=4&spouses=true&siblings=true&social=false",
                        authorCookie))
                    {
                        var tree = (await hiddenTree.Content.ReadFromJsonAsync<AuthorizedTreeProjection>())!;
                        Check(hiddenTree.StatusCode == HttpStatusCode.OK && tree.Nodes.Count == 1 && tree.Edges.Count == 0,
                            "legacy GEDCOM person visibility alone reveals no edges");
                    }
                    using (var hiddenExport = await SendGetAsync(client, $"{gedcomBranchPath}/gedcom/export", authorCookie))
                    {
                        var text = (await hiddenExport.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("gedcomText").GetString()!;
                        Check(hiddenExport.StatusCode == HttpStatusCode.OK &&
                            text.Contains("Fictional Cedar Existing", StringComparison.Ordinal) &&
                            text.Contains("Fictional Cedar Partner", StringComparison.Ordinal) &&
                            text.Contains("Fictional Cedar FosterChild", StringComparison.Ordinal) &&
                            !text.Contains(" FAM", StringComparison.Ordinal) && !text.Contains("PEDI", StringComparison.Ordinal),
                            "legacy GEDCOM person visibility alone reveals no families or pedigrees");
                    }
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post,
                        $"{gedcomBranchPath}/gedcom/relationships/{fosterRelationshipIds[0]:D}/visibility",
                        authorCsrf, authorCookie, JsonContent.Create(new { recipientPrincipalId = authorId })),
                        "non-admin legacy GEDCOM relationship grant denied");
                    foreach (var relationshipId in importedRelationshipIds)
                        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post,
                            $"{gedcomBranchPath}/gedcom/relationships/{relationshipId:D}/visibility",
                            ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId }))
                            == HttpStatusCode.NoContent, "explicit legacy GEDCOM relationship visibility granted");

                    using (var gedcomTree = await SendGetAsync(client,
                        $"{gedcomBranchPath}/tree/{existingVisible.Id:D}?above=4&below=4&spouses=true&siblings=true&social=false",
                        authorCookie))
                    {
                        var tree = (await gedcomTree.Content.ReadFromJsonAsync<AuthorizedTreeProjection>())!;
                        Check(gedcomTree.StatusCode == HttpStatusCode.OK &&
                            tree.Nodes.Count == 3 && tree.Edges.Count == 3,
                            "approved GEDCOM relationships appear in authorized tree on imported branch");
                    }

                    using (var gedcomExport = await SendGetAsync(client, $"{gedcomBranchPath}/gedcom/export", authorCookie))
                    {
                        var json = await gedcomExport.Content.ReadFromJsonAsync<JsonElement>();
                        var text = json.GetProperty("gedcomText").GetString()!;
                        Check(gedcomExport.StatusCode == HttpStatusCode.OK &&
                            text.Contains("Fictional Cedar Existing", StringComparison.Ordinal) &&
                            text.Contains("Fictional Cedar Partner", StringComparison.Ordinal) &&
                            text.Contains("Fictional Cedar FosterChild", StringComparison.Ordinal) &&
                            text.Contains("2 PEDI FOSTER", StringComparison.Ordinal),
                            "GEDCOM-imported family exports authorized people, links, and non-birth FOSTER pedigree");
                    }

                    foreach (var relationshipId in fosterRelationshipIds)
                        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Delete,
                            $"{gedcomBranchPath}/gedcom/relationships/{relationshipId:D}/visibility/{authorId:D}",
                            ownerCsrf, ownerCookie) == HttpStatusCode.NoContent,
                            "explicit legacy GEDCOM relationship visibility revoked");
                    using (var revokedExport = await SendGetAsync(client, $"{gedcomBranchPath}/gedcom/export", authorCookie))
                    {
                        var text = (await revokedExport.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("gedcomText").GetString()!;
                        Check(revokedExport.StatusCode == HttpStatusCode.OK &&
                            !text.Contains("PEDI FOSTER", StringComparison.Ordinal),
                            "legacy GEDCOM revoked relationship no longer exposes pedigree");
                    }

                    // Cross-branch isolation regression: granting the same people on Branch B2 must NOT leak Branch B1 GEDCOM links!
                    var otherBranchPath = $"/api/v1/families/{gedcomFamilyId:D}/branches/{Guid.NewGuid():D}";
                    foreach (var pid in importedIds.Prepend(existingVisible.Id))
                        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{otherBranchPath}/people/{pid:D}/visibility",
                            ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId, displayName = true }))
                            == HttpStatusCode.NoContent, "grant same people on separate branch B2");
                    using (var otherBranchTree = await SendGetAsync(client, $"{otherBranchPath}/tree/{existingVisible.Id:D}?above=4&below=4", authorCookie))
                    {
                        var tree = (await otherBranchTree.Content.ReadFromJsonAsync<AuthorizedTreeProjection>())!;
                        Check(otherBranchTree.StatusCode == HttpStatusCode.OK && tree.Nodes.Count == 1 && tree.Edges.Count == 0,
                            "GEDCOM links imported into branch B1 never leak into branch B2 tree");
                    }
                    using (var otherBranchExport = await SendGetAsync(client, $"{otherBranchPath}/gedcom/export", authorCookie))
                    {
                        var json = await otherBranchExport.Content.ReadFromJsonAsync<JsonElement>();
                        var text = json.GetProperty("gedcomText").GetString()!;
                        Check(otherBranchExport.StatusCode == HttpStatusCode.OK && !text.Contains(" FAM", StringComparison.Ordinal),
                            "GEDCOM links imported into branch B1 never leak into branch B2 export");
                    }
                    await AssertEmptyNotFoundAsync(await SendGetAsync(client, $"{gedcomBranchPath}/gedcom/export", outsiderCookie),
                        "outsider GEDCOM export denied");

                    lock (recordedInstruments)
                    {
                        Check(recordedInstruments.Contains("familytree.authorization.decisions") &&
                            recordedInstruments.Contains("familytree.workflow.operations") &&
                            recordedInstruments.Contains("familytree.gedcom.validations") &&
                            recordedInstruments.Contains("familytree.moderation.decisions"),
                            "private API emits bounded auth, graph, GEDCOM, and moderation telemetry");
                        foreach (var tag in recordedTagValues)
                        {
                            Check(!tag.Contains("Fictional", StringComparison.OrdinalIgnoreCase) &&
                                !tag.Contains(scopedFamilyId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                                !tag.Contains(gedcomFamilyId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                                !tag.Contains("HEAD", StringComparison.Ordinal),
                                $"telemetry tag contains zero PII/IDs/GEDCOM content: {tag}");
                        }
                    }
                }
                await app.StopAsync();
            }

            // Confirm host disposal disposed the registered GEDCOM provider too
            using (registeredActorContext!.Enter(Guid.NewGuid()))
                Expect<ObjectDisposedException>(() =>
                    registeredGedcom!.ReadForReviewAsync(Guid.NewGuid()).GetAwaiter().GetResult(),
                    "host disposal releases SqliteReviewedGedcomImportProvider");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encryptionKey);
            CryptographicOperations.ZeroMemory(identityKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<Guid> CreateScopedPersonAsync(
        HttpClient client, string origin, string branchPath,
        (string Token, string Cookie) authorCsrf, string authorCookie,
        (string Token, string Cookie) reviewerCsrf, string reviewerCookie, string name)
    {
        Guid proposalId;
        using (var prop = await SendWriteAsync(client, origin, HttpMethod.Post, $"{branchPath}/people/proposals",
            authorCsrf, authorCookie, JsonContent.Create(new { displayName = name, isLiving = true })))
        {
            Check(prop.StatusCode == HttpStatusCode.OK, $"propose {name}");
            proposalId = (await prop.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("proposalId").GetGuid();
        }
        Guid personId;
        using (var pending = await SendGetAsync(client, $"{branchPath}/people/proposals", reviewerCookie))
        {
            var json = await pending.Content.ReadFromJsonAsync<JsonElement>();
            personId = json.GetProperty("entries").EnumerateArray()
                .Single(e => e.GetProperty("proposalId").GetGuid() == proposalId)
                .GetProperty("personId").GetGuid();
        }
        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/people/proposals/{proposalId:D}/review",
            reviewerCsrf, reviewerCookie, JsonContent.Create(new { approve = true }))
            == HttpStatusCode.NoContent, $"approve {name}");
        return personId;
    }

    private static async Task<Guid> CreateScopedRelationshipAsync(
        HttpClient client, string origin, string branchPath,
        (string Token, string Cookie) authorCsrf, string authorCookie,
        (string Token, string Cookie) reviewerCsrf, string reviewerCookie,
        Guid fromId, Guid toId, string kind, string category, string citation, string? label)
    {
        Guid proposalId;
        using (var prop = await SendWriteAsync(client, origin, HttpMethod.Post, $"{branchPath}/relationships/proposals",
            authorCsrf, authorCookie, JsonContent.Create(new { fromPersonId = fromId, toPersonId = toId, kind, category, citation, label })))
        {
            Check(prop.StatusCode == HttpStatusCode.OK, $"propose rel {kind}");
            proposalId = (await prop.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("proposalId").GetGuid();
        }
        Guid relId;
        using (var pending = await SendGetAsync(client, $"{branchPath}/relationships/proposals", reviewerCookie))
        {
            var json = await pending.Content.ReadFromJsonAsync<JsonElement>();
            relId = json.GetProperty("entries").EnumerateArray()
                .Single(e => e.GetProperty("proposalId").GetGuid() == proposalId)
                .GetProperty("provenance").GetProperty("relationshipId").GetGuid();
        }
        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/relationships/proposals/{proposalId:D}/review",
            reviewerCsrf, reviewerCookie, JsonContent.Create(new { approve = true }))
            == HttpStatusCode.NoContent, $"approve rel {kind}");
        return relId;
    }

    private static async Task JoinViaHttpAsync(
        HttpClient client, string origin, Guid familyId,
        (string Token, string Cookie) adminCsrf, string adminCookie,
        Guid memberId, (string Token, string Cookie) memberCsrf, string memberCookie)
    {
        Guid invitationId;
        using (var inv = await SendWriteAsync(client, origin, HttpMethod.Post, $"/api/v1/families/{familyId:D}/invitations",
            adminCsrf, adminCookie, JsonContent.Create(new { intendedPrincipalId = memberId })))
        {
            Check(inv.StatusCode == HttpStatusCode.OK, "issue invitation");
            invitationId = (await inv.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("invitationId").GetGuid();
        }
        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post,
            $"/api/v1/families/{familyId:D}/invitations/{invitationId:D}/accept", memberCsrf, memberCookie)
            == HttpStatusCode.NoContent, "accept invitation");
        Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post,
            $"/api/v1/families/{familyId:D}/members/{memberId:D}/approve", adminCsrf, adminCookie)
            == HttpStatusCode.NoContent, "approve member");
    }

    private static async Task<Guid> RegisterPrincipalAsync(
        HttpClient client, string origin, (string Token, string Cookie) csrf, string cookie)
    {
        using var resp = await SendWriteAsync(client, origin, HttpMethod.Post, "/api/v1/me", csrf, cookie);
        Check(resp.StatusCode == HttpStatusCode.OK, "register principal");
        return (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("principalId").GetGuid();
    }

    private static async Task<(string Token, string Cookie)> GetCsrfAsync(HttpClient client, string cookie)
    {
        using var resp = await SendGetAsync(client, "/api/v1/csrf", cookie);
        Check(resp.StatusCode == HttpStatusCode.OK, "get csrf");
        var token = (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("requestToken").GetString()!;
        var csrfCookie = resp.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        return (token, csrfCookie);
    }

    private static async Task<HttpResponseMessage> SendGetAsync(HttpClient client, string path, string cookie)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        return await client.SendAsync(req);
    }

    private static async Task<HttpResponseMessage> SendWriteAsync(
        HttpClient client, string origin, HttpMethod method, string path,
        (string Token, string Cookie) csrf, string sessionCookie, HttpContent? content = null)
    {
        using var req = new HttpRequestMessage(method, path) { Content = content };
        req.Headers.TryAddWithoutValidation("Cookie", $"{sessionCookie}; {csrf.Cookie}");
        req.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf.Token);
        req.Headers.TryAddWithoutValidation("Origin", origin);
        return await client.SendAsync(req);
    }

    private static async Task<HttpStatusCode> SendWriteStatusAsync(
        HttpClient client, string origin, HttpMethod method, string path,
        (string Token, string Cookie) csrf, string sessionCookie, HttpContent? content = null)
    {
        using var resp = await SendWriteAsync(client, origin, method, path, csrf, sessionCookie, content);
        return resp.StatusCode;
    }

    private static async Task AssertEmptyNotFoundAsync(HttpResponseMessage response, string message)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Check(response.StatusCode == HttpStatusCode.NotFound && body.Length == 0 &&
                response.Headers.CacheControl?.NoStore == true, message);
        }
    }

    private static async Task<string> CreateCookieAsync(WebApplication app, InteractiveOidc.Provider provider, string subject)
    {
        using var scope = app.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("127.0.0.1");
        context.Response.Body = new MemoryStream();
        var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
        VerifiedOidcSession.Stamp(identity, provider, provider.Authority, subject);
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) });
        return string.Join("; ", context.Response.Headers.SetCookie.Select(v => v!.Split(';')[0]));
    }

    private static void CreateSyntheticCertificate(string path, string password)
    {
        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest("CN=FamilyTree synthetic GEDCOM test",
            rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx, password));
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        else if (OperatingSystem.IsWindows())
            PrivateApiComposition.SetPrivateWindowsFilePermissions(path);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"FAIL {message}");
    }

    private static void Expect<T>(Action action, string message) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException($"FAIL {message}");
    }
}
