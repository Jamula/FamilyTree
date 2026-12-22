using FamilyTree.Domain;

namespace FamilyTree.Web;

public enum SponsorshipTier
{
    None = 0,
    Supporter = 1,
    Sustainer = 2,
    Patron = 3
}

public enum SponsorshipChannelKind
{
    GitHubSponsors = 0,
    DirectDonation = 1
}

/// <summary>
/// Voluntary open-source sponsorship status. Provider name and receipt reference,
/// when present, are bounded and non-sensitive. Tier, provider, and receipt are
/// never authorization inputs and never confer private family access or quotas.
/// </summary>
public sealed record SponsorshipStatus(
    Guid PrincipalId,
    SponsorshipTier Tier,
    bool IsRecurring = false,
    string? ProviderName = null,
    string? ProviderReceiptReference = null)
{
    private string? _providerName = RequireBoundedMetadata(ProviderName, nameof(ProviderName));
    private string? _providerReceiptReference = RequireBoundedMetadata(ProviderReceiptReference, nameof(ProviderReceiptReference));

    public string? ProviderName
    {
        get => _providerName;
        init => _providerName = RequireBoundedMetadata(value, nameof(ProviderName));
    }

    public string? ProviderReceiptReference
    {
        get => _providerReceiptReference;
        init => _providerReceiptReference = RequireBoundedMetadata(value, nameof(ProviderReceiptReference));
    }

    public bool IsActiveSponsor => Tier != SponsorshipTier.None;

    private static string? RequireBoundedMetadata(string? value, string paramName)
    {
        if (value is null)
            return null;

        if (value.Length > 80)
            throw new ArgumentException(
                "Sponsorship provider metadata must be at most 80 characters.",
                paramName);

        if (SponsorshipSensitiveIdentifiers.ContainsToken(value))
            throw new ArgumentException(
                "Sponsorship provider metadata must not contain genealogy or credential identifiers.",
                paramName);

        if (value.Contains('@'))
            throw new ArgumentException(
                "Sponsorship provider metadata must not contain an email address.",
                paramName);

        if (ContainsPaymentDigitRun(value))
            throw new ArgumentException(
                "Sponsorship provider metadata must not contain a 13-19 digit payment number.",
                paramName);

        return value;
    }

    private static bool ContainsPaymentDigitRun(string value)
    {
        var run = 0;
        foreach (var ch in value)
        {
            if (ch is >= '0' and <= '9')
            {
                run++;
                if (run >= 13)
                    return true;
            }
            else
            {
                run = 0;
            }
        }

        return false;
    }
}

/// <summary>
/// Transparent disclosure and hosted-billing boundary for optional sponsorship.
/// </summary>
public sealed record SponsorshipDisclosure(
    string Recipient,
    string Purpose,
    string NonGatingGuarantee,
    string ReceiptPolicy,
    string PrivacyBoundary)
{
    public bool CollectsPaymentCredentials => false;
    public bool GrantsPrivateFamilyAccess => false;
    public bool ModifiesQuotasOrLimits => false;
    public bool ClaimsTaxDeductibility => false;
}

/// <summary>
/// Hosted external sponsorship or donation channel. Direct donation channels
/// fail closed while owner approval is pending. Every hosted URL must be absolute
/// HTTPS without credentials, local app hosts, or FamilyTree access routes, and
/// must not carry genealogy or credential identifiers in the path, query, or fragment.
/// </summary>
public sealed record SponsorshipChannel
{
    private static readonly string[] AccessRoutePrefixes =
    [
        "/api", "/auth", "/private", "/signout", "/logout"
    ];

    public SponsorshipChannelKind Kind { get; }
    public string DisplayName { get; }
    public Uri? HostedUrl { get; }
    public bool Enabled { get; }
    public bool RequiresOwnerApproval { get; }
    public string ReceiptIssuer { get; }
    public string DisclosureSummary { get; }
    public Uri? ActiveHostedUrl => Enabled ? HostedUrl : null;

    private SponsorshipChannel(
        SponsorshipChannelKind kind,
        string displayName,
        Uri? hostedUrl,
        bool enabled,
        bool requiresOwnerApproval,
        string receiptIssuer,
        string disclosureSummary)
    {
        Kind = kind;
        DisplayName = displayName;
        HostedUrl = hostedUrl;
        Enabled = enabled;
        RequiresOwnerApproval = requiresOwnerApproval;
        ReceiptIssuer = receiptIssuer;
        DisclosureSummary = disclosureSummary;
    }

    public static SponsorshipChannel Create(
        SponsorshipChannelKind kind,
        string displayName,
        Uri? hostedUrl,
        bool enabled,
        bool requiresOwnerApproval,
        string receiptIssuer,
        string disclosureSummary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptIssuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(disclosureSummary);

        if (enabled && requiresOwnerApproval)
            throw new InvalidOperationException(
                "A sponsorship channel cannot be enabled while explicit owner approval is still required.");

        if (enabled && hostedUrl is null)
            throw new ArgumentException(
                "An enabled sponsorship channel requires an HTTPS hosted provider URL.",
                nameof(hostedUrl));

        if (hostedUrl is not null)
            ValidateHostedUrl(kind, hostedUrl);

        return new SponsorshipChannel(
            kind,
            displayName.Trim(),
            hostedUrl,
            enabled,
            requiresOwnerApproval,
            receiptIssuer.Trim(),
            disclosureSummary.Trim());
    }

    private static void ValidateHostedUrl(SponsorshipChannelKind kind, Uri hostedUrl)
    {
        if (!hostedUrl.IsAbsoluteUri || hostedUrl.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException(
                "Sponsorship URLs must be absolute HTTPS URLs.", nameof(hostedUrl));

        if (!string.IsNullOrEmpty(hostedUrl.UserInfo))
            throw new ArgumentException(
                "Sponsorship URLs must not embed credentials.", nameof(hostedUrl));

        if (IsBlockedHost(hostedUrl))
            throw new ArgumentException(
                "Sponsorship URLs must not target a local app host.", nameof(hostedUrl));

        if (TargetsAccessRoute(hostedUrl))
            throw new ArgumentException(
                "Sponsorship URLs must not target FamilyTree access routes.", nameof(hostedUrl));

        if (kind == SponsorshipChannelKind.GitHubSponsors && !HasValidGitHubSponsorsAccount(hostedUrl))
            throw new ArgumentException(
                "GitHub Sponsors channels must point to https://github.com/sponsors/<account>.",
                nameof(hostedUrl));

        if (ContainsSensitiveQueryOrFragment(hostedUrl))
            throw new ArgumentException(
                "Sponsorship URLs must not carry family, identity, or credential parameters.",
                nameof(hostedUrl));

        if (ContainsSensitivePathSegment(hostedUrl))
            throw new ArgumentException(
                "Sponsorship URLs must not carry family, identity, or credential path segments.",
                nameof(hostedUrl));
    }

    private static bool IsBlockedHost(Uri hostedUrl) => IsBlockedHostName(hostedUrl.Host);

    private static bool IsBlockedHostName(string host)
    {
        var normalized = host.Trim().TrimEnd('.');
        if (normalized.Length >= 2 && normalized[0] == '[' && normalized[^1] == ']')
            normalized = normalized[1..^1];

        return normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("::1", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TargetsAccessRoute(Uri hostedUrl)
    {
        foreach (var path in PathVariants(hostedUrl))
        {
            var canonical = CanonicalPath(path);
            if (AccessRoutePrefixes.Any(prefix =>
                    canonical.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                    canonical.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    private static bool HasValidGitHubSponsorsAccount(Uri hostedUrl)
    {
        if (!string.Equals(hostedUrl.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            !hostedUrl.IsDefaultPort)
            return false;

        foreach (var path in PathVariants(hostedUrl))
        {
            if (!TryReadGitHubAccount(path, out _))
                return false;
        }

        return true;
    }

    private static bool TryReadGitHubAccount(string path, out string account)
    {
        account = "";
        var parts = Unescape(path).Split('/');
        if (parts.Length < 3 || !parts[1].Equals("sponsors", StringComparison.OrdinalIgnoreCase))
            return false;

        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i] is "." or "..")
                return false;
        }

        account = parts[2];
        return IsGitHubLogin(account);
    }

    private static bool IsGitHubLogin(string account)
    {
        if (account.Length is < 1 or > 39 || account[0] == '-' || account[^1] == '-')
            return false;

        var previousHyphen = false;
        foreach (var ch in account)
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                previousHyphen = false;
                continue;
            }

            if (ch == '-' && !previousHyphen)
            {
                previousHyphen = true;
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool ContainsSensitiveQueryOrFragment(Uri hostedUrl) =>
        SponsorshipSensitiveIdentifiers.ContainsToken(Unescape(hostedUrl.Query + hostedUrl.Fragment));

    private static bool ContainsSensitivePathSegment(Uri hostedUrl)
    {
        foreach (var path in PathVariants(hostedUrl))
        {
            foreach (var segment in Unescape(path).Split('/'))
            {
                            var candidate = segment.Trim().TrimEnd('.');
                            if (candidate.Length == 0)
                    continue;
                            if (SponsorshipSensitiveIdentifiers.IsToken(candidate))
                    return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> PathVariants(Uri hostedUrl)
    {
        yield return hostedUrl.AbsolutePath;
        yield return hostedUrl.LocalPath;
        yield return RawPath(hostedUrl);
    }

    private static string CanonicalPath(string path)
    {
        var decoded = Unescape(path);
        while (decoded.Contains("//", StringComparison.Ordinal))
            decoded = decoded.Replace("//", "/", StringComparison.Ordinal);
            var segments = decoded.Split('/');
            for (var i = 0; i < segments.Length; i++)
                segments[i] = segments[i].TrimEnd('.');
            decoded = string.Join('/', segments);
            while (decoded.Contains("//", StringComparison.Ordinal))
                decoded = decoded.Replace("//", "/", StringComparison.Ordinal);
        if (decoded.Length > 1)
            decoded = decoded.TrimEnd('/');
        return decoded;
    }

    private static string RawPath(Uri hostedUrl)
    {
        var original = hostedUrl.OriginalString;
        var start = original.IndexOf("://", StringComparison.Ordinal);
        start = start >= 0 ? start + 3 : 0;
        while (start < original.Length && original[start] is not ('/' or '?' or '#'))
            start++;
        if (start >= original.Length || original[start] is '?' or '#')
            return "/";

        var end = start + 1;
        while (end < original.Length && original[end] is not ('?' or '#'))
            end++;
        return original[start..end];
    }

    private static string Unescape(string value) =>
        string.IsNullOrEmpty(value) ? value : Uri.UnescapeDataString(value);
}

public sealed record SponsorshipPolicy(
    SponsorshipDisclosure Disclosure,
    IReadOnlyList<SponsorshipChannel> Channels)
{
    public IReadOnlyList<SponsorshipChannel> EnabledChannels =>
        Channels.Where(channel => channel.Enabled).ToArray();

    public bool HasEnabledDirectDonation =>
        Channels.Any(channel => channel.Kind == SponsorshipChannelKind.DirectDonation && channel.Enabled);

    public bool HasPaymentCollectionForm => false;
}

/// <summary>
/// Architectural enforcement wrapper: delegates every authorization decision
/// solely to the underlying server-side <see cref="IFamilyAuthorization"/>.
/// Tier, provider name, and receipt reference are never consulted.
/// </summary>
public sealed class SponsorshipNonGatingAuthorization : IFamilyAuthorization
{
    private readonly IFamilyAuthorization _inner;
    private readonly SponsorshipStatus _sponsorStatus;

    public SponsorshipNonGatingAuthorization(
        IFamilyAuthorization inner,
        SponsorshipStatus sponsorStatus)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _sponsorStatus = sponsorStatus ?? throw new ArgumentNullException(nameof(sponsorStatus));
    }

    public SponsorshipStatus SponsorStatus => _sponsorStatus;

    public Task<bool> CanSeePersonAsync(
        Guid viewerId,
        Guid personId,
        CancellationToken cancellationToken = default) =>
        _inner.CanSeePersonAsync(viewerId, personId, cancellationToken);

    public Task<bool> CanSeeRelationshipAsync(
        Guid viewerId,
        Relationship relationship,
        CancellationToken cancellationToken = default) =>
        _inner.CanSeeRelationshipAsync(viewerId, relationship, cancellationToken);
}

/// <summary>
/// Central policy and runtime invariant checks guaranteeing that voluntary
/// sponsorship never grants, expands, or unlocks private family data, branches,
/// profile fields, or quotas.
/// </summary>
public static class SponsorshipBoundary
{
    public static SponsorshipPolicy DefaultPolicy { get; } = new(
        new SponsorshipDisclosure(
            Recipient: "FamilyTree open-source maintainers (Jamula)",
            Purpose: "Voluntary support for open-source maintenance; FamilyTree hosting remains $0 incremental.",
            NonGatingGuarantee: "Sponsorship or donations never grant, expand, or unlock private family records, branches, profile fields, search, exports, or quotas.",
            ReceiptPolicy: "Receipts, billing records, and refunds are handled exclusively by the external hosted platform provider; FamilyTree never collects card or bank credentials or issues tax-deductible receipts.",
            PrivacyBoundary: "Do not include real family names, genealogical details, or account credentials in sponsorship notes or public acknowledgments."),
        [
            SponsorshipChannel.Create(
                kind: SponsorshipChannelKind.GitHubSponsors,
                displayName: "GitHub Sponsors",
                hostedUrl: new Uri("https://github.com/sponsors/cyrusjamula"),
                enabled: false,
                requiresOwnerApproval: true,
                receiptIssuer: "GitHub (hosted platform receipt)",
                disclosureSummary: "Optional one-time or recurring open-source sponsorship metadata in .github/FUNDING.yml; in-product activation stays disabled until M02/M03 and explicit owner approval; non-tax-deductible unless independently stated by your jurisdiction"),
            SponsorshipChannel.Create(
                kind: SponsorshipChannelKind.DirectDonation,
                displayName: "Direct donations",
                hostedUrl: null,
                enabled: false,
                requiresOwnerApproval: true,
                receiptIssuer: "External hosted provider (unconfigured)",
                disclosureSummary: "Not activated; requires explicit owner approval for hosted provider, fees, tax/legal review, and $0 hosting compliance")
        ]);

    public static async Task<bool> AssertNonGatingPersonAccessAsync(
        IFamilyAuthorization authorization,
        Guid viewerId,
        Guid personId,
        SponsorshipStatus sponsorStatus,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(sponsorStatus);

        var baseline = await authorization.CanSeePersonAsync(viewerId, personId, cancellationToken);
        var wrapped = new SponsorshipNonGatingAuthorization(authorization, sponsorStatus);
        var withSponsorship = await wrapped.CanSeePersonAsync(viewerId, personId, cancellationToken);

        if (withSponsorship != baseline)
            throw new InvalidOperationException(
                "Sponsorship invariant violated: person visibility diverged from server-side authorization.");

        return baseline;
    }

    public static async Task<bool> AssertNonGatingRelationshipAccessAsync(
        IFamilyAuthorization authorization,
        Guid viewerId,
        Relationship relationship,
        SponsorshipStatus sponsorStatus,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(relationship);
        ArgumentNullException.ThrowIfNull(sponsorStatus);

        var baseline = await authorization.CanSeeRelationshipAsync(viewerId, relationship, cancellationToken);
        var wrapped = new SponsorshipNonGatingAuthorization(authorization, sponsorStatus);
        var withSponsorship = await wrapped.CanSeeRelationshipAsync(viewerId, relationship, cancellationToken);

        if (withSponsorship != baseline)
            throw new InvalidOperationException(
                "Sponsorship invariant violated: relationship visibility diverged from server-side authorization.");

        return baseline;
    }

    public static bool CanReadFieldIgnoringSponsorship(
        FieldPrivacyPolicy policy,
        Guid principalId,
        Guid personId,
        ProfileField field,
        SponsorshipStatus sponsorStatus)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(sponsorStatus);

        return policy.CanRead(principalId, personId, field);
    }

    public static int EvaluateQuotaIgnoringSponsorship(
        int baselineQuota,
        SponsorshipStatus sponsorStatus)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(baselineQuota);
        ArgumentNullException.ThrowIfNull(sponsorStatus);

        return baselineQuota;
    }

    /// <summary>
    /// Runs authorized search and get while accepting sponsorship status and
    /// ignoring tier, provider, and receipt. A receipt is never an authorization input.
    /// </summary>
    public static async Task<SponsorshipNeutralQueryResult> AssertNonGatingSearchAsync(
        Guid principalId,
        IEnumerable<Person> people,
        string? text,
        MembershipScopedAuthorization authorization,
        FieldPrivacyPolicy fieldPolicy,
        SponsorshipStatus sponsorStatus,
        Guid personId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(fieldPolicy);
        ArgumentNullException.ThrowIfNull(sponsorStatus);

        var search = await AuthorizedFamilyQuery.SearchAsync(
            principalId, people, text, authorization, fieldPolicy, cancellationToken);
        var get = await AuthorizedFamilyQuery.GetAsync(
            principalId, personId, people, authorization, fieldPolicy, cancellationToken);
        return new SponsorshipNeutralQueryResult(search, get);
    }
}

/// <summary>
/// Authorized search and get results produced without consulting sponsorship.
/// </summary>
public sealed record SponsorshipNeutralQueryResult(
    IReadOnlyList<AuthorizedPersonSummary> SearchResults,
    AuthorizedPersonSummary? GetResult);

file static class SponsorshipSensitiveIdentifiers
{
    private static readonly string[] Tokens =
    [
        "family", "person", "branch", "gedcom", "token", "cookie", "email", "birth", "dob",
        "phone", "password", "session", "authorization", "photograph", "minor"
    ];

    public static bool ContainsToken(string value)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        foreach (var token in Tokens)
        {
            if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static bool IsToken(string segment) =>
        Tokens.Any(token => segment.Equals(token, StringComparison.OrdinalIgnoreCase));
}
