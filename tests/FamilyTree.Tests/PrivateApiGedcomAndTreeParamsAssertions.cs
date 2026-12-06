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

                    // Scoped-mode family GEDCOM staging fails closed cleanly (per #141 FailClosedIfScopedFamilyMode)
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{branchPath}/gedcom/authority",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId, canSubmit = true, canReview = false }))
                        == HttpStatusCode.NoContent, "grant GEDCOM authority on scoped family");
                    await AssertEmptyNotFoundAsync(await SendWriteAsync(client, origin, HttpMethod.Post, $"{branchPath}/gedcom/import/proposals",
                        authorCsrf, authorCookie, JsonContent.Create(new { gedcomText = "0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME Fictional /Scoped/\n0 TRLR\n" })),
                        "scoped-mode family GEDCOM staging fails closed cleanly without partial writes");

                    // Clean Family B for GEDCOM preview -> stage -> review -> approve & reject -> export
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
                        0 @F1@ FAM
                        1 HUSB @I1@
                        1 WIFE @I2@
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
                    Guid partnerId;
                    using (var read2 = await SendGetAsync(client, $"{gedcomBranchPath}/gedcom/import/proposals/{approveProposalId:D}", ownerCookie))
                    {
                        var json = await read2.Content.ReadFromJsonAsync<JsonElement>();
                        binding2 = json.GetProperty("payloadBinding").GetString()!;
                        var planDoc = JsonDocument.Parse(json.GetProperty("canonicalPayload").GetString()!).RootElement;
                        partnerId = planDoc.GetProperty("peopleToAdd")[0].GetProperty("personId").GetGuid();
                    }
                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/gedcom/import/proposals/{approveProposalId:D}/review",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { approve = true, payloadBinding = binding2 }))
                        == HttpStatusCode.NoContent, "independent moderator approves proposal 2");

                    Check(await SendWriteStatusAsync(client, origin, HttpMethod.Post, $"{gedcomBranchPath}/people/{partnerId:D}/visibility",
                        ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId, displayName = true }))
                        == HttpStatusCode.NoContent, "grant visibility to imported partner");

                    // Verify approved GEDCOM relationship flows into authorized tree endpoint too
                    using (var gedcomTree = await SendGetAsync(client,
                        $"{gedcomBranchPath}/tree/{existingVisible.Id:D}?above=4&below=4&spouses=true&siblings=true&social=false",
                        authorCookie))
                    {
                        var tree = (await gedcomTree.Content.ReadFromJsonAsync<AuthorizedTreeProjection>())!;
                        Check(gedcomTree.StatusCode == HttpStatusCode.OK &&
                            tree.Nodes.Count == 2 && tree.Edges.Count == 1,
                            "approved GEDCOM relationship appears in authorized tree when endpoints are visible");
                    }

                    using (var gedcomExport = await SendGetAsync(client, $"{gedcomBranchPath}/gedcom/export", authorCookie))
                    {
                        var json = await gedcomExport.Content.ReadFromJsonAsync<JsonElement>();
                        var text = json.GetProperty("gedcomText").GetString()!;
                        Check(gedcomExport.StatusCode == HttpStatusCode.OK &&
                            text.Contains("Fictional Cedar Existing", StringComparison.Ordinal) &&
                            text.Contains("Fictional Cedar Partner", StringComparison.Ordinal) &&
                            text.Contains("FAM", StringComparison.Ordinal),
                            "GEDCOM-imported family exports authorized people and relationships cleanly");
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
