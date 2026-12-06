using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

internal static class VerticalSliceE2ERunner
{
    private const string Authority = "https://accounts.google.com";
    private const string OwnerSubject = "synthetic-e2e-owner";
    private const string AuthorSubject = "synthetic-e2e-author";
    private const string ReviewerSubject = "synthetic-e2e-reviewer";
    private const string RevokedSubject = "synthetic-e2e-revoked";
    private const string OutsiderSubject = "synthetic-e2e-outsider";

    internal static async Task RunAsync(string repositoryRoot)
    {
        var apiDll = Path.Join(repositoryRoot, "src", "FamilyTree.Api",
            "bin", "Release", "net11.0", "FamilyTree.Api.dll");
        if (!File.Exists(apiDll))
            throw new FileNotFoundException(
                "Build FamilyTree.Api in Release configuration before running --vertical-slice.", apiDll);

        var rootDir = Path.Join(Path.GetTempPath(), "familytree-e2e-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Join(rootDir, "private-data");
        var restoredDataDir = Path.Join(rootDir, "restored-data");
        var backupDir = Path.Join(rootDir, "backups");
        var isolatedHome = Path.Join(rootDir, "home");

        var encryptionKey = RandomNumberGenerator.GetBytes(32);
        var identityKey = RandomNumberGenerator.GetBytes(32);
        var backupKey = RandomNumberGenerator.GetBytes(32);
        var certPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        EnsurePrivateDirectory(rootDir);
        EnsurePrivateDirectory(dataDir);
        EnsurePrivateDirectory(restoredDataDir);
        EnsurePrivateDirectory(backupDir);
        EnsurePrivateDirectory(isolatedHome);

        var certPath = Path.Join(dataDir, "data-protection.pfx");
        var restoredCertPath = Path.Join(restoredDataDir, "data-protection.pfx");
        var dbPath = Path.Join(dataDir, "familytree.sqlite");
        var backupPath = Path.Join(backupDir, "familytree.backup");
        var restoredDbPath = Path.Join(restoredDataDir, "familytree.sqlite");

        try
        {
            CreateSyntheticCertificate(certPath, certPassword);
            File.Copy(certPath, restoredCertPath);
            SetPrivateFilePermissions(restoredCertPath);

            var branchId = Guid.Parse("00000000-0000-0000-0000-000000000101");
            var gedcomBranchId = Guid.Parse("00000000-0000-0000-0000-000000000202");

            // Process #1: Initial startup, Pillar 1 (membership/invite/approval/revocation) + Pillar 2 setup
            Guid familyId;
            Guid gedcomFamilyId;
            Guid ownerId, authorId, reviewerId, revokedId, outsiderId;
            string ownerCookie, authorCookie, reviewerCookie, revokedCookie, outsiderCookie, expiredCookie;

            using (var proc1 = await StartPrivateApiProcessAsync(
                repositoryRoot, apiDll, isolatedHome, dataDir, certPath, certPassword,
                encryptionKey, identityKey, OwnerSubject))
            {
                // Verify capabilities over HTTPS loopback
                using (var cap = await proc1.Client.GetAsync("/api/v1/capabilities"))
                {
                    var json = await cap.Content.ReadFromJsonAsync<JsonElement>();
                    var gedcomCaps = json.GetProperty("gedcomCapabilities")
                        .EnumerateArray().Select(x => x.GetString()).ToHashSet();
                    Require(cap.StatusCode == HttpStatusCode.OK &&
                        cap.Headers.CacheControl?.NoStore == true &&
                        !json.GetProperty("publicFamilyRecords").GetBoolean() &&
                        json.GetProperty("privateApi").GetBoolean() &&
                        gedcomCaps.Contains("import-preview") &&
                        gedcomCaps.Contains("import-approve") &&
                        gedcomCaps.Contains("export"),
                        "HTTPS loopback capabilities advertise privateApi + GEDCOM with no-store");
                }

                // Mint genuine DataProtection-encrypted cookies using the isolated synthetic keyring
                var keyDir = Path.Join(dataDir, "data-protection");
                using var cert = X509CertificateLoader.LoadPkcs12FromFile(
                    certPath, certPassword, X509KeyStorageFlags.EphemeralKeySet);
                ownerCookie = CreateVerifiedSessionCookie(keyDir, cert, OwnerSubject, TimeSpan.FromHours(1));
                authorCookie = CreateVerifiedSessionCookie(keyDir, cert, AuthorSubject, TimeSpan.FromHours(1));
                reviewerCookie = CreateVerifiedSessionCookie(keyDir, cert, ReviewerSubject, TimeSpan.FromHours(1));
                revokedCookie = CreateVerifiedSessionCookie(keyDir, cert, RevokedSubject, TimeSpan.FromHours(1));
                outsiderCookie = CreateVerifiedSessionCookie(keyDir, cert, OutsiderSubject, TimeSpan.FromHours(1));
                expiredCookie = CreateVerifiedSessionCookie(keyDir, cert, OwnerSubject, TimeSpan.FromMinutes(-5));

                // Pillar 6 negative auth checks on real process
                using (var anon = await proc1.Client.GetAsync("/auth/session"))
                    Require(anon.StatusCode == HttpStatusCode.Unauthorized, "anonymous /auth/session returns 401");
                using (var forged = await SendGetAsync(proc1.Client, "/auth/session", "__Host-FamilyTreeSession=forged.ticket"))
                    Require(forged.StatusCode == HttpStatusCode.Unauthorized, "forged cookie /auth/session returns 401");
                using (var expired = await SendGetAsync(proc1.Client, "/auth/session", expiredCookie))
                    Require(expired.StatusCode == HttpStatusCode.Unauthorized, "expired cookie /auth/session returns 401");
                using (var valid = await SendGetAsync(proc1.Client, "/auth/session", ownerCookie))
                    Require(valid.StatusCode == HttpStatusCode.OK, "valid DataProtection cookie authenticates /auth/session");

                // Register principals
                var ownerCsrf = await GetCsrfAsync(proc1.Client, ownerCookie);
                var authorCsrf = await GetCsrfAsync(proc1.Client, authorCookie);
                var reviewerCsrf = await GetCsrfAsync(proc1.Client, reviewerCookie);
                var revokedCsrf = await GetCsrfAsync(proc1.Client, revokedCookie);
                var outsiderCsrf = await GetCsrfAsync(proc1.Client, outsiderCookie);

                // Missing CSRF and mismatched Origin denied fail-closed
                using (var noCsrf = new HttpRequestMessage(HttpMethod.Post, "/api/v1/me"))
                {
                    noCsrf.Headers.TryAddWithoutValidation("Cookie", ownerCookie);
                    noCsrf.Headers.TryAddWithoutValidation("Origin", proc1.Origin);
                    await RequireEmptyNotFoundAsync(await proc1.Client.SendAsync(noCsrf), "missing CSRF rejected");
                }
                using (var badOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/v1/me"))
                {
                    badOrigin.Headers.TryAddWithoutValidation("Cookie", $"{ownerCookie}; {ownerCsrf.Cookie}");
                    badOrigin.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", ownerCsrf.Token);
                    badOrigin.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
                    await RequireEmptyNotFoundAsync(await proc1.Client.SendAsync(badOrigin), "mismatched Origin rejected");
                }

                ownerId = await RegisterPrincipalAsync(proc1.Client, proc1.Origin, ownerCsrf, ownerCookie);
                authorId = await RegisterPrincipalAsync(proc1.Client, proc1.Origin, authorCsrf, authorCookie);
                reviewerId = await RegisterPrincipalAsync(proc1.Client, proc1.Origin, reviewerCsrf, reviewerCookie);
                revokedId = await RegisterPrincipalAsync(proc1.Client, proc1.Origin, revokedCsrf, revokedCookie);
                outsiderId = await RegisterPrincipalAsync(proc1.Client, proc1.Origin, outsiderCsrf, outsiderCookie);

                // Pillar 1: Bootstrap, invite, accept, replay denial, independent approve, revoke
                using (var boot = await SendWriteAsync(proc1.Client, proc1.Origin, HttpMethod.Post,
                    "/api/v1/admin/bootstrap", ownerCsrf, ownerCookie))
                {
                    Require(boot.StatusCode == HttpStatusCode.OK && boot.Headers.CacheControl?.NoStore == true,
                        "owner bootstraps Family A");
                    familyId = (await boot.Content.ReadFromJsonAsync<JsonElement>())
                        .GetProperty("familyId").GetGuid();
                }

                var authorInvite = await InviteAcceptApproveAsync(
                    proc1.Client, proc1.Origin, familyId, ownerCsrf, ownerCookie, authorId, authorCsrf, authorCookie);
                // Replayed invite fails closed
                await RequireEmptyNotFoundAsync(
                    await SendWriteAsync(proc1.Client, proc1.Origin, HttpMethod.Post,
                        $"/api/v1/families/{familyId:D}/invitations/{authorInvite:D}/accept",
                        authorCsrf, authorCookie),
                    "replayed invitation acceptance fails closed");

                _ = await InviteAcceptApproveAsync(
                    proc1.Client, proc1.Origin, familyId, ownerCsrf, ownerCookie, reviewerId, reviewerCsrf, reviewerCookie);
                _ = await InviteAcceptApproveAsync(
                    proc1.Client, proc1.Origin, familyId, ownerCsrf, ownerCookie, revokedId, revokedCsrf, revokedCookie);

                // Confirm revokedId can list family before revocation, then revoke and verify immediate denial
                using (var beforeRevoke = await SendGetAsync(proc1.Client, "/api/v1/families", revokedCookie))
                {
                    var list = await beforeRevoke.Content.ReadFromJsonAsync<Guid[]>();
                    Require(beforeRevoke.StatusCode == HttpStatusCode.OK && list!.Contains(familyId),
                        "active member sees family before revocation");
                }
                using (var revokeResp = await SendWriteAsync(proc1.Client, proc1.Origin, HttpMethod.Delete,
                    $"/api/v1/families/{familyId:D}/members/{revokedId:D}", ownerCsrf, ownerCookie))
                    Require(revokeResp.StatusCode == HttpStatusCode.NoContent, "admin revokes member");
                using (var afterRevoke = await SendGetAsync(proc1.Client, "/api/v1/families", revokedCookie))
                {
                    var list = await afterRevoke.Content.ReadFromJsonAsync<Guid[]>();
                    Require(afterRevoke.StatusCode == HttpStatusCode.OK && list!.Length == 0,
                        "revoked member loses family listing immediately");
                }
            }

            // Process #2 (Restart #1): verify revocation & membership survive restart, then Pillar 2 (people/links/moderation/undo)
            var chainIds = new Guid[17]; // index 0 = 8 gens above, index 8 = center, index 16 = 8 gens below
            Guid spouseId, siblingId, friendId, mentorId, unjoinedA, unjoinedB, hiddenPersonId;
            Guid undoneRelProposalId, hiddenRelId;

            using (var proc2 = await StartPrivateApiProcessAsync(
                repositoryRoot, apiDll, isolatedHome, dataDir, certPath, certPassword,
                encryptionKey, identityKey, OwnerSubject))
            {
                // Revocation survives restart
                using (var revokedAfterRestart = await SendGetAsync(proc2.Client, "/api/v1/families", revokedCookie))
                {
                    var list = await revokedAfterRestart.Content.ReadFromJsonAsync<Guid[]>();
                    Require(revokedAfterRestart.StatusCode == HttpStatusCode.OK && list!.Length == 0,
                        "member revocation survives process restart");
                }
                using (var authorAfterRestart = await SendGetAsync(proc2.Client, "/api/v1/families", authorCookie))
                {
                    var list = await authorAfterRestart.Content.ReadFromJsonAsync<Guid[]>();
                    Require(authorAfterRestart.StatusCode == HttpStatusCode.OK && list!.Contains(familyId),
                        "active membership survives process restart");
                }
                Console.WriteLine("PASS E2E Pillar 1: bootstrap, invite/accept/replay-denial, approval, and revocation across restart");

                var ownerCsrf = await GetCsrfAsync(proc2.Client, ownerCookie);
                var authorCsrf = await GetCsrfAsync(proc2.Client, authorCookie);
                var reviewerCsrf = await GetCsrfAsync(proc2.Client, reviewerCookie);
                var branchPath = $"/api/v1/families/{familyId:D}/branches/{branchId:D}";

                // Grant scoped person & relationship permissions
                foreach (var (recipient, perm) in new[]
                {
                    (authorId, "CreatePerson"), (reviewerId, "ReviewPerson"), (reviewerId, "UndoPerson"),
                    (ownerId, "ReviewPerson"), (ownerId, "UndoPerson")
                })
                {
                    using var r = await SendWriteAsync(proc2.Client, proc2.Origin, HttpMethod.Post,
                        $"{branchPath}/permissions/people", ownerCsrf, ownerCookie,
                        JsonContent.Create(new { recipientPrincipalId = recipient, permission = perm }));
                    Require(r.StatusCode == HttpStatusCode.NoContent, $"grant person permission {perm}");
                }
                foreach (var (recipient, perm) in new[]
                {
                    (authorId, "Propose"), (reviewerId, "Review"), (reviewerId, "Undo"),
                    (ownerId, "Review"), (ownerId, "Undo")
                })
                {
                    using var r = await SendWriteAsync(proc2.Client, proc2.Origin, HttpMethod.Post,
                        $"{branchPath}/permissions/relationships", ownerCsrf, ownerCookie,
                        JsonContent.Create(new { recipientPrincipalId = recipient, permission = perm }));
                    Require(r.StatusCode == HttpStatusCode.NoContent, $"grant relationship permission {perm}");
                }

                // Propose a rejected person + test self-approval denial
                var rejectedProposal = await ProposePersonAsync(
                    proc2.Client, proc2.Origin, branchPath, authorCsrf, authorCookie, "Fictional Rejected Draft", true);
                // Grant author ReviewPerson temporarily to verify self-approval is still strictly denied!
                using (var tmpGrant = await SendWriteAsync(proc2.Client, proc2.Origin, HttpMethod.Post,
                    $"{branchPath}/permissions/people", ownerCsrf, ownerCookie,
                    JsonContent.Create(new { recipientPrincipalId = authorId, permission = "ReviewPerson" })))
                    Require(tmpGrant.StatusCode == HttpStatusCode.NoContent, "temp review grant");
                await RequireEmptyNotFoundAsync(
                    await SendWriteAsync(proc2.Client, proc2.Origin, HttpMethod.Post,
                        $"{branchPath}/people/proposals/{rejectedProposal:D}/review",
                        authorCsrf, authorCookie, JsonContent.Create(new { approve = true })),
                    "self-approval of person proposal is denied");
                // Independent reviewer sees diff and rejects
                using (var pendingList = await SendGetAsync(proc2.Client, $"{branchPath}/people/proposals", reviewerCookie))
                {
                    var json = await pendingList.Content.ReadFromJsonAsync<JsonElement>();
                    Require(pendingList.StatusCode == HttpStatusCode.OK &&
                        json.GetProperty("entries").EnumerateArray().Any(e =>
                            e.GetProperty("proposalId").GetGuid() == rejectedProposal &&
                            e.GetProperty("displayName").GetString() == "Fictional Rejected Draft"),
                        "independent moderator sees exact pending person diff");
                }
                using (var rejectResp = await SendWriteAsync(proc2.Client, proc2.Origin, HttpMethod.Post,
                    $"{branchPath}/people/proposals/{rejectedProposal:D}/review",
                    reviewerCsrf, reviewerCookie, JsonContent.Create(new { approve = false })))
                    Require(rejectResp.StatusCode == HttpStatusCode.NoContent, "independent moderator rejects proposal");

                // Create 17-node depth chain (8 above + center + 8 below), spouse, sibling, friend, mentor, 2 unjoined, 1 hidden
                for (var i = 0; i < 17; i++)
                    chainIds[i] = await CreateApprovedPersonAsync(
                        proc2.Client, proc2.Origin, branchPath, authorCsrf, authorCookie,
                        reviewerCsrf, reviewerCookie, $"Fictional Gen{i - 8:+#;-#;0} Cedar");
                spouseId = await CreateApprovedPersonAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Spouse Willow");
                siblingId = await CreateApprovedPersonAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Sibling Alder");
                friendId = await CreateApprovedPersonAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Friend Linden");
                mentorId = await CreateApprovedPersonAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Mentor Aspen");
                unjoinedA = await CreateApprovedPersonAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Unjoined Pine");
                unjoinedB = await CreateApprovedPersonAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Unjoined Spruce");
                hiddenPersonId = await CreateApprovedPersonAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, "Fictional Hidden Secret");

                // Grant person + displayName visibility for all visible people to owner, author, reviewer
                // (withholding hiddenPersonId from author!)
                var visiblePeople = chainIds.Concat([spouseId, siblingId, friendId, mentorId, unjoinedA, unjoinedB]).ToArray();
                foreach (var recipient in new[] { ownerId, authorId, reviewerId })
                    foreach (var pid in visiblePeople)
                        await GrantPersonVisibilityAsync(proc2.Client, proc2.Origin, branchPath,
                            ownerCsrf, ownerCookie, pid, recipient, displayName: true);
                // Grant hiddenPersonId only to owner & reviewer (so reviewer can create a hidden link, while author cannot see it!)
                foreach (var recipient in new[] { ownerId, reviewerId })
                    await GrantPersonVisibilityAsync(proc2.Client, proc2.Origin, branchPath,
                        ownerCsrf, ownerCookie, hiddenPersonId, recipient, displayName: true);

                // Create parent chain links (chain[i] -> chain[i+1]), spouse, sibling, friend, mentor, plus one to undo
                var visibleRelIds = new List<Guid>();
                for (var i = 0; i < 16; i++)
                {
                    var (_, relId) = await CreateApprovedRelationshipAsync(proc2.Client, proc2.Origin, branchPath,
                        authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, ownerCsrf, ownerCookie,
                        chainIds[i], chainIds[i + 1], "Parent", "Genealogical", "Synthetic archive", null);
                    visibleRelIds.Add(relId);
                }
                var centerId = chainIds[8];
                var (_, spouseRelId) = await CreateApprovedRelationshipAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, ownerCsrf, ownerCookie,
                    centerId, spouseId, "Spouse", "Genealogical", "Synthetic marriage", null);
                visibleRelIds.Add(spouseRelId);
                var (_, siblingRelId) = await CreateApprovedRelationshipAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, ownerCsrf, ownerCookie,
                    centerId, siblingId, "Sibling", "Genealogical", "Synthetic census", null);
                visibleRelIds.Add(siblingRelId);
                var (_, friendRelId) = await CreateApprovedRelationshipAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, ownerCsrf, ownerCookie,
                    centerId, friendId, "Friend", "Social", "Synthetic letters", "Childhood friend");
                visibleRelIds.Add(friendRelId);
                var (_, mentorRelId) = await CreateApprovedRelationshipAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, ownerCsrf, ownerCookie,
                    centerId, mentorId, "Mentor", "Social", "Synthetic guild", "Master clockmaker");
                visibleRelIds.Add(mentorRelId);

                // Hidden link between centerId and spouseId (approved, NOT granted visibility to author!)
                var (_, hiddenLink) = await CreateApprovedRelationshipAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, ownerCsrf, ownerCookie,
                    centerId, friendId, "Neighbor", "Social", "Synthetic map", "Unpublished neighbor");
                hiddenRelId = hiddenLink;

                // Grant visibility ONLY for visibleRelIds to author (NOT hiddenRelId!)
                foreach (var relId in visibleRelIds)
                    await GrantRelVisibilityAsync(proc2.Client, proc2.Origin, branchPath,
                        ownerCsrf, ownerCookie, relId, authorId);

                // Create one relationship, approve, verify visible, then UNDO it!
                var (undoPropId, undoRelId) = await CreateApprovedRelationshipAsync(proc2.Client, proc2.Origin, branchPath,
                    authorCsrf, authorCookie, reviewerCsrf, reviewerCookie, ownerCsrf, ownerCookie,
                    unjoinedA, unjoinedB, "Friend", "Social", "Temporary synthetic link", "To be undone");
                undoneRelProposalId = undoPropId;
                await GrantRelVisibilityAsync(proc2.Client, proc2.Origin, branchPath,
                    ownerCsrf, ownerCookie, undoRelId, authorId);
                using (var beforeUndo = await SendGetAsync(proc2.Client, $"{branchPath}/relationships/{undoRelId:D}", authorCookie))
                    Require(beforeUndo.StatusCode == HttpStatusCode.OK, "approved link visible before undo");
                using (var undoResp = await SendWriteAsync(proc2.Client, proc2.Origin, HttpMethod.Post,
                    $"{branchPath}/relationships/proposals/{undoneRelProposalId:D}/undo",
                    reviewerCsrf, reviewerCookie))
                    Require(undoResp.StatusCode == HttpStatusCode.NoContent, "independent moderator undoes approved link");
                await RequireEmptyNotFoundAsync(
                    await SendGetAsync(proc2.Client, $"{branchPath}/relationships/{undoRelId:D}", authorCookie),
                    "undone relationship disappears immediately");
            }

            // Seed clean Family B for Pillar 4 GEDCOM moderation import (non-scoped family in same encrypted DB)
            gedcomFamilyId = Guid.NewGuid();
            Guid existingVisibleGedcomPersonId;
            Guid existingHiddenGedcomPersonId;
            using (var store = new SqliteFamilyStore(dbPath, encryptionKey))
            {
                store.CreateFictionalFamily(gedcomFamilyId, ownerId);
                var now = DateTimeOffset.UtcNow;
                var inv = store.IssueInvitation(gedcomFamilyId, ownerId, authorId, now.AddDays(1), now);
                store.AcceptInvitation(gedcomFamilyId, authorId, inv, now);
                store.ApproveMember(gedcomFamilyId, ownerId, authorId);

                var visPerson = new Person(Guid.NewGuid(), "Fictional Avery Cedar");
                var hidPerson = new Person(Guid.NewGuid(), "Fictional Hidden Shadow");
                var vp = store.ProposePerson(gedcomFamilyId, authorId, visPerson);
                store.ReviewPerson(gedcomFamilyId, ownerId, vp, approve: true);
                var hp = store.ProposePerson(gedcomFamilyId, authorId, hidPerson);
                store.ReviewPerson(gedcomFamilyId, ownerId, hp, approve: true);
                existingVisibleGedcomPersonId = visPerson.Id;
                existingHiddenGedcomPersonId = hidPerson.Id;
            }

            // Process #3 (Restart #2): Verify Pillar 2 undo durability, Pillar 3 tree depths/toggles, Pillar 4 GEDCOM round-trip
            using (var proc3 = await StartPrivateApiProcessAsync(
                repositoryRoot, apiDll, isolatedHome, dataDir, certPath, certPassword,
                encryptionKey, identityKey, OwnerSubject))
            {
                var ownerCsrf = await GetCsrfAsync(proc3.Client, ownerCookie);
                var authorCsrf = await GetCsrfAsync(proc3.Client, authorCookie);
                var branchPath = $"/api/v1/families/{familyId:D}/branches/{branchId:D}";
                var centerId = chainIds[8];

                // Verify undo survived restart (unjoinedA has 0 edges)
                using (var unjoinedTree = await SendGetAsync(proc3.Client,
                    $"{branchPath}/tree/{unjoinedA:D}?above=4&below=4&social=true", authorCookie))
                {
                    var tree = await unjoinedTree.Content.ReadFromJsonAsync<AuthorizedTreeProjection>();
                    Require(unjoinedTree.StatusCode == HttpStatusCode.OK &&
                        tree!.Nodes.Count == 1 && tree.Edges.Count == 0,
                        "durable undo survives restart and unjoined person has 0 edges");
                }
                Console.WriteLine("PASS E2E Pillar 2: unjoined people, multi-type links, diff, independent moderation, self-approval denial, and durable undo across restart");

                // Pillar 3: Person-centered authorized tree at depths 0, 4, 8 + toggles + recenter + zero leakage
                await VerifyTreeDepthsAndTogglesAsync(proc3.Client, branchPath, authorCookie, outsiderCookie,
                    chainIds, spouseId, siblingId, friendId, mentorId, unjoinedA, hiddenPersonId, hiddenRelId);
                Console.WriteLine("PASS E2E Pillar 3: authorized tree depths 0/4/8, spouse/sibling/social toggles, recenter/reload, unknown-vs-forbidden equivalence, zero hidden leaks");

                // Pillar 4: GEDCOM 7 synthetic import preview -> reconcile -> independent moderation -> authorized export + sidecar
                var gedcomBranchPath = $"/api/v1/families/{gedcomFamilyId:D}/branches/{gedcomBranchId:D}";
                await GrantPersonVisibilityAsync(proc3.Client, proc3.Origin, gedcomBranchPath,
                    ownerCsrf, ownerCookie, existingVisibleGedcomPersonId, authorId, displayName: true);
                await GrantPersonVisibilityAsync(proc3.Client, proc3.Origin, gedcomBranchPath,
                    ownerCsrf, ownerCookie, existingVisibleGedcomPersonId, ownerId, displayName: true);
                // Intentionally DO NOT grant existingHiddenGedcomPersonId to author!

                using (var grantSubmit = await SendWriteAsync(proc3.Client, proc3.Origin, HttpMethod.Post,
                    $"{gedcomBranchPath}/gedcom/authority", ownerCsrf, ownerCookie,
                    JsonContent.Create(new { recipientPrincipalId = authorId, canSubmit = true, canReview = false })))
                    Require(grantSubmit.StatusCode == HttpStatusCode.NoContent, "grant GEDCOM submit authority");
                using (var grantReview = await SendWriteAsync(proc3.Client, proc3.Origin, HttpMethod.Post,
                    $"{gedcomBranchPath}/gedcom/authority", ownerCsrf, ownerCookie,
                    JsonContent.Create(new { recipientPrincipalId = ownerId, canSubmit = false, canReview = true })))
                    Require(grantReview.StatusCode == HttpStatusCode.NoContent, "grant GEDCOM review authority");

                const string syntheticGedcom = """
                    0 HEAD
                    1 GEDC
                    2 VERS 7.0
                    0 @I1@ INDI
                    1 NAME Fictional Avery /Cedar/
                    1 FAMS @F1@
                    1 ASSO @I3@
                    2 ROLE FRIEND
                    3 PHRASE Reading club
                    0 @I2@ INDI
                    1 NAME Fictional Morgan /Cedar/
                    1 FAMS @F1@
                    0 @I3@ INDI
                    1 NAME Fictional Riley /Birch/
                    0 @I4@ INDI
                    1 NAME Fictional Hidden /Shadow/
                    0 @F1@ FAM
                    1 HUSB @I1@
                    1 WIFE @I2@
                    0 TRLR
                    """;

                // Malformed GEDCOM check (Pillar 6): authorized -> 422 without echoing raw text; outsider -> empty 404
                using (var badGedcomAuth = await SendWriteAsync(proc3.Client, proc3.Origin, HttpMethod.Post,
                    $"{gedcomBranchPath}/gedcom/import/preview", authorCsrf, authorCookie,
                    JsonContent.Create(new { gedcomText = "0 INVALID_SENTINEL_LINE_NEVER_ECHO" })))
                {
                    var body = await badGedcomAuth.Content.ReadAsStringAsync();
                    Require(badGedcomAuth.StatusCode == HttpStatusCode.UnprocessableEntity &&
                        badGedcomAuth.Headers.CacheControl?.NoStore == true &&
                        !body.Contains("INVALID_SENTINEL_LINE_NEVER_ECHO", StringComparison.Ordinal),
                        "malformed GEDCOM returns 422 with static errors and never echoes raw input");
                }
                var outsiderCsrf = await GetCsrfAsync(proc3.Client, outsiderCookie);
                await RequireEmptyNotFoundAsync(
                    await SendWriteAsync(proc3.Client, proc3.Origin, HttpMethod.Post,
                        $"{gedcomBranchPath}/gedcom/import/preview", outsiderCsrf, outsiderCookie,
                        JsonContent.Create(new { gedcomText = "0 INVALID" })),
                    "outsider GEDCOM preview returns empty 404");

                // Preview: matches ONLY existingVisibleGedcomPersonId, NOT existingHiddenGedcomPersonId!
                using (var previewResp = await SendWriteAsync(proc3.Client, proc3.Origin, HttpMethod.Post,
                    $"{gedcomBranchPath}/gedcom/import/preview", authorCsrf, authorCookie,
                    JsonContent.Create(new { gedcomText = syntheticGedcom })))
                {
                    var json = await previewResp.Content.ReadFromJsonAsync<JsonElement>();
                    var matches = json.GetProperty("matches").EnumerateArray().ToArray();
                    Require(previewResp.StatusCode == HttpStatusCode.OK &&
                        json.GetProperty("valid").GetBoolean() &&
                        matches.Length == 1 &&
                        matches[0].GetProperty("incomingPointer").GetString() == "@I1@" &&
                        matches[0].GetProperty("targetId").GetString() == existingVisibleGedcomPersonId.ToString("D"),
                        "GEDCOM preview reconciles visible person only and never discloses hidden person");
                }

                // Stage with explicit resolutions (merge @I1@ into existing visible, skip @I4@)
                Guid gedcomProposalId;
                using (var stageResp = await SendWriteAsync(proc3.Client, proc3.Origin, HttpMethod.Post,
                    $"{gedcomBranchPath}/gedcom/import/proposals", authorCsrf, authorCookie,
                    JsonContent.Create(new
                    {
                        gedcomText = syntheticGedcom,
                        resolutions = new object[]
                        {
                            new { incomingPointer = "@I1@", targetCandidateId = existingVisibleGedcomPersonId.ToString("D"), action = "MergeIntoExisting" },
                            new { incomingPointer = "@I4@", targetCandidateId = (string?)null, action = "SkipIncoming" }
                        }
                    })))
                {
                    Require(stageResp.StatusCode == HttpStatusCode.OK, "stage GEDCOM import proposal");
                    gedcomProposalId = (await stageResp.Content.ReadFromJsonAsync<JsonElement>())
                        .GetProperty("proposalId").GetGuid();
                }

                // Self-review denied
                await RequireEmptyNotFoundAsync(
                    await SendGetAsync(proc3.Client, $"{gedcomBranchPath}/gedcom/import/proposals/{gedcomProposalId:D}", authorCookie),
                    "submitter cannot self-review GEDCOM import proposal");

                // Independent admin moderator reads review material and approves with exact payloadBinding
                string payloadBinding;
                Guid[] addedPersonIds;
                using (var reviewRead = await SendGetAsync(proc3.Client,
                    $"{gedcomBranchPath}/gedcom/import/proposals/{gedcomProposalId:D}", ownerCookie))
                {
                    var json = await reviewRead.Content.ReadFromJsonAsync<JsonElement>();
                    Require(reviewRead.StatusCode == HttpStatusCode.OK, "independent moderator reads GEDCOM review material");
                    payloadBinding = json.GetProperty("payloadBinding").GetString()!;
                    var planJson = JsonDocument.Parse(json.GetProperty("canonicalPayload").GetString()!).RootElement;
                    addedPersonIds = planJson.GetProperty("peopleToAdd").EnumerateArray()
                        .Select(p => p.GetProperty("personId").GetGuid()).ToArray();
                }
                using (var approveResp = await SendWriteAsync(proc3.Client, proc3.Origin, HttpMethod.Post,
                    $"{gedcomBranchPath}/gedcom/import/proposals/{gedcomProposalId:D}/review",
                    ownerCsrf, ownerCookie,
                    JsonContent.Create(new { approve = true, payloadBinding })))
                    Require(approveResp.StatusCode == HttpStatusCode.NoContent, "independent moderator approves GEDCOM import");

                // Grant visibility for the newly added imported people to author (still withholding existingHiddenGedcomPersonId!)
                foreach (var pid in addedPersonIds)
                    await GrantPersonVisibilityAsync(proc3.Client, proc3.Origin, gedcomBranchPath,
                        ownerCsrf, ownerCookie, pid, authorId, displayName: true);

                // Verify imported GEDCOM relationships flow into the authorized tree endpoint too
                using (var importedTree = await SendGetAsync(proc3.Client,
                    $"{gedcomBranchPath}/tree/{existingVisibleGedcomPersonId:D}?above=4&below=4&spouses=true&siblings=true&social=true",
                    authorCookie))
                {
                    var tree = await importedTree.Content.ReadFromJsonAsync<AuthorizedTreeProjection>();
                    Require(importedTree.StatusCode == HttpStatusCode.OK &&
                        tree!.Nodes.Count == 3 &&
                        tree.Edges.Count == 2 &&
                        !tree.Nodes.Any(n => n.PersonId == existingHiddenGedcomPersonId),
                        "approved GEDCOM relationships appear in authorized tree without leaking hidden person");
                }

                // Export authorized GEDCOM 7.0 + sidecar from GEDCOM family & verify zero hidden data!
                await VerifyAuthorizedGedcomExportAsync(proc3.Client, gedcomBranchPath, authorCookie,
                    expectedNames: ["Fictional Avery Cedar", "Fictional Morgan Cedar", "Fictional Riley Birch"],
                    forbiddenText: ["Fictional Hidden Shadow", "OBJE", "NOTE"]);

                // Export authorized GEDCOM 7.0 + sidecar from scoped Family A & verify social links + zero hidden person/link!
                await VerifyAuthorizedGedcomExportAsync(proc3.Client, branchPath, authorCookie,
                    expectedNames: ["Fictional Gen0 Cedar", "Fictional Spouse Willow", "Fictional Friend Linden"],
                    forbiddenText: ["Fictional Hidden Secret", "Unpublished neighbor", "Fictional Rejected Draft"]);
                Console.WriteLine("PASS E2E Pillar 4: GEDCOM 7 import preview, reconciliation, moderation approval, and authorized export + sidecar omitting hidden data");
            }

            // Pillar 5: Encrypted SQLite backup -> isolated restore -> fresh process startup verification
            SqliteRecovery.CreateBackup(dbPath, backupPath, backupKey);
            var backupBytes = await File.ReadAllBytesAsync(backupPath);
            Require(!ContainsBytes(backupBytes, Encoding.UTF8.GetBytes("Fictional Gen0 Cedar")) &&
                !ContainsBytes(backupBytes, Encoding.UTF8.GetBytes("Fictional Hidden Secret")) &&
                !ContainsBytes(backupBytes, backupKey),
                "encrypted SQLite backup contains zero plaintext names or backup key bytes");

            SqliteRecovery.Restore(backupPath, restoredDbPath, backupKey);
            SetPrivateFilePermissions(restoredDbPath);
            // Copy DataProtection keyring into restored directory so existing verified session cookies validate against the fresh process
            CopyDirectory(Path.Join(dataDir, "data-protection"), Path.Join(restoredDataDir, "data-protection"));

            using (var proc4 = await StartPrivateApiProcessAsync(
                repositoryRoot, apiDll, isolatedHome, restoredDataDir, restoredCertPath, certPassword,
                encryptionKey, identityKey, OwnerSubject))
            {
                var branchPath = $"/api/v1/families/{familyId:D}/branches/{branchId:D}";
                var gedcomBranchPath = $"/api/v1/families/{gedcomFamilyId:D}/branches/{gedcomBranchId:D}";

                // Revoked member STILL denied on restored process
                using (var revokedRestored = await SendGetAsync(proc4.Client, "/api/v1/families", revokedCookie))
                {
                    var list = await revokedRestored.Content.ReadFromJsonAsync<Guid[]>();
                    Require(revokedRestored.StatusCode == HttpStatusCode.OK && list!.Length == 0,
                        "restored process preserves membership revocation");
                }
                // Tree depths/toggles + zero leaks verified on restored process
                await VerifyTreeDepthsAndTogglesAsync(proc4.Client, branchPath, authorCookie, outsiderCookie,
                    chainIds, spouseId, siblingId, friendId, mentorId, unjoinedA, hiddenPersonId, hiddenRelId);
                // Authorized GEDCOM export verified on restored process
                await VerifyAuthorizedGedcomExportAsync(proc4.Client, gedcomBranchPath, authorCookie,
                    expectedNames: ["Fictional Avery Cedar", "Fictional Morgan Cedar", "Fictional Riley Birch"],
                    forbiddenText: ["Fictional Hidden Shadow"]);
                Console.WriteLine("PASS E2E Pillar 5: encrypted SQLite backup, isolated restore, and fresh process verification");
                Console.WriteLine("PASS E2E Pillar 6: negative privacy/security matrix (anonymous/forged/expired/revoked, CSRF/Origin, replay, cross-family, no-store, malformed GEDCOM/params)");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encryptionKey);
            CryptographicOperations.ZeroMemory(identityKey);
            CryptographicOperations.ZeroMemory(backupKey);
            if (Directory.Exists(rootDir))
                Directory.Delete(rootDir, recursive: true);
        }
    }

    private static async Task VerifyTreeDepthsAndTogglesAsync(
        HttpClient client, string branchPath, string authorCookie, string outsiderCookie,
        Guid[] chainIds, Guid spouseId, Guid siblingId, Guid friendId, Guid mentorId,
        Guid unjoinedA, Guid hiddenPersonId, Guid hiddenRelId)
    {
        var centerId = chainIds[8];

        // Depth 0/0, all toggles off -> 1 node, 0 edges
        using (var d0 = await SendGetAsync(client,
            $"{branchPath}/tree/{centerId:D}?above=0&below=0&spouses=false&siblings=false&social=false", authorCookie))
        {
            var tree = await d0.Content.ReadFromJsonAsync<AuthorizedTreeProjection>();
            Require(d0.StatusCode == HttpStatusCode.OK && d0.Headers.CacheControl?.NoStore == true &&
                tree!.Nodes.Count == 1 && tree.Nodes[0].PersonId == centerId && tree.Edges.Count == 0,
                "depth 0/0 returns only center node with 0 edges");
        }

        // Depth 4/4, toggles off -> 9 nodes (gen -4..+4), excludes gen -8/+8, spouse, sibling, social, unjoined, hidden
        using (var d4 = await SendGetAsync(client,
            $"{branchPath}/tree/{centerId:D}?above=4&below=4&spouses=false&siblings=false&social=false", authorCookie))
        {
            var tree = await d4.Content.ReadFromJsonAsync<AuthorizedTreeProjection>();
            var ids = tree!.Nodes.Select(n => n.PersonId).ToHashSet();
            Require(d4.StatusCode == HttpStatusCode.OK && ids.Count == 9 &&
                ids.Contains(chainIds[4]) && ids.Contains(chainIds[12]) &&
                !ids.Contains(chainIds[0]) && !ids.Contains(chainIds[16]) &&
                !ids.Contains(spouseId) && !ids.Contains(siblingId) &&
                !ids.Contains(friendId) && !ids.Contains(mentorId) &&
                !ids.Contains(unjoinedA) && !ids.Contains(hiddenPersonId),
                "depth 4/4 bounds traversal and omits toggled-off, unjoined, and hidden people");
        }

        // Depth 8/8 with spouses=true, siblings=true, social=false -> 19 nodes (17 chain + spouse + sibling), zero social
        using (var d8NoSocial = await SendGetAsync(client,
            $"{branchPath}/tree/{centerId:D}?above=8&below=8&spouses=true&siblings=true&social=false", authorCookie))
        {
            var tree = await d8NoSocial.Content.ReadFromJsonAsync<AuthorizedTreeProjection>();
            var ids = tree!.Nodes.Select(n => n.PersonId).ToHashSet();
            Require(d8NoSocial.StatusCode == HttpStatusCode.OK &&
                ids.Contains(chainIds[0]) && ids.Contains(chainIds[16]) &&
                ids.Contains(spouseId) && ids.Contains(siblingId) &&
                !ids.Contains(friendId) && !ids.Contains(mentorId) &&
                !ids.Contains(unjoinedA) && !ids.Contains(hiddenPersonId),
                "depth 8/8 with spouses+siblings reaches depth 8 while keeping social default-off");
        }

        // Depth 8/8 with social=true -> includes friend + mentor, NEVER hiddenPersonId or hiddenRelId
        using (var d8Social = await SendGetAsync(client,
            $"{branchPath}/tree/{centerId:D}?above=8&below=8&spouses=true&siblings=true&social=true", authorCookie))
        {
            var tree = await d8Social.Content.ReadFromJsonAsync<AuthorizedTreeProjection>();
            var ids = tree!.Nodes.Select(n => n.PersonId).ToHashSet();
            var edgeIds = tree.Edges.Select(e => e.RelationshipId).ToHashSet();
            Require(d8Social.StatusCode == HttpStatusCode.OK &&
                ids.Contains(friendId) && ids.Contains(mentorId) &&
                !ids.Contains(unjoinedA) && !ids.Contains(hiddenPersonId) &&
                !edgeIds.Contains(hiddenRelId),
                "social=true includes granted social edges while omitting hidden people and hidden links");
        }

        // Recenter on chainIds[4] and reload -> consistent persisted state
        using (var recentered = await SendGetAsync(client,
            $"{branchPath}/tree/{chainIds[4]:D}?above=4&below=0&spouses=false&siblings=false&social=false", authorCookie))
        {
            var tree = await recentered.Content.ReadFromJsonAsync<AuthorizedTreeProjection>();
            Require(recentered.StatusCode == HttpStatusCode.OK &&
                tree!.CenterPersonId == chainIds[4] &&
                tree.Nodes.Count == 5 && tree.Nodes.Any(n => n.PersonId == chainIds[0]),
                "recentering shifts projection root cleanly");
        }

        // Unknown vs forbidden vs cross-family responses are identical empty 404
        using var forbiddenResp = await SendGetAsync(client, $"{branchPath}/tree/{hiddenPersonId:D}", authorCookie);
        using var unknownResp = await SendGetAsync(client, $"{branchPath}/tree/{Guid.NewGuid():D}", authorCookie);
        using var crossFamilyResp = await SendGetAsync(client, $"{branchPath}/tree/{centerId:D}", outsiderCookie);
        var forbiddenBody = await forbiddenResp.Content.ReadAsStringAsync();
        var unknownBody = await unknownResp.Content.ReadAsStringAsync();
        var crossBody = await crossFamilyResp.Content.ReadAsStringAsync();
        Require(forbiddenResp.StatusCode == HttpStatusCode.NotFound &&
            unknownResp.StatusCode == HttpStatusCode.NotFound &&
            crossFamilyResp.StatusCode == HttpStatusCode.NotFound &&
            forbiddenBody.Length == 0 && unknownBody.Length == 0 && crossBody.Length == 0 &&
            forbiddenResp.Headers.CacheControl?.NoStore == true &&
            unknownResp.Headers.CacheControl?.NoStore == true &&
            crossFamilyResp.Headers.CacheControl?.NoStore == true,
            "forbidden, unknown, and cross-family tree reads return identical empty 404 with no-store");

        // Out-of-bounds tree query params fail closed with empty 404
        await RequireEmptyNotFoundAsync(
            await SendGetAsync(client, $"{branchPath}/tree/{centerId:D}?above=9", authorCookie),
            "above=9 rejected");
        await RequireEmptyNotFoundAsync(
            await SendGetAsync(client, $"{branchPath}/tree/{centerId:D}?below=-1", authorCookie),
            "below=-1 rejected");
        await RequireEmptyNotFoundAsync(
            await SendGetAsync(client, $"{branchPath}/tree/{centerId:D}?social=invalid", authorCookie),
            "invalid boolean param rejected");
    }

    private static async Task VerifyAuthorizedGedcomExportAsync(
        HttpClient client, string branchPath, string viewerCookie,
        string[] expectedNames, string[] forbiddenText)
    {
        using var exportResp = await SendGetAsync(client, $"{branchPath}/gedcom/export", viewerCookie);
        Require(exportResp.StatusCode == HttpStatusCode.OK &&
            exportResp.Headers.CacheControl?.NoStore == true,
            "authorized GEDCOM export succeeds with no-store");
        var json = await exportResp.Content.ReadFromJsonAsync<JsonElement>();
        var gedcomText = json.GetProperty("gedcomText").GetString()!;
        var sidecarJson = json.GetProperty("sidecarJson").GetString()!;
        var reparsed = GedcomInteroperability.PreviewText(gedcomText);
        var sidecar = GedcomAuthorizedExporter.ParseSidecar(sidecarJson);
        Require(reparsed.Valid && reparsed.SourceVersion == GedcomVersion.Gedcom70 &&
            sidecar.SchemaVersion == GedcomAuthorizedExporter.SidecarSchemaVersion,
            "exported GEDCOM 7.0 and versioned sidecar parse cleanly");
        foreach (var expected in expectedNames)
            Require(gedcomText.Contains(expected, StringComparison.Ordinal),
                $"exported GEDCOM contains authorized person {expected}");
        foreach (var forbidden in forbiddenText)
            Require(!gedcomText.Contains(forbidden, StringComparison.Ordinal) &&
                !sidecarJson.Contains(forbidden, StringComparison.Ordinal),
                $"exported GEDCOM and sidecar never leak hidden text {forbidden}");
    }

    private static async Task<Guid> InviteAcceptApproveAsync(
        HttpClient client, string origin, Guid familyId,
        CsrfBundle adminCsrf, string adminCookie,
        Guid memberId, CsrfBundle memberCsrf, string memberCookie)
    {
        Guid invitationId;
        using (var inv = await SendWriteAsync(client, origin, HttpMethod.Post,
            $"/api/v1/families/{familyId:D}/invitations", adminCsrf, adminCookie,
            JsonContent.Create(new { intendedPrincipalId = memberId })))
        {
            Require(inv.StatusCode == HttpStatusCode.OK, "issue invitation");
            invitationId = (await inv.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("invitationId").GetGuid();
        }
        using (var acc = await SendWriteAsync(client, origin, HttpMethod.Post,
            $"/api/v1/families/{familyId:D}/invitations/{invitationId:D}/accept",
            memberCsrf, memberCookie))
            Require(acc.StatusCode == HttpStatusCode.NoContent, "accept invitation");
        using (var app = await SendWriteAsync(client, origin, HttpMethod.Post,
            $"/api/v1/families/{familyId:D}/members/{memberId:D}/approve",
            adminCsrf, adminCookie))
            Require(app.StatusCode == HttpStatusCode.NoContent, "approve member");
        return invitationId;
    }

    private static async Task<Guid> ProposePersonAsync(
        HttpClient client, string origin, string branchPath,
        CsrfBundle authorCsrf, string authorCookie, string displayName, bool isLiving)
    {
        using var resp = await SendWriteAsync(client, origin, HttpMethod.Post,
            $"{branchPath}/people/proposals", authorCsrf, authorCookie,
            JsonContent.Create(new { displayName, isLiving }));
        Require(resp.StatusCode == HttpStatusCode.OK, $"propose person {displayName}");
        return (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("proposalId").GetGuid();
    }

    private static async Task<Guid> CreateApprovedPersonAsync(
        HttpClient client, string origin, string branchPath,
        CsrfBundle authorCsrf, string authorCookie,
        CsrfBundle reviewerCsrf, string reviewerCookie, string displayName)
    {
        var proposalId = await ProposePersonAsync(client, origin, branchPath,
            authorCsrf, authorCookie, displayName, isLiving: true);
        Guid personId;
        using (var pending = await SendGetAsync(client, $"{branchPath}/people/proposals", reviewerCookie))
        {
            var json = await pending.Content.ReadFromJsonAsync<JsonElement>();
            personId = json.GetProperty("entries").EnumerateArray()
                .Single(e => e.GetProperty("proposalId").GetGuid() == proposalId)
                .GetProperty("personId").GetGuid();
        }
        using (var approve = await SendWriteAsync(client, origin, HttpMethod.Post,
            $"{branchPath}/people/proposals/{proposalId:D}/review",
            reviewerCsrf, reviewerCookie, JsonContent.Create(new { approve = true })))
            Require(approve.StatusCode == HttpStatusCode.NoContent, $"approve person {displayName}");
        return personId;
    }

    private static async Task<(Guid ProposalId, Guid RelationshipId)> CreateApprovedRelationshipAsync(
        HttpClient client, string origin, string branchPath,
        CsrfBundle authorCsrf, string authorCookie,
        CsrfBundle reviewerCsrf, string reviewerCookie,
        CsrfBundle ownerCsrf, string ownerCookie,
        Guid fromId, Guid toId, string kind, string category, string citation, string? label)
    {
        Guid proposalId;
        using (var prop = await SendWriteAsync(client, origin, HttpMethod.Post,
            $"{branchPath}/relationships/proposals", authorCsrf, authorCookie,
            JsonContent.Create(new
            {
                fromPersonId = fromId, toPersonId = toId, kind, category, citation, label
            })))
        {
            Require(prop.StatusCode == HttpStatusCode.OK, $"propose relationship {kind}");
            proposalId = (await prop.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("proposalId").GetGuid();
        }
        Guid relationshipId;
        using (var pending = await SendGetAsync(client, $"{branchPath}/relationships/proposals", reviewerCookie))
        {
            var json = await pending.Content.ReadFromJsonAsync<JsonElement>();
            relationshipId = json.GetProperty("entries").EnumerateArray()
                .Single(e => e.GetProperty("proposalId").GetGuid() == proposalId)
                .GetProperty("provenance").GetProperty("relationshipId").GetGuid();
        }
        using (var review = await SendWriteAsync(client, origin, HttpMethod.Post,
            $"{branchPath}/relationships/proposals/{proposalId:D}/review",
            reviewerCsrf, reviewerCookie, JsonContent.Create(new { approve = true })))
            Require(review.StatusCode == HttpStatusCode.NoContent, $"approve relationship {kind}");
        _ = ownerCsrf;
        _ = ownerCookie;
        return (proposalId, relationshipId);
    }

    private static async Task GrantPersonVisibilityAsync(
        HttpClient client, string origin, string branchPath,
        CsrfBundle adminCsrf, string adminCookie,
        Guid personId, Guid recipientId, bool displayName)
    {
        using var resp = await SendWriteAsync(client, origin, HttpMethod.Post,
            $"{branchPath}/people/{personId:D}/visibility", adminCsrf, adminCookie,
            JsonContent.Create(new { recipientPrincipalId = recipientId, displayName }));
        Require(resp.StatusCode == HttpStatusCode.NoContent, "grant person visibility");
    }

    private static async Task GrantRelVisibilityAsync(
        HttpClient client, string origin, string branchPath,
        CsrfBundle adminCsrf, string adminCookie,
        Guid relationshipId, Guid recipientId)
    {
        using var resp = await SendWriteAsync(client, origin, HttpMethod.Post,
            $"{branchPath}/relationships/{relationshipId:D}/visibility", adminCsrf, adminCookie,
            JsonContent.Create(new { recipientPrincipalId = recipientId }));
        Require(resp.StatusCode == HttpStatusCode.NoContent, "grant relationship visibility");
    }

    private static async Task<Guid> RegisterPrincipalAsync(
        HttpClient client, string origin, CsrfBundle csrf, string sessionCookie)
    {
        using var resp = await SendWriteAsync(client, origin, HttpMethod.Post, "/api/v1/me", csrf, sessionCookie);
        Require(resp.StatusCode == HttpStatusCode.OK, "register principal");
        return (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("principalId").GetGuid();
    }

    private static async Task<CsrfBundle> GetCsrfAsync(HttpClient client, string sessionCookie)
    {
        using var resp = await SendGetAsync(client, "/api/v1/csrf", sessionCookie);
        Require(resp.StatusCode == HttpStatusCode.OK && resp.Headers.CacheControl?.NoStore == true,
            "fetch CSRF token");
        var token = (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("requestToken").GetString()!;
        var cookie = resp.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        return new CsrfBundle(token, cookie);
    }

    private static async Task<HttpResponseMessage> SendGetAsync(
        HttpClient client, string path, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendWriteAsync(
        HttpClient client, string origin, HttpMethod method, string path,
        CsrfBundle csrf, string sessionCookie, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.TryAddWithoutValidation("Cookie", $"{sessionCookie}; {csrf.Cookie}");
        request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf.Token);
        request.Headers.TryAddWithoutValidation("Origin", origin);
        return await client.SendAsync(request);
    }

    private static async Task RequireEmptyNotFoundAsync(HttpResponseMessage response, string reason)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            var hasNoStore = response.Headers.CacheControl?.NoStore == true;
            var hasNoSniff = response.Headers.TryGetValues("X-Content-Type-Options", out var values) &&
                values.Contains("nosniff", StringComparer.Ordinal);
            Require(response.StatusCode == HttpStatusCode.NotFound &&
                body.Length == 0 && hasNoStore && hasNoSniff, reason);
        }
    }

    private static string CreateVerifiedSessionCookie(
        string keyDirectory, X509Certificate2 cert, string subject, TimeSpan lifetime)
    {
        var services = new ServiceCollection();
        services.AddDataProtection()
            .SetApplicationName("FamilyTree.Api.Private.Local")
            .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory))
            .ProtectKeysWithCertificate(cert);
        using var provider = services.BuildServiceProvider();
        var dp = provider.GetRequiredService<IDataProtectionProvider>();
        var protector = dp.CreateProtector(
            "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
            CookieAuthenticationDefaults.AuthenticationScheme, "v2");
        var format = new TicketDataFormat(protector);
        var identity = new ClaimsIdentity([
            new Claim("familytree:trusted:validated", "true"),
            new Claim("familytree:trusted:provider", "google"),
            new Claim("familytree:trusted:issuer", Authority),
            new Claim("familytree:trusted:subject", subject)
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        var props = new AuthenticationProperties
        {
            IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
            ExpiresUtc = DateTimeOffset.UtcNow.Add(lifetime)
        };
        var protectedTicket = format.Protect(new AuthenticationTicket(
            new ClaimsPrincipal(identity), props, CookieAuthenticationDefaults.AuthenticationScheme));
        return $"__Host-FamilyTreeSession={protectedTicket}";
    }

    private static async Task<RunningPrivateApi> StartPrivateApiProcessAsync(
        string repositoryRoot, string apiDll, string isolatedHome, string dataDir,
        string certPath, string certPassword, byte[] encryptionKey, byte[] identityKey,
        string bootstrapOwnerSubject)
    {
        var port = GetAvailablePort();
        var address = new Uri($"https://127.0.0.1:{port}");
        var origin = $"https://127.0.0.1:{port}";
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(apiDll);
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add(address.ToString());
        startInfo.ArgumentList.Add("--contentRoot");
        startInfo.ArgumentList.Add(isolatedHome);

        foreach (var key in startInfo.Environment.Keys.Where(IsInheritedConfig).ToArray())
            startInfo.Environment.Remove(key);

        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        startInfo.Environment["DOTNET_ENVIRONMENT"] = "Development";
        startInfo.Environment["Logging__LogLevel__Default"] = "Warning";
        startInfo.Environment["FAMILYTREE_OTLP_ENABLED"] = "false";
        startInfo.Environment["FAMILYTREE_PRIVATE_API_ENABLED"] = "true";
        startInfo.Environment["FAMILYTREE_PRIVATE_API_DATA_DIRECTORY"] = dataDir;
        startInfo.Environment["FAMILYTREE_PRIVATE_API_ENCRYPTION_KEY"] = Convert.ToBase64String(encryptionKey);
        startInfo.Environment["FAMILYTREE_PRIVATE_API_IDENTITY_KEY"] = Convert.ToBase64String(identityKey);
        startInfo.Environment["FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE"] = certPath;
        startInfo.Environment["FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE_PASSWORD"] = certPassword;
        startInfo.Environment["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER"] = "google";
        startInfo.Environment["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER"] = Authority;
        startInfo.Environment["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT"] = bootstrapOwnerSubject;
        startInfo.Environment["FAMILYTREE_OIDC_GOOGLE_CLIENT_ID"] = "synthetic-e2e-client";
        startInfo.Environment["FAMILYTREE_OIDC_GOOGLE_CLIENT_SECRET"] = "synthetic-e2e-secret";
        startInfo.Environment["Kestrel__Certificates__Default__Path"] = certPath;
        startInfo.Environment["Kestrel__Certificates__Default__Password"] = certPassword;
        startInfo.Environment["HOME"] = isolatedHome;
        startInfo.Environment["USERPROFILE"] = isolatedHome;
        startInfo.Environment["APPDATA"] = Path.Join(isolatedHome, "AppData", "Roaming");
        startInfo.Environment["LOCALAPPDATA"] = Path.Join(isolatedHome, "AppData", "Local");

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start private FamilyTree.Api process.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        var handler = new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        var client = new HttpClient(handler)
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(10)
        };

        var deadline = DateTime.UtcNow.AddSeconds(25);
        string? lastProbeError = null;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                var exitCode = process.ExitCode;
                var err = await stderrTask;
                var stdout = await stdoutTask;
                client.Dispose();
                handler.Dispose();
                process.Dispose();
                throw new InvalidOperationException(
                    $"Private API exited early (code {exitCode}): {stdout} {err}");
            }
            try
            {
                using var health = await client.GetAsync("/health");
                if (health.StatusCode == HttpStatusCode.OK)
                    return new RunningPrivateApi(process, client, handler, origin);
                lastProbeError = $"HTTP {(int)health.StatusCode}";
            }
            catch (HttpRequestException ex)
            {
                lastProbeError = ex.GetType().Name;
            }
            catch (TaskCanceledException ex) when (!process.HasExited)
            {
                lastProbeError = ex.GetType().Name;
            }
            await Task.Delay(200);
        }

        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
        client.Dispose();
        handler.Dispose();
        process.Dispose();
        throw new TimeoutException(
            $"Private API did not become healthy within 25 seconds (last probe: {lastProbeError ?? "none"}).");
    }

    private static void CreateSyntheticCertificate(string path, string password)
    {
        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest("CN=FamilyTree synthetic E2E",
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
        SetPrivateFilePermissions(path);
    }

    private static void EnsurePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            EnsurePrivateWindowsDirectory(path);
        else
            Directory.CreateDirectory(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void SetPrivateFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
            SetPrivateWindowsFilePermissions(path);
        else
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsDirectory(string path)
    {
        var sid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Current Windows SID unavailable.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(sid);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        var dir = new DirectoryInfo(path);
        dir.Create(security);
        dir.SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static void SetPrivateWindowsFilePermissions(string path)
    {
        var sid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Current Windows SID unavailable.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(sid);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    private static void CopyDirectory(string source, string destination)
    {
        EnsurePrivateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            var target = Path.Join(destination, Path.GetFileName(file));
            File.Copy(file, target, overwrite: true);
            SetPrivateFilePermissions(target);
        }
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static bool IsInheritedConfig(string key)
    {
        foreach (var prefix in new[] { "ASPNETCORE_", "DOTNET_" })
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                key = key[prefix.Length..];
                break;
            }
        return key.StartsWith("FAMILYTREE_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Kestrel", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("URLS", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("HTTP_PORTS", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("HTTPS_PORTS", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("CONTENTROOT", StringComparison.OrdinalIgnoreCase);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"FAIL {message}");
    }

    private sealed record CsrfBundle(string Token, string Cookie);

    private sealed class RunningPrivateApi(
        Process process, HttpClient client, HttpClientHandler handler, string origin) : IDisposable
    {
        public HttpClient Client { get; } = client;
        public string Origin { get; } = origin;

        public void Dispose()
        {
            Client.Dispose();
            handler.Dispose();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            process.Dispose();
        }
    }
}
