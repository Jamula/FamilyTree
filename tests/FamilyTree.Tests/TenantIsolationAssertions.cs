using System.Runtime.CompilerServices;
using FamilyTree.Domain;

internal static class TenantIsolationAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        AssertTenantRecordValidation();
        AssertCrossTenantIsolationAndStorageKeys();
        AssertQuotaEnforcementAndAbuseResistance();
        AssertFeeFreePortableExportEligibility();
        AssertSelfServiceAccountDeletionAndTombstoneCleanup();
        Console.WriteLine("PASS tenant isolation, quota, fee-free portability, and deletion assertions");
    }

    private static void AssertTenantRecordValidation()
    {
        ExpectThrows<ArgumentException>(() =>
            new TenantRecord(Guid.Empty, TenantStatus.Active, TenantPlanTier.SelfHosted, "kms-empty"));
        ExpectThrows<ArgumentOutOfRangeException>(() =>
            new TenantRecord(Guid.NewGuid(), (TenantStatus)999, TenantPlanTier.SelfHosted, "kms-bad-status"));
        ExpectThrows<ArgumentOutOfRangeException>(() =>
            new TenantRecord(Guid.NewGuid(), TenantStatus.Active, (TenantPlanTier)999, "kms-bad-tier"));
        ExpectThrows<ArgumentException>(() =>
            new TenantRecord(Guid.NewGuid(), TenantStatus.Active, TenantPlanTier.SelfHosted, "  "));

        var tenant = new TenantRecord(
            Guid.NewGuid(), TenantStatus.Active, TenantPlanTier.HostedFreeAlpha, "  key-scope-a  ");
        Check(tenant.EncryptionKeyScopeId == "key-scope-a", "key scope trimmed");
        Check(tenant.Tier == TenantPlanTier.HostedFreeAlpha, "tier preserved");
    }

    private static void AssertCrossTenantIsolationAndStorageKeys()
    {
        var tenantAId = Guid.NewGuid();
        var tenantBId = Guid.NewGuid();
        var unknownTenantId = Guid.NewGuid();
        var suspendedTenantId = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var resourceA = Guid.NewGuid();
        var resourceB = Guid.NewGuid();

        var tenantA = new TenantRecord(tenantAId, TenantStatus.Active, TenantPlanTier.HostedFreeAlpha, "scope-a");
        var tenantB = new TenantRecord(tenantBId, TenantStatus.Active, TenantPlanTier.HostedSupporter, "scope-b");
        var suspendedTenant = new TenantRecord(
            suspendedTenantId, TenantStatus.Suspended, TenantPlanTier.HostedFreeAlpha, "scope-suspended");

        // Reject null inputs, duplicate tenant IDs, and shared encryption key scopes.
        ExpectThrows<ArgumentNullException>(() => new TenantIsolationPolicy(null!, []));
        ExpectThrows<ArgumentNullException>(() => new TenantIsolationPolicy([], null!));
        ExpectThrows<ArgumentNullException>(() => new TenantIsolationPolicy([null!], []));
        ExpectThrows<ArgumentException>(() => new TenantIsolationPolicy([tenantA, tenantA], []));
        ExpectThrows<InvalidOperationException>(() => new TenantIsolationPolicy(
            [tenantA, new TenantRecord(tenantBId, TenantStatus.Active, TenantPlanTier.HostedFreeAlpha, "SCOPE-A")],
            []));

        var policy = new TenantIsolationPolicy(
            [tenantA, tenantB, suspendedTenant],
            [
                null!,
                new TenantMembershipBinding(alice, tenantAId, MembershipState.Active, IsTenantAdministrator: true),
                new TenantMembershipBinding(bob, tenantBId, MembershipState.Active),
                new TenantMembershipBinding(alice, suspendedTenantId, MembershipState.Active),
                new TenantMembershipBinding(bob, tenantAId, MembershipState.Paused),
                new TenantMembershipBinding(Guid.NewGuid(), tenantAId, MembershipState.Left)
            ]);

        ExpectThrows<ArgumentNullException>(() => policy.Authorize(null!));

        // Legitimate same-tenant active member succeeds and receives dedicated key scope.
        var allowed = policy.Authorize(new TenantAccessRequest(
            alice, tenantAId, tenantAId, resourceA, "ReadTree",
            ClientSuppliedTenantHint: $" {tenantAId:D} "));
        Check(allowed.IsAllowed &&
              allowed.Outcome == TenantAccessOutcome.Allowed &&
              allowed.ResolvedTenantId == tenantAId &&
              allowed.ResolvedEncryptionKeyScopeId == "scope-a",
            "active same-tenant request allowed with isolated key scope");

        var allowedWithoutHint = policy.Authorize(new TenantAccessRequest(
            bob, tenantBId, tenantBId, resourceB, "ReadPerson"));
        Check(allowedWithoutHint.IsAllowed && allowedWithoutHint.ResolvedEncryptionKeyScopeId == "scope-b",
            "tenant B resolves its own distinct key scope");

        // Cross-tenant ID substitution produces the same opaque denial as unknown tenant.
        var crossTenant = policy.Authorize(new TenantAccessRequest(
            alice, tenantAId, tenantBId, resourceB, "ReadPerson"));
        var unknownTenant = policy.Authorize(new TenantAccessRequest(
            alice, unknownTenantId, unknownTenantId, resourceB, "ReadPerson"));
        Check(!crossTenant.IsAllowed &&
              crossTenant == unknownTenant &&
              crossTenant.Outcome == TenantAccessOutcome.NotFoundOrDenied &&
              crossTenant.ResolvedTenantId is null &&
              crossTenant.ResolvedEncryptionKeyScopeId is null,
            "cross-tenant and unknown-tenant denials are indistinguishable");

        // Client-supplied tenant header/payload spoofing is rejected.
        var spoofedHint = policy.Authorize(new TenantAccessRequest(
            alice, tenantAId, tenantAId, resourceA, "ReadTree",
            ClientSuppliedTenantHint: tenantBId.ToString("D")));
        Check(!spoofedHint.IsAllowed, "mismatched client tenant hint denied");

        // Non-active membership (Paused/Left/none) and non-active tenant (Suspended) fail closed.
        Check(!policy.Authorize(new TenantAccessRequest(bob, tenantAId, tenantAId, resourceA, "ReadTree")).IsAllowed,
            "paused membership denied");
        Check(!policy.Authorize(new TenantAccessRequest(alice, suspendedTenantId, suspendedTenantId, resourceA, "ReadTree")).IsAllowed,
            "suspended tenant denied for normal reads");

        // Empty identifiers and blank operations fail closed.
        Check(!policy.Authorize(new TenantAccessRequest(Guid.Empty, tenantAId, tenantAId, resourceA, "Read")).IsAllowed,
            "empty principal denied");
        Check(!policy.Authorize(new TenantAccessRequest(alice, Guid.Empty, tenantAId, resourceA, "Read")).IsAllowed,
            "empty auth tenant denied");
        Check(!policy.Authorize(new TenantAccessRequest(alice, tenantAId, Guid.Empty, resourceA, "Read")).IsAllowed,
            "empty target tenant denied");
        Check(!policy.Authorize(new TenantAccessRequest(alice, tenantAId, tenantAId, Guid.Empty, "Read")).IsAllowed,
            "empty resource denied");
        Check(!policy.Authorize(new TenantAccessRequest(alice, tenantAId, tenantAId, resourceA, " ")).IsAllowed,
            "blank operation denied");

        // Storage, cache, search, and backup key scoping prevents cross-tenant key access and traversal.
        var keyA = TenantIsolationPolicy.BuildScopedStorageKey(tenantAId, "backups", "snap-01.ftbackup");
        Check(TenantIsolationPolicy.IsOwnedByTenant(keyA, tenantAId), "tenant owns its scoped key");
        Check(!TenantIsolationPolicy.IsOwnedByTenant(keyA, tenantBId), "other tenant does not own scoped key");
        Check(!TenantIsolationPolicy.IsOwnedByTenant(keyA, Guid.Empty), "empty tenant rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant(null, tenantAId), "null key rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant(" ", tenantAId), "blank key rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant($"tenant:{tenantAId:D}/noslash", tenantAId), "missing object segment rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant($"tenant:{tenantAId:D}//obj", tenantAId), "empty subsystem rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant($"tenant:{tenantAId:D}/backups/", tenantAId), "empty object rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant($"tenant:{tenantAId:D}/backups/../escape", tenantAId), "traversal rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant($"tenant:{tenantAId:D}/../obj", tenantAId), "dotdot subsystem rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant($"tenant:{tenantAId:D}/sub/a\\b", tenantAId), "backslash rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant($"tenant:{tenantAId:D}/sub/bad key", tenantAId), "whitespace rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant($"tenant:{tenantAId:D}/sub/bad\0key", tenantAId), "control char rejected");
        Check(!TenantIsolationPolicy.IsOwnedByTenant($"tenant:{tenantAId:D}/sub/{new string('a', 129)}", tenantAId), "oversized segment rejected");

        ExpectThrows<ArgumentException>(() => TenantIsolationPolicy.BuildScopedStorageKey(Guid.Empty, "db", "a"));
        ExpectThrows<ArgumentException>(() => TenantIsolationPolicy.BuildScopedStorageKey(tenantAId, ".", "a"));
        ExpectThrows<ArgumentException>(() => TenantIsolationPolicy.BuildScopedStorageKey(tenantAId, "db", ".."));
        ExpectThrows<ArgumentException>(() => TenantIsolationPolicy.BuildScopedStorageKey(tenantAId, "db", "a..b"));
        ExpectThrows<ArgumentException>(() => TenantIsolationPolicy.BuildScopedStorageKey(tenantAId, "db/nested", "a"));
    }

    private static void AssertQuotaEnforcementAndAbuseResistance()
    {
        var limits = TenantQuotaLimits.CandidateFreeAlpha;
        Check(limits.MaxMembers == 25 && limits.MaxPeopleRecords == 1_000 &&
              limits.MaxStorageBytes == 100L * 1024 * 1024 &&
              limits.MaxMediaBytes == 50L * 1024 * 1024 &&
              limits.MaxRequestsPerMinute == 120 &&
              limits.MaxBackupSnapshots == 7,
            "candidate free alpha limits configured");

        // Invalid limit configurations rejected.
        ExpectThrows<ArgumentOutOfRangeException>(() => new TenantQuotaLimits(0, 10, 100, 50, 10, 1));
        ExpectThrows<ArgumentOutOfRangeException>(() => new TenantQuotaLimits(1, 0, 100, 50, 10, 1));
        ExpectThrows<ArgumentOutOfRangeException>(() => new TenantQuotaLimits(1, 10, 0, 0, 10, 1));
        ExpectThrows<ArgumentOutOfRangeException>(() => new TenantQuotaLimits(1, 10, 100, -1, 10, 1));
        ExpectThrows<ArgumentOutOfRangeException>(() => new TenantQuotaLimits(1, 10, 100, 101, 10, 1));
        ExpectThrows<ArgumentOutOfRangeException>(() => new TenantQuotaLimits(1, 10, 100, 50, 0, 1));
        ExpectThrows<ArgumentOutOfRangeException>(() => new TenantQuotaLimits(1, 10, 100, 50, 10, 0));

        var tenantA = new TenantRecord(Guid.NewGuid(), TenantStatus.Active, TenantPlanTier.HostedFreeAlpha, "quota-a");
        var tenantB = new TenantRecord(Guid.NewGuid(), TenantStatus.Active, TenantPlanTier.HostedFreeAlpha, "quota-b");
        var suspended = new TenantRecord(Guid.NewGuid(), TenantStatus.Suspended, TenantPlanTier.HostedFreeAlpha, "quota-s");

        var baseline = new TenantUsageSnapshot(10, 200, 10_000_000, 5_000_000, 20, 2);

        ExpectThrows<ArgumentNullException>(() => TenantQuotaEnforcer.Evaluate(null!, limits, baseline, new TenantQuotaDelta()));
        ExpectThrows<ArgumentNullException>(() => TenantQuotaEnforcer.Evaluate(tenantA, null!, baseline, new TenantQuotaDelta()));
        ExpectThrows<ArgumentNullException>(() => TenantQuotaEnforcer.Evaluate(tenantA, limits, null!, new TenantQuotaDelta()));
        ExpectThrows<ArgumentNullException>(() => TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, null!));

        // Within-limit usage allowed.
        var ok = TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline,
            new TenantQuotaDelta(AddedMembers: 1, AddedPeopleRecords: 5, AddedStorageBytes: 1024,
                AddedMediaBytes: 512, AddedRequests: 1, AddedBackupSnapshots: 1));
        Check(ok.Allowed && ok.Reason == QuotaDenialReason.None && !ok.OveragesBilled,
            "within-limit usage allowed with zero overage billing");

        // Inactive tenant denied. Non-active statuses cannot consume quota or accrue charges.
        var inactive = TenantQuotaEnforcer.Evaluate(suspended, limits, baseline, new TenantQuotaDelta());
        Check(!inactive.Allowed && inactive.Reason == QuotaDenialReason.TenantInactive && !inactive.OveragesBilled,
            "inactive tenant denied by quota enforcer");
        foreach (var inactiveStatus in new[] { TenantStatus.DeletionPending, TenantStatus.Deleted })
        {
            var inactiveTenant = new TenantRecord(
                Guid.NewGuid(), inactiveStatus, TenantPlanTier.HostedFreeAlpha, $"quota-{inactiveStatus}");
            var denied = TenantQuotaEnforcer.Evaluate(
                inactiveTenant, limits, baseline, new TenantQuotaDelta(AddedStorageBytes: limits.MaxStorageBytes));
            Check(!denied.Allowed &&
                  denied.Reason == QuotaDenialReason.TenantInactive &&
                  denied.ExceededDimension is null &&
                  !denied.OveragesBilled,
                $"{inactiveStatus} tenant cannot consume quota and is not billed");
        }

        // Every dimension hard-stops without overage billing.
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, new TenantQuotaDelta(AddedMembers: 16)),
            nameof(TenantQuotaLimits.MaxMembers));
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, new TenantQuotaDelta(AddedPeopleRecords: 801)),
            nameof(TenantQuotaLimits.MaxPeopleRecords));
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, new TenantQuotaDelta(AddedStorageBytes: limits.MaxStorageBytes)),
            nameof(TenantQuotaLimits.MaxStorageBytes));
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, new TenantQuotaDelta(AddedMediaBytes: limits.MaxMediaBytes)),
            nameof(TenantQuotaLimits.MaxMediaBytes));
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, new TenantQuotaDelta(AddedRequests: 101)),
            nameof(TenantQuotaLimits.MaxRequestsPerMinute));
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, new TenantQuotaDelta(AddedBackupSnapshots: 6)),
            nameof(TenantQuotaLimits.MaxBackupSnapshots));

        // Already-over-limit current snapshots fail closed even with zero delta.
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline with { Members = 26 }, new TenantQuotaDelta(AddedRequests: 0)),
            nameof(TenantQuotaLimits.MaxMembers));
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline with { StorageBytes = limits.MaxStorageBytes + 1 }, new TenantQuotaDelta(AddedRequests: 0)),
            nameof(TenantQuotaLimits.MaxStorageBytes));

        // Overflow wraparound attack cannot bypass quotas.
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, new TenantQuotaDelta(AddedMembers: int.MaxValue)),
            nameof(TenantQuotaLimits.MaxMembers));
        CheckExceeded(TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, new TenantQuotaDelta(AddedStorageBytes: long.MaxValue)),
            nameof(TenantQuotaLimits.MaxStorageBytes));

        // Negative usage or negative delta laundering is rejected across every field.
        foreach (var badUsage in new[]
        {
            baseline with { Members = -1 },
            baseline with { PeopleRecords = -1 },
            baseline with { StorageBytes = -1 },
            baseline with { MediaBytes = -1 },
            baseline with { RequestsInCurrentMinute = -1 },
            baseline with { BackupSnapshots = -1 }
        })
        {
            var r = TenantQuotaEnforcer.Evaluate(tenantA, limits, badUsage, new TenantQuotaDelta());
            Check(!r.Allowed && r.Reason == QuotaDenialReason.InvalidUsageOrDelta, "negative current usage rejected");
        }

        foreach (var badDelta in new[]
        {
            new TenantQuotaDelta(AddedMembers: -1),
            new TenantQuotaDelta(AddedPeopleRecords: -1),
            new TenantQuotaDelta(AddedStorageBytes: -1),
            new TenantQuotaDelta(AddedMediaBytes: -1),
            new TenantQuotaDelta(AddedRequests: -1),
            new TenantQuotaDelta(AddedBackupSnapshots: -1)
        })
        {
            var r = TenantQuotaEnforcer.Evaluate(tenantA, limits, baseline, badDelta);
            Check(!r.Allowed && r.Reason == QuotaDenialReason.InvalidUsageOrDelta, "negative delta rejected");
        }

        // Tenant A hitting its ceiling never impacts Tenant B.
        var tenantABlocked = TenantQuotaEnforcer.Evaluate(tenantA, limits,
            baseline with { RequestsInCurrentMinute = limits.MaxRequestsPerMinute },
            new TenantQuotaDelta(AddedRequests: 1));
        var tenantBAllowed = TenantQuotaEnforcer.Evaluate(tenantB, limits, baseline, new TenantQuotaDelta(AddedRequests: 1));
        Check(!tenantABlocked.Allowed && tenantBAllowed.Allowed, "quota ceilings isolate noisy neighbors");
    }

    private static void AssertFeeFreePortableExportEligibility()
    {
        Check(PortableExportPolicy.ValidatePortabilityFee(0m, requiresPaidTier: false) == 0m,
            "zero-fee portability rule accepted");
        ExpectThrows<InvalidOperationException>(() => PortableExportPolicy.ValidatePortabilityFee(1.00m, false));
        ExpectThrows<InvalidOperationException>(() => PortableExportPolicy.ValidatePortabilityFee(-1.00m, false));
        ExpectThrows<InvalidOperationException>(() => PortableExportPolicy.ValidatePortabilityFee(0.0001m, false));
        ExpectThrows<InvalidOperationException>(() => PortableExportPolicy.ValidatePortabilityFee(0m, true));

        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var activeTenant = new TenantRecord(tenantId, TenantStatus.Active, TenantPlanTier.HostedFreeAlpha, "exp-a");
        var suspendedTenant = new TenantRecord(tenantId, TenantStatus.Suspended, TenantPlanTier.HostedFreeAlpha, "exp-s");
        var deletingTenant = new TenantRecord(tenantId, TenantStatus.DeletionPending, TenantPlanTier.HostedSupporter, "exp-d");
        var deletedTenant = new TenantRecord(tenantId, TenantStatus.Deleted, TenantPlanTier.HostedFreeAlpha, "exp-del");
        var activeMember = new TenantMembershipBinding(principalId, tenantId, MembershipState.Active);
        var pausedMember = new TenantMembershipBinding(principalId, tenantId, MembershipState.Paused);
        var leftMember = new TenantMembershipBinding(principalId, tenantId, MembershipState.Left);

        var validRequest = new PortableExportRequest(
            principalId, tenantId, tenantId, ExportFormat.Gedcom7,
            ExplicitUserIntent: true, AuthorizationVerified: true);

        ExpectThrows<ArgumentNullException>(() =>
            PortableExportPolicy.Evaluate(null!, activeMember, AccountBillingStatus.FreeTier, validRequest));
        ExpectThrows<ArgumentNullException>(() =>
            PortableExportPolicy.Evaluate(activeTenant, null!, AccountBillingStatus.FreeTier, validRequest));
        ExpectThrows<ArgumentNullException>(() =>
            PortableExportPolicy.Evaluate(activeTenant, activeMember, AccountBillingStatus.FreeTier, null!));
        ExpectThrows<ArgumentOutOfRangeException>(() =>
            PortableExportPolicy.Evaluate(activeTenant, activeMember, (AccountBillingStatus)999, validRequest));
        ExpectThrows<ArgumentOutOfRangeException>(() =>
            PortableExportPolicy.Evaluate(activeTenant, activeMember, AccountBillingStatus.FreeTier,
                validRequest with { Format = (ExportFormat)999 }));

        // Every billing status (including PastDue, SupporterCanceled, QuotaExceeded) and every format remains free!
        foreach (var billing in Enum.GetValues<AccountBillingStatus>())
        {
            foreach (var format in Enum.GetValues<ExportFormat>())
            {
                var decision = PortableExportPolicy.Evaluate(
                    activeTenant, activeMember, billing, validRequest with { Format = format });
                Check(decision.Allowed &&
                      decision.DenialReason == ExportDenialReason.None &&
                      decision.FeeAmountUsd == 0m &&
                      decision.RequiresFieldPrivacyFilter &&
                      decision.AuditWithoutExportedContent,
                    $"fee-free export guaranteed for {billing}/{format}");
            }
        }

        // SelfHosted and HostedSupporter stay fee-free for every billing status and format.
        // HostedFreeAlpha is locked by the billing/format loop above.
        foreach (var tier in Enum.GetValues<TenantPlanTier>())
        {
            if (tier == TenantPlanTier.HostedFreeAlpha)
                continue;

            var tierTenant = new TenantRecord(tenantId, TenantStatus.Active, tier, $"exp-tier-{tier}");
            foreach (var billing in Enum.GetValues<AccountBillingStatus>())
            {
                foreach (var format in Enum.GetValues<ExportFormat>())
                {
                    var decision = PortableExportPolicy.Evaluate(
                        tierTenant, activeMember, billing, validRequest with { Format = format });
                    Check(decision.Allowed &&
                          decision.DenialReason == ExportDenialReason.None &&
                          decision.FeeAmountUsd == 0m &&
                          decision.RequiresFieldPrivacyFilter &&
                          decision.AuditWithoutExportedContent,
                        $"fee-free export guaranteed for {tier}/{billing}/{format}");
                }
            }
        }

        // Suspended, DeletionPending tenants and Paused members retain fee-free portability!
        Check(PortableExportPolicy.Evaluate(suspendedTenant, activeMember, AccountBillingStatus.PastDue, validRequest).Allowed,
            "suspended tenant retains fee-free export");
        Check(PortableExportPolicy.Evaluate(deletingTenant, pausedMember, AccountBillingStatus.QuotaExceeded, validRequest).Allowed,
            "deletion-pending tenant with paused member retains fee-free export");

        // Security boundaries: missing intent/auth, cross-tenant, revoked membership, and deleted tenant fail closed.
        CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant, activeMember, AccountBillingStatus.FreeTier,
            validRequest with { ExplicitUserIntent = false }), ExportDenialReason.MissingIntentOrAuthorization);
        CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant, activeMember, AccountBillingStatus.FreeTier,
            validRequest with { AuthorizationVerified = false }), ExportDenialReason.MissingIntentOrAuthorization);
        CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant, activeMember, AccountBillingStatus.FreeTier,
            validRequest with { AuthenticatedPrincipalId = Guid.Empty }), ExportDenialReason.MissingIntentOrAuthorization);
        CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant, activeMember, AccountBillingStatus.FreeTier,
            validRequest with { AuthenticatedTenantId = Guid.Empty }), ExportDenialReason.MissingIntentOrAuthorization);
        CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant, activeMember, AccountBillingStatus.FreeTier,
            validRequest with { TargetTenantId = Guid.Empty }), ExportDenialReason.MissingIntentOrAuthorization);

        CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant, activeMember, AccountBillingStatus.FreeTier,
            validRequest with { TargetTenantId = otherTenantId }), ExportDenialReason.CrossTenantDenied);
        CheckExportDenied(PortableExportPolicy.Evaluate(
            new TenantRecord(otherTenantId, TenantStatus.Active, TenantPlanTier.HostedFreeAlpha, "other"),
            activeMember, AccountBillingStatus.FreeTier, validRequest), ExportDenialReason.CrossTenantDenied);
        CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant,
            new TenantMembershipBinding(principalId, otherTenantId, MembershipState.Active),
            AccountBillingStatus.FreeTier, validRequest), ExportDenialReason.CrossTenantDenied);

        CheckExportDenied(PortableExportPolicy.Evaluate(deletedTenant, activeMember, AccountBillingStatus.FreeTier,
            validRequest), ExportDenialReason.TenantAlreadyDeleted);
        CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant, leftMember, AccountBillingStatus.FreeTier,
            validRequest), ExportDenialReason.MembershipNotEligible);
        foreach (var state in new[] { MembershipState.Invited, MembershipState.PendingApproval })
        {
            foreach (var billing in new[] { AccountBillingStatus.PastDue, AccountBillingStatus.QuotaExceeded })
            {
                CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant,
                    new TenantMembershipBinding(principalId, tenantId, state),
                    billing, validRequest), ExportDenialReason.MembershipNotEligible);
            }
        }
        CheckExportDenied(PortableExportPolicy.Evaluate(activeTenant,
            new TenantMembershipBinding(Guid.NewGuid(), tenantId, MembershipState.Active),
            AccountBillingStatus.FreeTier, validRequest), ExportDenialReason.MembershipNotEligible);
    }

    private static void AssertSelfServiceAccountDeletionAndTombstoneCleanup()
    {
        var principalId = Guid.NewGuid();
        var otherPrincipalId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero);

        // Input and authorization guards on initiation.
        ExpectThrows<ArgumentException>(() =>
            AccountDeletionWorkflow.InitiateSelfService(Guid.Empty, principalId, tenantId, true, t0));
        ExpectThrows<ArgumentException>(() =>
            AccountDeletionWorkflow.InitiateSelfService(principalId, Guid.Empty, tenantId, true, t0));
        ExpectThrows<ArgumentException>(() =>
            AccountDeletionWorkflow.InitiateSelfService(principalId, principalId, Guid.Empty, true, t0));
        ExpectThrows<UnauthorizedAccessException>(() =>
            AccountDeletionWorkflow.InitiateSelfService(principalId, otherPrincipalId, tenantId, true, t0));
        ExpectThrows<InvalidOperationException>(() =>
            AccountDeletionWorkflow.InitiateSelfService(principalId, principalId, tenantId, false, t0));
        ExpectThrows<ArgumentOutOfRangeException>(() =>
            AccountDeletionWorkflow.InitiateSelfService(principalId, principalId, tenantId, true, t0, 0));
        ExpectThrows<ArgumentOutOfRangeException>(() =>
            AccountDeletionWorkflow.InitiateSelfService(principalId, principalId, tenantId, true, t0, 91));

        var workflow = AccountDeletionWorkflow.InitiateSelfService(
            principalId, principalId, tenantId, explicitUserConfirmation: true, t0, backupRetentionDays: 30);
        Check(workflow.Stage == DeletionRequestStage.Requested &&
              workflow.RequestId != Guid.Empty &&
              workflow.PrincipalId == principalId &&
              workflow.TenantId == tenantId &&
              workflow.RequestedAtUtc == t0 &&
              workflow.BackupRetentionDays == 30 &&
              workflow.BackupExpiryUtc is null &&
              workflow.Tombstone is null,
            "self-service deletion initialized without premature backup expiry");

        var tombstoneKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var otherKey = Enumerable.Range(33, 32).Select(i => (byte)i).ToArray();
        var zeroKey = new byte[32];

        // Server-keyed HMAC-SHA256 digest validation.
        ExpectThrows<ArgumentException>(() =>
            AccountDeletionWorkflow.ComputePrincipalDigest(Guid.Empty, principalId, tombstoneKey));
        ExpectThrows<ArgumentException>(() =>
            AccountDeletionWorkflow.ComputePrincipalDigest(tenantId, Guid.Empty, tombstoneKey));
        ExpectThrows<ArgumentException>(() =>
            AccountDeletionWorkflow.ComputePrincipalDigest(tenantId, principalId, new byte[31]));
        ExpectThrows<ArgumentException>(() =>
            AccountDeletionWorkflow.ComputePrincipalDigest(tenantId, principalId, new byte[33]));
        ExpectThrows<ArgumentException>(() =>
            AccountDeletionWorkflow.ComputePrincipalDigest(tenantId, principalId, zeroKey));

        var derivedDigest = AccountDeletionWorkflow.ComputePrincipalDigest(tenantId, principalId, tombstoneKey);
        var otherTenantDigest = AccountDeletionWorkflow.ComputePrincipalDigest(otherTenantId, principalId, tombstoneKey);
        var otherKeyDigest = AccountDeletionWorkflow.ComputePrincipalDigest(tenantId, principalId, otherKey);
        Check(derivedDigest.Length == 64 &&
              derivedDigest != otherTenantDigest &&
              derivedDigest != otherKeyDigest &&
              !derivedDigest.Contains(principalId.ToString("N"), StringComparison.OrdinalIgnoreCase),
            "tombstone digest is a 64-hex-char tenant- and key-scoped HMAC-SHA256");

        // Cannot skip stages or advance with partial revocation.
        ExpectThrows<InvalidOperationException>(() =>
            workflow.RecordPersonalDataErasure(true, true, true, true));
        ExpectThrows<InvalidOperationException>(() =>
            workflow.FinalizeTombstone("v1", tombstoneKey, t0.AddMinutes(1)));
        ExpectThrows<InvalidOperationException>(() => workflow.RecordAccessRevocation(false, true, true));
        ExpectThrows<InvalidOperationException>(() => workflow.RecordAccessRevocation(true, false, true));
        ExpectThrows<InvalidOperationException>(() => workflow.RecordAccessRevocation(true, true, false));

        var revoked = workflow.RecordAccessRevocation(true, true, true);
        Check(revoked.Stage == DeletionRequestStage.SessionsAndGrantsRevoked, "access revoked stage reached");
        // Safe idempotent retry of revocation.
        Check(revoked.RecordAccessRevocation(true, true, true).Stage == DeletionRequestStage.SessionsAndGrantsRevoked,
            "revocation retry is idempotent");

        // Partial personal-data erasure fails closed.
        ExpectThrows<InvalidOperationException>(() => revoked.RecordPersonalDataErasure(false, true, true, true));
        ExpectThrows<InvalidOperationException>(() => revoked.RecordPersonalDataErasure(true, false, true, true));
        ExpectThrows<InvalidOperationException>(() => revoked.RecordPersonalDataErasure(true, true, false, true));
        ExpectThrows<InvalidOperationException>(() => revoked.RecordPersonalDataErasure(true, true, true, false));

        var erased = revoked.RecordPersonalDataErasure(true, true, true, true);
        Check(erased.Stage == DeletionRequestStage.PersonalDataErased, "personal data erased stage reached");
        // Safe idempotent retry of erasure, but cannot regress back to revocation stage.
        Check(erased.RecordPersonalDataErasure(true, true, true, true).Stage == DeletionRequestStage.PersonalDataErased,
            "erasure retry is idempotent");
        ExpectThrows<InvalidOperationException>(() => erased.RecordAccessRevocation(true, true, true));

        // Tombstone rejects blank key IDs, invalid/zero keys, and backdated timestamps.
        ExpectThrows<ArgumentException>(() => erased.FinalizeTombstone(" ", tombstoneKey, t0.AddMinutes(5)));
        ExpectThrows<ArgumentException>(() => erased.FinalizeTombstone("v1", ReadOnlySpan<byte>.Empty, t0.AddMinutes(5)));
        ExpectThrows<ArgumentException>(() => erased.FinalizeTombstone("v1", zeroKey, t0.AddMinutes(5)));
        ExpectThrows<ArgumentOutOfRangeException>(() =>
            erased.FinalizeTombstone("v1", tombstoneKey, t0.AddSeconds(-1)));

        // Simulate cleanup finishing 2 days after initiation so any backup taken
        // before erasure finishes is still covered until completedAt + 30 days.
        var completedAt = t0.AddDays(2);
        var completed = erased.FinalizeTombstone(" v1 ", tombstoneKey, completedAt);
        Check(completed.Stage == DeletionRequestStage.CompletedTombstoned &&
              completed.Tombstone is not null &&
              completed.Tombstone.TombstoneId != Guid.Empty &&
              completed.Tombstone.TenantId == tenantId &&
              completed.Tombstone.KeyId == "v1" &&
              completed.Tombstone.SaltedPrincipalHash == derivedDigest &&
              completed.Tombstone.DeletedAtUtc == completedAt &&
              completed.BackupExpiryUtc == completedAt.AddDays(30) &&
              completed.Tombstone.BackupExpiryUtc == completedAt.AddDays(30),
            "tombstone finalized with key-versioned HMAC-SHA256 digest and expiry anchored at cleanup completion");

        var tombstone = completed.Tombstone!;
        // Completed workflow rejects further mutations.
        ExpectThrows<InvalidOperationException>(() => completed.RecordAccessRevocation(true, true, true));
        ExpectThrows<InvalidOperationException>(() => completed.RecordPersonalDataErasure(true, true, true, true));
        ExpectThrows<InvalidOperationException>(() => completed.FinalizeTombstone("v1", tombstoneKey, completedAt.AddMinutes(1)));

        // Key-versioned restore verification: retains v1 through backup expiry alongside rotated v2.
        var validKeyRing = new Dictionary<string, byte[]> { ["v1"] = tombstoneKey, ["v2"] = otherKey };
        var rotatedOnlyKeyRing = new Dictionary<string, byte[]> { ["v2"] = otherKey };
        var nullKeyRing = new Dictionary<string, byte[]> { ["v1"] = null! };
        var zeroKeyRing = new Dictionary<string, byte[]> { ["v1"] = zeroKey };
        var validTombstones = new[] { tombstone };

        ExpectThrows<ArgumentNullException>(() =>
            AccountDeletionWorkflow.CanRestoreAccessFromBackup(null!, tenantId, principalId, validKeyRing));
        ExpectThrows<ArgumentNullException>(() =>
            AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, tenantId, principalId, null!));
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, Guid.Empty, principalId, validKeyRing),
            "empty tenant rejected on backup restore check");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, tenantId, Guid.Empty, validKeyRing),
            "empty principal rejected on backup restore check");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, tenantId, principalId, validKeyRing),
            "deleted principal cannot be resurrected from backup");
        Check(AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, otherTenantId, principalId, validKeyRing),
            "tombstone is tenant-scoped");
        Check(AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, tenantId, otherPrincipalId, validKeyRing),
            "non-deleted principal remains restorable when key ring contains bound key version");

        // Key misconfiguration or missing rotated key version fails closed (never resurrects deleted access).
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, tenantId, principalId, rotatedOnlyKeyRing),
            "missing referenced key version denies restoration");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, tenantId, otherPrincipalId, rotatedOnlyKeyRing),
            "missing referenced key version denies tenant restoration fail-closed");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, tenantId, otherPrincipalId, nullKeyRing),
            "null key entry for referenced key version fails closed");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(validTombstones, tenantId, otherPrincipalId, zeroKeyRing),
            "all-zero key entry for referenced key version fails closed");

        // Corrupt or malformed tombstone records fail closed instead of being ignored.
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(new AccountTombstone?[] { null }, tenantId, otherPrincipalId, validKeyRing),
            "null tombstone entry fails closed");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(
                new[] { new AccountTombstone(Guid.NewGuid(), tenantId, " ", derivedDigest, completedAt, completedAt.AddDays(30)) },
                tenantId, otherPrincipalId, validKeyRing),
            "blank key ID on tenant tombstone fails closed");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(
                new[] { new AccountTombstone(Guid.NewGuid(), tenantId, "v1", null!, completedAt, completedAt.AddDays(30)) },
                tenantId, otherPrincipalId, validKeyRing),
            "null digest on tenant tombstone fails closed");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(
                new[] { new AccountTombstone(Guid.NewGuid(), tenantId, "v1", "", completedAt, completedAt.AddDays(30)) },
                tenantId, otherPrincipalId, validKeyRing),
            "empty digest on tenant tombstone fails closed");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(
                new[] { new AccountTombstone(Guid.NewGuid(), tenantId, "v1", new string('z', 64), completedAt, completedAt.AddDays(30)) },
                tenantId, otherPrincipalId, validKeyRing),
            "non-hex digest on tenant tombstone fails closed");
        Check(!AccountDeletionWorkflow.CanRestoreAccessFromBackup(
                new[] { new AccountTombstone(Guid.NewGuid(), tenantId, "v1", new string('A', 64), completedAt, completedAt.AddDays(30)) },
                tenantId, otherPrincipalId, validKeyRing),
            "uppercase non-canonical digest on tenant tombstone fails closed");

        ExpectThrows<ArgumentNullException>(() =>
            AccountDeletionWorkflow.IsBackupRetentionExpired(null!, t0));
        // Day 31 after initiation is still before day 32 (completedAt + 30 days),
        // preventing premature purge while a day-1 pre-erasure backup survives.
        Check(!AccountDeletionWorkflow.IsBackupRetentionExpired(tombstone, t0.AddDays(31)),
            "backup retention not yet expired while pre-erasure backups survive");
        Check(AccountDeletionWorkflow.IsBackupRetentionExpired(tombstone, completedAt.AddDays(30)),
            "backup retention expired at completion-anchored deadline");
    }

    private static void CheckExceeded(QuotaDecision decision, string expectedDimension) =>
        Check(!decision.Allowed &&
              decision.Reason == QuotaDenialReason.LimitExceeded &&
              decision.ExceededDimension == expectedDimension &&
              !decision.OveragesBilled,
            $"expected hard-stop limit exceeded on {expectedDimension}");

    private static void CheckExportDenied(PortableExportEntitlement entitlement, ExportDenialReason expectedReason) =>
        Check(!entitlement.Allowed &&
              entitlement.DenialReason == expectedReason &&
              entitlement.FeeAmountUsd == 0m &&
              entitlement.RequiresFieldPrivacyFilter &&
              entitlement.AuditWithoutExportedContent,
            $"expected export denial {expectedReason}");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void ExpectThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new Exception($"Expected {typeof(TException).Name} was not thrown.");
    }
}
