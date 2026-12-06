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
/// Voluntary open-source sponsorship status. Never carries payment credentials
/// or genealogy data, and never confers private family access or quotas.
/// </summary>
public sealed record SponsorshipStatus(
    Guid PrincipalId,
    SponsorshipTier Tier,
    bool IsRecurring = false,
    string? ProviderName = null,
    string? ProviderReceiptReference = null)
{
    public bool IsActiveSponsor => Tier != SponsorshipTier.None;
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
/// fail closed while owner approval is pending, and all URLs reject non-HTTPS
/// schemes, credentials, or genealogy-identifying query/fragment parameters.
/// </summary>
public sealed record SponsorshipChannel
{
    private static readonly string[] ForbiddenUrlTokens =
    [
        "family", "person", "branch", "gedcom", "token", "cookie", "email", "birth", "dob"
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

        if (kind == SponsorshipChannelKind.GitHubSponsors &&
            (!string.Equals(hostedUrl.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
             !hostedUrl.IsDefaultPort ||
             !hostedUrl.AbsolutePath.StartsWith("/sponsors/", StringComparison.OrdinalIgnoreCase) ||
             hostedUrl.AbsolutePath.Length <= "/sponsors/".Length))
        {
            throw new ArgumentException(
                "GitHub Sponsors channels must point to https://github.com/sponsors/<account>.",
                nameof(hostedUrl));
        }

        var queryAndFragment = Uri.UnescapeDataString(hostedUrl.Query + hostedUrl.Fragment).ToLowerInvariant();
        if (ForbiddenUrlTokens.Any(token => queryAndFragment.Contains(token, StringComparison.Ordinal)))
            throw new ArgumentException(
                "Sponsorship URLs must not carry family, identity, or credential parameters.",
                nameof(hostedUrl));
    }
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
/// solely to the underlying server-side <see cref="IFamilyAuthorization"/> and
/// structurally ignores sponsorship or donation status.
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
}
