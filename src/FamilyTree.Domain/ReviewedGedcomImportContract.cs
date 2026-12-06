namespace FamilyTree.Domain;

/// <summary>
/// Review material returned by a trusted import provider. The canonical payload
/// is an immutable, versioned serialization of everything to be reviewed and
/// applied, not an authorization credential. It contains sensitive data and
/// must not be logged or disclosed outside an authorized review.
/// </summary>
public sealed record GedcomImportReviewMaterial(
    Guid ProposalId, string CanonicalPayload, string PayloadBinding);

public enum GedcomConflictResolutionAction { CreateNew, MergeIntoExisting, SkipIncoming }

/// <summary>
/// Explicit human decision for a reconciliation match surfaced during read-only
/// GEDCOM preview. Staging fails closed if any duplicate or conflict lacks a
/// valid decision; preview never auto-merges or writes persistence.
/// </summary>
public sealed record GedcomConflictResolution(
    string IncomingPointer,
    string? TargetCandidateId,
    GedcomConflictResolutionAction Action);

public sealed record GedcomPlannedPerson(
    Guid PersonId,
    string SourcePointer,
    string DisplayName,
    bool IsLiving,
    string? Sex,
    IReadOnlyList<GedcomEvent> Events);

public sealed record GedcomPlannedMerge(
    string SourcePointer,
    Guid ExistingPersonId,
    string? IncomingSex = null,
    bool? IncomingIsLiving = null,
    IReadOnlyList<GedcomEvent>? IncomingEvents = null);

public sealed record GedcomPlannedRelationship(
    Guid RelationshipId,
    Guid FromPersonId,
    Guid ToPersonId,
    RelationKind Kind,
    string? Label,
    GedcomPedigree Pedigree);

public sealed record GedcomImportCommitPlan(
    string SchemaVersion,
    Guid FamilyId,
    Guid BranchId,
    GedcomVersion SourceVersion,
    GedcomDocument ParsedDocument,
    IReadOnlyList<GedcomConflictResolution> Resolutions,
    IReadOnlyList<GedcomPlannedPerson> PeopleToAdd,
    IReadOnlyList<GedcomPlannedMerge> PeopleToMerge,
    IReadOnlyList<GedcomPlannedRelationship> RelationshipsToAdd,
    IReadOnlyList<GedcomSourceRecord> Sources,
    IReadOnlyList<string> Warnings,
    string SourceSha256Hex,
    string AuthorizedCandidatesDigest);

/// <summary>
/// Contract for a moderation-gated GEDCOM import provider (issue #13).
/// Every operation must obtain the verified actor from trusted server context,
/// not from request data. Identifiers and bindings passed to this interface
/// select resources; none confer identity or authority. A provider must fail
/// closed when that context, durable storage, or current authorization is
/// unavailable.
/// </summary>
public interface IReviewedGedcomImportProvider
{
    /// <summary>
    /// Atomically stage a proposal without writing the live graph. Resolve the
    /// verified submitter and check current active membership and submission
    /// authority for this exact family and branch. Snapshot the input before
    /// asynchronous use; validate bounds and supported GEDCOM semantics.
    ///
    /// If any duplicate or conflict is detected against the submitter's
    /// authorized records or within the incoming file, this overload fails
    /// closed rather than silently choosing; use
    /// <see cref="IReviewedGedcomImportResolutionProvider.StageWithResolutionsAsync"/>
    /// to supply explicit human-selected resolutions.
    /// </summary>
    Task<Guid> StageAsync(Guid familyId, Guid branchId, ReadOnlyMemory<byte> gedcom,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Return the exact persisted payload and its provider-generated binding
    /// only to a currently authorized independent reviewer of its family and
    /// branch. Recheck access on every read. No hidden candidate or graph data
    /// may be returned. Unavailable and unauthorized proposals must not become
    /// an existence oracle.
    /// </summary>
    Task<GedcomImportReviewMaterial> ReadForReviewAsync(Guid proposalId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically recheck the authenticated reviewer, independence from the
    /// submitter, and both actors' current authority for the stored family and
    /// branch. Verify the binding against the exact immutable stored payload
    /// displayed for review, its integrity and pending state. Revalidate every
    /// candidate, resolution, target, graph precondition and relevant version;
    /// stale or changed reconciliation requires a new proposal and review.
    ///
    /// Apply exactly the reviewed complete plan, mark the proposal reviewed and
    /// append a privacy-safe audit record in one durable transaction. Coordinate
    /// authorization changes and revocations with that transaction so a
    /// concurrent revocation cannot be bypassed. Failure, cancellation, races,
    /// duplicate requests or replay must not cause partial or repeated writes.
    /// </summary>
    Task ApproveAsync(Guid proposalId, string payloadBinding,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically verify the same reviewer, current authorization, pending
    /// state, integrity and exact reviewed binding as approval; reject without
    /// graph changes and append a privacy-safe audit record. Competing decisions,
    /// revocation, failure, cancellation and replay must fail closed.
    /// </summary>
    Task RejectAsync(Guid proposalId, string payloadBinding,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Extension of <see cref="IReviewedGedcomImportProvider"/> accepting explicit
/// human conflict/duplicate resolutions for staging a moderated GEDCOM import.
/// </summary>
public interface IReviewedGedcomImportResolutionProvider : IReviewedGedcomImportProvider
{
    Task<Guid> StageWithResolutionsAsync(Guid familyId, Guid branchId,
        ReadOnlyMemory<byte> gedcom, IReadOnlyList<GedcomConflictResolution> resolutions,
        CancellationToken cancellationToken = default);
}

