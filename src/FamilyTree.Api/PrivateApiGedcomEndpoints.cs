using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using FamilyTree.ServiceDefaults;
using Microsoft.AspNetCore.Antiforgery;

namespace FamilyTree.Api;

internal static class PrivateApiGedcomEndpoints
{
    private const int MaxGedcomJsonBodyBytes = 384 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions GedcomJsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 16
    };

    internal sealed record GedcomAuthorityRequest(
        Guid RecipientPrincipalId, bool CanSubmit, bool CanReview);

    internal sealed record GedcomRelationshipVisibilityRequest(Guid RecipientPrincipalId);

    internal sealed record GedcomPreviewRequest(string? GedcomText);

    internal sealed record GedcomResolutionInput(
        string? IncomingPointer, string? TargetCandidateId, string? Action);

    internal sealed record GedcomStageRequest(
        string? GedcomText, IReadOnlyList<GedcomResolutionInput>? Resolutions);

    internal sealed record GedcomReviewRequest(bool? Approve, string? PayloadBinding);

    internal sealed record GedcomPreviewPersonSummary(
        string Pointer, string DisplayName, string? Sex, int EventCount);

    internal static void MapPrivateApiGedcomEndpoints(this WebApplication app,
        IReadOnlyList<InteractiveOidc.Provider> providers)
    {
        var gedcomPath = $"{PrivateApiEndpoints.FamilyBranchPath}/gedcom";

        app.MapPost($"{gedcomPath}/authority",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership,
                VerifiedGedcomActorContext actorContext,
                SqliteReviewedGedcomImportProvider gedcom,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var timer = Stopwatch.StartNew();
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<GedcomAuthorityRequest>(context);
                        if (request is null || request.RecipientPrincipalId == Guid.Empty)
                        {
                            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        }
                        using var scope = actorContext.Enter(principalId);
                        try
                        {
                            gedcom.GrantBranchAuthority(familyId, branchId,
                                request.RecipientPrincipalId, request.CanSubmit, request.CanReview);
                            FamilyTelemetry.RecordAuthorizationDecision(true, timer.Elapsed);
                            return Results.NoContent();
                        }
                        catch
                        {
                            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
                            throw;
                        }
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{gedcomPath}/authority/{{recipientId:guid}}",
            async (Guid familyId, Guid branchId, Guid recipientId, HttpContext context,
                VerifiedFamilyMembership membership,
                VerifiedGedcomActorContext actorContext,
                SqliteReviewedGedcomImportProvider gedcom,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        var timer = Stopwatch.StartNew();
                        using var scope = actorContext.Enter(principalId);
                        try
                        {
                            gedcom.RevokeBranchAuthority(familyId, branchId, recipientId);
                            FamilyTelemetry.RecordAuthorizationDecision(true, timer.Elapsed);
                            return Task.FromResult(Results.NoContent());
                        }
                        catch
                        {
                            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
                            throw;
                        }
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{gedcomPath}/relationships/{{relationshipId:guid}}/visibility",
            async (Guid familyId, Guid branchId, Guid relationshipId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<GedcomRelationshipVisibilityRequest>(context);
                        if (request is null || request.RecipientPrincipalId == Guid.Empty)
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        families.GrantLegacyGedcomRelationshipVisibility(familyId, branchId,
                            principalId, request.RecipientPrincipalId, relationshipId);
                        return Results.NoContent();
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{gedcomPath}/relationships/{{relationshipId:guid}}/visibility/{{recipientId:guid}}",
            async (Guid familyId, Guid branchId, Guid relationshipId, Guid recipientId,
                HttpContext context, VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        families.RevokeLegacyGedcomRelationshipVisibility(familyId, branchId,
                            principalId, recipientId, relationshipId);
                        return Task.FromResult(Results.NoContent());
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{gedcomPath}/import/preview",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var candidates = families.LoadAuthorizedGedcomPreviewCandidates(
                            principalId, familyId, branchId, context.RequestAborted);
                        if (candidates is null)
                            return Results.StatusCode(StatusCodes.Status404NotFound);

                        var request = await TryReadGedcomJsonAsync<GedcomPreviewRequest>(context);
                        if (request is null || request.GedcomText is null)
                            return Results.StatusCode(StatusCodes.Status404NotFound);

                        var timer = Stopwatch.StartNew();
                        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomImport);
                        var preview = GedcomInteroperability.PreviewText(
                            request.GedcomText, candidates, context.RequestAborted);

                        if (!preview.Valid || preview.Document is null)
                        {
                            var category = ClassifyGedcomErrors(preview.Errors);
                            RecordGedcomTelemetry(activity, FamilyWorkload.GedcomImport,
                                FamilyOutcome.Failed, category, timer.Elapsed);
                            return Results.UnprocessableEntity(new
                            {
                                valid = false,
                                sourceVersion = (string?)null,
                                matches = Array.Empty<GedcomReconciliationMatch>(),
                                warnings = preview.Warnings,
                                errors = preview.Errors
                            });
                        }

                        RecordGedcomTelemetry(activity, FamilyWorkload.GedcomImport,
                            FamilyOutcome.Allowed, GedcomFailureCategory.None, timer.Elapsed);
                        var doc = preview.Document;
                        return Results.Ok(new
                        {
                            valid = true,
                            sourceVersion = doc.SourceVersion.ToString(),
                            peopleCount = doc.People.Count,
                            familiesCount = doc.Families.Count,
                            sourcesCount = doc.Sources.Count,
                            people = doc.People.Select(p => new GedcomPreviewPersonSummary(
                                p.Pointer, p.DisplayName, p.Sex, p.Events.Count)).ToArray(),
                            matches = preview.Matches,
                            warnings = preview.Warnings,
                            errors = preview.Errors
                        });
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{gedcomPath}/import/proposals",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                VerifiedGedcomActorContext actorContext,
                SqliteReviewedGedcomImportProvider gedcom,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var request = await TryReadGedcomJsonAsync<GedcomStageRequest>(context);
                        if (request is null || string.IsNullOrEmpty(request.GedcomText) ||
                            !TryParseResolutions(request.Resolutions, out var resolutions))
                            return Results.StatusCode(StatusCodes.Status404NotFound);

                        var timer = Stopwatch.StartNew();
                        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomImport);
                        var bytes = StrictUtf8.GetBytes(request.GedcomText);
                        using var scope = actorContext.Enter(principalId);
                        try
                        {
                            var proposalId = families.IsScopedFamilyMode(familyId)
                                ? families.StageScopedGedcomImport(
                                    familyId, branchId, principalId, bytes, resolutions, context.RequestAborted)
                                : await gedcom.StageWithResolutionsAsync(
                                    familyId, branchId, bytes, resolutions, context.RequestAborted);
                            RecordGedcomTelemetry(activity, FamilyWorkload.GedcomImport,
                                FamilyOutcome.Allowed, GedcomFailureCategory.None, timer.Elapsed);
                            return Results.Ok(new { proposalId });
                        }
                        catch (UnauthorizedAccessException)
                        {
                            RecordGedcomTelemetry(activity, FamilyWorkload.GedcomImport,
                                FamilyOutcome.Denied, GedcomFailureCategory.Unauthorized, timer.Elapsed);
                            throw;
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidDataException)
                        {
                            RecordGedcomTelemetry(activity, FamilyWorkload.GedcomImport,
                                FamilyOutcome.Failed, ClassifyGedcomErrors([ex.Message]), timer.Elapsed);
                            throw;
                        }
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{gedcomPath}/import/proposals/{{proposalId:guid}}",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership,
                VerifiedGedcomActorContext actorContext,
                SqliteReviewedGedcomImportProvider gedcom) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, async viewer =>
                    {
                        using var scope = actorContext.Enter(viewer);
                        var material = await gedcom.ReadForReviewAsync(
                            proposalId, context.RequestAborted);
                        if (!MatchesScope(material.CanonicalPayload, familyId, branchId))
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        return Results.Ok(new
                        {
                            proposalId = material.ProposalId,
                            payloadBinding = material.PayloadBinding,
                            canonicalPayload = material.CanonicalPayload
                        });
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{gedcomPath}/import/proposals/{{proposalId:guid}}/review",
            async (Guid familyId, Guid branchId, Guid proposalId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families,
                VerifiedGedcomActorContext actorContext,
                SqliteReviewedGedcomImportProvider gedcom,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, async principalId =>
                    {
                        var request = await PrivateApiEndpoints
                            .TryReadJsonAsync<GedcomReviewRequest>(context);
                        if (request?.Approve is not { } approve ||
                            string.IsNullOrWhiteSpace(request.PayloadBinding))
                            return Results.StatusCode(StatusCodes.Status404NotFound);

                        var timer = Stopwatch.StartNew();
                        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.Moderation);
                        using var scope = actorContext.Enter(principalId);
                        try
                        {
                            var material = await gedcom.ReadForReviewAsync(
                                proposalId, context.RequestAborted);
                            if (!MatchesScope(material.CanonicalPayload, familyId, branchId))
                            {
                                RecordModerationTelemetry(activity, ModerationOutcome.Denied, timer.Elapsed, 0);
                                return Results.StatusCode(StatusCodes.Status404NotFound);
                            }

                            if (approve)
                            {
                                if (families.IsScopedFamilyMode(familyId))
                                    families.ApproveScopedGedcomImport(familyId, branchId, principalId,
                                        proposalId, request.PayloadBinding, context.RequestAborted);
                                else
                                    await gedcom.ApproveAsync(proposalId, request.PayloadBinding,
                                        context.RequestAborted);
                            }
                            else
                            {
                                await gedcom.RejectAsync(proposalId, request.PayloadBinding,
                                    context.RequestAborted);
                            }

                            var outcome = approve ? ModerationOutcome.Approved : ModerationOutcome.Rejected;
                            RecordModerationTelemetry(activity, outcome, timer.Elapsed, 1);
                            return Results.NoContent();
                        }
                        catch (UnauthorizedAccessException)
                        {
                            RecordModerationTelemetry(activity, ModerationOutcome.Denied, timer.Elapsed, 0);
                            throw;
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidDataException)
                        {
                            RecordModerationTelemetry(activity, ModerationOutcome.Failed, timer.Elapsed, 0);
                            throw;
                        }
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{gedcomPath}/export",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
                await PrivateApiEndpoints.ExecuteReadAsync(
                    context, providers, membership, async viewer =>
                    {
                        var timer = Stopwatch.StartNew();
                        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomExport);
                        var exportRequest = families.LoadAuthorizedGedcomExportRequest(
                            viewer, familyId, branchId, context.RequestAborted);
                        if (exportRequest is null)
                        {
                            RecordGedcomTelemetry(activity, FamilyWorkload.GedcomExport,
                                FamilyOutcome.Denied, GedcomFailureCategory.Unauthorized, timer.Elapsed);
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        }

                        try
                        {
                            var exported = await GedcomAuthorizedExporter.ExportAuthorizedAsync(
                                exportRequest, context.RequestAborted);
                            RecordGedcomTelemetry(activity, FamilyWorkload.GedcomExport,
                                FamilyOutcome.Allowed, GedcomFailureCategory.None, timer.Elapsed);
                            return Results.Ok(new
                            {
                                gedcomVersion = "7.0",
                                sidecarSchemaVersion = GedcomAuthorizedExporter.SidecarSchemaVersion,
                                gedcomText = exported.GedcomText,
                                sidecar = exported.Sidecar,
                                sidecarJson = exported.SidecarJson,
                                warnings = exported.Warnings
                            });
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
                        {
                            RecordGedcomTelemetry(activity, FamilyWorkload.GedcomExport,
                                FamilyOutcome.Failed, ClassifyGedcomErrors([ex.Message]), timer.Elapsed);
                            throw;
                        }
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);
    }

    internal static async Task<T?> TryReadGedcomJsonAsync<T>(HttpContext context) where T : class
    {
        if (context.Request.ContentLength is > MaxGedcomJsonBodyBytes)
            return null;
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
        {
            if (buffer.Length + read > MaxGedcomJsonBodyBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(
                buffer.GetBuffer().AsSpan(0, (int)buffer.Length), GedcomJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool TryParseResolutions(
        IReadOnlyList<GedcomResolutionInput>? raw,
        out IReadOnlyList<GedcomConflictResolution> resolutions)
    {
        if (raw is null || raw.Count == 0)
        {
            resolutions = [];
            return true;
        }
        var parsed = new List<GedcomConflictResolution>(raw.Count);
        foreach (var item in raw)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.IncomingPointer) ||
                !PrivateApiEndpoints.TryParseEnumName<GedcomConflictResolutionAction>(
                    item.Action, out var action))
            {
                resolutions = [];
                return false;
            }
            parsed.Add(new GedcomConflictResolution(
                item.IncomingPointer.Trim(), item.TargetCandidateId?.Trim(), action));
        }
        resolutions = parsed;
        return true;
    }

    private static bool MatchesScope(string canonicalPayload, Guid familyId, Guid branchId)
    {
        var plan = JsonSerializer.Deserialize<GedcomImportCommitPlan>(
            canonicalPayload, GedcomJsonOptions);
        return plan is not null && plan.FamilyId == familyId && plan.BranchId == branchId;
    }

    private static GedcomFailureCategory ClassifyGedcomErrors(IReadOnlyList<string> errors) =>
        errors.Any(message =>
            message.Contains("limit", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("bounds", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("absent", StringComparison.OrdinalIgnoreCase))
            ? GedcomFailureCategory.BoundsExceeded
            : GedcomFailureCategory.InvalidFormat;

    private static void RecordGedcomTelemetry(
        Activity? activity, FamilyWorkload workload, FamilyOutcome outcome,
        GedcomFailureCategory category, TimeSpan elapsed)
    {
        FamilyTelemetry.CompleteWorkflowSpan(activity, outcome);
        FamilyTelemetry.RecordGedcomValidation(workload, outcome, category, elapsed);
    }

    private static void RecordModerationTelemetry(
        Activity? activity, ModerationOutcome outcome, TimeSpan elapsed, long auditEvents)
    {
        var workflowOutcome = outcome switch
        {
            ModerationOutcome.Approved or ModerationOutcome.Rejected => FamilyOutcome.Allowed,
            ModerationOutcome.Denied => FamilyOutcome.Denied,
            _ => FamilyOutcome.Failed
        };
        FamilyTelemetry.CompleteWorkflowSpan(activity, workflowOutcome);
        FamilyTelemetry.RecordModeration(outcome, elapsed, auditEvents);
    }
}
