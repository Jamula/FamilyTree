using System.Security.Cryptography;
using System.Text;

namespace FamilyTree.Domain;

/// <summary>
/// Supported portable export formats. Every format must remain available
/// without an exit fee or paid-tier gate.
/// </summary>
public enum ExportFormat { Gedcom7, EncryptedBackupBundle, JsonAccountArchive }

/// <summary>
/// Account sustainability or quota state. None of these states may block
/// fee-free data portability or self-service account deletion.
/// </summary>
public enum AccountBillingStatus
{
    SelfHosted,
    FreeTier,
    SupporterActive,
    SupporterCanceled,
    PastDue,
    QuotaExceeded
}

public enum ExportDenialReason
{
    None,
    MissingIntentOrAuthorization,
    CrossTenantDenied,
    MembershipNotEligible,
    TenantAlreadyDeleted
}

public sealed record PortableExportRequest(
    Guid AuthenticatedPrincipalId,
    Guid AuthenticatedTenantId,
    Guid TargetTenantId,
    ExportFormat Format,
    bool ExplicitUserIntent,
    bool AuthorizationVerified);

/// <summary>
/// Enforces that data portability is always fee-free and privacy-filtered.
/// </summary>
public sealed record PortableExportEntitlement(
    bool Allowed,
    ExportDenialReason DenialReason,
    decimal FeeAmountUsd,
    bool RequiresFieldPrivacyFilter,
    bool AuditWithoutExportedContent)
{
    public static PortableExportEntitlement Allow() =>
        new(true, ExportDenialReason.None, 0m, RequiresFieldPrivacyFilter: true,
            AuditWithoutExportedContent: true);

    public static PortableExportEntitlement Deny(ExportDenialReason reason) =>
        new(false, reason, 0m, RequiresFieldPrivacyFilter: true,
            AuditWithoutExportedContent: true);
}

/// <summary>
/// Domain policy guaranteeing zero-fee portable export across all tiers and
/// billing states while strictly enforcing tenant boundaries and current
/// membership authorization.
/// </summary>
public static class PortableExportPolicy
{
    /// <summary>
    /// Validates a proposed portability fee rule. FamilyTree forbids charging
    /// exit fees or paywalling data portability.
    /// </summary>
    public static decimal ValidatePortabilityFee(decimal proposedFeeUsd, bool requiresPaidTier)
    {
        if (proposedFeeUsd != 0m || requiresPaidTier)
            throw new InvalidOperationException(
                "Data portability must never incur a fee or require a paid tier.");
        return 0m;
    }

    public static PortableExportEntitlement Evaluate(
        TenantRecord tenant,
        TenantMembershipBinding membership,
        AccountBillingStatus billingStatus,
        PortableExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(membership);
        ArgumentNullException.ThrowIfNull(request);

        if (!Enum.IsDefined(billingStatus) || !Enum.IsDefined(request.Format))
            throw new ArgumentOutOfRangeException(nameof(request));

        if (!request.ExplicitUserIntent || !request.AuthorizationVerified ||
            request.AuthenticatedPrincipalId == Guid.Empty ||
            request.AuthenticatedTenantId == Guid.Empty ||
            request.TargetTenantId == Guid.Empty)
            return PortableExportEntitlement.Deny(ExportDenialReason.MissingIntentOrAuthorization);

        if (request.TargetTenantId != request.AuthenticatedTenantId ||
            tenant.TenantId != request.AuthenticatedTenantId ||
            membership.TenantId != request.AuthenticatedTenantId)
            return PortableExportEntitlement.Deny(ExportDenialReason.CrossTenantDenied);

        if (tenant.Status == TenantStatus.Deleted)
            return PortableExportEntitlement.Deny(ExportDenialReason.TenantAlreadyDeleted);

        if (membership.PrincipalId != request.AuthenticatedPrincipalId ||
            (membership.State != MembershipState.Active &&
             membership.State != MembershipState.Paused))
            return PortableExportEntitlement.Deny(ExportDenialReason.MembershipNotEligible);

        // Portability remains free and allowed regardless of billingStatus
        // (including FreeTier, PastDue, SupporterCanceled, QuotaExceeded) or
        // Suspended/DeletionPending tenant states.
        return PortableExportEntitlement.Allow();
    }
}

public enum DeletionRequestStage
{
    Requested,
    SessionsAndGrantsRevoked,
    PersonalDataErased,
    CompletedTombstoned
}

/// <summary>
/// Minimal non-PII tombstone retained until encrypted backups age out so
/// restoring an older backup never resurrects deleted login access. Bound to
/// the exact server key identifier used to derive the HMAC-SHA256 digest.
/// </summary>
public sealed record AccountTombstone(
    Guid TombstoneId,
    Guid TenantId,
    string KeyId,
    string SaltedPrincipalHash,
    DateTimeOffset DeletedAtUtc,
    DateTimeOffset BackupExpiryUtc);

/// <summary>
/// Immutable state machine for self-service account deletion and verifiable
/// cleanup propagation. Every transition is monotonic and fails closed on
/// partial revocation or erasure.
/// </summary>
public sealed class AccountDeletionWorkflow
{
    public const int MaxBackupRetentionDays = 90;
    public const int TombstoneKeyLength = 32;

    public Guid RequestId { get; }
    public Guid PrincipalId { get; }
    public Guid TenantId { get; }
    public DeletionRequestStage Stage { get; }
    public DateTimeOffset RequestedAtUtc { get; }
    public int BackupRetentionDays { get; }
    public DateTimeOffset? BackupExpiryUtc => Tombstone?.BackupExpiryUtc;
    public AccountTombstone? Tombstone { get; }

    private AccountDeletionWorkflow(
        Guid requestId,
        Guid principalId,
        Guid tenantId,
        DeletionRequestStage stage,
        DateTimeOffset requestedAtUtc,
        int backupRetentionDays,
        AccountTombstone? tombstone)
    {
        RequestId = requestId;
        PrincipalId = principalId;
        TenantId = tenantId;
        Stage = stage;
        RequestedAtUtc = requestedAtUtc;
        BackupRetentionDays = backupRetentionDays;
        Tombstone = tombstone;
    }

    public static AccountDeletionWorkflow InitiateSelfService(
        Guid authenticatedPrincipalId,
        Guid targetPrincipalId,
        Guid tenantId,
        bool explicitUserConfirmation,
        DateTimeOffset requestedAtUtc,
        int backupRetentionDays = 30)
    {
        if (authenticatedPrincipalId == Guid.Empty || targetPrincipalId == Guid.Empty ||
            tenantId == Guid.Empty)
            throw new ArgumentException("Principal and tenant identifiers must be non-empty.");
        if (authenticatedPrincipalId != targetPrincipalId)
            throw new UnauthorizedAccessException(
                "Self-service deletion is restricted to the authenticated principal.");
        if (!explicitUserConfirmation)
            throw new InvalidOperationException(
                "Explicit user confirmation is required before deleting an account.");
        if (backupRetentionDays is < 1 or > MaxBackupRetentionDays)
            throw new ArgumentOutOfRangeException(nameof(backupRetentionDays));

        var utcNow = requestedAtUtc.ToUniversalTime();
        return new AccountDeletionWorkflow(
            Guid.NewGuid(),
            authenticatedPrincipalId,
            tenantId,
            DeletionRequestStage.Requested,
            utcNow,
            backupRetentionDays,
            tombstone: null);
    }

    public AccountDeletionWorkflow RecordAccessRevocation(
        bool sessionsRevoked,
        bool grantsRevoked,
        bool pendingInvitationsRevoked)
    {
        if (Stage is not (DeletionRequestStage.Requested or
            DeletionRequestStage.SessionsAndGrantsRevoked))
            throw new InvalidOperationException("Access revocation cannot run in this stage.");
        if (!sessionsRevoked || !grantsRevoked || !pendingInvitationsRevoked)
            throw new InvalidOperationException(
                "Sessions, grants, and pending invitations must all be revoked before advancing.");

        return new AccountDeletionWorkflow(
            RequestId, PrincipalId, TenantId,
            DeletionRequestStage.SessionsAndGrantsRevoked,
            RequestedAtUtc, BackupRetentionDays, tombstone: null);
    }

    public AccountDeletionWorkflow RecordPersonalDataErasure(
        bool credentialsErased,
        bool profileAndPreferencesErased,
        bool authoredDraftsAndExportArtifactsPurged,
        bool sharedGenealogyPolicyApplied)
    {
        if (Stage is not (DeletionRequestStage.SessionsAndGrantsRevoked or
            DeletionRequestStage.PersonalDataErased))
            throw new InvalidOperationException(
                "Access must be revoked before recording personal data erasure.");
        if (!credentialsErased || !profileAndPreferencesErased ||
            !authoredDraftsAndExportArtifactsPurged || !sharedGenealogyPolicyApplied)
            throw new InvalidOperationException(
                "All personal data cleanup steps must complete before advancing.");

        return new AccountDeletionWorkflow(
            RequestId, PrincipalId, TenantId,
            DeletionRequestStage.PersonalDataErased,
            RequestedAtUtc, BackupRetentionDays, tombstone: null);
    }

    /// <summary>
    /// Derives a deterministic, non-reversible HMAC-SHA256 tombstone digest
    /// from the tenant and principal identifiers using a server-managed 32-byte
    /// key so arbitrary user text or PII can never enter a tombstone.
    /// </summary>
    public static string ComputePrincipalDigest(
        Guid tenantId,
        Guid principalId,
        ReadOnlySpan<byte> tombstoneKey)
    {
        if (tenantId == Guid.Empty || principalId == Guid.Empty)
            throw new ArgumentException("Tenant and principal identifiers must be non-empty.");
        ValidateTombstoneKey(tombstoneKey);

        var payload = Encoding.UTF8.GetBytes($"familytree:tombstone:v1:{tenantId:D}:{principalId:D}");
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        HMACSHA256.HashData(tombstoneKey, payload, digest);
        return Convert.ToHexStringLower(digest);
    }

    public AccountDeletionWorkflow FinalizeTombstone(
        string tombstoneKeyId,
        ReadOnlySpan<byte> tombstoneKey,
        DateTimeOffset completedAtUtc)
    {
        if (Stage != DeletionRequestStage.PersonalDataErased)
            throw new InvalidOperationException(
                "Personal data erasure must complete before writing a tombstone.");
        if (string.IsNullOrWhiteSpace(tombstoneKeyId))
            throw new ArgumentException("Tombstone key identifier must be non-blank.",
                nameof(tombstoneKeyId));
        ValidateTombstoneKey(tombstoneKey);

        var utcCompleted = completedAtUtc.ToUniversalTime();
        if (utcCompleted < RequestedAtUtc)
            throw new ArgumentOutOfRangeException(nameof(completedAtUtc));

        // Anchor backup expiry to cleanup completion (not request initiation)
        // so snapshots created before erasure finishes cannot outlive the tombstone.
        var backupExpiryUtc = utcCompleted.AddDays(BackupRetentionDays);
        var digest = ComputePrincipalDigest(TenantId, PrincipalId, tombstoneKey);
        var tombstone = new AccountTombstone(
            Guid.NewGuid(),
            TenantId,
            tombstoneKeyId.Trim(),
            digest,
            utcCompleted,
            backupExpiryUtc);

        return new AccountDeletionWorkflow(
            RequestId, PrincipalId, TenantId,
            DeletionRequestStage.CompletedTombstoned,
            RequestedAtUtc, BackupRetentionDays, tombstone);
    }

    /// <summary>
    /// Backup restoration must consult active tombstones using each tombstone's
    /// bound server key version so restoring an older snapshot never reactivates
    /// deleted login sessions or grants. Fails closed on corrupt tombstones or
    /// missing/invalid referenced key versions.
    /// </summary>
    public static bool CanRestoreAccessFromBackup(
        IEnumerable<AccountTombstone?> activeTombstones,
        Guid tenantId,
        Guid candidatePrincipalId,
        IReadOnlyDictionary<string, byte[]> tombstoneKeysById)
    {
        ArgumentNullException.ThrowIfNull(activeTombstones);
        ArgumentNullException.ThrowIfNull(tombstoneKeysById);
        if (tenantId == Guid.Empty || candidatePrincipalId == Guid.Empty)
            return false;

        return !activeTombstones
            .Where(t => t is null || t.TenantId == tenantId)
            .Any(t => BlocksRestoration(t, tenantId, candidatePrincipalId, tombstoneKeysById));
    }

    public static bool IsBackupRetentionExpired(AccountTombstone tombstone, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(tombstone);
        return nowUtc.ToUniversalTime() >= tombstone.BackupExpiryUtc;
    }

    private static bool BlocksRestoration(
        AccountTombstone? tombstone,
        Guid tenantId,
        Guid candidatePrincipalId,
        IReadOnlyDictionary<string, byte[]> tombstoneKeysById)
    {
        if (tombstone is null ||
            string.IsNullOrWhiteSpace(tombstone.KeyId) ||
            !IsValidHexDigest(tombstone.SaltedPrincipalHash))
            return true;

        if (!tombstoneKeysById.TryGetValue(tombstone.KeyId, out var keyBytes) ||
            keyBytes is null || !IsValidKeyBytes(keyBytes))
            return true;

        var expectedBytes = Encoding.UTF8.GetBytes(
            ComputePrincipalDigest(tenantId, candidatePrincipalId, keyBytes));
        var storedBytes = Encoding.UTF8.GetBytes(tombstone.SaltedPrincipalHash);
        return CryptographicOperations.FixedTimeEquals(storedBytes, expectedBytes);
    }

    private static bool IsValidHexDigest(string? digest) =>
        digest is not null &&
        digest.Length == SHA256.HashSizeInBytes * 2 &&
        digest.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static bool IsValidKeyBytes(ReadOnlySpan<byte> tombstoneKey)
    {
        if (tombstoneKey.Length != TombstoneKeyLength)
            return false;
        Span<byte> zeros = stackalloc byte[TombstoneKeyLength];
        return !CryptographicOperations.FixedTimeEquals(tombstoneKey, zeros);
    }

    private static void ValidateTombstoneKey(ReadOnlySpan<byte> tombstoneKey)
    {
        if (!IsValidKeyBytes(tombstoneKey))
            throw new ArgumentException(
                "Tombstone key must be a non-zero 32-byte key.", nameof(tombstoneKey));
    }
}
