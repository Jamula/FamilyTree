using System.Collections.Frozen;

namespace FamilyTree.Mcp;

/// <summary>
/// Permitted local synthetic MCP scopes. Private, administrative, approval,
/// and publication scopes are never granted in the local demo boundary.
/// </summary>
public static class McpScopes
{
    public const string ReadDemo = "demo:read";
    public const string DraftCreate = "demo:draft:create";
    public const string DraftUpdate = "demo:draft:update";
    public const string DraftLink = "demo:draft:link";
    public const string DraftRead = "demo:draft:read";

    public static readonly FrozenSet<string> LocalDemoScopes =
        new[]
        {
            ReadDemo,
            DraftCreate,
            DraftUpdate,
            DraftLink,
            DraftRead
        }.ToFrozenSet(StringComparer.Ordinal);
}

/// <summary>
/// Explicit, time-bounded, revocable user consent bound to a specific user,
/// agent, and family tenant.
/// </summary>
public sealed class McpConsentRecord
{
    private readonly object _gate = new();
    private bool _revoked;

    public McpConsentRecord(
        Guid consentId,
        string userId,
        string agentId,
        string tenantFamilyId,
        IReadOnlySet<McpCapability> consentedCapabilities,
        IReadOnlySet<string> consentedScopes,
        DateTimeOffset grantedAtUtc,
        DateTimeOffset expiresAtUtc)
    {
        ConsentId = consentId;
        UserId = userId ?? string.Empty;
        AgentId = agentId ?? string.Empty;
        TenantFamilyId = tenantFamilyId ?? string.Empty;
        ConsentedCapabilities = (consentedCapabilities ??
            Array.Empty<McpCapability>().ToFrozenSet()).ToFrozenSet();
        ConsentedScopes = (consentedScopes ??
            Array.Empty<string>().ToFrozenSet(StringComparer.Ordinal))
            .ToFrozenSet(StringComparer.Ordinal);
        GrantedAtUtc = grantedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid ConsentId { get; }
    public string UserId { get; }
    public string AgentId { get; }
    public string TenantFamilyId { get; }
    public FrozenSet<McpCapability> ConsentedCapabilities { get; }
    public FrozenSet<string> ConsentedScopes { get; }
    public DateTimeOffset GrantedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }

    public bool IsRevoked
    {
        get
        {
            lock (_gate) return _revoked;
        }
    }

    public bool Revoke()
    {
        lock (_gate)
        {
            if (_revoked) return false;
            _revoked = true;
            return true;
        }
    }

    public bool IsActiveAt(DateTimeOffset nowUtc)
    {
        lock (_gate)
            return !_revoked && nowUtc >= GrantedAtUtc && nowUtc < ExpiresAtUtc;
    }
}

public sealed record McpIdentityBindingRequest(
    string UserId,
    string AgentId,
    string TenantFamilyId,
    bool IsServerVerified,
    IReadOnlySet<McpCapability> RequestedCapabilities,
    IReadOnlySet<string> RequestedScopes,
    McpConsentRecord? Consent);

public sealed record McpSessionIdentity(
    Guid SessionId,
    string UserId,
    string AgentId,
    string TenantFamilyId,
    bool IsServerVerified,
    DateTimeOffset BoundAtUtc,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// An active user+agent session bound to server-verified identity, explicit
/// consent, negotiated local capabilities, and negotiated scopes.
/// </summary>
public sealed class McpBoundAgentSession
{
    private readonly object _gate = new();
    private readonly McpConsentRecord _consent;
    private bool _revoked;

    internal McpBoundAgentSession(
        McpSessionIdentity identity,
        McpNegotiatedCapabilities capabilities,
        FrozenSet<string> grantedScopes,
        McpConsentRecord consent)
    {
        Identity = identity;
        Capabilities = capabilities;
        GrantedScopes = grantedScopes;
        _consent = consent;
    }

    public McpSessionIdentity Identity { get; }
    public McpNegotiatedCapabilities Capabilities { get; }
    public FrozenSet<string> GrantedScopes { get; }

    public bool IsRevoked
    {
        get
        {
            lock (_gate) return _revoked || _consent.IsRevoked;
        }
    }

    public bool Revoke()
    {
        lock (_gate)
        {
            if (_revoked) return false;
            _revoked = true;
            Capabilities.RevokeAll();
            return true;
        }
    }

    public bool RevokeCapability(McpCapability capability) =>
        Capabilities.Revoke(capability);

    public bool IsActiveAt(DateTimeOffset nowUtc)
    {
        lock (_gate)
            return !_revoked &&
                   Identity.IsServerVerified &&
                   _consent.IsActiveAt(nowUtc) &&
                   nowUtc >= Identity.BoundAtUtc &&
                   nowUtc < Identity.ExpiresAtUtc;
    }

    public bool Allows(McpCapability capability, DateTimeOffset nowUtc) =>
        IsActiveAt(nowUtc) && McpCapabilityPolicy.Allows(Capabilities, capability);

    public bool HasScope(string scope, DateTimeOffset nowUtc) =>
        IsActiveAt(nowUtc) &&
        McpScopes.LocalDemoScopes.Contains(scope) &&
        GrantedScopes.Contains(scope);

    public bool AllowsPrivateAccess(DateTimeOffset nowUtc) => false;
}

public sealed record McpIdentityBindingResult(
    bool Succeeded,
    McpBoundAgentSession? Session,
    string ReasonCode,
    string? PublicError);

/// <summary>
/// Binds a server-verified user and agent identity to explicit consent,
/// negotiated local capabilities, and allowed scopes. Fails closed on any
/// unverified, mismatched, expired, revoked, or empty grant.
/// </summary>
public static class McpIdentityBinder
{
    public static readonly TimeSpan MaxConsentLifetime = TimeSpan.FromHours(24);

    public static McpIdentityBindingResult Bind(
        McpIdentityBindingRequest? request,
        DateTimeOffset nowUtc)
    {
        if (request is null)
            return Fail("invalid_request");
        if (!request.IsServerVerified)
            return Fail("identity_unverified");
        if (!IsValidIdentifier(request.UserId) ||
            !IsValidIdentifier(request.AgentId) ||
            !IsValidIdentifier(request.TenantFamilyId))
            return Fail("invalid_identifier");
        if (string.Equals(request.UserId, request.AgentId, StringComparison.OrdinalIgnoreCase))
            return Fail("agent_user_impersonation");
        if (request.RequestedCapabilities is null || request.RequestedScopes is null)
            return Fail("invalid_request");

        var consent = request.Consent;
        if (consent is null || consent.ConsentId == Guid.Empty)
            return Fail("consent_missing");
        if (!string.Equals(consent.UserId, request.UserId, StringComparison.Ordinal) ||
            !string.Equals(consent.AgentId, request.AgentId, StringComparison.Ordinal) ||
            !string.Equals(consent.TenantFamilyId, request.TenantFamilyId, StringComparison.Ordinal))
            return Fail("consent_binding_mismatch");

        var lifetime = consent.ExpiresAtUtc - consent.GrantedAtUtc;
        if (lifetime <= TimeSpan.Zero || lifetime > MaxConsentLifetime)
            return Fail("consent_lifetime_invalid");
        if (!consent.IsActiveAt(nowUtc))
            return Fail("consent_inactive");

        var negotiated = McpCapabilityPolicy.Negotiate(new McpCapabilityOffer(
            request.AgentId,
            request.RequestedCapabilities,
            consent.ConsentedCapabilities));
        var grantedScopes = request.RequestedScopes
            .Where(McpScopes.LocalDemoScopes.Contains)
            .Where(consent.ConsentedScopes.Contains)
            .ToFrozenSet(StringComparer.Ordinal);

        if (negotiated.Granted.Count == 0 || grantedScopes.Count == 0)
            return Fail("no_permitted_grant");

        var identity = new McpSessionIdentity(
            Guid.NewGuid(),
            request.UserId,
            request.AgentId,
            request.TenantFamilyId,
            IsServerVerified: true,
            BoundAtUtc: nowUtc,
            ExpiresAtUtc: consent.ExpiresAtUtc);

        return new McpIdentityBindingResult(
            Succeeded: true,
            Session: new McpBoundAgentSession(identity, negotiated, grantedScopes, consent),
            ReasonCode: "bound",
            PublicError: null);
    }

    internal static bool IsValidIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 80 &&
        value.Trim().Length == value.Length &&
        !value.Any(c => char.IsControl(c) || char.IsSurrogate(c));

    private static McpIdentityBindingResult Fail(string reasonCode) =>
        new(false, null, reasonCode, McpToolErrors.Redact());
}
