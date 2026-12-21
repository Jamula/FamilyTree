using System.Runtime.CompilerServices;
using FamilyTree.Domain;
using FamilyTree.Web;

internal static class PwaSponsorshipAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        var repoRoot = FindRepoRoot();
        AssertServiceWorkerZeroPrivateCache(repoRoot);
        AssertAppRazorMobileAndAccessibilityMarkup(repoRoot);
        AssertReadinessDocumentation(repoRoot);
        AssertSponsorshipBoundaryPolicyAndNonGatingInvariants();
        Console.WriteLine("PASS PWA zero-private-cache service worker, mobile/WCAG markup, and non-gating sponsorship invariants");
    }

    private static void AssertServiceWorkerZeroPrivateCache(string repoRoot)
    {
        var swPath = Path.Join(repoRoot, "src", "FamilyTree.Web", "wwwroot", "sw.js");
        Check(File.Exists(swPath), "audited service worker sw.js exists");
        var sw = File.ReadAllText(swPath);

        Check(sw.Contains("SHELL_CACHE_NAME = 'familytree-public-shell-v0.1.0-2'", StringComparison.Ordinal),
            "service worker cache revision preserves 0.1.0 version freeze");

        // Strict public shell allowlist only.
        Check(sw.Contains("'/manifest.webmanifest'", StringComparison.Ordinal)
            && sw.Contains("'/icons/familytree.svg'", StringComparison.Ordinal)
            && sw.Contains("'/icons/familytree-192.png'", StringComparison.Ordinal)
            && sw.Contains("'/icons/familytree-512.png'", StringComparison.Ordinal)
            && sw.Contains("'/icons/apple-touch-icon.png'", StringComparison.Ordinal),
            "service worker allowlists only public manifest and icon shell assets");

        // Explicit zero-private-cache route blocks.
        foreach (var blocked in new[] { "'/api'", "'/auth'", "'/private'", "'/demo/workbench'", "'/signout'", "'/logout'" })
        {
            Check(sw.Contains(blocked, StringComparison.Ordinal),
                $"service worker explicitly blocks private/sensitive prefix {blocked}");
        }

        // Request & response header/directive guards.
        foreach (var guard in new[]
        {
            "'authorization'",
            "'proxy-authorization'",
            "'cookie'",
            "'x-csrf-token'",
            "request.credentials === 'include'",
            "request.method !== 'GET'",
            "parsedUrl.origin !== expectedOrigin",
            "parsedUrl.href.includes('?')",
            "parsedUrl.href.includes('#')",
            "response.status !== 200",
            "response.redirected === true",
            "response.type !== 'basic'",
            "redirect: 'error'",
            "'set-cookie'",
            "'www-authenticate'",
            "'no-store'",
            "'no-cache'",
            "'private'",
            "'must-revalidate'",
            "hasSensitiveVaryHeader",
            "credentials: 'omit'"
        })
        {
            Check(sw.Contains(guard, StringComparison.Ordinal),
                $"service worker enforces zero-private-cache guard: {guard}");
        }

        // Cache purge on activate, sign-out paths, and explicit session-transition messages.
        foreach (var purgeSignal in new[]
        {
            "addEventListener('activate'",
            "purgeStaleCaches",
            "addEventListener('message'",
            "'FAMILYTREE_PURGE_CACHES'",
            "'FAMILYTREE_SIGN_OUT'",
            "'FAMILYTREE_REVOKE_SESSION'",
            "'FAMILYTREE_SWITCH_FAMILY'",
            "isSignOutPath",
            "purgeAllCaches",
            "invalidateShellCache",
            "cacheGeneration"
        })
        {
            Check(sw.Contains(purgeSignal, StringComparison.Ordinal),
                $"service worker enforces cache purge rule: {purgeSignal}");
        }

        // Forbidden offline persistence APIs must never appear in executable code.
        var codeWithoutComments = string.Join('\n',
            sw.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        foreach (var forbidden in new[] { "indexedDB", "localStorage", "sessionStorage", "BackgroundSync", "addEventListener('sync'" })
        {
            Check(!codeWithoutComments.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                $"service worker must not use forbidden offline persistence API: {forbidden}");
        }
    }

    private static void AssertAppRazorMobileAndAccessibilityMarkup(string repoRoot)
    {
        var appPath = Path.Join(repoRoot, "src", "FamilyTree.Web", "Components", "App.razor");
        Check(File.Exists(appPath), "App.razor exists");
        var markup = File.ReadAllText(appPath);

        Check(markup.Contains("rel=\"manifest\" href=\"/manifest.webmanifest\"", StringComparison.Ordinal)
            && markup.Contains("rel=\"icon\" type=\"image/svg+xml\" href=\"/icons/familytree.svg\"", StringComparison.Ordinal)
            && markup.Contains("rel=\"apple-touch-icon\" sizes=\"180x180\" href=\"/icons/apple-touch-icon.png\"", StringComparison.Ordinal),
            "App.razor links /manifest.webmanifest, SVG favicon, and 180x180 PNG apple-touch-icon");
        Check(markup.Contains("name=\"theme-color\" content=\"#1f5d43\"", StringComparison.Ordinal),
            "App.razor sets theme-color meta tag");
        Check(markup.Contains("name=\"apple-mobile-web-app-capable\" content=\"yes\"", StringComparison.Ordinal)
            && markup.Contains("name=\"apple-mobile-web-app-status-bar-style\" content=\"default\"", StringComparison.Ordinal)
            && markup.Contains("name=\"apple-mobile-web-app-title\" content=\"FamilyTree\"", StringComparison.Ordinal),
            "App.razor sets Apple mobile web app meta tags");
        Check(markup.Contains("name=\"viewport\" content=\"width=device-width, initial-scale=1, viewport-fit=cover\"", StringComparison.Ordinal),
            "App.razor sets responsive zoomable mobile viewport");
        Check(!markup.Contains("user-scalable=no", StringComparison.OrdinalIgnoreCase)
            && !markup.Contains("maximum-scale=1", StringComparison.OrdinalIgnoreCase),
            "App.razor never blocks user zoom (WCAG 1.4.4)");
        Check(markup.Contains("min-height: 44px;", StringComparison.Ordinal)
            && markup.Contains("min-width: 44px;", StringComparison.Ordinal),
            "App.razor enforces >=44px mobile touch targets");
        Check(markup.Contains("skip-link", StringComparison.Ordinal)
            && markup.Contains("aria-label=\"Primary\"", StringComparison.Ordinal)
            && markup.Contains("aria-labelledby=\"sponsorship-heading\"", StringComparison.Ordinal)
            && markup.Contains("@sponsorship.Disclosure.Recipient", StringComparison.Ordinal)
            && markup.Contains(":focus-visible", StringComparison.Ordinal)
            && markup.Contains("prefers-reduced-motion: reduce", StringComparison.Ordinal),
            "App.razor includes WCAG 2.1 AA landmarks, recipient disclosure, skip link, focus-visible ring, and reduced-motion styles");
        Check(!markup.Contains("<form", StringComparison.OrdinalIgnoreCase)
            && !markup.Contains("<script", StringComparison.OrdinalIgnoreCase),
            "App.razor contains no embedded payment form or inline script");
    }

    private static void AssertReadinessDocumentation(string repoRoot)
    {
        var docPath = Path.Join(repoRoot, "docs", "pwa_mobile_sponsorship_readiness.md");
        Check(File.Exists(docPath), "readiness document exists");
        var doc = File.ReadAllText(docPath);

        foreach (var section in new[]
        {
            "Zero-private-cache threat model",
            "Fetch Standard browser limitation",
            "WCAG 2.1 AA",
            ">=44px",
            "Trusted Web Activity",
            "Capacitor",
            ".NET MAUI",
            "$0",
            "Sponsorship disclosures, receipts, and hosted billing boundaries"
        })
        {
            Check(doc.Contains(section, StringComparison.Ordinal),
                $"readiness doc covers required section/topic: {section}");
        }
    }

    private static void AssertSponsorshipBoundaryPolicyAndNonGatingInvariants()
    {
        var policy = SponsorshipBoundary.DefaultPolicy;
        Check(!policy.Disclosure.CollectsPaymentCredentials
            && !policy.Disclosure.GrantsPrivateFamilyAccess
            && !policy.Disclosure.ModifiesQuotasOrLimits
            && !policy.Disclosure.ClaimsTaxDeductibility,
            "default disclosure enforces zero credential collection, zero access gating, zero quota changes, and zero tax claims");
        Check(!string.IsNullOrWhiteSpace(policy.Disclosure.Recipient)
            && !string.IsNullOrWhiteSpace(policy.Disclosure.Purpose)
            && !string.IsNullOrWhiteSpace(policy.Disclosure.NonGatingGuarantee)
            && !string.IsNullOrWhiteSpace(policy.Disclosure.ReceiptPolicy)
            && !string.IsNullOrWhiteSpace(policy.Disclosure.PrivacyBoundary),
            "default disclosure includes recipient, purpose, non-gating guarantee, receipt policy, and privacy boundary");
        Check(!policy.HasPaymentCollectionForm, "policy never renders a payment collection form");
        Check(!policy.HasEnabledDirectDonation, "direct donations remain disabled by default");

        var enabledChannels = policy.EnabledChannels;
        Check(enabledChannels.Count == 0,
            "all in-product sponsorship channels remain disabled by default until M02/M03 and explicit owner approval");

        var githubChannel = policy.Channels.Single(c => c.Kind == SponsorshipChannelKind.GitHubSponsors);
        Check(!githubChannel.Enabled && githubChannel.RequiresOwnerApproval
            && githubChannel.HostedUrl == new Uri("https://github.com/sponsors/cyrusjamula")
            && githubChannel.ActiveHostedUrl is null,
            "GitHub Sponsors channel stays disabled and pending owner approval by default");

        var directChannel = policy.Channels.Single(c => c.Kind == SponsorshipChannelKind.DirectDonation);
        Check(!directChannel.Enabled && directChannel.RequiresOwnerApproval
            && directChannel.HostedUrl is null && directChannel.ActiveHostedUrl is null,
            "direct donation channel stays fail-closed until explicit owner approval");

        // Validate explicitly approved GitHub Sponsors & direct donation channels.
        var approvedGitHub = SponsorshipChannel.Create(
            SponsorshipChannelKind.GitHubSponsors,
            "GitHub Sponsors",
            new Uri("https://github.com/sponsors/cyrusjamula"),
            enabled: true,
            requiresOwnerApproval: false,
            "GitHub (hosted platform receipt)",
            "Owner-approved sponsorship channel");
        Check(approvedGitHub.ActiveHostedUrl == new Uri("https://github.com/sponsors/cyrusjamula"),
            "approved GitHub Sponsors channel exposes active HTTPS URL");

        var approvedDirect = SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation,
            "Approved Hosted Direct Donation",
            new Uri("https://donate.example.org/familytree"),
            enabled: true,
            requiresOwnerApproval: false,
            "Hosted Provider Receipt",
            "Voluntary support only");
        Check(approvedDirect.ActiveHostedUrl == new Uri("https://donate.example.org/familytree"),
            "approved direct donation exposes active HTTPS URL");
        var customPolicy = new SponsorshipPolicy(policy.Disclosure, [approvedGitHub, approvedDirect]);
        Check(customPolicy.HasEnabledDirectDonation && customPolicy.EnabledChannels.Count == 2,
            "policy reflects explicitly approved GitHub Sponsors and direct donation channels");

        var disabledWithValidUrl = SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation,
            "Pending Hosted Direct Donation",
            new Uri("https://donate.example.org/pending"),
            enabled: false,
            requiresOwnerApproval: true,
            "Hosted Provider Receipt",
            "Pending approval");
        Check(disabledWithValidUrl.ActiveHostedUrl is null && disabledWithValidUrl.HostedUrl is not null,
            "disabled channel suppresses active href even when preview URL is stored");

        // Reject invalid channel configurations fail-closed.
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.GitHubSponsors, "", new Uri("https://github.com/sponsors/cyrusjamula"),
            true, false, "GitHub", "Summary"), "blank display name rejected");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.GitHubSponsors, "GitHub Sponsors", new Uri("https://github.com/sponsors/cyrusjamula"),
            true, false, " ", "Summary"), "blank receipt issuer rejected");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.GitHubSponsors, "GitHub Sponsors", new Uri("https://github.com/sponsors/cyrusjamula"),
            true, false, "GitHub", ""), "blank disclosure summary rejected");
        Expect<InvalidOperationException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation, "Direct", new Uri("https://donate.example.org/x"),
            enabled: true, requiresOwnerApproval: true, "Provider", "Summary"),
            "cannot enable channel while owner approval is pending");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation, "Direct", null,
            enabled: true, requiresOwnerApproval: false, "Provider", "Summary"),
            "enabled channel requires hosted URL");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation, "Direct", new Uri("http://donate.example.org/x"),
            enabled: true, requiresOwnerApproval: false, "Provider", "Summary"),
            "non-HTTPS donation URL rejected");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation, "Direct", new Uri("/relative", UriKind.Relative),
            enabled: true, requiresOwnerApproval: false, "Provider", "Summary"),
            "relative donation URL rejected");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation, "Direct", new Uri("https://user:pass@donate.example.org/x"),
            enabled: true, requiresOwnerApproval: false, "Provider", "Summary"),
            "donation URL with embedded credentials rejected");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.GitHubSponsors, "GitHub Sponsors", new Uri("https://evil.example.org/sponsors/cyrusjamula"),
            enabled: true, requiresOwnerApproval: false, "GitHub", "Summary"),
            "GitHub Sponsors host must be github.com");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.GitHubSponsors, "GitHub Sponsors", new Uri("https://github.com:8443/sponsors/cyrusjamula"),
            enabled: true, requiresOwnerApproval: false, "GitHub", "Summary"),
            "GitHub Sponsors URL must use default HTTPS port");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.GitHubSponsors, "GitHub Sponsors", new Uri("https://github.com/cyrusjamula"),
            enabled: true, requiresOwnerApproval: false, "GitHub", "Summary"),
            "GitHub Sponsors path must start with /sponsors/");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.GitHubSponsors, "GitHub Sponsors", new Uri("https://github.com/sponsors/"),
            enabled: true, requiresOwnerApproval: false, "GitHub", "Summary"),
            "GitHub Sponsors path must specify an account after /sponsors/");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation, "Direct", new Uri("https://donate.example.org/pay?family=fictional"),
            enabled: true, requiresOwnerApproval: false, "Provider", "Summary"),
            "donation URL carrying genealogy query parameter rejected");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation, "Direct", new Uri("https://donate.example.org/pay?%66amily=fictional"),
            enabled: true, requiresOwnerApproval: false, "Provider", "Summary"),
            "donation URL carrying percent-encoded genealogy query parameter rejected");
        Expect<ArgumentException>(() => SponsorshipChannel.Create(
            SponsorshipChannelKind.DirectDonation, "Direct", new Uri("https://donate.example.org/pay#person=123"),
            enabled: true, requiresOwnerApproval: false, "Provider", "Summary"),
            "donation URL carrying genealogy fragment parameter rejected");

        // Runtime non-gating authorization invariants against real Domain BranchScopedAuthorization & FieldPrivacyPolicy.
        var familyId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var memberPrincipal = Guid.NewGuid();
        var outsiderPatronPrincipal = Guid.NewGuid();
        var allowedPersonA = new Person(Guid.NewGuid(), "Fictional Ancestor A");
        var allowedPersonB = new Person(Guid.NewGuid(), "Fictional Descendant B");
        var restrictedPersonC = new Person(Guid.NewGuid(), "Fictional Restricted C");
        var allowedRel = Relationship.Create(allowedPersonA.Id, allowedPersonB.Id, RelationKind.Parent);
        var restrictedRel = Relationship.Create(allowedPersonB.Id, restrictedPersonC.Id, RelationKind.Parent);

        var branchGrant = new BranchVisibilityGrant(
            PrincipalId: memberPrincipal,
            FamilyId: familyId,
            BranchId: branchId,
            State: MembershipState.Active,
            VisiblePeople: new HashSet<Guid> { allowedPersonA.Id, allowedPersonB.Id },
            VisibleRelationships: new HashSet<Guid> { allowedRel.Id });

        var memberAuth = new BranchScopedAuthorization(memberPrincipal, familyId, branchId, [branchGrant]);
        var outsiderAuth = new BranchScopedAuthorization(outsiderPatronPrincipal, familyId, branchId, [branchGrant]);

        var nonSponsor = new SponsorshipStatus(memberPrincipal, SponsorshipTier.None);
        var memberPatron = new SponsorshipStatus(memberPrincipal, SponsorshipTier.Patron, IsRecurring: true,
            ProviderName: "GitHub Sponsors", ProviderReceiptReference: "synthetic-receipt-001");
        var outsiderPatron = new SponsorshipStatus(outsiderPatronPrincipal, SponsorshipTier.Patron, IsRecurring: true,
            ProviderName: "GitHub Sponsors", ProviderReceiptReference: "synthetic-receipt-002");

        Check(!nonSponsor.IsActiveSponsor && memberPatron.IsActiveSponsor && outsiderPatron.IsActiveSponsor,
            "SponsorshipStatus tracks active tier without carrying payment credentials");

        var wrapped = new SponsorshipNonGatingAuthorization(outsiderAuth, outsiderPatron);
        Check(wrapped.SponsorStatus == outsiderPatron, "wrapper exposes sponsor metadata without altering authorization");

        // Even the highest recurring Patron tier cannot see restricted people or relationships.
        Check(!SponsorshipBoundary.AssertNonGatingPersonAccessAsync(
            outsiderAuth, outsiderPatronPrincipal, allowedPersonA.Id, outsiderPatron).GetAwaiter().GetResult(),
            "patron sponsorship never grants outsider access to private family person");
        Check(!SponsorshipBoundary.AssertNonGatingRelationshipAccessAsync(
            outsiderAuth, outsiderPatronPrincipal, allowedRel, outsiderPatron).GetAwaiter().GetResult(),
            "patron sponsorship never grants outsider access to private family relationship");

        // An active member who is also a Patron still cannot see restricted branch people or relationships.
        Check(SponsorshipBoundary.AssertNonGatingPersonAccessAsync(
            memberAuth, memberPrincipal, allowedPersonA.Id, memberPatron).GetAwaiter().GetResult(),
            "active member retains explicitly granted person access");
        Check(!SponsorshipBoundary.AssertNonGatingPersonAccessAsync(
            memberAuth, memberPrincipal, restrictedPersonC.Id, memberPatron).GetAwaiter().GetResult(),
            "patron sponsorship never expands an active member into restricted people");
        Check(SponsorshipBoundary.AssertNonGatingRelationshipAccessAsync(
            memberAuth, memberPrincipal, allowedRel, memberPatron).GetAwaiter().GetResult(),
            "active member retains explicitly granted relationship access");
        Check(!SponsorshipBoundary.AssertNonGatingRelationshipAccessAsync(
            memberAuth, memberPrincipal, restrictedRel, memberPatron).GetAwaiter().GetResult(),
            "patron sponsorship never expands an active member into restricted relationships");

        // Fail-closed invariant check: if an authorization source ever diverges, throw immediately.
        var tamperedPersonAuth = new FlippingAuthorization();
        Expect<InvalidOperationException>(() => SponsorshipBoundary.AssertNonGatingPersonAccessAsync(
            tamperedPersonAuth, memberPrincipal, restrictedPersonC.Id, memberPatron).GetAwaiter().GetResult(),
            "divergent person authorization triggers fail-closed sponsorship invariant error");
        var tamperedRelAuth = new FlippingAuthorization();
        Expect<InvalidOperationException>(() => SponsorshipBoundary.AssertNonGatingRelationshipAccessAsync(
            tamperedRelAuth, memberPrincipal, restrictedRel, memberPatron).GetAwaiter().GetResult(),
            "divergent relationship authorization triggers fail-closed sponsorship invariant error");

        // Field-level privacy invariant: sponsorship never unlocks BirthDate, Contact, Photograph, or MinorDetails.
        var fieldPolicy = new FieldPrivacyPolicy(familyId,
        [
            new FamilyFieldGrant(memberPrincipal, familyId, allowedPersonA.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName })
        ]);
        Check(SponsorshipBoundary.CanReadFieldIgnoringSponsorship(
            fieldPolicy, memberPrincipal, allowedPersonA.Id, ProfileField.DisplayName, memberPatron),
            "granted field stays readable");
        foreach (var restrictedField in new[] { ProfileField.BirthDate, ProfileField.Contact, ProfileField.Photograph, ProfileField.MinorDetails })
        {
            Check(!SponsorshipBoundary.CanReadFieldIgnoringSponsorship(
                fieldPolicy, memberPrincipal, allowedPersonA.Id, restrictedField, memberPatron),
                $"patron sponsorship never unlocks restricted profile field {restrictedField}");
            Check(!SponsorshipBoundary.CanReadFieldIgnoringSponsorship(
                fieldPolicy, outsiderPatronPrincipal, allowedPersonA.Id, restrictedField, outsiderPatron),
                $"outsider patron never reads restricted profile field {restrictedField}");
        }

        // Quota invariant: sponsorship never expands quotas.
        Check(SponsorshipBoundary.EvaluateQuotaIgnoringSponsorship(25, nonSponsor) == 25
            && SponsorshipBoundary.EvaluateQuotaIgnoringSponsorship(25, memberPatron) == 25,
            "sponsorship never expands baseline quotas");

        // Null/range argument guards.
        Expect<ArgumentNullException>(() => new SponsorshipNonGatingAuthorization(null!, memberPatron),
            "null inner authorization rejected");
        Expect<ArgumentNullException>(() => new SponsorshipNonGatingAuthorization(memberAuth, null!),
            "null sponsor status rejected");
        Expect<ArgumentNullException>(() => SponsorshipBoundary.AssertNonGatingPersonAccessAsync(
            null!, memberPrincipal, allowedPersonA.Id, memberPatron).GetAwaiter().GetResult(),
            "null authorization rejected on person check");
        Expect<ArgumentNullException>(() => SponsorshipBoundary.AssertNonGatingPersonAccessAsync(
            memberAuth, memberPrincipal, allowedPersonA.Id, null!).GetAwaiter().GetResult(),
            "null sponsor status rejected on person check");
        Expect<ArgumentNullException>(() => SponsorshipBoundary.AssertNonGatingRelationshipAccessAsync(
            null!, memberPrincipal, allowedRel, memberPatron).GetAwaiter().GetResult(),
            "null authorization rejected on relationship check");
        Expect<ArgumentNullException>(() => SponsorshipBoundary.AssertNonGatingRelationshipAccessAsync(
            memberAuth, memberPrincipal, null!, memberPatron).GetAwaiter().GetResult(),
            "null relationship rejected on relationship check");
        Expect<ArgumentNullException>(() => SponsorshipBoundary.AssertNonGatingRelationshipAccessAsync(
            memberAuth, memberPrincipal, allowedRel, null!).GetAwaiter().GetResult(),
            "null sponsor status rejected on relationship check");
        Expect<ArgumentNullException>(() => SponsorshipBoundary.CanReadFieldIgnoringSponsorship(
            null!, memberPrincipal, allowedPersonA.Id, ProfileField.DisplayName, memberPatron),
            "null field policy rejected");
        Expect<ArgumentNullException>(() => SponsorshipBoundary.CanReadFieldIgnoringSponsorship(
            fieldPolicy, memberPrincipal, allowedPersonA.Id, ProfileField.DisplayName, null!),
            "null sponsor status rejected on field check");
        Expect<ArgumentOutOfRangeException>(() => SponsorshipBoundary.EvaluateQuotaIgnoringSponsorship(-1, memberPatron),
            "negative quota rejected");
        Expect<ArgumentNullException>(() => SponsorshipBoundary.EvaluateQuotaIgnoringSponsorship(10, null!),
            "null sponsor status rejected on quota check");
    }

    private sealed class FlippingAuthorization : IFamilyAuthorization
    {
        private int _calls;

        public Task<bool> CanSeePersonAsync(Guid viewerId, Guid personId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_calls++ % 2 == 1);

        public Task<bool> CanSeeRelationshipAsync(Guid viewerId, Relationship relationship, CancellationToken cancellationToken = default) =>
            Task.FromResult(_calls++ % 2 == 1);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Join(dir.FullName, "src", "FamilyTree.Web", "wwwroot", "sw.js")) &&
                File.Exists(Path.Join(dir.FullName, "docs", "pwa_mobile_sponsorship_readiness.md")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("FamilyTree repository root not found.");
    }

    private static void Expect<TException>(Action action, string reason) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name}: {reason}");
    }

    private static void Check(bool accepted, string reason)
    {
        if (!accepted)
        {
            throw new InvalidOperationException(reason);
        }
    }
}
