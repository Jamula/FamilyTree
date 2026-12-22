using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FamilyTree.Api;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

internal static class PrivateApiMutationsAndClaimsAssertions
{
    private const string Authority = "https://accounts.google.com";
    private const string OwnerSubject = "synthetic-m2-owner";
    private const string AuthorSubject = "synthetic-m2-author";
    private const string ReviewerSubject = "synthetic-m2-reviewer";
    private const string ClaimantSubject = "synthetic-m2-claimant";
    private const string OutsiderSubject = "synthetic-m2-outsider";

    internal static async Task RunAsync()
    {
        AssertBoundaryAndUnitBranches();
        await AssertDefaultOffFailClosedAsync();
        await AssertPrivateMutationsAndClaimsLifecycleAsync();
        Console.WriteLine("PASS private API scoped mutations, profile claims, security matrix and restart durability");
        await PrivateApiGedcomAndTreeParamsAssertions.RunAsync();
    }

    private static void AssertBoundaryAndUnitBranches()
    {
        // PrivateApiBoundary.IsLoopbackRequest branches
        var noIp = new DefaultHttpContext();
        Check(!PrivateApiBoundary.IsLoopbackRequest(noIp), "null remote IP denied");

        var nonLoopbackIp = new DefaultHttpContext();
        nonLoopbackIp.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        nonLoopbackIp.Request.Host = new HostString("localhost");
        Check(!PrivateApiBoundary.IsLoopbackRequest(nonLoopbackIp), "non-loopback remote IP denied");

        var mappedLoopback = new DefaultHttpContext();
        mappedLoopback.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
        mappedLoopback.Request.Host = new HostString("localhost");
        Check(PrivateApiBoundary.IsLoopbackRequest(mappedLoopback),
            "IPv4-mapped IPv6 loopback with localhost host accepted");

        var mappedNonLoopback = new DefaultHttpContext();
        mappedNonLoopback.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:192.0.2.10");
        mappedNonLoopback.Request.Host = new HostString("localhost");
        Check(!PrivateApiBoundary.IsLoopbackRequest(mappedNonLoopback),
            "IPv4-mapped IPv6 non-loopback denied");

        var nonLoopbackHostIp = new DefaultHttpContext();
        nonLoopbackHostIp.Connection.RemoteIpAddress = IPAddress.Loopback;
        nonLoopbackHostIp.Request.Host = new HostString("192.0.2.10");
        Check(!PrivateApiBoundary.IsLoopbackRequest(nonLoopbackHostIp),
            "non-loopback IP host header denied");

        var loopbackIpHost = new DefaultHttpContext();
        loopbackIpHost.Connection.RemoteIpAddress = IPAddress.Loopback;
        loopbackIpHost.Request.Host = new HostString("127.0.0.1", 5182);
        Check(PrivateApiBoundary.IsLoopbackRequest(loopbackIpHost),
            "loopback IP host accepted");

        // InteractiveOidc OnTokenValidated non-ClaimsIdentity & OnRemoteFailure
        var provider = CreateProvider();
        var oidcOptions = new OpenIdConnectOptions();
        InteractiveOidc.ConfigureProviderOptions(oidcOptions, provider);
        var scheme = new AuthenticationScheme(provider.Scheme, provider.Scheme, typeof(OpenIdConnectHandler));

        var emptyPrincipalContext = new TokenValidatedContext(
            new DefaultHttpContext(), scheme, oidcOptions, new ClaimsPrincipal(), new AuthenticationProperties())
        {
            SecurityToken = new JwtSecurityToken(issuer: Authority)
        };
        oidcOptions.Events.OnTokenValidated(emptyPrincipalContext).GetAwaiter().GetResult();
        Check(emptyPrincipalContext.Result?.Failure is not null,
            "OIDC callback rejects principal without ClaimsIdentity");

        var remoteFailureHttp = new DefaultHttpContext();
        var remoteFailureContext = new RemoteFailureContext(
            remoteFailureHttp, scheme, oidcOptions, new InvalidOperationException("synthetic remote failure"));
        oidcOptions.Events.OnRemoteFailure(remoteFailureContext).GetAwaiter().GetResult();
        Check(remoteFailureContext.Result?.Handled == true &&
            remoteFailureHttp.Response.Headers.Location == "/auth/error",
            "OIDC remote failure redirects cleanly to /auth/error");

        // VerifiedOidcSession extra branches
        var badSubjectIdentity = new ClaimsIdentity([
            new Claim("familytree:trusted:validated", "true"),
            new Claim("familytree:trusted:provider", "google"),
            new Claim("familytree:trusted:issuer", Authority),
            new Claim("familytree:trusted:subject", " padded-subject ")
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        Check(!VerifiedOidcSession.IsVerifiedOidcCookiePrincipal(
            new ClaimsPrincipal(badSubjectIdentity), [provider]),
            "untrimmed subject claim rejected");

        var longSubjectIdentity = new ClaimsIdentity([
            new Claim("familytree:trusted:validated", "true"),
            new Claim("familytree:trusted:provider", "google"),
            new Claim("familytree:trusted:issuer", Authority),
            new Claim("familytree:trusted:subject", new string('x', 257))
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        Check(!VerifiedOidcSession.IsVerifiedOidcCookiePrincipal(
            new ClaimsPrincipal(longSubjectIdentity), [provider]),
            "oversized subject claim rejected");

        var controlSubjectIdentity = new ClaimsIdentity([
            new Claim("familytree:trusted:validated", "true"),
            new Claim("familytree:trusted:provider", "google"),
            new Claim("familytree:trusted:issuer", Authority),
            new Claim("familytree:trusted:subject", "bad\tsubject")
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        Check(!VerifiedOidcSession.IsVerifiedOidcCookiePrincipal(
            new ClaimsPrincipal(controlSubjectIdentity), [provider]),
            "control-char subject claim rejected");

        var unauthPrincipal = new ClaimsPrincipal(new ClaimsIdentity());
        Check(!VerifiedOidcSession.IsVerifiedOidcCookiePrincipal(unauthPrincipal, [provider]),
            "unauthenticated principal rejected");

        // PrivateApiBootstrapOwner branches
        Expect<InvalidOperationException>(() => PrivateApiBootstrapOwner.Read(
            BuildConfig(new()
            {
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER"] = "google",
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER"] = Authority,
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT"] = new string('s', 257)
            }), [provider]), "bootstrap owner rejects oversized subject");
        Expect<InvalidOperationException>(() => PrivateApiBootstrapOwner.Read(
            BuildConfig(new()
            {
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER"] = "google",
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER"] = Authority,
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT"] = "bad\nsubject"
            }), [provider]), "bootstrap owner rejects control chars");
        Expect<InvalidOperationException>(() => PrivateApiBootstrapOwner.Read(
            BuildConfig(new()
            {
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER"] = "google",
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER"] = Authority,
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT"] = " untrimmed "
            }), [provider]), "bootstrap owner rejects untrimmed subject");
        Expect<InvalidOperationException>(() => PrivateApiBootstrapOwner.Read(
            BuildConfig(new()
            {
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER"] = "google",
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER"] = "https://other.example",
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT"] = "valid-sub"
            }), [provider]), "bootstrap owner rejects non-matching issuer");
        var owner = PrivateApiBootstrapOwner.Read(
            BuildConfig(new()
            {
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER"] = "google",
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER"] = Authority,
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT"] = OwnerSubject
            }), [provider]);
        Check(owner.Authorizes(("google", Authority, OwnerSubject)) &&
            !owner.Authorizes(("microsoft", Authority, OwnerSubject)) &&
            !owner.Authorizes(("google", "https://other.example", OwnerSubject)) &&
            !owner.Authorizes(("google", Authority, AuthorSubject)),
            "bootstrap owner authorizes exact triple only");

        // HasSameOrigin edge branches
        Check(!HasSameOriginFor("https://127.0.0.1:5001", "not-a-uri"), "invalid origin rejected");
        Check(!HasSameOriginFor("https://127.0.0.1:5001", "https://user@127.0.0.1:5001"), "userinfo origin rejected");
        Check(!HasSameOriginFor("https://127.0.0.1:5001", "https://127.0.0.1:5001?q=1"), "query origin rejected");
        Check(!HasSameOriginFor("https://127.0.0.1:5001", "https://127.0.0.1:5001#frag"), "fragment origin rejected");
        Check(!HasSameOriginFor("https://127.0.0.1:5001", "http://127.0.0.1:5001"), "scheme mismatch origin rejected");
        Check(HasSameOriginFor("https://127.0.0.1:5001", "https://127.0.0.1:5001"), "exact origin accepted");

        // Enum parser edge branches
        Check(!PrivateApiEndpoints.TryParseEnumName<RelationKind>(null, out _) &&
            !PrivateApiEndpoints.TryParseEnumName<RelationKind>("0", out _) &&
            !PrivateApiEndpoints.TryParseEnumName<RelationKind>("999", out _) &&
            !PrivateApiEndpoints.TryParseEnumName<RelationKind>("Parent,Spouse", out _) &&
            !PrivateApiEndpoints.TryParseEnumName<RelationKind>("NotAKind", out _) &&
            PrivateApiEndpoints.TryParseEnumName<RelationKind>("parent", out var parsedKind) &&
            parsedKind == RelationKind.Parent,
            "enum name parser accepts exact defined letter names only");

        // Constructor null-argument guards on ProfileClaimService & VerifiedFamilyMembership
        var tempDir = Path.Join(Path.GetTempPath(), "familytree-ctor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Join(tempDir, "ctor.sqlite");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var store = new SqliteFamilyStore(dbPath, key);
            using var registry = new SqlitePrincipalRegistry(dbPath, key);
            Expect<ArgumentNullException>(() => _ = new VerifiedFamilyMembership(null!, store, [provider]),
                "null registry rejected");
            Expect<ArgumentNullException>(() => _ = new VerifiedFamilyMembership(registry, null!, [provider]),
                "null family store rejected");
            Expect<ArgumentNullException>(() => _ = new VerifiedFamilyMembership(registry, store, null!),
                "null providers rejected");
            var membership = new VerifiedFamilyMembership(registry, store, [provider]);
            Expect<ArgumentNullException>(() => _ = new ProfileClaimService(null!, store),
                "null membership in ProfileClaimService rejected");
            Expect<ArgumentNullException>(() => _ = new ProfileClaimService(membership, null!),
                "null store in ProfileClaimService rejected");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(tempDir, recursive: true);
        }

        // TryReadJsonAsync chunked/unknown-length oversized body guard
        var oversizedContext = new DefaultHttpContext();
        oversizedContext.Request.Body = new MemoryStream(
            Encoding.UTF8.GetBytes("{\"displayName\":\"" + new string('x', 17000) + "\"}"));
        Check(PrivateApiEndpoints.TryReadJsonAsync<PrivateApiMutationEndpoints.ProposePersonRequest>(
                oversizedContext).GetAwaiter().GetResult() is null,
            "streaming JSON bodies over 16 KiB without Content-Length are rejected");

        // Disabled DI singletons fail closed
        var disabledBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        disabledBuilder.Configuration.Sources.Clear();
        Check(!PrivateApiComposition.Configure(disabledBuilder, []),
            "private API stays disabled by default");
        using (var sp = disabledBuilder.Services.BuildServiceProvider())
        {
            Expect<InvalidOperationException>(() => sp.GetRequiredService<SqliteFamilyStore>(),
                "disabled family store fails closed");
            Expect<InvalidOperationException>(() => sp.GetRequiredService<SqliteGraphGrantStore>(),
                "disabled graph grant store fails closed");
            Expect<InvalidOperationException>(() => sp.GetRequiredService<ProfileClaimService>(),
                "disabled profile claim service fails closed");
            Expect<InvalidOperationException>(() => sp.GetRequiredService<PrivateApiBootstrapOwner>(),
                "disabled bootstrap owner fails closed");
        }
    }

    private static async Task AssertDefaultOffFailClosedAsync()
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
        using var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false
        }) { BaseAddress = new Uri(address) };

        using (var capabilities = await client.GetAsync("/api/v1/capabilities"))
        {
            var json = await capabilities.Content.ReadFromJsonAsync<JsonElement>();
            Check(capabilities.StatusCode == HttpStatusCode.OK &&
                !json.GetProperty("publicFamilyRecords").GetBoolean() &&
                !json.GetProperty("privateApi").GetBoolean() &&
                json.GetProperty("membershipActions").GetArrayLength() == 0 &&
                json.GetProperty("mutationCapabilities").GetArrayLength() == 0 &&
                json.GetProperty("profileClaimCapabilities").GetArrayLength() == 0,
                "default-off capabilities advertise no private mutations, membership actions, or claims");
        }

        var fam = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var item = Guid.NewGuid();
        var routes = new (HttpMethod Method, string Path)[]
        {
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/permissions/people"),
            (HttpMethod.Delete, $"/api/v1/families/{fam:D}/branches/{branch:D}/permissions/people/{item:D}/CreatePerson"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/people/proposals"),
            (HttpMethod.Get, $"/api/v1/families/{fam:D}/branches/{branch:D}/people/proposals"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/people/proposals/{item:D}/review"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/people/proposals/{item:D}/quarantine"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/people/proposals/{item:D}/undo"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/permissions/relationships"),
            (HttpMethod.Delete, $"/api/v1/families/{fam:D}/branches/{branch:D}/permissions/relationships/{item:D}/Propose"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/proposals"),
            (HttpMethod.Get, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/proposals"),
            (HttpMethod.Get, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/approved"),
            (HttpMethod.Get, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/quarantine"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/proposals/{item:D}/review"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/proposals/{item:D}/quarantine"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/proposals/{item:D}/undo"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/{item:D}/visibility"),
            (HttpMethod.Delete, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/{item:D}/visibility/{item:D}"),
            (HttpMethod.Get, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships"),
            (HttpMethod.Get, $"/api/v1/families/{fam:D}/branches/{branch:D}/relationships/{item:D}"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/profile-claims"),
            (HttpMethod.Get, $"/api/v1/families/{fam:D}/profile-claims"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/profile-claims/{item:D}/review"),
            (HttpMethod.Post, $"/api/v1/families/{fam:D}/profile-claims/{item:D}/withdraw"),
            (HttpMethod.Get, $"/api/v1/families/{fam:D}/profile-claims/{item:D}/audit")
        };

        foreach (var (method, path) in routes)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.TryAddWithoutValidation("Cookie", "__Host-FamilyTreeSession=forged");
            request.Headers.TryAddWithoutValidation("X-Forwarded-User", "administrator");
            if (method == HttpMethod.Post)
                request.Content = new StringContent("{\"approve\":true}", Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.NotImplemented &&
                response.Content.Headers.ContentLength == 0 &&
                await response.Content.ReadAsStringAsync() == "" &&
                response.Headers.CacheControl?.NoStore == true &&
                response.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) &&
                nosniff.Contains("nosniff", StringComparer.Ordinal),
                $"default-off mode must return empty 501 for {method} {path}");
        }

        await app.StopAsync();
    }

    private static async Task AssertPrivateMutationsAndClaimsLifecycleAsync()
    {
        var directory = Path.Join(Path.GetTempPath(), "familytree-m2-api-" + Guid.NewGuid().ToString("N"));
        PrivateApiComposition.EnsurePrivateDirectory(directory);
        var encryptionKey = RandomNumberGenerator.GetBytes(32);
        var identityKey = RandomNumberGenerator.GetBytes(32);
        var certificatePassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var certificatePath = Path.Join(directory, "data-protection.pfx");
        var databasePath = Path.Join(directory, "familytree.sqlite");
        var provider = CreateProvider();
        var branchId = Guid.Parse("00000000-0000-0000-0000-000000000010");
        var otherBranchId = Guid.Parse("00000000-0000-0000-0000-000000000020");

        try
        {
            CreateSyntheticCertificate(certificatePath, certificatePassword);

            // Start host #1 on a fresh directory (databasePath does NOT exist yet).
            await using var host1 = await StartPrivateHostAsync(
                directory, certificatePath, certificatePassword, encryptionKey, identityKey);
            var client = host1.HttpsClient;

            // Verify capabilities over HTTPS loopback vs HTTP loopback
            using (var capHttps = await client.GetAsync("/api/v1/capabilities"))
            {
                var json = await capHttps.Content.ReadFromJsonAsync<JsonElement>();
                var membershipActions = json.GetProperty("membershipActions")
                    .EnumerateArray().Select(x => x.GetString()).ToHashSet();
                var mutationCapabilities = json.GetProperty("mutationCapabilities")
                    .EnumerateArray().Select(x => x.GetString()).ToHashSet();
                var claimCapabilities = json.GetProperty("profileClaimCapabilities")
                    .EnumerateArray().Select(x => x.GetString()).ToHashSet();
                Check(capHttps.StatusCode == HttpStatusCode.OK &&
                    capHttps.Headers.CacheControl?.NoStore == true &&
                    !json.GetProperty("publicFamilyRecords").GetBoolean() &&
                    json.GetProperty("privateApi").GetBoolean() &&
                    json.GetProperty("authorization").GetString() == "local-loopback-oidc-cookie" &&
                    membershipActions.SetEquals(["invite", "accept", "decline-invitation", "approve",
                        "decline-member", "pause", "resume", "leave", "revoke", "promote"]) &&
                    mutationCapabilities.Contains("scoped-person-propose") &&
                    mutationCapabilities.Contains("scoped-relationship-undo") &&
                    mutationCapabilities.Contains("scoped-relationship-visibility") &&
                    claimCapabilities.SetEquals(["propose", "list-pending", "review", "withdraw", "audit"]),
                    "HTTPS loopback capabilities accurately advertise enabled private routes");
            }
            using (var capHttp = await host1.HttpClient.GetAsync("/api/v1/capabilities"))
            {
                var json = await capHttp.Content.ReadFromJsonAsync<JsonElement>();
                Check(capHttp.StatusCode == HttpStatusCode.OK &&
                    !json.GetProperty("privateApi").GetBoolean() &&
                    json.GetProperty("membershipActions").GetArrayLength() == 0 &&
                    json.GetProperty("mutationCapabilities").GetArrayLength() == 0 &&
                    json.GetProperty("profileClaimCapabilities").GetArrayLength() == 0,
                    "HTTP capabilities never advertise private actions");
            }

            // Issue signed session cookies (including an expired cookie and unregistered cookie)
            var ownerCookie = await CreateCookieAsync(host1.App, provider, OwnerSubject);
            var authorCookie = await CreateCookieAsync(host1.App, provider, AuthorSubject);
            var reviewerCookie = await CreateCookieAsync(host1.App, provider, ReviewerSubject);
            var claimantCookie = await CreateCookieAsync(host1.App, provider, ClaimantSubject);
            var outsiderCookie = await CreateCookieAsync(host1.App, provider, OutsiderSubject);
            var unregisteredCookie = await CreateCookieAsync(host1.App, provider, "synthetic-unregistered-m2");
            var expiredCookie = await CreateCookieAsync(
                host1.App, provider, OwnerSubject, DateTimeOffset.UtcNow.AddMinutes(-5));

            // Verify /auth/session succeeds for a verified cookie
            using (var authSession = await GetWithCookieAsync(client, "/auth/session", ownerCookie))
            {
                var json = await authSession.Content.ReadFromJsonAsync<JsonElement>();
                Check(authSession.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("authenticated").GetBoolean() &&
                    !json.GetProperty("familyAccess").GetBoolean(),
                    "verified cookie authenticates /auth/session without implying family access");
            }

            // Cover unauthenticated/unregistered read denials on existing private routes
            foreach (var readPath in new[]
            {
                "/api/v1/families",
                $"/api/v1/families/{Guid.NewGuid():D}/branches",
                $"/api/v1/families/{Guid.NewGuid():D}/members",
                $"/api/v1/families/{Guid.NewGuid():D}/branches/{branchId:D}/search?q=Synthetic",
                $"/api/v1/families/{Guid.NewGuid():D}/branches/{branchId:D}/tree/{Guid.NewGuid():D}"
            })
            {
                await AssertEmptyNotFoundAsync(await GetWithCookieAsync(client, readPath, unregisteredCookie),
                    $"unregistered GET denied on {readPath}");
            }

            // Register all 5 principals & bootstrap family
            var ownerCsrf = await GetCsrfAsync(client, ownerCookie);
            var authorCsrf = await GetCsrfAsync(client, authorCookie);
            var reviewerCsrf = await GetCsrfAsync(client, reviewerCookie);
            var claimantCsrf = await GetCsrfAsync(client, claimantCookie);
            var outsiderCsrf = await GetCsrfAsync(client, outsiderCookie);
            var unregisteredCsrf = await GetCsrfAsync(client, unregisteredCookie);

            var ownerId = await RegisterPrincipalAsync(client, ownerCsrf, ownerCookie);
            var authorId = await RegisterPrincipalAsync(client, authorCsrf, authorCookie);
            var reviewerId = await RegisterPrincipalAsync(client, reviewerCsrf, reviewerCookie);
            var claimantId = await RegisterPrincipalAsync(client, claimantCsrf, claimantCookie);
            var outsiderId = await RegisterPrincipalAsync(client, outsiderCsrf, outsiderCookie);

            Guid familyId;
            using (var boot = await SendWriteAsync(client, HttpMethod.Post, "/api/v1/admin/bootstrap",
                ownerCsrf, ownerCookie))
            {
                Check(boot.StatusCode == HttpStatusCode.OK, "owner bootstraps family");
                familyId = (await boot.Content.ReadFromJsonAsync<JsonElement>())
                    .GetProperty("familyId").GetGuid();
            }

            // Malformed invitation body returns empty 404 (not 400!)
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"/api/v1/families/{familyId:D}/invitations",
                    ownerCsrf, ownerCookie, new StringContent("{bad-json", Encoding.UTF8, "application/json")),
                "malformed invitation JSON normalized to empty 404");

            // Onboard author, reviewer, and claimant into familyId
            await InviteAcceptApproveAsync(client, familyId, ownerCsrf, ownerCookie, authorId, authorCsrf, authorCookie);
            await InviteAcceptApproveAsync(client, familyId, ownerCsrf, ownerCookie, reviewerId, reviewerCsrf, reviewerCookie);
            await InviteAcceptApproveAsync(client, familyId, ownerCsrf, ownerCookie, claimantId, claimantCsrf, claimantCookie);

            // Create a second independent family for outsider to verify cross-family isolation
            var otherFamilyId = Guid.NewGuid();
            host1.App.Services.GetRequiredService<SqliteFamilyStore>()
                .CreateFictionalFamily(otherFamilyId, outsiderId);

            // Cover unknown tree center -> 404
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client,
                    $"/api/v1/families/{familyId:D}/branches/{branchId:D}/tree/{Guid.NewGuid():D}",
                    ownerCookie),
                "unknown tree center returns empty 404");

            var branchPath = $"/api/v1/families/{familyId:D}/branches/{branchId:D}";
            var otherBranchPath = $"/api/v1/families/{familyId:D}/branches/{otherBranchId:D}";
            var otherFamilyBranchPath = $"/api/v1/families/{otherFamilyId:D}/branches/{branchId:D}";

            // ========================
            // 1. SCOPED PERSON MUTATIONS
            // ========================
            // Non-admin cannot grant permissions
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/permissions/people",
                    authorCsrf, authorCookie,
                    JsonContent.Create(new { recipientPrincipalId = authorId, permission = "CreatePerson" })),
                "non-admin cannot grant scoped person permission");

            // Invalid enum name / malformed JSON rejected with empty 404
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/permissions/people",
                    ownerCsrf, ownerCookie,
                    JsonContent.Create(new { recipientPrincipalId = authorId, permission = "999" })),
                "numeric enum value rejected on scoped person permission grant");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Delete,
                    $"{branchPath}/permissions/people/{authorId:D}/NotAPermission",
                    ownerCsrf, ownerCookie),
                "invalid enum name rejected on scoped person permission revoke");

            // Admin grants CreatePerson to author, ReviewPerson + UndoPerson to reviewer & owner
            Check((await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/permissions/people",
                ownerCsrf, ownerCookie,
                JsonContent.Create(new { recipientPrincipalId = authorId, permission = "CreatePerson" })))
                .StatusCode == HttpStatusCode.NoContent, "admin grants CreatePerson");
            foreach (var (recipient, perm) in new[]
            {
                (reviewerId, "ReviewPerson"), (reviewerId, "UndoPerson"),
                (ownerId, "ReviewPerson"), (ownerId, "UndoPerson"),
                (authorId, "ReviewPerson"), (authorId, "UndoPerson")
            })
            {
                using var resp = await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/permissions/people",
                    ownerCsrf, ownerCookie,
                    JsonContent.Create(new { recipientPrincipalId = recipient, permission = perm }));
                Check(resp.StatusCode == HttpStatusCode.NoContent, $"admin grants {perm}");
            }

            // Author proposes Person 1, Person 2, Person 3 (for undo across restart), Person 4 (for reject), Person 5 (for quarantine)
            var personProposal1 = await ProposeScopedPersonAsync(client, branchPath, authorCsrf, authorCookie, "Synthetic Scoped Alpha", true);
            var personProposal2 = await ProposeScopedPersonAsync(client, branchPath, authorCsrf, authorCookie, "Synthetic Scoped Beta", false);
            var personProposalUndo = await ProposeScopedPersonAsync(client, branchPath, authorCsrf, authorCookie, "Synthetic Scoped Undoable", true);
            var personProposalReject = await ProposeScopedPersonAsync(client, branchPath, authorCsrf, authorCookie, "Synthetic Scoped Rejected", true);
            var personProposalQuarantine = await ProposeScopedPersonAsync(client, branchPath, authorCsrf, authorCookie, "Synthetic Scoped Corrupt", true);

            // Author cannot propose in ungranted branch or with blank name or oversized body
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{otherBranchPath}/people/proposals",
                    authorCsrf, authorCookie, JsonContent.Create(new { displayName = "Synthetic Wrong Branch" })),
                "proposal denied in ungranted branch");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/people/proposals",
                    authorCsrf, authorCookie, JsonContent.Create(new { displayName = "   " })),
                "blank displayName denied");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/people/proposals",
                    authorCsrf, authorCookie, new StringContent("{\"displayName\":\"" + new string('a', 20000) + "\"}", Encoding.UTF8, "application/json")),
                "oversized JSON body denied");

            // Self-approval denied on person proposal; author's review queue excludes own proposals
            using (var selfList = await GetWithCookieAsync(client, $"{branchPath}/people/proposals", authorCookie))
            {
                var json = await selfList.Content.ReadFromJsonAsync<JsonElement>();
                Check(selfList.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("entries").GetArrayLength() == 0,
                    "author review queue never lists own proposals");
            }
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post,
                    $"{branchPath}/people/proposals/{personProposal1:D}/review",
                    authorCsrf, authorCookie, JsonContent.Create(new { approve = true })),
                "self-approval denied on scoped person proposal");
            // Empty {} and malformed review bodies must NOT default approve=false!
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post,
                    $"{branchPath}/people/proposals/{personProposal1:D}/review",
                    reviewerCsrf, reviewerCookie, new StringContent("{}", Encoding.UTF8, "application/json")),
                "missing approve field rejected instead of defaulting to reject");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post,
                    $"{branchPath}/people/proposals/{personProposal1:D}/review",
                    reviewerCsrf, reviewerCookie, new StringContent("{bad", Encoding.UTF8, "application/json")),
                "malformed JSON rejected on person proposal review");
            // Unregistered/anonymous GET denied cleanly via ExecuteReadAsync
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/people/proposals", unregisteredCookie),
                "unregistered GET denied on pending person proposals");

            // Reviewer lists pending people & extracts person IDs
            Guid person1Id, person2Id;
            using (var listResp = await GetWithCookieAsync(client, $"{branchPath}/people/proposals", reviewerCookie))
            {
                var json = await listResp.Content.ReadFromJsonAsync<JsonElement>();
                Check(listResp.StatusCode == HttpStatusCode.OK &&
                    listResp.Headers.CacheControl?.NoStore == true,
                    "reviewer lists pending scoped person proposals with no-store");
                var entries = json.GetProperty("entries").EnumerateArray().ToList();
                Check(entries.Count == 5, "all 5 pending person proposals listed for independent reviewer");
                person1Id = entries.Single(e => e.GetProperty("proposalId").GetGuid() == personProposal1)
                    .GetProperty("personId").GetGuid();
                person2Id = entries.Single(e => e.GetProperty("proposalId").GetGuid() == personProposal2)
                    .GetProperty("personId").GetGuid();
            }

            // Invalid ?after query param rejected cleanly; valid ?after paginates
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/people/proposals?after=not-a-guid", reviewerCookie),
                "malformed after cursor rejected");
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/people/proposals?after={Guid.Empty:D}", reviewerCookie),
                "empty guid cursor rejected");
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/people/proposals?after={personProposal1:D}&after={personProposal2:D}", reviewerCookie),
                "duplicate after cursor rejected");
            using (var paged = await GetWithCookieAsync(client,
                $"{branchPath}/people/proposals?after={personProposal1:D}", reviewerCookie))
                Check(paged.StatusCode == HttpStatusCode.OK, "valid after cursor accepted");

            // Reviewer approves person 1, person 2, personUndo; rejects personReject
            foreach (var (proposalId, approve) in new[]
            {
                (personProposal1, true), (personProposal2, true),
                (personProposalUndo, true), (personProposalReject, false)
            })
            {
                using var resp = await SendWriteAsync(client, HttpMethod.Post,
                    $"{branchPath}/people/proposals/{proposalId:D}/review",
                    reviewerCsrf, reviewerCookie, JsonContent.Create(new { approve }));
                Check(resp.StatusCode == HttpStatusCode.NoContent,
                    $"independent reviewer {(approve ? "approves" : "rejects")} scoped person");
            }

            // Corrupt personProposalQuarantine payload in SQLite, verify quarantine listing & quarantine endpoint
            CorruptTableColumn(databasePath, "scoped_person_proposals", "payload", personProposalQuarantine);
            using (var quarantineList = await GetWithCookieAsync(client, $"{branchPath}/people/proposals", reviewerCookie))
            {
                var json = await quarantineList.Content.ReadFromJsonAsync<JsonElement>();
                Check(quarantineList.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("quarantineIds").EnumerateArray()
                        .Any(id => id.GetGuid() == personProposalQuarantine),
                    "corrupted person proposal appears in quarantineIds");
            }
            using (var quarantined = await SendWriteAsync(client, HttpMethod.Post,
                $"{branchPath}/people/proposals/{personProposalQuarantine:D}/quarantine",
                reviewerCsrf, reviewerCookie))
                Check(quarantined.StatusCode == HttpStatusCode.NoContent,
                    "independent reviewer quarantines corrupted person proposal");

            // Grant person_visibility & display_name_visibility for person1Id & person2Id in branchId
            var graphGrants = host1.App.Services.GetRequiredService<SqliteGraphGrantStore>();
            foreach (var recipient in new[] { ownerId, authorId, reviewerId })
            {
                graphGrants.GrantPerson(familyId, branchId, ownerId, recipient, person1Id);
                graphGrants.GrantDisplayName(familyId, branchId, ownerId, recipient, person1Id);
                graphGrants.GrantPerson(familyId, branchId, ownerId, recipient, person2Id);
                graphGrants.GrantDisplayName(familyId, branchId, ownerId, recipient, person2Id);
            }

            // ========================
            // 2. SCOPED RELATIONSHIP MUTATIONS & VISIBILITY
            // ========================
            // Invalid enum rejected
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/permissions/relationships",
                    ownerCsrf, ownerCookie,
                    JsonContent.Create(new { recipientPrincipalId = authorId, permission = "BadPerm" })),
                "invalid relationship permission rejected");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Delete,
                    $"{branchPath}/permissions/relationships/{authorId:D}/BadPerm",
                    ownerCsrf, ownerCookie),
                "invalid relationship permission revoke rejected");

            // Grant scoped relationship permissions
            foreach (var (recipient, perm) in new[]
            {
                (authorId, "Propose"), (authorId, "Review"), (authorId, "Undo"),
                (reviewerId, "Review"), (reviewerId, "Undo"),
                (ownerId, "Review"), (ownerId, "Undo")
            })
            {
                using var resp = await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/permissions/relationships",
                    ownerCsrf, ownerCookie,
                    JsonContent.Create(new { recipientPrincipalId = recipient, permission = perm }));
                Check(resp.StatusCode == HttpStatusCode.NoContent, $"admin grants relationship {perm}");
            }

            // Propose relationship 1 (approve + visibility + restart undo), relationship 2 (reject), relationship 3 (quarantine)
            var relProposal1 = await ProposeScopedRelationshipAsync(client, branchPath, authorCsrf, authorCookie,
                person1Id, person2Id, "Parent", "Genealogical", "Synthetic Ledger 1920", null,
                new DateOnly(1920, 1, 1), new DateOnly(1990, 12, 31));
            var relProposalReject = await ProposeScopedRelationshipAsync(client, branchPath, authorCsrf, authorCookie,
                person1Id, person2Id, "Friend", "Social", "Synthetic Letter 1955", "Childhood friend", null, null);
            var relProposalQuarantine = await ProposeScopedRelationshipAsync(client, branchPath, authorCsrf, authorCookie,
                person1Id, person2Id, "Neighbor", "Social", "Synthetic Directory 1960", null, null, null);

            // Malformed relationship proposal denied
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/relationships/proposals",
                    authorCsrf, authorCookie, JsonContent.Create(new
                    {
                        fromPersonId = person1Id, toPersonId = person2Id,
                        kind = "NotAKind", category = "Genealogical", citation = "Synthetic"
                    })),
                "invalid relationship kind denied");

            // Self-approval denied on relationship proposal
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post,
                    $"{branchPath}/relationships/proposals/{relProposal1:D}/review",
                    authorCsrf, authorCookie, JsonContent.Create(new { approve = true })),
                "self-approval denied on scoped relationship proposal");
            // Missing approve field or malformed JSON denied
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post,
                    $"{branchPath}/relationships/proposals/{relProposal1:D}/review",
                    reviewerCsrf, reviewerCookie, new StringContent("{}", Encoding.UTF8, "application/json")),
                "empty review body denied on relationship proposal");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post,
                    $"{branchPath}/relationships/proposals/{relProposal1:D}/review",
                    reviewerCsrf, reviewerCookie, new StringContent("{bad", Encoding.UTF8, "application/json")),
                "malformed JSON denied on relationship proposal review");

            // Reviewer lists pending relationships, invalid cursor rejected
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/relationships/proposals?after=bad", reviewerCookie),
                "malformed after cursor rejected on pending relationships");
            using (var pendingRel = await GetWithCookieAsync(client, $"{branchPath}/relationships/proposals", reviewerCookie))
            {
                var json = await pendingRel.Content.ReadFromJsonAsync<JsonElement>();
                Check(pendingRel.StatusCode == HttpStatusCode.OK &&
                    pendingRel.Headers.CacheControl?.NoStore == true &&
                    json.GetProperty("entries").GetArrayLength() == 3,
                    "independent reviewer sees all 3 pending relationship proposals");
            }

            // Approve relProposal1, reject relProposalReject
            Check((await SendWriteAsync(client, HttpMethod.Post,
                $"{branchPath}/relationships/proposals/{relProposal1:D}/review",
                reviewerCsrf, reviewerCookie, JsonContent.Create(new { approve = true })))
                .StatusCode == HttpStatusCode.NoContent, "reviewer approves relationship 1");
            Check((await SendWriteAsync(client, HttpMethod.Post,
                $"{branchPath}/relationships/proposals/{relProposalReject:D}/review",
                reviewerCsrf, reviewerCookie, JsonContent.Create(new { approve = false })))
                .StatusCode == HttpStatusCode.NoContent, "reviewer rejects relationship 2");

            // Corrupt relProposalQuarantine payload -> verify quarantine list + pending unreadable + quarantine action
            CorruptTableColumn(databasePath, "scoped_relationship_proposals", "payload", relProposalQuarantine);
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/relationships/quarantine?after=bad", reviewerCookie),
                "malformed after cursor rejected on relationship quarantine list");
            using (var qList = await GetWithCookieAsync(client, $"{branchPath}/relationships/quarantine", reviewerCookie))
            {
                var json = await qList.Content.ReadFromJsonAsync<JsonElement>();
                Check(qList.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("proposalIds").EnumerateArray().Any(x => x.GetGuid() == relProposalQuarantine),
                    "corrupted relationship appears in quarantine candidates");
            }
            using (var pendingWithCorrupt = await GetWithCookieAsync(client, $"{branchPath}/relationships/proposals", reviewerCookie))
            {
                var json = await pendingWithCorrupt.Content.ReadFromJsonAsync<JsonElement>();
                Check(pendingWithCorrupt.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("entries").EnumerateArray()
                        .Any(e => e.GetProperty("proposalId").GetGuid() == relProposalQuarantine &&
                                  e.GetProperty("contentUnreadable").GetBoolean()),
                    "corrupted relationship is marked contentUnreadable without leaking content");
            }
            Check((await SendWriteAsync(client, HttpMethod.Post,
                $"{branchPath}/relationships/proposals/{relProposalQuarantine:D}/quarantine",
                reviewerCsrf, reviewerCookie)).StatusCode == HttpStatusCode.NoContent,
                "reviewer quarantines corrupted relationship");

            // List approved relationships for undo & extract relationshipId
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/relationships/approved?after=bad", reviewerCookie),
                "malformed after cursor rejected on approved relationships");
            Guid relationship1Id;
            using (var approvedList = await GetWithCookieAsync(client, $"{branchPath}/relationships/approved", reviewerCookie))
            {
                var json = await approvedList.Content.ReadFromJsonAsync<JsonElement>();
                var entry = json.GetProperty("entries").EnumerateArray().Single();
                relationship1Id = entry.GetProperty("provenance").GetProperty("relationshipId").GetGuid();
                Check(approvedList.StatusCode == HttpStatusCode.OK &&
                    entry.GetProperty("proposalId").GetGuid() == relProposal1 &&
                    entry.GetProperty("provenance").GetProperty("kind").GetString() == "Parent",
                    "approved relationships list returns authenticated provenance");
            }

            // Before visibility grant: author cannot read relationship1Id
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/relationships/{relationship1Id:D}", authorCookie),
                "ungranted approved relationship is hidden with empty 404");
            using (var emptyVisList = await GetWithCookieAsync(client, $"{branchPath}/relationships", authorCookie))
            {
                var json = await emptyVisList.Content.ReadFromJsonAsync<JsonElement>();
                Check(emptyVisList.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("entries").GetArrayLength() == 0,
                    "relationship list excludes ungranted publications");
            }

            // Admin grants relationship visibility to author (malformed body -> 404; valid -> 204)
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post,
                    $"{branchPath}/relationships/{relationship1Id:D}/visibility",
                    ownerCsrf, ownerCookie, new StringContent("", Encoding.UTF8, "application/json")),
                "empty visibility grant body returns 404");
            Check((await SendWriteAsync(client, HttpMethod.Post,
                $"{branchPath}/relationships/{relationship1Id:D}/visibility",
                ownerCsrf, ownerCookie, JsonContent.Create(new { recipientPrincipalId = authorId })))
                .StatusCode == HttpStatusCode.NoContent, "admin grants relationship visibility");

            // Author reads granted relationship (single & list)
            using (var relRead = await GetWithCookieAsync(client, $"{branchPath}/relationships/{relationship1Id:D}", authorCookie))
            {
                var json = await relRead.Content.ReadFromJsonAsync<JsonElement>();
                Check(relRead.StatusCode == HttpStatusCode.OK &&
                    relRead.Headers.CacheControl?.NoStore == true &&
                    json.GetProperty("relationshipId").GetGuid() == relationship1Id &&
                    json.GetProperty("citation").GetString() == "Synthetic Ledger 1920",
                    "granted viewer reads scoped relationship provenance");
            }
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/relationships?after=bad", authorCookie),
                "malformed after cursor rejected on visible relationships");
            using (var relList = await GetWithCookieAsync(client, $"{branchPath}/relationships", authorCookie))
            {
                var json = await relList.Content.ReadFromJsonAsync<JsonElement>();
                Check(relList.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("entries").GetArrayLength() == 1,
                    "visible relationships list returns granted publication");
            }

            // Admin revokes relationship visibility -> immediate denial
            Check((await SendWriteAsync(client, HttpMethod.Delete,
                $"{branchPath}/relationships/{relationship1Id:D}/visibility/{authorId:D}",
                ownerCsrf, ownerCookie)).StatusCode == HttpStatusCode.NoContent,
                "admin revokes relationship visibility");
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/relationships/{relationship1Id:D}", authorCookie),
                "revoked relationship visibility denies read immediately");

            // ========================
            // 3. PROFILE CLAIMS (#110 / #112 HTTP + INTEGRATED person_visibility DB)
            // ========================
            var claimsPath = $"/api/v1/families/{familyId:D}/profile-claims";

            // Claimant without person_visibility denied (verifies integrated person_visibility table!)
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, claimsPath, claimantCsrf, claimantCookie,
                    JsonContent.Create(new { branchId, personId = person1Id })),
                "profile claim denied without person_visibility grant");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, claimsPath, claimantCsrf, claimantCookie,
                    new StringContent("{broken", Encoding.UTF8, "application/json")),
                "malformed profile claim body returns empty 404");

            // Grant person_visibility for person1Id to claimant
            graphGrants.GrantPerson(familyId, branchId, ownerId, claimantId, person1Id);

            // Claimant proposes claim (including spoofed principalId that MUST be ignored!)
            Guid claim1Id;
            using (var claimResp = await SendWriteAsync(client, HttpMethod.Post, claimsPath,
                claimantCsrf, claimantCookie,
                JsonContent.Create(new { branchId, personId = person1Id, principalId = ownerId })))
            {
                var json = await claimResp.Content.ReadFromJsonAsync<JsonElement>();
                claim1Id = json.GetProperty("id").GetGuid();
                Check(claimResp.StatusCode == HttpStatusCode.OK &&
                    claimResp.Headers.CacheControl?.NoStore == true &&
                    json.GetProperty("principalId").GetGuid() == claimantId &&
                    json.GetProperty("state").GetString() == "Pending",
                    "profile claim binds to verified cookie principal and ignores caller-supplied principalId");
            }

            // 1:1 uniqueness: another member cannot claim person1Id while pending; claimant cannot claim person2Id
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, claimsPath, authorCsrf, authorCookie,
                    JsonContent.Create(new { branchId, personId = person1Id })),
                "duplicate active claim on same person denied");
            graphGrants.GrantPerson(familyId, branchId, ownerId, claimantId, person2Id);
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, claimsPath, claimantCsrf, claimantCookie,
                    JsonContent.Create(new { branchId, personId = person2Id })),
                "second active claim by same principal denied");

            // Non-owner cannot withdraw claimant's claim; claimant can withdraw own claim
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{claimsPath}/{claim1Id:D}/withdraw",
                    authorCsrf, authorCookie),
                "other member cannot withdraw someone else's profile claim");
            using (var withdrawResp = await SendWriteAsync(client, HttpMethod.Post,
                $"{claimsPath}/{claim1Id:D}/withdraw", claimantCsrf, claimantCookie))
            {
                var json = await withdrawResp.Content.ReadFromJsonAsync<JsonElement>();
                Check(withdrawResp.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("state").GetString() == "Withdrawn",
                    "claimant withdraws pending profile claim");
            }

            // Audit reflects propose + withdraw; non-admin cannot read audit
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{claimsPath}/{claim1Id:D}/audit", claimantCookie),
                "non-admin cannot read profile claim audit");
            using (var auditResp = await GetWithCookieAsync(client, $"{claimsPath}/{claim1Id:D}/audit", ownerCookie))
            {
                var entries = (await auditResp.Content.ReadFromJsonAsync<JsonElement>())
                    .EnumerateArray().Select(e => e.GetProperty("action").GetString()).ToArray();
                Check(auditResp.StatusCode == HttpStatusCode.OK &&
                    entries.SequenceEqual(["profile-claim-proposed", "profile-claim-withdrawn"]),
                    "withdrawn profile claim audit matches exact actions");
            }

            // Concurrent duplicate claim race on person1Id: exactly one succeeds, one fails with 404
            var race = await Task.WhenAll(
                SendWriteAsync(client, HttpMethod.Post, claimsPath, claimantCsrf, claimantCookie,
                    JsonContent.Create(new { branchId, personId = person1Id })),
                SendWriteAsync(client, HttpMethod.Post, claimsPath, authorCsrf, authorCookie,
                    JsonContent.Create(new { branchId, personId = person1Id })));
            Guid raceWinnerClaimId;
            using (race[0])
            using (race[1])
            {
                var okCount = race.Count(r => r.StatusCode == HttpStatusCode.OK);
                var deniedCount = race.Count(r => r.StatusCode == HttpStatusCode.NotFound);
                Check(okCount == 1 && deniedCount == 1,
                    "concurrent duplicate profile claims enforce 1:1 person uniqueness");
                var winner = race.Single(r => r.StatusCode == HttpStatusCode.OK);
                raceWinnerClaimId = (await winner.Content.ReadFromJsonAsync<JsonElement>())
                    .GetProperty("id").GetGuid();
            }

            // Admin lists pending claims (check invalid cursor & duplicate cursor rejected too)
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{claimsPath}?cursor=invalid", ownerCookie),
                "invalid profile claim cursor rejected");
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{claimsPath}?cursor=a&cursor=b", ownerCookie),
                "duplicate profile claim cursor rejected");
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, claimsPath, claimantCookie),
                "non-admin cannot list pending profile claims");
            using (var pendingClaims = await GetWithCookieAsync(client, claimsPath, ownerCookie))
            {
                var json = await pendingClaims.Content.ReadFromJsonAsync<JsonElement>();
                Check(pendingClaims.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("claims").EnumerateArray().Any(c => c.GetProperty("id").GetGuid() == raceWinnerClaimId),
                    "admin lists pending profile claims");
            }

            // Admin rejects raceWinnerClaimId (check empty {} and malformed review body fail first!)
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{claimsPath}/{raceWinnerClaimId:D}/review",
                    ownerCsrf, ownerCookie, new StringContent("{}", Encoding.UTF8, "application/json")),
                "empty profile claim review body rejected");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{claimsPath}/{raceWinnerClaimId:D}/review",
                    ownerCsrf, ownerCookie, new StringContent("{bad", Encoding.UTF8, "application/json")),
                "malformed profile claim review body rejected");
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, claimsPath, unregisteredCookie),
                "unregistered GET denied on profile claims");
            using (var rejectClaim = await SendWriteAsync(client, HttpMethod.Post,
                $"{claimsPath}/{raceWinnerClaimId:D}/review", ownerCsrf, ownerCookie,
                JsonContent.Create(new { approve = false })))
            {
                var json = await rejectClaim.Content.ReadFromJsonAsync<JsonElement>();
                Check(rejectClaim.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("state").GetString() == "Rejected",
                    "admin rejects pending profile claim");
            }

            // Self-approval rejection on profile claim (owner claims person2Id, tries to approve own claim)
            Guid ownerSelfClaimId;
            using (var selfClaim = await SendWriteAsync(client, HttpMethod.Post, claimsPath,
                ownerCsrf, ownerCookie, JsonContent.Create(new { branchId, personId = person2Id })))
            {
                Check(selfClaim.StatusCode == HttpStatusCode.OK, "owner can propose own profile claim");
                ownerSelfClaimId = (await selfClaim.Content.ReadFromJsonAsync<JsonElement>())
                    .GetProperty("id").GetGuid();
            }
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{claimsPath}/{ownerSelfClaimId:D}/review",
                    ownerCsrf, ownerCookie, JsonContent.Create(new { approve = true })),
                "admin cannot self-approve own profile claim");
            Check((await SendWriteAsync(client, HttpMethod.Post, $"{claimsPath}/{ownerSelfClaimId:D}/withdraw",
                ownerCsrf, ownerCookie)).StatusCode == HttpStatusCode.OK,
                "owner withdraws self-claim");

            // Claimant submits durable claim for person1Id -> independent admin approves!
            Guid approvedClaimId;
            using (var submitForApprove = await SendWriteAsync(client, HttpMethod.Post, claimsPath,
                claimantCsrf, claimantCookie, JsonContent.Create(new { branchId, personId = person1Id })))
            {
                Check(submitForApprove.StatusCode == HttpStatusCode.OK, "claimant submits claim for approval");
                approvedClaimId = (await submitForApprove.Content.ReadFromJsonAsync<JsonElement>())
                    .GetProperty("id").GetGuid();
            }
            using (var approvedClaim = await SendWriteAsync(client, HttpMethod.Post,
                $"{claimsPath}/{approvedClaimId:D}/review", ownerCsrf, ownerCookie,
                JsonContent.Create(new { approve = true })))
            {
                var json = await approvedClaim.Content.ReadFromJsonAsync<JsonElement>();
                Check(approvedClaim.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("state").GetString() == "Approved" &&
                    json.GetProperty("reviewedBy").GetGuid() == ownerId,
                    "independent admin approves profile claim");
            }

            // ========================
            // 4. SECURITY NEGATIVE MATRIX: AUTH, EXPIRED, CSRF, CROSS-FAMILY, UNKNOWN VS FORBIDDEN
            // ========================
            var writeProbeRoutes = new (HttpMethod Method, string Path, object? Body)[]
            {
                (HttpMethod.Post, $"{branchPath}/permissions/people", new { recipientPrincipalId = authorId, permission = "CreatePerson" }),
                (HttpMethod.Delete, $"{branchPath}/permissions/people/{authorId:D}/CreatePerson", null),
                (HttpMethod.Post, $"{branchPath}/people/proposals", new { displayName = "Synthetic Probe" }),
                (HttpMethod.Post, $"{branchPath}/people/proposals/{personProposal1:D}/review", new { approve = true }),
                (HttpMethod.Post, $"{branchPath}/people/proposals/{personProposal1:D}/quarantine", null),
                (HttpMethod.Post, $"{branchPath}/people/proposals/{personProposalUndo:D}/undo", null),
                (HttpMethod.Post, $"{branchPath}/permissions/relationships", new { recipientPrincipalId = authorId, permission = "Propose" }),
                (HttpMethod.Delete, $"{branchPath}/permissions/relationships/{authorId:D}/Propose", null),
                (HttpMethod.Post, $"{branchPath}/relationships/proposals", new { fromPersonId = person1Id, toPersonId = person2Id, kind = "Parent", category = "Genealogical", citation = "Synthetic" }),
                (HttpMethod.Post, $"{branchPath}/relationships/proposals/{relProposal1:D}/review", new { approve = true }),
                (HttpMethod.Post, $"{branchPath}/relationships/proposals/{relProposal1:D}/quarantine", null),
                (HttpMethod.Post, $"{branchPath}/relationships/proposals/{relProposal1:D}/undo", null),
                (HttpMethod.Post, $"{branchPath}/relationships/{relationship1Id:D}/visibility", new { recipientPrincipalId = authorId }),
                (HttpMethod.Delete, $"{branchPath}/relationships/{relationship1Id:D}/visibility/{authorId:D}", null),
                (HttpMethod.Post, claimsPath, new { branchId, personId = person2Id }),
                (HttpMethod.Post, $"{claimsPath}/{approvedClaimId:D}/review", new { approve = true }),
                (HttpMethod.Post, $"{claimsPath}/{approvedClaimId:D}/withdraw", null)
            };

            foreach (var (method, path, body) in writeProbeRoutes)
            {
                // Missing CSRF token
                using (var noCsrf = new HttpRequestMessage(method, path))
                {
                    noCsrf.Headers.TryAddWithoutValidation("Cookie", ownerCsrf.CookieHeader(ownerCookie));
                    noCsrf.Headers.TryAddWithoutValidation("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
                    if (body is not null) noCsrf.Content = JsonContent.Create(body);
                    await AssertEmptyNotFoundAsync(await client.SendAsync(noCsrf),
                        $"missing CSRF denied on {method} {path}");
                }
                // Invalid CSRF token
                using (var badCsrf = new HttpRequestMessage(method, path))
                {
                    badCsrf.Headers.TryAddWithoutValidation("Cookie", ownerCsrf.CookieHeader(ownerCookie));
                    badCsrf.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", "invalid-token");
                    badCsrf.Headers.TryAddWithoutValidation("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
                    if (body is not null) badCsrf.Content = JsonContent.Create(body);
                    await AssertEmptyNotFoundAsync(await client.SendAsync(badCsrf),
                        $"invalid CSRF denied on {method} {path}");
                }
                // Expired cookie
                using (var expired = new HttpRequestMessage(method, path))
                {
                    expired.Headers.TryAddWithoutValidation("Cookie", ownerCsrf.CookieHeader(expiredCookie));
                    expired.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", ownerCsrf.RequestToken);
                    expired.Headers.TryAddWithoutValidation("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
                    if (body is not null) expired.Content = JsonContent.Create(body);
                    await AssertEmptyNotFoundAsync(await client.SendAsync(expired),
                        $"expired session cookie denied on {method} {path}");
                }
                // Anonymous / forged cookie
                using (var anon = new HttpRequestMessage(method, path))
                {
                    anon.Headers.TryAddWithoutValidation("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
                    if (body is not null) anon.Content = JsonContent.Create(body);
                    await AssertEmptyNotFoundAsync(await client.SendAsync(anon),
                        $"anonymous write denied on {method} {path}");
                }
            }

            // Unregistered verified cookie denied on registered write routes
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/people/proposals",
                    unregisteredCsrf, unregisteredCookie, JsonContent.Create(new { displayName = "Synthetic Unregistered" })),
                "unregistered cookie denied on scoped person proposal");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, claimsPath,
                    unregisteredCsrf, unregisteredCookie, JsonContent.Create(new { branchId, personId = person1Id })),
                "unregistered cookie denied on profile claim");

            // Cross-family & unknown vs forbidden response equivalence (reads & writes)
            var unknownFamilyId = Guid.NewGuid();
            var unknownBranchPath = $"/api/v1/families/{unknownFamilyId:D}/branches/{branchId:D}";
            await AssertEquivalentEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/people/proposals", outsiderCookie),
                await GetWithCookieAsync(client, $"{unknownBranchPath}/people/proposals", outsiderCookie),
                "cross-family vs unknown pending person list identical");
            await AssertEquivalentEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/relationships", outsiderCookie),
                await GetWithCookieAsync(client, $"{unknownBranchPath}/relationships", outsiderCookie),
                "cross-family vs unknown visible relationships list identical");
            await AssertEquivalentEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/relationships/{relationship1Id:D}", outsiderCookie),
                await GetWithCookieAsync(client, $"{unknownBranchPath}/relationships/{Guid.NewGuid():D}", outsiderCookie),
                "cross-family vs unknown relationship lookup identical");
            await AssertEquivalentEmptyNotFoundAsync(
                await GetWithCookieAsync(client, claimsPath, outsiderCookie),
                await GetWithCookieAsync(client, $"/api/v1/families/{unknownFamilyId:D}/profile-claims", outsiderCookie),
                "cross-family vs unknown profile claim listing identical");
            await AssertEquivalentEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/people/proposals",
                    outsiderCsrf, outsiderCookie, JsonContent.Create(new { displayName = "Synthetic Cross Family" })),
                await SendWriteAsync(client, HttpMethod.Post, $"{unknownBranchPath}/people/proposals",
                    outsiderCsrf, outsiderCookie, JsonContent.Create(new { displayName = "Synthetic Unknown Family" })),
                "cross-family vs unknown person proposal identical");
            await AssertEquivalentEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, claimsPath,
                    outsiderCsrf, outsiderCookie, JsonContent.Create(new { branchId, personId = person1Id })),
                await SendWriteAsync(client, HttpMethod.Post, $"/api/v1/families/{unknownFamilyId:D}/profile-claims",
                    outsiderCsrf, outsiderCookie, JsonContent.Create(new { branchId, personId = person1Id })),
                "cross-family vs unknown profile claim identical");

            // Revoke scoped permissions explicitly via DELETE routes
            Check((await SendWriteAsync(client, HttpMethod.Delete,
                $"{branchPath}/permissions/people/{authorId:D}/CreatePerson",
                ownerCsrf, ownerCookie)).StatusCode == HttpStatusCode.NoContent,
                "admin revokes CreatePerson");
            Check((await SendWriteAsync(client, HttpMethod.Delete,
                $"{branchPath}/permissions/relationships/{authorId:D}/Propose",
                ownerCsrf, ownerCookie)).StatusCode == HttpStatusCode.NoContent,
                "admin revokes relationship Propose");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/people/proposals",
                    authorCsrf, authorCookie, JsonContent.Create(new { displayName = "Synthetic Post-Revoke" })),
                "revoked CreatePerson immediately blocks proposals");

            // Revoke author's family membership -> immediate denial
            Check((await SendWriteAsync(client, HttpMethod.Delete,
                $"/api/v1/families/{familyId:D}/members/{authorId:D}",
                ownerCsrf, ownerCookie)).StatusCode == HttpStatusCode.NoContent,
                "admin revokes author membership");
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client, $"{branchPath}/relationships", authorCookie),
                "revoked member immediately denied relationship listing");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client, HttpMethod.Post, claimsPath, authorCsrf, authorCookie,
                    JsonContent.Create(new { branchId, personId = person2Id })),
                "revoked member immediately denied profile claim");

            // Stop host #1 and restart host #2 on the SAME SQLite database + Data Protection keys!
            await host1.DisposeAsync();

            // ========================
            // 5. DURABLE RESTART: UNDO ACROSS RESTART, REVOCATION PERSISTENCE & CLAIM DURABILITY
            // ========================
            await using var host2 = await StartPrivateHostAsync(
                directory, certificatePath, certificatePassword, encryptionKey, identityKey);
            var client2 = host2.HttpsClient;
            var ownerCsrf2 = await GetCsrfAsync(client2, ownerCookie);
            var reviewerCsrf2 = await GetCsrfAsync(client2, reviewerCookie);
            var authorCsrf2 = await GetCsrfAsync(client2, authorCookie);
            var claimantCsrf2 = await GetCsrfAsync(client2, claimantCookie);

            // Revoked member stays denied across restart
            await AssertEmptyNotFoundAsync(
                await GetWithCookieAsync(client2, $"{branchPath}/relationships", authorCookie),
                "revoked member remains denied across restart");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client2, HttpMethod.Post,
                    $"{branchPath}/people/proposals/{personProposalUndo:D}/undo",
                    authorCsrf2, authorCookie),
                "revoked author cannot self-undo across restart");

            // Independent reviewer undoes personProposalUndo & relProposal1 across restart!
            Check((await SendWriteAsync(client2, HttpMethod.Post,
                $"{branchPath}/people/proposals/{personProposalUndo:D}/undo",
                reviewerCsrf2, reviewerCookie)).StatusCode == HttpStatusCode.NoContent,
                "independent reviewer durably undoes approved person across restart");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client2, HttpMethod.Post,
                    $"{branchPath}/people/proposals/{personProposalUndo:D}/undo",
                    reviewerCsrf2, reviewerCookie),
                "second undo of already-undone person returns 404");

            Check((await SendWriteAsync(client2, HttpMethod.Post,
                $"{branchPath}/relationships/proposals/{relProposal1:D}/undo",
                reviewerCsrf2, reviewerCookie)).StatusCode == HttpStatusCode.NoContent,
                "independent reviewer durably undoes approved relationship across restart");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client2, HttpMethod.Post,
                    $"{branchPath}/relationships/proposals/{relProposal1:D}/undo",
                    reviewerCsrf2, reviewerCookie),
                "second undo of already-undone relationship returns 404");
            using (var afterUndoApproved = await GetWithCookieAsync(client2,
                $"{branchPath}/relationships/approved", reviewerCookie))
            {
                var json = await afterUndoApproved.Content.ReadFromJsonAsync<JsonElement>();
                Check(afterUndoApproved.StatusCode == HttpStatusCode.OK &&
                    json.GetProperty("entries").GetArrayLength() == 0,
                    "undone relationship disappears from approved list");
            }

            // Profile claim approval & 1:1 uniqueness & audit persist across restart
            using (var durableAudit = await GetWithCookieAsync(client2,
                $"{claimsPath}/{approvedClaimId:D}/audit", ownerCookie))
            {
                var actions = (await durableAudit.Content.ReadFromJsonAsync<JsonElement>())
                    .EnumerateArray().Select(e => e.GetProperty("action").GetString()).ToArray();
                Check(durableAudit.StatusCode == HttpStatusCode.OK &&
                    actions.SequenceEqual(["profile-claim-proposed", "profile-claim-approved"]),
                    "approved profile claim audit survives restart");
            }
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client2, HttpMethod.Post, claimsPath,
                    reviewerCsrf2, reviewerCookie, JsonContent.Create(new { branchId, personId = person1Id })),
                "approved profile claim blocks another member claiming same person after restart");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client2, HttpMethod.Post, claimsPath,
                    claimantCsrf2, claimantCookie, JsonContent.Create(new { branchId, personId = person2Id })),
                "approved profile claim blocks same principal claiming second person after restart");
            await AssertEmptyNotFoundAsync(
                await SendWriteAsync(client2, HttpMethod.Post,
                    $"{claimsPath}/{approvedClaimId:D}/withdraw", claimantCsrf2, claimantCookie),
                "approved profile claim cannot be withdrawn after restart");
            Check(otherFamilyBranchPath.Length > 0, "cross-family path marker");
            _ = ownerCsrf2;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encryptionKey);
            CryptographicOperations.ZeroMemory(identityKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class RunningPrivateHost(
        WebApplication app, HttpClient httpsClient, HttpClient httpClient) : IAsyncDisposable
    {
        internal WebApplication App { get; } = app;
        internal HttpClient HttpsClient { get; } = httpsClient;
        internal HttpClient HttpClient { get; } = httpClient;

        public async ValueTask DisposeAsync()
        {
            HttpsClient.Dispose();
            HttpClient.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private static async Task<RunningPrivateHost> StartPrivateHostAsync(
        string directory, string certificatePath, string certificatePassword,
        byte[] encryptionKey, byte[] identityKey)
    {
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
            ["FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE"] = certificatePath,
            ["FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE_PASSWORD"] = certificatePassword,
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
                listen => listen.UseHttps(certificatePath, certificatePassword));
        });
        var app = ApiApplication.Build(builder);
        await app.StartAsync();
        var addresses = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses;
        var httpsAddress = new Uri(addresses.Single(a => a.StartsWith("https://127.0.0.1:", StringComparison.Ordinal)));
        var httpAddress = new Uri(addresses.Single(a => a.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)));
        var httpsClient = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        }) { BaseAddress = httpsAddress };
        var httpClient = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false
        }) { BaseAddress = httpAddress };
        return new RunningPrivateHost(app, httpsClient, httpClient);
    }

    private static async Task<Guid> RegisterPrincipalAsync(
        HttpClient client, CsrfContext csrf, string cookie)
    {
        using var resp = await SendWriteAsync(client, HttpMethod.Post, "/api/v1/me", csrf, cookie);
        Check(resp.StatusCode == HttpStatusCode.OK, "principal registration succeeded");
        return (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("principalId").GetGuid();
    }

    private static async Task InviteAcceptApproveAsync(
        HttpClient client, Guid familyId, CsrfContext adminCsrf, string adminCookie,
        Guid memberId, CsrfContext memberCsrf, string memberCookie)
    {
        Guid invitationId;
        using (var invite = await SendWriteAsync(client, HttpMethod.Post,
            $"/api/v1/families/{familyId:D}/invitations", adminCsrf, adminCookie,
            JsonContent.Create(new { intendedPrincipalId = memberId })))
        {
            Check(invite.StatusCode == HttpStatusCode.OK, "invitation created");
            invitationId = (await invite.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("invitationId").GetGuid();
        }
        using (var accept = await SendWriteAsync(client, HttpMethod.Post,
            $"/api/v1/families/{familyId:D}/invitations/{invitationId:D}/accept",
            memberCsrf, memberCookie))
            Check(accept.StatusCode == HttpStatusCode.NoContent, "invitation accepted");
        using (var approve = await SendWriteAsync(client, HttpMethod.Post,
            $"/api/v1/families/{familyId:D}/members/{memberId:D}/approve",
            adminCsrf, adminCookie))
            Check(approve.StatusCode == HttpStatusCode.NoContent, "member approved");
    }

    private static async Task<Guid> ProposeScopedPersonAsync(
        HttpClient client, string branchPath, CsrfContext csrf, string cookie,
        string displayName, bool isLiving)
    {
        using var resp = await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/people/proposals",
            csrf, cookie, JsonContent.Create(new { displayName, isLiving }));
        Check(resp.StatusCode == HttpStatusCode.OK && resp.Headers.CacheControl?.NoStore == true,
            $"scoped person proposal succeeded: {displayName}");
        return (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("proposalId").GetGuid();
    }

    private static async Task<Guid> ProposeScopedRelationshipAsync(
        HttpClient client, string branchPath, CsrfContext csrf, string cookie,
        Guid fromPersonId, Guid toPersonId, string kind, string category,
        string citation, string? label, DateOnly? start, DateOnly? end)
    {
        using var resp = await SendWriteAsync(client, HttpMethod.Post, $"{branchPath}/relationships/proposals",
            csrf, cookie, JsonContent.Create(new
            {
                fromPersonId, toPersonId, kind, category, citation, label, start, end
            }));
        Check(resp.StatusCode == HttpStatusCode.OK && resp.Headers.CacheControl?.NoStore == true,
            $"scoped relationship proposal succeeded: {kind}");
        return (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("proposalId").GetGuid();
    }

    private static void CorruptTableColumn(string databasePath, string table, string column, Guid proposalId)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"UPDATE {table} SET {column} = X'010203' WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", proposalId.ToString("D"));
        Check(cmd.ExecuteNonQuery() == 1, $"corrupted {table}.{column} for quarantine test");
    }

    private static async Task AssertEmptyNotFoundAsync(HttpResponseMessage response, string message)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Check(response.StatusCode == HttpStatusCode.NotFound &&
                body.Length == 0 &&
                response.Content.Headers.ContentLength == 0 &&
                response.Headers.CacheControl?.NoStore == true &&
                response.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) &&
                nosniff.Contains("nosniff", StringComparer.Ordinal),
                $"{message} (got {(int)response.StatusCode}, len={body.Length})");
        }
    }

    private static async Task AssertEquivalentEmptyNotFoundAsync(
        HttpResponseMessage forbidden, HttpResponseMessage unknown, string message)
    {
        using (forbidden)
        using (unknown)
        {
            var bodyA = await forbidden.Content.ReadAsStringAsync();
            var bodyB = await unknown.Content.ReadAsStringAsync();
            Check(forbidden.StatusCode == HttpStatusCode.NotFound &&
                unknown.StatusCode == forbidden.StatusCode &&
                bodyA == "" && bodyB == "" &&
                forbidden.Content.Headers.ContentLength == 0 &&
                unknown.Content.Headers.ContentLength == 0 &&
                forbidden.Headers.CacheControl?.NoStore == true &&
                unknown.Headers.CacheControl?.NoStore == true,
                message);
        }
    }

    private static bool HasSameOriginFor(string requestOrigin, string headerOrigin)
    {
        var uri = new Uri(requestOrigin);
        var context = new DefaultHttpContext();
        context.Request.Scheme = uri.Scheme;
        context.Request.Host = new HostString(uri.Authority);
        context.Request.Headers.Origin = headerOrigin;
        return PrivateApiEndpoints.HasSameOrigin(context);
    }

    private static InteractiveOidc.Provider CreateProvider() =>
        new("google", "GoogleOidc", Authority, "synthetic-client", "synthetic-secret",
            "/auth/callback/google");

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static async Task<string> CreateCookieAsync(WebApplication app,
        InteractiveOidc.Provider provider, string subject, DateTimeOffset? expiresUtc = null)
    {
        using var scope = app.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("127.0.0.1");
        context.Response.Body = new MemoryStream();
        var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
        VerifiedOidcSession.Stamp(identity, provider, provider.Authority, subject);
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity), new AuthenticationProperties
            {
                ExpiresUtc = expiresUtc ?? DateTimeOffset.UtcNow.AddHours(1)
            });
        return string.Join("; ", context.Response.Headers.SetCookie
            .Select(value => value!.Split(';')[0]));
    }

    private static void CreateSyntheticCertificate(string path, string password)
    {
        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest("CN=FamilyTree synthetic m2 test",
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
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        else if (OperatingSystem.IsWindows())
            PrivateApiComposition.SetPrivateWindowsFilePermissions(path);
    }

    private static async Task<CsrfContext> GetCsrfAsync(HttpClient client, string sessionCookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/csrf");
        request.Headers.TryAddWithoutValidation("Cookie", sessionCookie);
        using var response = await client.SendAsync(request);
        Check(response.StatusCode == HttpStatusCode.OK, "verified cookie retrieves CSRF token");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var csrfCookie = response.Headers.GetValues("Set-Cookie")
            .Select(value => value.Split(';')[0])
            .Single(value => value.StartsWith("__Host-FamilyTreeAntiforgery=", StringComparison.Ordinal));
        return new CsrfContext(body.GetProperty("requestToken").GetString()!, csrfCookie);
    }

    private static async Task<HttpResponseMessage> SendWriteAsync(HttpClient client,
        HttpMethod method, string path, CsrfContext csrf, string sessionCookie,
        HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.TryAddWithoutValidation("Cookie", csrf.CookieHeader(sessionCookie));
        request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf.RequestToken);
        request.Headers.TryAddWithoutValidation("Origin",
            client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> GetWithCookieAsync(
        HttpClient client, string path, string sessionCookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Cookie", sessionCookie);
        return await client.SendAsync(request);
    }

    private sealed record CsrfContext(string RequestToken, string Cookie)
    {
        internal string CookieHeader(string sessionCookie) => $"{sessionCookie}; {Cookie}";
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Expect<TException>(Action action, string message)
        where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException(message);
    }
}
