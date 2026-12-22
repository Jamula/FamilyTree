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
                        var timer = Stopwatch.StartNew();
                        if (request is null || request.RecipientPrincipalId == Guid.Empty)
                        {
                            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        }
                        try
                        {
                            families.GrantLegacyGedcomRelationshipVisibility(familyId, branchId,
                                principalId, request.RecipientPrincipalId, relationshipId);
                            FamilyTelemetry.RecordAuthorizationDecision(true, timer.Elapsed);
                            return Results.NoContent();
                        }
                        catch (Exception exception) when (exception is not (OutOfMemoryException or AccessViolationException))
                        {
                            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
                            throw;
                        }
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{gedcomPath}/relationships/{{relationshipId:guid}}/visibility/{{recipientId:guid}}",
            async (Guid familyId, Guid branchId, Guid relationshipId, Guid recipientId,
                HttpContext context, VerifiedFamilyMembership membership, SqliteFamilyStore families,
                IAntiforgery antiforgery) =>
                await PrivateApiEndpoints.ExecuteRegisteredWriteAsync(
                    context, providers, membership, antiforgery, principalId =>
                    {
                        var timer = Stopwatch.StartNew();
                        try
                        {
                            families.RevokeLegacyGedcomRelationshipVisibility(familyId, branchId,
                                principalId, recipientId, relationshipId);
                            FamilyTelemetry.RecordAuthorizationDecision(true, timer.Elapsed);
                            return Task.FromResult(Results.NoContent());
                        }
                        catch (Exception exception) when (exception is not (OutOfMemoryException or AccessViolationException))
                        {
                            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
                            throw;
                        }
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
                        GedcomImportPreviewResult preview;
                        try
                        {
                            preview = GedcomInteroperability.PreviewText(
                                request.GedcomText, candidates, context.RequestAborted);
                        }
                        catch (Exception exception) when (exception is not (OutOfMemoryException or AccessViolationException))
                        {
                            RecordClassifiedGedcomException(
                                activity, FamilyWorkload.GedcomImport, exception, timer.Elapsed);
                            throw;
                        }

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
                                warnings = SanitizePreviewWarnings(preview.Warnings),
                                errors = SanitizePreviewErrors(preview.Errors)
                            });
                        }

                        RecordGedcomTelemetry(activity, FamilyWorkload.GedcomImport,
                            FamilyOutcome.Allowed, GedcomFailureCategory.None, timer.Elapsed);
                        var doc = preview.Document!;
                        return Results.Ok(MapImportPreview(
                            doc, preview.Matches, preview.Warnings, preview.Errors));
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
                        catch (Exception ex)
                        {
                            RecordClassifiedGedcomException(
                                activity, FamilyWorkload.GedcomImport, ex, timer.Elapsed);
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
                        var timer = Stopwatch.StartNew();
                        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomImport);
                        using var scope = actorContext.Enter(viewer);
                        try
                        {
                            var material = await gedcom.ReadForReviewAsync(
                                proposalId, context.RequestAborted);
                            if (!MatchesScope(material.CanonicalPayload, familyId, branchId))
                            {
                                RecordGedcomTelemetry(activity, FamilyWorkload.GedcomImport,
                                    FamilyOutcome.Denied, GedcomFailureCategory.Unauthorized, timer.Elapsed);
                                return Results.StatusCode(StatusCodes.Status404NotFound);
                            }

                            RecordGedcomTelemetry(activity, FamilyWorkload.GedcomImport,
                                FamilyOutcome.Allowed, GedcomFailureCategory.None, timer.Elapsed);
                            return Results.Ok(new
                            {
                                proposalId = material.ProposalId,
                                payloadBinding = material.PayloadBinding,
                                canonicalPayload = material.CanonicalPayload
                            });
                        }
                        catch (Exception ex)
                        {
                            RecordClassifiedGedcomException(
                                activity, FamilyWorkload.GedcomImport, ex, timer.Elapsed);
                            throw;
                        }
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
                        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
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
                        try
                        {
                            var exportRequest = families.LoadAuthorizedGedcomExportRequest(
                                viewer, familyId, branchId, context.RequestAborted);
                            if (exportRequest is null)
                            {
                                RecordGedcomTelemetry(activity, FamilyWorkload.GedcomExport,
                                    FamilyOutcome.Denied, GedcomFailureCategory.Unauthorized, timer.Elapsed);
                                return Results.StatusCode(StatusCodes.Status404NotFound);
                            }

                            var exported = await GedcomAuthorizedExporter.ExportAuthorizedAsync(
                                exportRequest, context.RequestAborted);
                            var checkedExport = EnsureExportRoundTrips(
                                exported, CollectForbiddenEchoes(exportRequest), context.RequestAborted);
                            RecordGedcomTelemetry(activity, FamilyWorkload.GedcomExport,
                                FamilyOutcome.Allowed, GedcomFailureCategory.None, timer.Elapsed);
                            return Results.Ok(new
                            {
                                gedcomVersion = "7.0",
                                sidecarSchemaVersion = GedcomAuthorizedExporter.SidecarSchemaVersion,
                                gedcomText = checkedExport.GedcomText,
                                sidecar = checkedExport.Sidecar,
                                sidecarJson = checkedExport.SidecarJson,
                                warnings = checkedExport.Warnings
                            });
                        }
                        catch (Exception ex)
                        {
                            RecordClassifiedGedcomException(
                                activity, FamilyWorkload.GedcomExport, ex, timer.Elapsed);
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
        activity?.SetTag("familytree.failure_category", FailureCategoryLabel(category));
        FamilyTelemetry.CompleteWorkflowSpan(activity, outcome);
        FamilyTelemetry.RecordGedcomValidation(workload, outcome, category, elapsed);
    }

    private static void RecordClassifiedGedcomException(
        Activity? activity, FamilyWorkload workload, Exception ex, TimeSpan elapsed)
    {
        var (outcome, category) = ClassifyGedcomException(ex);
        RecordGedcomTelemetry(activity, workload, outcome, category, elapsed);
    }

    internal static (FamilyOutcome Outcome, GedcomFailureCategory Category) ClassifyGedcomException(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (ex is OperationCanceledException)
            return (FamilyOutcome.Failed, GedcomFailureCategory.Cancelled);
        if (ex is UnauthorizedAccessException)
            return (FamilyOutcome.Denied, GedcomFailureCategory.Unauthorized);
        if (ex is InvalidOperationException or InvalidDataException or ArgumentException or FormatException)
        {
            return IsBoundsMessage(ex.Message)
                ? (FamilyOutcome.Failed, GedcomFailureCategory.BoundsExceeded)
                : (FamilyOutcome.Failed, GedcomFailureCategory.InvalidFormat);
        }
        return (FamilyOutcome.Failed, GedcomFailureCategory.Unexpected);
    }

    internal static GedcomAuthorizedExportResult EnsureExportRoundTrips(
        GedcomAuthorizedExportResult exported,
        IReadOnlyList<string>? forbiddenEchoes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exported);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(exported.GedcomText) || exported.SidecarJson is null)
            throw new InvalidDataException("Authorized export did not round-trip.");

        if (forbiddenEchoes is not null)
        {
            foreach (var echo in forbiddenEchoes)
            {
                if (string.IsNullOrEmpty(echo))
                    continue;
                if (ContainsEcho(exported.GedcomText, echo) ||
                    ContainsEcho(exported.SidecarJson, echo) ||
                    (exported.Warnings?.Any(warning => ContainsEcho(warning, echo)) ?? false))
                    throw new InvalidDataException("Authorized export did not round-trip.");
            }
        }

        var preview = GedcomInteroperability.PreviewText(
            exported.GedcomText, cancellationToken: cancellationToken);
        if (!preview.Valid || preview.Document is null)
            throw new InvalidDataException("Authorized export did not round-trip.");
        return exported;
    }

    private static IReadOnlyList<string> CollectForbiddenEchoes(GedcomAuthorizedExportRequest request)
    {
        var echoes = new List<string>();
        foreach (var person in request.People)
        {
            if (person is null)
                continue;
            AddSensitiveEcho(echoes, person.PrivateNote);
            AddSensitiveEcho(echoes, person.ContactInfo);
            if (person.MediaPaths is null)
                continue;
            foreach (var path in person.MediaPaths)
                AddSensitiveEcho(echoes, path);
        }
        foreach (var relationship in request.Relationships)
        {
            if (relationship?.Link is null)
                continue;
            AddSensitiveEcho(echoes, relationship.Link.Label);
            AddSensitiveEcho(echoes, relationship.Provenance?.Citation);
        }
        return echoes;
    }

    internal static bool ExportEchoes(GedcomAuthorizedExportRequest request, string echo) =>
        CollectForbiddenEchoes(request).Contains(echo);

    private static bool ContainsEcho(string? haystack, string echo)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(echo))
            return false;
        if (haystack.Contains(echo, StringComparison.Ordinal))
            return true;
        var encoded = JsonSerializer.Serialize(echo);
        return encoded.Length > 2 &&
            haystack.Contains(encoded[1..^1], StringComparison.Ordinal);
    }

    private static void AddSensitiveEcho(List<string> echoes, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        var trimmed = value.Trim();
        if (IsExportLocator(trimmed) || ContainsContactInfo(trimmed))
            echoes.Add(trimmed);
    }

    private static bool IsBoundsMessage(string? message) =>
        message is not null && (
            message.Contains("limit", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("bounds", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("absent", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("too large", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("line count", StringComparison.OrdinalIgnoreCase));

    private static string FailureCategoryLabel(GedcomFailureCategory category) => category switch
    {
        GedcomFailureCategory.None => "none",
        GedcomFailureCategory.BoundsExceeded => "bounds_exceeded",
        GedcomFailureCategory.InvalidFormat => "invalid_format",
        GedcomFailureCategory.Unauthorized => "unauthorized",
        GedcomFailureCategory.Cancelled => "cancelled",
        _ => "unexpected"
    };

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

    // Upload preview only. Does not read or write persistence, and does not copy
    // existing-tree candidate fields, media, notes, contact details, or raw lines.
    internal static object MapImportPreview(
        GedcomDocument document,
        IReadOnlyList<GedcomReconciliationMatch> matches,
        IReadOnlyList<string> warnings,
        IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(warnings);
        ArgumentNullException.ThrowIfNull(errors);
        return new
        {
            valid = true,
            sourceVersion = document.SourceVersion.ToString(),
            peopleCount = document.People.Count,
            familiesCount = document.Families.Count,
            sourcesCount = document.Sources.Count,
            people = document.People.Select(MapPerson).ToArray(),
            families = document.Families.Select(MapFamily).ToArray(),
            sources = document.Sources.Select(MapSource).ToArray(),
            matches,
            warnings = SanitizePreviewWarnings(warnings),
            errors = SanitizePreviewErrors(errors)
        };
    }

    private static object MapPerson(GedcomPersonRecord person)
    {
        var summary = new GedcomPreviewPersonSummary(
            SafePointer(person.Pointer),
            SafeDisplayName(person.DisplayName),
            SafeSex(person.Sex),
            person.Events.Count);
        return new
        {
            pointer = summary.Pointer,
            displayName = summary.DisplayName,
            sex = summary.Sex,
            eventCount = summary.EventCount,
            events = MapEvents(person.Events),
            citations = MapCitations(person.Citations.Concat(
                person.Events.SelectMany(evt => evt.Citations))),
            childOf = MapChildLinks(person.ChildOfFamilies),
            spouseOf = MapSpouseLinks(person.SpouseOfFamilies)
        };
    }

    private static Dictionary<string, object?>[] MapEvents(IReadOnlyList<GedcomEvent> events)
    {
        var mapped = new List<Dictionary<string, object?>>(events.Count);
        foreach (var evt in events)
        {
            if (!IsEventKind(evt.Kind))
                continue;
            var item = new Dictionary<string, object?>
            {
                ["kind"] = evt.Kind,
                ["occurrenceConfirmed"] = evt.OccurrenceConfirmed
            };
            AddGenealogicalText(item, "dateText", evt.DateText);
            AddGenealogicalText(item, "place", evt.Place);
            AddGenealogicalText(item, "eventType", evt.EventType);
            var citations = MapCitations(evt.Citations);
            if (citations.Length > 0)
                item["citations"] = citations;
            mapped.Add(item);
        }
        return mapped.ToArray();
    }

    private static object MapFamily(GedcomFamilyRecord family) => new
    {
        pointer = SafePointer(family.Pointer),
        parents = family.Parents
            .Where(parent => IsParentRole(parent.Role) && IsPreviewPointer(parent.PersonPointer))
            .Select(parent => new Dictionary<string, object?>
            {
                ["role"] = parent.Role,
                ["personPointer"] = parent.PersonPointer
            })
            .ToArray(),
        children = family.Children
            .Where(child => IsPreviewPointer(child.PersonPointer))
            .Select(child => new Dictionary<string, object?>
            {
                ["personPointer"] = child.PersonPointer,
                ["pedigree"] = child.Pedigree.ToString(),
                ["adoptedBy"] = child.AdoptedBy.ToString()
            })
            .ToArray(),
        events = MapEvents(family.Events),
        citations = MapCitations(family.Citations)
    };

    private static Dictionary<string, object?> MapSource(GedcomSourceRecord source)
    {
        var item = new Dictionary<string, object?> { ["pointer"] = SafePointer(source.Pointer) };
        AddGenealogicalText(item, "title", source.Title);
        return item;
    }

    private static Dictionary<string, object?>[] MapCitations(IEnumerable<GedcomSourceCitation> citations)
    {
        var mapped = new List<Dictionary<string, object?>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var citation in citations)
        {
            if (!IsPreviewPointer(citation.SourcePointer))
                continue;
            var page = SafeGenealogicalText(citation.Page);
            if (!seen.Add(page is null ? citation.SourcePointer : citation.SourcePointer + "\n" + page))
                continue;
            var item = new Dictionary<string, object?> { ["sourcePointer"] = citation.SourcePointer };
            if (page is not null)
                item["page"] = page;
            mapped.Add(item);
        }
        return mapped.ToArray();
    }

    private static Dictionary<string, object?>[] MapChildLinks(IReadOnlyList<GedcomFamilyChildLink> links)
    {
        var mapped = new List<Dictionary<string, object?>>(links.Count);
        foreach (var link in links)
        {
            if (!IsPreviewPointer(link.FamilyPointer))
                continue;
            mapped.Add(new Dictionary<string, object?>
            {
                ["familyPointer"] = link.FamilyPointer,
                ["pedigree"] = link.Pedigree.ToString(),
                ["adoptedBy"] = link.AdoptedBy.ToString()
            });
        }
        return mapped.ToArray();
    }

    private static string[] MapSpouseLinks(IReadOnlyList<string> pointers) =>
        pointers.Where(IsPreviewPointer).ToArray();

    private static void AddGenealogicalText(Dictionary<string, object?> target, string name, string? value)
    {
        var safe = name == "dateText" ? SafeDateText(value) : SafeGenealogicalText(value);
        if (safe is not null)
            target[name] = safe;
    }

    private static string? SafeDateText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        if (trimmed.Length > 120 || trimmed.Any(char.IsControl) || ContainsSensitiveLocator(trimmed))
            return null;
        return trimmed;
    }

    private static string SafeDisplayName(string? name) =>
        SafeGenealogicalText(name) ?? "Redacted";

    private static string? SafeSex(string? sex) =>
        sex is "M" or "F" or "X" or "U" ? sex : null;

    private static string SafePointer(string? pointer) =>
        IsPreviewPointer(pointer) ? pointer! : "Omitted";

    private static bool IsPreviewPointer(string? value)
    {
        if (value is null || value.Length is < 3 or > 42 || value[0] != '@' || value[^1] != '@')
            return false;
        for (var i = 1; i < value.Length - 1; i++)
        {
            var ch = value[i];
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-'))
                return false;
        }
        return true;
    }

    private static bool IsEventKind(string? kind)
    {
        if (kind is null || kind.Length is < 1 or > 32 || kind[0] is < 'A' or > 'Z')
            return false;
        for (var i = 1; i < kind.Length; i++)
        {
            var ch = kind[i];
            if (ch is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
                return false;
        }
        return true;
    }

    private static bool IsParentRole(string? role) => role is "HUSB" or "WIFE";

    private static string? SafeGenealogicalText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        if (trimmed.Length > 500 || trimmed.Any(char.IsControl) ||
            ContainsSensitiveLocator(trimmed) || ContainsContactInfo(trimmed))
            return null;
        return trimmed;
    }

    private static readonly HashSet<string> AllowedPreviewWarnings = new(StringComparer.Ordinal)
    {
        GedcomInteroperability.LegacyWarning,
        GedcomInteroperability.MediaOmittedWarning,
        GedcomInteroperability.UnsafeMediaPathWarning,
        GedcomInteroperability.ReviewWarning,
        GedcomInteroperability.InlineSourceWarning
    };

    private const string RedactedPreviewMessage = "Sensitive locator omitted from preview.";

    private static IReadOnlyList<string> SanitizePreviewWarnings(IReadOnlyList<string>? warnings)
    {
        if (warnings is null || warnings.Count == 0)
            return [];
        var sanitized = new string[warnings.Count];
        for (var i = 0; i < warnings.Count; i++)
        {
            var warning = warnings[i];
            sanitized[i] = warning is not null && AllowedPreviewWarnings.Contains(warning)
                ? warning
                : RedactedPreviewMessage;
        }
        return sanitized;
    }

    private static IReadOnlyList<string> SanitizePreviewErrors(IReadOnlyList<string>? errors)
    {
        if (errors is null || errors.Count == 0)
            return [];
        var sanitized = new string[errors.Count];
        for (var i = 0; i < errors.Count; i++)
        {
            var error = errors[i] ?? "";
            sanitized[i] = ContainsSensitiveEcho(error) ? RedactedPreviewMessage : error;
        }
        return sanitized;
    }

    private static bool ContainsSensitiveEcho(string value) =>
        ContainsSensitiveLocator(value) || ContainsContactInfo(value) || ContainsRawGedcomLine(value);

    private static bool IsExportLocator(string value) =>
        value.Contains("://", StringComparison.OrdinalIgnoreCase) ||
        value.Contains('\\') ||
        value.Contains("..", StringComparison.Ordinal) ||
        value.Contains("www.", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith('/') ||
        value.Contains(":/", StringComparison.Ordinal);

    private static bool ContainsSensitiveLocator(string value) =>
        value.Contains("://", StringComparison.OrdinalIgnoreCase) ||
        value.Contains('\\') ||
        value.Contains("..", StringComparison.Ordinal) ||
        value.Contains("www.", StringComparison.OrdinalIgnoreCase) ||
        value.Contains('/');

    private static bool ContainsContactInfo(string value)
    {
        if (value.Contains('@'))
            return true;
        var digits = 0;
        foreach (var ch in value)
        {
            if (char.IsDigit(ch) && ++digits >= 7)
                return true;
        }
        return false;
    }

    private static bool ContainsRawGedcomLine(string value)
    {
        if (value.Contains('\n') || value.Contains('\r'))
            return true;
        var start = 0;
        while (start < value.Length && char.IsWhiteSpace(value[start]))
            start++;
        return start + 2 < value.Length &&
            char.IsDigit(value[start]) &&
            value[start + 1] == ' ' &&
            value[start + 2] is >= 'A' and <= 'Z';
    }
}
