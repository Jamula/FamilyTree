using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FamilyTree.Domain;
using FamilyTree.ServiceDefaults;

namespace FamilyTree.Web;

public sealed record PrivateTreeApiStatus(
    bool Available,
    IReadOnlyList<string> SignInProviders,
    bool Authenticated,
    IReadOnlySet<PrivateTreeMembershipAction>? MembershipActions = null,
    IReadOnlySet<PrivateTreeMutationCapability>? MutationCapabilities = null,
    IReadOnlySet<PrivateTreeProfileClaimCapability>? ProfileClaimCapabilities = null)
{
    public bool SupportsMembership(PrivateTreeMembershipAction action) =>
        MembershipActions?.Contains(action) == true;

    public bool SupportsMutation(PrivateTreeMutationCapability capability) =>
        MutationCapabilities?.Contains(capability) == true;

    public bool SupportsProfileClaim(PrivateTreeProfileClaimCapability capability) =>
        ProfileClaimCapabilities?.Contains(capability) == true;
}

public enum PrivateTreeApiResultKind
{
    Success,
    NotFound,
    Unavailable
}

public sealed record PrivateTreeApiResult<T>(PrivateTreeApiResultKind Kind, T? Value);

public enum PrivateTreeMembershipAction
{
    Invite,
    AcceptInvitation,
    ApproveMember,
    PromoteAdministrator,
    RevokeMember
}

public enum PrivateTreeMutationCapability
{
    PersonPropose,
    PersonReview,
    PersonQuarantine,
    PersonUndo,
    RelationshipPropose,
    RelationshipReview,
    RelationshipQuarantine,
    RelationshipUndo,
    RelationshipVisibility
}

public enum PrivateTreeProfileClaimCapability
{
    Propose,
    ListPending,
    Review,
    Withdraw,
    Audit
}

public sealed record PrivatePersonProposalEntry(
    Guid ProposalId,
    Guid BranchId,
    Guid SubmittedBy,
    Guid PersonId,
    string DisplayName,
    bool IsLiving);

public sealed record PrivatePersonProposalPage(
    IReadOnlyList<PrivatePersonProposalEntry> Entries,
    IReadOnlyList<Guid> QuarantineIds,
    Guid? NextCursor);

public sealed record PrivateRelationshipProvenance(
    Guid RelationshipId,
    Guid FamilyId,
    Guid BranchId,
    Guid FromPersonId,
    Guid ToPersonId,
    string Kind,
    string? Label,
    string Category,
    string Citation,
    DateOnly? StartDate,
    DateOnly? EndDate);

public sealed record PrivateRelationshipProposalEntry(
    Guid ProposalId,
    Guid SubmittedBy,
    PrivateRelationshipProvenance? Provenance,
    bool ContentUnreadable);

public sealed record PrivateRelationshipProposalPage(
    IReadOnlyList<PrivateRelationshipProposalEntry> Entries,
    Guid? NextCursor);

public sealed record PrivateProfileClaim(
    Guid Id,
    Guid FamilyId,
    Guid BranchId,
    Guid PersonId,
    Guid PrincipalId,
    string State,
    Guid? ReviewedBy);

public sealed record PrivateProfileClaimPage(
    IReadOnlyList<PrivateProfileClaim> Claims,
    string? NextCursor);

public sealed class PrivateTreeApiClient(HttpClient http, PrivateTreeModeOptions options)
{
    private const string SessionCookieName = "__Host-FamilyTreeSession";
    private const int MaxSearchResults = 25;
    private const int MaxInboxEntries = 200;
    private const int MaxTreeNodes = 10_000;
    private const int MaxTreeEdges = 20_000;
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int MaxDisplayNameLength = 1024;
    private const int MaxCitationLength = 512;
    private const int MaxLabelLength = 128;
    private static readonly TimeSpan JsonBodyReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 8
    };

    private sealed record AdvertisedCapabilities(
        IReadOnlySet<PrivateTreeMembershipAction> MembershipActions,
        IReadOnlySet<PrivateTreeMutationCapability> MutationCapabilities,
        IReadOnlySet<PrivateTreeProfileClaimCapability> ProfileClaimCapabilities)
    {
        public static readonly AdvertisedCapabilities Empty = new(
            new HashSet<PrivateTreeMembershipAction>(),
            new HashSet<PrivateTreeMutationCapability>(),
            new HashSet<PrivateTreeProfileClaimCapability>());
    }

    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));
    private readonly PrivateTreeModeOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    public async Task<PrivateTreeApiStatus> GetStatusAsync(
        HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!CanConnect(context))
            return Unavailable();

        using var providersResponse = await SendGetSafeAsync("auth/providers", null, cancellationToken);
        if (providersResponse is null || providersResponse.StatusCode != HttpStatusCode.OK)
            return Unavailable();

        using var providersJson = await ReadJsonAsync<JsonDocument>(
            providersResponse, 4096, cancellationToken);
        if (providersJson is null ||
            providersJson.RootElement.ValueKind != JsonValueKind.Object ||
            !providersJson.RootElement.TryGetProperty("providers", out var providersElement) ||
            providersElement.ValueKind != JsonValueKind.Array)
            return Unavailable();
        var providers = providersElement.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString())
            .Where(x => x is "google" or "microsoft")
            .Select(x => x!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        using var sessionResponse = await SendGetSafeAsync(
            "auth/session", GetSessionCookie(context), cancellationToken);
        if (sessionResponse is null)
            return Unavailable();
        if (sessionResponse.StatusCode == HttpStatusCode.Unauthorized)
            return new(true, providers, false);
        if (sessionResponse.StatusCode != HttpStatusCode.OK)
            return Unavailable();

        using var sessionJson = await ReadJsonAsync<JsonDocument>(
            sessionResponse, 4096, cancellationToken);
        if (sessionJson is null ||
            sessionJson.RootElement.ValueKind != JsonValueKind.Object ||
            !sessionJson.RootElement.TryGetProperty("authenticated", out var authenticated) ||
            authenticated.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return Unavailable();
        var isAuthenticated = authenticated.GetBoolean();
        if (!isAuthenticated)
            return new(true, providers, false);
        var capabilities = await GetCapabilitiesAsync(cancellationToken);
        return new(true, providers, true,
            capabilities.MembershipActions,
            capabilities.MutationCapabilities,
            capabilities.ProfileClaimCapabilities);
    }

    public async Task<PrivateTreeApiResult<IReadOnlyList<AuthorizedPersonSummary>>> SearchAsync(
        HttpContext context, Guid familyId, Guid branchId, string query,
        CancellationToken cancellationToken)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || branchId == Guid.Empty ||
            string.IsNullOrWhiteSpace(query) || query.Trim().Length is < 2 or > 80)
            return Unavailable<IReadOnlyList<AuthorizedPersonSummary>>();

        var path = $"api/v1/families/{familyId:D}/branches/{branchId:D}/search?q=" +
            Uri.EscapeDataString(query.Trim());
        using var response = await SendGetSafeAsync(path, GetSessionCookie(context), cancellationToken);
        if (response is null)
            return Unavailable<IReadOnlyList<AuthorizedPersonSummary>>();
        if (response.StatusCode == HttpStatusCode.NotFound)
            return NotFound<IReadOnlyList<AuthorizedPersonSummary>>();
        if (response.StatusCode != HttpStatusCode.OK)
            return Unavailable<IReadOnlyList<AuthorizedPersonSummary>>();

        var results = await ReadJsonAsync<AuthorizedPersonSummary[]>(response,
            MaxResponseBytes, cancellationToken);
        if (results is null || results.Length > MaxSearchResults ||
            results.Any(person => person is null || person.PersonId == Guid.Empty ||
                string.IsNullOrWhiteSpace(person.DisplayName) ||
                person.DisplayName.Length > MaxDisplayNameLength) ||
            results.Select(person => person.PersonId).Distinct().Count() != results.Length)
            return Unavailable<IReadOnlyList<AuthorizedPersonSummary>>();
        return Success<IReadOnlyList<AuthorizedPersonSummary>>(results);
    }

    public async Task<bool> EnsureRegisteredAsync(
        HttpContext context, CancellationToken cancellationToken) =>
        (await EnsureRegisteredPrincipalAsync(context, cancellationToken)).HasValue;

    public async Task<Guid?> EnsureRegisteredPrincipalAsync(
        HttpContext context, CancellationToken cancellationToken)
    {
        using var response = await SendProtectedWriteAsync(
            context, HttpMethod.Post, "api/v1/me", null, cancellationToken);
        if (response is null || response.StatusCode != HttpStatusCode.OK)
            return null;

        return await ReadGuidPropertyAsync(response, "principalId", cancellationToken);
    }

    public async Task<PrivateTreeApiResult<AuthorizedTreeProjection>> ReadTreeAsync(
        HttpContext context, Guid familyId, Guid branchId, Guid centerId,
        CancellationToken cancellationToken,
        int above = 4, int below = 4,
        bool spouses = true, bool siblings = true, bool social = false)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GraphTraversal);
        var outcome = FamilyOutcome.Failed;
        try
        {
            var result = await ReadTreeCoreAsync(context, familyId, branchId, centerId,
                cancellationToken, above, below, spouses, siblings, social);
            outcome = result.Kind switch
            {
                PrivateTreeApiResultKind.Success => FamilyOutcome.Allowed,
                PrivateTreeApiResultKind.NotFound => FamilyOutcome.Denied,
                _ => FamilyOutcome.Failed
            };
            return result;
        }
        finally
        {
            FamilyTelemetry.CompleteWorkflowSpan(activity, outcome);
            FamilyTelemetry.RecordWorkflow(FamilyWorkload.GraphTraversal, outcome, timer.Elapsed);
        }
    }

    private async Task<PrivateTreeApiResult<AuthorizedTreeProjection>> ReadTreeCoreAsync(
        HttpContext context, Guid familyId, Guid branchId, Guid centerId,
        CancellationToken cancellationToken,
        int above, int below, bool spouses, bool siblings, bool social)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || branchId == Guid.Empty ||
            centerId == Guid.Empty || above is < 0 or > 8 || below is < 0 or > 8)
            return Unavailable<AuthorizedTreeProjection>();

        var path = $"api/v1/families/{familyId:D}/branches/{branchId:D}/tree/{centerId:D}" +
            $"?above={above}&below={below}" +
            $"&spouses={(spouses ? "true" : "false")}" +
            $"&siblings={(siblings ? "true" : "false")}" +
            $"&social={(social ? "true" : "false")}";
        using var response = await SendGetSafeAsync(path, GetSessionCookie(context), cancellationToken);
        if (response is null)
            return Unavailable<AuthorizedTreeProjection>();
        // Unknown and forbidden centers are the same result. Do not read a
        // denial body; it must not become a projection, name, or identifier.
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            return NotFound<AuthorizedTreeProjection>();
        if (response.StatusCode != HttpStatusCode.OK)
            return Unavailable<AuthorizedTreeProjection>();

        var tree = await ReadJsonAsync<AuthorizedTreeProjection>(response,
            MaxResponseBytes, cancellationToken);
        return IsValidTree(tree, centerId)
            ? Success(tree!)
            : Unavailable<AuthorizedTreeProjection>();
    }

    public async Task<PrivateTreeApiResult<Guid?>> ManageMembershipAsync(
        HttpContext context, Guid familyId, PrivateTreeMembershipAction action,
        Guid targetId, CancellationToken cancellationToken)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || targetId == Guid.Empty ||
            !Enum.IsDefined(action))
            return Unavailable<Guid?>();

        var capabilities = await GetCapabilitiesAsync(cancellationToken);
        if (!capabilities.MembershipActions.Contains(action))
            return Unavailable<Guid?>();

        var (method, path, payload) = action switch
        {
            PrivateTreeMembershipAction.Invite =>
                (HttpMethod.Post, $"api/v1/families/{familyId:D}/invitations",
                    (object?)new { intendedPrincipalId = targetId }),
            PrivateTreeMembershipAction.AcceptInvitation =>
                (HttpMethod.Post, $"api/v1/families/{familyId:D}/invitations/{targetId:D}/accept", null),
            PrivateTreeMembershipAction.ApproveMember =>
                (HttpMethod.Post, $"api/v1/families/{familyId:D}/members/{targetId:D}/approve", null),
            PrivateTreeMembershipAction.PromoteAdministrator =>
                (HttpMethod.Post, $"api/v1/families/{familyId:D}/members/{targetId:D}/promote", null),
            _ =>
                (HttpMethod.Delete, $"api/v1/families/{familyId:D}/members/{targetId:D}", null)
        };

        using var response = await SendProtectedWriteAsync(
            context, method, path, payload, cancellationToken);
        if (response is null)
            return Unavailable<Guid?>();
        if (response.StatusCode == HttpStatusCode.NotFound)
            return NotFound<Guid?>();
        if (action == PrivateTreeMembershipAction.Invite)
        {
            if (response.StatusCode != HttpStatusCode.OK)
                return Unavailable<Guid?>();
            var invitationId = await ReadGuidPropertyAsync(response, "invitationId", cancellationToken);
            return invitationId is { } parsedId
                ? Success<Guid?>(parsedId)
                : Unavailable<Guid?>();
        }

        return response.StatusCode == HttpStatusCode.NoContent
            ? Success<Guid?>(null)
            : Unavailable<Guid?>();
    }

    public async Task<PrivateTreeApiResult<Guid?>> ProposePersonAsync(
        HttpContext context, Guid familyId, Guid branchId,
        string displayName, bool isLiving, CancellationToken cancellationToken)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || branchId == Guid.Empty ||
            string.IsNullOrWhiteSpace(displayName) || displayName.Trim().Length > MaxDisplayNameLength)
            return Unavailable<Guid?>();

        if (!(await GetCapabilitiesAsync(cancellationToken)).MutationCapabilities
                .Contains(PrivateTreeMutationCapability.PersonPropose))
            return Unavailable<Guid?>();

        var path = $"api/v1/families/{familyId:D}/branches/{branchId:D}/people/proposals";
        using var response = await SendProtectedWriteAsync(
            context, HttpMethod.Post, path,
            new { displayName = displayName.Trim(), isLiving }, cancellationToken);
        if (response is null)
            return Unavailable<Guid?>();
        if (response.StatusCode == HttpStatusCode.NotFound)
            return NotFound<Guid?>();
        if (response.StatusCode != HttpStatusCode.OK)
            return Unavailable<Guid?>();

        var proposalId = await ReadGuidPropertyAsync(response, "proposalId", cancellationToken);
        return proposalId is { } parsedId
            ? Success<Guid?>(parsedId)
            : Unavailable<Guid?>();
    }

    public async Task<PrivateTreeApiResult<PrivatePersonProposalPage>> ListPendingPersonProposalsAsync(
        HttpContext context, Guid familyId, Guid branchId, CancellationToken cancellationToken,
        Guid? after = null)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || branchId == Guid.Empty ||
            after == Guid.Empty)
            return Unavailable<PrivatePersonProposalPage>();

        if (!(await GetCapabilitiesAsync(cancellationToken)).MutationCapabilities
                .Contains(PrivateTreeMutationCapability.PersonReview))
            return Unavailable<PrivatePersonProposalPage>();

        var path = $"api/v1/families/{familyId:D}/branches/{branchId:D}/people/proposals" +
            (after is { } cursor ? $"?after={cursor:D}" : "");
        using var response = await SendGetSafeAsync(path, GetSessionCookie(context), cancellationToken);
        if (response is null)
            return Unavailable<PrivatePersonProposalPage>();
        if (response.StatusCode == HttpStatusCode.NotFound)
            return NotFound<PrivatePersonProposalPage>();
        if (response.StatusCode != HttpStatusCode.OK)
            return Unavailable<PrivatePersonProposalPage>();

        var page = await ReadJsonAsync<PrivatePersonProposalPage>(
            response, MaxResponseBytes, cancellationToken);
        if (page is null || page.Entries is null || page.QuarantineIds is null ||
            page.Entries.Count > MaxInboxEntries || page.QuarantineIds.Count > MaxInboxEntries ||
            page.Entries.Any(entry => entry is null || entry.ProposalId == Guid.Empty ||
                entry.BranchId == Guid.Empty || entry.PersonId == Guid.Empty ||
                string.IsNullOrWhiteSpace(entry.DisplayName) ||
                entry.DisplayName.Length > MaxDisplayNameLength) ||
            page.Entries.Select(entry => entry.ProposalId).Distinct().Count() != page.Entries.Count)
            return Unavailable<PrivatePersonProposalPage>();
        return Success(page);
    }

    public Task<PrivateTreeApiResult<bool>> ReviewPersonProposalAsync(
        HttpContext context, Guid familyId, Guid branchId, Guid proposalId,
        bool approve, CancellationToken cancellationToken) =>
        SendNoContentMutationAsync(context, familyId, branchId, proposalId,
            PrivateTreeMutationCapability.PersonReview,
            $"api/v1/families/{familyId:D}/branches/{branchId:D}/people/proposals/{proposalId:D}/review",
            new { approve }, cancellationToken);

    public Task<PrivateTreeApiResult<bool>> UndoPersonProposalAsync(
        HttpContext context, Guid familyId, Guid branchId, Guid proposalId,
        CancellationToken cancellationToken) =>
        SendNoContentMutationAsync(context, familyId, branchId, proposalId,
            PrivateTreeMutationCapability.PersonUndo,
            $"api/v1/families/{familyId:D}/branches/{branchId:D}/people/proposals/{proposalId:D}/undo",
            null, cancellationToken);

    public async Task<PrivateTreeApiResult<Guid?>> ProposeRelationshipAsync(
        HttpContext context, Guid familyId, Guid branchId,
        Guid fromPersonId, Guid toPersonId, RelationKind kind, AssociationCategory category,
        string citation, string? label, DateOnly? start, DateOnly? end,
        CancellationToken cancellationToken)
    {
        var trimmedCitation = citation?.Trim();
        var trimmedLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        if (!CanConnect(context) || familyId == Guid.Empty || branchId == Guid.Empty ||
            fromPersonId == Guid.Empty || toPersonId == Guid.Empty || fromPersonId == toPersonId ||
            !Enum.IsDefined(kind) || !Enum.IsDefined(category) ||
            string.IsNullOrWhiteSpace(trimmedCitation) || trimmedCitation.Length > MaxCitationLength ||
            (trimmedLabel is not null && trimmedLabel.Length > MaxLabelLength) ||
            (kind == RelationKind.Other && trimmedLabel is null) ||
            (start is not null && end is not null && end < start))
            return Unavailable<Guid?>();

        if (!(await GetCapabilitiesAsync(cancellationToken)).MutationCapabilities
                .Contains(PrivateTreeMutationCapability.RelationshipPropose))
            return Unavailable<Guid?>();

        var path = $"api/v1/families/{familyId:D}/branches/{branchId:D}/relationships/proposals";
        using var response = await SendProtectedWriteAsync(
            context, HttpMethod.Post, path,
            new
            {
                fromPersonId,
                toPersonId,
                kind = kind.ToString(),
                category = category.ToString(),
                citation = trimmedCitation,
                label = trimmedLabel,
                start,
                end
            }, cancellationToken);
        if (response is null)
            return Unavailable<Guid?>();
        if (response.StatusCode == HttpStatusCode.NotFound)
            return NotFound<Guid?>();
        if (response.StatusCode != HttpStatusCode.OK)
            return Unavailable<Guid?>();

        var proposalId = await ReadGuidPropertyAsync(response, "proposalId", cancellationToken);
        return proposalId is { } parsedId
            ? Success<Guid?>(parsedId)
            : Unavailable<Guid?>();
    }

    public Task<PrivateTreeApiResult<PrivateRelationshipProposalPage>> ListPendingRelationshipProposalsAsync(
        HttpContext context, Guid familyId, Guid branchId, CancellationToken cancellationToken,
        Guid? after = null) =>
        ListRelationshipReviewPageAsync(context, familyId, branchId,
            PrivateTreeMutationCapability.RelationshipReview,
            $"api/v1/families/{familyId:D}/branches/{branchId:D}/relationships/proposals",
            after, cancellationToken);

    public Task<PrivateTreeApiResult<PrivateRelationshipProposalPage>> ListApprovedRelationshipsForUndoAsync(
        HttpContext context, Guid familyId, Guid branchId, CancellationToken cancellationToken,
        Guid? after = null) =>
        ListRelationshipReviewPageAsync(context, familyId, branchId,
            PrivateTreeMutationCapability.RelationshipUndo,
            $"api/v1/families/{familyId:D}/branches/{branchId:D}/relationships/approved",
            after, cancellationToken);

    public Task<PrivateTreeApiResult<bool>> ReviewRelationshipProposalAsync(
        HttpContext context, Guid familyId, Guid branchId, Guid proposalId,
        bool approve, CancellationToken cancellationToken) =>
        SendNoContentMutationAsync(context, familyId, branchId, proposalId,
            PrivateTreeMutationCapability.RelationshipReview,
            $"api/v1/families/{familyId:D}/branches/{branchId:D}/relationships/proposals/{proposalId:D}/review",
            new { approve }, cancellationToken);

    public Task<PrivateTreeApiResult<bool>> UndoRelationshipProposalAsync(
        HttpContext context, Guid familyId, Guid branchId, Guid proposalId,
        CancellationToken cancellationToken) =>
        SendNoContentMutationAsync(context, familyId, branchId, proposalId,
            PrivateTreeMutationCapability.RelationshipUndo,
            $"api/v1/families/{familyId:D}/branches/{branchId:D}/relationships/proposals/{proposalId:D}/undo",
            null, cancellationToken);

    public async Task<PrivateTreeApiResult<PrivateProfileClaim>> ProposeProfileClaimAsync(
        HttpContext context, Guid familyId, Guid branchId, Guid personId,
        CancellationToken cancellationToken)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || branchId == Guid.Empty ||
            personId == Guid.Empty)
            return Unavailable<PrivateProfileClaim>();

        if (!(await GetCapabilitiesAsync(cancellationToken)).ProfileClaimCapabilities
                .Contains(PrivateTreeProfileClaimCapability.Propose))
            return Unavailable<PrivateProfileClaim>();

        return await SendProfileClaimWriteAsync(context,
            $"api/v1/families/{familyId:D}/profile-claims",
            new { branchId, personId }, cancellationToken);
    }

    public async Task<PrivateTreeApiResult<PrivateProfileClaimPage>> ListPendingProfileClaimsAsync(
        HttpContext context, Guid familyId, CancellationToken cancellationToken,
        string? cursor = null)
    {
        var trimmedCursor = string.IsNullOrWhiteSpace(cursor) ? null : cursor.Trim();
        if (!CanConnect(context) || familyId == Guid.Empty ||
            (trimmedCursor is not null && (trimmedCursor.Length > 256 ||
                trimmedCursor.Any(ch => !char.IsAscii(ch) || char.IsControl(ch)))))
            return Unavailable<PrivateProfileClaimPage>();

        if (!(await GetCapabilitiesAsync(cancellationToken)).ProfileClaimCapabilities
                .Contains(PrivateTreeProfileClaimCapability.ListPending))
            return Unavailable<PrivateProfileClaimPage>();

        var path = $"api/v1/families/{familyId:D}/profile-claims" +
            (trimmedCursor is not null ? "?cursor=" + Uri.EscapeDataString(trimmedCursor) : "");
        using var response = await SendGetSafeAsync(path, GetSessionCookie(context), cancellationToken);
        if (response is null)
            return Unavailable<PrivateProfileClaimPage>();
        if (response.StatusCode == HttpStatusCode.NotFound)
            return NotFound<PrivateProfileClaimPage>();
        if (response.StatusCode != HttpStatusCode.OK)
            return Unavailable<PrivateProfileClaimPage>();

        var page = await ReadJsonAsync<PrivateProfileClaimPage>(
            response, MaxResponseBytes, cancellationToken);
        if (page is null || page.Claims is null || page.Claims.Count > MaxInboxEntries ||
            page.Claims.Any(claim => !IsValidProfileClaim(claim)) ||
            page.Claims.Select(claim => claim.Id).Distinct().Count() != page.Claims.Count)
            return Unavailable<PrivateProfileClaimPage>();
        return Success(page);
    }

    public async Task<PrivateTreeApiResult<PrivateProfileClaim>> ReviewProfileClaimAsync(
        HttpContext context, Guid familyId, Guid claimId, bool approve,
        CancellationToken cancellationToken)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || claimId == Guid.Empty)
            return Unavailable<PrivateProfileClaim>();

        if (!(await GetCapabilitiesAsync(cancellationToken)).ProfileClaimCapabilities
                .Contains(PrivateTreeProfileClaimCapability.Review))
            return Unavailable<PrivateProfileClaim>();

        return await SendProfileClaimWriteAsync(context,
            $"api/v1/families/{familyId:D}/profile-claims/{claimId:D}/review",
            new { approve }, cancellationToken);
    }

    public async Task<PrivateTreeApiResult<PrivateProfileClaim>> WithdrawProfileClaimAsync(
        HttpContext context, Guid familyId, Guid claimId, CancellationToken cancellationToken)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || claimId == Guid.Empty)
            return Unavailable<PrivateProfileClaim>();

        if (!(await GetCapabilitiesAsync(cancellationToken)).ProfileClaimCapabilities
                .Contains(PrivateTreeProfileClaimCapability.Withdraw))
            return Unavailable<PrivateProfileClaim>();

        return await SendProfileClaimWriteAsync(context,
            $"api/v1/families/{familyId:D}/profile-claims/{claimId:D}/withdraw",
            null, cancellationToken);
    }

    private async Task<PrivateTreeApiResult<bool>> SendNoContentMutationAsync(
        HttpContext context, Guid familyId, Guid branchId, Guid proposalId,
        PrivateTreeMutationCapability capability, string path, object? payload,
        CancellationToken cancellationToken)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || branchId == Guid.Empty ||
            proposalId == Guid.Empty)
            return Unavailable<bool>();

        if (!(await GetCapabilitiesAsync(cancellationToken)).MutationCapabilities
                .Contains(capability))
            return Unavailable<bool>();

        using var response = await SendProtectedWriteAsync(
            context, HttpMethod.Post, path, payload, cancellationToken);
        if (response is null)
            return Unavailable<bool>();
        if (response.StatusCode == HttpStatusCode.NotFound)
            return NotFound<bool>();
        return response.StatusCode == HttpStatusCode.NoContent
            ? Success(true)
            : Unavailable<bool>();
    }

    private async Task<PrivateTreeApiResult<PrivateRelationshipProposalPage>> ListRelationshipReviewPageAsync(
        HttpContext context, Guid familyId, Guid branchId,
        PrivateTreeMutationCapability capability, string path,
        Guid? after, CancellationToken cancellationToken)
    {
        if (!CanConnect(context) || familyId == Guid.Empty || branchId == Guid.Empty ||
            after == Guid.Empty)
            return Unavailable<PrivateRelationshipProposalPage>();

        if (!(await GetCapabilitiesAsync(cancellationToken)).MutationCapabilities
                .Contains(capability))
            return Unavailable<PrivateRelationshipProposalPage>();

        var fullPath = after is { } cursor ? $"{path}?after={cursor:D}" : path;
        using var response = await SendGetSafeAsync(fullPath, GetSessionCookie(context), cancellationToken);
        if (response is null)
            return Unavailable<PrivateRelationshipProposalPage>();
        if (response.StatusCode == HttpStatusCode.NotFound)
            return NotFound<PrivateRelationshipProposalPage>();
        if (response.StatusCode != HttpStatusCode.OK)
            return Unavailable<PrivateRelationshipProposalPage>();

        var page = await ReadJsonAsync<PrivateRelationshipProposalPage>(
            response, MaxResponseBytes, cancellationToken);
        if (page is null || page.Entries is null || page.Entries.Count > MaxInboxEntries ||
            page.Entries.Any(entry => entry is null || entry.ProposalId == Guid.Empty ||
                (entry.Provenance is { } p && (p.RelationshipId == Guid.Empty ||
                    p.FromPersonId == Guid.Empty || p.ToPersonId == Guid.Empty ||
                    string.IsNullOrWhiteSpace(p.Kind) || string.IsNullOrWhiteSpace(p.Category) ||
                    string.IsNullOrWhiteSpace(p.Citation) || p.Citation.Length > MaxCitationLength))) ||
            page.Entries.Select(entry => entry.ProposalId).Distinct().Count() != page.Entries.Count)
            return Unavailable<PrivateRelationshipProposalPage>();
        return Success(page);
    }

    private async Task<PrivateTreeApiResult<PrivateProfileClaim>> SendProfileClaimWriteAsync(
        HttpContext context, string path, object? payload, CancellationToken cancellationToken)
    {
        using var response = await SendProtectedWriteAsync(
            context, HttpMethod.Post, path, payload, cancellationToken);
        if (response is null)
            return Unavailable<PrivateProfileClaim>();
        if (response.StatusCode == HttpStatusCode.NotFound)
            return NotFound<PrivateProfileClaim>();
        if (response.StatusCode != HttpStatusCode.OK)
            return Unavailable<PrivateProfileClaim>();

        var claim = await ReadJsonAsync<PrivateProfileClaim>(response, 4096, cancellationToken);
        return IsValidProfileClaim(claim)
            ? Success(claim!)
            : Unavailable<PrivateProfileClaim>();
    }

    private static bool IsValidProfileClaim(PrivateProfileClaim? claim) =>
        claim is not null &&
        claim.Id != Guid.Empty &&
        claim.FamilyId != Guid.Empty &&
        claim.BranchId != Guid.Empty &&
        claim.PersonId != Guid.Empty &&
        claim.PrincipalId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(claim.State) &&
        claim.State.Length <= 64;

    private async Task<AdvertisedCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken)
    {
        using var response = await SendGetSafeAsync("api/v1/capabilities", null, cancellationToken);
        if (response is null || response.StatusCode != HttpStatusCode.OK)
            return AdvertisedCapabilities.Empty;

        using var capabilities = await ReadJsonAsync<JsonDocument>(
            response, 8192, cancellationToken);
        if (capabilities is null || capabilities.RootElement.ValueKind != JsonValueKind.Object)
            return AdvertisedCapabilities.Empty;

        var membership = ReadCapabilityArray(capabilities.RootElement, "membershipActions",
            static value => value switch
            {
                "invite" => PrivateTreeMembershipAction.Invite,
                "accept" => PrivateTreeMembershipAction.AcceptInvitation,
                "approve" => PrivateTreeMembershipAction.ApproveMember,
                "promote" => PrivateTreeMembershipAction.PromoteAdministrator,
                "revoke" => PrivateTreeMembershipAction.RevokeMember,
                _ => (PrivateTreeMembershipAction?)null
            });
        var mutations = ReadCapabilityArray(capabilities.RootElement, "mutationCapabilities",
            static value => value switch
            {
                "scoped-person-propose" => PrivateTreeMutationCapability.PersonPropose,
                "scoped-person-review" => PrivateTreeMutationCapability.PersonReview,
                "scoped-person-quarantine" => PrivateTreeMutationCapability.PersonQuarantine,
                "scoped-person-undo" => PrivateTreeMutationCapability.PersonUndo,
                "scoped-relationship-propose" => PrivateTreeMutationCapability.RelationshipPropose,
                "scoped-relationship-review" => PrivateTreeMutationCapability.RelationshipReview,
                "scoped-relationship-quarantine" => PrivateTreeMutationCapability.RelationshipQuarantine,
                "scoped-relationship-undo" => PrivateTreeMutationCapability.RelationshipUndo,
                "scoped-relationship-visibility" => PrivateTreeMutationCapability.RelationshipVisibility,
                _ => (PrivateTreeMutationCapability?)null
            });
        var claims = ReadCapabilityArray(capabilities.RootElement, "profileClaimCapabilities",
            static value => value switch
            {
                "propose" => PrivateTreeProfileClaimCapability.Propose,
                "list-pending" => PrivateTreeProfileClaimCapability.ListPending,
                "review" => PrivateTreeProfileClaimCapability.Review,
                "withdraw" => PrivateTreeProfileClaimCapability.Withdraw,
                "audit" => PrivateTreeProfileClaimCapability.Audit,
                _ => (PrivateTreeProfileClaimCapability?)null
            });
        return new(membership, mutations, claims);
    }

    private static IReadOnlySet<T> ReadCapabilityArray<T>(
        JsonElement root, string propertyName, Func<string?, T?> map) where T : struct
    {
        if (!root.TryGetProperty(propertyName, out var array) ||
            array.ValueKind != JsonValueKind.Array)
            return new HashSet<T>();

        return array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => map(item.GetString()))
            .Where(parsed => parsed.HasValue)
            .Select(parsed => parsed!.Value)
            .ToHashSet();
    }

    private async Task<HttpResponseMessage?> SendProtectedWriteAsync(
        HttpContext context, HttpMethod method, string path, object? payload,
        CancellationToken cancellationToken)
    {
        if (!CanConnect(context) || GetSessionCookie(context) is not { } sessionCookie)
            return null;

        var antiforgery = await GetApiAntiforgeryAsync(sessionCookie, cancellationToken);
        if (antiforgery is null)
            return null;

        try
        {
            using var request = new HttpRequestMessage(method, new Uri(_options.ApiBaseUri!, path));
            request.Headers.TryAddWithoutValidation("Cookie",
                sessionCookie + "; " + antiforgery.Value.Cookie);
            request.Headers.TryAddWithoutValidation("Origin",
                _options.ApiBaseUri!.GetLeftPart(UriPartial.Authority));
            request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", antiforgery.Value.Token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            if (payload is not null)
                request.Content = new StringContent(
                    JsonSerializer.Serialize(payload, JsonOptions),
                    Encoding.UTF8, "application/json");
            return await _http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<Guid?> ReadGuidPropertyAsync(
        HttpResponseMessage response, string propertyName, CancellationToken cancellationToken)
    {
        using var json = await ReadJsonAsync<JsonDocument>(response, 4096, cancellationToken);
        return json is not null &&
            json.RootElement.ValueKind == JsonValueKind.Object &&
            json.RootElement.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String &&
            Guid.TryParse(value.GetString(), out var parsedId) &&
            parsedId != Guid.Empty
            ? parsedId
            : null;
    }

    private async Task<HttpResponseMessage?> SendGetSafeAsync(
        string path, string? sessionCookie, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, new Uri(_options.ApiBaseUri!, path));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            if (sessionCookie is not null)
                request.Headers.TryAddWithoutValidation("Cookie", sessionCookie);
            return await _http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<(string Cookie, string Token)?> GetApiAntiforgeryAsync(
        string sessionCookie, CancellationToken cancellationToken)
    {
        using var response = await SendGetSafeAsync("api/v1/csrf", sessionCookie, cancellationToken);
        if (response is null || response.StatusCode != HttpStatusCode.OK)
            return null;

        var cookie = ReadResponseCookie(response, "__Host-FamilyTreeAntiforgery");
        using var json = await ReadJsonAsync<JsonDocument>(response, 4096, cancellationToken);
        if (cookie is null || json is null ||
            json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("requestToken", out var requestToken) ||
            requestToken.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(requestToken.GetString()) ||
            requestToken.GetString()!.Length > 4096 ||
            requestToken.GetString()!.Any(character =>
                !char.IsAscii(character) || char.IsControl(character)))
            return null;
        return (cookie, requestToken.GetString()!);
    }

    private static async Task<T?> ReadJsonAsync<T>(
        HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } contentLength &&
            contentLength > maxBytes)
            return default;
        try
        {
            using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            bodyDeadline.CancelAfter(JsonBodyReadTimeout);
            await using var stream = await response.Content.ReadAsStreamAsync(
                bodyDeadline.Token);
            using var body = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var count = await stream.ReadAsync(buffer, bodyDeadline.Token);
                if (count == 0)
                    break;
                if (body.Length + count > maxBytes)
                    return default;
                await body.WriteAsync(buffer.AsMemory(0, count), bodyDeadline.Token);
            }
            return JsonSerializer.Deserialize<T>(body.ToArray(), JsonOptions);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return default;
        }
        catch (JsonException)
        {
            return default;
        }
        catch (IOException)
        {
            return default;
        }
    }

    private static bool IsValidTree(AuthorizedTreeProjection? tree, Guid centerId)
    {
        if (tree is null || tree.CenterPersonId != centerId ||
            tree.Nodes is null || tree.Edges is null || tree.SiblingConnections is null ||
            tree.Nodes.Count is 0 or > MaxTreeNodes ||
            tree.Edges.Count > MaxTreeEdges ||
            tree.Nodes.Any(node => node is null || node.PersonId == Guid.Empty ||
                string.IsNullOrWhiteSpace(node.DisplayName) ||
                node.DisplayName.Length > MaxDisplayNameLength ||
                node.Generation is < -8 or > 8) ||
            tree.Nodes.Select(node => node.PersonId).Distinct().Count() != tree.Nodes.Count)
            return false;

        var visible = tree.Nodes.Select(node => node.PersonId).ToHashSet();
        if (!visible.Contains(centerId) ||
            tree.Nodes.Single(node => node.PersonId == centerId).Generation != 0 ||
            tree.Edges.Any(edge => edge is null || edge.RelationshipId == Guid.Empty ||
                !Enum.IsDefined(edge.Kind) || !visible.Contains(edge.FromPersonId) ||
                !visible.Contains(edge.ToPersonId) || edge.FromPersonId == edge.ToPersonId) ||
            tree.Edges.Select(edge => edge.RelationshipId).Distinct().Count() != tree.Edges.Count ||
            tree.SiblingConnections.Any(connection => connection is null ||
                connection.FirstPersonId == connection.SecondPersonId ||
                !visible.Contains(connection.FirstPersonId) ||
                !visible.Contains(connection.SecondPersonId)))
            return false;

        return true;
    }

    private bool CanConnect(HttpContext context) =>
        _options.Enabled && _options.ApiBaseUri is not null &&
        context.Request.IsHttps &&
        IsLoopback(context.Connection.RemoteIpAddress) &&
        string.Equals(
            NormalizeHost(context.Request.Host.Host),
            NormalizeHost(_options.ApiBaseUri.Host),
            StringComparison.OrdinalIgnoreCase);

    internal static string? GetSessionCookieFingerprint(HttpContext context)
    {
        var cookie = GetSessionCookie(context);
        if (cookie is null)
            return null;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(cookie)));
    }

    private static string? GetSessionCookie(HttpContext context)
    {
        var header = context.Request.Headers.Cookie.ToString();
        if (header.Length > 16_384 ||
            header.Any(character => !char.IsAscii(character) || char.IsControl(character)))
            return null;

        var selected = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in header.Split(';', StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
                continue;
            var name = part[..separator].Trim();
            var isSessionCookie = name == SessionCookieName ||
                name.StartsWith(SessionCookieName + "C", StringComparison.Ordinal) &&
                name[(SessionCookieName.Length + 1)..].Length > 0 &&
                name[(SessionCookieName.Length + 1)..].All(char.IsAsciiDigit);
            if (!isSessionCookie)
                continue;
            if (!names.Add(name))
                return null;
            selected.Add(part);
        }

        var cookie = string.Join("; ", selected);
        return cookie.Length <= 16_384 && cookie.Length > 0 ? cookie : null;
    }

    private static string? ReadResponseCookie(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies))
            return null;
        var matches = cookies
            .Select(header => header.Split(';', 2)[0].Trim())
            .Where(pair =>
            {
                var separator = pair.IndexOf('=');
                return separator > 0 &&
                    string.Equals(pair[..separator].Trim(), name, StringComparison.Ordinal);
            })
            .Take(2)
            .ToArray();
        return matches.Length == 1 && matches[0].Length <= 4096
            ? matches[0]
            : null;
    }

    private static bool IsLoopback(IPAddress? address) =>
        address is not null && IPAddress.IsLoopback(address);

    private static string NormalizeHost(string host) =>
        host.Trim('[', ']');

    private static PrivateTreeApiStatus Unavailable() =>
        new(false, Array.Empty<string>(), false);

    private static PrivateTreeApiResult<T> Success<T>(T value) =>
        new(PrivateTreeApiResultKind.Success, value);

    private static PrivateTreeApiResult<T> NotFound<T>() =>
        new(PrivateTreeApiResultKind.NotFound, default);

    private static PrivateTreeApiResult<T> Unavailable<T>() =>
        new(PrivateTreeApiResultKind.Unavailable, default);
}
