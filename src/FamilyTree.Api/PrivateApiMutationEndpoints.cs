using FamilyTree.Domain;
using FamilyTree.Persistence;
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
                    context, providers, membership, antiforgery, async principalId =>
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
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{branch}/permissions/people/{{recipientId:guid}}/{{permission}}",
            async (Guid familyId, Guid branchId, Guid recipientId, string permission,
                HttpContext context, VerifiedFamilyMembership membership,
                SqliteFamilyStore families, IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        if (!PrivateApiEndpoints.TryParseEnumName<
                                SqliteFamilyStore.ScopedPersonPermission>(
                                permission, out var parsed))
                            return Task.FromResult(Results.StatusCode(StatusCodes.Status404NotFound));
                        families.RevokeScopedPersonPermission(familyId, branchId, principalId,
                            recipientId, parsed);
                        return Task.FromResult(Results.NoContent());
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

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
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<PrivateApiEndpoints.ReviewDecisionRequest>(context);
                        if (request?.Approve is not { } approve)
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        families.ReviewScopedPerson(familyId, branchId, principalId,
                            proposalId, approve);
                        return Results.NoContent();
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/people/proposals/{{proposalId:guid}}/quarantine",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        families.QuarantineScopedPerson(familyId, branchId, principalId, proposalId);
                        return Task.FromResult(Results.NoContent());
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/people/proposals/{{proposalId:guid}}/undo",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        families.UndoScopedPerson(familyId, branchId, principalId, proposalId);
                        return Task.FromResult(Results.NoContent());
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/permissions/relationships",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, async principalId =>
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
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{branch}/permissions/relationships/{{recipientId:guid}}/{{permission}}",
            async (Guid familyId, Guid branchId, Guid recipientId, string permission,
                HttpContext context, VerifiedFamilyMembership membership,
                SqliteFamilyStore families, IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        if (!PrivateApiEndpoints.TryParseEnumName<
                                SqliteFamilyStore.ScopedRelationshipPermission>(
                                permission, out var parsed))
                            return Task.FromResult(Results.StatusCode(StatusCodes.Status404NotFound));
                        families.RevokeScopedRelationshipPermission(familyId, branchId, principalId,
                            recipientId, parsed);
                        return Task.FromResult(Results.NoContent());
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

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
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<PrivateApiEndpoints.ReviewDecisionRequest>(context);
                        if (request?.Approve is not { } approve)
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        families.ReviewScopedRelationship(familyId, branchId, principalId,
                            proposalId, approve);
                        return Results.NoContent();
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/relationships/proposals/{{proposalId:guid}}/quarantine",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        families.QuarantineScopedRelationship(
                            familyId, branchId, principalId, proposalId);
                        return Task.FromResult(Results.NoContent());
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/relationships/proposals/{{proposalId:guid}}/undo",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        families.UndoScopedRelationship(familyId, branchId, principalId, proposalId);
                        return Task.FromResult(Results.NoContent());
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{branch}/relationships/{{relationshipId:guid}}/visibility",
            async (Guid familyId, Guid branchId, Guid relationshipId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<RelationshipVisibilityRequest>(context);
                        if (request is null)
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        families.GrantScopedRelationshipVisibility(familyId, branchId,
                            principalId, request.RecipientPrincipalId, relationshipId);
                        return Results.NoContent();
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{branch}/relationships/{{relationshipId:guid}}/visibility/{{recipientId:guid}}",
            async (Guid familyId, Guid branchId, Guid relationshipId, Guid recipientId,
                HttpContext context, VerifiedFamilyMembership membership,
                SqliteFamilyStore families, IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        families.RevokeScopedRelationshipVisibility(familyId, branchId,
                            principalId, recipientId, relationshipId);
                        return Task.FromResult(Results.NoContent());
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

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

    private static RelationshipProvenanceResponse ToProvenanceResponse(
        RelationshipProvenance provenance) =>
        new(provenance.Link.Id, provenance.FamilyId, provenance.BranchId,
            provenance.Link.FromPersonId, provenance.Link.ToPersonId,
            provenance.Link.Kind.ToString(), provenance.Link.Label,
            provenance.Category.ToString(), provenance.Citation,
            provenance.StartDate, provenance.EndDate);
}
