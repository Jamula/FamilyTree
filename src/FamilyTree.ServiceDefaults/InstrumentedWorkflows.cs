using System.Diagnostics;
using FamilyTree.Domain;

namespace FamilyTree.ServiceDefaults;

/// <summary>
/// Privacy-safe decorator for server-side authorization checks. Emits only
/// aggregate allowed/denied/failed workflow telemetry with zero branch, person,
/// family, tenant, or principal labels.
/// </summary>
public sealed class InstrumentedFamilyAuthorization : IFamilyAuthorization
{
    private readonly IFamilyAuthorization _inner;

    public InstrumentedFamilyAuthorization(IFamilyAuthorization inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    public Task<bool> CanSeePersonAsync(Guid viewerId, Guid personId,
        CancellationToken cancellationToken = default) =>
        EvaluateAsync(() => _inner.CanSeePersonAsync(viewerId, personId, cancellationToken));

    public Task<bool> CanSeeRelationshipAsync(Guid viewerId, Relationship relationship,
        CancellationToken cancellationToken = default) =>
        EvaluateAsync(() => _inner.CanSeeRelationshipAsync(viewerId, relationship, cancellationToken));

    private static async Task<bool> EvaluateAsync(Func<Task<bool>> decision)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.Authorization);
        try
        {
            var allowed = await decision();
            var outcome = allowed ? FamilyOutcome.Allowed : FamilyOutcome.Denied;
            FamilyTelemetry.CompleteWorkflowSpan(activity, outcome);
            FamilyTelemetry.RecordAuthorizationDecision(allowed, timer.Elapsed);
            return allowed;
        }
        catch
        {
            FamilyTelemetry.CompleteWorkflowSpan(activity, FamilyOutcome.Failed);
            FamilyTelemetry.RecordWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Failed, timer.Elapsed);
            throw;
        }
    }
}

/// <summary>
/// Privacy-safe instrumentation helpers for GEDCOM 7 preview and authorized
/// export workflows. Records only bounded workload, outcome, duration, and
/// failure category; never document contents, pointers, filenames, or names.
/// </summary>
public static class InstrumentedGedcomWorkflow
{
    public static GedcomPreviewReport PreviewSubset(string? text)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomImport);
        var result = GedcomSevenSubset.Preview(text);
        var outcome = result.Valid ? FamilyOutcome.Allowed : FamilyOutcome.Failed;
        var category = result.Valid ? GedcomFailureCategory.None : ClassifyValidationErrors(result.Errors);
        Record(activity, FamilyWorkload.GedcomImport, outcome, category, timer.Elapsed);
        return result;
    }

    public static SyntheticGedcomPreviewResult PreviewSyntheticSlice(
        byte[]? bytes,
        IReadOnlyList<SyntheticGedcomCandidate>? candidates = null,
        CancellationToken cancellationToken = default)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomImport);
        try
        {
            var result = GedcomSyntheticSlice.Preview(bytes, candidates, cancellationToken);
            var valid = result.Proposal is not null;
            var outcome = valid ? FamilyOutcome.Allowed : FamilyOutcome.Failed;
            var category = valid
                ? GedcomFailureCategory.None
                : (candidates?.Count > MaxSyntheticRecords
                    ? GedcomFailureCategory.BoundsExceeded
                    : ClassifyValidationErrors(result.Errors));
            Record(activity, FamilyWorkload.GedcomImport, outcome, category, timer.Elapsed);
            return result;
        }
        catch (Exception ex)
        {
            var (outcome, category) = ClassifyException(ex);
            Record(activity, FamilyWorkload.GedcomImport, outcome, category, timer.Elapsed);
            throw;
        }
    }

    public static async Task<string> ExportAuthorizedPreviewAsync(
        Guid viewer,
        IEnumerable<Person> people,
        IEnumerable<Relationship> relations,
        IFamilyAuthorization authorization,
        CancellationToken cancellationToken = default)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomExport);
        var trackedAuth = authorization is null ? null : new AuthorizerFaultTracker(authorization);
        try
        {
            var exported = await GedcomSevenSubset.ExportAuthorizedPreviewAsync(
                viewer, people, relations, trackedAuth!, cancellationToken);
            Record(activity, FamilyWorkload.GedcomExport, FamilyOutcome.Allowed,
                GedcomFailureCategory.None, timer.Elapsed);
            return exported;
        }
        catch (Exception ex)
        {
            var (outcome, category) = ClassifyException(ex, trackedAuth?.Faulted == true);
            Record(activity, FamilyWorkload.GedcomExport, outcome, category, timer.Elapsed);
            throw;
        }
    }

    private const int MaxSyntheticRecords = 1000;

    public static SyntheticGedcomExport ExportSyntheticSlice(
        TrustedSyntheticGedcomProjection projection,
        CancellationToken cancellationToken = default)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomExport);
        try
        {
            var exported = GedcomSyntheticSlice.Export(projection, cancellationToken);
            Record(activity, FamilyWorkload.GedcomExport, FamilyOutcome.Allowed,
                GedcomFailureCategory.None, timer.Elapsed);
            return exported;
        }
        catch (Exception ex)
        {
            var (outcome, category) = ex is InvalidOperationException && IsProjectionOverBounds(projection)
                ? (FamilyOutcome.Failed, GedcomFailureCategory.BoundsExceeded)
                : ClassifyException(ex, authorizerFaulted: false);
            Record(activity, FamilyWorkload.GedcomExport, outcome, category, timer.Elapsed);
            throw;
        }
    }

    private static bool IsProjectionOverBounds(TrustedSyntheticGedcomProjection? projection) =>
        projection?.Graph is { People: not null, Families: not null, Sources: not null } g &&
        (long)g.People.Count + g.Families.Count + g.Sources.Count > MaxSyntheticRecords;

    private static void Record(
        Activity? activity,
        FamilyWorkload workload,
        FamilyOutcome outcome,
        GedcomFailureCategory category,
        TimeSpan elapsed)
    {
        activity?.SetTag("familytree.failure_category", FamilyTelemetry.ToLabel(category));
        FamilyTelemetry.CompleteWorkflowSpan(activity, outcome);
        FamilyTelemetry.RecordGedcomValidation(workload, outcome, category, elapsed);
    }

    private static GedcomFailureCategory ClassifyValidationErrors(IReadOnlyList<string> errors) =>
        errors.Any(IsBoundsMessage)
            ? GedcomFailureCategory.BoundsExceeded
            : GedcomFailureCategory.InvalidFormat;

    private static (FamilyOutcome Outcome, GedcomFailureCategory Category) ClassifyException(
        Exception ex,
        bool authorizerFaulted = false) => ex switch
    {
        OperationCanceledException => (FamilyOutcome.Failed, GedcomFailureCategory.Cancelled),
        UnauthorizedAccessException => (FamilyOutcome.Denied, GedcomFailureCategory.Unauthorized),
        InvalidOperationException when !authorizerFaulted && IsBoundsMessage(ex.Message) =>
            (FamilyOutcome.Failed, GedcomFailureCategory.BoundsExceeded),
        InvalidOperationException when !authorizerFaulted && IsFormatValidationMessage(ex.Message) =>
            (FamilyOutcome.Failed, GedcomFailureCategory.InvalidFormat),
        _ => (FamilyOutcome.Failed, GedcomFailureCategory.Unexpected)
    };

    private static bool IsBoundsMessage(string message) =>
        message.Contains("too large", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("line count", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("absent", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("safe bounds", StringComparison.OrdinalIgnoreCase);

    private static bool IsFormatValidationMessage(string message) =>
        message.Contains("GEDCOM", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("malformed", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("display name cannot be safely exported", StringComparison.OrdinalIgnoreCase);

    private sealed class AuthorizerFaultTracker(IFamilyAuthorization inner) : IFamilyAuthorization
    {
        public bool Faulted { get; private set; }

        public Task<bool> CanSeePersonAsync(Guid viewerId, Guid personId, CancellationToken cancellationToken = default) =>
            TrackAsync(() => inner.CanSeePersonAsync(viewerId, personId, cancellationToken));

        public Task<bool> CanSeeRelationshipAsync(Guid viewerId, Relationship relationship, CancellationToken cancellationToken = default) =>
            TrackAsync(() => inner.CanSeeRelationshipAsync(viewerId, relationship, cancellationToken));

        private async Task<bool> TrackAsync(Func<Task<bool>> call)
        {
            try { return await call(); }
            catch { Faulted = true; throw; }
        }
    }
}

/// <summary>
/// Privacy-safe instrumentation helpers for moderation review and undo flows.
/// Records only latency, bounded decision outcomes, and aggregate audit volume
/// without edit descriptions or subject identifiers.
/// </summary>
public static class InstrumentedModerationWorkflow
{
    public static ReviewedGenealogyStore.AuditEntry Review(
        ReviewedGenealogyStore store,
        Guid proposalId,
        Guid moderatorId,
        Guid moderatorFamilyId,
        bool authorizedModerator,
        bool approve)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Execute(
            () => store.Review(proposalId, moderatorId, moderatorFamilyId, authorizedModerator, approve),
            entry => entry.Approved ? ModerationOutcome.Approved : ModerationOutcome.Rejected,
            auditEventsOnSuccess: 1);
    }

    public static ReviewedGenealogyStore.AuditEntry Undo(
        ReviewedGenealogyStore store,
        long approvedRevision,
        Guid moderatorId,
        Guid moderatorFamilyId,
        bool authorizedModerator)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Execute(
            () => store.Undo(approvedRevision, moderatorId, moderatorFamilyId, authorizedModerator),
            _ => ModerationOutcome.Reverted,
            auditEventsOnSuccess: 1);
    }

    public static GenealogyChangeProposal ReviewProposal(
        GenealogyChangeProposal proposal,
        Guid moderatorPrincipalId,
        Guid moderatorFamilyId,
        bool canModerate,
        bool approve)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return Execute(
            () => proposal.Review(moderatorPrincipalId, moderatorFamilyId, canModerate, approve),
            reviewed => reviewed.State == ChangeReviewState.Approved
                ? ModerationOutcome.Approved
                : ModerationOutcome.Rejected,
            auditEventsOnSuccess: 0);
    }

    private static T Execute<T>(
        Func<T> action,
        Func<T, ModerationOutcome> classifySuccess,
        long auditEventsOnSuccess)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.Moderation);
        try
        {
            var result = action();
            var moderationOutcome = classifySuccess(result);
            activity?.SetTag("familytree.moderation_outcome", FamilyTelemetry.ToLabel(moderationOutcome));
            FamilyTelemetry.CompleteWorkflowSpan(activity, FamilyOutcome.Allowed);
            FamilyTelemetry.RecordModeration(moderationOutcome, timer.Elapsed, auditEventsOnSuccess);
            return result;
        }
        catch (UnauthorizedAccessException)
        {
            activity?.SetTag("familytree.moderation_outcome", FamilyTelemetry.ToLabel(ModerationOutcome.Denied));
            FamilyTelemetry.CompleteWorkflowSpan(activity, FamilyOutcome.Denied);
            FamilyTelemetry.RecordModeration(ModerationOutcome.Denied, timer.Elapsed, auditEvents: 0);
            throw;
        }
        catch
        {
            activity?.SetTag("familytree.moderation_outcome", FamilyTelemetry.ToLabel(ModerationOutcome.Failed));
            FamilyTelemetry.CompleteWorkflowSpan(activity, FamilyOutcome.Failed);
            FamilyTelemetry.RecordModeration(ModerationOutcome.Failed, timer.Elapsed, auditEvents: 0);
            throw;
        }
    }
}

/// <summary>
/// Privacy-safe instrumentation helpers for optional local or provider-neutral
/// AI workflows. Records only bounded outcome, latency, and numeric token count;
/// never prompts, user IDs, answers, citations, provider labels, or secrets.
/// </summary>
public static class InstrumentedAiWorkflow
{
    public static async Task<GeneratedSuggestion?> TrySuggestAsync(
        IGenealogySuggestionProvider provider,
        SyntheticSuggestionInput input,
        bool explicitOptIn,
        bool permissionChecked,
        Func<SyntheticSuggestionInput, GeneratedSuggestion, long>? tokenCounter = null,
        CancellationToken cancellationToken = default)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.AiRequest);
        var outcome = FamilyOutcome.Failed;
        long tokens = 0;
        try
        {
            var result = await SyntheticProviderGate.TrySuggestAsync(
                provider, input, explicitOptIn, permissionChecked, cancellationToken);
            if (result is null)
            {
                outcome = FamilyOutcome.Denied;
            }
            else
            {
                // Record only provider/tokenizer-derived token counts. Compute
                // tokens before marking Allowed so a throwing callback records Failed.
                tokens = tokenCounter is null ? 0 : Math.Max(0L, tokenCounter(input, result));
                outcome = FamilyOutcome.Allowed;
            }

            return result;
        }
        catch (UnauthorizedAccessException)
        {
            outcome = FamilyOutcome.Denied;
            throw;
        }
        finally
        {
            FamilyTelemetry.CompleteWorkflowSpan(activity, outcome);
            FamilyTelemetry.RecordAiRequest(outcome, timer.Elapsed, tokens);
        }
    }

    public static async Task<PendingAiProposal?> TryStageProposalAsync(
        AiProposalRequest request,
        IFamilyAuthorization authorization,
        bool aiEnabled = false,
        CancellationToken cancellationToken = default)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.AiRequest);
        var outcome = FamilyOutcome.Failed;
        try
        {
            var proposal = await AiProposalGate.TryStageAsync(
                request, authorization, aiEnabled, cancellationToken);
            outcome = proposal is null ? FamilyOutcome.Denied : FamilyOutcome.Allowed;
            return proposal;
        }
        finally
        {
            FamilyTelemetry.CompleteWorkflowSpan(activity, outcome);
            FamilyTelemetry.RecordAiRequest(outcome, timer.Elapsed, tokens: 0);
        }
    }
}
