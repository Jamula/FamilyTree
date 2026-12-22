namespace FamilyTree.Domain;

/// <summary>
/// No provider is configured by default. This gate never calls a model and
/// cannot write to an approved record store.
/// </summary>
public sealed record AiProposalRequest(
    Guid ViewerPrincipalId,
    Guid SubjectPersonId,
    IReadOnlyList<Guid> CitedPersonIds,
    IReadOnlyList<Relationship> CitedRelationships,
    string SuggestedText);

public sealed record PendingAiProposal(
    Guid Id, Guid SubjectPersonId, string SuggestedText,
    IReadOnlyList<Guid> CitedPersonIds, bool Approved = false);

/// <summary>
/// Immutable moderation-only proposal generated from an AI copilot suggestion.
/// Cannot bypass GenealogyChangeProposal review or write directly to any
/// approved genealogy record store.
/// </summary>
public sealed class StagedAiModerationProposal
{
    public Guid Id => ModerationTicket.Id;
    public Guid FamilyId => ModerationTicket.FamilyId;
    public Guid BranchId { get; }
    public Guid RequestedByPrincipalId => ModerationTicket.SubmittedByPrincipalId;
    public Guid SubjectPersonId => ModerationTicket.SubjectPersonId;
    public AiSuggestionKind Kind { get; }
    public string SummaryText { get; }
    public string? SuggestedPersonName { get; }
    public Guid? RelatedPersonId { get; }
    public RelationKind? SuggestedRelationKind { get; }
    public string? SuggestedRelationLabel { get; }
    public IReadOnlyList<AiProvenanceCitation> Citations { get; }
    public string ProviderId { get; }
    public AiProviderLocality ProviderLocality { get; }
    public GenealogyChangeProposal ModerationTicket { get; }
    public ChangeReviewState ReviewState => ModerationTicket.State;
    public Guid? ReviewedByPrincipalId => ModerationTicket.ReviewedByPrincipalId;
    public bool RequiresIndependentHumanReview => true;

    private StagedAiModerationProposal(
        Guid branchId,
        AiSuggestionKind kind,
        string summaryText,
        string? suggestedPersonName,
        Guid? relatedPersonId,
        RelationKind? suggestedRelationKind,
        string? suggestedRelationLabel,
        IReadOnlyList<AiProvenanceCitation> citations,
        string providerId,
        AiProviderLocality providerLocality,
        GenealogyChangeProposal moderationTicket)
    {
        BranchId = branchId;
        Kind = kind;
        SummaryText = summaryText;
        SuggestedPersonName = suggestedPersonName;
        RelatedPersonId = relatedPersonId;
        SuggestedRelationKind = suggestedRelationKind;
        SuggestedRelationLabel = suggestedRelationLabel;
        Citations = Array.AsReadOnly(citations.ToArray());
        ProviderId = providerId;
        ProviderLocality = providerLocality;
        ModerationTicket = moderationTicket;
    }

    internal static StagedAiModerationProposal CreatePending(
        Guid familyId,
        Guid branchId,
        Guid requestedByPrincipalId,
        Guid subjectPersonId,
        AiSuggestionKind kind,
        string summaryText,
        string? suggestedPersonName,
        Guid? relatedPersonId,
        RelationKind? suggestedRelationKind,
        string? suggestedRelationLabel,
        IReadOnlyList<AiProvenanceCitation> citations,
        string providerId,
        AiProviderLocality providerLocality)
    {
        var ticket = GenealogyChangeProposal.Submit(familyId, requestedByPrincipalId, subjectPersonId);
        return new StagedAiModerationProposal(
            branchId,
            kind,
            summaryText,
            suggestedPersonName,
            relatedPersonId,
            suggestedRelationKind,
            suggestedRelationLabel,
            citations,
            providerId,
            providerLocality,
            ticket);
    }

    /// <summary>
    /// Records an independent human moderator decision on this proposal's
    /// ticket. Does not mutate any approved genealogy store.
    /// </summary>
    public StagedAiModerationProposal Review(
        Guid moderatorPrincipalId,
        Guid moderatorFamilyId,
        bool canModerate,
        bool approve)
    {
        var reviewed = ModerationTicket.Review(
            moderatorPrincipalId, moderatorFamilyId, canModerate, approve);
        return new StagedAiModerationProposal(
            BranchId,
            Kind,
            SummaryText,
            SuggestedPersonName,
            RelatedPersonId,
            SuggestedRelationKind,
            SuggestedRelationLabel,
            Citations,
            ProviderId,
            ProviderLocality,
            reviewed);
    }
}

public static class AiProposalGate
{
    public const int MaxSummaryLength = 2000;
    public const int MaxSuggestedNameLength = 200;
    public const int MaxSuggestedLabelLength = 100;
    public const int MaxCitationsPerSuggestion = AiCopilotRetrieval.MaxContextNodes + AiCopilotRetrieval.MaxContextLinks;

    /// <summary>
    /// Opt-in, permission-filtered *draft creation only*. Unauthorized and
    /// nonexistent subjects must be indistinguishable to the caller.
    /// No provider calls, persistence, logging, or automatic approval.
    /// </summary>
    public static async Task<PendingAiProposal?> TryStageAsync(
        AiProposalRequest request, IFamilyAuthorization authorization,
        bool aiEnabled = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(authorization);
        if (!aiEnabled || request.SubjectPersonId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.SuggestedText) ||
            request.SuggestedText.Length > MaxSummaryLength ||
            request.CitedPersonIds is null || request.CitedRelationships is null)
            return null;

        if (!await authorization.CanSeePersonAsync(request.ViewerPrincipalId,
                request.SubjectPersonId, cancellationToken))
            return null;

        var visible = request.CitedPersonIds.Append(request.SubjectPersonId).Distinct().ToArray();
        foreach (var id in visible)
            if (id == Guid.Empty || !await authorization.CanSeePersonAsync(
                    request.ViewerPrincipalId, id, cancellationToken))
                return null;

        foreach (var relation in request.CitedRelationships)
        {
            if (relation is null ||
                !visible.Contains(relation.FromPersonId) ||
                !visible.Contains(relation.ToPersonId) ||
                !await authorization.CanSeeRelationshipAsync(
                    request.ViewerPrincipalId, relation, cancellationToken))
                return null;
        }
        // A caller may display this ephemeral draft, but has no way to
        // approve or publish through this class.
        return new PendingAiProposal(Guid.NewGuid(), request.SubjectPersonId,
            request.SuggestedText.Trim(), visible);
    }

    /// <summary>
    /// Validates an AI model candidate suggestion against the pre-filtered
    /// retrieval snapshot and live IFamilyAuthorization, rejecting forged
    /// citations, tool-call smuggling, and unauthorized references. Always
    /// produces a Pending moderation proposal requiring independent human review.
    /// </summary>
    public static async Task<StagedAiModerationProposal?> TryStageCopilotProposalAsync(
        AiModelCandidateSuggestion candidate,
        AiAuthorizedRetrievalSnapshot snapshot,
        string providerId,
        AiProviderLocality providerLocality,
        IFamilyAuthorization authorization,
        bool aiEnabled = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(authorization);

        if (!aiEnabled ||
            string.IsNullOrWhiteSpace(providerId) ||
            providerLocality == AiProviderLocality.Disabled ||
            !Enum.IsDefined(providerLocality) ||
            !Enum.IsDefined(candidate.Kind) ||
            candidate.AttemptedToolCalls is { Count: > 0 } ||
            string.IsNullOrWhiteSpace(candidate.SummaryText) ||
            candidate.SummaryText.Length > MaxSummaryLength ||
            AiPromptSecurity.ContainsControlCharacters(candidate.SummaryText, allowTextWhitespace: true) ||
            AiPromptSecurity.ContainsPromptInjection(candidate.SummaryText) ||
            AiPromptSecurity.ContainsOutputDirectiveOrToolSmuggling(candidate.SummaryText) ||
            candidate.CitedIds is null ||
            candidate.CitedIds.Count is 0 or > MaxCitationsPerSuggestion)
            return null;

        var subjectId = candidate.SubjectPersonId ?? snapshot.SubjectPersonId;
        if (subjectId == Guid.Empty ||
            subjectId != snapshot.SubjectPersonId ||
            !snapshot.ContainsPerson(subjectId) ||
            !await authorization.CanSeePersonAsync(snapshot.ViewerPrincipalId, subjectId, cancellationToken))
            return null;

        var verifiedCitations = new List<AiProvenanceCitation>();
        var seenCitationIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawCitationId in candidate.CitedIds)
        {
            if (string.IsNullOrWhiteSpace(rawCitationId))
                return null;
            var citationId = rawCitationId.Trim();
            if (!seenCitationIds.Add(citationId))
                continue;
            if (!snapshot.CitationsById.TryGetValue(citationId, out var citation) ||
                !IsServerIssuedCitation(citation, citationId))
                return null;

            if (citation.TargetKind == AiCitationTargetKind.Person)
            {
                if (!await authorization.CanSeePersonAsync(
                        snapshot.ViewerPrincipalId, citation.TargetId, cancellationToken))
                    return null;
            }
            else
            {
                var link = snapshot.Links.FirstOrDefault(l => l.RelationshipId == citation.TargetId);
                if (link is null)
                    return null;
                var rel = new Relationship(link.RelationshipId, link.FromPersonId, link.ToPersonId, link.Kind);
                if (!await authorization.CanSeePersonAsync(snapshot.ViewerPrincipalId, link.FromPersonId, cancellationToken) ||
                    !await authorization.CanSeePersonAsync(snapshot.ViewerPrincipalId, link.ToPersonId, cancellationToken) ||
                    !await authorization.CanSeeRelationshipAsync(snapshot.ViewerPrincipalId, rel, cancellationToken))
                    return null;
            }

            verifiedCitations.Add(citation);
        }

        string? suggestedPersonName = null;
        Guid? relatedPersonId = null;
        RelationKind? suggestedRelationKind = null;
        string? suggestedRelationLabel = null;

        switch (candidate.Kind)
        {
            case AiSuggestionKind.Biography:
                break;

            case AiSuggestionKind.Person:
                if (!IsSafeShortText(candidate.SuggestedPersonName, MaxSuggestedNameLength))
                    return null;
                suggestedPersonName = candidate.SuggestedPersonName!.Trim();
                break;

            case AiSuggestionKind.Relationship:
                if (candidate.RelatedPersonId is null ||
                    candidate.RelatedPersonId.Value == Guid.Empty ||
                    candidate.RelatedPersonId.Value == subjectId ||
                    !snapshot.ContainsPerson(candidate.RelatedPersonId.Value) ||
                    !await authorization.CanSeePersonAsync(
                        snapshot.ViewerPrincipalId, candidate.RelatedPersonId.Value, cancellationToken))
                    return null;
                if (candidate.SuggestedRelationKind is null ||
                    !Enum.IsDefined(candidate.SuggestedRelationKind.Value))
                    return null;

                relatedPersonId = candidate.RelatedPersonId.Value;
                suggestedRelationKind = candidate.SuggestedRelationKind.Value;

                if (suggestedRelationKind == RelationKind.Other)
                {
                    if (!IsSafeShortText(candidate.SuggestedRelationLabel, MaxSuggestedLabelLength))
                        return null;
                    suggestedRelationLabel = candidate.SuggestedRelationLabel!.Trim();
                }
                else if (candidate.SuggestedRelationLabel is not null)
                {
                    if (!IsSafeShortText(candidate.SuggestedRelationLabel, MaxSuggestedLabelLength))
                        return null;
                    suggestedRelationLabel = candidate.SuggestedRelationLabel.Trim();
                }
                break;
        }

        if (!IsAnchoredToRequestedSubject(verifiedCitations, snapshot, subjectId) ||
            ContainsUnverifiedCitationToken(candidate.SummaryText, seenCitationIds) ||
            ContainsUnverifiedCitationToken(suggestedPersonName, seenCitationIds) ||
            ContainsUnverifiedCitationToken(suggestedRelationLabel, seenCitationIds))
            return null;

        return StagedAiModerationProposal.CreatePending(
            snapshot.FamilyId,
            snapshot.BranchId,
            snapshot.ViewerPrincipalId,
            subjectId,
            candidate.Kind,
            candidate.SummaryText.Trim(),
            suggestedPersonName,
            relatedPersonId,
            suggestedRelationKind,
            suggestedRelationLabel,
            verifiedCitations,
            providerId.Trim(),
            providerLocality);
    }

    private static bool IsSafeShortText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength ||
            AiPromptSecurity.ContainsControlCharacters(trimmed, allowTextWhitespace: false) ||
            AiPromptSecurity.ContainsPromptInjection(trimmed) ||
            AiPromptSecurity.ContainsOutputDirectiveOrToolSmuggling(trimmed))
            return false;
        return true;
    }

    private static bool IsServerIssuedCitation(AiProvenanceCitation citation, string citationId)
    {
        if (!string.Equals(citation.CitationId, citationId, StringComparison.Ordinal) ||
            !Enum.IsDefined(citation.TargetKind))
            return false;

        var expected = citation.TargetKind switch
        {
            AiCitationTargetKind.Person => AiCopilotRetrieval.FormatPersonCitationId(citation.TargetId),
            AiCitationTargetKind.Relationship => AiCopilotRetrieval.FormatRelationshipCitationId(citation.TargetId),
            _ => null
        };
        return expected is not null &&
            string.Equals(citation.CitationId, expected, StringComparison.Ordinal);
    }

    private static bool IsAnchoredToRequestedSubject(
        IReadOnlyList<AiProvenanceCitation> citations,
        AiAuthorizedRetrievalSnapshot snapshot,
        Guid subjectId)
    {
        foreach (var citation in citations)
        {
            if (citation.TargetKind == AiCitationTargetKind.Person && citation.TargetId == subjectId)
                return true;
            if (citation.TargetKind != AiCitationTargetKind.Relationship)
                continue;
            var link = snapshot.Links.FirstOrDefault(l => l.RelationshipId == citation.TargetId);
            if (link is not null &&
                (link.FromPersonId == subjectId || link.ToPersonId == subjectId))
                return true;
        }
        return false;
    }

    private static bool ContainsUnverifiedCitationToken(string? text, IReadOnlySet<string> verifiedIds)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        var offset = 0;
        while (offset < text.Length)
        {
            var relative = text.AsSpan(offset).IndexOf("cite:", StringComparison.OrdinalIgnoreCase);
            if (relative < 0)
                return false;
            var start = offset + relative;
            if (start > 0 && IsCitationTokenCharacter(text[start - 1]))
            {
                offset = start + 5;
                continue;
            }

            var end = start;
            while (end < text.Length && IsCitationTokenCharacter(text[end]))
                end++;
            if (!verifiedIds.Contains(text[start..end]))
                return true;
            offset = end;
        }
        return false;
    }

    private static bool IsCitationTokenCharacter(char value) =>
        value is ':' or '-' or '_' || char.IsAsciiLetterOrDigit(value);
}

