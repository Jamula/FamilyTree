namespace FamilyTree.Domain;

/// <summary>
/// Hosted multi-tenant lifecycle states. Only <see cref="Active"/> tenants may
/// serve ordinary application reads and mutations.
/// </summary>
public enum TenantStatus { Active, Suspended, DeletionPending, Deleted }

/// <summary>
/// Deployment and sustainability tier. Every tier shares one reviewed codebase
/// and zero-fee data portability; paid tiers never gate export or deletion.
/// </summary>
public enum TenantPlanTier { SelfHosted, HostedFreeAlpha, HostedSupporter }

/// <summary>
/// Uniform fail-closed outcomes for tenant access checks. Cross-tenant,
/// unknown-tenant, and unauthorized requests map to the same opaque denial so
/// callers cannot enumerate other tenants or resources.
/// </summary>
public enum TenantAccessOutcome { Allowed, NotFoundOrDenied }

/// <summary>
/// Hard-stop quota evaluation outcome. Overages are never auto-billed.
/// </summary>
public enum QuotaDenialReason { None, TenantInactive, InvalidUsageOrDelta, LimitExceeded }

/// <summary>
/// Server-authoritative tenant descriptor including a dedicated per-tenant
/// encryption key scope identifier.
/// </summary>
public sealed record TenantRecord
{
    public Guid TenantId { get; }
    public TenantStatus Status { get; }
    public TenantPlanTier Tier { get; }
    public string EncryptionKeyScopeId { get; }

    public TenantRecord(Guid tenantId, TenantStatus status, TenantPlanTier tier,
        string encryptionKeyScopeId)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId must be non-empty.", nameof(tenantId));
        if (!Enum.IsDefined(status))
            throw new ArgumentOutOfRangeException(nameof(status));
        if (!Enum.IsDefined(tier))
            throw new ArgumentOutOfRangeException(nameof(tier));
        if (string.IsNullOrWhiteSpace(encryptionKeyScopeId))
            throw new ArgumentException(
                "EncryptionKeyScopeId must be non-blank.", nameof(encryptionKeyScopeId));
        TenantId = tenantId;
        Status = status;
        Tier = tier;
        EncryptionKeyScopeId = encryptionKeyScopeId.Trim();
    }
}

/// <summary>
/// Trusted server-side binding between a verified principal and one tenant.
/// Never construct from client headers or request payloads.
/// </summary>
public sealed record TenantMembershipBinding(
    Guid PrincipalId,
    Guid TenantId,
    MembershipState State,
    bool IsTenantAdministrator = false);

/// <summary>
/// Inbound operation context bound to a server-verified session and target
/// resource. Any optional client-supplied tenant hint is treated as untrusted
/// and verified against the authenticated tenant.
/// </summary>
public sealed record TenantAccessRequest(
    Guid VerifiedPrincipalId,
    Guid AuthenticatedTenantId,
    Guid TargetTenantId,
    Guid TargetResourceId,
    string OperationName,
    string? ClientSuppliedTenantHint = null);

public sealed record TenantAccessDecision(
    TenantAccessOutcome Outcome,
    Guid? ResolvedTenantId = null,
    string? ResolvedEncryptionKeyScopeId = null)
{
    public bool IsAllowed => Outcome == TenantAccessOutcome.Allowed;

    internal static TenantAccessDecision Denied() => new(TenantAccessOutcome.NotFoundOrDenied);
}

/// <summary>
/// Fail-closed multi-tenant isolation contract. Guarantees per-tenant key
/// separation, rejects cross-tenant ID substitution and client tenant-hint
/// spoofing, and returns an indistinguishable denial for unknown vs.
/// unauthorized tenants.
/// </summary>
public sealed class TenantIsolationPolicy
{
    private readonly Dictionary<Guid, TenantRecord> _tenants = new();
    private readonly TenantMembershipBinding[] _memberships;

    public TenantIsolationPolicy(
        IEnumerable<TenantRecord> trustedTenants,
        IEnumerable<TenantMembershipBinding> trustedMemberships)
    {
        ArgumentNullException.ThrowIfNull(trustedTenants);
        ArgumentNullException.ThrowIfNull(trustedMemberships);

        var seenKeyScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tenant in trustedTenants)
        {
            ArgumentNullException.ThrowIfNull(tenant);
            if (!_tenants.TryAdd(tenant.TenantId, tenant))
                throw new ArgumentException("Duplicate tenant identifier.", nameof(trustedTenants));
            if (!seenKeyScopes.Add(tenant.EncryptionKeyScopeId))
                throw new InvalidOperationException(
                    "Each tenant must have a distinct encryption key scope.");
        }

        _memberships = trustedMemberships.ToArray();
    }

    public TenantAccessDecision Authorize(TenantAccessRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.VerifiedPrincipalId == Guid.Empty ||
            request.AuthenticatedTenantId == Guid.Empty ||
            request.TargetTenantId == Guid.Empty ||
            request.TargetResourceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.OperationName))
            return TenantAccessDecision.Denied();

        if (request.TargetTenantId != request.AuthenticatedTenantId)
            return TenantAccessDecision.Denied();

        if (!string.IsNullOrWhiteSpace(request.ClientSuppliedTenantHint) &&
            !string.Equals(
                request.ClientSuppliedTenantHint.Trim(),
                request.AuthenticatedTenantId.ToString("D"),
                StringComparison.OrdinalIgnoreCase))
            return TenantAccessDecision.Denied();

        if (!_tenants.TryGetValue(request.AuthenticatedTenantId, out var tenant) ||
            tenant.Status != TenantStatus.Active)
            return TenantAccessDecision.Denied();

        var hasActiveMembership = _memberships.Any(m =>
            m is not null &&
            m.PrincipalId == request.VerifiedPrincipalId &&
            m.TenantId == tenant.TenantId &&
            m.State == MembershipState.Active);

        return hasActiveMembership
            ? new TenantAccessDecision(
                TenantAccessOutcome.Allowed,
                tenant.TenantId,
                tenant.EncryptionKeyScopeId)
            : TenantAccessDecision.Denied();
    }

    /// <summary>
    /// Builds a tenant-partitioned storage, cache, search, or backup key and
    /// rejects traversal or control characters.
    /// </summary>
    public static string BuildScopedStorageKey(Guid tenantId, string subsystem, string objectKey)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId must be non-empty.", nameof(tenantId));
        if (!IsSafeSegment(subsystem) || !IsSafeSegment(objectKey))
            throw new ArgumentException("Storage key segment contains disallowed characters.");
        return $"tenant:{tenantId:D}/{subsystem}/{objectKey}";
    }

    /// <summary>
    /// Verifies that a scoped storage key strictly belongs to the specified
    /// tenant and contains no traversal segments.
    /// </summary>
    public static bool IsOwnedByTenant(string? scopedKey, Guid expectedTenantId)
    {
        if (expectedTenantId == Guid.Empty || string.IsNullOrWhiteSpace(scopedKey))
            return false;
        var expectedPrefix = $"tenant:{expectedTenantId:D}/";
        if (!scopedKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
            return false;
        var remainder = scopedKey[expectedPrefix.Length..];
        var slashIndex = remainder.IndexOf('/');
        if (slashIndex <= 0 || slashIndex == remainder.Length - 1)
            return false;
        var subsystem = remainder[..slashIndex];
        var objectKey = remainder[(slashIndex + 1)..];
        return IsSafeSegment(subsystem) && IsSafeSegment(objectKey);
    }

    private static bool IsSafeSegment(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment.Length > 128)
            return false;
        if (segment is "." or ".." || segment.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (var ch in segment)
        {
            if (ch is '/' or '\\' || char.IsControl(ch) || char.IsWhiteSpace(ch))
                return false;
        }
        return true;
    }
}

/// <summary>
/// Measurable, server-enforced per-tenant hard limits. Hard stops prevent
/// noisy-neighbor exhaustion and surprise overage billing.
/// </summary>
public sealed record TenantQuotaLimits
{
    public int MaxMembers { get; }
    public int MaxPeopleRecords { get; }
    public long MaxStorageBytes { get; }
    public long MaxMediaBytes { get; }
    public int MaxRequestsPerMinute { get; }
    public int MaxBackupSnapshots { get; }

    public TenantQuotaLimits(
        int maxMembers,
        int maxPeopleRecords,
        long maxStorageBytes,
        long maxMediaBytes,
        int maxRequestsPerMinute,
        int maxBackupSnapshots)
    {
        if (maxMembers <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxMembers));
        if (maxPeopleRecords <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxPeopleRecords));
        if (maxStorageBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxStorageBytes));
        if (maxMediaBytes < 0 || maxMediaBytes > maxStorageBytes)
            throw new ArgumentOutOfRangeException(nameof(maxMediaBytes));
        if (maxRequestsPerMinute <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRequestsPerMinute));
        if (maxBackupSnapshots <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBackupSnapshots));

        MaxMembers = maxMembers;
        MaxPeopleRecords = maxPeopleRecords;
        MaxStorageBytes = maxStorageBytes;
        MaxMediaBytes = maxMediaBytes;
        MaxRequestsPerMinute = maxRequestsPerMinute;
        MaxBackupSnapshots = maxBackupSnapshots;
    }

    /// <summary>
    /// Candidate hard-stop defaults for a future free alpha tier. Not an
    /// approved launch commitment; requires owner approval before hosted use.
    /// </summary>
    public static TenantQuotaLimits CandidateFreeAlpha { get; } = new(
        maxMembers: 25,
        maxPeopleRecords: 1_000,
        maxStorageBytes: 100L * 1024 * 1024,
        maxMediaBytes: 50L * 1024 * 1024,
        maxRequestsPerMinute: 120,
        maxBackupSnapshots: 7);
}

public sealed record TenantUsageSnapshot(
    int Members,
    int PeopleRecords,
    long StorageBytes,
    long MediaBytes,
    int RequestsInCurrentMinute,
    int BackupSnapshots);

public sealed record TenantQuotaDelta(
    int AddedMembers = 0,
    int AddedPeopleRecords = 0,
    long AddedStorageBytes = 0,
    long AddedMediaBytes = 0,
    int AddedRequests = 1,
    int AddedBackupSnapshots = 0);

public sealed record QuotaDecision(
    bool Allowed,
    QuotaDenialReason Reason,
    string? ExceededDimension = null,
    bool OveragesBilled = false);

/// <summary>
/// Server-side hard-stop quota enforcer. Rejects negative deltas and arithmetic
/// overflow so malicious callers cannot bypass per-tenant ceilings.
/// </summary>
public static class TenantQuotaEnforcer
{
    public static QuotaDecision Evaluate(
        TenantRecord tenant,
        TenantQuotaLimits limits,
        TenantUsageSnapshot current,
        TenantQuotaDelta delta)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(delta);

        if (tenant.Status != TenantStatus.Active)
            return new QuotaDecision(false, QuotaDenialReason.TenantInactive);

        if (current.Members < 0 || current.PeopleRecords < 0 ||
            current.StorageBytes < 0 || current.MediaBytes < 0 ||
            current.RequestsInCurrentMinute < 0 || current.BackupSnapshots < 0 ||
            delta.AddedMembers < 0 || delta.AddedPeopleRecords < 0 ||
            delta.AddedStorageBytes < 0 || delta.AddedMediaBytes < 0 ||
            delta.AddedRequests < 0 || delta.AddedBackupSnapshots < 0)
            return new QuotaDecision(false, QuotaDenialReason.InvalidUsageOrDelta);

        if (Exceeds(current.Members, delta.AddedMembers, limits.MaxMembers))
            return Exceeded(nameof(TenantQuotaLimits.MaxMembers));
        if (Exceeds(current.PeopleRecords, delta.AddedPeopleRecords, limits.MaxPeopleRecords))
            return Exceeded(nameof(TenantQuotaLimits.MaxPeopleRecords));
        if (Exceeds(current.StorageBytes, delta.AddedStorageBytes, limits.MaxStorageBytes))
            return Exceeded(nameof(TenantQuotaLimits.MaxStorageBytes));
        if (Exceeds(current.MediaBytes, delta.AddedMediaBytes, limits.MaxMediaBytes))
            return Exceeded(nameof(TenantQuotaLimits.MaxMediaBytes));
        if (Exceeds(current.RequestsInCurrentMinute, delta.AddedRequests, limits.MaxRequestsPerMinute))
            return Exceeded(nameof(TenantQuotaLimits.MaxRequestsPerMinute));
        if (Exceeds(current.BackupSnapshots, delta.AddedBackupSnapshots, limits.MaxBackupSnapshots))
            return Exceeded(nameof(TenantQuotaLimits.MaxBackupSnapshots));

        return new QuotaDecision(true, QuotaDenialReason.None);
    }

    private static bool Exceeds(int current, int delta, int limit) =>
        current > limit || delta > limit - current;

    private static bool Exceeds(long current, long delta, long limit) =>
        current > limit || delta > limit - current;

    private static QuotaDecision Exceeded(string dimension) =>
        new(false, QuotaDenialReason.LimitExceeded, dimension, OveragesBilled: false);
}
