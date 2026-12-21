namespace FamilyTree.Domain;

/// <summary>
/// Provider-neutral interface for opt-in draft suggestions. Production
/// callers must run the authorized retrieval/proposal gate before invoking
/// any provider. This contract does not connect to a model.
/// </summary>
public sealed record SyntheticSuggestionInput(string FictionalContext, string Prompt);
public sealed record GeneratedSuggestion(string DraftText, string ProviderName);

public interface IGenealogySuggestionProvider
{
    Task<GeneratedSuggestion> SuggestSyntheticAsync(SyntheticSuggestionInput input,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Safe default: no network calls, no model keys, and no inference.
/// </summary>
public sealed class DisabledGenealogySuggestionProvider : IGenealogySuggestionProvider
{
    public Task<GeneratedSuggestion> SuggestSyntheticAsync(SyntheticSuggestionInput input,
        CancellationToken cancellationToken = default) =>
        Task.FromException<GeneratedSuggestion>(new InvalidOperationException(
            "AI is disabled until an authorized provider is explicitly configured."));
}

public static class SyntheticProviderGate
{
    public static async Task<GeneratedSuggestion?> TrySuggestAsync(
        IGenealogySuggestionProvider provider, SyntheticSuggestionInput input,
        bool explicitOptIn, bool permissionChecked, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(input);
        if (!explicitOptIn || !permissionChecked ||
            string.IsNullOrWhiteSpace(input.FictionalContext) ||
            string.IsNullOrWhiteSpace(input.Prompt) ||
            input.FictionalContext.Length > 8000 || input.Prompt.Length > 1000)
            return null;
        // Only synthetic input may enter this pre-MVP interface.
        // Real-family provider contracts must be separately designed and reviewed.
        return await provider.SuggestSyntheticAsync(input, ct);
    }
}

public enum AiProviderLocality { Disabled, Local, Hosted }

public enum AiRetentionGuarantee
{
    Unknown,
    TransientZeroRetention,
    VendorRetained,
    TrainingPermitted
}

public enum AiSuggestionKind { Person, Relationship, Biography }

public enum AiPolicyDenialReason
{
    None,
    AiDisabled,
    PrivacyGatesNotPassed,
    OwnerApprovalRequired,
    ProviderDisabled,
    HostedProviderNotAllowed,
    PaidInferenceNotAllowed,
    RetentionPolicyNonCompliant,
    ProviderRetentionMismatch
}

/// <summary>
/// Retention and telemetry attestation for an AI inference provider.
/// Hosted providers must prove transient zero-retention, no model training,
/// no prompt telemetry, verified deletion, and a reviewed policy reference.
/// </summary>
public sealed record AiProviderRetentionPolicy(
    AiRetentionGuarantee Guarantee,
    bool ProhibitsModelTraining,
    bool ProhibitsPromptTelemetry,
    bool DeletionVerified,
    string? PolicyReference = null)
{
    public static AiProviderRetentionPolicy LocalInProcess { get; } = new(
        AiRetentionGuarantee.TransientZeroRetention,
        ProhibitsModelTraining: true,
        ProhibitsPromptTelemetry: true,
        DeletionVerified: true,
        PolicyReference: "local-in-process-ephemeral");

    public bool IsZeroRetentionLocalSafe() =>
        Guarantee == AiRetentionGuarantee.TransientZeroRetention &&
        ProhibitsModelTraining &&
        ProhibitsPromptTelemetry;

    public bool IsCompliantForHosted() =>
        IsZeroRetentionLocalSafe() &&
        DeletionVerified &&
        !string.IsNullOrWhiteSpace(PolicyReference);
}

/// <summary>
/// Default-closed enablement policy. AI stays disabled until privacy gates
/// and explicit owner approval are satisfied. Hosted and paid inference remain
/// independently opt-in and fail closed by default.
/// </summary>
public sealed record AiCopilotEnablementPolicy(
    bool AiEnabled = false,
    bool PrivacyGatesPassed = false,
    bool OwnerApproved = false,
    bool AllowHostedProviders = false,
    bool AllowPaidInference = false,
    AiProviderRetentionPolicy? ApprovedHostedRetention = null,
    TimeSpan InferenceTimeout = default)
{
    public static readonly TimeSpan DefaultInferenceTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxInferenceTimeout = TimeSpan.FromSeconds(30);

    public static AiCopilotEnablementPolicy Disabled { get; } = new();

    public TimeSpan EffectiveTimeout()
    {
        if (InferenceTimeout <= TimeSpan.Zero)
            return DefaultInferenceTimeout;
        return InferenceTimeout > MaxInferenceTimeout ? MaxInferenceTimeout : InferenceTimeout;
    }
}

public sealed record AiProviderCapabilities(
    string ProviderId,
    AiProviderLocality Locality,
    bool RequiresNetwork,
    bool HasIncrementalCost,
    AiProviderRetentionPolicy RetentionPolicy);

public sealed record AiProviderGateDecision(bool Allowed, AiPolicyDenialReason DenialReason);

public sealed record AiContextRecord(
    Guid PersonId,
    string DisplayName,
    int Generation,
    string CitationId,
    IReadOnlyDictionary<ProfileField, string> AuthorizedFields);

public sealed record AiContextLink(
    Guid RelationshipId,
    Guid FromPersonId,
    Guid ToPersonId,
    RelationKind Kind,
    string CitationId,
    AssociationCategory Category,
    string? SourceCitation,
    DateOnly? StartDate,
    DateOnly? EndDate);

public sealed record AiStructuredPrompt(
    string SystemBoundary,
    string UserIntent,
    Guid SubjectPersonId,
    AiSuggestionKind RequestedKind,
    IReadOnlyList<AiContextRecord> AuthorizedContext,
    IReadOnlyList<AiContextLink> AuthorizedLinks);

public sealed record AiModelCandidateSuggestion(
    AiSuggestionKind Kind,
    string SummaryText,
    Guid? SubjectPersonId,
    string? SuggestedPersonName,
    Guid? RelatedPersonId,
    RelationKind? SuggestedRelationKind,
    string? SuggestedRelationLabel,
    IReadOnlyList<string> CitedIds,
    IReadOnlyList<string>? AttemptedToolCalls = null);

public sealed record AiModelResponse(
    string ProviderId,
    AiProviderLocality Locality,
    IReadOnlyList<AiModelCandidateSuggestion> Suggestions);

/// <summary>
/// Provider-neutral abstraction for local and opt-in hosted model adapters.
/// </summary>
public interface IAiCopilotModelProvider
{
    AiProviderCapabilities Capabilities { get; }

    Task<AiModelResponse> GenerateSuggestionsAsync(
        AiStructuredPrompt prompt,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default fail-closed copilot provider: zero inference, zero network calls.
/// </summary>
public sealed class DisabledAiCopilotModelProvider : IAiCopilotModelProvider
{
    public AiProviderCapabilities Capabilities { get; } = new(
        "disabled-default",
        AiProviderLocality.Disabled,
        RequiresNetwork: false,
        HasIncrementalCost: false,
        AiProviderRetentionPolicy.LocalInProcess);

    public Task<AiModelResponse> GenerateSuggestionsAsync(
        AiStructuredPrompt prompt,
        CancellationToken cancellationToken = default) =>
        Task.FromException<AiModelResponse>(new InvalidOperationException(
            "AI copilot is disabled until privacy gates and explicit owner approval are satisfied."));
}

/// <summary>
/// Zero-cost, in-process deterministic local inference provider with zero
/// mandatory remote calls. Produces provenance-cited draft suggestions using
/// only the pre-filtered authorized records in the structured prompt.
/// </summary>
public sealed class LocalDeterministicAiCopilotProvider : IAiCopilotModelProvider
{
    public LocalDeterministicAiCopilotProvider(string providerId = "local-deterministic")
    {
        if (string.IsNullOrWhiteSpace(providerId))
            throw new ArgumentException("Provider ID is required.", nameof(providerId));
        Capabilities = new AiProviderCapabilities(
            providerId.Trim(),
            AiProviderLocality.Local,
            RequiresNetwork: false,
            HasIncrementalCost: false,
            AiProviderRetentionPolicy.LocalInProcess);
    }

    public AiProviderCapabilities Capabilities { get; }

    public Task<AiModelResponse> GenerateSuggestionsAsync(
        AiStructuredPrompt prompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        cancellationToken.ThrowIfCancellationRequested();

        var subject = prompt.AuthorizedContext.FirstOrDefault(r => r.PersonId == prompt.SubjectPersonId);
        if (subject is null)
            return Task.FromResult(new AiModelResponse(
                Capabilities.ProviderId,
                AiProviderLocality.Local,
                Array.Empty<AiModelCandidateSuggestion>()));

        var citedIds = new List<string> { subject.CitationId };
        var subjectLinks = prompt.AuthorizedLinks
            .Where(l => l.FromPersonId == subject.PersonId || l.ToPersonId == subject.PersonId)
            .ToArray();
        foreach (var link in subjectLinks)
            citedIds.Add(link.CitationId);

        AiModelCandidateSuggestion suggestion = prompt.RequestedKind switch
        {
            AiSuggestionKind.Biography => BuildBiographyDraft(subject, subjectLinks, citedIds),
            AiSuggestionKind.Person => BuildPersonDraft(subject, citedIds),
            AiSuggestionKind.Relationship => BuildRelationshipDraft(subject, prompt.AuthorizedContext, citedIds),
            _ => throw new ArgumentOutOfRangeException(nameof(prompt), "Unsupported suggestion kind.")
        };

        return Task.FromResult(new AiModelResponse(
            Capabilities.ProviderId,
            AiProviderLocality.Local,
            new[] { suggestion }));
    }

    private static AiModelCandidateSuggestion BuildPersonDraft(
        AiContextRecord subject,
        IReadOnlyList<string> citedIds)
    {
        const string prefix = "Suggested Relative of ";
        var maxSubjectLength = AiProposalGate.MaxSuggestedNameLength - prefix.Length;
        var boundedSubject = subject.DisplayName.Length <= maxSubjectLength
            ? subject.DisplayName
            : subject.DisplayName[..maxSubjectLength].TrimEnd();
        return new AiModelCandidateSuggestion(
            AiSuggestionKind.Person,
            $"Draft relative candidate connected to {subject.DisplayName} for moderator verification.",
            subject.PersonId,
            prefix + boundedSubject,
            null,
            null,
            null,
            citedIds);
    }

    private static AiModelCandidateSuggestion BuildBiographyDraft(
        AiContextRecord subject,
        IReadOnlyList<AiContextLink> subjectLinks,
        IReadOnlyList<string> citedIds)
    {
        var details = new List<string> { $"Draft biography for {subject.DisplayName}" };
        if (subject.AuthorizedFields.TryGetValue(ProfileField.BirthDate, out var birthDate))
            details.Add($"born {birthDate}");
        if (subject.AuthorizedFields.TryGetValue(ProfileField.LifeEvent, out var lifeEvent))
            details.Add($"noted life event: {lifeEvent}");
        if (subjectLinks.Count > 0)
            details.Add($"connected by {subjectLinks.Count} authorized relationship(s)");
        var summary = string.Join("; ", details) + ". Pending moderator review.";
        return new AiModelCandidateSuggestion(
            AiSuggestionKind.Biography,
            summary,
            subject.PersonId,
            null,
            null,
            null,
            null,
            citedIds);
    }

    private static AiModelCandidateSuggestion BuildRelationshipDraft(
        AiContextRecord subject,
        IReadOnlyList<AiContextRecord> context,
        List<string> citedIds)
    {
        var peer = context.FirstOrDefault(r => r.PersonId != subject.PersonId);
        if (peer is null)
            return new AiModelCandidateSuggestion(
                AiSuggestionKind.Relationship,
                $"No authorized peer available to draft a link for {subject.DisplayName}.",
                subject.PersonId,
                null,
                null,
                null,
                null,
                citedIds);

        if (!citedIds.Contains(peer.CitationId, StringComparer.Ordinal))
            citedIds.Add(peer.CitationId);

        return new AiModelCandidateSuggestion(
            AiSuggestionKind.Relationship,
            $"Draft link between {subject.DisplayName} and {peer.DisplayName} pending human review.",
            subject.PersonId,
            null,
            peer.PersonId,
            RelationKind.Friend,
            null,
            citedIds);
    }
}

/// <summary>
/// Extensible opt-in hosted provider adapter. Performs no built-in network
/// calls or credential handling; callers must inject a reviewed transport
/// delegate and pass AiProviderPolicyGate before invocation.
/// </summary>
public sealed class OptInHostedAiCopilotProvider : IAiCopilotModelProvider
{
    private readonly Func<AiStructuredPrompt, CancellationToken, Task<AiModelResponse>> _transport;

    public OptInHostedAiCopilotProvider(
        string providerId,
        AiProviderRetentionPolicy retentionPolicy,
        Func<AiStructuredPrompt, CancellationToken, Task<AiModelResponse>> transport,
        bool hasIncrementalCost = false)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            throw new ArgumentException("Provider ID is required.", nameof(providerId));
        ArgumentNullException.ThrowIfNull(retentionPolicy);
        ArgumentNullException.ThrowIfNull(transport);

        _transport = transport;
        Capabilities = new AiProviderCapabilities(
            providerId.Trim(),
            AiProviderLocality.Hosted,
            RequiresNetwork: true,
            HasIncrementalCost: hasIncrementalCost,
            RetentionPolicy: retentionPolicy);
    }

    public AiProviderCapabilities Capabilities { get; }

    public Task<AiModelResponse> GenerateSuggestionsAsync(
        AiStructuredPrompt prompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Capabilities.RetentionPolicy.IsCompliantForHosted())
            return Task.FromException<AiModelResponse>(new InvalidOperationException(
                "Hosted provider retention policy is not compliant."));
        return _transport(prompt, cancellationToken);
    }
}

/// <summary>
/// Fail-closed policy evaluator governing whether a model provider may run.
/// </summary>
public static class AiProviderPolicyGate
{
    public static AiProviderGateDecision Evaluate(
        IAiCopilotModelProvider provider,
        AiCopilotEnablementPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(policy);

        if (!policy.AiEnabled)
            return new(false, AiPolicyDenialReason.AiDisabled);
        if (!policy.PrivacyGatesPassed)
            return new(false, AiPolicyDenialReason.PrivacyGatesNotPassed);
        if (!policy.OwnerApproved)
            return new(false, AiPolicyDenialReason.OwnerApprovalRequired);

        var caps = provider.Capabilities;
        if (caps is null ||
            !Enum.IsDefined(caps.Locality) ||
            caps.Locality == AiProviderLocality.Disabled ||
            string.IsNullOrWhiteSpace(caps.ProviderId))
            return new(false, AiPolicyDenialReason.ProviderDisabled);

        if (caps.HasIncrementalCost && !policy.AllowPaidInference)
            return new(false, AiPolicyDenialReason.PaidInferenceNotAllowed);

        if (caps.Locality == AiProviderLocality.Hosted || caps.RequiresNetwork)
        {
            if (!policy.AllowHostedProviders)
                return new(false, AiPolicyDenialReason.HostedProviderNotAllowed);
            if (caps.RetentionPolicy is null || !caps.RetentionPolicy.IsCompliantForHosted())
                return new(false, AiPolicyDenialReason.RetentionPolicyNonCompliant);
            if (policy.ApprovedHostedRetention is null ||
                !policy.ApprovedHostedRetention.IsCompliantForHosted() ||
                caps.RetentionPolicy != policy.ApprovedHostedRetention)
                return new(false, AiPolicyDenialReason.ProviderRetentionMismatch);
            return new(true, AiPolicyDenialReason.None);
        }

        if (caps.RetentionPolicy is null || !caps.RetentionPolicy.IsZeroRetentionLocalSafe())
            return new(false, AiPolicyDenialReason.RetentionPolicyNonCompliant);

        return new(true, AiPolicyDenialReason.None);
    }
}
