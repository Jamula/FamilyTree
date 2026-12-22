using System.Security.Cryptography;
using System.Text;
using FamilyTree.Domain;

namespace FamilyTree.Mcp;

public enum McpProposalAction
{
    CreatePerson,
    UpdatePerson,
    LinkRelationship
}

public enum McpProposalStatus
{
    PendingReview,
    ApprovedForHandoff,
    Rejected,
    Withdrawn
}

public sealed record McpProposalRequest(
    McpProposalAction Action,
    string Summary,
    string? Note = null,
    Guid? TargetRecordId = null,
    Guid? SecondaryRecordId = null,
    string? RelationKind = null);

public sealed record McpManagedProposal(
    Guid Id,
    string TenantFamilyId,
    string ProposingUserId,
    string ProposingAgentId,
    McpProposalAction Action,
    string Summary,
    string? Note,
    Guid? TargetRecordId,
    Guid? SecondaryRecordId,
    string? RelationKind,
    McpProposalStatus Status,
    bool RequiresIndependentHumanApproval,
    bool DirectWriteApplied,
    bool PublishedToApprovedRecords,
    string? ReviewedByUserId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ReviewedAtUtc);

public sealed record McpHumanReviewerIdentity(
    string ReviewerUserId,
    string TenantFamilyId,
    bool IsServerVerified,
    bool IsHumanModerator,
    bool IsAutomatedAgent = false);

/// <summary>
/// Sanitized audit entry containing only fixed reason codes, hashed actor
/// fingerprints, and structural metadata. Raw proposal text, names, notes,
/// file paths, and exception details are never recorded here.
/// </summary>
public sealed record McpAuditEntry(
    Guid EventId,
    DateTimeOffset TimestampUtc,
    string EventKind,
    string TenantFamilyId,
    string ActorIdHash,
    string? AgentIdHash,
    Guid? ProposalId,
    McpProposalAction? Action,
    string Outcome,
    string ReasonCode);

public sealed record McpOperationResult<T>(
    bool Succeeded,
    T? Value,
    string ReasonCode,
    string? PublicError);

/// <summary>
/// Scoped proposal staging, mandatory independent human review, strict
/// self-approval/direct-write denial, and sanitized audit logging.
/// Never writes to or publishes approved family records.
/// </summary>
public sealed class McpProposalWorkflow
{
    private const int MaxPendingProposalsPerTenant = 100;
    private const int MaxTerminalProposalsPerTenant = 100;
    private const int MaxAuditEntriesPerTenant = 1000;
    private const int MaxTrackedAuditTenants = 100;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, McpManagedProposal> _proposals = new();
    private readonly Dictionary<string, Queue<McpAuditEntry>> _auditByTenant =
        new(StringComparer.Ordinal);

    public McpOperationResult<McpManagedProposal> StageProposal(
        McpBoundAgentSession? session,
        McpProposalRequest? request,
        DateTimeOffset nowUtc)
    {
        if (session is null || !session.IsActiveAt(nowUtc))
            return Deny<McpManagedProposal>("session_inactive");
        if (request is null || !Enum.IsDefined(request.Action))
        {
            RecordAudit(nowUtc, "ProposalStageDenied", session.Identity.TenantFamilyId,
                session.Identity.UserId, session.Identity.AgentId, null, null,
                "denied", "invalid_proposal");
            return Deny<McpManagedProposal>("invalid_proposal");
        }

        var requiredScope = RequiredScopeFor(request.Action);
        if (!session.Allows(McpCapability.CreateLocalDraft, nowUtc) ||
            !session.HasScope(requiredScope, nowUtc))
        {
            RecordAudit(nowUtc, "ProposalStageDenied", session.Identity.TenantFamilyId,
                session.Identity.UserId, session.Identity.AgentId, null, request.Action,
                "denied", "capability_or_scope_denied");
            return Deny<McpManagedProposal>("capability_or_scope_denied");
        }

        if (!TryValidateRequest(request, out var normalizedRelationKind))
        {
            RecordAudit(nowUtc, "ProposalStageDenied", session.Identity.TenantFamilyId,
                session.Identity.UserId, session.Identity.AgentId, null, request.Action,
                "denied", "invalid_proposal");
            return Deny<McpManagedProposal>("invalid_proposal");
        }

        lock (_gate)
        {
            if (!CanTrackAuditTenantLocked(session.Identity.TenantFamilyId))
                return Deny<McpManagedProposal>("audit_capacity_reached");

            var pendingCount = _proposals.Values.Count(
                p => p.Status == McpProposalStatus.PendingReview &&
                     string.Equals(p.TenantFamilyId, session.Identity.TenantFamilyId,
                         StringComparison.Ordinal));
            if (pendingCount >= MaxPendingProposalsPerTenant)
            {
                AppendAuditLocked(nowUtc, "ProposalStageDenied", session.Identity.TenantFamilyId,
                    session.Identity.UserId, session.Identity.AgentId, null, request.Action,
                    "denied", "tenant_draft_limit_reached");
                return Deny<McpManagedProposal>("tenant_draft_limit_reached");
            }

            var proposal = new McpManagedProposal(
                Id: Guid.NewGuid(),
                TenantFamilyId: session.Identity.TenantFamilyId,
                ProposingUserId: session.Identity.UserId,
                ProposingAgentId: session.Identity.AgentId,
                Action: request.Action,
                Summary: request.Summary.Trim(),
                Note: request.Note?.Trim(),
                TargetRecordId: request.TargetRecordId,
                SecondaryRecordId: request.SecondaryRecordId,
                RelationKind: normalizedRelationKind,
                Status: McpProposalStatus.PendingReview,
                RequiresIndependentHumanApproval: true,
                DirectWriteApplied: false,
                PublishedToApprovedRecords: false,
                ReviewedByUserId: null,
                CreatedAtUtc: nowUtc,
                ReviewedAtUtc: null);

            _proposals.Add(proposal.Id, proposal);
            AppendAuditLocked(nowUtc, "ProposalStaged", proposal.TenantFamilyId,
                proposal.ProposingUserId, proposal.ProposingAgentId, proposal.Id,
                proposal.Action, "allowed", "staged_pending_human_review");
            return Ok(proposal, "staged_pending_human_review");
        }
    }

    public McpOperationResult<McpManagedProposal> GetProposal(
        McpBoundAgentSession? session,
        Guid proposalId,
        DateTimeOffset nowUtc)
    {
        if (session is null ||
            !session.Allows(McpCapability.ReadLocalDrafts, nowUtc) ||
            !session.HasScope(McpScopes.DraftRead, nowUtc))
            return Deny<McpManagedProposal>("not_found_or_denied");

        lock (_gate)
        {
            if (!_proposals.TryGetValue(proposalId, out var proposal) ||
                !string.Equals(proposal.TenantFamilyId, session.Identity.TenantFamilyId,
                    StringComparison.Ordinal) ||
                !string.Equals(proposal.ProposingUserId, session.Identity.UserId,
                    StringComparison.Ordinal))
            {
                AppendAuditLocked(nowUtc, "ProposalReadDenied", session.Identity.TenantFamilyId,
                    session.Identity.UserId, session.Identity.AgentId, null, null,
                    "denied", "not_found_or_denied", allowCreateTenantSlot: false);
                return Deny<McpManagedProposal>("not_found_or_denied");
            }

            return Ok(proposal, "ok");
        }
    }

    public McpOperationResult<IReadOnlyList<McpManagedProposal>> ListProposals(
        McpBoundAgentSession? session,
        DateTimeOffset nowUtc)
    {
        if (session is null ||
            !session.Allows(McpCapability.ReadLocalDrafts, nowUtc) ||
            !session.HasScope(McpScopes.DraftRead, nowUtc))
            return Deny<IReadOnlyList<McpManagedProposal>>("capability_or_scope_denied");

        lock (_gate)
        {
            IReadOnlyList<McpManagedProposal> visible = _proposals.Values
                .Where(p =>
                    string.Equals(p.TenantFamilyId, session.Identity.TenantFamilyId,
                        StringComparison.Ordinal) &&
                    string.Equals(p.ProposingUserId, session.Identity.UserId,
                        StringComparison.Ordinal))
                .ToArray();
            return Ok(visible, "ok");
        }
    }

    public McpOperationResult<McpManagedProposal> WithdrawProposal(
        McpBoundAgentSession? session,
        Guid proposalId,
        DateTimeOffset nowUtc)
    {
        if (session is null || !session.Allows(McpCapability.CreateLocalDraft, nowUtc))
            return Deny<McpManagedProposal>("not_found_or_denied");

        lock (_gate)
        {
            if (!_proposals.TryGetValue(proposalId, out var proposal) ||
                !string.Equals(proposal.TenantFamilyId, session.Identity.TenantFamilyId,
                    StringComparison.Ordinal) ||
                !string.Equals(proposal.ProposingUserId, session.Identity.UserId,
                    StringComparison.Ordinal) ||
                !session.HasScope(RequiredScopeFor(proposal.Action), nowUtc))
                return Deny<McpManagedProposal>("not_found_or_denied");

            if (proposal.Status != McpProposalStatus.PendingReview)
                return Deny<McpManagedProposal>("proposal_not_pending");

            var updated = proposal with { Status = McpProposalStatus.Withdrawn };
            _proposals[proposalId] = updated;
            PruneTerminalProposalsLocked(updated.TenantFamilyId);
            AppendAuditLocked(nowUtc, "ProposalWithdrawn", updated.TenantFamilyId,
                session.Identity.UserId, session.Identity.AgentId, updated.Id,
                updated.Action, "allowed", "withdrawn");
            return Ok(updated, "withdrawn");
        }
    }

    /// <summary>
    /// Direct writes from MCP agents to approved family records are
    /// unconditionally prohibited. Always fails closed and audits active
    /// session attempts without letting inactive sessions displace tenant logs.
    /// </summary>
    public McpOperationResult<bool> AttemptDirectWrite(
        McpBoundAgentSession? session,
        Guid proposalId,
        DateTimeOffset nowUtc)
    {
        if (session is not null && session.IsActiveAt(nowUtc))
        {
            RecordAudit(nowUtc, "DirectWriteDenied", session.Identity.TenantFamilyId,
                session.Identity.UserId, session.Identity.AgentId,
                proposalId == Guid.Empty ? null : proposalId, null,
                "denied", "direct_write_prohibited");
        }

        return Deny<bool>("direct_write_prohibited");
    }

    /// <summary>
    /// Allows an authorized independent same-tenant human moderator to inspect
    /// stored proposal details. Unknown, cross-tenant, and self-proposed drafts
    /// return identical redacted denials.
    /// </summary>
    public McpOperationResult<McpManagedProposal> GetProposalForReview(
        McpHumanReviewerIdentity? reviewer,
        Guid proposalId,
        DateTimeOffset nowUtc)
    {
        if (!IsAuthorizedHumanReviewer(reviewer))
            return Deny<McpManagedProposal>("reviewer_unauthorized");

        lock (_gate)
        {
            if (!_proposals.TryGetValue(proposalId, out var proposal) ||
                !string.Equals(proposal.TenantFamilyId, reviewer!.TenantFamilyId,
                    StringComparison.Ordinal) ||
                IsSelfReviewer(reviewer.ReviewerUserId, proposal))
            {
                AppendAuditLocked(nowUtc, "ReviewReadDenied", reviewer!.TenantFamilyId,
                    reviewer.ReviewerUserId, null, null, null,
                    "denied", "not_found_or_denied", allowCreateTenantSlot: false);
                return Deny<McpManagedProposal>("not_found_or_denied");
            }

            return Ok(proposal, "ok");
        }
    }

    /// <summary>
    /// Lists pending proposals in the moderator's tenant that the moderator is
    /// independently eligible to review (excluding self-proposed drafts).
    /// </summary>
    public McpOperationResult<IReadOnlyList<McpManagedProposal>> ListPendingProposalsForReview(
        McpHumanReviewerIdentity? reviewer)
    {
        if (!IsAuthorizedHumanReviewer(reviewer))
            return Deny<IReadOnlyList<McpManagedProposal>>("reviewer_unauthorized");

        lock (_gate)
        {
            IReadOnlyList<McpManagedProposal> pending = _proposals.Values
                .Where(p =>
                    p.Status == McpProposalStatus.PendingReview &&
                    string.Equals(p.TenantFamilyId, reviewer!.TenantFamilyId,
                        StringComparison.Ordinal) &&
                    !IsSelfReviewer(reviewer.ReviewerUserId, p))
                .ToArray();
            return Ok(pending, "ok");
        }
    }

    /// <summary>
    /// Independent human moderator decision on a staged proposal. Strictly
    /// rejects self-approval, automated agents, unverified reviewers, and
    /// cross-tenant lookups. Approved proposals remain un-published drafts
    /// awaiting M02/M03 server-side persistence integration.
    /// </summary>
    public McpOperationResult<McpManagedProposal> SubmitHumanReview(
        McpHumanReviewerIdentity? reviewer,
        Guid proposalId,
        bool approve,
        DateTimeOffset nowUtc)
    {
        if (!IsAuthorizedHumanReviewer(reviewer))
            return Deny<McpManagedProposal>("reviewer_unauthorized");

        lock (_gate)
        {
            if (!_proposals.TryGetValue(proposalId, out var proposal) ||
                !string.Equals(proposal.TenantFamilyId, reviewer!.TenantFamilyId,
                    StringComparison.Ordinal))
            {
                AppendAuditLocked(nowUtc, "ReviewDenied", reviewer!.TenantFamilyId,
                    reviewer.ReviewerUserId, null, null, null,
                    "denied", "not_found_or_denied", allowCreateTenantSlot: false);
                return Deny<McpManagedProposal>("not_found_or_denied");
            }

            if (IsSelfReviewer(reviewer.ReviewerUserId, proposal))
            {
                AppendAuditLocked(nowUtc, "SelfApprovalDenied", proposal.TenantFamilyId,
                    reviewer.ReviewerUserId, null, proposal.Id, proposal.Action,
                    "denied", "self_approval_prohibited");
                return Deny<McpManagedProposal>("self_approval_prohibited");
            }

            if (proposal.Status != McpProposalStatus.PendingReview)
            {
                AppendAuditLocked(nowUtc, "ReviewDenied", proposal.TenantFamilyId,
                    reviewer.ReviewerUserId, null, proposal.Id, proposal.Action,
                    "denied", "proposal_not_pending");
                return Deny<McpManagedProposal>("proposal_not_pending");
            }

            var nextStatus = approve
                ? McpProposalStatus.ApprovedForHandoff
                : McpProposalStatus.Rejected;
            var updated = proposal with
            {
                Status = nextStatus,
                DirectWriteApplied = false,
                PublishedToApprovedRecords = false,
                ReviewedByUserId = reviewer.ReviewerUserId,
                ReviewedAtUtc = nowUtc
            };
            _proposals[proposalId] = updated;
            PruneTerminalProposalsLocked(updated.TenantFamilyId);

            var eventKind = approve ? "ProposalApprovedForHandoff" : "ProposalRejected";
            var reasonCode = approve ? "approved_for_handoff" : "rejected_by_human";
            AppendAuditLocked(nowUtc, eventKind, updated.TenantFamilyId,
                reviewer.ReviewerUserId, null, updated.Id, updated.Action,
                "allowed", reasonCode);
            return Ok(updated, reasonCode);
        }
    }

    /// <summary>Derives the audit tenant from a verified human moderator, never from a caller-supplied tenant.</summary>
    public McpOperationResult<IReadOnlyList<McpAuditEntry>> GetSanitizedAuditLog(
        McpHumanReviewerIdentity? reviewer)
    {
        if (!IsAuthorizedHumanReviewer(reviewer))
            return Deny<IReadOnlyList<McpAuditEntry>>("reviewer_unauthorized");

        lock (_gate)
        {
            var entries = _auditByTenant.TryGetValue(reviewer!.TenantFamilyId, out var queue)
                ? queue.ToArray()
                : Array.Empty<McpAuditEntry>();
            return Ok<IReadOnlyList<McpAuditEntry>>(entries, "ok");
        }
    }

    private static bool IsAuthorizedHumanReviewer(McpHumanReviewerIdentity? reviewer) =>
        reviewer is not null &&
        reviewer.IsServerVerified &&
        reviewer.IsHumanModerator &&
        !reviewer.IsAutomatedAgent &&
        McpIdentityBinder.IsValidIdentifier(reviewer.ReviewerUserId) &&
        McpIdentityBinder.IsValidIdentifier(reviewer.TenantFamilyId);

    private static bool IsSelfReviewer(string reviewerUserId, McpManagedProposal proposal) =>
        string.Equals(reviewerUserId, proposal.ProposingUserId,
            StringComparison.OrdinalIgnoreCase) ||
        string.Equals(reviewerUserId, proposal.ProposingAgentId,
            StringComparison.OrdinalIgnoreCase);

    private void PruneTerminalProposalsLocked(string tenantFamilyId)
    {
        var terminalIds = _proposals.Values
            .Where(p => p.Status != McpProposalStatus.PendingReview &&
                        string.Equals(p.TenantFamilyId, tenantFamilyId,
                            StringComparison.Ordinal))
            .OrderBy(p => p.ReviewedAtUtc ?? p.CreatedAtUtc)
            .Select(p => p.Id)
            .ToArray();
        var overflow = terminalIds.Length - MaxTerminalProposalsPerTenant;
        for (var i = 0; i < overflow; i++)
            _proposals.Remove(terminalIds[i]);
    }

    private static string RequiredScopeFor(McpProposalAction action) => action switch
    {
        McpProposalAction.CreatePerson => McpScopes.DraftCreate,
        McpProposalAction.UpdatePerson => McpScopes.DraftUpdate,
        _ => McpScopes.DraftLink
    };

    private static bool TryValidateRequest(
        McpProposalRequest request,
        out string? normalizedRelationKind)
    {
        normalizedRelationKind = null;
        if (!IsSafeText(request.Summary, required: true, maxLength: 256) ||
            !IsSafeText(request.Note, required: false, maxLength: 256))
            return false;

        if (request.Action == McpProposalAction.UpdatePerson)
            return request.TargetRecordId is Guid target && target != Guid.Empty;

        if (request.Action == McpProposalAction.LinkRelationship)
        {
            if (request.TargetRecordId is not Guid from || from == Guid.Empty ||
                request.SecondaryRecordId is not Guid to || to == Guid.Empty ||
                from == to)
                return false;
            if (!Enum.TryParse<RelationKind>(request.RelationKind, true, out var kind) ||
                !Enum.IsDefined(kind) || kind == RelationKind.Other)
                return false;
            normalizedRelationKind = kind.ToString();
        }

        return true;
    }

    private static bool IsSafeText(string? value, bool required, int maxLength)
    {
        if (value is null) return !required;
        if (required && string.IsNullOrWhiteSpace(value)) return false;
        return value.Length <= maxLength &&
               !value.Any(char.IsControl) &&
               !McpToolErrors.HasUnpairedSurrogate(value);
    }

    private void RecordAudit(
        DateTimeOffset timestampUtc,
        string eventKind,
        string tenantFamilyId,
        string actorUserId,
        string? agentId,
        Guid? proposalId,
        McpProposalAction? action,
        string outcome,
        string reasonCode)
    {
        lock (_gate)
            AppendAuditLocked(timestampUtc, eventKind, tenantFamilyId, actorUserId,
                agentId, proposalId, action, outcome, reasonCode);
    }

    private bool CanTrackAuditTenantLocked(string tenantFamilyId) =>
        _auditByTenant.ContainsKey(tenantFamilyId) ||
        _auditByTenant.Count < MaxTrackedAuditTenants;

    private void AppendAuditLocked(
        DateTimeOffset timestampUtc,
        string eventKind,
        string tenantFamilyId,
        string actorUserId,
        string? agentId,
        Guid? proposalId,
        McpProposalAction? action,
        string outcome,
        string reasonCode,
        bool allowCreateTenantSlot = true)
    {
        if (!_auditByTenant.TryGetValue(tenantFamilyId, out var queue))
        {
            if (!allowCreateTenantSlot || _auditByTenant.Count >= MaxTrackedAuditTenants)
                return;
            queue = new Queue<McpAuditEntry>();
            _auditByTenant.Add(tenantFamilyId, queue);
        }

        if (queue.Count >= MaxAuditEntriesPerTenant)
            queue.Dequeue();

        queue.Enqueue(new McpAuditEntry(
            EventId: Guid.NewGuid(),
            TimestampUtc: timestampUtc,
            EventKind: eventKind,
            TenantFamilyId: tenantFamilyId,
            ActorIdHash: HashOpaqueId(actorUserId),
            AgentIdHash: agentId is null ? null : HashOpaqueId(agentId),
            ProposalId: proposalId,
            Action: action,
            Outcome: outcome,
            ReasonCode: reasonCode));
    }

    private static string HashOpaqueId(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexStringLower(bytes.AsSpan(0, 8));
    }

    private static McpOperationResult<T> Ok<T>(T value, string reasonCode) =>
        new(true, value, reasonCode, null);

    private static McpOperationResult<T> Deny<T>(string reasonCode) =>
        new(false, default, reasonCode, McpToolErrors.Redact());
}
