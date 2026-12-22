using System.Diagnostics;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using FamilyTree.ServiceDefaults;
using Microsoft.AspNetCore.Antiforgery;

namespace FamilyTree.Api;

internal static class PrivateApiMutationEndpoints
{
    internal sealed record ScopedPermissionRequest(Guid RecipientPrincipalId, string? Permission);
    internal sealed record ProposePersonRequest(string? DisplayName, bool? IsLiving);
    internal sealed record ProposeRelationshipRequest(
        Guid FromPersonId, Guid ToPersonId, string? Kind, string? Category,
        string? Citation, string? Label, DateOnly? Start, DateOnly? End);
    internal sealed record RelationshipVisibilityRequest(Guid RecipientPrincipalId);

    internal sealed record ScopedPersonEntryResponse(
        Guid ProposalId, Guid BranchId, Guid SubmittedBy,
        Guid PersonId, string DisplayName, bool IsLiving);

    internal sealed record RelationshipProvenanceResponse(
        Guid RelationshipId, Guid FamilyId, Guid BranchId,
        Guid FromPersonId, Guid ToPersonId, string Kind, string? Label,
        string Category, string Citation, DateOnly? StartDate, DateOnly? EndDate);

    internal sealed record ScopedRelationshipReviewEntryResponse(
        Guid ProposalId, Guid SubmittedBy,
        RelationshipProvenanceResponse? Provenance, bool ContentUnreadable);

    internal static void MapPrivateApiMutationEndpoints(this WebApplication app,
        IReadOnlyList<InteractiveOidc.Provider> providers)
    {
        var branch = PrivateApiEndpoints.FamilyBranchPath;

        app.MapPost($"{branch}/permissions/people",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteAuthorizationAsync(async () =>
                        {
                            var request = await PrivateApiEndpoints
                                .TryReadJsonAsync<ScopedPermissionRequest>(context);
                            if (request is null ||
                                !PrivateApiEndpoints.TryParseEnumName<
                                    SqliteFamilyStore.ScopedPersonPermission>(
                                    request.Permission, out var permission))
                                return Results.StatusCode(StatusCodes.Status404NotFound);
                            families.GrantScopedPersonPermission(familyId, branchId, principalId,
                                request.RecipientPrincipalId, permission);
                            return Results.NoContent();
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{branch}/permissions/people/{{recipientId:guid}}/{{permission}}",
            async (Guid familyId, Guid branchId, Guid recipientId, string permission,
                HttpContext context, VerifiedFamilyMembership membership,
                SqliteFamilyStore families, IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteAuthorizationAsync(() =>
                        {
                            if (!PrivateApiEndpoints.TryParseEnumName<
                                    SqliteFamilyStore.ScopedPersonPermission>(
                                    permission, out var parsed))
                                return Task.FromResult(Results.StatusCode(StatusCodes.Status404NotFound));
                            families.RevokeScopedPersonPermission(familyId, branchId, principalId,
                                recipientId, parsed);
                            return Task.FromResult(Results.NoContent());
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/people/proposals",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<ProposePersonRequest>(context);
                        if (request is null || string.IsNullOrWhiteSpace(request.DisplayName))
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        var proposalId = families.ProposeScopedPerson(familyId, branchId,
                            principalId, request.DisplayName, request.IsLiving ?? true);
                        return Results.Ok(new { proposalId });
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{branch}/people/proposals",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, viewer =>
                    {
                        if (!PrivateApiEndpoints.TryReadOptionalGuidQuery(
                                context, "after", out var after))
                            return Task.FromResult(Results.StatusCode(StatusCodes.Status404NotFound));
                        var page = families.ListScopedPendingPeoplePage(
                            familyId, branchId, viewer, after);
                        return Task.FromResult(Results.Ok(new
                        {
                            entries = page.Entries.Select(entry => new ScopedPersonEntryResponse(
                                entry.ProposalId, entry.BranchId, entry.SubmittedBy,
                                entry.Person.Id, entry.Person.DisplayName,
                                entry.Person.IsLiving)).ToArray(),
                            quarantineIds = page.QuarantineIds,
                            nextCursor = page.NextCursor
                        }));
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/people/proposals/{{proposalId:guid}}/review",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteModerationAsync(async () =>
                        {
                            var request = await PrivateApiEndpoints
                                .TryReadJsonAsync<PrivateApiEndpoints.ReviewDecisionRequest>(context);
                            if (request?.Approve is not { } approve)
                                return DeniedReview();
                            families.ReviewScopedPerson(familyId, branchId, principalId,
                                proposalId, approve);
                            return CompletedReview(approve);
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/people/proposals/{{proposalId:guid}}/quarantine",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteModerationAsync(() =>
                        {
                            families.QuarantineScopedPerson(familyId, branchId, principalId, proposalId);
                            return Task.FromResult(CompletedQuarantine());
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/people/proposals/{{proposalId:guid}}/undo",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteModerationAsync(() =>
                        {
                            families.UndoScopedPerson(familyId, branchId, principalId, proposalId);
                            return Task.FromResult(CompletedUndo());
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/permissions/relationships",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteAuthorizationAsync(async () =>
                        {
                            var request = await PrivateApiEndpoints
                                .TryReadJsonAsync<ScopedPermissionRequest>(context);
                            if (request is null ||
                                !PrivateApiEndpoints.TryParseEnumName<
                                    SqliteFamilyStore.ScopedRelationshipPermission>(
                                    request.Permission, out var permission))
                                return Results.StatusCode(StatusCodes.Status404NotFound);
                            families.GrantScopedRelationshipPermission(familyId, branchId, principalId,
                                request.RecipientPrincipalId, permission);
                            return Results.NoContent();
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{branch}/permissions/relationships/{{recipientId:guid}}/{{permission}}",
            async (Guid familyId, Guid branchId, Guid recipientId, string permission,
                HttpContext context, VerifiedFamilyMembership membership,
                SqliteFamilyStore families, IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteAuthorizationAsync(() =>
                        {
                            if (!PrivateApiEndpoints.TryParseEnumName<
                                    SqliteFamilyStore.ScopedRelationshipPermission>(
                                    permission, out var parsed))
                                return Task.FromResult(Results.StatusCode(StatusCodes.Status404NotFound));
                            families.RevokeScopedRelationshipPermission(familyId, branchId, principalId,
                                recipientId, parsed);
                            return Task.FromResult(Results.NoContent());
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/relationships/proposals",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<ProposeRelationshipRequest>(context);
                        if (request is null ||
                            !PrivateApiEndpoints.TryParseEnumName<RelationKind>(
                                request.Kind, out var kind) ||
                            !PrivateApiEndpoints.TryParseEnumName<AssociationCategory>(
                                request.Category, out var category) ||
                            string.IsNullOrWhiteSpace(request.Citation))
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        var proposalId = families.ProposeScopedRelationship(familyId, branchId,
                            principalId, request.FromPersonId, request.ToPersonId, kind, category,
                            request.Citation, request.Label, request.Start, request.End);
                        return Results.Ok(new { proposalId });
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{branch}/relationships/proposals",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, viewer =>
                    {
                        if (!PrivateApiEndpoints.TryReadOptionalGuidQuery(
                                context, "after", out var after))
                            return Task.FromResult(Results.StatusCode(StatusCodes.Status404NotFound));
                        var page = families.ListScopedPendingRelationships(
                            familyId, branchId, viewer, after);
                        return Task.FromResult(Results.Ok(ToReviewPageResponse(page)));
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{branch}/relationships/approved",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, viewer =>
                    {
                        if (!PrivateApiEndpoints.TryReadOptionalGuidQuery(
                                context, "after", out var after))
                            return Task.FromResult(Results.StatusCode(StatusCodes.Status404NotFound));
                        var page = families.ListScopedRelationshipsForUndo(
                            familyId, branchId, viewer, after);
                        return Task.FromResult(Results.Ok(ToReviewPageResponse(page)));
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{branch}/relationships/quarantine",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, viewer =>
                    {
                        if (!PrivateApiEndpoints.TryReadOptionalGuidQuery(
                                context, "after", out var after))
                            return Task.FromResult(Results.StatusCode(StatusCodes.Status404NotFound));
                        var page = families.ListScopedRelationshipQuarantineCandidates(
                            familyId, branchId, viewer, after);
                        return Task.FromResult(Results.Ok(new
                        {
                            proposalIds = page.ProposalIds,
                            nextCursor = page.NextCursor
                        }));
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/relationships/proposals/{{proposalId:guid}}/review",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteModerationAsync(async () =>
                        {
                            var request = await PrivateApiEndpoints
                                .TryReadJsonAsync<PrivateApiEndpoints.ReviewDecisionRequest>(context);
                            if (request?.Approve is not { } approve)
                                return DeniedReview();
                            families.ReviewScopedRelationship(familyId, branchId, principalId,
                                proposalId, approve);
                            return CompletedReview(approve);
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/relationships/proposals/{{proposalId:guid}}/quarantine",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteModerationAsync(() =>
                        {
                            families.QuarantineScopedRelationship(
                                familyId, branchId, principalId, proposalId);
                            return Task.FromResult(CompletedQuarantine());
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/relationships/proposals/{{proposalId:guid}}/undo",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteModerationAsync(() =>
                        {
                            families.UndoScopedRelationship(familyId, branchId, principalId, proposalId);
                            return Task.FromResult(CompletedUndo());
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/relationships/{{relationshipId:guid}}/visibility",
            async (Guid familyId, Guid branchId, Guid relationshipId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteAuthorizationAsync(async () =>
                        {
                            var request = await PrivateApiEndpoints
                                .TryReadJsonAsync<RelationshipVisibilityRequest>(context);
                            if (request is null)
                                return Results.StatusCode(StatusCodes.Status404NotFound);
                            families.GrantScopedRelationshipVisibility(familyId, branchId,
                                principalId, request.RecipientPrincipalId, relationshipId);
                            return Results.NoContent();
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{branch}/relationships/{{relationshipId:guid}}/visibility/{{recipientId:guid}}",
            async (Guid familyId, Guid branchId, Guid relationshipId, Guid recipientId,
                HttpContext context, VerifiedFamilyMembership membership,
                SqliteFamilyStore families, IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                        ExecuteAuthorizationAsync(() =>
                        {
                            families.RevokeScopedRelationshipVisibility(familyId, branchId,
                                principalId, recipientId, relationshipId);
                            return Task.FromResult(Results.NoContent());
                        }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{branch}/relationships",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, viewer =>
                    {
                        if (!PrivateApiEndpoints.TryReadOptionalGuidQuery(
                                context, "after", out var after) ||
                            !families.IsActiveMember(familyId, viewer))
                            return Task.FromResult(Results.StatusCode(StatusCodes.Status404NotFound));
                        var page = families.ListVisibleScopedRelationships(
                            familyId, branchId, viewer, after);
                        return Task.FromResult(Results.Ok(new
                        {
                            entries = page.Entries.Select(ToProvenanceResponse).ToArray(),
                            nextCursor = page.NextCursor
                        }));
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{branch}/relationships/{{relationshipId:guid}}",
            async (Guid familyId, Guid branchId, Guid relationshipId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, viewer =>
                    {
                        var item = families.GetVisibleScopedRelationship(
                            familyId, branchId, viewer, relationshipId);
                        return Task.FromResult(item is null
                            ? Results.StatusCode(StatusCodes.Status404NotFound)
                            : Results.Ok(ToProvenanceResponse(item)));
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);
    }

    private static object ToReviewPageResponse(SqliteFamilyStore.ScopedRelationshipReviewPage page) =>
        new
        {
            entries = page.Entries.Select(entry => new ScopedRelationshipReviewEntryResponse(
                entry.ProposalId, entry.SubmittedBy,
                entry.Provenance is null ? null : ToProvenanceResponse(entry.Provenance),
                entry.ContentUnreadable)).ToArray(),
            nextCursor = page.NextCursor
        };

    internal static async Task<IResult> ExecuteAuthorizationAsync(Func<Task<IResult>> action)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.Authorization);
        try
        {
            var result = await action();
            RecordAuthorization(activity, IsSuccess(result), timer.Elapsed);
            return result;
        }
        catch (UnauthorizedAccessException)
        {
            RecordAuthorization(activity, false, timer.Elapsed);
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or AccessViolationException))
        {
            FamilyTelemetry.CompleteWorkflowSpan(activity, FamilyOutcome.Failed);
            FamilyTelemetry.RecordWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Failed, timer.Elapsed);
            throw;
        }
    }

    internal static async Task<IResult> ExecuteModerationAsync(
        Func<Task<(IResult Result, ModerationOutcome Outcome, long AuditEvents)>> action)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.Moderation);
        try
        {
            var completed = await action();
            RecordMutationModeration(activity, completed.Outcome, timer.Elapsed, completed.AuditEvents);
            return completed.Result;
        }
        catch (UnauthorizedAccessException)
        {
            RecordMutationModeration(activity, ModerationOutcome.Denied, timer.Elapsed, 0);
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or AccessViolationException))
        {
            RecordMutationModeration(activity, ModerationOutcome.Failed, timer.Elapsed, 0);
            throw;
        }
    }

    private static (IResult Result, ModerationOutcome Outcome, long AuditEvents) DeniedReview() =>
        (Results.StatusCode(StatusCodes.Status404NotFound), ModerationOutcome.Denied, 0);

    private static (IResult Result, ModerationOutcome Outcome, long AuditEvents) CompletedReview(bool approve) =>
        (Results.NoContent(), approve ? ModerationOutcome.Approved : ModerationOutcome.Rejected, 1);

    private static (IResult Result, ModerationOutcome Outcome, long AuditEvents) CompletedQuarantine() =>
        (Results.NoContent(), ModerationOutcome.Rejected, 1);

    private static (IResult Result, ModerationOutcome Outcome, long AuditEvents) CompletedUndo() =>
        (Results.NoContent(), ModerationOutcome.Reverted, 1);

    private static bool IsSuccess(IResult result) =>
        result is IStatusCodeHttpResult status && status.StatusCode is >= 200 and < 300;

    private static void RecordAuthorization(Activity? activity, bool allowed, TimeSpan elapsed)
    {
        FamilyTelemetry.CompleteWorkflowSpan(activity, allowed ? FamilyOutcome.Allowed : FamilyOutcome.Denied);
        FamilyTelemetry.RecordAuthorizationDecision(allowed, elapsed);
    }

    private static void RecordMutationModeration(
        Activity? activity, ModerationOutcome outcome, TimeSpan elapsed, long auditEvents)
    {
        activity?.SetTag("familytree.moderation_outcome", ModerationLabel(outcome));
        var workflowOutcome = outcome switch
        {
            ModerationOutcome.Approved or ModerationOutcome.Rejected or ModerationOutcome.Reverted
                => FamilyOutcome.Allowed,
            ModerationOutcome.Denied => FamilyOutcome.Denied,
            _ => FamilyOutcome.Failed
        };
        FamilyTelemetry.CompleteWorkflowSpan(activity, workflowOutcome);
        FamilyTelemetry.RecordModeration(outcome, elapsed, auditEvents);
    }

    private static string ModerationLabel(ModerationOutcome outcome) => outcome switch
    {
        ModerationOutcome.Approved => "approved",
        ModerationOutcome.Rejected => "rejected",
        ModerationOutcome.Reverted => "reverted",
        ModerationOutcome.Denied => "denied",
        _ => "failed"
    };

    private static RelationshipProvenanceResponse ToProvenanceResponse(
        RelationshipProvenance provenance) =>
        new(provenance.Link.Id, provenance.FamilyId, provenance.BranchId,
            provenance.Link.FromPersonId, provenance.Link.ToPersonId,
            provenance.Link.Kind.ToString(), provenance.Link.Label,
            provenance.Category.ToString(), provenance.Citation,
            provenance.StartDate, provenance.EndDate);
}
