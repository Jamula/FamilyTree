using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using FamilyTree.Domain;
using FamilyTree.ServiceDefaults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

internal static class TelemetryWorkflowEvidenceAssertions
{
    private static readonly string[] ForbiddenMarkers =
    [
        "HiddenRelativeMarker",
        "VisibleRelativeMarker",
        "SecretFamilyName",
        "secret-file-name.ged",
        "@I901@",
        "@I902@",
        "@F901@",
        "secret-auth-db-error",
        "secret-gedcom-exception",
        "secret-moderation-description",
        "secret-ai-prompt-marker",
        "secret-ai-context-marker",
        "secret-ai-answer-marker",
        "secret-ai-provider-name",
        "sk-synthetic-secret-token",
        "secret-url-id-999",
        "secret-baggage-marker",
        "secret-tracestate-marker",
        "secret-logger-exception-marker",
        "secret-status-description"
    ];

    [ModuleInitializer]
    internal static void Run()
    {
        VerifyWorkflowTelemetryAndZeroLeakage();
        VerifyScrubberAndLoggerIsolation();
        VerifyRemoteGuardAndMisconfigurations();
        VerifyUnreachableLoopbackCollectorsFailSafely();
        Console.WriteLine("PASS M03 bounded workflow telemetry, scrubber, remote opt-in guard and unreachable collector evidence");
    }

    private static void VerifyWorkflowTelemetryAndZeroLeakage()
    {
        var workflowCounts = new List<string>();
        var workflowDurations = new List<double>();
        var authDecisions = new List<string>();
        var gedcomValidations = new List<string>();
        var moderationDecisions = new List<string>();
        long moderationAuditTotal = 0;
        long aiTokenTotal = 0;
        var spans = new List<Activity>();

        using var metricListener = new MeterListener();
        metricListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == FamilyTelemetry.SourceName)
                listener.EnableMeasurementEvents(instrument);
        };
        metricListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            var tagList = FormatTags(tags);
            switch (instrument.Name)
            {
                case "familytree.workflow.operations":
                    workflowCounts.Add(tagList);
                    break;
                case "familytree.authorization.decisions":
                    authDecisions.Add(tagList);
                    break;
                case "familytree.gedcom.validations":
                    gedcomValidations.Add(tagList);
                    break;
                case "familytree.moderation.decisions":
                    moderationDecisions.Add(tagList);
                    break;
                case "familytree.moderation.audit_events":
                    Check(tags.Length == 0, "moderation audit volume must carry no identifying labels");
                    moderationAuditTotal += measurement;
                    break;
                case "familytree.ai.tokens":
                    Check(tags.Length == 0, "AI token counter must carry no identifying labels");
                    aiTokenTotal += measurement;
                    break;
            }
        });
        metricListener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (instrument.Name == "familytree.workflow.duration")
                workflowDurations.Add(value);
        });
        metricListener.Start();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == FamilyTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => spans.Add(activity)
        };
        ActivitySource.AddActivityListener(activityListener);

        // 1. Authorized graph traversal + aggregate server-side authorization decisions
        var viewerId = Guid.NewGuid();
        var visiblePerson = new Person(Guid.NewGuid(), "VisibleRelativeMarker");
        var hiddenPerson = new Person(Guid.NewGuid(), "HiddenRelativeMarker");
        var visibleLink = Relationship.Create(visiblePerson.Id, hiddenPerson.Id, RelationKind.Parent);
        var scopedAuth = new InstrumentedFamilyAuthorization(new StubAuthorization(visiblePerson.Id));
        var projected = InstrumentedTreeProjection.ProjectAsync(
            viewerId, visiblePerson.Id, [visiblePerson, hiddenPerson], [visibleLink],
            new TreeOptions(), scopedAuth).GetAwaiter().GetResult();
        Check(projected is not null && projected.Nodes.Count == 1 && projected.Nodes[0].Person.Id == visiblePerson.Id,
            "authorized graph projection excludes hidden relatives");
        var deniedProjection = InstrumentedTreeProjection.ProjectAsync(
            viewerId, hiddenPerson.Id, [visiblePerson, hiddenPerson], [visibleLink],
            new TreeOptions(), scopedAuth).GetAwaiter().GetResult();
        Check(deniedProjection is null, "unauthorized graph center denied");
        Check(!scopedAuth.CanSeeRelationshipAsync(viewerId, visibleLink).GetAwaiter().GetResult(),
            "relationship denial recorded");
        var allowAllAuth = new InstrumentedFamilyAuthorization(new AllowAllAuthorization());
        Check(allowAllAuth.CanSeeRelationshipAsync(viewerId, visibleLink).GetAwaiter().GetResult(),
            "relationship allow recorded");

        var faultingAuth = new InstrumentedFamilyAuthorization(new ThrowingAuthorization(
            new InvalidOperationException("secret-auth-db-error")));
        Expect<InvalidOperationException>(() =>
            InstrumentedTreeProjection.ProjectAsync(viewerId, visiblePerson.Id, [visiblePerson], [],
                new TreeOptions(), faultingAuth).GetAwaiter().GetResult(),
            "faulting authorization exception propagates");
        Expect<ArgumentNullException>(() => _ = new InstrumentedFamilyAuthorization(null!),
            "null inner authorization rejected");

        // 2. GEDCOM 7 import preview & authorized export
        const string validGedcom =
            "0 HEAD\n1 SOUR SecretFamilyName\n1 GEDC\n2 VERS 7.0\n" +
            "0 @I901@ INDI\n1 NAME VisibleRelativeMarker /SecretFamilyName/\n" +
            "0 @I902@ INDI\n1 NAME HiddenRelativeMarker /SecretFamilyName/\n" +
            "0 @F901@ FAM\n1 HUSB @I901@\n1 CHIL @I902@\n0 TRLR\n";
        Check(InstrumentedGedcomWorkflow.PreviewSubset(validGedcom).Valid, "valid GEDCOM subset preview");
        Check(!InstrumentedGedcomWorkflow.PreviewSubset(null).Valid, "absent GEDCOM subset rejected as bounds");
        Check(!InstrumentedGedcomWorkflow.PreviewSubset("0 HEAD\n1 BADLINE\n0 TRLR\n").Valid,
            "malformed GEDCOM subset rejected as invalid format");

        var validSlice = InstrumentedGedcomWorkflow.PreviewSyntheticSlice(Encoding.UTF8.GetBytes(validGedcom));
        Check(validSlice.Proposal is not null, "valid synthetic GEDCOM slice preview");
        Check(InstrumentedGedcomWorkflow.PreviewSyntheticSlice(null).Proposal is null,
            "absent synthetic GEDCOM slice rejected");
        Check(InstrumentedGedcomWorkflow.PreviewSyntheticSlice([0xFF, 0xFE]).Proposal is null,
            "invalid UTF-8 synthetic GEDCOM slice rejected");
        var tooManyCandidates = Enumerable.Range(0, 1001)
            .Select(i => new SyntheticGedcomCandidate($"C{i}", "Synthetic Member", null)).ToArray();
        var beforeCandidateBounds = gedcomValidations.Count;
        Check(InstrumentedGedcomWorkflow.PreviewSyntheticSlice(Encoding.UTF8.GetBytes(validGedcom), tooManyCandidates).Proposal is null &&
              gedcomValidations.Skip(beforeCandidateBounds).Single()
                  .Contains("familytree.failure_category:bounds_exceeded", StringComparison.Ordinal),
            "oversized synthetic GEDCOM candidate list categorized as bounds_exceeded");
        Expect<OperationCanceledException>(() =>
            InstrumentedGedcomWorkflow.PreviewSyntheticSlice(Encoding.UTF8.GetBytes(validGedcom),
                cancellationToken: new CancellationToken(true)),
            "cancelled GEDCOM preview propagates cancellation");

        var exported = InstrumentedGedcomWorkflow.ExportAuthorizedPreviewAsync(
            viewerId, [visiblePerson, hiddenPerson], [visibleLink], scopedAuth).GetAwaiter().GetResult();
        Check(exported.Contains("VisibleRelativeMarker", StringComparison.Ordinal) &&
              !exported.Contains("HiddenRelativeMarker", StringComparison.Ordinal),
            "authorized GEDCOM export omits hidden relative");
        Expect<UnauthorizedAccessException>(() =>
            InstrumentedGedcomWorkflow.ExportAuthorizedPreviewAsync(
                viewerId, [visiblePerson], [],
                new ThrowingAuthorization(new UnauthorizedAccessException("secret-gedcom-exception")))
                .GetAwaiter().GetResult(),
            "unauthorized GEDCOM export propagates denial");
        Expect<OperationCanceledException>(() =>
            InstrumentedGedcomWorkflow.ExportAuthorizedPreviewAsync(
                viewerId, [visiblePerson], [], allowAllAuth, new CancellationToken(true))
                .GetAwaiter().GetResult(),
            "cancelled GEDCOM export propagates cancellation");
        Expect<InvalidOperationException>(() =>
            InstrumentedGedcomWorkflow.ExportAuthorizedPreviewAsync(
                viewerId, [new Person(Guid.NewGuid(), "Bad@Name")], [], allowAllAuth)
                .GetAwaiter().GetResult(),
            "invalid display name fails GEDCOM export");
        var oversized = Enumerable.Range(0, 10_001)
            .Select(_ => new Person(Guid.NewGuid(), "Synthetic Member")).ToArray();
        Expect<InvalidOperationException>(() =>
            InstrumentedGedcomWorkflow.ExportAuthorizedPreviewAsync(
                viewerId, oversized, [], allowAllAuth).GetAwaiter().GetResult(),
            "oversized GEDCOM export fails with bounds category");
        Expect<ArgumentNullException>(() =>
            InstrumentedGedcomWorkflow.ExportAuthorizedPreviewAsync(
                viewerId, null!, [], allowAllAuth).GetAwaiter().GetResult(),
            "unexpected GEDCOM export exception categorized safely");
        Expect<ArgumentNullException>(() =>
            InstrumentedGedcomWorkflow.ExportAuthorizedPreviewAsync(
                viewerId, [visiblePerson], [], null!).GetAwaiter().GetResult(),
            "null authorization on GEDCOM export categorized safely");
        var beforeAuthFaultCount = gedcomValidations.Count;
        Expect<InvalidOperationException>(() =>
            InstrumentedGedcomWorkflow.ExportAuthorizedPreviewAsync(
                viewerId, [visiblePerson], [],
                new ThrowingAuthorization(new InvalidOperationException("secret-auth-db-error")))
                .GetAwaiter().GetResult(),
            "authorization infrastructure InvalidOperationException propagates");
        Check(gedcomValidations.Skip(beforeAuthFaultCount).Single()
            .Contains("familytree.failure_category:unexpected", StringComparison.Ordinal),
            "authorization infrastructure InvalidOperationException must classify as unexpected, not invalid_format");
        var exportWithLink = InstrumentedGedcomWorkflow.ExportAuthorizedPreviewAsync(
            viewerId, [visiblePerson, hiddenPerson], [visibleLink], allowAllAuth).GetAwaiter().GetResult();
        Check(exportWithLink.Contains("1 CHIL", StringComparison.Ordinal),
            "authorized GEDCOM export exercises relationship authorization tracker");

        var sliceExport = InstrumentedGedcomWorkflow.ExportSyntheticSlice(
            new TrustedSyntheticGedcomProjection(validSlice.Proposal!.Graph));
        Check(sliceExport.Text.Contains("2 VERS 7.0", StringComparison.Ordinal), "synthetic slice export succeeds");
        Expect<InvalidOperationException>(() =>
            InstrumentedGedcomWorkflow.ExportSyntheticSlice(
                new TrustedSyntheticGedcomProjection(new SyntheticGedcomGraph(null!, [], []))),
            "invalid synthetic slice export fails");
        var oversizedSlicePeople = Enumerable.Range(1, 1001)
            .Select(i => new SyntheticGedcomPerson($"@I{i}@", "Synthetic Member", [])).ToArray();
        var beforeSliceBounds = gedcomValidations.Count;
        Expect<InvalidOperationException>(() =>
            InstrumentedGedcomWorkflow.ExportSyntheticSlice(
                new TrustedSyntheticGedcomProjection(new SyntheticGedcomGraph(oversizedSlicePeople, [], []))),
            "oversized synthetic slice export fails");
        Check(gedcomValidations.Skip(beforeSliceBounds).Single()
            .Contains("familytree.failure_category:bounds_exceeded", StringComparison.Ordinal),
            "oversized synthetic slice export categorized as bounds_exceeded");
        Expect<OperationCanceledException>(() =>
            InstrumentedGedcomWorkflow.ExportSyntheticSlice(
                new TrustedSyntheticGedcomProjection(validSlice.Proposal!.Graph),
                new CancellationToken(true)),
            "cancelled synthetic slice export propagates");

        // 3. Moderation workflow latency, outcomes, and safe aggregate audit volume
        var familyId = Guid.NewGuid();
        var submitterId = Guid.NewGuid();
        var moderatorId = Guid.NewGuid();
        var store = new ReviewedGenealogyStore(familyId);
        var pendingApprove = store.ProposePerson(familyId, submitterId,
            new Person(Guid.NewGuid(), "secret-moderation-description"));
        var pendingReject = store.ProposePerson(familyId, submitterId,
            new Person(Guid.NewGuid(), "HiddenRelativeMarker"));

        var approvedEntry = InstrumentedModerationWorkflow.Review(
            store, pendingApprove.Id, moderatorId, familyId, authorizedModerator: true, approve: true);
        Check(approvedEntry.Approved, "moderation approval succeeds");
        var rejectedEntry = InstrumentedModerationWorkflow.Review(
            store, pendingReject.Id, moderatorId, familyId, authorizedModerator: true, approve: false);
        Check(!rejectedEntry.Approved, "moderation rejection succeeds");
        var revertedEntry = InstrumentedModerationWorkflow.Undo(
            store, approvedEntry.Revision, moderatorId, familyId, authorizedModerator: true);
        Check(revertedEntry.Reverted, "moderation undo succeeds");

        var pendingDeny = store.ProposePerson(familyId, submitterId,
            new Person(Guid.NewGuid(), "VisibleRelativeMarker"));
        Expect<UnauthorizedAccessException>(() =>
            InstrumentedModerationWorkflow.Review(store, pendingDeny.Id, submitterId, familyId, true, true),
            "self-moderation denied");
        Expect<InvalidOperationException>(() =>
            InstrumentedModerationWorkflow.Review(store, Guid.NewGuid(), moderatorId, familyId, true, true),
            "missing proposal moderation failure");
        Expect<InvalidOperationException>(() =>
            InstrumentedModerationWorkflow.Undo(store, approvedEntry.Revision, moderatorId, familyId, true),
            "already reverted undo failure");

        var proposalApprove = GenealogyChangeProposal.Submit(familyId, submitterId, visiblePerson.Id);
        var reviewedApprove = InstrumentedModerationWorkflow.ReviewProposal(
            proposalApprove, moderatorId, familyId, canModerate: true, approve: true);
        Check(reviewedApprove.State == ChangeReviewState.Approved, "proposal approval succeeds");
        var proposalReject = GenealogyChangeProposal.Submit(familyId, submitterId, hiddenPerson.Id);
        var reviewedReject = InstrumentedModerationWorkflow.ReviewProposal(
            proposalReject, moderatorId, familyId, canModerate: true, approve: false);
        Check(reviewedReject.State == ChangeReviewState.Rejected, "proposal rejection succeeds");
        Expect<InvalidOperationException>(() =>
            InstrumentedModerationWorkflow.ReviewProposal(reviewedApprove, moderatorId, familyId, true, true),
            "double review fails");
        Expect<ArgumentNullException>(() =>
            InstrumentedModerationWorkflow.Review(null!, Guid.NewGuid(), moderatorId, familyId, true, true),
            "null store rejected");
        Expect<ArgumentNullException>(() =>
            InstrumentedModerationWorkflow.Undo(null!, 1, moderatorId, familyId, true),
            "null store undo rejected");
        Expect<ArgumentNullException>(() =>
            InstrumentedModerationWorkflow.ReviewProposal(null!, moderatorId, familyId, true, true),
            "null proposal rejected");

        // 4. Optional local/provider-neutral AI token count & latency only
        var aiInput = new SyntheticSuggestionInput(
            "secret-ai-context-marker",
            "secret-ai-prompt-marker sk-synthetic-secret-token");
        var fakeProvider = new StubAiProvider(new GeneratedSuggestion(
            "secret-ai-answer-marker", "secret-ai-provider-name"));
        var optOutResult = InstrumentedAiWorkflow.TrySuggestAsync(
            fakeProvider, aiInput, explicitOptIn: false, permissionChecked: true).GetAwaiter().GetResult();
        Check(optOutResult is null, "opt-out AI returns null");
        var aiNoCounter = InstrumentedAiWorkflow.TrySuggestAsync(
            fakeProvider, aiInput, explicitOptIn: true, permissionChecked: true).GetAwaiter().GetResult();
        Check(aiNoCounter is not null, "opted-in synthetic AI without tokenizer callback succeeds without fabricating token count");
        var aiCustomCount = InstrumentedAiWorkflow.TrySuggestAsync(
            fakeProvider, aiInput, explicitOptIn: true, permissionChecked: true,
            tokenCounter: (_, _) => 42).GetAwaiter().GetResult();
        Check(aiCustomCount is not null, "custom token counter succeeds");
        var aiClampedCount = InstrumentedAiWorkflow.TrySuggestAsync(
            fakeProvider, aiInput, explicitOptIn: true, permissionChecked: true,
            tokenCounter: (_, _) => -7).GetAwaiter().GetResult();
        Check(aiClampedCount is not null, "negative custom token count clamped safely");
        var beforeCounterThrowWorkflowCount = workflowCounts.Count;
        var beforeCounterThrowSpanCount = spans.Count;
        Expect<InvalidOperationException>(() =>
            InstrumentedAiWorkflow.TrySuggestAsync(
                fakeProvider, aiInput, explicitOptIn: true, permissionChecked: true,
                tokenCounter: (_, _) => throw new InvalidOperationException("secret-ai-prompt-marker"))
                .GetAwaiter().GetResult(),
            "throwing tokenCounter propagates");
        Check(workflowCounts.Skip(beforeCounterThrowWorkflowCount).Single() ==
              "familytree.workload:ai|familytree.outcome:failed",
            "throwing tokenCounter must record failed workflow outcome");
        Check(spans.Skip(beforeCounterThrowSpanCount).Single().Status == ActivityStatusCode.Error,
            "throwing tokenCounter must mark span error");
        Expect<InvalidOperationException>(() =>
            InstrumentedAiWorkflow.TrySuggestAsync(
                new DisabledGenealogySuggestionProvider(), aiInput, explicitOptIn: true, permissionChecked: true)
                .GetAwaiter().GetResult(),
            "disabled AI provider throws cleanly");
        Expect<UnauthorizedAccessException>(() =>
            InstrumentedAiWorkflow.TrySuggestAsync(
                new ThrowingAiProvider(new UnauthorizedAccessException("secret-ai-prompt-marker")),
                aiInput, explicitOptIn: true, permissionChecked: true).GetAwaiter().GetResult(),
            "unauthorized AI provider throws cleanly");

        var aiProposalRequest = new AiProposalRequest(
            viewerId, visiblePerson.Id, [visiblePerson.Id], [], "secret-ai-answer-marker");
        Check(InstrumentedAiWorkflow.TryStageProposalAsync(aiProposalRequest, scopedAuth, aiEnabled: false)
            .GetAwaiter().GetResult() is null, "disabled AI proposal staging denied");
        Check(InstrumentedAiWorkflow.TryStageProposalAsync(aiProposalRequest, scopedAuth, aiEnabled: true)
            .GetAwaiter().GetResult() is not null, "authorized AI proposal staging allowed");
        Expect<InvalidOperationException>(() =>
            InstrumentedAiWorkflow.TryStageProposalAsync(aiProposalRequest, faultingAuth, aiEnabled: true)
                .GetAwaiter().GetResult(),
            "faulting AI proposal authorization propagates");

        // 5. Direct FamilyTelemetry argument validation & edge guards
        FamilyTelemetry.CompleteWorkflowSpan(null, FamilyOutcome.Allowed);
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.StartWorkflow((FamilyWorkload)999),
            "invalid workload rejected by StartWorkflow");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.CompleteWorkflowSpan(null, (FamilyOutcome)999),
            "invalid outcome rejected by CompleteWorkflowSpan");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordAuthorizationDecision(true, TimeSpan.FromTicks(-1)),
            "negative auth duration rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordGedcomValidation(
            FamilyWorkload.Moderation, FamilyOutcome.Allowed, GedcomFailureCategory.None, TimeSpan.Zero),
            "non-GEDCOM workload rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordGedcomValidation(
            FamilyWorkload.GedcomImport, (FamilyOutcome)999, GedcomFailureCategory.None, TimeSpan.Zero),
            "invalid GEDCOM outcome rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordGedcomValidation(
            FamilyWorkload.GedcomImport, FamilyOutcome.Failed, (GedcomFailureCategory)999, TimeSpan.Zero),
            "invalid GEDCOM failure category rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordGedcomValidation(
            FamilyWorkload.GedcomImport, FamilyOutcome.Allowed, GedcomFailureCategory.None, TimeSpan.FromTicks(-1)),
            "negative GEDCOM duration rejected");
        Expect<ArgumentException>(() => FamilyTelemetry.RecordGedcomValidation(
            FamilyWorkload.GedcomImport, FamilyOutcome.Allowed, GedcomFailureCategory.InvalidFormat, TimeSpan.Zero),
            "allowed GEDCOM with failure category rejected");
        Expect<ArgumentException>(() => FamilyTelemetry.RecordGedcomValidation(
            FamilyWorkload.GedcomImport, FamilyOutcome.Failed, GedcomFailureCategory.None, TimeSpan.Zero),
            "failed GEDCOM with None failure category rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordModeration(
            (ModerationOutcome)999, TimeSpan.Zero), "invalid moderation outcome rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordModeration(
            ModerationOutcome.Approved, TimeSpan.FromTicks(-1)), "negative moderation duration rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordModeration(
            ModerationOutcome.Approved, TimeSpan.Zero, -1), "negative moderation audit count rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordAiRequest(
            (FamilyOutcome)999, TimeSpan.Zero), "invalid AI outcome rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordAiRequest(
            FamilyOutcome.Allowed, TimeSpan.FromTicks(-1)), "negative AI duration rejected");
        Expect<ArgumentOutOfRangeException>(() => FamilyTelemetry.RecordAiRequest(
            FamilyOutcome.Allowed, TimeSpan.Zero, -1), "negative AI tokens rejected");

        // Verify ambient baggage and tracestate prevent workflow span creation
        using (var baggageParent = new Activity("untrusted-baggage-parent"))
        {
            baggageParent.SetBaggage("private.secret", "secret-baggage-marker");
            baggageParent.Start();
            Check(FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomImport) is null,
                "workflow span must fail closed on ambient baggage");
        }
        using (var traceStateParent = new Activity("untrusted-tracestate-parent"))
        {
            traceStateParent.SetIdFormat(ActivityIdFormat.W3C);
            traceStateParent.Start();
            traceStateParent.TraceStateString = "private=secret-tracestate-marker";
            Check(FamilyTelemetry.StartWorkflow(FamilyWorkload.AiRequest) is null,
                "workflow span must fail closed on ambient tracestate");
        }

        // Assert metric invariants across all 5 workflow domains
        Check(workflowCounts.Any(x => x.Contains("familytree.workload:graph", StringComparison.Ordinal)) &&
              workflowCounts.Any(x => x.Contains("familytree.workload:authorization", StringComparison.Ordinal)) &&
              workflowCounts.Any(x => x.Contains("familytree.workload:gedcom_import", StringComparison.Ordinal)) &&
              workflowCounts.Any(x => x.Contains("familytree.workload:gedcom_export", StringComparison.Ordinal)) &&
              workflowCounts.Any(x => x.Contains("familytree.workload:moderation", StringComparison.Ordinal)) &&
              workflowCounts.Any(x => x.Contains("familytree.workload:ai", StringComparison.Ordinal)),
            "all five workflow domains recorded");
        Check(workflowDurations.Count == workflowCounts.Count && workflowDurations.All(d => d >= 0),
            "all workflow durations recorded and non-negative");
        Check(authDecisions.Count > 0 &&
              authDecisions.All(x => x is "familytree.outcome:allowed" or "familytree.outcome:denied"),
            "authorization decisions contain ONLY aggregate allowed/denied label with zero branch/person/tenant/family labels");
        Check(gedcomValidations.Any(x => x.Contains("familytree.failure_category:none", StringComparison.Ordinal)) &&
              gedcomValidations.Any(x => x.Contains("familytree.failure_category:bounds_exceeded", StringComparison.Ordinal)) &&
              gedcomValidations.Any(x => x.Contains("familytree.failure_category:invalid_format", StringComparison.Ordinal)) &&
              gedcomValidations.Any(x => x.Contains("familytree.failure_category:unauthorized", StringComparison.Ordinal)) &&
              gedcomValidations.Any(x => x.Contains("familytree.failure_category:cancelled", StringComparison.Ordinal)) &&
              gedcomValidations.Any(x => x.Contains("familytree.failure_category:unexpected", StringComparison.Ordinal)),
            "all bounded GEDCOM failure categories exercised");
        Check(moderationDecisions.Any(x => x == "familytree.moderation_outcome:approved") &&
              moderationDecisions.Any(x => x == "familytree.moderation_outcome:rejected") &&
              moderationDecisions.Any(x => x == "familytree.moderation_outcome:reverted") &&
              moderationDecisions.Any(x => x == "familytree.moderation_outcome:denied") &&
              moderationDecisions.Any(x => x == "familytree.moderation_outcome:failed"),
            "all bounded moderation outcomes exercised");
        Check(moderationAuditTotal == store.Audit.Count && moderationAuditTotal == 3,
            "aggregate moderation audit count matches actual created audit entries only");
        Check(aiTokenTotal == 42, "AI token counter records provider/tokenizer-supplied numeric totals only");

        // Assert zero leakage across ALL captured metrics and spans
        var forbiddenIds = new[]
        {
            viewerId.ToString(), visiblePerson.Id.ToString(), hiddenPerson.Id.ToString(),
            familyId.ToString(), submitterId.ToString(), moderatorId.ToString(),
            pendingApprove.Id.ToString(), pendingReject.Id.ToString()
        };
        var allMetricText = string.Join("\n",
            workflowCounts.Concat(authDecisions).Concat(gedcomValidations).Concat(moderationDecisions));
        AssertNoSensitiveData(allMetricText, forbiddenIds, "workflow metrics");

        Check(spans.Count > 0, "workflow spans captured");
        foreach (var span in spans)
        {
            Check(span.DisplayName is "familytree.workflow" or "familytree.http",
                "span name strictly bounded");
            Check(string.IsNullOrEmpty(span.StatusDescription),
                "span status description must remain empty");
            Check(string.IsNullOrEmpty(span.TraceStateString),
                "span tracestate must remain empty");
            Check(!span.Baggage.Any(), "span baggage must remain empty");
            Check(!span.Events.Any(), "span must not attach raw exception events");
            var spanText = span.DisplayName + "|" + string.Join("|",
                span.TagObjects.Select(t => $"{t.Key}={t.Value}"));
            AssertNoSensitiveData(spanText, forbiddenIds, "workflow span");
        }
    }

    private static void VerifyScrubberAndLoggerIsolation()
    {
        var scrubber = new FamilyTelemetryScrubberProcessor();
        scrubber.OnEnd(null!);

        var observed = new List<Activity>();
        var services = new ServiceCollection();
        services.AddLogging();
        var config = BuildConfig(new()
        {
            ["FAMILYTREE_OTLP_ENABLED"] = "true",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:4318",
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["FAMILYTREE_OTLP_SCRUBBER_ENABLED"] = "true"
        });
        services.AddFamilyTreeObservability(config);
        services.ConfigureOpenTelemetryTracerProvider(builder =>
            builder.AddProcessor(new CapturingActivityProcessor(observed)));

        // Verify AddFamilyTreeObservability never attaches an OpenTelemetry logger provider
        Check(!services.Any(d => d.ServiceType == typeof(ILoggerProvider) &&
            (d.ImplementationType?.FullName?.Contains("OpenTelemetry", StringComparison.OrdinalIgnoreCase) ?? false)),
            "OTLP logging exporter must remain disabled");

        using var provider = services.BuildServiceProvider();
        var tracerProvider = provider.GetRequiredService<TracerProvider>();
        Check(tracerProvider is not null, "tracer provider resolved");

        // Emit an ordinary application log containing an exception message; must never enter spans
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("TelemetryPrivacyProbe");
        logger.LogError(new InvalidOperationException("secret-logger-exception-marker"),
            "Synthetic log for secret-file-name.ged");

        // Adversarial span with poisoned tags, poisoned allowlisted tag value, tracestate, and status description
        using (var poisoned = FamilyTelemetry.StartWorkflow(FamilyWorkload.GedcomImport))
        {
            Check(poisoned is not null, "workflow span started under real TracerProvider");
            poisoned.SetTag("url.full", "https://family.example/api/v1/people/secret-url-id-999");
            poisoned.SetTag("file.name", "secret-file-name.ged");
            poisoned.SetTag("ai.prompt", "secret-ai-prompt-marker");
            poisoned.SetTag("branch.id", "secret-branch");
            poisoned.SetTag("familytree.operation", "/api/v1/people/secret-url-id-999");
            poisoned.SetTag("familytree.result", "success");
            poisoned.SetTag("familytree.outcome", "allowed");
            poisoned.SetTag("familytree.failure_category", "none");
            poisoned.SetTag("familytree.moderation_outcome", "approved");
            poisoned.SetTag("familytree.nonstring", 12345);
            poisoned.TraceStateString = "private=secret-tracestate-marker";
            poisoned.SetStatus(ActivityStatusCode.Error, "secret-status-description");
        }

        // Adversarial span with exception event -> scrubber must drop it by clearing Recorded
        using (var eventTainted = FamilyTelemetry.StartWorkflow(FamilyWorkload.Authorization))
        {
            Check(eventTainted is not null, "event-tainted span started");
            eventTainted.AddEvent(new ActivityEvent("exception",
                tags: new ActivityTagsCollection { ["exception.message"] = "secret-logger-exception-marker" }));
        }

        // Adversarial span with baggage attached after creation -> scrubber must drop it
        using (var baggageTainted = FamilyTelemetry.StartWorkflow(FamilyWorkload.Moderation))
        {
            Check(baggageTainted is not null, "baggage-tainted span started");
            baggageTainted.SetBaggage("private.user", "secret-baggage-marker");
        }

        // Adversarial span whose DisplayName is mutated to a private value -> scrubber must sanitize and drop it
        using (var displayNameTainted = FamilyTelemetry.StartWorkflow(FamilyWorkload.GraphTraversal))
        {
            Check(displayNameTainted is not null, "display-name-tainted span started");
            displayNameTainted.DisplayName = "HiddenRelativeMarker";
        }

        // Adversarial span carrying an ActivityLink with sensitive link attributes and tracestate -> scrubber must drop it
        var poisonedLink = new ActivityLink(
            new ActivityContext(
                ActivityTraceId.CreateRandom(),
                ActivitySpanId.CreateRandom(),
                ActivityTraceFlags.Recorded,
                traceState: "private=secret-tracestate-marker"),
            new ActivityTagsCollection { ["person.name"] = "HiddenRelativeMarker" });
        using (var linkTainted = FamilyTelemetry.ActivitySource.StartActivity(
            "familytree.workflow", ActivityKind.Internal, parentContext: default, links: [poisonedLink]))
        {
            Check(linkTainted is not null, "link-tainted span started");
        }

        // Adversarial duplicate-key span: valid allowlisted tag followed by poisoned duplicate with the same key
        using (var duplicateKeyTainted = FamilyTelemetry.StartWorkflow(FamilyWorkload.GraphTraversal))
        {
            Check(duplicateKeyTainted is not null, "duplicate-key span started");
            duplicateKeyTainted.AddTag("familytree.outcome", "allowed");
            duplicateKeyTainted.AddTag("familytree.outcome", "HiddenRelativeMarker");
        }

        Check(observed.Count == 6, "all six spans reached post-scrubber processor");
        var scrubbed = observed[0];
        Check(scrubbed.Recorded, "scrubbed span without events/baggage/links stays recorded");
        Check(scrubbed.TraceStateString is null, "scrubber cleared tracestate");
        Check(scrubbed.StatusDescription is null, "scrubber cleared status description");
        var remainingTags = scrubbed.TagObjects.ToDictionary(t => t.Key, t => t.Value?.ToString(), StringComparer.Ordinal);
        Check(remainingTags.ContainsKey("familytree.workload") &&
              remainingTags.ContainsKey("familytree.result") &&
              remainingTags.ContainsKey("familytree.outcome") &&
              remainingTags.ContainsKey("familytree.failure_category") &&
              remainingTags.ContainsKey("familytree.moderation_outcome") &&
              !remainingTags.ContainsKey("familytree.operation") &&
              !remainingTags.ContainsKey("url.full") &&
              !remainingTags.ContainsKey("file.name") &&
              !remainingTags.ContainsKey("ai.prompt") &&
              !remainingTags.ContainsKey("branch.id") &&
              !remainingTags.ContainsKey("familytree.nonstring"),
            "scrubber kept only allowlisted key-value pairs and stripped poisoned tags");
        AssertNoSensitiveData(
            string.Join("|", remainingTags.Select(kv => $"{kv.Key}={kv.Value}")),
            [], "scrubbed span");

        Check(!observed[1].Recorded, "scrubber dropped span containing exception event");
        Check(!observed[2].Recorded, "scrubber dropped span containing baggage");
        Check(!observed[3].Recorded && observed[3].DisplayName == "familytree.scrubbed",
            "scrubber sanitized and dropped span with non-allowlisted display name");
        Check(!observed[4].Recorded, "scrubber dropped span containing unsanitized ActivityLink");
        var duplicateScrubbedTags = observed[5].TagObjects.ToArray();
        Check(duplicateScrubbedTags.All(tag => tag.Key != "familytree.outcome") &&
              duplicateScrubbedTags.Any(tag => tag.Key == "familytree.workload" && tag.Value?.ToString() == "graph"),
            "scrubber removed every entry for duplicate keys containing a poisoned value");
        AssertNoSensitiveData(
            string.Join("|", duplicateScrubbedTags.Select(tag => $"{tag.Key}={tag.Value}")),
            [], "duplicate-key scrubbed span");
    }

    private static void VerifyRemoteGuardAndMisconfigurations()
    {
        // Reject embedded credentials, query strings, and fragments in OTLP endpoint URLs
        foreach (var unsafeEndpoint in new[]
        {
            "http://user:pass@127.0.0.1:4317",
            "http://127.0.0.1:4317/?token=sk-synthetic-secret-token",
            "http://127.0.0.1:4317/#secret"
        })
        {
            Expect<InvalidOperationException>(() =>
                new ServiceCollection().AddFamilyTreeObservability(BuildConfig(new()
                {
                    ["FAMILYTREE_OTLP_ENABLED"] = "true",
                    ["OTEL_EXPORTER_OTLP_ENDPOINT"] = unsafeEndpoint
                })), $"unsafe endpoint rejected: {unsafeEndpoint}");
        }

        // Reject unsupported OTLP protocol
        Expect<InvalidOperationException>(() =>
            new ServiceCollection().AddFamilyTreeObservability(BuildConfig(new()
            {
                ["FAMILYTREE_OTLP_ENABLED"] = "true",
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:4317",
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "udp"
            })), "unsupported protocol rejected");

        // Reject disabled scrubber on both loopback and remote
        foreach (var endpoint in new[] { "http://127.0.0.1:4317", "https://collector.example" })
        {
            Expect<InvalidOperationException>(() =>
                new ServiceCollection().AddFamilyTreeObservability(BuildConfig(new()
                {
                    ["FAMILYTREE_OTLP_ENABLED"] = "true",
                    ["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint,
                    ["FAMILYTREE_REMOTE_OTLP_APPROVED"] = "true",
                    ["FAMILYTREE_OTLP_SCRUBBER_ENABLED"] = "false"
                })), $"disabled scrubber rejected for {endpoint}");
        }

        // Remote OTLP without TLS rejected even when owner approval is true
        Expect<InvalidOperationException>(() =>
            new ServiceCollection().AddFamilyTreeObservability(BuildConfig(new()
            {
                ["FAMILYTREE_OTLP_ENABLED"] = "true",
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://collector.example:4317",
                ["FAMILYTREE_REMOTE_OTLP_APPROVED"] = "true"
            })), "plaintext HTTP remote OTLP rejected even with approval");

        // Remote OTLP sampling ratio bounds
        foreach (var badRatio in new[] { "0", "-0.1", "0.5", "1.0", "NaN", "Infinity", "bad" })
        {
            Expect<InvalidOperationException>(() =>
                new ServiceCollection().AddFamilyTreeObservability(BuildConfig(new()
                {
                    ["FAMILYTREE_OTLP_ENABLED"] = "true",
                    ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "https://collector.example",
                    ["FAMILYTREE_REMOTE_OTLP_APPROVED"] = "true",
                    ["FAMILYTREE_OTLP_SAMPLING_RATIO"] = badRatio
                })), $"remote sampling ratio rejected: {badRatio}");
        }

        // Loopback sampling ratio bounds
        Expect<InvalidOperationException>(() =>
            new ServiceCollection().AddFamilyTreeObservability(BuildConfig(new()
            {
                ["FAMILYTREE_OTLP_ENABLED"] = "true",
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:4317",
                ["FAMILYTREE_OTLP_SAMPLING_RATIO"] = "1.1"
            })), "loopback sampling ratio > 1 rejected");

        var validLoopbackSampled = new ServiceCollection();
        validLoopbackSampled.AddFamilyTreeObservability(BuildConfig(new()
        {
            ["FAMILYTREE_OTLP_ENABLED"] = "true",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:4317",
            ["FAMILYTREE_OTLP_SAMPLING_RATIO"] = "0.5",
            ["FAMILYTREE_OTLP_SCRUBBER_ENABLED"] = "true"
        }));
        Check(validLoopbackSampled.Count > 0, "bounded loopback sampling accepted");

        var validRemote = new ServiceCollection();
        validRemote.AddFamilyTreeObservability(BuildConfig(new()
        {
            ["FAMILYTREE_OTLP_ENABLED"] = "true",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "https://collector.example",
            ["FAMILYTREE_REMOTE_OTLP_APPROVED"] = "true",
            ["FAMILYTREE_OTLP_SAMPLING_RATIO"] = "0.2",
            ["FAMILYTREE_OTLP_SCRUBBER_ENABLED"] = "true"
        }));
        Check(validRemote.Count > 0, "approved TLS remote OTLP with bounded sampling and scrubber accepted");
    }

    private static void VerifyUnreachableLoopbackCollectorsFailSafely()
    {
        var closedPort = ReserveClosedLoopbackPort();
        foreach (var protocol in new[] { "http/protobuf", "grpc" })
        {
            var services = new ServiceCollection();
            services.AddFamilyTreeObservability(BuildConfig(new()
            {
                ["FAMILYTREE_OTLP_ENABLED"] = "true",
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = $"http://127.0.0.1:{closedPort}",
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocol
            }));
            using var provider = services.BuildServiceProvider();
            var tracerProvider = provider.GetRequiredService<TracerProvider>();
            var meterProvider = provider.GetRequiredService<MeterProvider>();

            using (var span = FamilyTelemetry.StartWorkflow(FamilyWorkload.GraphTraversal))
            {
                FamilyTelemetry.CompleteWorkflowSpan(span, FamilyOutcome.Allowed);
            }
            FamilyTelemetry.RecordAuthorizationDecision(true, TimeSpan.FromMilliseconds(1));
            FamilyTelemetry.RecordAiRequest(FamilyOutcome.Allowed, TimeSpan.FromMilliseconds(2), 5);

            // Flushing against an unreachable collector must fail safely without throwing.
            _ = tracerProvider.ForceFlush(1000);
            _ = meterProvider.ForceFlush(1000);
        }
    }

    private static int ReserveClosedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static string FormatTags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var parts = new string[tags.Length];
        for (var i = 0; i < tags.Length; i++)
            parts[i] = $"{tags[i].Key}:{tags[i].Value}";
        return string.Join("|", parts);
    }

    private static void AssertNoSensitiveData(string text, IEnumerable<string> ids, string surface)
    {
        foreach (var marker in ForbiddenMarkers)
            Check(!text.Contains(marker, StringComparison.OrdinalIgnoreCase),
                $"forbidden marker '{marker}' leaked in {surface}");
        foreach (var id in ids)
            Check(!text.Contains(id, StringComparison.OrdinalIgnoreCase),
                $"identifier leaked in {surface}");
    }

    private static void Check([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Expect<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(message);
    }

    private sealed class CapturingActivityProcessor(List<Activity> observed) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data) => observed.Add(data);
    }

    private sealed class StubAuthorization(Guid visiblePersonId) : IFamilyAuthorization
    {
        public Task<bool> CanSeePersonAsync(Guid viewerId, Guid personId, CancellationToken cancellationToken = default) =>
            Task.FromResult(personId == visiblePersonId);

        public Task<bool> CanSeeRelationshipAsync(Guid viewerId, Relationship relationship, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class AllowAllAuthorization : IFamilyAuthorization
    {
        public Task<bool> CanSeePersonAsync(Guid viewerId, Guid personId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> CanSeeRelationshipAsync(Guid viewerId, Relationship relationship, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class ThrowingAuthorization(Exception exception) : IFamilyAuthorization
    {
        public Task<bool> CanSeePersonAsync(Guid viewerId, Guid personId, CancellationToken cancellationToken = default) =>
            Task.FromException<bool>(exception);

        public Task<bool> CanSeeRelationshipAsync(Guid viewerId, Relationship relationship, CancellationToken cancellationToken = default) =>
            Task.FromException<bool>(exception);
    }

    private sealed class StubAiProvider(GeneratedSuggestion result) : IGenealogySuggestionProvider
    {
        public Task<GeneratedSuggestion> SuggestSyntheticAsync(SyntheticSuggestionInput input, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class ThrowingAiProvider(Exception exception) : IGenealogySuggestionProvider
    {
        public Task<GeneratedSuggestion> SuggestSyntheticAsync(SyntheticSuggestionInput input, CancellationToken cancellationToken = default) =>
            Task.FromException<GeneratedSuggestion>(exception);
    }
}
