using FamilyTree.Mcp;

internal static class McpProposalWorkflowAssertions
{
    internal static void Run()
    {
        var now = new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero);
        var fullLocalCaps = new HashSet<McpCapability>
        {
            McpCapability.ReadSyntheticDemo,
            McpCapability.CreateLocalDraft,
            McpCapability.ReadLocalDrafts
        };
        var allCaps = Enum.GetValues<McpCapability>().ToHashSet();
        var allLocalScopes = McpScopes.LocalDemoScopes.ToHashSet(StringComparer.Ordinal);

        // 1. Identity binding & consent negotiation
        var consent = new McpConsentRecord(
            Guid.NewGuid(), "user-alice", "agent-copilot", "family-fictional-1",
            allCaps,
            new HashSet<string>(allLocalScopes) { "private:read", "admin:publish" },
            now.AddMinutes(-5), now.AddHours(2));

        var bound = McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            IsServerVerified: true,
            RequestedCapabilities: allCaps,
            RequestedScopes: new HashSet<string>(allLocalScopes) { "private:read", "admin:publish" },
            Consent: consent), now);

        Check(bound.Succeeded && bound.Session is not null && bound.PublicError is null,
            "verified user+agent with valid consent binds");
        var session = bound.Session!;
        Check(session.Identity.IsServerVerified &&
              session.Allows(McpCapability.CreateLocalDraft, now) &&
              session.Allows(McpCapability.ReadLocalDrafts, now) &&
              !session.Allows(McpCapability.ReadPrivateFamily, now) &&
              !session.Allows(McpCapability.PublishChanges, now) &&
              !session.AllowsPrivateAccess(now),
            "bound session grants only local capabilities and denies private access");
        Check(session.HasScope(McpScopes.DraftCreate, now) &&
              session.HasScope(McpScopes.DraftUpdate, now) &&
              session.HasScope(McpScopes.DraftLink, now) &&
              session.HasScope(McpScopes.DraftRead, now) &&
              !session.HasScope("private:read", now) &&
              !session.HasScope("admin:publish", now),
            "bound session strips private/admin scopes even when requested and consented");

        // Reject invalid binding attempts
        Check(!McpIdentityBinder.Bind(null, now).Succeeded, "null binding fails closed");
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            IsServerVerified: false, fullLocalCaps, allLocalScopes, consent), now).Succeeded,
            "unverified identity fails closed");
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            " ", "agent-copilot", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, consent), now).Succeeded,
            "blank user fails closed");
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "bad\nagent", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, consent), now).Succeeded,
            "control chars in agent id fail closed");
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", " leading-space",
            true, fullLocalCaps, allLocalScopes, consent), now).Succeeded,
            "untrimmed identifier fails closed");
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "USER-ALICE", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, consent), now).Succeeded,
            "agent impersonating user id fails closed");
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, null!, allLocalScopes, consent), now).Succeeded,
            "null requested capabilities fail closed");
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, fullLocalCaps, null!, consent), now).Succeeded,
            "null requested scopes fail closed");
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, null), now).Succeeded,
            "missing consent fails closed");
        var emptyConsentId = new McpConsentRecord(
            Guid.Empty, "user-alice", "agent-copilot", "family-fictional-1",
            fullLocalCaps, allLocalScopes, now.AddMinutes(-1), now.AddHours(1));
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, emptyConsentId), now).Succeeded,
            "empty consent id fails closed");
        var wrongUserConsent = new McpConsentRecord(
            Guid.NewGuid(), "user-bob", "agent-copilot", "family-fictional-1",
            fullLocalCaps, allLocalScopes, now.AddMinutes(-1), now.AddHours(1));
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, wrongUserConsent), now).Succeeded,
            "consent user mismatch fails closed");
        var wrongAgentConsent = new McpConsentRecord(
            Guid.NewGuid(), "user-alice", "agent-other", "family-fictional-1",
            fullLocalCaps, allLocalScopes, now.AddMinutes(-1), now.AddHours(1));
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, wrongAgentConsent), now).Succeeded,
            "consent agent mismatch fails closed");
        var wrongTenantConsent = new McpConsentRecord(
            Guid.NewGuid(), "user-alice", "agent-copilot", "family-other",
            fullLocalCaps, allLocalScopes, now.AddMinutes(-1), now.AddHours(1));
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, wrongTenantConsent), now).Succeeded,
            "consent tenant mismatch fails closed");
        var invalidLifetimeConsent = new McpConsentRecord(
            Guid.NewGuid(), "user-alice", "agent-copilot", "family-fictional-1",
            fullLocalCaps, allLocalScopes, now, now.AddHours(25));
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, invalidLifetimeConsent), now).Succeeded,
            "excessive consent lifetime fails closed");
        var expiredConsent = new McpConsentRecord(
            Guid.NewGuid(), "user-alice", "agent-copilot", "family-fictional-1",
            fullLocalCaps, allLocalScopes, now.AddHours(-2), now.AddHours(-1));
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, fullLocalCaps, allLocalScopes, expiredConsent), now).Succeeded,
            "expired consent fails closed");
        var emptyGrantConsent = new McpConsentRecord(
            Guid.NewGuid(), null!, null!, null!, null!, null!, now, now);
        Check(emptyGrantConsent.UserId == "" && emptyGrantConsent.ConsentedCapabilities.Count == 0 &&
              emptyGrantConsent.ConsentedScopes.Count == 0 && !emptyGrantConsent.IsActiveAt(now),
            "null consent fields normalize safely");
        var onlyPrivateConsent = new McpConsentRecord(
            Guid.NewGuid(), "user-alice", "agent-copilot", "family-fictional-1",
            new HashSet<McpCapability> { McpCapability.ReadPrivateFamily },
            new HashSet<string> { "private:read" },
            now.AddMinutes(-1), now.AddHours(1));
        Check(!McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-copilot", "family-fictional-1",
            true, new HashSet<McpCapability> { McpCapability.ReadPrivateFamily },
            new HashSet<string> { "private:read" }, onlyPrivateConsent), now).Succeeded,
            "private-only request yields empty grant and fails closed");

        // 2. Proposal staging for create/update/link + sanitized audit
        var workflow = new McpProposalWorkflow();
        var personA = Guid.NewGuid();
        var personB = Guid.NewGuid();

        var created = workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.CreatePerson, "Add fictional cousin Mira", "Cited in demo notes"), now);
        var updated = workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.UpdatePerson, "Update fictional nickname", null, personA), now);
        var linked = workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.LinkRelationship, "Link fictional siblings", "Demo link",
            personA, personB, "sibling"), now);

        Check(created.Succeeded && updated.Succeeded && linked.Succeeded &&
              created.Value!.Status == McpProposalStatus.PendingReview &&
              created.Value.RequiresIndependentHumanApproval &&
              !created.Value.DirectWriteApplied &&
              !created.Value.PublishedToApprovedRecords &&
              linked.Value!.RelationKind == "Sibling",
            "create, update, and link proposals stage pending independent human approval");

        // Invalid proposal requests
        Check(!workflow.StageProposal(null, new McpProposalRequest(
            McpProposalAction.CreatePerson, "test"), now).Succeeded, "null session denied");
        Check(!workflow.StageProposal(session, null, now).Succeeded, "null request denied");
        Check(!workflow.StageProposal(session, new McpProposalRequest(
            (McpProposalAction)99, "bad action"), now).Succeeded, "unknown action denied");
        Check(!workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.CreatePerson, " "), now).Succeeded, "blank summary denied");
        Check(!workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.CreatePerson, "bad\nsummary"), now).Succeeded, "control char summary denied");
        Check(!workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.CreatePerson, "ok", "bad\tnote"), now).Succeeded, "control char note denied");
        var surrogateSummary = workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.CreatePerson, "bad\uD800summary"), now);
        Check(!surrogateSummary.Succeeded &&
              surrogateSummary.PublicError == McpToolErrors.Redact() &&
              surrogateSummary.ReasonCode == "invalid_proposal",
            "unpaired surrogate summary denied without echoing the payload");
        var pairWorkflow = new McpProposalWorkflow();
        var pairedSummary = pairWorkflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.CreatePerson, "ok\uD842\uDFB7"), now);
        Check(pairedSummary.Succeeded && pairedSummary.Value!.Summary == "ok\uD842\uDFB7" &&
              pairedSummary.Value.Status == McpProposalStatus.PendingReview,
            "a valid surrogate pair can be staged as inert draft text");
        Check(!workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.UpdatePerson, "missing target", null, null), now).Succeeded,
            "update without target id denied");
        Check(!workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.LinkRelationship, "self link", null, personA, personA, "Parent"), now).Succeeded,
            "link with identical endpoints denied");
        Check(!workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.LinkRelationship, "other kind", null, personA, personB, "Other"), now).Succeeded,
            "link with Other relation kind denied");

        // Direct writes unconditionally rejected
        var createdProposal = created.Value!;
        var updatedProposal = updated.Value!;
        var linkedProposal = linked.Value!;
        var directWrite = workflow.AttemptDirectWrite(session, createdProposal.Id, now);
        Check(!directWrite.Succeeded && directWrite.ReasonCode == "direct_write_prohibited" &&
              directWrite.PublicError == McpToolErrors.Redact(),
            "direct write from agent is unconditionally rejected");
        Check(!workflow.AttemptDirectWrite(null, Guid.Empty, now).Succeeded,
            "direct write without session also rejected");

        // 3. Mandatory independent human approval (no self-approval, no agent approval)
        var selfReviewer = new McpHumanReviewerIdentity(
            "USER-ALICE", "family-fictional-1", IsServerVerified: true, IsHumanModerator: true);
        var selfResult = workflow.SubmitHumanReview(selfReviewer, createdProposal.Id, true, now);
        Check(!selfResult.Succeeded && selfResult.ReasonCode == "self_approval_prohibited",
            "proposing user cannot self-approve");

        var agentReviewer = new McpHumanReviewerIdentity(
            "agent-copilot", "family-fictional-1", IsServerVerified: true, IsHumanModerator: true);
        Check(!workflow.SubmitHumanReview(agentReviewer, createdProposal.Id, true, now).Succeeded,
            "proposing agent identity cannot approve its own proposal");

        var automatedReviewer = new McpHumanReviewerIdentity(
            "human-mod-bob", "family-fictional-1", IsServerVerified: true,
            IsHumanModerator: true, IsAutomatedAgent: true);
        Check(!workflow.SubmitHumanReview(automatedReviewer, createdProposal.Id, true, now).Succeeded,
            "automated agent cannot act as human reviewer");

        var unverifiedReviewer = new McpHumanReviewerIdentity(
            "human-mod-bob", "family-fictional-1", IsServerVerified: false, IsHumanModerator: true);
        Check(!workflow.SubmitHumanReview(unverifiedReviewer, createdProposal.Id, true, now).Succeeded,
            "unverified reviewer rejected");

        var nonModReviewer = new McpHumanReviewerIdentity(
            "human-viewer-bob", "family-fictional-1", IsServerVerified: true, IsHumanModerator: false);
        Check(!workflow.SubmitHumanReview(nonModReviewer, createdProposal.Id, true, now).Succeeded,
            "non-moderator reviewer rejected");

        var independentMod = new McpHumanReviewerIdentity(
            "human-mod-bob", "family-fictional-1", IsServerVerified: true, IsHumanModerator: true);

        // Authorized moderator can inspect pending proposals before deciding; unauthorized/self/cross-tenant stay isolated
        var reviewList = workflow.ListPendingProposalsForReview(independentMod);
        var reviewItem = workflow.GetProposalForReview(independentMod, createdProposal.Id, now);
        Check(reviewList.Succeeded && reviewList.Value!.Count == 3 &&
              reviewItem.Succeeded && reviewItem.Value!.Summary == "Add fictional cousin Mira" &&
              reviewItem.Value.Note == "Cited in demo notes" &&
              !workflow.GetProposalForReview(unverifiedReviewer, createdProposal.Id, now).Succeeded &&
              !workflow.ListPendingProposalsForReview(unverifiedReviewer).Succeeded &&
              workflow.ListPendingProposalsForReview(selfReviewer).Value!.Count == 0 &&
              workflow.GetProposalForReview(selfReviewer, createdProposal.Id, now).ReasonCode ==
                  workflow.GetProposalForReview(selfReviewer, Guid.NewGuid(), now).ReasonCode &&
              !workflow.GetProposalForReview(selfReviewer, createdProposal.Id, now).Succeeded,
            "independent human moderator inspects stored proposals prior to deciding");

        var approved = workflow.SubmitHumanReview(independentMod, createdProposal.Id, approve: true, now);
        Check(approved.Succeeded &&
              approved.Value!.Status == McpProposalStatus.ApprovedForHandoff &&
              approved.Value.ReviewedByUserId == "human-mod-bob" &&
              !approved.Value.DirectWriteApplied &&
              !approved.Value.PublishedToApprovedRecords,
            "independent human moderator approves proposal for handoff without mutating approved records");

        // Re-reviewing an already decided proposal fails
        Check(!workflow.SubmitHumanReview(independentMod, createdProposal.Id, approve: false, now).Succeeded,
            "already-reviewed proposal cannot be decided twice");

        // Rejection path
        var rejected = workflow.SubmitHumanReview(independentMod, updatedProposal.Id, approve: false, now);
        Check(rejected.Succeeded && rejected.Value!.Status == McpProposalStatus.Rejected,
            "independent human moderator can reject a pending proposal");

        // Scoped withdrawal check: CreateLocalDraft + demo:draft:create alone cannot withdraw an UpdatePerson proposal
        var narrowConsent = new McpConsentRecord(
            Guid.NewGuid(), "user-alice", "agent-narrow", "family-fictional-1",
            new HashSet<McpCapability> { McpCapability.CreateLocalDraft },
            new HashSet<string> { McpScopes.DraftCreate },
            now.AddMinutes(-1), now.AddHours(1));
        var narrowSession = McpIdentityBinder.Bind(new McpIdentityBindingRequest(
            "user-alice", "agent-narrow", "family-fictional-1",
            IsServerVerified: true,
            new HashSet<McpCapability> { McpCapability.CreateLocalDraft },
            new HashSet<string> { McpScopes.DraftCreate },
            narrowConsent), now).Session!;
        var pendingUpdate = workflow.StageProposal(session, new McpProposalRequest(
            McpProposalAction.UpdatePerson, "Pending update for scope check", null, personA), now).Value!;
        var narrowWithdraw = workflow.WithdrawProposal(narrowSession, pendingUpdate.Id, now);
        Check(!narrowWithdraw.Succeeded && narrowWithdraw.ReasonCode == "not_found_or_denied" &&
              narrowWithdraw.PublicError == McpToolErrors.Redact(),
            "session missing action-specific scope cannot withdraw proposals of another action");
        Check(workflow.WithdrawProposal(session, pendingUpdate.Id, now).Succeeded,
            "session with matching update scope can withdraw its own pending update proposal");

        // Withdrawal path
        var withdrawn = workflow.WithdrawProposal(session, linkedProposal.Id, now);
        Check(withdrawn.Succeeded && withdrawn.Value!.Status == McpProposalStatus.Withdrawn,
            "proposing session can withdraw a pending proposal");
        Check(!workflow.WithdrawProposal(session, linkedProposal.Id, now).Succeeded,
            "already-withdrawn proposal cannot be withdrawn twice");
        Check(!workflow.WithdrawProposal(session, Guid.NewGuid(), now).Succeeded,
            "unknown proposal withdraw fails closed");

        // Listing & reading
        var fetched = workflow.GetProposal(session, createdProposal.Id, now);
        var listed = workflow.ListProposals(session, now);
        Check(fetched.Succeeded && fetched.Value!.Id == createdProposal.Id &&
              listed.Succeeded && listed.Value!.Count == 4,
            "bound session reads and lists its own proposals");

        // Sanitized audit log check (zero raw summaries, notes, or user IDs)
        var audit = workflow.GetSanitizedAuditLog(independentMod);
        Check(audit.Succeeded && audit.Value!.Count >= 6 &&
              !workflow.GetSanitizedAuditLog(null).Succeeded &&
              !workflow.GetSanitizedAuditLog(unverifiedReviewer).Succeeded &&
              !workflow.GetSanitizedAuditLog(nonModReviewer).Succeeded &&
              !workflow.GetSanitizedAuditLog(automatedReviewer).Succeeded &&
              !workflow.GetSanitizedAuditLog(independentMod with { TenantFamilyId = " " }).Succeeded &&
              workflow.GetSanitizedAuditLog(new McpHumanReviewerIdentity(
                  "human-mod-other", "family-other", true, true)).Value!.Count == 0 &&
              audit.Value.All(entry =>
                  !entry.ActorIdHash.Contains("alice", StringComparison.OrdinalIgnoreCase) &&
                  !entry.ActorIdHash.Contains("bob", StringComparison.OrdinalIgnoreCase) &&
                  (entry.AgentIdHash is null ||
                   !entry.AgentIdHash.Contains("copilot", StringComparison.OrdinalIgnoreCase)) &&
                  !entry.ReasonCode.Contains("Mira", StringComparison.OrdinalIgnoreCase)),
            "verified moderators see only their tenant's sanitized audit with hashed actors and fixed reason codes");

        // Revocation (single capability, session revoke, consent revoke)
        Check(session.RevokeCapability(McpCapability.CreateLocalDraft) &&
              !workflow.StageProposal(session, new McpProposalRequest(
                  McpProposalAction.CreatePerson, "blocked after cap revoke"), now).Succeeded &&
              !workflow.WithdrawProposal(session, createdProposal.Id, now).Succeeded &&
              workflow.ListProposals(session, now).Succeeded,
            "revoking CreateLocalDraft blocks staging/withdraw while ReadLocalDrafts stays active");
        Check(session.Revoke() && !session.Revoke() && session.IsRevoked &&
              !workflow.ListProposals(session, now).Succeeded &&
              !workflow.GetProposal(session, createdProposal.Id, now).Succeeded,
            "revoking session blocks all subsequent operations");
        Check(consent.Revoke() && !consent.Revoke() && consent.IsRevoked &&
              !McpIdentityBinder.Bind(new McpIdentityBindingRequest(
                  "user-alice", "agent-copilot", "family-fictional-1",
                  true, fullLocalCaps, allLocalScopes, consent), now).Succeeded,
            "revoking consent prevents re-binding");

        Console.WriteLine("PASS MCP identity binding, consent negotiation, proposal review and sanitized audit");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
