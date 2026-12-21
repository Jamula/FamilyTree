using System.Security.Claims;
using System.Security.Cryptography;
using FamilyTree.Api;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

internal static class VerifiedFamilyMembershipAssertions
{
    internal static async Task RunAsync()
    {
        var directory = Path.Join(Path.GetTempPath(), "familytree-bridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Join(directory, "synthetic.sqlite");
        var key = RandomNumberGenerator.GetBytes(32);
        var identityKey = RandomNumberGenerator.GetBytes(32);
        var google = new InteractiveOidc.Provider("google", "GoogleOidc",
            "https://accounts.google.com", "synthetic-client", "synthetic-secret", "/auth/callback/google");
        var microsoft = new InteractiveOidc.Provider("microsoft", "MicrosoftOidc",
            "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0",
            "synthetic-client", "synthetic-secret", "/auth/callback/microsoft");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(InteractiveOidc.ConfigureCookieOptions);
        using var root = services.BuildServiceProvider();
        var scopes = new List<IServiceScope>();

        DefaultHttpContext Context(string? cookie = null)
        {
            var scope = root.CreateScope();
            scopes.Add(scope);
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("localhost");
            context.Response.Body = new MemoryStream();
            if (cookie is not null) context.Request.Headers.Cookie = cookie;
            return context;
        }

        async Task<string> Cookie(InteractiveOidc.Provider provider, string subject, bool expired = false)
        {
            var context = Context();
            var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
            VerifiedOidcSession.Stamp(identity, provider, provider.Authority, subject);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(identity), new AuthenticationProperties
                {
                    IssuedUtc = DateTimeOffset.UtcNow.AddHours(-2),
                    ExpiresUtc = DateTimeOffset.UtcNow.AddHours(expired ? -1 : 1)
                });
            return string.Join("; ", context.Response.Headers.SetCookie.Select(x => x!.Split(';')[0]));
        }

        try
        {
            var adminCookie = await Cookie(google, "synthetic-admin");
            var memberCookie = await Cookie(google, "synthetic-member");
            var sameSubjectOtherIssuer = await Cookie(microsoft, "synthetic-member");
            var unregisteredCookie = await Cookie(google, "synthetic-unregistered");
            var expiredCookie = await Cookie(google, "synthetic-member", expired: true);
            var alteredCookie = memberCookie[..(memberCookie.Length / 2)] + "INVALID" +
                memberCookie[(memberCookie.Length / 2)..];
            var family = Guid.NewGuid();
            var otherFamily = Guid.NewGuid();
            Guid admin;
            Guid member;
            Guid staleInvite;

            using (var registry = new SqlitePrincipalRegistry(path, identityKey))
            using (var store = new SqliteFamilyStore(path, key))
            {
                var bridge = new VerifiedFamilyMembership(registry, store, [google, microsoft]);
                admin = (await bridge.RegisterAsync(Context(adminCookie)))!.Value;
                member = (await bridge.RegisterAsync(Context(memberCookie)))!.Value;
                var otherIdentity = (await bridge.RegisterAsync(Context(sameSubjectOtherIssuer)))!.Value;
                Check(member != otherIdentity && member != admin, "issuer and subject bind distinct principals");
                Check(await bridge.RegisterAsync(Context(memberCookie)) == member, "registration is stable");
                Check(await bridge.RegisterAsync(Context(expiredCookie)) is null, "expired cookie denied");
                Check(await bridge.RegisterAsync(Context(alteredCookie)) is null, "tampered cookie denied");
                Check(!await bridge.IsActiveMemberAsync(Context(unregisteredCookie), family),
                    "unregistered verified session has no membership");
                Check(!await new VerifiedFamilyMembership(registry, store, [microsoft])
                    .IsActiveMemberAsync(Context(memberCookie), family),
                    "removing a provider invalidates its session");
                var spoofed = Context();
                spoofed.User = new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim("familytree:trusted:validated", "true"),
                    new Claim("familytree:trusted:provider", "google"),
                    new Claim("familytree:trusted:issuer", google.Authority),
                    new Claim("familytree:trusted:subject", "synthetic-member")
                ], "forged"));
                Check(await bridge.RegisterAsync(spoofed) is null, "injected principal denied");
                await ExpectDenied(() => bridge.AcceptInvitationAsync(spoofed, family, Guid.NewGuid()),
                    "injected principal cannot accept invitations");
                Check(!await bridge.IsActiveMemberAsync(Context(memberCookie), family),
                    "registered identity alone does not grant membership");
                store.CreateFictionalFamily(family, admin);
                store.CreateFictionalFamily(otherFamily, Guid.NewGuid());
                Check(!await bridge.IsActiveMemberAsync(Context(sameSubjectOtherIssuer), family),
                    "same subject at another issuer is not a member");
                var invite = await bridge.IssueInvitationAsync(Context(adminCookie), family, member,
                    DateTimeOffset.UtcNow.AddHours(1));
                var expiredInvite = store.IssueInvitation(family, admin, member,
                    DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(-2));
                await ExpectDenied(() => bridge.AcceptInvitationAsync(Context(memberCookie), family, expiredInvite),
                    "expired invitation denied");
                staleInvite = await bridge.IssueInvitationAsync(Context(adminCookie), family, member,
                    DateTimeOffset.UtcNow.AddHours(1));
                await ExpectDenied(() => bridge.AcceptInvitationAsync(Context(sameSubjectOtherIssuer), family, invite),
                    "wrong issuer cannot accept");
                await ExpectDenied(() => bridge.AcceptInvitationAsync(Context(memberCookie), otherFamily, invite),
                    "cross-family acceptance denied");
                await bridge.AcceptInvitationAsync(Context(memberCookie), family, invite);
                await ExpectDenied(() => bridge.AcceptInvitationAsync(Context(memberCookie), family, invite),
                    "invitation replay denied");
                Check(!await bridge.IsActiveMemberAsync(Context(memberCookie), family),
                    "pending membership denied");
                await ExpectDenied(() => bridge.ApproveMemberAsync(Context(memberCookie), family, member),
                    "self-approval denied");
                await ExpectDenied(() => bridge.ApproveMemberAsync(Context(adminCookie), otherFamily, member),
                    "cross-family approval denied");
                await bridge.ApproveMemberAsync(Context(adminCookie), family, member);
                Check(await bridge.IsActiveMemberAsync(Context(memberCookie), family),
                    "independently approved member active");
                Check(!await bridge.IsActiveMemberAsync(Context(memberCookie), otherFamily),
                    "cross-family membership denied");
            }

            using (var registry = new SqlitePrincipalRegistry(path, identityKey))
            using (var store = new SqliteFamilyStore(path, key))
            {
                var bridge = new VerifiedFamilyMembership(registry, store, [google, microsoft]);
                Check(await bridge.IsActiveMemberAsync(Context(memberCookie), family),
                    "identity and membership survive reopening");
                await bridge.RevokeMemberAsync(Context(adminCookie), family, member);
                Check(!await bridge.IsActiveMemberAsync(Context(memberCookie), family),
                    "existing cookie immediately denied after revocation");
                await ExpectDenied(() => bridge.AcceptInvitationAsync(Context(memberCookie), family, staleInvite),
                    "pre-revocation invitation denied");
                var rejoin = await bridge.IssueInvitationAsync(Context(adminCookie), family, member,
                    DateTimeOffset.UtcNow.AddHours(1));
                await bridge.AcceptInvitationAsync(Context(memberCookie), family, rejoin);
                Check(!await bridge.IsActiveMemberAsync(Context(memberCookie), family),
                    "rejoin requires independent approval");
                await bridge.ApproveMemberAsync(Context(adminCookie), family, member);
                Check(await bridge.IsActiveMemberAsync(Context(memberCookie), family),
                    "fresh invitation and approval permit rejoin");
                await bridge.RevokeMemberAsync(Context(adminCookie), family, member);
            }
            using (var registry = new SqlitePrincipalRegistry(path, identityKey))
            using (var store = new SqliteFamilyStore(path, key))
                Check(!await new VerifiedFamilyMembership(registry, store, [google, microsoft])
                    .IsActiveMemberAsync(Context(memberCookie), family), "revocation survives reopening");
            AssertDurableLifecycle(path, key);
            Console.WriteLine("PASS verified-cookie durable membership bridge");
        }
        finally
        {
            foreach (var scope in scopes) scope.Dispose();
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(identityKey);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void AssertDurableLifecycle(string path, byte[] key)
    {
        var family = Guid.NewGuid();
        var otherFamily = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var member = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var person = new Person(Guid.NewGuid(), "Synthetic lifecycle person");
        var now = DateTimeOffset.UtcNow;
        Guid declined, stale, rejoin;
        using (var store = new SqliteFamilyStore(path, key))
        {
            store.CreateFictionalFamily(family, admin);
            store.CreateFictionalFamily(otherFamily, outsider);
            declined = store.IssueInvitation(family, admin, member, now.AddHours(1), now);
            ExpectDenied(() => store.DeclineInvitation(otherFamily, member, declined, now),
                "cross-family invitation decline denied");
            ExpectDenied(() => store.DeclineInvitation(family, outsider, declined, now),
                "wrong principal invitation decline denied");
            store.DeclineInvitation(family, member, declined, now);
            ExpectDenied(() => store.DeclineInvitation(family, member, declined, now),
                "invitation decline cannot replay");
            ExpectDenied(() => store.AcceptInvitation(family, member, declined, now),
                "declined invitation cannot be accepted");
            var expired = store.IssueInvitation(family, admin, outsider, now.AddSeconds(2), now);
            ExpectDenied(() => store.DeclineInvitation(family, outsider, expired, now.AddMinutes(1)),
                "expired invitation cannot be declined");
            var invite = store.IssueInvitation(family, admin, member, now.AddHours(1), now);
            store.AcceptInvitation(family, member, invite, now);
            ExpectDenied(() => store.DeclineInvitation(family, member, invite, now),
                "accepted invitation cannot be declined");
            ExpectDenied(() => store.DeclineMember(family, member, member),
                "pending member cannot self-decline");
            ExpectDenied(() => store.DeclineMember(otherFamily, admin, member),
                "cross-family administrator cannot decline");
            store.DeclineMember(family, admin, member);
            ExpectDenied(() => store.ApproveMember(family, admin, member),
                "declined membership cannot be approved");
            var second = store.IssueInvitation(family, admin, member, now.AddHours(1), now);
            stale = store.IssueInvitation(family, admin, member, now.AddHours(1), now);
            store.AcceptInvitation(family, member, second, now);
            store.ApproveMember(family, admin, member);
            var proposal = store.ProposePerson(family, member, person);
            store.ReviewPerson(family, admin, proposal, true);
            var grants = new SqliteGraphGrantStore(path);
            grants.GrantPerson(family, branch, admin, member, person.Id);
            ExpectDenied(() => store.PauseMember(family, outsider, member),
                "outsider cannot pause a member");
            ExpectDenied(() => store.PauseMember(otherFamily, admin, member),
                "cross-family pause denied");
            store.PauseMember(family, member, member);
            Check(!store.IsActiveMember(family, member) &&
                store.ListMembersForAdministrator(family, admin)
                    .Single(item => item.PrincipalId == member).State == "Paused",
                "self-pause is durable and reported without membership access");
            ExpectDenied(() => grants.ReadVisiblePersonIds(family, branch, member),
                "paused member cannot access granted people");
            ExpectDenied(() => store.ApproveMember(family, admin, member),
                "administrator cannot approve a self-pause");
            ExpectDenied(() => store.DeclineMember(family, admin, member),
                "administrator cannot decline a paused member as an applicant");
            ExpectDenied(() => store.PauseMember(family, member, member),
                "member cannot replay self-pause");
            store.ResumeMember(family, member);
            Check(store.IsActiveMember(family, member) &&
                grants.ReadVisiblePersonIds(family, branch, member).SetEquals([person.Id]),
                "self-resume restores membership and existing explicit visibility");
            ExpectDenied(() => store.ResumeMember(family, member), "resume cannot replay");
            store.PauseMember(family, member, member);
            store.PauseMember(family, admin, member);
            ExpectDenied(() => store.ResumeMember(family, member),
                "administrator escalation cannot be evaded by self-resume");
            ExpectDenied(() => store.PauseMember(family, admin, member),
                "administrative suspension cannot replay");
        }
        using (var store = new SqliteFamilyStore(path, key))
        {
            Check(!store.IsActiveMember(family, member) &&
                store.ListMembersForAdministrator(family, admin)
                    .Single(item => item.PrincipalId == member).State == "Paused",
                "administrative suspension survives reopening");
            ExpectDenied(() => store.ResumeMember(family, member),
                "administrative suspension cannot self-resume after restart");
            store.ApproveMember(family, admin, member);
            Check(store.IsActiveMember(family, member),
                "independent administrator can restore an administrative suspension");
            store.PauseMember(family, admin, member);
            store.RevokeMember(family, admin, member);
            ExpectDenied(() => store.AcceptInvitation(family, member, stale, now),
                "revocation invalidates outstanding offers after administrative suspension");
            ExpectDenied(() => store.ResumeMember(family, member),
                "revoked suspension cannot resume");
            rejoin = store.IssueInvitation(family, admin, member, now.AddHours(1), now);
            store.AcceptInvitation(family, member, rejoin, now);
            ExpectDenied(() => store.AcceptInvitation(family, member, rejoin, now),
                "rejoin invitation cannot replay");
            store.ApproveMember(family, admin, member);
            store.PauseMember(family, member, member);
            store.LeaveMember(family, member);
            ExpectDenied(() => store.ResumeMember(family, member),
                "leaving a paused membership cannot self-resume");
            ExpectDenied(() => store.LeaveMember(family, admin),
                "last administrator cannot leave the family without an administrator");
            ExpectDenied(() => store.LeaveMember(family, member), "leave cannot replay");
            var final = store.IssueInvitation(family, admin, member, now.AddHours(1), now);
            store.AcceptInvitation(family, member, final, now);
            store.LeaveMember(family, member);
            ExpectDenied(() => store.ApproveMember(family, admin, member),
                "withdrawn pending membership cannot be approved");
        }
        using (var store = new SqliteFamilyStore(path, key))
        {
            Check(!store.IsActiveMember(family, member), "leaving survives restart");
            var final = store.IssueInvitation(family, admin, member, now.AddHours(1), now);
            store.AcceptInvitation(family, member, final, now);
            store.ApproveMember(family, admin, member);
            store.PromoteAdministrator(family, admin, member);
            store.PauseMember(family, member, member);
            store.ResumeMember(family, member);
            store.LeaveMember(family, admin);
            Check(store.IsActiveMember(family, member) &&
                store.ListMembersForAdministrator(family, member)
                    .Single(item => item.PrincipalId == member).Administrator,
                "administrator can leave only when another active administrator remains");
        }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task ExpectDenied(Func<Task> action, string message)
    {
        try { await action(); }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException(message);
    }

    private static void ExpectDenied(Action action, string message)
    {
        try { action(); }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException(message);
    }
}
