using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace FamilyTree.ServiceDefaults;

/// <summary>
/// A bounded telemetry vocabulary. Do not accept caller-supplied labels, person
/// identifiers, full routes, prompts, names, dates, headers or record content.
/// </summary>
public enum FamilyOperation
{
    Health,
    Capabilities,
    Genealogy,
    Other
}


/// <summary>Bounded non-identifying future workflow categories.</summary>
public enum FamilyWorkload { Authorization, GraphTraversal, GedcomImport, GedcomExport, Moderation, AiRequest }
public enum FamilyOutcome { Allowed, Denied, Failed }

/// <summary>Bounded non-identifying GEDCOM validation and export failure categories.</summary>
public enum GedcomFailureCategory { None, BoundsExceeded, InvalidFormat, Unauthorized, Cancelled, Unexpected }

/// <summary>Bounded non-identifying moderation outcomes.</summary>
public enum ModerationOutcome { Approved, Rejected, Reverted, Denied, Failed }

public static class FamilyTelemetry
{
    public const string SourceName = "FamilyTree.Api";
    public static readonly ActivitySource ActivitySource = new(SourceName);
    public static readonly Meter Meter = new(SourceName);

    private static readonly Counter<long> RequestCounter =
        Meter.CreateCounter<long>("familytree.http.requests");
    private static readonly Histogram<double> Duration =
        Meter.CreateHistogram<double>("familytree.http.duration", unit: "ms");

    private static readonly Counter<long> WorkCounter =
        Meter.CreateCounter<long>("familytree.workflow.operations");
    private static readonly Histogram<double> WorkDuration =
        Meter.CreateHistogram<double>("familytree.workflow.duration", unit: "ms");
    private static readonly Counter<long> AuthDecisionCounter =
        Meter.CreateCounter<long>("familytree.authorization.decisions");
    private static readonly Counter<long> GedcomValidationCounter =
        Meter.CreateCounter<long>("familytree.gedcom.validations");
    private static readonly Counter<long> ModerationDecisionCounter =
        Meter.CreateCounter<long>("familytree.moderation.decisions");
    private static readonly Counter<long> ModerationAuditCounter =
        Meter.CreateCounter<long>("familytree.moderation.audit_events");
    private static readonly Counter<long> AiTokens =
        Meter.CreateCounter<long>("familytree.ai.tokens");

    public static FamilyOperation ClassifyPath(string? path)
    {
        var route = (path ?? string.Empty).TrimEnd('/').ToLowerInvariant();
        return route switch
        {
            "/health" => FamilyOperation.Health,
            "/api/v1/capabilities" => FamilyOperation.Capabilities,
            "/api/v1/people" or "/api/v1/tree" => FamilyOperation.Genealogy,
            _ => FamilyOperation.Other
        };
    }

    public static Activity? Start(FamilyOperation operation)
    {
        // Normalized operation labels only; path and user input are never attached.
        // Fail closed for untrusted inbound baggage/tracestate: ActivitySource would
        // inherit it and expose sensitive values before tags could be scrubbed.
        if (HasUntrustedAmbientContext(Activity.Current))
            return null;
        var activity = ActivitySource.StartActivity("familytree.http", ActivityKind.Internal);
        activity?.SetTag("familytree.operation", ToLabel(operation));
        return activity;
    }

    /// <summary>
    /// Start a bounded workflow span using only an allowlisted workload label.
    /// Fails closed when the ambient activity carries untrusted baggage or tracestate.
    /// </summary>
    public static Activity? StartWorkflow(FamilyWorkload workload)
    {
        if (!Enum.IsDefined(workload))
            throw new ArgumentOutOfRangeException(nameof(workload), "Unknown telemetry category.");
        if (HasUntrustedAmbientContext(Activity.Current))
            return null;
        var activity = ActivitySource.StartActivity("familytree.workflow", ActivityKind.Internal);
        activity?.SetTag("familytree.workload", ToLabel(workload));
        return activity;
    }

    /// <summary>
    /// Attach only the bounded outcome to a workflow span; never record raw exception text.
    /// </summary>
    public static void CompleteWorkflowSpan(Activity? activity, FamilyOutcome outcome)
    {
        if (!Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome), "Unknown telemetry category.");
        if (activity is null)
            return;
        activity.SetTag("familytree.outcome", ToLabel(outcome));
        if (outcome == FamilyOutcome.Failed)
            activity.SetStatus(ActivityStatusCode.Error);
    }

    public static void Record(FamilyOperation operation, int statusCode, TimeSpan elapsed)
    {
        if (statusCode is < 100 or > 599)
            throw new ArgumentOutOfRangeException(nameof(statusCode));
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed));
        var operationLabel = ToLabel(operation);
        var result = statusCode >= 500 ? "server_error" :
            statusCode >= 400 ? "client_error" : "success";
        var tags = new TagList
        {
            { "familytree.operation", operationLabel },
            { "familytree.result", result }
        };
        RequestCounter.Add(1, tags);
        Duration.Record(elapsed.TotalMilliseconds, tags);
    }

    public static void RecordWorkflow(FamilyWorkload workload, FamilyOutcome outcome, TimeSpan elapsed)
    {
        if (!Enum.IsDefined(workload) || !Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(workload), "Unknown telemetry category.");
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed));
        var tags = new TagList
        {
            { "familytree.workload", ToLabel(workload) },
            { "familytree.outcome", ToLabel(outcome) }
        };
        WorkCounter.Add(1, tags);
        WorkDuration.Record(elapsed.TotalMilliseconds, tags);
    }

    /// <summary>
    /// Record aggregate server-side authorization decisions only. Never attach
    /// branch, person, family, tenant, or principal labels.
    /// </summary>
    public static void RecordAuthorizationDecision(bool allowed, TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed));
        RecordAuthorizationCounter(allowed);
        RecordWorkflow(FamilyWorkload.Authorization, allowed ? FamilyOutcome.Allowed : FamilyOutcome.Denied, elapsed);
    }

    /// <summary>
    /// Record only the authorization decision counter. Workflow spans and
    /// workflow metrics stay with the caller that already owns that activity.
    /// </summary>
    public static void RecordAuthorizationCounter(bool allowed)
    {
        var outcome = allowed ? FamilyOutcome.Allowed : FamilyOutcome.Denied;
        AuthDecisionCounter.Add(1, new TagList { { "familytree.outcome", ToLabel(outcome) } });
    }

    /// <summary>
    /// Record bounded GEDCOM 7 import preview or export validation telemetry.
    /// Never include document contents, pointers, filenames, or family names.
    /// </summary>
    public static void RecordGedcomValidation(
        FamilyWorkload workload,
        FamilyOutcome outcome,
        GedcomFailureCategory failureCategory,
        TimeSpan elapsed)
    {
        if (workload is not (FamilyWorkload.GedcomImport or FamilyWorkload.GedcomExport))
            throw new ArgumentOutOfRangeException(nameof(workload), "Expected a GEDCOM workload.");
        if (!Enum.IsDefined(outcome) || !Enum.IsDefined(failureCategory))
            throw new ArgumentOutOfRangeException(nameof(outcome), "Unknown telemetry category.");
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed));
        if ((outcome == FamilyOutcome.Allowed) != (failureCategory == GedcomFailureCategory.None))
            throw new ArgumentException("Allowed GEDCOM outcomes require failure category None; non-allowed outcomes require a failure category.", nameof(failureCategory));

        var tags = new TagList
        {
            { "familytree.workload", ToLabel(workload) },
            { "familytree.outcome", ToLabel(outcome) },
            { "familytree.failure_category", ToLabel(failureCategory) }
        };
        GedcomValidationCounter.Add(1, tags);
        RecordWorkflow(workload, outcome, elapsed);
    }

    /// <summary>
    /// Record bounded moderation latency, outcome, and aggregate audit volume
    /// without edit descriptions or subject identifiers.
    /// </summary>
    public static void RecordModeration(ModerationOutcome outcome, TimeSpan elapsed, long auditEvents = 0)
    {
        if (!Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome), "Unknown telemetry category.");
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed));
        if (auditEvents < 0)
            throw new ArgumentOutOfRangeException(nameof(auditEvents));

        ModerationDecisionCounter.Add(1, new TagList
        {
            { "familytree.moderation_outcome", ToLabel(outcome) }
        });
        if (auditEvents > 0)
            ModerationAuditCounter.Add(auditEvents);

        var workflowOutcome = outcome switch
        {
            ModerationOutcome.Approved or ModerationOutcome.Rejected or ModerationOutcome.Reverted => FamilyOutcome.Allowed,
            ModerationOutcome.Denied => FamilyOutcome.Denied,
            _ => FamilyOutcome.Failed
        };
        RecordWorkflow(FamilyWorkload.Moderation, workflowOutcome, elapsed);
    }

    /// <summary>Record only bounded outcome, latency, and numeric token usage for optional AI workflows.</summary>
    public static void RecordAiRequest(FamilyOutcome outcome, TimeSpan elapsed, long tokens = 0)
    {
        if (!Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome), "Unknown telemetry category.");
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed));
        if (tokens < 0)
            throw new ArgumentOutOfRangeException(nameof(tokens));

        RecordWorkflow(FamilyWorkload.AiRequest, outcome, elapsed);
        if (tokens > 0)
            RecordAiTokens(tokens);
    }

    /// <summary>Record only the numeric token count, never the prompt or response.</summary>
    public static void RecordAiTokens(long tokens)
    {
        if (tokens < 0) throw new ArgumentOutOfRangeException(nameof(tokens));
        AiTokens.Add(tokens);
    }

    internal static bool IsAllowedDisplayName(string? displayName) =>
        displayName is "familytree.http" or "familytree.workflow";

    internal static bool IsAllowedTag(string key, object? value) => value is string text && key switch
    {
        "familytree.operation" => text is "health" or "capabilities" or "genealogy" or "other",
        "familytree.result" => text is "success" or "client_error" or "server_error",
        "familytree.workload" => text is "authorization" or "graph" or "gedcom_import" or "gedcom_export" or "moderation" or "ai",
        "familytree.outcome" => text is "allowed" or "denied" or "failed",
        "familytree.failure_category" => text is "none" or "bounds_exceeded" or "invalid_format" or "unauthorized" or "cancelled" or "unexpected",
        "familytree.moderation_outcome" => text is "approved" or "rejected" or "reverted" or "denied" or "failed",
        _ => false
    };

    internal static string ToLabel(FamilyWorkload workload) => workload switch
    {
        FamilyWorkload.Authorization => "authorization",
        FamilyWorkload.GraphTraversal => "graph",
        FamilyWorkload.GedcomImport => "gedcom_import",
        FamilyWorkload.GedcomExport => "gedcom_export",
        FamilyWorkload.Moderation => "moderation",
        _ => "ai"
    };

    internal static string ToLabel(FamilyOutcome outcome) => outcome switch
    {
        FamilyOutcome.Allowed => "allowed",
        FamilyOutcome.Denied => "denied",
        _ => "failed"
    };

    internal static string ToLabel(GedcomFailureCategory category) => category switch
    {
        GedcomFailureCategory.None => "none",
        GedcomFailureCategory.BoundsExceeded => "bounds_exceeded",
        GedcomFailureCategory.InvalidFormat => "invalid_format",
        GedcomFailureCategory.Unauthorized => "unauthorized",
        GedcomFailureCategory.Cancelled => "cancelled",
        _ => "unexpected"
    };

    internal static string ToLabel(ModerationOutcome outcome) => outcome switch
    {
        ModerationOutcome.Approved => "approved",
        ModerationOutcome.Rejected => "rejected",
        ModerationOutcome.Reverted => "reverted",
        ModerationOutcome.Denied => "denied",
        _ => "failed"
    };

    private static bool HasUntrustedAmbientContext(Activity? parent) =>
        parent is not null && (parent.Baggage.Any() || !string.IsNullOrEmpty(parent.TraceStateString));

    private static string ToLabel(FamilyOperation operation) => operation switch
    {
        FamilyOperation.Health => "health",
        FamilyOperation.Capabilities => "capabilities",
        FamilyOperation.Genealogy => "genealogy",
        _ => "other"
    };
}
