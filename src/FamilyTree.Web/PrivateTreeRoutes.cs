using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FamilyTree.Domain;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;

namespace FamilyTree.Web;

public sealed record PrivateWorkspaceInbox(
    PrivatePersonProposalPage? PendingPeople = null,
    PrivateRelationshipProposalPage? PendingRelationships = null,
    PrivateRelationshipProposalPage? ApprovedRelationships = null,
    PrivateProfileClaimPage? PendingClaims = null,
    bool Unavailable = false,
    Guid? CurrentPrincipalId = null);

public static class PrivateTreeRoutes
{
    private const int MaxFormBytes = 8192;
    private const string ViewStateCookieName = "FamilyTreePrivateView";
    private static readonly string[] FormFields =
    [
        "__RequestVerificationToken", "action", "familyId", "branchId",
        "query", "centerId", "above", "below", "spouses", "siblings", "social",
        "membershipAction", "targetId", "confirmRevoke", "confirmPromote",
        "displayName", "isLiving", "proposalId", "decision",
        "fromPersonId", "toPersonId", "relationKind", "associationCategory",
        "citation", "relationLabel", "startDate", "endDate",
        "personId", "claimId",
        "peopleAfter", "relAfter", "approvedAfter", "claimsCursor"
    ];
    private static readonly string[] ToggleFields = ["spouses", "siblings", "social"];

    private sealed record SavedTreeView(
        Guid FamilyId, Guid BranchId, Guid CenterId,
        int Above, int Below, bool Spouses, bool Siblings, bool Social);

    public static void Map(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/private", ShowAsync);
        app.MapPost("/private", SubmitAsync);
    }

    private static async Task<IResult> ShowAsync(
        HttpContext context,
        PrivateTreeModeOptions options,
        PrivateTreeApiClient api,
        IAntiforgery antiforgery)
    {
        if (!options.Enabled || !IsLocalRequest(context))
            return Results.NotFound();

        SetPrivacyHeaders(context);
        var token = antiforgery.GetAndStoreTokens(context).RequestToken;
        var status = await api.GetStatusAsync(context, context.RequestAborted);
        if (!status.Available || !status.Authenticated)
        {
            ClearViewCookieIfPresent(context);
            return Results.Content(Render(options, status, token),
                "text/html; charset=utf-8");
        }

        if (TryReadViewCookie(context, out var saved))
        {
            var tree = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                ? await api.ReadTreeAsync(context, saved.FamilyId, saved.BranchId,
                    saved.CenterId, context.RequestAborted,
                    saved.Above, saved.Below, saved.Spouses, saved.Siblings, saved.Social)
                : new PrivateTreeApiResult<AuthorizedTreeProjection>(
                    PrivateTreeApiResultKind.Unavailable, null);
            if (tree.Kind == PrivateTreeApiResultKind.Success && tree.Value is not null)
            {
                return Results.Content(RenderWorkspace(status, token,
                    saved.FamilyId, saved.BranchId, null, null, saved.Above, saved.Below,
                    tree: tree.Value, spouses: saved.Spouses, siblings: saved.Siblings,
                    social: saved.Social), "text/html; charset=utf-8");
            }
            ClearViewCookie(context);
        }
        else
        {
            ClearViewCookieIfPresent(context);
        }

        return Results.Content(Render(options, status, token),
            "text/html; charset=utf-8");
    }

    private static async Task<IResult> SubmitAsync(
        HttpContext context,
        PrivateTreeModeOptions options,
        PrivateTreeApiClient api,
        IAntiforgery antiforgery)
    {
        if (!options.Enabled || !IsLocalRequest(context))
            return Results.NotFound();

        SetPrivacyHeaders(context);
        if (context.Request.ContentLength is null or > MaxFormBytes ||
            context.Request.ContentType is null ||
            !ValidFormContentType(context.Request.ContentType))
            return Results.BadRequest();

        try
        {
            await antiforgery.ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            return Results.BadRequest();
        }

        IFormCollection form;
        try
        {
            form = await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (InvalidDataException)
        {
            return Results.BadRequest();
        }

        if (form.Files.Count != 0 || form.Keys.Any(key => !FormFields.Contains(key,
                StringComparer.Ordinal)) ||
            form.Keys.Count < 4 ||
            !Single(form, "__RequestVerificationToken", out var token) ||
            string.IsNullOrWhiteSpace(token) ||
            !Single(form, "action", out var action) ||
            !Single(form, "familyId", out var familyText) ||
            !Guid.TryParse(familyText, out var familyId) || familyId == Guid.Empty ||
            !Single(form, "branchId", out var branchText) ||
            !Guid.TryParse(branchText, out var branchId) || branchId == Guid.Empty)
            return Results.BadRequest();

        var antiforgeryToken = antiforgery.GetAndStoreTokens(context).RequestToken;
        var status = await api.GetStatusAsync(context, context.RequestAborted);
        if (!status.Available || !status.Authenticated)
        {
            ClearViewCookieIfPresent(context);
            return Results.Content(Render(options, status, antiforgeryToken),
                "text/html; charset=utf-8");
        }

        var above = ReadDepth(form, "above");
        var below = ReadDepth(form, "below");
        var spouses = ReadToggle(form, "spouses", true);
        var siblings = ReadToggle(form, "siblings", true);
        var social = ReadToggle(form, "social", false);
        if (above is null || below is null ||
            spouses is null || siblings is null || social is null)
            return Results.BadRequest();

        Task<AuthorizedTreeProjection?> RestoreTree() =>
            RestoreWorkspaceTreeAsync(context, api, familyId, branchId,
                above.Value, below.Value, spouses.Value, siblings.Value, social.Value);
        var workspaceTree = action is "search" or "membership" or "propose-person" or
            "propose-relationship" or "load-inbox" or "propose-claim" or "review-claim" or
            "withdraw-claim" ? await RestoreTree() : null;

        switch (action)
        {
            case "open":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below"]))
                    return Results.BadRequest();
                ClearViewCookieIfPresent(context);
                return Results.Content(RenderWorkspace(status, antiforgeryToken,
                    familyId, branchId, null, null, above.Value, below.Value,
                    spouses: spouses.Value, siblings: siblings.Value, social: social.Value),
                    "text/html; charset=utf-8");
            case "search":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "query", "above", "below"]))
                    return Results.BadRequest();
                if (!Single(form, "query", out var query) ||
                    string.IsNullOrWhiteSpace(query) || query.Trim().Length is < 2 or > 80)
                    return Results.BadRequest();
                if (!await api.EnsureRegisteredAsync(context, context.RequestAborted))
                    return Results.Content(RenderWorkspace(status, antiforgeryToken,
                        familyId, branchId, query.Trim(), null, above.Value, below.Value,
                        unavailable: true, spouses: spouses.Value, siblings: siblings.Value,
                        social: social.Value), "text/html; charset=utf-8");
                var search = await api.SearchAsync(context, familyId, branchId,
                    query, context.RequestAborted);
                var people = search.Kind == PrivateTreeApiResultKind.Success
                    ? search.Value ?? Array.Empty<AuthorizedPersonSummary>()
                    : Array.Empty<AuthorizedPersonSummary>();
                return Results.Content(RenderWorkspace(status, antiforgeryToken,
                    familyId, branchId, query.Trim(), people, above.Value, below.Value,
                    search.Kind == PrivateTreeApiResultKind.Unavailable,
                    tree: search.Kind == PrivateTreeApiResultKind.Success ? workspaceTree : null,
                    spouses: spouses.Value, siblings: siblings.Value, social: social.Value),
                    "text/html; charset=utf-8");
            case "tree":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "centerId", "above", "below"]))
                    return Results.BadRequest();
                if (!Single(form, "centerId", out var centerText) ||
                    !Guid.TryParse(centerText, out var centerId) || centerId == Guid.Empty)
                    return Results.BadRequest();
                if (!await api.EnsureRegisteredAsync(context, context.RequestAborted))
                    return Results.Content(RenderWorkspace(status, antiforgeryToken,
                        familyId, branchId, null, null, above.Value, below.Value,
                        unavailable: true, spouses: spouses.Value, siblings: siblings.Value,
                        social: social.Value), "text/html; charset=utf-8");
                var tree = await api.ReadTreeAsync(context, familyId, branchId,
                    centerId, context.RequestAborted,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value);
                var accepted = tree.Kind == PrivateTreeApiResultKind.Success &&
                    tree.Value is { } projection &&
                    projection.CenterPersonId == centerId &&
                    projection.Nodes.Any(node => node.PersonId == centerId);
                if (accepted)
                    SetViewCookie(context, new SavedTreeView(familyId, branchId, centerId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value));
                else if (tree.Kind == PrivateTreeApiResultKind.NotFound)
                    ClearViewCookieIfStoredCenter(context, centerId);
                return Results.Content(RenderWorkspace(status, antiforgeryToken,
                    familyId, branchId, null, null, above.Value, below.Value,
                    !accepted, accepted ? tree.Value : null,
                    spouses: spouses.Value, siblings: siblings.Value,
                    social: social.Value),
                    "text/html; charset=utf-8");
            case "membership":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "membershipAction", "targetId"],
                        "confirmRevoke", "confirmPromote"))
                    return Results.BadRequest();
                if (!Single(form, "membershipAction", out var membershipActionText) ||
                    !TryReadMembershipAction(membershipActionText, out var membershipAction) ||
                    !Single(form, "targetId", out var targetText) ||
                    !Guid.TryParse(targetText, out var targetId) || targetId == Guid.Empty ||
                    membershipAction == PrivateTreeMembershipAction.RevokeMember &&
                    (!Single(form, "confirmRevoke", out var revokeConfirmed) ||
                     revokeConfirmed != "true") ||
                    membershipAction != PrivateTreeMembershipAction.RevokeMember &&
                    form.ContainsKey("confirmRevoke") ||
                    membershipAction == PrivateTreeMembershipAction.PromoteAdministrator &&
                    (!Single(form, "confirmPromote", out var promoteConfirmed) ||
                     promoteConfirmed != "true") ||
                    membershipAction != PrivateTreeMembershipAction.PromoteAdministrator &&
                    form.ContainsKey("confirmPromote"))
                    return Results.BadRequest();
                if (!status.SupportsMembership(membershipAction))
                    return Results.Content(RenderWorkspace(status, antiforgeryToken,
                        familyId, branchId, null, null, above.Value, below.Value,
                        membershipMessage: "Membership request unavailable.",
                        spouses: spouses.Value, siblings: siblings.Value,
                        social: social.Value), "text/html; charset=utf-8");
                var membership = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.ManageMembershipAsync(context, familyId,
                        membershipAction, targetId, context.RequestAborted)
                    : new PrivateTreeApiResult<Guid?>(
                        PrivateTreeApiResultKind.Unavailable, null);
                var completed = membership.Kind == PrivateTreeApiResultKind.Success;
                return Results.Content(RenderWorkspace(status, antiforgeryToken,
                    familyId, branchId, null, null, above.Value, below.Value,
                    tree: workspaceTree,
                    membershipMessage: completed ? "Membership action accepted." :
                        "Membership request unavailable.",
                    invitationId: membershipAction == PrivateTreeMembershipAction.Invite
                        ? membership.Value : null,
                    spouses: spouses.Value, siblings: siblings.Value, social: social.Value),
                    "text/html; charset=utf-8");
            case "propose-person":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "displayName"], "isLiving"))
                    return Results.BadRequest();
                if (!Single(form, "displayName", out var displayName) ||
                    string.IsNullOrWhiteSpace(displayName) || displayName.Trim().Length > 200)
                    return Results.BadRequest();
                var isLiving = ReadToggle(form, "isLiving", true);
                if (isLiving is null)
                    return Results.BadRequest();
                if (!status.SupportsMutation(PrivateTreeMutationCapability.PersonPropose))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Editing request unavailable.");
                var proposedPerson = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.ProposePersonAsync(context, familyId, branchId,
                        displayName.Trim(), isLiving.Value, context.RequestAborted)
                    : new PrivateTreeApiResult<Guid?>(PrivateTreeApiResultKind.Unavailable, null);
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    proposedPerson.Kind == PrivateTreeApiResultKind.Success
                        ? "Person proposal submitted for review."
                        : "Editing request unavailable.",
                    proposedPerson.Kind == PrivateTreeApiResultKind.Success
                        ? proposedPerson.Value : null);
            case "propose-relationship":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "fromPersonId", "toPersonId",
                        "relationKind", "associationCategory", "citation"],
                        "relationLabel", "startDate", "endDate"))
                    return Results.BadRequest();
                if (!TryReadGuidField(form, "fromPersonId", out var fromPersonId) ||
                    !TryReadGuidField(form, "toPersonId", out var toPersonId) ||
                    fromPersonId == toPersonId ||
                    !Single(form, "relationKind", out var kindText) ||
                    !TryParseEnumName<RelationKind>(kindText, out var relationKind) ||
                    !Single(form, "associationCategory", out var categoryText) ||
                    !TryParseEnumName<AssociationCategory>(categoryText, out var associationCategory) ||
                    !Single(form, "citation", out var citation) ||
                    string.IsNullOrWhiteSpace(citation) || citation.Trim().Length > 300 ||
                    !TryReadOptionalText(form, "relationLabel", 120, out var relationLabel) ||
                    (relationKind == RelationKind.Other && relationLabel is null) ||
                    !TryReadOptionalDate(form, "startDate", out var startDate) ||
                    !TryReadOptionalDate(form, "endDate", out var endDate) ||
                    (startDate is not null && endDate is not null && endDate < startDate))
                    return Results.BadRequest();
                if (!status.SupportsMutation(PrivateTreeMutationCapability.RelationshipPropose))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Editing request unavailable.");
                var proposedRel = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.ProposeRelationshipAsync(context, familyId, branchId,
                        fromPersonId, toPersonId, relationKind, associationCategory,
                        citation.Trim(), relationLabel, startDate, endDate,
                        context.RequestAborted)
                    : new PrivateTreeApiResult<Guid?>(PrivateTreeApiResultKind.Unavailable, null);
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    proposedRel.Kind == PrivateTreeApiResultKind.Success
                        ? "Relationship proposal submitted for review."
                        : "Editing request unavailable.",
                    proposedRel.Kind == PrivateTreeApiResultKind.Success
                        ? proposedRel.Value : null);
            case "load-inbox":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below"],
                        "peopleAfter", "relAfter", "approvedAfter", "claimsCursor"))
                    return Results.BadRequest();
                if (!TryReadOptionalGuidField(form, "peopleAfter", out var peopleAfter) ||
                    !TryReadOptionalGuidField(form, "relAfter", out var relAfter) ||
                    !TryReadOptionalGuidField(form, "approvedAfter", out var approvedAfter) ||
                    !TryReadOptionalCursor(form, "claimsCursor", out var claimsCursor))
                    return Results.BadRequest();
                if (!HasAnyInboxCapability(status))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Moderation inbox unavailable.");
                if (await api.EnsureRegisteredPrincipalAsync(context, context.RequestAborted)
                    is not { } viewerPrincipalId)
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Moderation inbox unavailable.", inbox: new PrivateWorkspaceInbox(Unavailable: true));
                var inbox = await LoadInboxAsync(context, api, status, familyId, branchId,
                    peopleAfter, relAfter, approvedAfter, claimsCursor, viewerPrincipalId,
                    context.RequestAborted);
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    inbox.Unavailable ? "Moderation inbox unavailable." : "Moderation inbox updated.",
                    inbox: inbox);
            case "review-person":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "proposalId", "decision"]))
                    return Results.BadRequest();
                if (!TryReadGuidField(form, "proposalId", out var reviewPersonId) ||
                    !TryReadDecision(form, out var approvePerson))
                    return Results.BadRequest();
                if (!status.SupportsMutation(PrivateTreeMutationCapability.PersonReview))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Moderation request unavailable.");
                var personReviewed = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.ReviewPersonProposalAsync(context, familyId, branchId,
                        reviewPersonId, approvePerson, context.RequestAborted)
                    : new PrivateTreeApiResult<bool>(PrivateTreeApiResultKind.Unavailable, false);
                workspaceTree = await RestoreTree();
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    personReviewed.Kind == PrivateTreeApiResultKind.Success
                        ? "Person proposal decision recorded."
                        : "Moderation request unavailable.");
            case "undo-person":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "proposalId"]))
                    return Results.BadRequest();
                if (!TryReadGuidField(form, "proposalId", out var undoPersonId))
                    return Results.BadRequest();
                if (!status.SupportsMutation(PrivateTreeMutationCapability.PersonUndo))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Moderation request unavailable.");
                var personUndone = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.UndoPersonProposalAsync(context, familyId, branchId,
                        undoPersonId, context.RequestAborted)
                    : new PrivateTreeApiResult<bool>(PrivateTreeApiResultKind.Unavailable, false);
                workspaceTree = await RestoreTree();
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    personUndone.Kind == PrivateTreeApiResultKind.Success
                        ? "Person proposal undone."
                        : "Moderation request unavailable.");
            case "review-relationship":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "proposalId", "decision"]))
                    return Results.BadRequest();
                if (!TryReadGuidField(form, "proposalId", out var reviewRelId) ||
                    !TryReadDecision(form, out var approveRel))
                    return Results.BadRequest();
                if (!status.SupportsMutation(PrivateTreeMutationCapability.RelationshipReview))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Moderation request unavailable.");
                var relReviewed = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.ReviewRelationshipProposalAsync(context, familyId, branchId,
                        reviewRelId, approveRel, context.RequestAborted)
                    : new PrivateTreeApiResult<bool>(PrivateTreeApiResultKind.Unavailable, false);
                workspaceTree = await RestoreTree();
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    relReviewed.Kind == PrivateTreeApiResultKind.Success
                        ? "Relationship proposal decision recorded."
                        : "Moderation request unavailable.");
            case "undo-relationship":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "proposalId"]))
                    return Results.BadRequest();
                if (!TryReadGuidField(form, "proposalId", out var undoRelId))
                    return Results.BadRequest();
                if (!status.SupportsMutation(PrivateTreeMutationCapability.RelationshipUndo))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Moderation request unavailable.");
                var relUndone = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.UndoRelationshipProposalAsync(context, familyId, branchId,
                        undoRelId, context.RequestAborted)
                    : new PrivateTreeApiResult<bool>(PrivateTreeApiResultKind.Unavailable, false);
                workspaceTree = await RestoreTree();
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    relUndone.Kind == PrivateTreeApiResultKind.Success
                        ? "Relationship proposal undone."
                        : "Moderation request unavailable.");
            case "propose-claim":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "personId"]))
                    return Results.BadRequest();
                if (!TryReadGuidField(form, "personId", out var claimPersonId))
                    return Results.BadRequest();
                if (!status.SupportsProfileClaim(PrivateTreeProfileClaimCapability.Propose))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Profile claim request unavailable.");
                var proposedClaim = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.ProposeProfileClaimAsync(context, familyId, branchId,
                        claimPersonId, context.RequestAborted)
                    : new PrivateTreeApiResult<PrivateProfileClaim>(
                        PrivateTreeApiResultKind.Unavailable, null);
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    proposedClaim.Kind == PrivateTreeApiResultKind.Success
                        ? "Profile claim submitted."
                        : "Profile claim request unavailable.",
                    proposedClaim.Kind == PrivateTreeApiResultKind.Success
                        ? proposedClaim.Value?.Id : null);
            case "review-claim":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "claimId", "decision"]))
                    return Results.BadRequest();
                if (!TryReadGuidField(form, "claimId", out var reviewClaimId) ||
                    !TryReadDecision(form, out var approveClaim))
                    return Results.BadRequest();
                if (!status.SupportsProfileClaim(PrivateTreeProfileClaimCapability.Review))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Profile claim request unavailable.");
                var reviewedClaim = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.ReviewProfileClaimAsync(context, familyId,
                        reviewClaimId, approveClaim, context.RequestAborted)
                    : new PrivateTreeApiResult<PrivateProfileClaim>(
                        PrivateTreeApiResultKind.Unavailable, null);
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    reviewedClaim.Kind == PrivateTreeApiResultKind.Success
                        ? "Profile claim decision recorded."
                        : "Profile claim request unavailable.");
            case "withdraw-claim":
                if (!HasShape(form, ["__RequestVerificationToken", "action", "familyId",
                        "branchId", "above", "below", "claimId"]))
                    return Results.BadRequest();
                if (!TryReadGuidField(form, "claimId", out var withdrawClaimId))
                    return Results.BadRequest();
                if (!status.SupportsProfileClaim(PrivateTreeProfileClaimCapability.Withdraw))
                    return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                        above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                        "Profile claim request unavailable.");
                var withdrawnClaim = await api.EnsureRegisteredAsync(context, context.RequestAborted)
                    ? await api.WithdrawProfileClaimAsync(context, familyId,
                        withdrawClaimId, context.RequestAborted)
                    : new PrivateTreeApiResult<PrivateProfileClaim>(
                        PrivateTreeApiResultKind.Unavailable, null);
                return RenderActionResult(status, antiforgeryToken, familyId, branchId,
                    above.Value, below.Value, spouses.Value, siblings.Value, social.Value,
                    withdrawnClaim.Kind == PrivateTreeApiResultKind.Success
                        ? "Profile claim withdrawn."
                        : "Profile claim request unavailable.");
            default:
                return Results.BadRequest();
        }

        IResult RenderActionResult(
            PrivateTreeApiStatus currentStatus, string? requestToken,
            Guid currentFamilyId, Guid currentBranchId, int currentAbove, int currentBelow,
            bool currentSpouses, bool currentSiblings, bool currentSocial, string message,
            Guid? referenceId = null, PrivateWorkspaceInbox? inbox = null) =>
            RenderWorkspaceActionResult(currentStatus, requestToken, currentFamilyId, currentBranchId,
                currentAbove, currentBelow, currentSpouses, currentSiblings, currentSocial, message,
                referenceId, inbox, workspaceTree);
    }

    private static async Task<AuthorizedTreeProjection?> RestoreWorkspaceTreeAsync(
        HttpContext context, PrivateTreeApiClient api, Guid familyId, Guid branchId,
        int above, int below, bool spouses, bool siblings, bool social)
    {
        if (!TryReadViewCookie(context, out var saved) ||
            saved.FamilyId != familyId || saved.BranchId != branchId ||
            !await api.EnsureRegisteredAsync(context, context.RequestAborted))
            return null;
        var tree = await api.ReadTreeAsync(context, familyId, branchId, saved.CenterId,
            context.RequestAborted, above, below, spouses, siblings, social);
        return tree.Kind == PrivateTreeApiResultKind.Success ? tree.Value : null;
    }

    private static IResult RenderWorkspaceActionResult(
        PrivateTreeApiStatus status,
        string? token,
        Guid familyId,
        Guid branchId,
        int above,
        int below,
        bool spouses,
        bool siblings,
        bool social,
        string message,
        Guid? referenceId = null,
        PrivateWorkspaceInbox? inbox = null,
        AuthorizedTreeProjection? tree = null) =>
        Results.Content(RenderWorkspace(status, token, familyId, branchId, null, null,
            above, below, tree: tree, spouses: spouses, siblings: siblings, social: social,
            actionMessage: message, actionReferenceId: referenceId, inbox: inbox),
            "text/html; charset=utf-8");

    private static async Task<PrivateWorkspaceInbox> LoadInboxAsync(
        HttpContext context,
        PrivateTreeApiClient api,
        PrivateTreeApiStatus status,
        Guid familyId,
        Guid branchId,
        Guid? peopleAfter,
        Guid? relAfter,
        Guid? approvedAfter,
        string? claimsCursor,
        Guid currentPrincipalId,
        CancellationToken cancellationToken)
    {
        PrivatePersonProposalPage? pendingPeople = null;
        PrivateRelationshipProposalPage? pendingRelationships = null;
        PrivateRelationshipProposalPage? approvedRelationships = null;
        PrivateProfileClaimPage? pendingClaims = null;
        var anySucceeded = false;

        if (status.SupportsMutation(PrivateTreeMutationCapability.PersonReview))
        {
            var result = await api.ListPendingPersonProposalsAsync(
                context, familyId, branchId, cancellationToken, peopleAfter);
            if (result.Kind == PrivateTreeApiResultKind.Success)
            {
                pendingPeople = result.Value;
                anySucceeded = true;
            }
        }
        if (status.SupportsMutation(PrivateTreeMutationCapability.RelationshipReview))
        {
            var result = await api.ListPendingRelationshipProposalsAsync(
                context, familyId, branchId, cancellationToken, relAfter);
            if (result.Kind == PrivateTreeApiResultKind.Success)
            {
                pendingRelationships = result.Value;
                anySucceeded = true;
            }
        }
        if (status.SupportsMutation(PrivateTreeMutationCapability.RelationshipUndo))
        {
            var result = await api.ListApprovedRelationshipsForUndoAsync(
                context, familyId, branchId, cancellationToken, approvedAfter);
            if (result.Kind == PrivateTreeApiResultKind.Success)
            {
                approvedRelationships = result.Value;
                anySucceeded = true;
            }
        }
        if (status.SupportsProfileClaim(PrivateTreeProfileClaimCapability.ListPending))
        {
            var result = await api.ListPendingProfileClaimsAsync(
                context, familyId, cancellationToken, claimsCursor);
            if (result.Kind == PrivateTreeApiResultKind.Success)
            {
                pendingClaims = result.Value;
                anySucceeded = true;
            }
        }
        return new(pendingPeople, pendingRelationships, approvedRelationships,
            pendingClaims, Unavailable: !anySucceeded, CurrentPrincipalId: currentPrincipalId);
    }

    private static bool HasAnyInboxCapability(PrivateTreeApiStatus status) =>
        status.SupportsMutation(PrivateTreeMutationCapability.PersonReview) ||
        status.SupportsMutation(PrivateTreeMutationCapability.RelationshipReview) ||
        status.SupportsMutation(PrivateTreeMutationCapability.RelationshipUndo) ||
        status.SupportsProfileClaim(PrivateTreeProfileClaimCapability.ListPending);

    private static string Render(
        PrivateTreeModeOptions options, PrivateTreeApiStatus status, string? token)
    {
        var html = StartPage();
        html.Append("<h1>Private family tree</h1>");
        if (!status.Available)
        {
            html.Append("<p role='status' aria-live='polite' aria-atomic='true'>Private sign-in is unavailable. The configured local API could not be reached securely.</p>");
        }
        else if (!status.Authenticated)
        {
            if (status.SignInProviders.Count == 0)
            {
                html.Append("<p role='status' aria-live='polite' aria-atomic='true'>No sign-in providers are configured. Private access remains unavailable.</p>");
            }
            else
            {
                html.Append("<p>Sign in through the configured identity provider. After sign-in, return to this page.</p><nav aria-label='Sign in'>");
                foreach (var provider in status.SignInProviders)
                {
                    var signIn = new Uri(options.ApiBaseUri!, "auth/login/" + provider);
                    html.Append("<p><a href='").Append(WebUtility.HtmlEncode(signIn.AbsoluteUri))
                        .Append("'>Sign in with ")
                        .Append(provider == "google" ? "Google" : "Microsoft")
                        .Append("</a></p>");
                }
                html.Append("</nav>");
            }
        }
        else
        {
            html.Append("<p role='status' aria-live='polite' aria-atomic='true'>Your sign-in is verified. Family and branch access are checked by the API for each request.</p>");
            AppendScopeForm(html, token, "open", Guid.Empty, Guid.Empty, 4, 4,
                true, true, false,
                includeScopeInputs: true);
            html.Append("<p>Family and branch identifiers are entered manually because the API does not provide authorized family or branch listings. The API decides whether each identifier is accessible.</p>");
        }
        html.Append("<p><a href='/'>Return to FamilyTree</a></p>");
        return EndPage(html);
    }

    internal static string RenderWorkspace(
        PrivateTreeApiStatus status,
        string? token,
        Guid familyId,
        Guid branchId,
        string? query,
        IReadOnlyList<AuthorizedPersonSummary>? people,
        int above,
        int below,
        bool unavailable = false,
        AuthorizedTreeProjection? tree = null,
        string? membershipMessage = null,
        Guid? invitationId = null,
        bool spouses = true,
        bool siblings = true,
        bool social = false,
        string? actionMessage = null,
        Guid? actionReferenceId = null,
        PrivateWorkspaceInbox? inbox = null)
    {
        var html = StartPage();
        html.Append("<h1>Private family tree</h1>")
            .Append("<p role='status' aria-live='polite' aria-atomic='true'>Only records returned by the authenticated API are shown. Unknown, forbidden, or revoked access is not disclosed.</p>");
        if (!status.Available || !status.Authenticated)
        {
            html.Append("<p role='status' aria-live='polite' aria-atomic='true'>The authenticated private API is unavailable. No family data is shown.</p>");
            html.Append("<p><a href='/private'>Return to sign-in</a></p>");
            return EndPage(html);
        }

        AppendScopeForm(html, token, "open", familyId, branchId, above, below,
            spouses, siblings, social,
            includeScopeInputs: true);
        html.Append("<p>Family and branch identifiers are entered manually; access is determined by the API.</p>");
        html.Append("<form method='post' action='/private'>");
        AppendToken(html, token);
        AppendHidden(html, "action", "search");
        AppendHidden(html, "familyId", familyId.ToString("D"));
        AppendHidden(html, "branchId", branchId.ToString("D"));
        AppendHidden(html, "above", above.ToString(CultureInfo.InvariantCulture));
        AppendHidden(html, "below", below.ToString(CultureInfo.InvariantCulture));
        AppendToggleValues(html, spouses, siblings, social);
        var searchId = tree is null ? "visible-search" : "tree-search";
        html.Append("<label for='").Append(searchId).Append("'>Search visible people</label>")
            .Append("<input id='").Append(searchId).Append("' name='query' type='search' minlength='2' maxlength='80' required value='")
            .Append(WebUtility.HtmlEncode(unavailable ? "" : query ?? "")).Append("'>")
            .Append("<button type='submit'>Search</button></form>");

        if (unavailable)
        {
            html.Append("<p role='status' aria-live='polite' aria-atomic='true'>Private records are unavailable. Try again or check the selected family and branch.</p>");
        }
        else if (people is not null)
        {
            if (people.Count == 0)
                html.Append("<p role='status' aria-live='polite' aria-atomic='true' tabindex='-1' autofocus>No authorized people matched this search.</p>");
            else
            {
                html.Append("<h2 tabindex='-1' autofocus>Authorized search results</h2><ul>");
                foreach (var person in people)
                {
                    html.Append("<li>").Append(WebUtility.HtmlEncode(person.DisplayName));
                    AppendRecenterForm(html, token, familyId, branchId,
                        person.PersonId, above, below, spouses, siblings, social,
                        "Center on " + person.DisplayName);
                    html.Append("</li>");
                }
                html.Append("</ul>");
            }
        }

        if (membershipMessage is not null)
        {
            html.Append("<p role='status' aria-live='polite' aria-atomic='true' tabindex='-1' autofocus>")
                .Append(WebUtility.HtmlEncode(membershipMessage));
            if (invitationId is { } createdInvitation)
                html.Append(" Invitation ID: <code>")
                    .Append(WebUtility.HtmlEncode(createdInvitation.ToString("D")))
                    .Append("</code>");
            html.Append("</p>");
        }

        if (actionMessage is not null)
        {
            html.Append("<p role='status' aria-live='polite' aria-atomic='true' tabindex='-1' autofocus>")
                .Append(WebUtility.HtmlEncode(actionMessage));
            if (actionReferenceId is { } refId)
                html.Append(" Reference ID: <code>")
                    .Append(WebUtility.HtmlEncode(refId.ToString("D")))
                    .Append("</code>");
            html.Append("</p>");
        }

        if (tree is not null)
            AppendTree(html, token, familyId, branchId, tree, above, below,
                spouses, siblings, social, focusCenter: query is null &&
                    membershipMessage is null && actionMessage is null);

        AppendEditingControls(html, token, familyId, branchId, above, below,
            spouses, siblings, social, status.MutationCapabilities);
        AppendModerationInbox(html, token, familyId, branchId, above, below,
            spouses, siblings, social, status, inbox);
        AppendProfileClaimControls(html, token, familyId, branchId, above, below,
            spouses, siblings, social, status.ProfileClaimCapabilities, inbox?.PendingClaims,
            inbox?.CurrentPrincipalId);
        AppendMembershipControls(html, token, familyId, branchId, above, below,
            spouses, siblings, social, status.MembershipActions);
        html.Append("<p><a href='/'>Return to FamilyTree</a></p>");
        return EndPage(html);
    }

    private static void AppendScopeForm(
        StringBuilder html,
        string? token,
        string action,
        Guid familyId,
        Guid branchId,
        int above,
        int below,
        bool spouses,
        bool siblings,
        bool social,
        bool includeScopeInputs)
    {
        html.Append("<form method='post' action='/private'>");
        AppendToken(html, token);
        AppendHidden(html, "action", action);
        if (includeScopeInputs)
        {
            html.Append("<fieldset><legend>Select family and branch</legend>")
                .Append("<label for='family-id'>Family ID</label>")
                .Append("<input id='family-id' name='familyId' type='text' inputmode='text' autocomplete='off' required value='")
                .Append(familyId == Guid.Empty ? "" : familyId.ToString("D")).Append("'>")
                .Append("<label for='branch-id'>Branch ID</label>")
                .Append("<input id='branch-id' name='branchId' type='text' inputmode='text' autocomplete='off' required value='")
                .Append(branchId == Guid.Empty ? "" : branchId.ToString("D")).Append("'>")
                .Append("</fieldset>");
        }
        AppendHidden(html, "above", above.ToString(CultureInfo.InvariantCulture));
        AppendHidden(html, "below", below.ToString(CultureInfo.InvariantCulture));
        AppendDisplayToggles(html, spouses, siblings, social);
        html.Append("<button type='submit'>Open family and branch</button></form>");
    }

    private static void AppendTree(
        StringBuilder html,
        string? token,
        Guid familyId,
        Guid branchId,
        AuthorizedTreeProjection tree,
        int above,
        int below,
        bool spouses,
        bool siblings,
        bool social,
        bool focusCenter)
    {
        var depthNodes = tree.Nodes.Where(node =>
            node.Generation >= -above && node.Generation <= below).ToArray();
        var depthVisible = depthNodes.Select(node => node.PersonId).ToHashSet();
        var parentEdges = tree.Edges.Where(edge =>
            edge.Kind == RelationKind.Parent &&
            depthVisible.Contains(edge.FromPersonId) &&
            depthVisible.Contains(edge.ToPersonId)).ToArray();
        var parentsOf = new Dictionary<Guid, List<Guid>>();
        var childrenOf = new Dictionary<Guid, List<Guid>>();
        static void AddNeighbor(Dictionary<Guid, List<Guid>> adjacency,
            Guid from, Guid to)
        {
            if (!adjacency.TryGetValue(from, out var neighbors))
                adjacency[from] = neighbors = [];
            neighbors.Add(to);
        }
        foreach (var edge in parentEdges)
        {
            AddNeighbor(parentsOf, edge.ToPersonId, edge.FromPersonId);
            AddNeighbor(childrenOf, edge.FromPersonId, edge.ToPersonId);
        }

        var included = new Dictionary<Guid, int> { [tree.CenterPersonId] = 0 };
        void Traverse(Dictionary<Guid, List<Guid>> adjacency, int limit, bool aboveCenter)
        {
            var frontier = new HashSet<Guid> { tree.CenterPersonId };
            var visited = new HashSet<Guid> { tree.CenterPersonId };
            for (var generation = 1; generation <= limit && frontier.Count > 0; generation++)
            {
                var next = new HashSet<Guid>();
                foreach (var personId in frontier.Where(adjacency.ContainsKey))
                {
                    foreach (var relative in adjacency[personId].Where(visited.Add))
                    {
                        included.TryAdd(relative, aboveCenter ? -generation : generation);
                        next.Add(relative);
                    }
                }
                frontier = next;
            }
        }
        Traverse(parentsOf, above, aboveCenter: true);
        Traverse(childrenOf, below, aboveCenter: false);

        if (siblings)
        {
            var explicitSiblingEdges = tree.Edges.Where(edge =>
                edge.Kind == RelationKind.Sibling &&
                depthVisible.Contains(edge.FromPersonId) &&
                depthVisible.Contains(edge.ToPersonId)).ToArray();
            var siblingAdjacency = new Dictionary<Guid, List<Guid>>();
            foreach (var edge in explicitSiblingEdges)
            {
                AddNeighbor(siblingAdjacency, edge.FromPersonId, edge.ToPersonId);
                AddNeighbor(siblingAdjacency, edge.ToPersonId, edge.FromPersonId);
            }
            foreach (var connection in tree.SiblingConnections.Where(connection =>
                         depthVisible.Contains(connection.FirstPersonId) &&
                         depthVisible.Contains(connection.SecondPersonId)))
            {
                AddNeighbor(siblingAdjacency, connection.FirstPersonId,
                    connection.SecondPersonId);
                AddNeighbor(siblingAdjacency, connection.SecondPersonId,
                    connection.FirstPersonId);
            }
            foreach (var personId in included.Keys.ToArray()
                         .Where(siblingAdjacency.ContainsKey))
            {
                foreach (var sibling in siblingAdjacency[personId])
                    included.TryAdd(sibling, included[personId]);
            }
            foreach (var personId in included.Keys.ToArray()
                         .Where(parentsOf.ContainsKey))
                foreach (var parentId in parentsOf[personId]
                             .Where(childrenOf.ContainsKey))
                    foreach (var sibling in childrenOf[parentId]
                                 .Where(id => id != personId))
                        included.TryAdd(sibling, included[personId]);
        }

        if (spouses)
            AddOptionalRelatives(tree.Edges, included, depthVisible,
                edge => edge.Kind is RelationKind.Spouse or RelationKind.Partner);
        if (social)
            AddOptionalRelatives(tree.Edges, included, depthVisible,
                edge => edge.Kind is RelationKind.Friend or RelationKind.Neighbor or
                    RelationKind.Mentor or RelationKind.Other);

        var visible = included.Keys.ToHashSet();
        var edges = tree.Edges.Where(edge =>
            visible.Contains(edge.FromPersonId) &&
            visible.Contains(edge.ToPersonId) &&
            IsDisplayed(edge.Kind, spouses, siblings, social)).ToArray();
        var siblingConnections = siblings
            ? tree.SiblingConnections.Where(connection =>
                visible.Contains(connection.FirstPersonId) &&
                visible.Contains(connection.SecondPersonId)).ToArray()
            : [];
        var nodes = depthNodes.Where(node => visible.Contains(node.PersonId)).ToArray();
        var graph = new PersonTreeProjection(tree.CenterPersonId,
            nodes.Select(node => new PersonTreeNode(
                new Person(node.PersonId, node.DisplayName), included[node.PersonId])).ToArray(),
            edges.Where(edge => visible.Contains(edge.FromPersonId) &&
                visible.Contains(edge.ToPersonId))
                .Select(edge => new Relationship(edge.RelationshipId, edge.FromPersonId,
                    edge.ToPersonId, edge.Kind)).ToArray(),
            siblingConnections.Where(connection =>
                visible.Contains(connection.FirstPersonId) &&
                visible.Contains(connection.SecondPersonId)).ToArray());
        var options = new TreeOptions(above, below, spouses, siblings, social);
        var centerNode = nodes.FirstOrDefault(node => node.PersonId == tree.CenterPersonId);
        if (centerNode is not null)
            html.Append("<p id='current-center' tabindex='-1'")
                .Append(focusCenter ? " autofocus" : "")
                .Append(">Current center: ")
                .Append(WebUtility.HtmlEncode(centerNode.DisplayName))
                .Append(". This diagram has no person links. Arrow keys scroll the focused diagram. ")
                .Append("The visible people and relationship tables are the screen-reader alternative. ")
                .Append("Use Tab or a tap on a Center on button to recenter.</p>");
        html.Append("<a class='skip' href='#visible-people'>Skip to visible people</a>");
        html.Append(FictionalSvgTree.Render(graph, options, "/private", false,
            recenterLinks: false));
        html.Append("<form method='post' action='/private' aria-label='Tree depth controls'>");
        AppendToken(html, token);
        AppendHidden(html, "action", "tree");
        AppendHidden(html, "familyId", familyId.ToString("D"));
        AppendHidden(html, "branchId", branchId.ToString("D"));
        if (centerNode is not null)
            AppendHidden(html, "centerId", centerNode.PersonId.ToString("D"));
        AppendDepthSelect(html, "above", "Generations above", above);
        AppendDepthSelect(html, "below", "Generations below", below);
        AppendDisplayToggles(html, spouses, siblings, social, "tree");
        html.Append("<button type='submit'>Update depth</button></form>")
            .Append("<h2 id='visible-people' tabindex='-1'>Visible people</h2>")
            .Append("<table><caption>Authorized people in the selected generations. Center on buttons are the keyboard and touch controls.</caption>")
            .Append("<thead><tr><th scope='col'>Person</th><th scope='col'>Relative generation</th><th scope='col'>Action</th></tr></thead><tbody>");
        foreach (var node in nodes)
        {
            var current = node.PersonId == tree.CenterPersonId;
            html.Append(current ? "<tr aria-current='true'><td>" : "<tr><td>")
                .Append(WebUtility.HtmlEncode(node.DisplayName));
            if (current)
                html.Append(" (current center)");
            html.Append("</td><td>").Append(included[node.PersonId].ToString(CultureInfo.InvariantCulture))
                .Append("</td><td>");
            AppendRecenterForm(html, token, familyId, branchId, node.PersonId,
                above, below, spouses, siblings, social,
                "Center on " + node.DisplayName);
            html.Append("</td></tr>");
        }
        html.Append("</tbody></table>");
        AppendVisibleRelationships(html, nodes, edges, siblingConnections);
        if ((above > 4 || below > 4) && !nodes.Any(node => Math.Abs(node.Generation) > 4))
            html.Append("<p role='status' aria-live='polite' aria-atomic='true'>Requested depths up to 8 generations were forwarded to the API; displayed results are bounded by what the API returned.</p>");
    }

    private static void AppendVisibleRelationships(
        StringBuilder html,
        IReadOnlyList<AuthorizedTreeNode> nodes,
        IReadOnlyList<AuthorizedTreeEdge> edges,
        IReadOnlyList<InferredSiblingConnection> siblingConnections)
    {
        var names = new Dictionary<Guid, string>(nodes.Count);
        foreach (var node in nodes)
            names.TryAdd(node.PersonId, node.DisplayName);
        html.Append("<h2 id='visible-relationships'>Visible relationships</h2>")
            .Append("<table><caption>Relationships among visible people. This list is the keyboard and screen-reader alternative to diagram lines.</caption>")
            .Append("<thead><tr><th scope='col'>Kind</th><th scope='col'>From</th><th scope='col'>To</th></tr></thead><tbody>");
        var wrote = false;
        foreach (var edge in edges)
        {
            if (!names.TryGetValue(edge.FromPersonId, out var from) ||
                !names.TryGetValue(edge.ToPersonId, out var to))
                continue;
            wrote = true;
            html.Append("<tr><td>").Append(edge.Kind)
                .Append("</td><td>").Append(WebUtility.HtmlEncode(from))
                .Append("</td><td>").Append(WebUtility.HtmlEncode(to))
                .Append("</td></tr>");
        }
        foreach (var connection in siblingConnections)
        {
            if (!names.TryGetValue(connection.FirstPersonId, out var first) ||
                !names.TryGetValue(connection.SecondPersonId, out var second))
                continue;
            wrote = true;
            html.Append("<tr><td>Inferred sibling</td><td>")
                .Append(WebUtility.HtmlEncode(first))
                .Append("</td><td>").Append(WebUtility.HtmlEncode(second))
                .Append("</td></tr>");
        }
        if (!wrote)
            html.Append("<tr><td colspan='3'>No visible relationships.</td></tr>");
        html.Append("</tbody></table>");
    }

    private static void AppendRecenterForm(
        StringBuilder html,
        string? token,
        Guid familyId,
        Guid branchId,
        Guid centerId,
        int above,
        int below,
        bool spouses,
        bool siblings,
        bool social,
        string label)
    {
        html.Append("<form method='post' action='/private' aria-label='")
            .Append(WebUtility.HtmlEncode(label)).Append("'>");
        AppendToken(html, token);
        AppendHidden(html, "action", "tree");
        AppendHidden(html, "familyId", familyId.ToString("D"));
        AppendHidden(html, "branchId", branchId.ToString("D"));
        AppendHidden(html, "centerId", centerId.ToString("D"));
        AppendHidden(html, "above", above.ToString(CultureInfo.InvariantCulture));
        AppendHidden(html, "below", below.ToString(CultureInfo.InvariantCulture));
        AppendToggleValues(html, spouses, siblings, social);
        html.Append("<button type='submit'>")
            .Append(WebUtility.HtmlEncode(label)).Append("</button></form>");
    }

    private static void AppendDepthSelect(StringBuilder html,
        string name, string label, int value)
    {
        html.Append("<label for='").Append(name).Append("'>")
            .Append(label).Append("</label><select id='").Append(name)
            .Append("' name='").Append(name).Append("'>");
        for (var depth = 0; depth <= 8; depth++)
            html.Append("<option value='").Append(depth)
                .Append(depth == value ? "' selected>" : "'>")
                .Append(depth).Append("</option>");
        html.Append("</select>");
    }

    private static void AppendDisplayToggles(
        StringBuilder html, bool spouses, bool siblings, bool social, string idPrefix = "scope")
    {
        html.Append("<fieldset><legend>Displayed relationship types</legend>");
        AppendToggleSelect(html, "spouses", "Spouses and partners", spouses,
            idPrefix + "-spouses");
        AppendToggleSelect(html, "siblings", "Sibling branches", siblings,
            idPrefix + "-siblings");
        AppendToggleSelect(html, "social", "Social connections", social,
            idPrefix + "-social");
        html.Append("</fieldset>");
    }

    private static void AppendToggleSelect(
        StringBuilder html, string name, string label, bool enabled, string id)
    {
        html.Append("<label for='").Append(id).Append("'>")
            .Append(label).Append("</label><select id='").Append(id)
            .Append("' name='").Append(name).Append("'>")
            .Append("<option value='true'").Append(enabled ? " selected>" : ">")
            .Append("Show</option><option value='false'")
            .Append(enabled ? ">" : " selected>")
            .Append("Hide</option></select>");
    }

    private static void AppendToggleValues(
        StringBuilder html, bool spouses, bool siblings, bool social)
    {
        AppendHidden(html, "spouses", spouses.ToString().ToLowerInvariant());
        AppendHidden(html, "siblings", siblings.ToString().ToLowerInvariant());
        AppendHidden(html, "social", social.ToString().ToLowerInvariant());
    }

    private static void AppendWorkspaceContext(
        StringBuilder html, string? token, string action,
        Guid familyId, Guid branchId, int above, int below,
        bool spouses, bool siblings, bool social)
    {
        AppendToken(html, token);
        AppendHidden(html, "action", action);
        AppendHidden(html, "familyId", familyId.ToString("D"));
        AppendHidden(html, "branchId", branchId.ToString("D"));
        AppendHidden(html, "above", above.ToString(CultureInfo.InvariantCulture));
        AppendHidden(html, "below", below.ToString(CultureInfo.InvariantCulture));
        AppendToggleValues(html, spouses, siblings, social);
    }

    private static void AppendEditingControls(
        StringBuilder html,
        string? token,
        Guid familyId,
        Guid branchId,
        int above,
        int below,
        bool spouses,
        bool siblings,
        bool social,
        IReadOnlySet<PrivateTreeMutationCapability>? capabilities)
    {
        if (capabilities is null)
            return;
        var canProposePerson = capabilities.Contains(PrivateTreeMutationCapability.PersonPropose);
        var canProposeRel = capabilities.Contains(PrivateTreeMutationCapability.RelationshipPropose);
        if (!canProposePerson && !canProposeRel)
            return;

        html.Append("<section aria-labelledby='editing-controls'><h2 id='editing-controls'>Propose genealogy edits</h2>")
            .Append("<p>Submitted proposals stay pending until an independent authorized moderator approves them.</p>");

        if (canProposePerson)
        {
            html.Append("<form method='post' action='/private' aria-label='Propose person'>");
            AppendWorkspaceContext(html, token, "propose-person",
                familyId, branchId, above, below, spouses, siblings, social);
            html.Append("<label for='propose-person-name'>Display name</label>")
                .Append("<input id='propose-person-name' name='displayName' type='text' maxlength='200' autocomplete='off' required>")
                .Append("<label for='propose-person-living'>Living status</label>")
                .Append("<select id='propose-person-living' name='isLiving'>")
                .Append("<option value='true' selected>Living</option>")
                .Append("<option value='false'>Historical / deceased</option></select>")
                .Append("<button type='submit'>Propose person</button></form>");
        }

        if (canProposeRel)
        {
            html.Append("<form method='post' action='/private' aria-label='Propose relationship'>");
            AppendWorkspaceContext(html, token, "propose-relationship",
                familyId, branchId, above, below, spouses, siblings, social);
            html.Append("<label for='rel-from'>From person ID</label>")
                .Append("<input id='rel-from' name='fromPersonId' type='text' autocomplete='off' required>")
                .Append("<label for='rel-to'>To person ID</label>")
                .Append("<input id='rel-to' name='toPersonId' type='text' autocomplete='off' required>")
                .Append("<label for='rel-kind'>Relationship kind</label>")
                .Append("<select id='rel-kind' name='relationKind'>")
                .Append("<option value='Parent'>Parent</option>")
                .Append("<option value='Spouse'>Spouse</option>")
                .Append("<option value='Partner'>Partner</option>")
                .Append("<option value='Sibling'>Sibling</option>")
                .Append("<option value='Friend'>Friend</option>")
                .Append("<option value='Neighbor'>Neighbor</option>")
                .Append("<option value='Mentor'>Mentor</option>")
                .Append("<option value='Other'>Other</option></select>")
                .Append("<label for='rel-category'>Association category</label>")
                .Append("<select id='rel-category' name='associationCategory'>")
                .Append("<option value='Genealogical'>Genealogical</option>")
                .Append("<option value='Social'>Social</option></select>")
                .Append("<label for='rel-citation'>Source citation</label>")
                .Append("<input id='rel-citation' name='citation' type='text' maxlength='300' autocomplete='off' required>")
                .Append("<label for='rel-label'>Custom label (required for Other)</label>")
                .Append("<input id='rel-label' name='relationLabel' type='text' maxlength='120' autocomplete='off'>")
                .Append("<label for='rel-start'>Start date (optional)</label>")
                .Append("<input id='rel-start' name='startDate' type='date'>")
                .Append("<label for='rel-end'>End date (optional)</label>")
                .Append("<input id='rel-end' name='endDate' type='date'>")
                .Append("<button type='submit'>Propose relationship</button></form>");
        }

        html.Append("</section>");
    }

    private static void AppendModerationInbox(
        StringBuilder html,
        string? token,
        Guid familyId,
        Guid branchId,
        int above,
        int below,
        bool spouses,
        bool siblings,
        bool social,
        PrivateTreeApiStatus status,
        PrivateWorkspaceInbox? inbox)
    {
        var canReviewPerson = status.SupportsMutation(PrivateTreeMutationCapability.PersonReview);
        var canUndoPerson = status.SupportsMutation(PrivateTreeMutationCapability.PersonUndo);
        var canReviewRel = status.SupportsMutation(PrivateTreeMutationCapability.RelationshipReview);
        var canUndoRel = status.SupportsMutation(PrivateTreeMutationCapability.RelationshipUndo);
        if (!canReviewPerson && !canUndoPerson && !canReviewRel && !canUndoRel)
            return;

        html.Append("<section aria-labelledby='moderation-inbox'><h2 id='moderation-inbox'>Moderation inbox</h2>")
            .Append("<p>Independent moderator approval is enforced by the API; authors cannot approve their own proposals.</p>");

        if (HasAnyInboxCapability(status))
        {
            html.Append("<form method='post' action='/private'>");
            AppendWorkspaceContext(html, token, "load-inbox",
                familyId, branchId, above, below, spouses, siblings, social);
            html.Append("<button type='submit'>Load moderation inbox</button></form>");
        }

        if (canReviewPerson)
        {
            if (inbox?.PendingPeople is { } peoplePage)
            {
                html.Append("<h3>Pending person proposals</h3>");
                if (peoplePage.Entries.Count == 0)
                    html.Append("<p>No pending person proposals.</p>");
                else
                {
                    html.Append("<table><caption>Pending person proposals</caption>")
                        .Append("<thead><tr><th scope='col'>Proposed person</th><th scope='col'>Proposal ID</th><th scope='col'>Decision</th></tr></thead><tbody>");
                    foreach (var entry in peoplePage.Entries)
                    {
                        html.Append("<tr><td><strong>").Append(WebUtility.HtmlEncode(entry.DisplayName))
                            .Append("</strong><br>New person: <code>").Append(entry.PersonId.ToString("D"))
                            .Append("</code><br>Living status: ").Append(entry.IsLiving ? "Living" : "Historical / deceased")
                            .Append("</td><td><code>").Append(entry.ProposalId.ToString("D"))
                            .Append("</code></td><td>");
                        if (inbox.CurrentPrincipalId == entry.SubmittedBy)
                            html.Append("Your proposal; independent review required.");
                        else
                            AppendDecisionButtons(html, token, "review-person", "proposalId",
                                entry.ProposalId, familyId, branchId, above, below,
                                spouses, siblings, social);
                        html.Append("</td></tr>");
                    }
                    html.Append("</tbody></table>");
                }
                if (peoplePage.NextCursor is { } nextPeopleCursor)
                    AppendNextPageForm(html, token, "peopleAfter", nextPeopleCursor.ToString("D"),
                        "Next page of person proposals",
                        familyId, branchId, above, below, spouses, siblings, social);
            }
            AppendDirectDecisionForm(html, token, "review-person", "proposalId",
                "Person proposal ID", "Review person proposal",
                familyId, branchId, above, below, spouses, siblings, social);
        }

        if (canUndoPerson)
        {
            AppendDirectUndoForm(html, token, "undo-person", "Person proposal ID to undo",
                "Undo person proposal", familyId, branchId, above, below,
                spouses, siblings, social);
        }

        if (canReviewRel)
        {
            if (inbox?.PendingRelationships is { } relPage)
            {
                html.Append("<h3>Pending relationship proposals</h3>");
                if (relPage.Entries.Count == 0)
                    html.Append("<p>No pending relationship proposals.</p>");
                else
                {
                    html.Append("<table><caption>Pending relationship proposals</caption>")
                        .Append("<thead><tr><th scope='col'>Details</th><th scope='col'>Proposal ID</th><th scope='col'>Decision</th></tr></thead><tbody>");
                    foreach (var entry in relPage.Entries)
                    {
                        html.Append("<tr><td>");
                        var readable = !entry.ContentUnreadable && entry.Provenance is not null;
                        if (readable)
                            AppendRelationshipProvenanceDetails(html, entry.Provenance!);
                        else
                            html.Append("Unreadable proposal content");
                        html.Append("</td><td><code>").Append(entry.ProposalId.ToString("D"))
                            .Append("</code></td><td>");
                        if (!readable)
                            html.Append("Requires quarantine");
                        else if (inbox.CurrentPrincipalId == entry.SubmittedBy)
                            html.Append("Your proposal; independent review required.");
                        else
                            AppendDecisionButtons(html, token, "review-relationship", "proposalId",
                                entry.ProposalId, familyId, branchId, above, below,
                                spouses, siblings, social);
                        html.Append("</td></tr>");
                    }
                    html.Append("</tbody></table>");
                }
                if (relPage.NextCursor is { } nextRelCursor)
                    AppendNextPageForm(html, token, "relAfter", nextRelCursor.ToString("D"),
                        "Next page of relationship proposals",
                        familyId, branchId, above, below, spouses, siblings, social);
            }
            AppendDirectDecisionForm(html, token, "review-relationship", "proposalId",
                "Relationship proposal ID", "Review relationship proposal",
                familyId, branchId, above, below, spouses, siblings, social);
        }

        if (canUndoRel)
        {
            if (inbox?.ApprovedRelationships is { } approvedPage)
            {
                if (approvedPage.Entries.Count > 0)
                {
                    html.Append("<h3>Approved relationships eligible for undo</h3>")
                        .Append("<table><caption>Approved relationships</caption>")
                        .Append("<thead><tr><th scope='col'>Details</th><th scope='col'>Proposal ID</th><th scope='col'>Action</th></tr></thead><tbody>");
                    foreach (var entry in approvedPage.Entries)
                    {
                        html.Append("<tr><td>");
                        if (!entry.ContentUnreadable && entry.Provenance is { } p)
                            AppendRelationshipProvenanceDetails(html, p);
                        else
                            html.Append("Approved relationship");
                        html.Append("</td><td><code>").Append(entry.ProposalId.ToString("D"))
                            .Append("</code></td><td><form method='post' action='/private'>");
                        AppendWorkspaceContext(html, token, "undo-relationship",
                            familyId, branchId, above, below, spouses, siblings, social);
                        AppendHidden(html, "proposalId", entry.ProposalId.ToString("D"));
                        html.Append("<button type='submit'>Undo</button></form></td></tr>");
                    }
                    html.Append("</tbody></table>");
                }
                if (approvedPage.NextCursor is { } nextApprovedCursor)
                    AppendNextPageForm(html, token, "approvedAfter", nextApprovedCursor.ToString("D"),
                        "Next page of approved relationships",
                        familyId, branchId, above, below, spouses, siblings, social);
            }
            AppendDirectUndoForm(html, token, "undo-relationship",
                "Relationship proposal ID to undo", "Undo relationship proposal",
                familyId, branchId, above, below, spouses, siblings, social);
        }

        html.Append("</section>");
    }

    private static void AppendRelationshipProvenanceDetails(
        StringBuilder html, PrivateRelationshipProvenance provenance)
    {
        html.Append("Kind: ").Append(WebUtility.HtmlEncode(provenance.Kind))
            .Append(" (").Append(WebUtility.HtmlEncode(provenance.Category)).Append(") From ")
            .Append("<code>").Append(provenance.FromPersonId.ToString("D"))
            .Append("</code> to <code>").Append(provenance.ToPersonId.ToString("D"))
            .Append("</code>");
        if (!string.IsNullOrWhiteSpace(provenance.Label))
            html.Append(" [").Append(WebUtility.HtmlEncode(provenance.Label)).Append(']');
        if (provenance.StartDate is not null || provenance.EndDate is not null)
        {
            html.Append(" (")
                .Append(provenance.StartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "?")
                .Append(" to ")
                .Append(provenance.EndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "?")
                .Append(')');
        }
        html.Append(" — ").Append(WebUtility.HtmlEncode(provenance.Citation));
    }

    private static void AppendProfileClaimControls(
        StringBuilder html,
        string? token,
        Guid familyId,
        Guid branchId,
        int above,
        int below,
        bool spouses,
        bool siblings,
        bool social,
        IReadOnlySet<PrivateTreeProfileClaimCapability>? capabilities,
        PrivateProfileClaimPage? pendingClaims,
        Guid? currentPrincipalId)
    {
        if (capabilities is null)
            return;
        var canPropose = capabilities.Contains(PrivateTreeProfileClaimCapability.Propose);
        var canList = capabilities.Contains(PrivateTreeProfileClaimCapability.ListPending);
        var canReview = capabilities.Contains(PrivateTreeProfileClaimCapability.Review);
        var canWithdraw = capabilities.Contains(PrivateTreeProfileClaimCapability.Withdraw);
        if (!canPropose && !canList && !canReview && !canWithdraw)
            return;

        html.Append("<section aria-labelledby='profile-claims'><h2 id='profile-claims'>Profile claims</h2>")
            .Append("<p>Members may claim their own living profile subject to independent review.</p>");

        if (canPropose)
        {
            html.Append("<form method='post' action='/private' aria-label='Submit profile claim'>");
            AppendWorkspaceContext(html, token, "propose-claim",
                familyId, branchId, above, below, spouses, siblings, social);
            html.Append("<label for='claim-person-id'>Person ID to claim</label>")
                .Append("<input id='claim-person-id' name='personId' type='text' autocomplete='off' required>")
                .Append("<button type='submit'>Submit profile claim</button></form>");
        }

        if (canList)
        {
            html.Append("<form method='post' action='/private'>");
            AppendWorkspaceContext(html, token, "load-inbox",
                familyId, branchId, above, below, spouses, siblings, social);
            html.Append("<button type='submit'>List pending profile claims</button></form>");

            if (pendingClaims is not null)
            {
                if (pendingClaims.Claims.Count == 0)
                    html.Append("<p>No pending profile claims.</p>");
                else
                {
                    html.Append("<table><caption>Pending profile claims</caption>")
                        .Append("<thead><tr><th scope='col'>Claim ID</th><th scope='col'>Branch ID</th><th scope='col'>Target person ID</th><th scope='col'>Claimant principal ID</th><th scope='col'>State</th><th scope='col'>Actions</th></tr></thead><tbody>");
                    foreach (var claim in pendingClaims.Claims)
                    {
                        html.Append("<tr><td><code>").Append(claim.Id.ToString("D"))
                            .Append("</code></td><td><code>").Append(claim.BranchId.ToString("D"))
                            .Append("</code></td><td><code>").Append(claim.PersonId.ToString("D"))
                            .Append("</code></td><td><code>").Append(claim.PrincipalId.ToString("D"))
                            .Append("</code></td><td>").Append(WebUtility.HtmlEncode(claim.State))
                            .Append("</td><td>");
                        var isOwnClaim = currentPrincipalId == claim.PrincipalId;
                        if (canReview && !isOwnClaim)
                            AppendDecisionButtons(html, token, "review-claim", "claimId",
                                claim.Id, familyId, branchId, above, below,
                                spouses, siblings, social);
                        if (canWithdraw && isOwnClaim)
                        {
                            html.Append("<form method='post' action='/private'>");
                            AppendWorkspaceContext(html, token, "withdraw-claim",
                                familyId, branchId, above, below, spouses, siblings, social);
                            AppendHidden(html, "claimId", claim.Id.ToString("D"));
                            html.Append("<button type='submit'>Withdraw</button></form>");
                        }
                        html.Append("</td></tr>");
                    }
                    html.Append("</tbody></table>");
                }
                if (!string.IsNullOrWhiteSpace(pendingClaims.NextCursor))
                    AppendNextPageForm(html, token, "claimsCursor", pendingClaims.NextCursor,
                        "Next page of profile claims",
                        familyId, branchId, above, below, spouses, siblings, social);
            }
        }

        if (canReview)
            AppendDirectDecisionForm(html, token, "review-claim", "claimId",
                "Claim ID", "Review profile claim",
                familyId, branchId, above, below, spouses, siblings, social);

        if (canWithdraw)
        {
            html.Append("<form method='post' action='/private' aria-label='Withdraw profile claim'>");
            AppendWorkspaceContext(html, token, "withdraw-claim",
                familyId, branchId, above, below, spouses, siblings, social);
            html.Append("<label for='withdraw-claim-id'>Claim ID to withdraw</label>")
                .Append("<input id='withdraw-claim-id' name='claimId' type='text' autocomplete='off' required>")
                .Append("<button type='submit'>Withdraw claim</button></form>");
        }

        html.Append("</section>");
    }

    private static void AppendNextPageForm(
        StringBuilder html, string? token, string cursorField, string cursorValue,
        string buttonLabel,
        Guid familyId, Guid branchId, int above, int below,
        bool spouses, bool siblings, bool social)
    {
        html.Append("<form method='post' action='/private'>");
        AppendWorkspaceContext(html, token, "load-inbox",
            familyId, branchId, above, below, spouses, siblings, social);
        AppendHidden(html, cursorField, cursorValue);
        html.Append("<button type='submit'>").Append(WebUtility.HtmlEncode(buttonLabel))
            .Append("</button></form>");
    }

    private static void AppendDecisionButtons(
        StringBuilder html, string? token, string action, string idField, Guid id,
        Guid familyId, Guid branchId, int above, int below,
        bool spouses, bool siblings, bool social)
    {
        foreach (var (decision, label) in new[] { ("approve", "Approve"), ("reject", "Reject") })
        {
            html.Append("<form method='post' action='/private'>");
            AppendWorkspaceContext(html, token, action,
                familyId, branchId, above, below, spouses, siblings, social);
            AppendHidden(html, idField, id.ToString("D"));
            AppendHidden(html, "decision", decision);
            html.Append("<button type='submit'>").Append(label).Append("</button></form>");
        }
    }

    private static void AppendDirectDecisionForm(
        StringBuilder html, string? token, string action, string idField,
        string fieldLabel, string buttonLabel,
        Guid familyId, Guid branchId, int above, int below,
        bool spouses, bool siblings, bool social)
    {
        var inputId = action + "-" + idField;
        var decisionId = action + "-decision";
        html.Append("<form method='post' action='/private' aria-label='")
            .Append(WebUtility.HtmlEncode(buttonLabel)).Append("'>");
        AppendWorkspaceContext(html, token, action,
            familyId, branchId, above, below, spouses, siblings, social);
        html.Append("<label for='").Append(inputId).Append("'>")
            .Append(WebUtility.HtmlEncode(fieldLabel)).Append("</label>")
            .Append("<input id='").Append(inputId).Append("' name='").Append(idField)
            .Append("' type='text' autocomplete='off' required>")
            .Append("<label for='").Append(decisionId).Append("'>Decision</label>")
            .Append("<select id='").Append(decisionId).Append("' name='decision'>")
            .Append("<option value='approve'>Approve</option>")
            .Append("<option value='reject'>Reject</option></select>")
            .Append("<button type='submit'>").Append(WebUtility.HtmlEncode(buttonLabel))
            .Append("</button></form>");
    }

    private static void AppendDirectUndoForm(
        StringBuilder html, string? token, string action,
        string fieldLabel, string buttonLabel,
        Guid familyId, Guid branchId, int above, int below,
        bool spouses, bool siblings, bool social)
    {
        var inputId = action + "-id";
        html.Append("<form method='post' action='/private' aria-label='")
            .Append(WebUtility.HtmlEncode(buttonLabel)).Append("'>");
        AppendWorkspaceContext(html, token, action,
            familyId, branchId, above, below, spouses, siblings, social);
        html.Append("<label for='").Append(inputId).Append("'>")
            .Append(WebUtility.HtmlEncode(fieldLabel)).Append("</label>")
            .Append("<input id='").Append(inputId)
            .Append("' name='proposalId' type='text' autocomplete='off' required>")
            .Append("<button type='submit'>").Append(WebUtility.HtmlEncode(buttonLabel))
            .Append("</button></form>");
    }

    private static void AppendMembershipControls(
        StringBuilder html,
        string? token,
        Guid familyId,
        Guid branchId,
        int above,
        int below,
        bool spouses,
        bool siblings,
        bool social,
        IReadOnlySet<PrivateTreeMembershipAction>? supportedActions)
    {
        if (supportedActions is null || supportedActions.Count == 0)
            return;
        html.Append("<section aria-labelledby='membership-controls'><h2 id='membership-controls'>Membership controls</h2>")
            .Append("<p>These API-advertised actions are still authorized by the API. No member list is available here; enter an identifier from an authorized workflow.</p>");
        if (supportedActions.Contains(PrivateTreeMembershipAction.Invite))
            AppendMembershipForm(html, token, "invite", "Invite principal",
                "Principal ID", familyId, branchId, above, below, spouses, siblings, social);
        if (supportedActions.Contains(PrivateTreeMembershipAction.AcceptInvitation))
            AppendMembershipForm(html, token, "accept", "Accept invitation",
                "Invitation ID", familyId, branchId, above, below, spouses, siblings, social);
        if (supportedActions.Contains(PrivateTreeMembershipAction.ApproveMember))
            AppendMembershipForm(html, token, "approve", "Approve member",
                "Member ID", familyId, branchId, above, below, spouses, siblings, social);
        if (supportedActions.Contains(PrivateTreeMembershipAction.PromoteAdministrator))
            AppendMembershipForm(html, token, "promote", "Promote administrator",
                "Member ID", familyId, branchId, above, below, spouses, siblings, social);
        if (supportedActions.Contains(PrivateTreeMembershipAction.RevokeMember))
            AppendMembershipForm(html, token, "revoke", "Revoke member",
                "Member ID", familyId, branchId, above, below, spouses, siblings, social);
        html.Append("</section>");
    }

    private static void AddOptionalRelatives(
        IReadOnlyList<AuthorizedTreeEdge> relationships,
        IDictionary<Guid, int> included,
        IReadOnlySet<Guid> depthVisible,
        Func<AuthorizedTreeEdge, bool> matches)
    {
        var alreadyIncluded = included.Keys.ToHashSet();
        foreach (var edge in relationships.Where(edge =>
                     matches(edge) && depthVisible.Contains(edge.FromPersonId) &&
                     depthVisible.Contains(edge.ToPersonId)))
        {
            if (alreadyIncluded.Contains(edge.FromPersonId))
            {
                var fromGeneration = included[edge.FromPersonId];
                included.TryAdd(edge.ToPersonId, fromGeneration);
            }
            if (alreadyIncluded.Contains(edge.ToPersonId))
            {
                var toGeneration = included[edge.ToPersonId];
                included.TryAdd(edge.FromPersonId, toGeneration);
            }
        }
    }

    private static void AppendMembershipForm(
        StringBuilder html,
        string? token,
        string action,
        string buttonLabel,
        string targetLabel,
        Guid familyId,
        Guid branchId,
        int above,
        int below,
        bool spouses,
        bool siblings,
        bool social)
    {
        var id = "membership-" + action;
        html.Append("<form method='post' action='/private'>");
        AppendToken(html, token);
        AppendHidden(html, "action", "membership");
        AppendHidden(html, "membershipAction", action);
        AppendHidden(html, "familyId", familyId.ToString("D"));
        AppendHidden(html, "branchId", branchId.ToString("D"));
        AppendHidden(html, "above", above.ToString(CultureInfo.InvariantCulture));
        AppendHidden(html, "below", below.ToString(CultureInfo.InvariantCulture));
        AppendToggleValues(html, spouses, siblings, social);
        html.Append("<label for='").Append(id).Append("'>")
            .Append(targetLabel).Append("</label><input id='").Append(id)
            .Append("' name='targetId' type='text' inputmode='text' autocomplete='off' required>");
        if (action == "revoke")
            html.Append("<label><input name='confirmRevoke' type='checkbox' value='true' required>Confirm revocation</label>");
        if (action == "promote")
            html.Append("<label><input name='confirmPromote' type='checkbox' value='true' required>Confirm administrator promotion</label>");
        html
            .Append("<button type='submit'>").Append(buttonLabel).Append("</button></form>");
    }

    private static bool IsDisplayed(RelationKind kind,
        bool spouses, bool siblings, bool social) =>
        kind switch
        {
            RelationKind.Spouse or RelationKind.Partner => spouses,
            RelationKind.Sibling => siblings,
            RelationKind.Friend or RelationKind.Neighbor or RelationKind.Mentor or
                RelationKind.Other => social,
            _ => true
        };

    private static StringBuilder StartPage()
    {
        var html = new StringBuilder(4096);
        html.Append("<!doctype html><html lang='en'><head><meta charset='utf-8'>")
            .Append("<meta name='viewport' content='width=device-width,initial-scale=1'>")
            .Append("<title>Private family tree</title><style>")
            .Append("body{font:1rem system-ui;max-width:62rem;margin:2rem auto;padding:0 1rem}")
            .Append("form{display:flex;flex-wrap:wrap;gap:.8rem;margin:1rem 0;align-items:end}")
            .Append("label{display:grid;gap:.3rem;min-height:44px}")
            .Append("input,select,button{font:inherit;padding:.5rem .75rem;min-height:44px;min-width:44px;box-sizing:border-box}")
            .Append("input[type='checkbox']{min-width:24px;min-height:24px}")
            .Append("a{display:inline-flex;align-items:center;min-height:44px;padding:0 .25rem}")
            .Append("table{width:100%;border-collapse:collapse}th,td{padding:.55rem;text-align:left;border-bottom:1px solid #aaa}")
            .Append("caption{text-align:left;margin:.5rem 0}")
            .Append("a:focus-visible,button:focus-visible,input:focus-visible,select:focus-visible,")
            .Append(".tree-scroll:focus")
            .Append("{outline:3px solid #185abc;outline-offset:3px}")
            .Append(".tree-scroll{touch-action:pan-x pan-y pinch-zoom}")
            .Append("#current-center:focus{outline:3px solid #185abc;outline-offset:3px}")
            .Append(".skip{position:absolute;left:-10000px}.skip:focus{position:static}")
            .Append("</style></head><body><a class='skip' href='#main-content'>Skip to main content</a><main id='main-content' tabindex='-1'>");
        return html;
    }

    private static string EndPage(StringBuilder html) =>
        html.Append("</main></body></html>").ToString();

    private static void AppendToken(StringBuilder html, string? token) =>
        html.Append("<input type='hidden' name='__RequestVerificationToken' value='")
            .Append(WebUtility.HtmlEncode(token ?? "")).Append("'>");

    private static void AppendHidden(StringBuilder html, string name, string value) =>
        html.Append("<input type='hidden' name='").Append(name).Append("' value='")
            .Append(WebUtility.HtmlEncode(value)).Append("'>");

    private static bool Single(IFormCollection form, string name, out string value)
    {
        value = "";
        if (!form.TryGetValue(name, out var values) || values.Count != 1)
            return false;
        value = values[0] ?? "";
        return true;
    }

    private static bool TryReadGuidField(IFormCollection form, string name, out Guid value)
    {
        value = Guid.Empty;
        return Single(form, name, out var raw) &&
            Guid.TryParse(raw, out value) && value != Guid.Empty;
    }

    private static bool TryReadOptionalGuidField(IFormCollection form, string name, out Guid? value)
    {
        value = null;
        if (!form.ContainsKey(name))
            return true;
        if (!TryReadGuidField(form, name, out var parsed))
            return false;
        value = parsed;
        return true;
    }

    private static bool TryReadOptionalCursor(IFormCollection form, string name, out string? value)
    {
        value = null;
        if (!form.ContainsKey(name))
            return true;
        if (!Single(form, name, out var raw))
            return false;
        var trimmed = raw.Trim();
        if (trimmed.Length is 0 or > 256 || trimmed.Any(ch => !char.IsAscii(ch) || char.IsControl(ch)))
            return false;
        value = trimmed;
        return true;
    }

    private static bool TryReadDecision(IFormCollection form, out bool approve)
    {
        approve = false;
        if (!Single(form, "decision", out var raw))
            return false;
        if (raw == "approve") { approve = true; return true; }
        return raw == "reject";
    }

    private static bool TryReadOptionalText(
        IFormCollection form, string name, int maxLength, out string? value)
    {
        value = null;
        if (!form.ContainsKey(name))
            return true;
        if (!Single(form, name, out var raw))
            return false;
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return true;
        if (trimmed.Length > maxLength)
            return false;
        value = trimmed;
        return true;
    }

    private static bool TryReadOptionalDate(
        IFormCollection form, string name, out DateOnly? value)
    {
        value = null;
        if (!form.ContainsKey(name))
            return true;
        if (!Single(form, name, out var raw))
            return false;
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return true;
        if (!DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
            return false;
        value = parsed;
        return true;
    }

    private static bool TryParseEnumName<TEnum>(string raw, out TEnum value)
        where TEnum : struct, Enum
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(ch => !char.IsAsciiLetter(ch)))
            return false;
        return Enum.TryParse(raw, ignoreCase: true, out value) && Enum.IsDefined(value);
    }

    private const string ViewStateProtectorPurpose = "FamilyTree.Web.PrivateTreeView.v1";

    private static void SetViewCookie(HttpContext context, SavedTreeView view)
    {
        var sessionFingerprint = PrivateTreeApiClient.GetSessionCookieFingerprint(context);
        if (sessionFingerprint is null)
            return;
        var protector = context.RequestServices
            .GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(ViewStateProtectorPurpose);
        var payload = string.Join('|',
            sessionFingerprint,
            view.FamilyId.ToString("D"),
            view.BranchId.ToString("D"),
            view.CenterId.ToString("D"),
            view.Above.ToString(CultureInfo.InvariantCulture),
            view.Below.ToString(CultureInfo.InvariantCulture),
            view.Spouses ? "1" : "0",
            view.Siblings ? "1" : "0",
            view.Social ? "1" : "0");
        context.Response.Cookies.Append(ViewStateCookieName, protector.Protect(payload), new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = "/private",
            IsEssential = true
        });
    }

    private static bool TryReadViewCookie(HttpContext context, out SavedTreeView view)
    {
        view = null!;
        var sessionFingerprint = PrivateTreeApiClient.GetSessionCookieFingerprint(context);
        if (sessionFingerprint is null ||
            !context.Request.Cookies.TryGetValue(ViewStateCookieName, out var protectedValue) ||
            string.IsNullOrWhiteSpace(protectedValue) || protectedValue.Length > 2048)
            return false;
        string raw;
        try
        {
            var protector = context.RequestServices
                .GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(ViewStateProtectorPurpose);
            raw = protector.Unprotect(protectedValue);
        }
        catch (CryptographicException)
        {
            return false;
        }
        var parts = raw.Split('|');
        if (parts.Length != 9 ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(parts[0]), Encoding.UTF8.GetBytes(sessionFingerprint)) ||
            !Guid.TryParseExact(parts[1], "D", out var familyId) || familyId == Guid.Empty ||
            !Guid.TryParseExact(parts[2], "D", out var branchId) || branchId == Guid.Empty ||
            !Guid.TryParseExact(parts[3], "D", out var centerId) || centerId == Guid.Empty ||
            !int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var above) ||
            above is < 0 or > 8 ||
            !int.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var below) ||
            below is < 0 or > 8 ||
            parts[6] is not ("0" or "1") ||
            parts[7] is not ("0" or "1") ||
            parts[8] is not ("0" or "1"))
            return false;
        view = new SavedTreeView(familyId, branchId, centerId, above, below,
            parts[6] == "1", parts[7] == "1", parts[8] == "1");
        return true;
    }

    private static void ClearViewCookie(HttpContext context) =>
        context.Response.Cookies.Delete(ViewStateCookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = "/private"
        });

    private static void ClearViewCookieIfPresent(HttpContext context)
    {
        if (context.Request.Cookies.ContainsKey(ViewStateCookieName))
            ClearViewCookie(context);
    }

    private static void ClearViewCookieIfStoredCenter(HttpContext context, Guid rejectedCenter)
    {
        if (TryReadViewCookie(context, out var saved) && saved.CenterId == rejectedCenter)
            ClearViewCookie(context);
    }

    private static bool HasShape(
        IFormCollection form, string[] required, params string[] optional) =>
        required.All(form.ContainsKey) &&
        form.Keys.All(key => required.Contains(key, StringComparer.Ordinal) ||
            ToggleFields.Contains(key, StringComparer.Ordinal) ||
            optional.Contains(key, StringComparer.Ordinal));

    private static int? ReadDepth(IFormCollection form, string name) =>
        Single(form, name, out var value) &&
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var depth) &&
        depth is >= 0 and <= 8 ? depth : null;

    private static bool? ReadToggle(IFormCollection form, string name, bool defaultValue) =>
        !form.ContainsKey(name) ? defaultValue :
        Single(form, name, out var value) &&
        bool.TryParse(value, out var enabled) ? enabled : null;

    private static bool TryReadMembershipAction(
        string value, out PrivateTreeMembershipAction action)
    {
        action = value switch
        {
            "invite" => PrivateTreeMembershipAction.Invite,
            "accept" => PrivateTreeMembershipAction.AcceptInvitation,
            "approve" => PrivateTreeMembershipAction.ApproveMember,
            "promote" => PrivateTreeMembershipAction.PromoteAdministrator,
            "revoke" => PrivateTreeMembershipAction.RevokeMember,
            _ => (PrivateTreeMembershipAction)(-1)
        };
        return Enum.IsDefined(action);
    }

    private static bool ValidFormContentType(string contentType)
    {
        var parts = contentType.Split(';', StringSplitOptions.TrimEntries);
        return parts.Length is 1 or 2 &&
            string.Equals(parts[0], "application/x-www-form-urlencoded",
                StringComparison.OrdinalIgnoreCase) &&
            (parts.Length == 1 ||
             string.Equals(parts[1], "charset=utf-8", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLocalRequest(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address &&
        IPAddress.IsLoopback(address) &&
        context.Request.Host.Host is "localhost" or "127.0.0.1" or "::1" or "[::1]";

    private static void SetPrivacyHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; " +
            "base-uri 'none'; frame-ancestors 'none'";
    }
}
