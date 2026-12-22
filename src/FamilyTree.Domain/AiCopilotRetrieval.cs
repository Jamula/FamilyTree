using System.Collections.ObjectModel;

namespace FamilyTree.Domain;

public enum AiCitationTargetKind { Person, Relationship }

public sealed record AiProvenanceCitation(
    string CitationId,
    AiCitationTargetKind TargetKind,
    Guid TargetId,
    Guid FamilyId,
    Guid BranchId,
    string SourceSummary);

/// <summary>
/// Synthetic or authorized profile projection input for AI retrieval.
/// Minors, contacts, photographs/media, and unauthorized fields never enter
/// AI model context.
/// </summary>
public sealed record AiPersonProfileRecord(
    Person Person,
    Guid FamilyId,
    bool IsMinor = false,
    IReadOnlyDictionary<ProfileField, string>? SensitiveFields = null);

/// <summary>
/// Immutable, pre-filtered, provenance-cited snapshot of the caller's
/// authorized graph ready for prompt construction.
/// </summary>
public sealed record AiAuthorizedRetrievalSnapshot(
    Guid ViewerPrincipalId,
    Guid FamilyId,
    Guid BranchId,
    Guid SubjectPersonId,
    IReadOnlyList<AiContextRecord> Records,
    IReadOnlyList<AiContextLink> Links,
    IReadOnlyDictionary<string, AiProvenanceCitation> CitationsById)
{
    public bool ContainsPerson(Guid personId) => Records.Any(r => r.PersonId == personId);
    public bool ContainsRelationship(Guid relationshipId) => Links.Any(l => l.RelationshipId == relationshipId);
}

/// <summary>
/// Permission-filtered provenance retrieval that executes strictly BEFORE
/// any AI prompt construction. Enforces family, branch, person, relationship,
/// field-level grants, minor exclusion, and data minimization.
/// </summary>
public static class AiCopilotRetrieval
{
    public const int MaxContextNodes = 50;
    public const int MaxContextLinks = 100;
    public const int MaxFieldValueLength = 500;
    public const string RedactedUntrustedName = "Redacted name";

    private static readonly ProfileField[] AllowedAiProfileFields =
    [
        ProfileField.BirthDate,
        ProfileField.LifeEvent
    ];

    public static string FormatPersonCitationId(Guid personId) => $"cite:person:{personId:N}";
    public static string FormatRelationshipCitationId(Guid relationshipId) => $"cite:rel:{relationshipId:N}";

    public static async Task<AiAuthorizedRetrievalSnapshot?> RetrieveAsync(
        Guid viewerPrincipalId,
        Guid familyId,
        Guid branchId,
        Guid subjectPersonId,
        IEnumerable<AiPersonProfileRecord> profiles,
        IEnumerable<Relationship> relationships,
        IEnumerable<RelationshipProvenance>? provenances,
        TreeOptions options,
        IEnumerable<BranchVisibilityGrant> trustedBranchGrants,
        FieldPrivacyPolicy trustedFieldPolicy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(relationships);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(trustedBranchGrants);
        ArgumentNullException.ThrowIfNull(trustedFieldPolicy);

        if (viewerPrincipalId == Guid.Empty ||
            familyId == Guid.Empty ||
            branchId == Guid.Empty ||
            subjectPersonId == Guid.Empty ||
            trustedFieldPolicy.FamilyId != familyId)
            return null;

        // Pre-filter to same-family, non-minor records before any graph traversal
        // so cross-family people and minors never enter traversal or model context.
        var eligibleProfiles = new Dictionary<Guid, AiPersonProfileRecord>();
        foreach (var profile in profiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (profile is null || profile.Person is null ||
                profile.Person.Id == Guid.Empty ||
                profile.FamilyId != familyId ||
                profile.IsMinor)
                continue;
            eligibleProfiles.TryAdd(profile.Person.Id, profile);
        }

        if (!eligibleProfiles.ContainsKey(subjectPersonId))
            return null;

        var projection = await FieldRedactedTreeQuery.ProjectAsync(
            viewerPrincipalId,
            familyId,
            branchId,
            subjectPersonId,
            eligibleProfiles.Values.Select(p => p.Person),
            relationships,
            options,
            trustedBranchGrants,
            trustedFieldPolicy,
            cancellationToken);

        if (projection is null)
            return null;

        var orderedNodes = projection.Nodes
            .OrderBy(n => n.PersonId == subjectPersonId ? 0 : 1)
            .ThenBy(n => n.Generation)
            .ThenBy(n => n.PersonId)
            .Take(MaxContextNodes)
            .ToArray();

        var includedPersonIds = new HashSet<Guid>(orderedNodes.Select(n => n.PersonId));
        var citations = new Dictionary<string, AiProvenanceCitation>(StringComparer.Ordinal);
        var records = new List<AiContextRecord>(orderedNodes.Length);

        foreach (var node in orderedNodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var profile = eligibleProfiles[node.PersonId];
            var citationId = FormatPersonCitationId(node.PersonId);
            var safeName = AiPromptSecurity.SanitizeUntrustedData(node.DisplayName, 200);
            if (string.IsNullOrWhiteSpace(safeName) ||
                AiPromptSecurity.ContainsPromptInjection(safeName) ||
                AiPromptSecurity.ContainsOutputDirectiveOrToolSmuggling(safeName))
                safeName = RedactedUntrustedName;
            var allowedFields = ProjectAllowedFields(
                viewerPrincipalId,
                node.PersonId,
                profile.SensitiveFields,
                trustedFieldPolicy);

            records.Add(new AiContextRecord(
                node.PersonId,
                safeName,
                node.Generation,
                citationId,
                allowedFields));

            citations[citationId] = new AiProvenanceCitation(
                citationId,
                AiCitationTargetKind.Person,
                node.PersonId,
                familyId,
                branchId,
                $"Authorized person record {node.PersonId:N}");
        }

        var provenanceByLink = new Dictionary<Guid, RelationshipProvenance>();
        if (provenances is not null)
        {
            foreach (var prov in provenances.Where(p =>
                p is not null && p.FamilyId == familyId && p.BranchId == branchId))
            {
                provenanceByLink.TryAdd(prov.Link.Id, prov);
            }
        }

        var links = new List<AiContextLink>();
        foreach (var edge in projection.Edges
            .Where(e => includedPersonIds.Contains(e.FromPersonId) &&
                        includedPersonIds.Contains(e.ToPersonId))
            .OrderBy(e => e.RelationshipId)
            .Take(MaxContextLinks))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var citationId = FormatRelationshipCitationId(edge.RelationshipId);
            provenanceByLink.TryGetValue(edge.RelationshipId, out var prov);

            var category = prov?.Category ?? InferCategory(edge.Kind);
            var canReadLinkDates =
                trustedFieldPolicy.CanRead(viewerPrincipalId, edge.FromPersonId, ProfileField.LifeEvent) &&
                trustedFieldPolicy.CanRead(viewerPrincipalId, edge.ToPersonId, ProfileField.LifeEvent);
            DateOnly? startDate = canReadLinkDates ? prov?.StartDate : null;
            DateOnly? endDate = canReadLinkDates ? prov?.EndDate : null;

            // Omit free-text provenance strings from AI context and summaries because
            // RelationshipProvenance.Citation is not field-scoped and could disclose
            // hidden dates or notes; retain the opaque deterministic citation ID only.
            links.Add(new AiContextLink(
                edge.RelationshipId,
                edge.FromPersonId,
                edge.ToPersonId,
                edge.Kind,
                citationId,
                category,
                SourceCitation: null,
                startDate,
                endDate));

            citations[citationId] = new AiProvenanceCitation(
                citationId,
                AiCitationTargetKind.Relationship,
                edge.RelationshipId,
                familyId,
                branchId,
                $"Authorized {edge.Kind} relationship {edge.RelationshipId:N}");
        }

        return new AiAuthorizedRetrievalSnapshot(
            viewerPrincipalId,
            familyId,
            branchId,
            subjectPersonId,
            Array.AsReadOnly(records.ToArray()),
            Array.AsReadOnly(links.ToArray()),
            new ReadOnlyDictionary<string, AiProvenanceCitation>(citations));
    }

    private static IReadOnlyDictionary<ProfileField, string> ProjectAllowedFields(
        Guid viewerPrincipalId,
        Guid personId,
        IReadOnlyDictionary<ProfileField, string>? sensitiveFields,
        FieldPrivacyPolicy fieldPolicy)
    {
        if (sensitiveFields is null)
            return ReadOnlyDictionary<ProfileField, string>.Empty;

        var projected = AllowedAiProfileFields
            .Where(f => fieldPolicy.CanRead(viewerPrincipalId, personId, f))
            .Select(f => (Field: f, Raw: sensitiveFields.GetValueOrDefault(f)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Raw))
            .Select(x => (x.Field, Value: AiPromptSecurity.SanitizeUntrustedData(x.Raw!, MaxFieldValueLength)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Value) &&
                        !AiPromptSecurity.ContainsPromptInjection(x.Value) &&
                        !AiPromptSecurity.ContainsOutputDirectiveOrToolSmuggling(x.Value))
            .ToDictionary(x => x.Field, x => x.Value);

        return new ReadOnlyDictionary<ProfileField, string>(projected);
    }

    private static AssociationCategory InferCategory(RelationKind kind) =>
        kind is RelationKind.Parent or RelationKind.Spouse or RelationKind.Partner or RelationKind.Sibling
            ? AssociationCategory.Genealogical
            : AssociationCategory.Social;
}
