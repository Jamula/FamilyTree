namespace FamilyTree.Domain;

/// <summary>
/// Validates static IdP configuration only, NOT JWTs. A future OIDC/JWT
/// handler must independently verify signature, trusted discovery keys,
/// issuer, audience, nonce where applicable, time bounds and auth flow.
/// Never use this policy alone to authenticate a caller.
/// </summary>
public sealed record TrustedOidcIssuer(string Issuer, string Audience);

public sealed class OidcConfigurationGuard
{
    /// <summary>
    /// Microsoft consumer (personal Microsoft account / MSA) tenant identifier.
    /// Rejected by default; permitted only when explicitly opted in.
    /// </summary>
    public static readonly Guid ConsumerMicrosoftTenantId =
        Guid.Parse("9188040d-6c67-4c5b-b112-36a304b66dad");

    /// <summary>
    /// Exact canonical v2.0 issuer URI for consumer Microsoft accounts.
    /// </summary>
    public const string ConsumerMicrosoftIssuer =
        "https://login.microsoftonline.com/9188040d-6c67-4c5b-b112-36a304b66dad/v2.0";

    private readonly TrustedOidcIssuer[] _issuers;

    public OidcConfigurationGuard(
        IEnumerable<TrustedOidcIssuer> trustedIssuers,
        bool allowConsumerMicrosoftTenant = false)
    {
        ArgumentNullException.ThrowIfNull(trustedIssuers);
        _issuers = trustedIssuers.ToArray();
        if (_issuers.Length == 0 || _issuers.Length > 8 ||
            _issuers.Any(x => !IsSafeIssuer(x.Issuer, allowConsumerMicrosoftTenant) ||
                string.IsNullOrWhiteSpace(x.Audience) ||
                x.Audience.Length > 256 ||
                x.Audience.Any(char.IsWhiteSpace)) ||
            _issuers.GroupBy(x => (x.Issuer, x.Audience)).Any(g => g.Count() > 1))
            throw new ArgumentException("A nonempty, exact OIDC issuer and audience allowlist is required.");
    }

    /// <summary>
    /// Post-verification defense-in-depth only. Never pass token strings
    /// or unverified claims here to make an authentication decision.
    /// </summary>
    public bool IsTrustedVerifiedIssuerAndAudience(string? verifiedIssuer,
        string? verifiedAudience) =>
        _issuers.Any(x => string.Equals(x.Issuer, verifiedIssuer,
                StringComparison.Ordinal) &&
            string.Equals(x.Audience, verifiedAudience, StringComparison.Ordinal));

    /// <summary>
    /// Post-verification defense-in-depth for Microsoft v2.0 tokens.
    /// Verifies exact issuer and audience membership in the allowlist and
    /// confirms the verified <c>tid</c> claim matches the issuer tenant GUID.
    /// </summary>
    public bool IsTrustedVerifiedMicrosoftToken(
        string? verifiedIssuer,
        string? verifiedAudience,
        string? verifiedTenantId) =>
        IsTrustedVerifiedIssuerAndAudience(verifiedIssuer, verifiedAudience) &&
        TryGetMicrosoftTenantId(verifiedIssuer, out var expectedTenant) &&
        Guid.TryParseExact(verifiedTenantId, "D", out var claimTenant) &&
        claimTenant == expectedTenant;

    /// <summary>
    /// Extracts the exact Microsoft tenant GUID from a canonical v2.0 issuer URI.
    /// Rejects wildcard paths (<c>common</c>, <c>organizations</c>, <c>consumers</c>)
    /// and empty GUIDs.
    /// </summary>
    public static bool TryGetMicrosoftTenantId(string? issuer, out Guid tenantId)
    {
        tenantId = Guid.Empty;
        if (!TryParseHttpsBaseUri(issuer, out var url) ||
            !string.Equals(url!.Host, "login.microsoftonline.com", StringComparison.Ordinal))
            return false;

        var parts = url.AbsolutePath.Trim('/').Split('/');
        if (parts.Length != 2 ||
            !Guid.TryParseExact(parts[0], "D", out var parsed) ||
            parsed == Guid.Empty ||
            !string.Equals(issuer, $"https://login.microsoftonline.com/{parsed:D}/v2.0",
                StringComparison.Ordinal))
            return false;

        tenantId = parsed;
        return true;
    }

    public static bool IsConsumerMicrosoftIssuer(string? issuer) =>
        string.Equals(issuer, ConsumerMicrosoftIssuer, StringComparison.Ordinal);

    private static bool TryParseHttpsBaseUri(string? issuer, out Uri? url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(issuer) || issuer.Length > 256 ||
            !Uri.TryCreate(issuer, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps || !parsed.IsDefaultPort ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
            return false;
        url = parsed;
        return true;
    }

    private static bool IsSafeIssuer(string? issuer, bool allowConsumerMicrosoftTenant)
    {
        if (!TryParseHttpsBaseUri(issuer, out var url))
            return false;

        // Explicit provider allowlisting avoids trusting attacker-controlled
        // discovery hosts, wildcard tenants and loopback issuers.
        if (string.Equals(url!.Host, "accounts.google.com", StringComparison.Ordinal))
            return string.Equals(issuer, "https://accounts.google.com",
                StringComparison.Ordinal);

        if (TryGetMicrosoftTenantId(issuer, out var tenantId))
            return tenantId != ConsumerMicrosoftTenantId || allowConsumerMicrosoftTenant;

        return false;
    }
}
