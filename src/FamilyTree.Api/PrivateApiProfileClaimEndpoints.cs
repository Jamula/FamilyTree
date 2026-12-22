using System.Diagnostics;
using FamilyTree.Persistence;
using FamilyTree.ServiceDefaults;
using Microsoft.AspNetCore.Antiforgery;

namespace FamilyTree.Api;

internal static class PrivateApiProfileClaimEndpoints
{
    internal sealed record ProposeProfileClaimRequest(Guid BranchId, Guid PersonId);

    internal sealed record ProfileClaimResponse(
        Guid Id, Guid FamilyId, Guid BranchId, Guid PersonId, Guid PrincipalId,
        string State, Guid? ReviewedBy);

    internal static void MapPrivateApiProfileClaimEndpoints(this WebApplication app,
        IReadOnlyList<InteractiveOidc.Provider> providers)
    {
        const string claimsPath = "/api/v1/families/{familyId:guid}/profile-claims";

        app.MapPost(claimsPath,
            async (Guid familyId, HttpContext context,
                ProfileClaimService claims, IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteWriteAsync(
                    context, providers, antiforgery, () =>
                    RecordClaimAsync(async () =>
                    {
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<ProposeProfileClaimRequest>(context);
                        if (request is null)
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        var claim = await claims.ProposeAsync(
                            context, familyId, request.BranchId, request.PersonId);
                        return Results.Ok(ToResponse(claim));
                    }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet(claimsPath,
            async (Guid familyId, HttpContext context,
                VerifiedFamilyMembership membership, ProfileClaimService claims) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, _ =>
                    RecordClaimAsync(async () =>
                    {
                        string? cursor = null;
                        if (context.Request.Query.TryGetValue("cursor", out var raw))
                        {
                            if (raw.Count != 1)
                                return Results.StatusCode(StatusCodes.Status404NotFound);
                            cursor = raw[0];
                        }
                        var page = await claims.ListPendingAsync(context, familyId, cursor);
                        return Results.Ok(new
                        {
                            claims = page.Claims.Select(ToResponse).ToArray(),
                            nextCursor = page.NextCursor
                        });
                    }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{claimsPath}/{{claimId:guid}}/review",
            async (Guid familyId, Guid claimId, HttpContext context,
                ProfileClaimService claims, IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteWriteAsync(
                    context, providers, antiforgery, () =>
                    RecordClaimAsync(async () =>
                    {
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<PrivateApiEndpoints.ReviewDecisionRequest>(context);
                        if (request?.Approve is not { } approve)
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        var reviewed = await claims.ReviewAsync(context, familyId, claimId, approve);
                        return Results.Ok(ToResponse(reviewed));
                    }))).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{claimsPath}/{{claimId:guid}}/withdraw",
            async (Guid familyId, Guid claimId, HttpContext context,
                ProfileClaimService claims, IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteWriteAsync(
                    context, providers, antiforgery, () =>
                    RecordClaimAsync(async () =>
                        Results.Ok(ToResponse(await claims.WithdrawAsync(context, familyId, claimId))))))
            .WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{claimsPath}/{{claimId:guid}}/audit",
            async (Guid familyId, Guid claimId, HttpContext context,
                VerifiedFamilyMembership membership, ProfileClaimService claims) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, _ =>
                    RecordClaimAsync(async () =>
                        Results.Ok(await claims.ReadAuditAsync(context, familyId, claimId)))))
            .WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);
    }

    private static async Task<IResult> RecordClaimAsync(Func<Task<IResult>> operation)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.Moderation);
        try
        {
            var result = await operation();
            PrivateApiEndpoints.RecordBoundedWorkflow(FamilyWorkload.Moderation,
                PrivateApiEndpoints.OutcomeForStatus(PrivateApiEndpoints.StatusCodeOf(result)),
                timer.Elapsed, activity);
            return result;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or
                                           InvalidOperationException or ArgumentException or
                                           InvalidDataException)
        {
            PrivateApiEndpoints.RecordBoundedWorkflow(FamilyWorkload.Moderation,
                FamilyOutcome.Denied, timer.Elapsed, activity);
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or AccessViolationException))
        {
            PrivateApiEndpoints.RecordBoundedWorkflow(FamilyWorkload.Moderation,
                FamilyOutcome.Failed, timer.Elapsed, activity);
            throw;
        }
    }

    private static ProfileClaimResponse ToResponse(SqliteFamilyStore.StoredProfileClaim claim) =>
        new(claim.Id, claim.FamilyId, claim.BranchId, claim.PersonId, claim.PrincipalId,
            claim.State.ToString(), claim.ReviewedBy);
}
