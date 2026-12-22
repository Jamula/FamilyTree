using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FamilyTree.Api;
using FamilyTree.ServiceDefaults;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using FamilyTree.SyntheticDemo;
using FamilyTree.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

internal static class WebPrivateEditingAndCoverageAssertions
{
    private const string SessionCookie = "__Host-FamilyTreeSession=synthetic-verified-ticket";
    private const string Authority = "https://accounts.google.com";
    private static readonly Uri ApiUri = new("https://localhost:5043/");

    [ModuleInitializer]
    internal static void Run()
    {
        VerifySynchronousWebBoundaries();
    }

    internal static async Task RunAsync()
    {
        await VerifyMutationWorkflowTelemetryAsync();
        await VerifyPrivateWebEditingModerationClaimsAndReloadAsync();
        await VerifyLiveApiLoopbackIntegrationAsync();
        await VerifyApiClientBranchCoverageAsync();
        await VerifyPrivateRoutesValidationCoverageAsync();
        await VerifyAuxiliaryWebComponentCoverageAsync();
        Console.WriteLine("PASS private web editing, moderation, profile claims, reload persistence, accessibility, and coverage assertions");
    }

    private static void VerifySynchronousWebBoundaries()
    {
        Expect<ArgumentNullException>(() => PrivateTreeRoutes.Map(null!));
        var unavailWs = PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(false, [], false), "tok", Guid.NewGuid(), Guid.NewGuid(),
            null, null, 4, 4);
        Check(unavailWs.Contains("Return to sign-in", StringComparison.Ordinal),
            "unavailable workspace renders return link");
        var emptySearchWs = PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(true, [], true), "tok", Guid.NewGuid(), Guid.NewGuid(),
            "none", Array.Empty<AuthorizedPersonSummary>(), 4, 4);
        Check(emptySearchWs.Contains("No authorized people matched", StringComparison.Ordinal),
            "empty search results message rendered");
        Expect<InvalidOperationException>(() => PrivateTreeModeOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PrivateTreeModeOptions.EnabledSetting] = "true"
            }).Build()));
        var v4 = PrivateTreeModeOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PrivateTreeModeOptions.EnabledSetting] = "true",
                [PrivateTreeModeOptions.ApiBaseUrlSetting] = "https://127.0.0.1:5043"
            }).Build());
        Check(v4.Enabled && v4.ApiBaseUri!.Host == "127.0.0.1", "127.0.0.1 API URI accepted");
        Check(FictionalSvgTree.Render(null, new TreeOptions(), "/private", false)
            .Contains("No people available", StringComparison.Ordinal),
            "non-fictional empty SVG renders neutral message");
        var c = new Person(Guid.NewGuid(), "Fictional Very Long Display Name Over Twenty Two Chars");
        var orphan = Guid.NewGuid();
        var svg = FictionalSvgTree.Render(
            new PersonTreeProjection(c.Id, [new(c, 0)],
                [Relationship.Create(c.Id, orphan, RelationKind.Spouse)],
                [new InferredSiblingConnection(c.Id, orphan)]),
            new TreeOptions(), "/private", false, recenterLinks: false);
        Check(svg.Contains("…", StringComparison.Ordinal) &&
            !svg.Contains("Spouse connection", StringComparison.Ordinal),
            "SVG truncates long names and omits edges to non-visible nodes");
        Console.WriteLine("PASS synchronous private web rendering, SVG, and configuration boundaries");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class FailingStreamContent(Exception error) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new ThrowingStream(error));
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) =>
            Task.FromResult<Stream>(new ThrowingStream(error));

        private sealed class ThrowingStream(Exception err) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => 0;
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw err;
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
                ValueTask.FromException<int>(err);
            public override long Seek(long offset, SeekOrigin origin) => 0;
            public override void SetLength(long value) { }
            public override void Write(byte[] buffer, int offset, int count) { }
        }
    }

    private sealed class FakeEditingApiHandler : HttpMessageHandler
    {
        public string CapabilitiesJson { get; set; } = """
            {
              "membershipActions": ["invite", "accept", "approve", "revoke"],
              "mutationCapabilities": [
                "scoped-person-propose", "scoped-person-review", "scoped-person-quarantine", "scoped-person-undo",
                "scoped-relationship-propose", "scoped-relationship-review", "scoped-relationship-quarantine",
                "scoped-relationship-undo", "scoped-relationship-visibility"
              ],
              "profileClaimCapabilities": ["propose", "list-pending", "review", "withdraw", "audit"]
            }
            """;
        public bool Authenticated { get; set; } = true;
        public HttpStatusCode RegisterStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode MutationStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode ReviewStatus { get; set; } = HttpStatusCode.NoContent;
        public HttpStatusCode InboxStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode ClaimStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode TreeStatus { get; set; } = HttpStatusCode.OK;
        public bool IncludeEmptyInbox { get; set; }
        public List<string> Calls { get; } = [];

        public Guid FamilyId { get; } = Guid.NewGuid();
        public Guid BranchId { get; } = Guid.NewGuid();
        public Guid CenterId { get; } = Guid.NewGuid();
        public Guid ChildId { get; } = Guid.NewGuid();
        public Guid SocialId { get; } = Guid.NewGuid();
        public Guid SiblingId { get; } = Guid.NewGuid();
        public Guid ProposalId { get; } = Guid.NewGuid();
        public Guid PendingPersonId { get; } = Guid.NewGuid();
        public Guid RelProposalId { get; } = Guid.NewGuid();
        public Guid ClaimId { get; } = Guid.NewGuid();
        public Guid OwnClaimId { get; } = Guid.NewGuid();
        public Guid ViewerPrincipalId { get; } = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public Guid ClaimantPrincipalId { get; } = Guid.NewGuid();
        public Guid UnreadableRelProposalId { get; } = Guid.NewGuid();
        public Guid NextPeopleCursor { get; } = Guid.NewGuid();
        public Guid NextRelCursor { get; } = Guid.NewGuid();
        public Guid NextApprovedCursor { get; } = Guid.NewGuid();
        public bool IncludeNextCursors { get; set; }
        public bool IncludeOwnProposals { get; set; }
        public bool IncludeChild { get; set; } = true;
        public bool RemoveChildOnRelationshipReview { get; set; }
        public List<string> CallsWithQuery { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(request.Method + " " + path);
            CallsWithQuery.Add(request.Method + " " + request.RequestUri.PathAndQuery);
            if (path == "/auth/providers")
                return Task.FromResult(Json(HttpStatusCode.OK, """{"providers":["google","microsoft"]}"""));
            if (path == "/auth/session")
                return Task.FromResult(Authenticated
                    ? Json(HttpStatusCode.OK, """{"authenticated":true}""")
                    : Json(HttpStatusCode.Unauthorized, ""));
            if (path == "/api/v1/capabilities")
                return Task.FromResult(Json(HttpStatusCode.OK, CapabilitiesJson));
            if (path == "/api/v1/csrf")
            {
                var resp = Json(HttpStatusCode.OK, """{"requestToken":"api-csrf-token"}""");
                resp.Headers.TryAddWithoutValidation("Set-Cookie",
                    "__Host-FamilyTreeAntiforgery=api-csrf-cookie; Path=/; Secure; HttpOnly; SameSite=Strict");
                return Task.FromResult(resp);
            }
            if (path == "/api/v1/me")
                return Task.FromResult(RegisterStatus == HttpStatusCode.OK
                    ? Json(HttpStatusCode.OK, """{"principalId":"11111111-1111-1111-1111-111111111111"}""")
                    : Json(RegisterStatus, ""));

            var branch = $"/api/v1/families/{FamilyId:D}/branches/{BranchId:D}";
            if (path == branch + "/search")
                return Task.FromResult(Json(HttpStatusCode.OK, JsonSerializer.Serialize(new[]
                {
                    new AuthorizedPersonSummary(CenterId, "Synthetic Tree Center")
                })));
            if (path.StartsWith(branch + "/tree/", StringComparison.Ordinal))
            {
                if (TreeStatus != HttpStatusCode.OK)
                    return Task.FromResult(Json(TreeStatus, ""));
                var tree = new AuthorizedTreeProjection(CenterId,
                    [
                        new(CenterId, "Synthetic Tree Center", 0),
                        .. (IncludeChild ? new[] { new AuthorizedTreeNode(ChildId, "Synthetic Tree Child", 1) } : []),
                        new(SiblingId, "Synthetic Tree Sibling", 0),
                        new(SocialId, "Synthetic Tree Friend", 0)
                    ],
                    [
                        .. (IncludeChild ? new[] { new AuthorizedTreeEdge(Guid.NewGuid(), CenterId, ChildId, RelationKind.Parent) } : []),
                        new(Guid.NewGuid(), CenterId, SiblingId, RelationKind.Sibling),
                        new(Guid.NewGuid(), CenterId, SocialId, RelationKind.Friend)
                    ],
                    []);
                return Task.FromResult(Json(HttpStatusCode.OK, JsonSerializer.Serialize(tree)));
            }
            if (path == branch + "/people/proposals" && request.Method == HttpMethod.Post)
                return Task.FromResult(MutationStatus == HttpStatusCode.OK
                    ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { proposalId = ProposalId }))
                    : Json(MutationStatus, ""));
            if (path == branch + "/people/proposals" && request.Method == HttpMethod.Get)
            {
                if (InboxStatus != HttpStatusCode.OK)
                    return Task.FromResult(Json(InboxStatus, ""));
                var entries = IncludeEmptyInbox ? Array.Empty<object>() :
                [
                    new
                    {
                        proposalId = ProposalId,
                        branchId = BranchId,
                        submittedBy = IncludeOwnProposals ? ViewerPrincipalId : Guid.NewGuid(),
                        personId = PendingPersonId,
                        displayName = "Synthetic Pending Relative",
                        isLiving = false
                    }
                ];
                return Task.FromResult(Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    entries,
                    quarantineIds = Array.Empty<Guid>(),
                    nextCursor = IncludeNextCursors ? (Guid?)NextPeopleCursor : null
                })));
            }
            if (path.EndsWith("/people/proposals/" + ProposalId.ToString("D") + "/review", StringComparison.Ordinal) ||
                path.EndsWith("/people/proposals/" + ProposalId.ToString("D") + "/undo", StringComparison.Ordinal) ||
                path.EndsWith("/relationships/proposals/" + RelProposalId.ToString("D") + "/review", StringComparison.Ordinal) ||
                path.EndsWith("/relationships/proposals/" + RelProposalId.ToString("D") + "/undo", StringComparison.Ordinal))
            {
                if (RemoveChildOnRelationshipReview &&
                    path.EndsWith("/relationships/proposals/" + RelProposalId.ToString("D") + "/review",
                        StringComparison.Ordinal) && ReviewStatus == HttpStatusCode.NoContent)
                    IncludeChild = false;
                return Task.FromResult(StatusResponse(ReviewStatus));
            }

            if (path == branch + "/relationships/proposals" && request.Method == HttpMethod.Post)
                return Task.FromResult(MutationStatus == HttpStatusCode.OK
                    ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { proposalId = RelProposalId }))
                    : Json(MutationStatus, ""));
            if (path == branch + "/relationships/proposals" && request.Method == HttpMethod.Get)
            {
                if (InboxStatus != HttpStatusCode.OK)
                    return Task.FromResult(Json(InboxStatus, ""));
                var entries = IncludeEmptyInbox ? Array.Empty<object>() :
                [
                    new
                    {
                        proposalId = RelProposalId,
                        submittedBy = IncludeOwnProposals ? ViewerPrincipalId : Guid.NewGuid(),
                        provenance = new
                        {
                            relationshipId = Guid.NewGuid(),
                            familyId = FamilyId,
                            branchId = BranchId,
                            fromPersonId = CenterId,
                            toPersonId = ChildId,
                            kind = "Other",
                            label = "Godparent",
                            category = "Genealogical",
                            citation = "Synthetic Chronicle 1950",
                            startDate = (DateOnly?)new DateOnly(1950, 1, 1),
                            endDate = (DateOnly?)new DateOnly(1999, 12, 31)
                        },
                        contentUnreadable = false
                    },
                    new
                    {
                        proposalId = UnreadableRelProposalId,
                        submittedBy = IncludeOwnProposals ? ViewerPrincipalId : Guid.NewGuid(),
                        provenance = (object?)null,
                        contentUnreadable = true
                    }
                ];
                return Task.FromResult(Json(HttpStatusCode.OK,
                    JsonSerializer.Serialize(new
                    {
                        entries,
                        nextCursor = IncludeNextCursors ? (Guid?)NextRelCursor : null
                    })));
            }
            if (path == branch + "/relationships/approved" && request.Method == HttpMethod.Get)
            {
                if (InboxStatus != HttpStatusCode.OK)
                    return Task.FromResult(Json(InboxStatus, ""));
                var entries = IncludeEmptyInbox ? Array.Empty<object>() :
                [
                    new
                    {
                        proposalId = RelProposalId,
                        submittedBy = Guid.NewGuid(),
                        provenance = new
                        {
                            relationshipId = Guid.NewGuid(),
                            familyId = FamilyId,
                            branchId = BranchId,
                            fromPersonId = CenterId,
                            toPersonId = ChildId,
                            kind = "Parent",
                            label = (string?)null,
                            category = "Genealogical",
                            citation = "Synthetic Approved Ledger",
                            startDate = (DateOnly?)null,
                            endDate = (DateOnly?)null
                        },
                        contentUnreadable = false
                    },
                    new
                    {
                        proposalId = Guid.NewGuid(),
                        submittedBy = Guid.NewGuid(),
                        provenance = (object?)null,
                        contentUnreadable = true
                    }
                ];
                return Task.FromResult(Json(HttpStatusCode.OK,
                    JsonSerializer.Serialize(new
                    {
                        entries,
                        nextCursor = IncludeNextCursors ? (Guid?)NextApprovedCursor : null
                    })));
            }

            var claimsPath = $"/api/v1/families/{FamilyId:D}/profile-claims";
            if (path == claimsPath && request.Method == HttpMethod.Post)
                return Task.FromResult(ClaimStatus == HttpStatusCode.OK
                    ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        id = ClaimId, familyId = FamilyId, branchId = BranchId,
                        personId = CenterId, principalId = ClaimantPrincipalId,
                        state = "Pending", reviewedBy = (Guid?)null
                    }))
                    : Json(ClaimStatus, ""));
            if (path == claimsPath && request.Method == HttpMethod.Get)
            {
                if (InboxStatus != HttpStatusCode.OK)
                    return Task.FromResult(Json(InboxStatus, ""));
                var claims = IncludeEmptyInbox ? Array.Empty<object>() :
                [
                    new
                    {
                        id = ClaimId, familyId = FamilyId, branchId = BranchId,
                        personId = CenterId, principalId = ClaimantPrincipalId,
                        state = "Pending", reviewedBy = (Guid?)null
                    },
                    new
                    {
                        id = OwnClaimId, familyId = FamilyId, branchId = BranchId,
                        personId = ChildId, principalId = ViewerPrincipalId,
                        state = "Pending", reviewedBy = (Guid?)null
                    }
                ];
                return Task.FromResult(Json(HttpStatusCode.OK,
                    JsonSerializer.Serialize(new
                    {
                        claims,
                        nextCursor = IncludeNextCursors ? "synthetic-claim-cursor-2" : null
                    })));
            }
            if (path == $"{claimsPath}/{ClaimId:D}/review" || path == $"{claimsPath}/{ClaimId:D}/withdraw")
                return Task.FromResult(ClaimStatus == HttpStatusCode.OK
                    ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        id = ClaimId, familyId = FamilyId, branchId = BranchId,
                        personId = CenterId, principalId = Guid.NewGuid(),
                        state = path.EndsWith("/withdraw", StringComparison.Ordinal) ? "Withdrawn" : "Approved",
                        reviewedBy = (Guid?)Guid.NewGuid()
                    }))
                    : Json(ClaimStatus, ""));

            return Task.FromResult(Json(HttpStatusCode.NotFound, ""));
        }
    }

    private static async Task VerifyMutationWorkflowTelemetryAsync()
    {
        const string secret = "synthetic-secret-label-9f3c1a";
        var tags = new List<string>();
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == FamilyTelemetry.SourceName)
                listener.EnableMeasurementEvents(instrument);
        };
        metrics.SetMeasurementEventCallback<long>((instrument, _, recorded, _) =>
        {
            lock (tags)
            {
                if (recorded.Length == 0)
                    tags.Add(instrument.Name);
                else
                {
                    var joined = instrument.Name;
                    foreach (var tag in recorded)
                        joined += "|" + tag.Key + "=" + tag.Value;
                    tags.Add(joined);
                }
            }
        });
        metrics.Start();
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == FamilyTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (tags)
                    foreach (var tag in activity.TagObjects)
                        tags.Add("span|" + tag.Key + "=" + tag.Value);
            }
        };
        ActivitySource.AddActivityListener(activities);

        var allowed = await PrivateApiMutationEndpoints.ExecuteAuthorizationAsync(
            () => Task.FromResult<IResult>(Results.NoContent()));
        Check(allowed is IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent },
            "authorization success remains no content");
        var denied = await PrivateApiMutationEndpoints.ExecuteAuthorizationAsync(
            () => Task.FromResult<IResult>(Results.StatusCode(StatusCodes.Status404NotFound)));
        Check(denied is IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound },
            "authorization rejection remains not found");
        await ExpectAsync<UnauthorizedAccessException>(() =>
            PrivateApiMutationEndpoints.ExecuteAuthorizationAsync(() =>
                Task.FromException<IResult>(new UnauthorizedAccessException(secret))));
        string[] authorizationTags;
        lock (tags)
            authorizationTags = tags.ToArray();
        await ExpectAsync<InvalidOperationException>(() =>
            PrivateApiMutationEndpoints.ExecuteAuthorizationAsync(() =>
                Task.FromException<IResult>(new InvalidOperationException(secret))));
        lock (tags)
        {
            var added = tags.Skip(authorizationTags.Length).ToArray();
            Check(tags.Take(authorizationTags.Length).SequenceEqual(authorizationTags) &&
                added.Length == 1 &&
                added[0] == "familytree.authorization.decisions|familytree.outcome=denied" &&
                added.All(tag => !tag.StartsWith("familytree.workflow.operations|", StringComparison.Ordinal) &&
                    !tag.StartsWith("span|", StringComparison.Ordinal)),
                "unexpected permission failures record one denied decision and no second authorization workflow");
        }
        Check(PrivateApiEndpoints.ClassifyRegisteredWriteException(
                new UnauthorizedAccessException(secret)) == FamilyOutcome.Denied &&
            PrivateApiEndpoints.ClassifyRegisteredWriteException(
                new InvalidOperationException(secret)) == FamilyOutcome.Failed,
            "registered writes keep denial for unauthorized callers and failure for storage exceptions");

        var approved = await PrivateApiMutationEndpoints.ExecuteModerationAsync(() =>
            Task.FromResult((Results.NoContent(), ModerationOutcome.Approved, 1L)));
        Check(approved is IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent },
            "approved review remains no content");
        await PrivateApiMutationEndpoints.ExecuteModerationAsync(() =>
            Task.FromResult((Results.NoContent(), ModerationOutcome.Rejected, 1L)));
        await PrivateApiMutationEndpoints.ExecuteModerationAsync(() =>
            Task.FromResult((Results.NoContent(), ModerationOutcome.Reverted, 1L)));
        var malformed = await PrivateApiMutationEndpoints.ExecuteModerationAsync(() =>
            Task.FromResult((Results.StatusCode(StatusCodes.Status404NotFound), ModerationOutcome.Denied, 0L)));
        Check(malformed is IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound },
            "malformed review remains not found");
        await ExpectAsync<UnauthorizedAccessException>(() =>
            PrivateApiMutationEndpoints.ExecuteModerationAsync(() =>
                Task.FromException<(IResult, ModerationOutcome, long)>(
                    new UnauthorizedAccessException(secret))));
        await ExpectAsync<InvalidDataException>(() =>
            PrivateApiMutationEndpoints.ExecuteModerationAsync(() =>
                Task.FromException<(IResult, ModerationOutcome, long)>(
                    new InvalidDataException(secret))));

        metrics.RecordObservableInstruments();
        string[] recorded;
        lock (tags)
            recorded = tags.ToArray();
        Check(authorizationTags.Any(tag => tag.StartsWith("familytree.authorization.decisions|", StringComparison.Ordinal) &&
                tag.Contains("familytree.outcome=allowed", StringComparison.Ordinal)) &&
            authorizationTags.Any(tag => tag.StartsWith("familytree.authorization.decisions|", StringComparison.Ordinal) &&
                tag.Contains("familytree.outcome=denied", StringComparison.Ordinal)) &&
            authorizationTags.All(tag => !tag.StartsWith("familytree.workflow.operations|", StringComparison.Ordinal)) &&
            recorded.Any(tag => tag.Contains("familytree.outcome=allowed", StringComparison.Ordinal)) &&
            recorded.Any(tag => tag.Contains("familytree.outcome=denied", StringComparison.Ordinal)) &&
            recorded.Any(tag => tag.Contains("familytree.outcome=failed", StringComparison.Ordinal)) &&
            recorded.Any(tag => tag.StartsWith("span|", StringComparison.Ordinal) &&
                tag.Contains("familytree.moderation_outcome=approved", StringComparison.Ordinal)) &&
            recorded.Any(tag => tag.StartsWith("span|", StringComparison.Ordinal) &&
                tag.Contains("familytree.moderation_outcome=rejected", StringComparison.Ordinal)) &&
            recorded.Any(tag => tag.StartsWith("span|", StringComparison.Ordinal) &&
                tag.Contains("familytree.moderation_outcome=reverted", StringComparison.Ordinal)) &&
            recorded.Any(tag => tag.StartsWith("span|", StringComparison.Ordinal) &&
                tag.Contains("familytree.moderation_outcome=denied", StringComparison.Ordinal)) &&
            recorded.Any(tag => tag.StartsWith("span|", StringComparison.Ordinal) &&
                tag.Contains("familytree.moderation_outcome=failed", StringComparison.Ordinal)) &&
            recorded.Contains("familytree.moderation.audit_events"),
            "mutation permission, visibility, review, quarantine, and undo emit bounded workflow labels");
        Check(recorded.All(tag => !tag.Contains(secret, StringComparison.Ordinal) &&
            !tag.Contains("00000000-0000-0000-0000", StringComparison.Ordinal)),
            "mutation telemetry contains no identifiers or exception text");
    }

    private static async Task VerifyPrivateWebEditingModerationClaimsAndReloadAsync()
    {
        var handler = new FakeEditingApiHandler();
        using var apiHttpClient = new HttpClient(handler);
        await using var app = await BuildWebAppAsync(apiHttpClient, new PrivateTreeModeOptions(true, ApiUri));
        using var client = app.GetTestClient();

        using var initial = await GetAsync(client, "/private", SessionCookie);
        var antiCookie = ExtractCookie(initial, "FamilyTreeWebAntiforgery");
        var token = ExtractToken(await initial.Content.ReadAsStringAsync());

        var baseScope = new Dictionary<string, string>
        {
            ["familyId"] = handler.FamilyId.ToString("D"),
            ["branchId"] = handler.BranchId.ToString("D"),
            ["above"] = "4",
            ["below"] = "4"
        };

        // 1. Open workspace: verify capability-gated sections, ARIA live regions, skip links, >=44px touch targets
        using (var opened = await PostFormAsync(client, Merge(baseScope, new() { ["action"] = "open" }),
            token, antiCookie, SessionCookie))
        {
            var html = await opened.Content.ReadAsStringAsync();
            Check(opened.StatusCode == HttpStatusCode.OK &&
                html.Contains("Skip to main content", StringComparison.Ordinal) &&
                html.Contains("min-height:44px;min-width:44px", StringComparison.Ordinal) &&
                html.Contains("aria-live='polite' aria-atomic='true'", StringComparison.Ordinal) &&
                html.Contains("Propose genealogy edits", StringComparison.Ordinal) &&
                html.Contains("Moderation inbox", StringComparison.Ordinal) &&
                html.Contains("Profile claims", StringComparison.Ordinal) &&
                html.Contains("Social connections", StringComparison.Ordinal),
                "enabled capabilities render editing, moderation, profile claim, and accessible controls");
        }

        // 2. Tree with depth 8, social=true, explicit sibling edge, and reload persistence via view cookie
        using var treeResp = await PostFormAsync(client, Merge(baseScope, new()
        {
            ["action"] = "tree",
            ["centerId"] = handler.CenterId.ToString("D"),
            ["above"] = "8",
            ["below"] = "0",
            ["spouses"] = "true",
            ["siblings"] = "true",
            ["social"] = "true"
        }), token, antiCookie, SessionCookie);
        var treeHtml = await treeResp.Content.ReadAsStringAsync();
        var viewCookie = ExtractCookie(treeResp, "FamilyTreePrivateView");
        Check(treeResp.StatusCode == HttpStatusCode.OK &&
            treeHtml.Contains("Synthetic Tree Center", StringComparison.Ordinal) &&
            treeHtml.Contains("Synthetic Tree Friend", StringComparison.Ordinal) &&
            treeHtml.Contains("Synthetic Tree Sibling", StringComparison.Ordinal) &&
            !treeHtml.Contains("Synthetic Tree Child", StringComparison.Ordinal) &&
            treeHtml.Contains("Skip to visible people", StringComparison.Ordinal) &&
            treeHtml.Contains("id='tree-spouses'", StringComparison.Ordinal) &&
            treeHtml.Contains("<option value='8' selected>8</option>", StringComparison.Ordinal) &&
            treeHtml.Contains("Requested depths up to 8 generations were forwarded to the API", StringComparison.Ordinal) &&
            handler.CallsWithQuery.Any(c => c.Contains("?above=8&below=0&spouses=true&siblings=true&social=true", StringComparison.Ordinal)) &&
            !string.IsNullOrEmpty(viewCookie) &&
            !viewCookie.Contains(handler.FamilyId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
            !viewCookie.Contains(handler.CenterId.ToString("D"), StringComparison.OrdinalIgnoreCase),
            "tree navigation forwards depths 0-8 and toggles to API, uses unique IDs, and sets an opaque protected view cookie");

        // Reload GET /private with view cookie -> center & toggles survive reload!
        using (var reloaded = await GetAsync(client, "/private", SessionCookie + "; " + viewCookie))
        {
            var reloadHtml = await reloaded.Content.ReadAsStringAsync();
            Check(reloaded.StatusCode == HttpStatusCode.OK &&
                reloadHtml.Contains("Synthetic Tree Center", StringComparison.Ordinal) &&
                reloadHtml.Contains("Synthetic Tree Friend", StringComparison.Ordinal) &&
                reloadHtml.Contains("<option value='8' selected>8</option>", StringComparison.Ordinal) &&
                reloadHtml.Contains("id='current-center' tabindex='-1' autofocus", StringComparison.Ordinal),
                "selected center and depth/toggle state survive GET /private reload");
        }

        using (var searched = await PostFormAsync(client, Merge(baseScope, new()
        {
            ["action"] = "search", ["query"] = "Synthetic",
            ["above"] = "8", ["below"] = "0", ["social"] = "true"
        }), token, antiCookie, SessionCookie + "; " + viewCookie))
        {
            var html = await searched.Content.ReadAsStringAsync();
            Check(html.Contains("Authorized search results", StringComparison.Ordinal) &&
                html.Contains("id='current-center'", StringComparison.Ordinal) &&
                html.Contains("Synthetic Tree Friend", StringComparison.Ordinal) &&
                html.Contains("value='Synthetic'", StringComparison.Ordinal) &&
                !html.Contains("id='current-center' tabindex='-1' autofocus", StringComparison.Ordinal) &&
                Regex.Matches(html, "name='query'").Count == 1,
                "search retains the reauthorized tree and selected settings while rendering one search control");
        }

        using (var proposed = await PostFormAsync(client, Merge(baseScope, new()
        {
            ["action"] = "propose-person", ["displayName"] = "Synthetic New Member",
            ["above"] = "8", ["below"] = "0", ["social"] = "true"
        }), token, antiCookie, SessionCookie + "; " + viewCookie))
        {
            var html = await proposed.Content.ReadAsStringAsync();
            Check(html.Contains("Person proposal submitted for review.", StringComparison.Ordinal) &&
                html.Contains("id='current-center'", StringComparison.Ordinal) &&
                html.Contains("Synthetic Tree Friend", StringComparison.Ordinal) &&
                html.Contains("aria-atomic='true' tabindex='-1' autofocus>Person proposal submitted",
                    StringComparison.Ordinal) &&
                !html.Contains("id='current-center' tabindex='-1' autofocus", StringComparison.Ordinal),
                "editing feedback retains the reauthorized tree and receives focus instead of moving to the center");
        }

        handler.RemoveChildOnRelationshipReview = true;
        using (var reviewed = await PostFormAsync(client, Merge(baseScope, new()
        {
            ["action"] = "review-relationship", ["proposalId"] = handler.RelProposalId.ToString("D"),
            ["decision"] = "approve"
        }), token, antiCookie, SessionCookie + "; " + viewCookie))
        {
            var html = await reviewed.Content.ReadAsStringAsync();
            Check(html.Contains("Relationship proposal decision recorded.", StringComparison.Ordinal) &&
                html.Contains("id='current-center'", StringComparison.Ordinal) &&
                !html.Contains("Synthetic Tree Child", StringComparison.Ordinal),
                "moderation re-reads the selected tree after the API mutation rather than showing stale nodes");
        }
        handler.RemoveChildOnRelationshipReview = false;
        handler.IncludeChild = true;

        // Cross-session replay of view cookie fails closed!
        using (var crossSession = await GetAsync(client, "/private",
            "__Host-FamilyTreeSession=different-verified-ticket; " + viewCookie))
        {
            var crossHtml = await crossSession.Content.ReadAsStringAsync();
            Check(crossSession.StatusCode == HttpStatusCode.OK &&
                !crossHtml.Contains("Synthetic Tree Center", StringComparison.Ordinal) &&
                crossHtml.Contains("Select family and branch", StringComparison.Ordinal),
                "view cookie bound to a different session is rejected fail-closed");
        }

        // Reload when access revoked -> clears view cookie and hides private data
        handler.TreeStatus = HttpStatusCode.NotFound;
        using (var revokedReload = await GetAsync(client, "/private", SessionCookie + "; " + viewCookie))
        {
            var revokedHtml = await revokedReload.Content.ReadAsStringAsync();
            Check(revokedReload.StatusCode == HttpStatusCode.OK &&
                !revokedHtml.Contains("Synthetic Tree Center", StringComparison.Ordinal) &&
                revokedReload.Headers.TryGetValues("Set-Cookie", out var setCookies) &&
                setCookies.Any(c => c.Contains("FamilyTreePrivateView=;", StringComparison.Ordinal)),
                "revoked reload clears view cookie and discloses zero private data");
        }
        handler.TreeStatus = HttpStatusCode.OK;

        // Reload with malformed view cookie -> safely ignored
        using (var malformedReload = await GetAsync(client, "/private",
            SessionCookie + "; FamilyTreePrivateView=corrupted|data"))
        {
            var html = await malformedReload.Content.ReadAsStringAsync();
            Check(malformedReload.StatusCode == HttpStatusCode.OK &&
                html.Contains("Select family and branch", StringComparison.Ordinal),
                "malformed view cookie falls back safely without errors");
        }

        // Reload when registration fails -> clears view cookie
        handler.RegisterStatus = HttpStatusCode.NotFound;
        using (var unregReload = await GetAsync(client, "/private", SessionCookie + "; " + viewCookie))
            Check(!((await unregReload.Content.ReadAsStringAsync()).Contains("Synthetic Tree Center",
                StringComparison.Ordinal)), "unregistered reload fails closed");
        handler.RegisterStatus = HttpStatusCode.OK;

        // Open clears view cookie when present
        using (var reopen = await PostFormAsync(client, Merge(baseScope, new() { ["action"] = "open" }),
            token, antiCookie, SessionCookie + "; " + viewCookie))
            Check(reopen.Headers.TryGetValues("Set-Cookie", out var sc) &&
                sc.Any(c => c.Contains("FamilyTreePrivateView=;", StringComparison.Ordinal)),
                "opening new scope clears prior view cookie");

        // 3. Person & relationship proposals + moderation inbox + approve/reject/undo + profile claims
        using (var propPerson = await PostFormAsync(client, Merge(baseScope, new()
        {
            ["action"] = "propose-person",
            ["displayName"] = "Synthetic New Member",
            ["isLiving"] = "false"
        }), token, antiCookie, SessionCookie))
        {
            var html = await propPerson.Content.ReadAsStringAsync();
            Check(html.Contains("Person proposal submitted for review.", StringComparison.Ordinal) &&
                html.Contains(handler.ProposalId.ToString("D"), StringComparison.Ordinal),
                "person proposal submits to live API route and surfaces proposal ID");
        }

        using (var propRel = await PostFormAsync(client, Merge(baseScope, new()
        {
            ["action"] = "propose-relationship",
            ["fromPersonId"] = handler.CenterId.ToString("D"),
            ["toPersonId"] = handler.ChildId.ToString("D"),
            ["relationKind"] = "Other",
            ["associationCategory"] = "Social",
            ["citation"] = "Synthetic Diary 1972",
            ["relationLabel"] = "Godparent",
            ["startDate"] = "1972-05-01",
            ["endDate"] = "1999-12-31"
        }), token, antiCookie, SessionCookie))
        {
            var html = await propRel.Content.ReadAsStringAsync();
            Check(html.Contains("Relationship proposal submitted for review.", StringComparison.Ordinal) &&
                html.Contains(handler.RelProposalId.ToString("D"), StringComparison.Ordinal),
                "relationship proposal submits custom Other relationship with dates and citation");
        }

        handler.IncludeNextCursors = true;
        using (var inboxResp = await PostFormAsync(client, Merge(baseScope, new() { ["action"] = "load-inbox" }),
            token, antiCookie, SessionCookie))
        {
            var html = await inboxResp.Content.ReadAsStringAsync();
            Check(html.Contains("Moderation inbox updated.", StringComparison.Ordinal) &&
                html.Contains("Synthetic Pending Relative", StringComparison.Ordinal) &&
                html.Contains(handler.PendingPersonId.ToString("D"), StringComparison.Ordinal) &&
                html.Contains("Living status: Historical / deceased", StringComparison.Ordinal) &&
                html.Contains($"name='proposalId' value='{handler.ProposalId:D}'><input type='hidden' name='decision'",
                    StringComparison.Ordinal) &&
                html.Contains("Synthetic Chronicle 1950", StringComparison.Ordinal) &&
                html.Contains("[Godparent]", StringComparison.Ordinal) &&
                html.Contains("(1950-01-01 to 1999-12-31)", StringComparison.Ordinal) &&
                html.Contains($"<code>{handler.CenterId:D}</code> to <code>{handler.ChildId:D}</code>", StringComparison.Ordinal) &&
                html.Contains("Unreadable proposal content", StringComparison.Ordinal) &&
                html.Contains("Requires quarantine", StringComparison.Ordinal) &&
                !html.Contains($"name='proposalId' value='{handler.UnreadableRelProposalId:D}'", StringComparison.Ordinal) &&
                html.Contains("Synthetic Approved Ledger", StringComparison.Ordinal) &&
                html.Contains(handler.ClaimId.ToString("D"), StringComparison.Ordinal) &&
                html.Contains(handler.BranchId.ToString("D"), StringComparison.Ordinal) &&
                html.Contains(handler.ClaimantPrincipalId.ToString("D"), StringComparison.Ordinal) &&
                !html.Contains($"name='action' value='withdraw-claim'/><input type='hidden' name='claimId' value='{handler.ClaimId:D}'", StringComparison.Ordinal) &&
                html.Contains($"name='claimId' value='{handler.OwnClaimId:D}'><button type='submit'>Withdraw</button>", StringComparison.Ordinal) &&
                !html.Contains($"name='claimId' value='{handler.OwnClaimId:D}'><input type='hidden' name='decision'", StringComparison.Ordinal) &&
                html.Contains("Next page of person proposals", StringComparison.Ordinal) &&
                html.Contains("Next page of relationship proposals", StringComparison.Ordinal) &&
                html.Contains("Next page of approved relationships", StringComparison.Ordinal) &&
                html.Contains("Next page of profile claims", StringComparison.Ordinal),
                "moderation inbox renders provenance, suppresses review on unreadable rows, scopes withdraw to own claim, and renders next-page controls");
        }
        handler.IncludeOwnProposals = true;
        using (var ownInbox = await PostFormAsync(client, Merge(baseScope, new() { ["action"] = "load-inbox" }),
            token, antiCookie, SessionCookie))
        {
            var html = await ownInbox.Content.ReadAsStringAsync();
            Check(Regex.Matches(html, "Your proposal; independent review required.").Count == 2 &&
                html.Contains("Requires quarantine", StringComparison.Ordinal) &&
                !html.Contains($"name='proposalId' value='{handler.ProposalId:D}'><input type='hidden' name='decision'",
                    StringComparison.Ordinal) &&
                !html.Contains($"name='proposalId' value='{handler.RelProposalId:D}'><input type='hidden' name='decision'",
                    StringComparison.Ordinal),
                "inbox suppresses inline review actions for the viewer's own person and relationship proposals");
        }
        handler.IncludeOwnProposals = false;
        using (var pagedInbox = await PostFormAsync(client, Merge(baseScope, new()
        {
            ["action"] = "load-inbox",
            ["peopleAfter"] = handler.NextPeopleCursor.ToString("D"),
            ["relAfter"] = handler.NextRelCursor.ToString("D"),
            ["approvedAfter"] = handler.NextApprovedCursor.ToString("D"),
            ["claimsCursor"] = "synthetic-claim-cursor-2"
        }), token, antiCookie, SessionCookie))
        {
            Check(pagedInbox.StatusCode == HttpStatusCode.OK &&
                handler.CallsWithQuery.Any(c => c.Contains($"/people/proposals?after={handler.NextPeopleCursor:D}", StringComparison.Ordinal)) &&
                handler.CallsWithQuery.Any(c => c.Contains($"/relationships/proposals?after={handler.NextRelCursor:D}", StringComparison.Ordinal)) &&
                handler.CallsWithQuery.Any(c => c.Contains($"/relationships/approved?after={handler.NextApprovedCursor:D}", StringComparison.Ordinal)) &&
                handler.CallsWithQuery.Any(c => c.Contains("/profile-claims?cursor=synthetic-claim-cursor-2", StringComparison.Ordinal)),
                "inbox pagination forwards all cursors to the live API routes");
        }

        // Empty page with non-null nextCursor still renders pagination controls!
        handler.IncludeEmptyInbox = true;
        using (var emptyWithCursor = await PostFormAsync(client, Merge(baseScope, new() { ["action"] = "load-inbox" }),
            token, antiCookie, SessionCookie))
        {
            var html = await emptyWithCursor.Content.ReadAsStringAsync();
            Check(html.Contains("No pending person proposals.", StringComparison.Ordinal) &&
                html.Contains("Next page of person proposals", StringComparison.Ordinal) &&
                html.Contains("Next page of relationship proposals", StringComparison.Ordinal) &&
                html.Contains("Next page of approved relationships", StringComparison.Ordinal) &&
                html.Contains("Next page of profile claims", StringComparison.Ordinal),
                "empty inbox page with non-null cursor still exposes next-page controls");
        }
        handler.IncludeNextCursors = false;

        // Empty inbox state & unavailable inbox state
        handler.IncludeEmptyInbox = true;
        using (var emptyInbox = await PostFormAsync(client, Merge(baseScope, new() { ["action"] = "load-inbox" }),
            token, antiCookie, SessionCookie))
        {
            var html = await emptyInbox.Content.ReadAsStringAsync();
            Check(html.Contains("No pending person proposals.", StringComparison.Ordinal) &&
                html.Contains("No pending relationship proposals.", StringComparison.Ordinal) &&
                html.Contains("No pending profile claims.", StringComparison.Ordinal),
                "empty inbox renders clean accessible empty states");
        }
        handler.IncludeEmptyInbox = false;

        handler.InboxStatus = HttpStatusCode.NotFound;
        using (var unavailInbox = await PostFormAsync(client, Merge(baseScope, new() { ["action"] = "load-inbox" }),
            token, antiCookie, SessionCookie))
            Check((await unavailInbox.Content.ReadAsStringAsync())
                .Contains("Moderation inbox unavailable.", StringComparison.Ordinal),
                "denied inbox endpoints render generic unavailable message");
        handler.InboxStatus = HttpStatusCode.OK;

        // Review/undo person & relationship + propose/review/withdraw profile claims
        var successActions = new (Dictionary<string, string> Extra, string Expected)[]
        {
            (new() { ["action"] = "review-person", ["proposalId"] = handler.ProposalId.ToString("D"), ["decision"] = "approve" },
                "Person proposal decision recorded."),
            (new() { ["action"] = "review-person", ["proposalId"] = handler.ProposalId.ToString("D"), ["decision"] = "reject" },
                "Person proposal decision recorded."),
            (new() { ["action"] = "undo-person", ["proposalId"] = handler.ProposalId.ToString("D") },
                "Person proposal undone."),
            (new() { ["action"] = "review-relationship", ["proposalId"] = handler.RelProposalId.ToString("D"), ["decision"] = "approve" },
                "Relationship proposal decision recorded."),
            (new() { ["action"] = "undo-relationship", ["proposalId"] = handler.RelProposalId.ToString("D") },
                "Relationship proposal undone."),
            (new() { ["action"] = "propose-claim", ["personId"] = handler.CenterId.ToString("D") },
                "Profile claim submitted."),
            (new() { ["action"] = "review-claim", ["claimId"] = handler.ClaimId.ToString("D"), ["decision"] = "approve" },
                "Profile claim decision recorded."),
            (new() { ["action"] = "withdraw-claim", ["claimId"] = handler.ClaimId.ToString("D") },
                "Profile claim withdrawn.")
        };
        foreach (var (extra, expected) in successActions)
        {
            using var resp = await PostFormAsync(client, Merge(baseScope, extra), token, antiCookie, SessionCookie);
            Check(resp.StatusCode == HttpStatusCode.OK &&
                (await resp.Content.ReadAsStringAsync()).Contains(expected, StringComparison.Ordinal),
                $"action {extra["action"]} reported expected outcome");
        }

        // Unregistered / denied outcomes fail closed identically for every action
        handler.RegisterStatus = HttpStatusCode.NotFound;
        foreach (var extra in new Dictionary<string, string>[]
        {
            new() { ["action"] = "propose-person", ["displayName"] = "X" },
            new() { ["action"] = "propose-relationship", ["fromPersonId"] = handler.CenterId.ToString("D"),
                ["toPersonId"] = handler.ChildId.ToString("D"), ["relationKind"] = "Parent",
                ["associationCategory"] = "Genealogical", ["citation"] = "Src" },
            new() { ["action"] = "load-inbox" },
            new() { ["action"] = "review-person", ["proposalId"] = handler.ProposalId.ToString("D"), ["decision"] = "approve" },
            new() { ["action"] = "undo-person", ["proposalId"] = handler.ProposalId.ToString("D") },
            new() { ["action"] = "review-relationship", ["proposalId"] = handler.RelProposalId.ToString("D"), ["decision"] = "reject" },
            new() { ["action"] = "undo-relationship", ["proposalId"] = handler.RelProposalId.ToString("D") },
            new() { ["action"] = "propose-claim", ["personId"] = handler.CenterId.ToString("D") },
            new() { ["action"] = "review-claim", ["claimId"] = handler.ClaimId.ToString("D"), ["decision"] = "reject" },
            new() { ["action"] = "withdraw-claim", ["claimId"] = handler.ClaimId.ToString("D") }
        })
        {
            using var resp = await PostFormAsync(client, Merge(baseScope, extra), token, antiCookie, SessionCookie);
            Check(resp.StatusCode == HttpStatusCode.OK &&
                (await resp.Content.ReadAsStringAsync()).Contains("unavailable.", StringComparison.Ordinal),
                $"unregistered {extra["action"]} fails closed");
        }
        handler.RegisterStatus = HttpStatusCode.OK;

        // 4. Fail-closed when capabilities are absent: zero broken controls AND zero mutation calls!
        handler.CapabilitiesJson = """{"privateApi":false,"membershipActions":[],"mutationCapabilities":[],"profileClaimCapabilities":[]}""";
        var callsBefore = handler.Calls.Count;
        using (var noCaps = await PostFormAsync(client, Merge(baseScope, new() { ["action"] = "open" }),
            token, antiCookie, SessionCookie))
        {
            var html = await noCaps.Content.ReadAsStringAsync();
            Check(!html.Contains("Propose genealogy edits", StringComparison.Ordinal) &&
                !html.Contains("Moderation inbox", StringComparison.Ordinal) &&
                !html.Contains("Profile claims", StringComparison.Ordinal) &&
                !html.Contains("Membership controls", StringComparison.Ordinal),
                "absent capabilities hide all mutation, moderation, claim, and membership controls");
        }
        foreach (var extra in new Dictionary<string, string>[]
        {
            new() { ["action"] = "propose-person", ["displayName"] = "X" },
            new() { ["action"] = "propose-relationship", ["fromPersonId"] = handler.CenterId.ToString("D"),
                ["toPersonId"] = handler.ChildId.ToString("D"), ["relationKind"] = "Parent",
                ["associationCategory"] = "Genealogical", ["citation"] = "Src" },
            new() { ["action"] = "load-inbox" },
            new() { ["action"] = "review-person", ["proposalId"] = handler.ProposalId.ToString("D"), ["decision"] = "approve" },
            new() { ["action"] = "undo-person", ["proposalId"] = handler.ProposalId.ToString("D") },
            new() { ["action"] = "review-relationship", ["proposalId"] = handler.RelProposalId.ToString("D"), ["decision"] = "approve" },
            new() { ["action"] = "undo-relationship", ["proposalId"] = handler.RelProposalId.ToString("D") },
            new() { ["action"] = "propose-claim", ["personId"] = handler.CenterId.ToString("D") },
            new() { ["action"] = "review-claim", ["claimId"] = handler.ClaimId.ToString("D"), ["decision"] = "approve" },
            new() { ["action"] = "withdraw-claim", ["claimId"] = handler.ClaimId.ToString("D") }
        })
        {
            using var resp = await PostFormAsync(client, Merge(baseScope, extra), token, antiCookie, SessionCookie);
            Check(resp.StatusCode == HttpStatusCode.OK &&
                (await resp.Content.ReadAsStringAsync()).Contains("unavailable.", StringComparison.Ordinal),
                $"missing capability blocks {extra["action"]} fail-closed");
        }
        Check(!handler.Calls.Skip(callsBefore).Any(c => c.StartsWith("POST ", StringComparison.Ordinal)),
            "zero API mutation calls made when capabilities are absent");

        // Unauthenticated reload clears view cookie
        handler.Authenticated = false;
        using (var unauthGet = await GetAsync(client, "/private", SessionCookie + "; " + viewCookie))
            Check(unauthGet.Headers.TryGetValues("Set-Cookie", out var sc) &&
                sc.Any(c => c.Contains("FamilyTreePrivateView=;", StringComparison.Ordinal)),
                "unauthenticated GET /private clears stale view cookie");
        await app.StopAsync();
    }

    private static async Task VerifyLiveApiLoopbackIntegrationAsync()
    {
        var directory = Path.Join(Path.GetTempPath(), "familytree-web-e2e-" + Guid.NewGuid().ToString("N"));
        PrivateApiComposition.EnsurePrivateDirectory(directory);
        var encryptionKey = RandomNumberGenerator.GetBytes(32);
        var identityKey = RandomNumberGenerator.GetBytes(32);
        var certPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var certPath = Path.Join(directory, "dp.pfx");
        var branchId = Guid.Parse("00000000-0000-0000-0000-000000000077");

        string certThumbprint;
        try
        {
            using (var rsa = RSA.Create(2048))
            {
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName("localhost");
                san.AddIpAddress(IPAddress.Loopback);
                var req = new CertificateRequest("CN=localhost", rsa,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(san.Build());
                using var cert = req.CreateSelfSigned(
                    DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
                certThumbprint = cert.Thumbprint;
                File.WriteAllBytes(certPath, cert.Export(X509ContentType.Pfx, certPassword));
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(certPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                if (OperatingSystem.IsWindows())
                    PrivateApiComposition.SetPrivateWindowsFilePermissions(certPath);
            }

            var apiBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development
            });
            apiBuilder.Configuration.Sources.Clear();
            apiBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FAMILYTREE_PRIVATE_API_ENABLED"] = "true",
                ["FAMILYTREE_PRIVATE_API_DATA_DIRECTORY"] = directory,
                ["FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE"] = certPath,
                ["FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE_PASSWORD"] = certPassword,
                ["FAMILYTREE_PRIVATE_API_ENCRYPTION_KEY"] = Convert.ToBase64String(encryptionKey),
                ["FAMILYTREE_PRIVATE_API_IDENTITY_KEY"] = Convert.ToBase64String(identityKey),
                ["FAMILYTREE_OIDC_GOOGLE_CLIENT_ID"] = "synthetic-client",
                ["FAMILYTREE_OIDC_GOOGLE_CLIENT_SECRET"] = "synthetic-secret",
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER"] = "google",
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER"] = Authority,
                ["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT"] = "web-e2e-owner"
            });
            apiBuilder.WebHost.UseKestrel(k =>
                k.Listen(IPAddress.Loopback, 0, lo => lo.UseHttps(certPath, certPassword)));

            await using var apiApp = ApiApplication.Build(apiBuilder);
            await apiApp.StartAsync();
            var rawAddress = apiApp.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var port = new Uri(rawAddress).Port;
            var apiBaseUri = new Uri($"https://127.0.0.1:{port}/");

            var ownerCookie = await IssueVerifiedCookieAsync(apiApp, "web-e2e-owner");
            var authorCookie = await IssueVerifiedCookieAsync(apiApp, "web-e2e-author");

            var store = apiApp.Services.GetRequiredService<SqliteFamilyStore>();
            var grants = apiApp.Services.GetRequiredService<SqliteGraphGrantStore>();
            var registry = apiApp.Services.GetRequiredService<SqlitePrincipalRegistry>();

            var ownerId = registry.EnrollVerifiedSubject("google", Authority, "web-e2e-owner");
            var authorId = registry.EnrollVerifiedSubject("google", Authority, "web-e2e-author");
            var familyId = store.CreateFamilyForBootstrapOwner(ownerId);
            var now = DateTimeOffset.UtcNow;
            var invId = store.IssueInvitation(familyId, ownerId, authorId, now.AddDays(7), now);
            store.AcceptInvitation(familyId, authorId, invId, now);
            store.ApproveMember(familyId, ownerId, authorId);
            store.GrantScopedPersonPermission(familyId, branchId, ownerId, authorId,
                SqliteFamilyStore.ScopedPersonPermission.CreatePerson);
            store.GrantScopedPersonPermission(familyId, branchId, ownerId, ownerId,
                SqliteFamilyStore.ScopedPersonPermission.ReviewPerson);
            store.GrantScopedPersonPermission(familyId, branchId, ownerId, ownerId,
                SqliteFamilyStore.ScopedPersonPermission.UndoPerson);
            store.GrantScopedRelationshipPermission(familyId, branchId, ownerId, authorId,
                SqliteFamilyStore.ScopedRelationshipPermission.Propose);
            store.GrantScopedRelationshipPermission(familyId, branchId, ownerId, ownerId,
                SqliteFamilyStore.ScopedRelationshipPermission.Review);
            store.GrantScopedRelationshipPermission(familyId, branchId, ownerId, ownerId,
                SqliteFamilyStore.ScopedRelationshipPermission.Undo);

            using var apiHttpClient = new HttpClient(new HttpClientHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                UseCookies = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                    cert is not null && cert.Thumbprint == certThumbprint
            });

            await using var webApp = await BuildWebAppAsync(apiHttpClient,
                new PrivateTreeModeOptions(true, apiBaseUri));
            using var webClient = webApp.GetTestClient();
            const string webHost = "https://127.0.0.1";

            using var authorInit = await GetAsync(webClient, "/private", authorCookie, webHost);
            var authorAnti = ExtractCookie(authorInit, "FamilyTreeWebAntiforgery");
            var authorToken = ExtractToken(await authorInit.Content.ReadAsStringAsync());

            using var ownerInit = await GetAsync(webClient, "/private", ownerCookie, webHost);
            var ownerAnti = ExtractCookie(ownerInit, "FamilyTreeWebAntiforgery");
            var ownerToken = ExtractToken(await ownerInit.Content.ReadAsStringAsync());

            var scope = new Dictionary<string, string>
            {
                ["familyId"] = familyId.ToString("D"),
                ["branchId"] = branchId.ToString("D"),
                ["above"] = "4",
                ["below"] = "4"
            };

            // Author proposes two people via Web UI -> real API
            Guid prop1, prop2;
            using (var r1 = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "propose-person",
                ["displayName"] = "Synthetic E2E Ancestor",
                ["isLiving"] = "true"
            }), authorToken, authorAnti, authorCookie, webHost))
            {
                var html = await r1.Content.ReadAsStringAsync();
                prop1 = ExtractReferenceId(html);
                Check(html.Contains("Person proposal submitted for review.", StringComparison.Ordinal),
                    "live E2E person proposal #1 succeeded");
            }
            using (var r2 = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "propose-person",
                ["displayName"] = "Synthetic E2E Descendant",
                ["isLiving"] = "true"
            }), authorToken, authorAnti, authorCookie, webHost))
            {
                prop2 = ExtractReferenceId(await r2.Content.ReadAsStringAsync());
            }

            // Extract pending person IDs before approving
            var pendingBefore = store.ListScopedPendingPeoplePage(familyId, branchId, ownerId).Entries;
            var p1Id = pendingBefore.Single(e => e.ProposalId == prop1).Person.Id;
            var p2Id = pendingBefore.Single(e => e.ProposalId == prop2).Person.Id;

            // Owner loads inbox via Web UI and approves both people independently
            using (var inbox = await PostFormAsync(webClient, Merge(scope, new() { ["action"] = "load-inbox" }),
                ownerToken, ownerAnti, ownerCookie, webHost))
            {
                var html = await inbox.Content.ReadAsStringAsync();
                Check(html.Contains("Synthetic E2E Ancestor", StringComparison.Ordinal) &&
                    html.Contains("Synthetic E2E Descendant", StringComparison.Ordinal),
                    "live E2E inbox lists both pending proposals");
            }
            foreach (var pid in new[] { prop1, prop2 })
            {
                using var rev = await PostFormAsync(webClient, Merge(scope, new()
                {
                    ["action"] = "review-person",
                    ["proposalId"] = pid.ToString("D"),
                    ["decision"] = "approve"
                }), ownerToken, ownerAnti, ownerCookie, webHost);
                Check((await rev.Content.ReadAsStringAsync())
                    .Contains("Person proposal decision recorded.", StringComparison.Ordinal),
                    "live E2E independent moderator approved person");
            }

            // Grant visibility so author & owner can search, view tree, propose relationship, and claim profile
            var people = store.ListScopedPendingPeoplePage(familyId, branchId, ownerId).Entries;
            Check(people.Count == 0, "approved proposals leave pending queue");
            foreach (var viewer in new[] { ownerId, authorId })
                foreach (var personId in new[] { p1Id, p2Id })
                {
                    grants.GrantPerson(familyId, branchId, ownerId, viewer, personId);
                    grants.GrantDisplayName(familyId, branchId, ownerId, viewer, personId);
                }

            // Author proposes relationship via Web UI -> owner approves -> owner loads approved list -> owner undoes
            Guid relPropId;
            using (var relResp = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "propose-relationship",
                ["fromPersonId"] = p1Id.ToString("D"),
                ["toPersonId"] = p2Id.ToString("D"),
                ["relationKind"] = "Parent",
                ["associationCategory"] = "Genealogical",
                ["citation"] = "Synthetic Live Census 1940"
            }), authorToken, authorAnti, authorCookie, webHost))
            {
                relPropId = ExtractReferenceId(await relResp.Content.ReadAsStringAsync());
            }
            using (var relRev = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "review-relationship",
                ["proposalId"] = relPropId.ToString("D"),
                ["decision"] = "approve"
            }), ownerToken, ownerAnti, ownerCookie, webHost))
            {
                Check((await relRev.Content.ReadAsStringAsync())
                    .Contains("Relationship proposal decision recorded.", StringComparison.Ordinal),
                    "live E2E moderator approved relationship");
            }
            using (var inboxWithApproved = await PostFormAsync(webClient, Merge(scope, new() { ["action"] = "load-inbox" }),
                ownerToken, ownerAnti, ownerCookie, webHost))
            {
                Check((await inboxWithApproved.Content.ReadAsStringAsync())
                    .Contains("Synthetic Live Census 1940", StringComparison.Ordinal),
                    "live E2E inbox shows approved relationship eligible for undo");
            }
            using (var undoRel = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "undo-relationship",
                ["proposalId"] = relPropId.ToString("D")
            }), ownerToken, ownerAnti, ownerCookie, webHost))
            {
                Check((await undoRel.Content.ReadAsStringAsync())
                    .Contains("Relationship proposal undone.", StringComparison.Ordinal),
                    "live E2E moderator undid relationship");
            }

            // Profile claim lifecycle via Web UI: submit -> withdraw -> resubmit -> owner lists & approves
            Guid claim1Id;
            using (var c1 = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "propose-claim",
                ["personId"] = p1Id.ToString("D")
            }), authorToken, authorAnti, authorCookie, webHost))
            {
                claim1Id = ExtractReferenceId(await c1.Content.ReadAsStringAsync());
            }
            using (var w1 = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "withdraw-claim",
                ["claimId"] = claim1Id.ToString("D")
            }), authorToken, authorAnti, authorCookie, webHost))
            {
                Check((await w1.Content.ReadAsStringAsync())
                    .Contains("Profile claim withdrawn.", StringComparison.Ordinal),
                    "live E2E member withdrew profile claim");
            }
            Guid claim2Id;
            using (var c2 = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "propose-claim",
                ["personId"] = p1Id.ToString("D")
            }), authorToken, authorAnti, authorCookie, webHost))
            {
                claim2Id = ExtractReferenceId(await c2.Content.ReadAsStringAsync());
            }
            using (var claimInbox = await PostFormAsync(webClient, Merge(scope, new() { ["action"] = "load-inbox" }),
                ownerToken, ownerAnti, ownerCookie, webHost))
            {
                Check((await claimInbox.Content.ReadAsStringAsync())
                    .Contains(claim2Id.ToString("D"), StringComparison.Ordinal),
                    "live E2E owner sees pending profile claim");
            }
            using (var revClaim = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "review-claim",
                ["claimId"] = claim2Id.ToString("D"),
                ["decision"] = "approve"
            }), ownerToken, ownerAnti, ownerCookie, webHost))
            {
                Check((await revClaim.Content.ReadAsStringAsync())
                    .Contains("Profile claim decision recorded.", StringComparison.Ordinal),
                    "live E2E owner approved profile claim");
            }

            // Tree view & reload persistence against live API
            using var liveTree = await PostFormAsync(webClient, Merge(scope, new()
            {
                ["action"] = "tree",
                ["centerId"] = p1Id.ToString("D")
            }), authorToken, authorAnti, authorCookie, webHost);
            var liveTreeHtml = await liveTree.Content.ReadAsStringAsync();
            var liveViewCookie = ExtractCookie(liveTree, "FamilyTreePrivateView");
            Check(liveTreeHtml.Contains("Synthetic E2E Ancestor", StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(liveViewCookie),
                "live E2E tree renders authorized person and sets view cookie");
            using var liveReload = await GetAsync(webClient, "/private", authorCookie + "; " + liveViewCookie, webHost);
            Check((await liveReload.Content.ReadAsStringAsync())
                .Contains("Synthetic E2E Ancestor", StringComparison.Ordinal),
                "live E2E reload preserves authorized center");

            await webApp.StopAsync();
            await apiApp.StopAsync();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encryptionKey);
            CryptographicOperations.ZeroMemory(identityKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task VerifyApiClientBranchCoverageAsync()
    {
        var enabled = new PrivateTreeModeOptions(true, ApiUri);
        var disabled = new PrivateTreeModeOptions(false, null);

        // Constructor & null-context guards
        using var dummyHttp = new HttpClient(new StubHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{}"))));
        Expect<ArgumentNullException>(() => _ = new PrivateTreeApiClient(null!, enabled));
        Expect<ArgumentNullException>(() => _ = new PrivateTreeApiClient(dummyHttp, null!));
        var dummyClient = new PrivateTreeApiClient(dummyHttp, enabled);
        await ExpectAsync<ArgumentNullException>(() => dummyClient.GetStatusAsync(null!, CancellationToken.None));

        // CanConnect failure branches (disabled, HTTP, non-loopback IP, host mismatch)
        var disabledClient = new PrivateTreeApiClient(dummyHttp, disabled);
        Check(!(await disabledClient.GetStatusAsync(MakeContext(), CancellationToken.None)).Available,
            "disabled client unavailable");
        Check(!(await dummyClient.GetStatusAsync(MakeContext(scheme: "http"), CancellationToken.None)).Available,
            "HTTP context unavailable");
        Check(!(await dummyClient.GetStatusAsync(MakeContext(ip: IPAddress.Parse("192.0.2.5")), CancellationToken.None)).Available,
            "non-loopback IP unavailable");
        Check(!(await dummyClient.GetStatusAsync(MakeContext(host: "evil.example"), CancellationToken.None)).Available,
            "mismatched host unavailable");

        // GetStatusAsync branches: non-200 providers, invalid providers JSON, session 500/bad JSON/false, capabilities errors, exceptions
        var statusCases = new (Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Handler, bool ExpectedAvail, bool ExpectedAuth)[]
        {
            ((_, _) => Task.FromResult(Json(HttpStatusCode.InternalServerError, "")), false, false),
            ((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "[]")), false, false),
            ((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"providers":"not-array"}""")), false, false),
            ((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("net")), false, false),
            ((_, _) => Task.FromException<HttpResponseMessage>(new OperationCanceledException("timeout")), false, false),
            ((req, _) => Task.FromResult(req.RequestUri!.AbsolutePath == "/auth/providers"
                ? Json(HttpStatusCode.OK, """{"providers":[123,"google"]}""")
                : Json(HttpStatusCode.InternalServerError, "")), false, false),
            ((req, _) => Task.FromResult(req.RequestUri!.AbsolutePath == "/auth/providers"
                ? Json(HttpStatusCode.OK, """{"providers":["google"]}""")
                : Json(HttpStatusCode.OK, """{"authenticated":"yes"}""")), false, false),
            ((req, _) => Task.FromResult(req.RequestUri!.AbsolutePath == "/auth/providers"
                ? Json(HttpStatusCode.OK, """{"providers":["google"]}""")
                : Json(HttpStatusCode.OK, """{"authenticated":false}""")), true, false),
            ((req, _) => req.RequestUri!.AbsolutePath switch
            {
                "/auth/providers" => Task.FromResult(Json(HttpStatusCode.OK, """{"providers":["google"]}""")),
                "/auth/session" => Task.FromResult(Json(HttpStatusCode.OK, """{"authenticated":true}""")),
                _ => Task.FromResult(Json(HttpStatusCode.InternalServerError, ""))
            }, true, true),
            ((req, _) => req.RequestUri!.AbsolutePath switch
            {
                "/auth/providers" => Task.FromResult(Json(HttpStatusCode.OK, """{"providers":["google"]}""")),
                "/auth/session" => Task.FromResult(Json(HttpStatusCode.OK, """{"authenticated":true}""")),
                _ => Task.FromResult(Json(HttpStatusCode.OK, "[]"))
            }, true, true),
            ((req, _) => req.RequestUri!.AbsolutePath switch
            {
                "/auth/providers" => Task.FromResult(Json(HttpStatusCode.OK, """{"providers":["google"]}""")),
                "/auth/session" => Task.FromResult(Json(HttpStatusCode.OK, """{"authenticated":true}""")),
                _ => Task.FromResult(Json(HttpStatusCode.OK,
                    """{"membershipActions":[1,"unknown"],"mutationCapabilities":["unknown"],"profileClaimCapabilities":["unknown"]}"""))
            }, true, true),
            ((req, _) => req.RequestUri!.AbsolutePath switch
            {
                "/auth/providers" => Task.FromResult(Json(HttpStatusCode.OK, """{"providers":["google"]}""")),
                "/auth/session" => Task.FromException<HttpResponseMessage>(new HttpRequestException("session")),
                _ => Task.FromResult(Json(HttpStatusCode.OK, "{}"))
            }, false, false)
        };
        foreach (var (h, expAvail, expAuth) in statusCases)
        {
            using var http = new HttpClient(new StubHandler(h));
            var c = new PrivateTreeApiClient(http, enabled);
            var st = await c.GetStatusAsync(MakeContext(cookie: SessionCookie), CancellationToken.None);
            Check(st.Available == expAvail && st.Authenticated == expAuth, "status branch outcome matched");
        }

        // Cookie parsing branches: rejected cookies make zero API calls; accepted chunked cookie forwards cleanly & registers
        var rejectedCookies = new[]
        {
            new string('a', 17_000),
            "__Host-FamilyTreeSession=bad\u0001char",
            "__Host-FamilyTreeSession=a; __Host-FamilyTreeSession=b",
            "__Host-FamilyTreeSessionC=bad"
        };
        foreach (var cookie in rejectedCookies)
        {
            var calls = 0;
            using var http = new HttpClient(new StubHandler((_, _) =>
            {
                calls++;
                return Task.FromResult(Json(HttpStatusCode.OK, "{}"));
            }));
            var c = new PrivateTreeApiClient(http, enabled);
            Check(!await c.EnsureRegisteredAsync(MakeContext(cookie: cookie), CancellationToken.None) &&
                calls == 0,
                "rejected session cookie fails closed before contacting API");
        }
        {
            var forwardedCookies = new List<string>();
            using var http = new HttpClient(new StubHandler((req, _) =>
            {
                if (req.Headers.TryGetValues("Cookie", out var vals))
                    forwardedCookies.Add(string.Join("; ", vals));
                return Task.FromResult(req.RequestUri!.AbsolutePath == "/api/v1/csrf"
                    ? CsrfResponse("tok", "__Host-FamilyTreeAntiforgery=af; Path=/")
                    : Json(HttpStatusCode.OK, """{"principalId":"11111111-1111-1111-1111-111111111111"}"""));
            }));
            var c = new PrivateTreeApiClient(http, enabled);
            Check(await c.EnsureRegisteredAsync(
                    MakeContext(cookie: "badsegment; __Host-FamilyTreeSession=a; __Host-FamilyTreeSessionC1=b"),
                    CancellationToken.None) &&
                forwardedCookies.Count == 2 &&
                forwardedCookies[0] == "__Host-FamilyTreeSession=a; __Host-FamilyTreeSessionC1=b" &&
                forwardedCookies[1] == "__Host-FamilyTreeSession=a; __Host-FamilyTreeSessionC1=b; __Host-FamilyTreeAntiforgery=af",
                "accepted chunked session cookie strips unrelated segments and registers successfully");
        }

        // ReadJsonAsync edge cases: Content-Length > max, streaming > max, invalid JSON, IOException
        var jsonEdgeHandlers = new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[]
        {
            (_, _) => Task.FromResult(OversizedLengthResponse()),
            (_, _) => Task.FromResult(OversizedStreamResponse()),
            (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{not-valid-json")),
            (_, _) => Task.FromResult(FailingStreamResponse())
        };
        foreach (var http in jsonEdgeHandlers.Select(h => new HttpClient(new StubHandler(h))))
        {
            using (http)
            {
                var c = new PrivateTreeApiClient(http, enabled);
                Check(!(await c.GetStatusAsync(MakeContext(cookie: SessionCookie), CancellationToken.None)).Available,
                    "ReadJsonAsync malformed/oversized/IOException fails closed");
            }
        }

        // Antiforgery edge branches & SendProtectedWriteAsync exception branches
        var csrfBadCases = new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[]
        {
            (_, _) => Task.FromResult(Json(HttpStatusCode.InternalServerError, "")),
            (_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"requestToken":"ok"}""")), // missing Set-Cookie
            (_, _) => Task.FromResult(CsrfResponse("ok", "__Host-FamilyTreeAntiforgery=a; Path=/", "__Host-FamilyTreeAntiforgery=b; Path=/")),
            (_, _) => Task.FromResult(CsrfResponse("bad\nctrl", "__Host-FamilyTreeAntiforgery=a; Path=/")),
            (req, _) => req.RequestUri!.AbsolutePath == "/api/v1/csrf"
                ? Task.FromResult(CsrfResponse("tok", "__Host-FamilyTreeAntiforgery=a; Path=/"))
                : Task.FromException<HttpResponseMessage>(new HttpRequestException("write-fail")),
            (req, _) => req.RequestUri!.AbsolutePath == "/api/v1/csrf"
                ? Task.FromResult(CsrfResponse("tok", "__Host-FamilyTreeAntiforgery=a; Path=/"))
                : Task.FromException<HttpResponseMessage>(new OperationCanceledException("write-timeout"))
        };
        foreach (var http in csrfBadCases.Select(h => new HttpClient(new StubHandler(h))))
        {
            using (http)
            {
                var c = new PrivateTreeApiClient(http, enabled);
                Check(!await c.EnsureRegisteredAsync(MakeContext(cookie: SessionCookie), CancellationToken.None),
                    "bad API CSRF or write transport error fails closed");
            }
        }

        // SearchAsync, ReadTreeAsync, ManageMembershipAsync, and new mutation/claim client validation & bad-payload branches
        var fam = Guid.NewGuid();
        var br = Guid.NewGuid();
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var ctx = MakeContext(cookie: SessionCookie);

        // Parameter validation failures
        Check((await dummyClient.SearchAsync(ctx, Guid.Empty, br, "ab", CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "empty fam search");
        Check((await dummyClient.SearchAsync(ctx, fam, br, "a", CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "short query search");
        Check((await dummyClient.ReadTreeAsync(ctx, fam, br, Guid.Empty, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "empty center tree");
        Check((await dummyClient.ReadTreeAsync(ctx, fam, br, p1, CancellationToken.None, above: 9)).Kind == PrivateTreeApiResultKind.Unavailable, "out of range above tree");
        Check((await dummyClient.ListPendingPersonProposalsAsync(ctx, fam, br, CancellationToken.None, after: Guid.Empty)).Kind == PrivateTreeApiResultKind.Unavailable, "empty after cursor person list");
        Check((await dummyClient.ListPendingRelationshipProposalsAsync(ctx, fam, br, CancellationToken.None, after: Guid.Empty)).Kind == PrivateTreeApiResultKind.Unavailable, "empty after cursor rel list");
        Check((await dummyClient.ListPendingProfileClaimsAsync(ctx, fam, CancellationToken.None, cursor: "bad\nctrl")).Kind == PrivateTreeApiResultKind.Unavailable, "control cursor claim list");
        Check((await dummyClient.ManageMembershipAsync(ctx, fam, (PrivateTreeMembershipAction)99, p1, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "invalid enum membership");
        Check((await dummyClient.ProposePersonAsync(ctx, fam, br, " ", true, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "blank person name");
        Check((await dummyClient.ListPendingPersonProposalsAsync(ctx, Guid.Empty, br, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "empty fam person list");
        Check((await dummyClient.ReviewPersonProposalAsync(ctx, fam, br, Guid.Empty, true, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "empty proposal review");
        Check((await dummyClient.ProposeRelationshipAsync(ctx, fam, br, p1, p1, RelationKind.Parent, AssociationCategory.Genealogical, "cit", null, null, null, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "self rel");
        Check((await dummyClient.ProposeRelationshipAsync(ctx, fam, br, p1, p2, RelationKind.Other, AssociationCategory.Social, "cit", null, null, null, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "other without label");
        Check((await dummyClient.ProposeRelationshipAsync(ctx, fam, br, p1, p2, RelationKind.Parent, AssociationCategory.Genealogical, "cit", null, new DateOnly(2000, 1, 1), new DateOnly(1990, 1, 1), CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "reversed dates");
        Check((await dummyClient.ListPendingRelationshipProposalsAsync(ctx, Guid.Empty, br, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "empty fam rel list");
        Check((await dummyClient.ProposeProfileClaimAsync(ctx, Guid.Empty, br, p1, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "empty fam claim");
        Check((await dummyClient.ListPendingProfileClaimsAsync(ctx, Guid.Empty, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "empty fam claim list");
        Check((await dummyClient.ReviewProfileClaimAsync(ctx, fam, Guid.Empty, true, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "empty claim review");
        Check((await dummyClient.WithdrawProfileClaimAsync(ctx, fam, Guid.Empty, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable, "empty claim withdraw");

        // Malformed / non-OK response payloads for Search, Tree, Membership, Mutations, Claims
        var allCaps = """
            {"membershipActions":["invite","accept","approve","revoke"],
             "mutationCapabilities":["scoped-person-propose","scoped-person-review","scoped-person-undo",
               "scoped-relationship-propose","scoped-relationship-review","scoped-relationship-undo"],
             "profileClaimCapabilities":["propose","list-pending","review","withdraw"]}
            """;
        var badPayloadPayloads = new (string PathHint, HttpStatusCode Code, string Body)[]
        {
            ("search", HttpStatusCode.NotFound, ""),
            ("search", HttpStatusCode.InternalServerError, ""),
            ("search", HttpStatusCode.OK, JsonSerializer.Serialize(new[]
            {
                new AuthorizedPersonSummary(p1, "Dup"), new AuthorizedPersonSummary(p1, "Dup2")
            })),
            ("tree", HttpStatusCode.InternalServerError, ""),
            ("tree", HttpStatusCode.OK, JsonSerializer.Serialize(new AuthorizedTreeProjection(
                p1, [new(p1, "Center", 9)], [], []))), // out-of-range gen
            ("tree", HttpStatusCode.OK, JsonSerializer.Serialize(new AuthorizedTreeProjection(
                p1, [new(p1, "Center", 0)], [new(Guid.NewGuid(), p1, p1, RelationKind.Parent)], []))), // self-loop edge
            ("tree", HttpStatusCode.OK, JsonSerializer.Serialize(new AuthorizedTreeProjection(
                p1, [new(p1, "Center", 0)], [], [new(p1, p1)]))), // self sibling
            ("invite", HttpStatusCode.InternalServerError, ""),
            ("invite", HttpStatusCode.OK, """{"invitationId":"not-a-guid"}"""),
            ("approve", HttpStatusCode.InternalServerError, ""),
            ("propose-person", HttpStatusCode.NotFound, ""),
            ("propose-person", HttpStatusCode.InternalServerError, ""),
            ("propose-person", HttpStatusCode.OK, """{"proposalId":"bad"}"""),
            ("list-people", HttpStatusCode.NotFound, ""),
            ("list-people", HttpStatusCode.InternalServerError, ""),
            ("list-people", HttpStatusCode.OK, """{"entries":[{"proposalId":"00000000-0000-0000-0000-000000000000","branchId":"00000000-0000-0000-0000-000000000001","submittedBy":"00000000-0000-0000-0000-000000000001","personId":"00000000-0000-0000-0000-000000000001","displayName":"X","isLiving":true}],"quarantineIds":[]}"""),
            ("review-person", HttpStatusCode.NotFound, ""),
            ("review-person", HttpStatusCode.InternalServerError, ""),
            ("propose-rel", HttpStatusCode.NotFound, ""),
            ("propose-rel", HttpStatusCode.InternalServerError, ""),
            ("propose-rel", HttpStatusCode.OK, """{"proposalId":"bad"}"""),
            ("list-rel", HttpStatusCode.NotFound, ""),
            ("list-rel", HttpStatusCode.InternalServerError, ""),
            ("list-rel", HttpStatusCode.OK, """{"entries":[{"proposalId":"00000000-0000-0000-0000-000000000000","submittedBy":"00000000-0000-0000-0000-000000000001","provenance":null,"contentUnreadable":false}]}"""),
            ("claim-write", HttpStatusCode.NotFound, ""),
            ("claim-write", HttpStatusCode.InternalServerError, ""),
            ("claim-write", HttpStatusCode.OK, """{"id":"00000000-0000-0000-0000-000000000000"}"""),
            ("list-claims", HttpStatusCode.NotFound, ""),
            ("list-claims", HttpStatusCode.InternalServerError, ""),
            ("list-claims", HttpStatusCode.OK, """{"claims":[{"id":"00000000-0000-0000-0000-000000000000"}]}""")
        };
        foreach (var (hint, code, body) in badPayloadPayloads)
        {
            using var http = new HttpClient(new StubHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/v1/capabilities")
                    return Task.FromResult(Json(HttpStatusCode.OK, allCaps));
                if (req.RequestUri.AbsolutePath == "/api/v1/csrf")
                {
                    var r = Json(HttpStatusCode.OK, """{"requestToken":"tok"}""");
                    r.Headers.TryAddWithoutValidation("Set-Cookie", "__Host-FamilyTreeAntiforgery=a; Path=/");
                    return Task.FromResult(r);
                }
                return Task.FromResult(Json(code, body));
            }));
            var c = new PrivateTreeApiClient(http, enabled);
            PrivateTreeApiResultKind actual = hint switch
            {
                "search" => (await c.SearchAsync(ctx, fam, br, "ab", CancellationToken.None)).Kind,
                "tree" => (await c.ReadTreeAsync(ctx, fam, br, p1, CancellationToken.None)).Kind,
                "invite" => (await c.ManageMembershipAsync(ctx, fam, PrivateTreeMembershipAction.Invite, p1, CancellationToken.None)).Kind,
                "approve" => (await c.ManageMembershipAsync(ctx, fam, PrivateTreeMembershipAction.ApproveMember, p1, CancellationToken.None)).Kind,
                "propose-person" => (await c.ProposePersonAsync(ctx, fam, br, "Name", true, CancellationToken.None)).Kind,
                "list-people" => (await c.ListPendingPersonProposalsAsync(ctx, fam, br, CancellationToken.None)).Kind,
                "review-person" => (await c.ReviewPersonProposalAsync(ctx, fam, br, p1, true, CancellationToken.None)).Kind,
                "propose-rel" => (await c.ProposeRelationshipAsync(ctx, fam, br, p1, p2, RelationKind.Parent, AssociationCategory.Genealogical, "Src", null, null, null, CancellationToken.None)).Kind,
                "list-rel" => (await c.ListPendingRelationshipProposalsAsync(ctx, fam, br, CancellationToken.None)).Kind,
                "claim-write" => (await c.ProposeProfileClaimAsync(ctx, fam, br, p1, CancellationToken.None)).Kind,
                _ => (await c.ListPendingProfileClaimsAsync(ctx, fam, CancellationToken.None)).Kind
            };
            Check(actual == (code == HttpStatusCode.NotFound
                ? PrivateTreeApiResultKind.NotFound : PrivateTreeApiResultKind.Unavailable),
                $"client {hint} ({code}) returned expected failure kind");
        }

        // Capability-missing direct client calls fail closed
        using (var noCapHttp = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(Json(HttpStatusCode.OK, "{}")))))
        {
            var nc = new PrivateTreeApiClient(noCapHttp, enabled);
            Check((await nc.ManageMembershipAsync(ctx, fam, PrivateTreeMembershipAction.Invite, p1, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable &&
                (await nc.ProposePersonAsync(ctx, fam, br, "Name", true, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable &&
                (await nc.ListPendingPersonProposalsAsync(ctx, fam, br, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable &&
                (await nc.ReviewPersonProposalAsync(ctx, fam, br, p1, true, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable &&
                (await nc.ProposeRelationshipAsync(ctx, fam, br, p1, p2, RelationKind.Parent, AssociationCategory.Genealogical, "Src", null, null, null, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable &&
                (await nc.ListPendingRelationshipProposalsAsync(ctx, fam, br, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable &&
                (await nc.ProposeProfileClaimAsync(ctx, fam, br, p1, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable &&
                (await nc.ListPendingProfileClaimsAsync(ctx, fam, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable &&
                (await nc.ReviewProfileClaimAsync(ctx, fam, p1, true, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable &&
                (await nc.WithdrawProfileClaimAsync(ctx, fam, p1, CancellationToken.None)).Kind == PrivateTreeApiResultKind.Unavailable,
                "all direct client mutation/claim methods fail closed when capabilities absent");
        }
    }

    private static async Task VerifyPrivateRoutesValidationCoverageAsync()
    {
        Expect<ArgumentNullException>(() => PrivateTreeRoutes.Map(null!));

        // RenderWorkspace when unauthenticated/unavailable & Render with 0 providers
        var unavailWs = PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(false, [], false), "tok", Guid.NewGuid(), Guid.NewGuid(),
            null, null, 4, 4);
        Check(unavailWs.Contains("Return to sign-in", StringComparison.Ordinal),
            "unavailable workspace renders return link");

        var emptySearchWs = PrivateTreeRoutes.RenderWorkspace(
            new PrivateTreeApiStatus(true, [], true), "tok", Guid.NewGuid(), Guid.NewGuid(),
            "none", Array.Empty<AuthorizedPersonSummary>(), 4, 4);
        Check(emptySearchWs.Contains("No authorized people matched", StringComparison.Ordinal),
            "empty search results message rendered");

        // Zero sign-in providers page
        using var noProvHttp = new HttpClient(new StubHandler((req, _) => Task.FromResult(
            req.RequestUri!.AbsolutePath == "/auth/providers"
                ? Json(HttpStatusCode.OK, """{"providers":[]}""")
                : Json(HttpStatusCode.Unauthorized, ""))));
        await using (var noProvApp = await BuildWebAppAsync(noProvHttp, new PrivateTreeModeOptions(true, ApiUri)))
        {
            using var c = noProvApp.GetTestClient();
            using var noProvResp = await c.GetAsync("https://localhost/private");
            var html = await noProvResp.Content.ReadAsStringAsync();
            Check(html.Contains("No sign-in providers are configured", StringComparison.Ordinal),
                "empty provider list renders fail-closed notice");
            await noProvApp.StopAsync();
        }

        // Bad POST validation matrix
        var handler = new FakeEditingApiHandler();
        using var apiHttpClient = new HttpClient(handler);
        await using var app = await BuildWebAppAsync(apiHttpClient, new PrivateTreeModeOptions(true, ApiUri));
        using var client = app.GetTestClient();
        using var init = await GetAsync(client, "/private", SessionCookie);
        var antiCookie = ExtractCookie(init, "FamilyTreeWebAntiforgery");
        var token = ExtractToken(await init.Content.ReadAsStringAsync());

        // Non-local POST -> 404
        using (var nonLocal = new HttpRequestMessage(HttpMethod.Post, "https://example.test/private")
        {
            Content = new FormUrlEncodedContent([new("action", "open")])
        })
        {
            using var r = await client.SendAsync(nonLocal);
            Check(r.StatusCode == HttpStatusCode.NotFound, "non-local POST rejected");
        }

        // Bad content type & oversized body -> 400
        using (var badCt = new HttpRequestMessage(HttpMethod.Post, "https://localhost/private")
        {
            Content = new StringContent("a=b", Encoding.UTF8, "text/plain")
        })
        {
            badCt.Headers.TryAddWithoutValidation("Cookie", SessionCookie + "; " + antiCookie);
            using var badCtResp = await client.SendAsync(badCt);
            Check(badCtResp.StatusCode == HttpStatusCode.BadRequest, "bad content-type rejected");
        }
        using (var oversize = new HttpRequestMessage(HttpMethod.Post, "https://localhost/private")
        {
            Content = new StringContent(new string('x', 9000), Encoding.UTF8, "application/x-www-form-urlencoded")
        })
        {
            oversize.Headers.TryAddWithoutValidation("Cookie", SessionCookie + "; " + antiCookie);
            using var oversizeResp = await client.SendAsync(oversize);
            Check(oversizeResp.StatusCode == HttpStatusCode.BadRequest, "oversized form rejected");
        }

        // Valid charset=utf-8 content-type accepted
        using (var utf8Req = new HttpRequestMessage(HttpMethod.Post, "https://localhost/private")
        {
            Content = new StringContent(
                $"__RequestVerificationToken={Uri.EscapeDataString(token)}&action=open&familyId={handler.FamilyId:D}&branchId={handler.BranchId:D}&above=4&below=4",
                Encoding.UTF8, "application/x-www-form-urlencoded")
        })
        {
            utf8Req.Headers.TryAddWithoutValidation("Cookie", SessionCookie + "; " + antiCookie);
            using var utf8Resp = await client.SendAsync(utf8Req);
            Check(utf8Resp.StatusCode == HttpStatusCode.OK, "charset=utf-8 form accepted");
        }

        var validBase = new Dictionary<string, string>
        {
            ["familyId"] = handler.FamilyId.ToString("D"),
            ["branchId"] = handler.BranchId.ToString("D"),
            ["above"] = "4",
            ["below"] = "4"
        };
        var invalidForms = new Dictionary<string, string>[]
        {
            new() { ["action"] = "open", ["familyId"] = "bad", ["branchId"] = handler.BranchId.ToString("D"), ["above"] = "4", ["below"] = "4" },
            Merge(validBase, new() { ["action"] = "open", ["above"] = "9" }),
            Merge(validBase, new() { ["action"] = "open", ["spouses"] = "maybe" }),
            Merge(validBase, new() { ["action"] = "unknown-action" }),
            Merge(validBase, new() { ["action"] = "open", ["query"] = "unexpected" }),
            Merge(validBase, new() { ["action"] = "search", ["query"] = "x" }),
            Merge(validBase, new() { ["action"] = "search" }),
            Merge(validBase, new() { ["action"] = "tree", ["centerId"] = "not-a-guid" }),
            Merge(validBase, new() { ["action"] = "tree" }),
            Merge(validBase, new() { ["action"] = "membership", ["membershipAction"] = "invite", ["targetId"] = handler.CenterId.ToString("D"), ["confirmRevoke"] = "true" }),
            Merge(validBase, new() { ["action"] = "membership", ["membershipAction"] = "invalid", ["targetId"] = handler.CenterId.ToString("D") }),
            Merge(validBase, new() { ["action"] = "propose-person", ["displayName"] = " " }),
            Merge(validBase, new() { ["action"] = "propose-person", ["displayName"] = "Ok", ["isLiving"] = "not-bool" }),
            Merge(validBase, new() { ["action"] = "propose-person" }),
            Merge(validBase, new() { ["action"] = "propose-relationship" }),
            Merge(validBase, new() { ["action"] = "propose-relationship", ["fromPersonId"] = handler.CenterId.ToString("D"),
                ["toPersonId"] = handler.CenterId.ToString("D"), ["relationKind"] = "Parent",
                ["associationCategory"] = "Genealogical", ["citation"] = "Src" }),
            Merge(validBase, new() { ["action"] = "propose-relationship", ["fromPersonId"] = handler.CenterId.ToString("D"),
                ["toPersonId"] = handler.ChildId.ToString("D"), ["relationKind"] = "Other",
                ["associationCategory"] = "Social", ["citation"] = "Src", ["relationLabel"] = "  " }),
            Merge(validBase, new() { ["action"] = "propose-relationship", ["fromPersonId"] = handler.CenterId.ToString("D"),
                ["toPersonId"] = handler.ChildId.ToString("D"), ["relationKind"] = "Parent",
                ["associationCategory"] = "Genealogical", ["citation"] = "Src", ["startDate"] = "not-a-date" }),
            Merge(validBase, new() { ["action"] = "propose-relationship", ["fromPersonId"] = handler.CenterId.ToString("D"),
                ["toPersonId"] = handler.ChildId.ToString("D"), ["relationKind"] = "Parent",
                ["associationCategory"] = "Genealogical", ["citation"] = "Src",
                ["startDate"] = "2000-01-01", ["endDate"] = "1990-01-01" }),
            Merge(validBase, new() { ["action"] = "load-inbox", ["query"] = "extra" }),
            Merge(validBase, new() { ["action"] = "load-inbox", ["peopleAfter"] = "bad-guid" }),
            Merge(validBase, new() { ["action"] = "load-inbox", ["claimsCursor"] = " " }),
            Merge(validBase, new() { ["action"] = "review-person", ["proposalId"] = handler.ProposalId.ToString("D"), ["decision"] = "maybe" }),
            Merge(validBase, new() { ["action"] = "review-person" }),
            Merge(validBase, new() { ["action"] = "undo-person", ["proposalId"] = "bad" }),
            Merge(validBase, new() { ["action"] = "undo-person" }),
            Merge(validBase, new() { ["action"] = "review-relationship", ["proposalId"] = handler.RelProposalId.ToString("D"), ["decision"] = "bad" }),
            Merge(validBase, new() { ["action"] = "review-relationship" }),
            Merge(validBase, new() { ["action"] = "undo-relationship", ["proposalId"] = "bad" }),
            Merge(validBase, new() { ["action"] = "undo-relationship" }),
            Merge(validBase, new() { ["action"] = "propose-claim", ["personId"] = "bad" }),
            Merge(validBase, new() { ["action"] = "propose-claim" }),
            Merge(validBase, new() { ["action"] = "review-claim", ["claimId"] = handler.ClaimId.ToString("D"), ["decision"] = "bad" }),
            Merge(validBase, new() { ["action"] = "review-claim" }),
            Merge(validBase, new() { ["action"] = "withdraw-claim", ["claimId"] = "bad" }),
            Merge(validBase, new() { ["action"] = "withdraw-claim" })
        };
        foreach (var bad in invalidForms)
        {
            using var resp = await PostFormAsync(client, bad, token, antiCookie, SessionCookie);
            Check(resp.StatusCode == HttpStatusCode.BadRequest,
                $"invalid form ({bad.GetValueOrDefault("action")}) rejected with 400");
        }
        await app.StopAsync();
    }

    private static async Task VerifyAuxiliaryWebComponentCoverageAsync()
    {
        // PrivateTreeModeOptions branches: enabled with missing URL, IPv6/127.0.0.1 loopback
        Expect<InvalidOperationException>(() => PrivateTreeModeOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PrivateTreeModeOptions.EnabledSetting] = "true"
            }).Build()));
        var v4 = PrivateTreeModeOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PrivateTreeModeOptions.EnabledSetting] = "true",
                [PrivateTreeModeOptions.ApiBaseUrlSetting] = "https://127.0.0.1:5043"
            }).Build());
        Check(v4.Enabled && v4.ApiBaseUri!.Host == "127.0.0.1", "127.0.0.1 API URI accepted");

        // FictionalSvgTree uncovered branches: fictional=false empty, out-of-projection edges, long display name
        Check(FictionalSvgTree.Render(null, new TreeOptions(), "/private", false)
            .Contains("No people available", StringComparison.Ordinal),
            "non-fictional empty SVG renders neutral message");
        var c = new Person(Guid.NewGuid(), "Fictional Very Long Display Name Over Twenty Two Chars");
        var orphan = Guid.NewGuid();
        var svg = FictionalSvgTree.Render(
            new PersonTreeProjection(c.Id, [new(c, 0)],
                [Relationship.Create(c.Id, orphan, RelationKind.Spouse)],
                [new InferredSiblingConnection(c.Id, orphan)]),
            new TreeOptions(), "/private", false, recenterLinks: false);
        Check(svg.Contains("…", StringComparison.Ordinal) &&
            !svg.Contains("Spouse connection", StringComparison.Ordinal),
            "SVG truncates long names and omits edges to non-visible nodes");

        // SyntheticTreeExplorer: valid center GUID in query string + default toggles
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddAntiforgery();
        builder.Services.AddSingleton<SyntheticReviewWorkbench>();
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            await next();
        });
        app.MapGet("/demo", (Delegate)(Func<HttpContext, Task<IResult>>)SyntheticTreeExplorer.ShowAsync);
        SyntheticWorkbenchRoutes.Map(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://localhost");

        var target = SyntheticFamilyCatalog.People[0];
        using (var demo = await client.GetAsync($"/demo?center={target.Id:D}&spouses=yes&siblings=yes&social=no"))
        {
            var html = await demo.Content.ReadAsStringAsync();
            Check(demo.StatusCode == HttpStatusCode.OK &&
                html.Contains($"value='{target.Id:D}' selected", StringComparison.Ordinal) &&
                html.Contains("min-height:44px;min-width:44px", StringComparison.Ordinal),
                "SyntheticTreeExplorer selects valid center GUID and renders >=44px touch targets");
        }

        // SyntheticWorkbenchRoutes: negative version, charset=utf-8 content type, duplicate keys
        using var wbGet = await client.GetAsync("/demo/workbench");
        var wbCookie = ExtractCookie(wbGet, ".AspNetCore.Antiforgery");
        var wbToken = ExtractToken(await wbGet.Content.ReadAsStringAsync());
        using (var negVer = new HttpRequestMessage(HttpMethod.Post, "/demo/workbench")
        {
            Content = new StringContent(
                $"action=propose-person&version=-1&__RequestVerificationToken={Uri.EscapeDataString(wbToken)}",
                Encoding.UTF8, "application/x-www-form-urlencoded")
        })
        {
            negVer.Headers.TryAddWithoutValidation("Cookie", wbCookie);
            using var negResp = await client.SendAsync(negVer);
            Check(negResp.StatusCode == HttpStatusCode.BadRequest,
                "negative version rejected on workbench");
        }
        using (var dupKey = new HttpRequestMessage(HttpMethod.Post, "/demo/workbench")
        {
            Content = new StringContent(
                $"action=propose-person&action=approve&version=0&__RequestVerificationToken={Uri.EscapeDataString(wbToken)}",
                Encoding.UTF8, "application/x-www-form-urlencoded")
        })
        {
            dupKey.Headers.TryAddWithoutValidation("Cookie", wbCookie);
            using var dupResp = await client.SendAsync(dupKey);
            Check(dupResp.StatusCode == HttpStatusCode.BadRequest,
                "duplicate action key rejected on workbench");
        }
        await app.StopAsync();
    }

    private static async Task<string> IssueVerifiedCookieAsync(WebApplication apiApp, string subject)
    {
        using var scope = apiApp.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("127.0.0.1");
        context.Response.Body = new MemoryStream();
        var provider = new InteractiveOidc.Provider("google", "GoogleOidc", Authority,
            "synthetic-client", "synthetic-secret", "/auth/callback/google");
        var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
        VerifiedOidcSession.Stamp(identity, provider, provider.Authority, subject);
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30) });
        return context.Response.Headers.SetCookie
            .Select(h => h!.Split(';', 2)[0])
            .Single(c => c.StartsWith("__Host-FamilyTreeSession=", StringComparison.Ordinal));
    }

    private static async Task<WebApplication> BuildWebAppAsync(
        HttpClient apiHttpClient, PrivateTreeModeOptions options)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddAntiforgery(o =>
        {
            o.Cookie.Name = "FamilyTreeWebAntiforgery";
            o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            o.Cookie.SameSite = SameSiteMode.Strict;
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(apiHttpClient);
        builder.Services.AddSingleton<PrivateTreeApiClient>();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            await next(context);
        });
        PrivateTreeRoutes.Map(app);
        await app.StartAsync();
        return app;
    }

    private static DefaultHttpContext MakeContext(
        string scheme = "https", string host = "localhost", IPAddress? ip = null, string? cookie = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host);
        context.Connection.RemoteIpAddress = ip ?? IPAddress.Loopback;
        if (cookie is not null)
            context.Request.Headers.Cookie = cookie;
        return context;
    }

    private static async Task<HttpResponseMessage> GetAsync(
        HttpClient client, string path, string cookie, string baseHost = "https://localhost")
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, baseHost + path);
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        return await client.SendAsync(req);
    }

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client, Dictionary<string, string> fields,
        string token, string antiCookie, string sessionCookie, string baseHost = "https://localhost")
    {
        var form = new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = token };
        using var req = new HttpRequestMessage(HttpMethod.Post, baseHost + "/private")
        {
            Content = new FormUrlEncodedContent(form)
        };
        req.Headers.TryAddWithoutValidation("Cookie", sessionCookie + "; " + antiCookie);
        return await client.SendAsync(req);
    }

    private static Dictionary<string, string> Merge(
        Dictionary<string, string> a, Dictionary<string, string> b)
    {
        var merged = new Dictionary<string, string>(a);
        foreach (var kv in b) merged[kv.Key] = kv.Value;
        return merged;
    }

    private static string ExtractCookie(HttpResponseMessage response, string prefix)
    {
        var header = response.Headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith(prefix, StringComparison.Ordinal));
        return header.Split(';', 2)[0];
    }

    private static string ExtractToken(string html)
    {
        var m = Regex.Match(html, "name='__RequestVerificationToken' value='([^']+)'");
        if (!m.Success) throw new InvalidOperationException("Antiforgery token missing.");
        return WebUtility.HtmlDecode(m.Groups[1].Value);
    }

    private static Guid ExtractReferenceId(string html)
    {
        var m = Regex.Match(html, "Reference ID: <code>([0-9a-fA-F-]{36})</code>");
        if (!m.Success) throw new InvalidOperationException("Reference ID missing in HTML.");
        return Guid.Parse(m.Groups[1].Value);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage StatusResponse(HttpStatusCode status) => new(status);

    private static HttpResponseMessage OversizedLengthResponse()
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[5000]) };
        r.Content.Headers.ContentLength = 5000;
        return r;
    }

    private static HttpResponseMessage OversizedStreamResponse() =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(new byte[5000])) };

    private static HttpResponseMessage FailingStreamResponse() =>
        new(HttpStatusCode.OK) { Content = new FailingStreamContent(new IOException("broken pipe")) };

    private static HttpResponseMessage CsrfResponse(string requestToken, params string[] setCookies)
    {
        var r = Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { requestToken }));
        foreach (var cookie in setCookies)
            r.Headers.TryAddWithoutValidation("Set-Cookie", cookie);
        return r;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
