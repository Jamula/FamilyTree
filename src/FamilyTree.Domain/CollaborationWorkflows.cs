using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FamilyTree.Domain;

public enum CollaborationContributionStatus { PendingReview, Approved, Rejected, Revoked }

/// <summary>
/// Trusted scanner verdict for a photo descriptor. No binary is stored or scanned here.
/// Branch publication fails closed unless a non-contributor authority records Clean.
/// </summary>
public enum MediaScanVerdict { Unscanned, Clean, Rejected }
public enum GratitudeModerationStatus { None, PendingModeration, Approved, Rejected, Revoked }
public enum FeedbackSeverity { Low, Medium, High }
public enum FeedbackWorkflowStatus { Submitted, Triaged, Escalated, Closed, RejectedAsAbuse }

/// <summary>
/// Validated descriptor for a sourced media/photo reference. Holds metadata and
/// cryptographic digest only; binary storage and serving stay disabled until
/// trusted media authorization is enabled.
/// </summary>
public sealed record SourcedMediaDescriptor(
    Guid AssetId,
    string ContentType,
    string Sha256Hex,
    long ByteLength,
    string AttributionSource)
{
    public const long MaxByteLength = 10 * 1024 * 1024;
    private static readonly HashSet<string> AllowedContentTypes =
        new(["image/jpeg", "image/png", "image/webp"], StringComparer.Ordinal);

    public static SourcedMediaDescriptor Create(
        Guid assetId,
        string? contentType,
        string? sha256Hex,
        long byteLength,
        string? attributionSource)
    {
        var normalizedType = contentType?.Trim().ToLowerInvariant() ?? string.Empty;
        var normalizedHash = sha256Hex?.Trim().ToLowerInvariant() ?? string.Empty;
        var normalizedSource = attributionSource?.Trim() ?? string.Empty;
        var descriptor = new SourcedMediaDescriptor(
            assetId, normalizedType, normalizedHash, byteLength, normalizedSource);
        descriptor.Validate();
        return descriptor;
    }

    public void Validate()
    {
        if (AssetId == Guid.Empty ||
            !AllowedContentTypes.Contains(ContentType) ||
            !IsLowerHexSha256(Sha256Hex) ||
            ByteLength is <= 0 or > MaxByteLength ||
            string.IsNullOrWhiteSpace(AttributionSource) ||
            AttributionSource.Length > 300 ||
            CollaborationTextGuard.HasForbiddenControlCharacters(AttributionSource))
            throw new ArgumentException("Media descriptor is incomplete or invalid.");
    }

    private static bool IsLowerHexSha256(string value)
    {
        if (value.Length != 64) return false;
        foreach (var ch in value)
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        return true;
    }
}

public sealed record ContributionConsentState(
    bool SubjectIsMinor,
    bool SubjectConsentVerified,
    bool MediaOwnerConsentVerified,
    bool GuardianConsentVerified,
    MediaScanVerdict MediaScan = MediaScanVerdict.Unscanned);

public sealed record SourcedContributionPayload(
    string PrivateDetails,
    string SourceCitation,
    SourcedMediaDescriptor? Media,
    DateOnly? OccurredOn = null);

/// <summary>
/// Sourced member contribution (life event, family story, or photo descriptor)
/// with explicit subject/media/minor consent gates and independent moderation.
/// Private narrative, event dates, and source citations are never publicly serialized.
/// </summary>
public sealed class SourcedContribution
{
    private readonly string _privateDetails;
    private readonly string _sourceCitation;
    private readonly SourcedMediaDescriptor? _media;
    private readonly DateOnly? _occurredOn;

    public Guid Id { get; }
    public Guid FamilyId { get; }
    public Guid BranchId { get; }
    public Guid ContributorPrincipalId { get; }
    public Guid SubjectPersonId { get; }
    public MemberContributionKind Kind { get; }
    public Visibility Visibility { get; }
    public CollaborationContributionStatus Status { get; }
    public ContributionConsentState Consent { get; }
    public Guid? ModeratorPrincipalId { get; }
    public DateTimeOffset CreatedUtc { get; }
    public DateTimeOffset? ReviewedUtc { get; }
    public bool HasMedia => _media is not null;

    private SourcedContribution(
        Guid id,
        Guid familyId,
        Guid branchId,
        Guid contributorPrincipalId,
        Guid subjectPersonId,
        MemberContributionKind kind,
        Visibility visibility,
        CollaborationContributionStatus status,
        DateOnly? occurredOn,
        ContributionConsentState consent,
        Guid? moderatorPrincipalId,
        DateTimeOffset createdUtc,
        DateTimeOffset? reviewedUtc,
        string privateDetails,
        string sourceCitation,
        SourcedMediaDescriptor? media)
    {
        Id = id;
        FamilyId = familyId;
        BranchId = branchId;
        ContributorPrincipalId = contributorPrincipalId;
        SubjectPersonId = subjectPersonId;
        Kind = kind;
        Visibility = visibility;
        Status = status;
        _occurredOn = occurredOn;
        Consent = consent;
        ModeratorPrincipalId = moderatorPrincipalId;
        CreatedUtc = createdUtc;
        ReviewedUtc = reviewedUtc;
        _privateDetails = privateDetails;
        _sourceCitation = sourceCitation;
        _media = media;
    }

    public static SourcedContribution Submit(
        Guid familyId,
        Guid branchId,
        Guid contributorPrincipalId,
        Guid subjectPersonId,
        MemberContributionKind kind,
        string? privateDetails,
        string? sourceCitation,
        SourcedMediaDescriptor? media,
        bool subjectIsMinor,
        DateOnly? occurredOn,
        DateTimeOffset createdUtc)
    {
        ValidateCoreFields(familyId, branchId, contributorPrincipalId, subjectPersonId,
            kind, privateDetails, sourceCitation, media, occurredOn);

        return new SourcedContribution(
            Guid.NewGuid(), familyId, branchId, contributorPrincipalId, subjectPersonId,
            kind, Visibility.PersonAndRecipient, CollaborationContributionStatus.PendingReview,
            occurredOn, new ContributionConsentState(subjectIsMinor, false, false, false),
            null, createdUtc, null,
            privateDetails?.Trim() ?? string.Empty,
            sourceCitation!.Trim(),
            media);
    }

    public static SourcedContribution Rehydrate(
        Guid id,
        Guid familyId,
        Guid branchId,
        Guid contributorPrincipalId,
        Guid subjectPersonId,
        MemberContributionKind kind,
        Visibility visibility,
        CollaborationContributionStatus status,
        DateOnly? occurredOn,
        ContributionConsentState consent,
        Guid? moderatorPrincipalId,
        DateTimeOffset createdUtc,
        DateTimeOffset? reviewedUtc,
        string privateDetails,
        string sourceCitation,
        SourcedMediaDescriptor? media)
    {
        ArgumentNullException.ThrowIfNull(consent);
        if (id == Guid.Empty || !Enum.IsDefined(visibility) || !Enum.IsDefined(status))
            throw new InvalidDataException("Persisted contribution metadata is invalid.");
        if (moderatorPrincipalId == Guid.Empty || moderatorPrincipalId == contributorPrincipalId)
            throw new InvalidDataException("Persisted contribution moderator is invalid.");
        if ((status is CollaborationContributionStatus.Approved or CollaborationContributionStatus.Rejected) &&
            (moderatorPrincipalId is null || reviewedUtc is null))
            throw new InvalidDataException("Persisted moderation state is incomplete.");
        try
        {
            ValidateCoreFields(familyId, branchId, contributorPrincipalId, subjectPersonId,
                kind, privateDetails, sourceCitation, media, occurredOn);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Persisted contribution payload is invalid.", ex);
        }

        return new SourcedContribution(
            id, familyId, branchId, contributorPrincipalId, subjectPersonId,
            kind, visibility, status, occurredOn, consent, moderatorPrincipalId,
            createdUtc, reviewedUtc, privateDetails.Trim(), sourceCitation.Trim(), media);
    }

    public SourcedContribution Review(
        Guid verifiedModeratorId,
        Guid moderatorFamilyId,
        Guid moderatorBranchId,
        bool canModerate,
        bool approve,
        DateTimeOffset reviewedUtc)
    {
        if (verifiedModeratorId == Guid.Empty ||
            verifiedModeratorId == ContributorPrincipalId ||
            moderatorFamilyId != FamilyId ||
            moderatorBranchId != BranchId ||
            !canModerate ||
            Status != CollaborationContributionStatus.PendingReview)
            throw new UnauthorizedAccessException("Contribution review denied.");

        return new SourcedContribution(
            Id, FamilyId, BranchId, ContributorPrincipalId, SubjectPersonId, Kind,
            Visibility,
            approve ? CollaborationContributionStatus.Approved : CollaborationContributionStatus.Rejected,
            _occurredOn, Consent, verifiedModeratorId, CreatedUtc, reviewedUtc,
            _privateDetails, _sourceCitation, _media);
    }

    public SourcedContribution UpdateConsent(
        Guid actorId,
        Guid actorFamilyId,
        Guid actorBranchId,
        bool isAuthorizedConsentAuthority,
        bool subjectConsentVerified,
        bool mediaOwnerConsentVerified,
        bool guardianConsentVerified)
    {
        if (actorId == Guid.Empty ||
            actorFamilyId != FamilyId ||
            actorBranchId != BranchId ||
            !isAuthorizedConsentAuthority ||
            Status is CollaborationContributionStatus.Rejected or CollaborationContributionStatus.Revoked)
            throw new UnauthorizedAccessException("Contribution consent update denied.");

        var updatedConsent = Consent with
        {
            SubjectConsentVerified = subjectConsentVerified,
            MediaOwnerConsentVerified = mediaOwnerConsentVerified,
            GuardianConsentVerified = guardianConsentVerified
        };
        return new SourcedContribution(
            Id, FamilyId, BranchId, ContributorPrincipalId, SubjectPersonId, Kind,
            Visibility, Status, _occurredOn, updatedConsent, ModeratorPrincipalId,
            CreatedUtc, ReviewedUtc, _privateDetails, _sourceCitation, _media);
    }

    /// <summary>
    /// Records a trusted scan verdict. The contributor cannot self-attest, and
    /// this method never accepts or inspects photo bytes.
    /// </summary>
    public SourcedContribution RecordMediaScan(
        Guid scannerId,
        Guid scannerFamilyId,
        Guid scannerBranchId,
        bool isTrustedScanAuthority,
        MediaScanVerdict verdict)
    {
        if (!Enum.IsDefined(verdict) || verdict == MediaScanVerdict.Unscanned)
            throw new ArgumentException("Media scan verdict must be clean or rejected.");
        if (Kind != MemberContributionKind.Photo ||
            scannerId == Guid.Empty ||
            scannerId == ContributorPrincipalId ||
            scannerFamilyId != FamilyId ||
            scannerBranchId != BranchId ||
            !isTrustedScanAuthority ||
            Status is CollaborationContributionStatus.Rejected or CollaborationContributionStatus.Revoked)
            throw new UnauthorizedAccessException("Media scan update denied.");

        return new SourcedContribution(
            Id, FamilyId, BranchId, ContributorPrincipalId, SubjectPersonId, Kind,
            Visibility, Status, _occurredOn, Consent with { MediaScan = verdict },
            ModeratorPrincipalId, CreatedUtc, ReviewedUtc, _privateDetails, _sourceCitation, _media);
    }

    public SourcedContribution Revoke(
        Guid actorId,
        Guid actorFamilyId,
        Guid actorBranchId,
        bool canModerate,
        DateTimeOffset revokedUtc)
    {
        var allowed = actorId != Guid.Empty &&
            actorFamilyId == FamilyId &&
            actorBranchId == BranchId &&
            (actorId == ContributorPrincipalId || canModerate) &&
            Status != CollaborationContributionStatus.Revoked;
        if (!allowed)
            throw new UnauthorizedAccessException("Contribution revocation denied.");

        return new SourcedContribution(
            Id, FamilyId, BranchId, ContributorPrincipalId, SubjectPersonId, Kind,
            Visibility.PersonAndRecipient, CollaborationContributionStatus.Revoked,
            _occurredOn, Consent with
            {
                SubjectConsentVerified = false,
                MediaOwnerConsentVerified = false,
                GuardianConsentVerified = false,
                MediaScan = MediaScanVerdict.Unscanned
            },
            actorId == ContributorPrincipalId ? ModeratorPrincipalId : actorId,
            CreatedUtc, revokedUtc, _privateDetails, _sourceCitation, _media);
    }

    public bool CanView(
        Guid viewerId,
        Guid viewerFamilyId,
        Guid viewerBranchId,
        bool isModerator,
        bool viewerHasBranchPermission,
        bool viewerHasFieldPermission)
    {
        if (viewerId == Guid.Empty || viewerFamilyId != FamilyId || viewerBranchId != BranchId)
            return false;
        if (viewerId == ContributorPrincipalId)
            return true;
        if (isModerator && Status == CollaborationContributionStatus.PendingReview)
            return true;
        if (Status != CollaborationContributionStatus.Approved || !viewerHasBranchPermission)
            return false;

        return Kind == MemberContributionKind.Photo
            ? GratitudePrivacyGate.CanPublishMedia(
                Consent.SubjectConsentVerified,
                Consent.MediaOwnerConsentVerified,
                moderatorApproved: true,
                viewerHasFieldPermission,
                Consent.SubjectIsMinor,
                Consent.GuardianConsentVerified,
                Consent.MediaScan == MediaScanVerdict.Clean)
            : GratitudePrivacyGate.CanPublishContribution(
                Consent.SubjectConsentVerified,
                moderatorApproved: true,
                viewerHasFieldPermission,
                Consent.SubjectIsMinor,
                Consent.GuardianConsentVerified);
    }

    public SourcedContributionPayload RevealPayload(
        Guid viewerId,
        Guid viewerFamilyId,
        Guid viewerBranchId,
        bool isModerator,
        bool viewerHasBranchPermission,
        bool viewerHasFieldPermission) =>
        CanView(viewerId, viewerFamilyId, viewerBranchId, isModerator,
            viewerHasBranchPermission, viewerHasFieldPermission)
            ? new SourcedContributionPayload(_privateDetails, _sourceCitation, _media, _occurredOn)
            : throw new UnauthorizedAccessException("Contribution details denied.");

    private static void ValidateCoreFields(
        Guid familyId,
        Guid branchId,
        Guid contributorPrincipalId,
        Guid subjectPersonId,
        MemberContributionKind kind,
        string? privateDetails,
        string? sourceCitation,
        SourcedMediaDescriptor? media,
        DateOnly? occurredOn)
    {
        if (familyId == Guid.Empty || branchId == Guid.Empty ||
            contributorPrincipalId == Guid.Empty || subjectPersonId == Guid.Empty ||
            !Enum.IsDefined(kind) ||
            (kind == MemberContributionKind.Photo) != (media is not null) ||
            (kind != MemberContributionKind.Photo && string.IsNullOrWhiteSpace(privateDetails)) ||
            (privateDetails is not null && (privateDetails.Length > 4000 ||
                CollaborationTextGuard.HasForbiddenControlCharacters(privateDetails))) ||
            string.IsNullOrWhiteSpace(sourceCitation) ||
            sourceCitation.Length > 500 ||
            CollaborationTextGuard.HasForbiddenControlCharacters(sourceCitation) ||
            (occurredOn is DateOnly d && d.Year is < 1000 or > 2100))
            throw new ArgumentException("Sourced contribution is incomplete or invalid.");

        media?.Validate();
    }
}

/// <summary>
/// Recipient-private gratitude workflow. Broader branch/family display requires
/// explicit recipient consent, sender consent, and independent moderation
/// approval, with immediate revocation back to recipient-private.
/// </summary>
public sealed class GratitudeWorkflowEntry
{
    private readonly string _message;

    public Guid Id { get; }
    public Guid FamilyId { get; }
    public Guid BranchId { get; }
    public Guid SenderPrincipalId { get; }
    public Guid RecipientPrincipalId { get; }
    public Visibility Visibility { get; }
    public bool SenderConsentGranted { get; }
    public bool RecipientConsentGranted { get; }
    public GratitudeModerationStatus ModerationStatus { get; }
    public Guid? ModeratorPrincipalId { get; }
    public DateTimeOffset CreatedUtc { get; }
    public DateTimeOffset UpdatedUtc { get; }

    private GratitudeWorkflowEntry(
        Guid id,
        Guid familyId,
        Guid branchId,
        Guid senderPrincipalId,
        Guid recipientPrincipalId,
        Visibility visibility,
        bool senderConsentGranted,
        bool recipientConsentGranted,
        GratitudeModerationStatus moderationStatus,
        Guid? moderatorPrincipalId,
        DateTimeOffset createdUtc,
        DateTimeOffset updatedUtc,
        string message)
    {
        Id = id;
        FamilyId = familyId;
        BranchId = branchId;
        SenderPrincipalId = senderPrincipalId;
        RecipientPrincipalId = recipientPrincipalId;
        Visibility = visibility;
        SenderConsentGranted = senderConsentGranted;
        RecipientConsentGranted = recipientConsentGranted;
        ModerationStatus = moderationStatus;
        ModeratorPrincipalId = moderatorPrincipalId;
        CreatedUtc = createdUtc;
        UpdatedUtc = updatedUtc;
        _message = message;
    }

    public static GratitudeWorkflowEntry Create(
        Guid familyId,
        Guid branchId,
        Guid senderPrincipalId,
        Guid recipientPrincipalId,
        string? message,
        DateTimeOffset createdUtc)
    {
        ValidateCoreFields(familyId, branchId, senderPrincipalId, recipientPrincipalId, message);
        return new GratitudeWorkflowEntry(
            Guid.NewGuid(), familyId, branchId, senderPrincipalId, recipientPrincipalId,
            Visibility.PersonAndRecipient, false, false, GratitudeModerationStatus.None,
            null, createdUtc, createdUtc, message!.Trim());
    }

    public static GratitudeWorkflowEntry Rehydrate(
        Guid id,
        Guid familyId,
        Guid branchId,
        Guid senderPrincipalId,
        Guid recipientPrincipalId,
        Visibility visibility,
        bool senderConsentGranted,
        bool recipientConsentGranted,
        GratitudeModerationStatus moderationStatus,
        Guid? moderatorPrincipalId,
        DateTimeOffset createdUtc,
        DateTimeOffset updatedUtc,
        string message)
    {
        if (id == Guid.Empty || !Enum.IsDefined(visibility) || !Enum.IsDefined(moderationStatus))
            throw new InvalidDataException("Persisted gratitude metadata is invalid.");
        if (moderatorPrincipalId == Guid.Empty ||
            moderatorPrincipalId == senderPrincipalId ||
            moderatorPrincipalId == recipientPrincipalId)
            throw new InvalidDataException("Persisted gratitude moderator is invalid.");
        if (visibility == Visibility.BranchMembers &&
            (!senderConsentGranted || !recipientConsentGranted ||
             moderationStatus != GratitudeModerationStatus.Approved || moderatorPrincipalId is null))
            throw new InvalidDataException("Persisted gratitude visibility violates privacy invariants.");
        try
        {
            ValidateCoreFields(familyId, branchId, senderPrincipalId, recipientPrincipalId, message);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Persisted gratitude payload is invalid.", ex);
        }

        return new GratitudeWorkflowEntry(
            id, familyId, branchId, senderPrincipalId, recipientPrincipalId,
            visibility, senderConsentGranted, recipientConsentGranted, moderationStatus,
            moderatorPrincipalId, createdUtc, updatedUtc, message.Trim());
    }

    public GratitudeWorkflowEntry GrantConsent(
        Guid actorId,
        Guid actorFamilyId,
        Guid actorBranchId,
        bool requestBroaderDisplay,
        DateTimeOffset updatedUtc)
    {
        var isSender = actorId == SenderPrincipalId;
        var isRecipient = actorId == RecipientPrincipalId;
        if (actorId == Guid.Empty || actorFamilyId != FamilyId || actorBranchId != BranchId ||
            (!isSender && !isRecipient))
            throw new UnauthorizedAccessException("Gratitude consent update denied.");

        var senderConsent = SenderConsentGranted || isSender;
        var recipientConsent = RecipientConsentGranted || isRecipient;
        if (Visibility == Visibility.BranchMembers &&
            ModerationStatus == GratitudeModerationStatus.Approved &&
            senderConsent && recipientConsent &&
            ModeratorPrincipalId is not null)
        {
            return new GratitudeWorkflowEntry(
                Id, FamilyId, BranchId, SenderPrincipalId, RecipientPrincipalId,
                Visibility.BranchMembers, senderConsent, recipientConsent,
                GratitudeModerationStatus.Approved, ModeratorPrincipalId,
                CreatedUtc, updatedUtc, _message);
        }

        var nextModeration = requestBroaderDisplay || (senderConsent && recipientConsent)
            ? GratitudeModerationStatus.PendingModeration
            : ModerationStatus;

        return new GratitudeWorkflowEntry(
            Id, FamilyId, BranchId, SenderPrincipalId, RecipientPrincipalId,
            Visibility.PersonAndRecipient, senderConsent, recipientConsent,
            nextModeration, null, CreatedUtc, updatedUtc, _message);
    }

    public GratitudeWorkflowEntry ModerateDisplay(
        Guid moderatorId,
        Guid moderatorFamilyId,
        Guid moderatorBranchId,
        bool canModerate,
        bool approve,
        DateTimeOffset reviewedUtc)
    {
        if (moderatorId == Guid.Empty ||
            moderatorId == SenderPrincipalId ||
            moderatorId == RecipientPrincipalId ||
            moderatorFamilyId != FamilyId ||
            moderatorBranchId != BranchId ||
            !canModerate ||
            ModerationStatus != GratitudeModerationStatus.PendingModeration)
            throw new UnauthorizedAccessException("Gratitude moderation denied.");

        if (approve && (!RecipientConsentGranted || !SenderConsentGranted))
            throw new UnauthorizedAccessException("Explicit recipient and sender consent required before broader display.");

        return new GratitudeWorkflowEntry(
            Id, FamilyId, BranchId, SenderPrincipalId, RecipientPrincipalId,
            approve ? Visibility.BranchMembers : Visibility.PersonAndRecipient,
            SenderConsentGranted, RecipientConsentGranted,
            approve ? GratitudeModerationStatus.Approved : GratitudeModerationStatus.Rejected,
            moderatorId, CreatedUtc, reviewedUtc, _message);
    }

    public GratitudeWorkflowEntry RevokeDisplay(
        Guid actorId,
        Guid actorFamilyId,
        Guid actorBranchId,
        bool canModerate,
        DateTimeOffset revokedUtc)
    {
        var isSender = actorId == SenderPrincipalId;
        var isRecipient = actorId == RecipientPrincipalId;
        var isModerator = canModerate && !isSender && !isRecipient;
        if (actorId == Guid.Empty || actorFamilyId != FamilyId || actorBranchId != BranchId ||
            (!isSender && !isRecipient && !isModerator))
            throw new UnauthorizedAccessException("Gratitude revocation denied.");

        return new GratitudeWorkflowEntry(
            Id, FamilyId, BranchId, SenderPrincipalId, RecipientPrincipalId,
            Visibility.PersonAndRecipient,
            !isSender && SenderConsentGranted,
            !isRecipient && RecipientConsentGranted,
            GratitudeModerationStatus.Revoked,
            isModerator ? actorId : ModeratorPrincipalId,
            CreatedUtc, revokedUtc, _message);
    }

    public bool CanRead(
        Guid viewerId,
        Guid viewerFamilyId,
        Guid viewerBranchId,
        bool viewerHasBranchPermission)
    {
        if (viewerId == Guid.Empty || viewerFamilyId != FamilyId || viewerBranchId != BranchId)
            return false;
        if (viewerId == SenderPrincipalId || viewerId == RecipientPrincipalId)
            return true;

        return Visibility == Visibility.BranchMembers &&
            GratitudePrivacyGate.CanDisplayGratitudeBroadly(
                SenderConsentGranted,
                RecipientConsentGranted,
                ModerationStatus == GratitudeModerationStatus.Approved,
                viewerHasBranchPermission,
                ModerationStatus == GratitudeModerationStatus.Revoked);
    }

    public string RevealMessage(
        Guid viewerId,
        Guid viewerFamilyId,
        Guid viewerBranchId,
        bool viewerHasBranchPermission) =>
        CanRead(viewerId, viewerFamilyId, viewerBranchId, viewerHasBranchPermission)
            ? _message
            : throw new UnauthorizedAccessException("Gratitude message denied.");

    public string RevealForModeration(
        Guid moderatorId,
        Guid moderatorFamilyId,
        Guid moderatorBranchId,
        bool canModerate) =>
        moderatorId != Guid.Empty &&
        moderatorId != SenderPrincipalId &&
        moderatorId != RecipientPrincipalId &&
        moderatorFamilyId == FamilyId &&
        moderatorBranchId == BranchId &&
        canModerate &&
        ModerationStatus == GratitudeModerationStatus.PendingModeration &&
        SenderConsentGranted &&
        RecipientConsentGranted
            ? _message
            : throw new UnauthorizedAccessException("Gratitude moderation read denied.");

    private static void ValidateCoreFields(
        Guid familyId,
        Guid branchId,
        Guid senderPrincipalId,
        Guid recipientPrincipalId,
        string? message)
    {
        if (familyId == Guid.Empty || branchId == Guid.Empty ||
            senderPrincipalId == Guid.Empty || recipientPrincipalId == Guid.Empty ||
            senderPrincipalId == recipientPrincipalId ||
            string.IsNullOrWhiteSpace(message) || message.Length > 1000 ||
            CollaborationTextGuard.HasForbiddenControlCharacters(message))
            throw new ArgumentException("Gratitude entry is incomplete or invalid.");
    }
}

public sealed record FeedbackAbusePolicy(
    int MaxSubmissionsPerPrincipalPerWindow = 5,
    int MaxSubmissionsPerFamilyPerWindow = 20,
    TimeSpan? Window = null,
    TimeSpan? Cooldown = null,
    TimeSpan? DuplicateWindow = null,
    int MaxTrackedPrincipals = 256,
    int MaxTrackedFamilies = 64,
    TimeSpan? AbuseBlock = null)
{
    public static FeedbackAbusePolicy Default { get; } = new();

    public TimeSpan EffectiveWindow => Window ?? TimeSpan.FromHours(1);
    public TimeSpan EffectiveCooldown => Cooldown ?? TimeSpan.FromSeconds(30);
    public TimeSpan EffectiveDuplicateWindow => DuplicateWindow ?? TimeSpan.FromMinutes(15);
    public TimeSpan EffectiveAbuseBlock => AbuseBlock ?? TimeSpan.FromHours(1);

    public void Validate()
    {
        if (MaxSubmissionsPerPrincipalPerWindow is < 1 or > 100 ||
            MaxSubmissionsPerFamilyPerWindow is < 1 or > 1000 ||
            MaxSubmissionsPerFamilyPerWindow < MaxSubmissionsPerPrincipalPerWindow ||
            EffectiveWindow < TimeSpan.FromMinutes(1) || EffectiveWindow > TimeSpan.FromHours(24) ||
            EffectiveCooldown < TimeSpan.Zero || EffectiveCooldown > EffectiveWindow ||
            EffectiveDuplicateWindow < TimeSpan.Zero || EffectiveDuplicateWindow > TimeSpan.FromHours(24) ||
            EffectiveAbuseBlock < TimeSpan.Zero || EffectiveAbuseBlock > TimeSpan.FromHours(24) ||
            MaxTrackedPrincipals is < 1 or > 10_000 ||
            MaxTrackedFamilies is < 1 or > 10_000)
            throw new ArgumentException("Feedback abuse policy is invalid.");
    }
}

public sealed class FeedbackRateLimitException : InvalidOperationException
{
    public FeedbackRateLimitException(string message) : base(message) { }
}

/// <summary>
/// Bounded, deterministic in-memory rate limiter and duplicate-flood guard.
/// Holds only SHA-256 content hashes and timestamps (never private feedback text).
/// </summary>
public sealed class FeedbackRateLimiter
{
    private readonly FeedbackAbusePolicy _policy;
    private readonly Lock _sync = new();
    private readonly Dictionary<Guid, List<(DateTimeOffset At, string ContentHash)>> _principalHistory = [];
    private readonly Dictionary<Guid, List<DateTimeOffset>> _familyHistory = [];
    private readonly Dictionary<(Guid FamilyId, Guid SubmitterId), DateTimeOffset> _abuseBlocks = [];

    public FeedbackRateLimiter(FeedbackAbusePolicy? policy = null)
    {
        _policy = policy ?? FeedbackAbusePolicy.Default;
        _policy.Validate();
    }

    public void CheckAndRecord(Guid familyId, Guid submitterId, string contentHash, DateTimeOffset nowUtc)
    {
        if (familyId == Guid.Empty || submitterId == Guid.Empty || string.IsNullOrWhiteSpace(contentHash))
            throw new ArgumentException("Rate limit key is invalid.");

        lock (_sync)
        {
            if (_abuseBlocks.TryGetValue((familyId, submitterId), out var blockedUntil) && nowUtc < blockedUntil)
                throw new FeedbackRateLimitException("Feedback blocked after abuse rejection.");

            var windowCutoff = nowUtc - _policy.EffectiveWindow;
            var dupCutoff = nowUtc - _policy.EffectiveDuplicateWindow;
            PruneExpired(windowCutoff, dupCutoff);

            if (!_familyHistory.TryGetValue(familyId, out var familyEvents))
            {
                if (_familyHistory.Count >= _policy.MaxTrackedFamilies)
                    throw new FeedbackRateLimitException("Feedback capacity temporarily reached.");
                familyEvents = [];
            }

            if (!_principalHistory.TryGetValue(submitterId, out var principalEvents))
            {
                if (_principalHistory.Count >= _policy.MaxTrackedPrincipals)
                    throw new FeedbackRateLimitException("Feedback capacity temporarily reached.");
                principalEvents = [];
            }

            if (principalEvents.Count > 0)
            {
                var latest = principalEvents[^1].At;
                if (nowUtc - latest < _policy.EffectiveCooldown)
                    throw new FeedbackRateLimitException("Feedback cooldown active.");
            }

            if (principalEvents.Count(e => e.At > windowCutoff) >= _policy.MaxSubmissionsPerPrincipalPerWindow)
                throw new FeedbackRateLimitException("Per-member feedback rate limit exceeded.");

            if (familyEvents.Count(t => t > windowCutoff) >= _policy.MaxSubmissionsPerFamilyPerWindow)
                throw new FeedbackRateLimitException("Per-family feedback rate limit exceeded.");

            if (_policy.EffectiveDuplicateWindow > TimeSpan.Zero &&
                principalEvents.Any(e => e.At > dupCutoff &&
                    string.Equals(e.ContentHash, contentHash, StringComparison.Ordinal)))
                throw new FeedbackRateLimitException("Duplicate feedback submission blocked.");

            principalEvents.Add((nowUtc, contentHash));
            familyEvents.Add(nowUtc);
            _principalHistory[submitterId] = principalEvents;
            _familyHistory[familyId] = familyEvents;
        }
    }

    public void RecordAbuseRejection(Guid familyId, Guid submitterId, DateTimeOffset rejectedUtc)
    {
        if (familyId == Guid.Empty || submitterId == Guid.Empty)
            throw new ArgumentException("Abuse block key is invalid.");
        if (_policy.EffectiveAbuseBlock <= TimeSpan.Zero)
            return;

        lock (_sync)
            _abuseBlocks[(familyId, submitterId)] = rejectedUtc + _policy.EffectiveAbuseBlock;
    }

    private void PruneExpired(DateTimeOffset windowCutoff, DateTimeOffset dupCutoff)
    {
        var keepCutoff = windowCutoff < dupCutoff ? windowCutoff : dupCutoff;
        foreach (var key in _principalHistory.Keys.ToList())
        {
            var list = _principalHistory[key];
            list.RemoveAll(e => e.At <= keepCutoff);
            if (list.Count == 0) _principalHistory.Remove(key);
        }

        foreach (var key in _familyHistory.Keys.ToList())
        {
            var list = _familyHistory[key];
            list.RemoveAll(t => t <= windowCutoff);
            if (list.Count == 0) _familyHistory.Remove(key);
        }
    }
}

public sealed record SanitizedFeedbackText(string RedactedText, int RedactionsApplied, bool PassedLeakCheck);

public sealed record PublicFeedbackEscalationPayload(
    string Title,
    string Body,
    IReadOnlyList<string> Labels,
    FeedbackTopic Topic,
    FeedbackSeverity Severity,
    int RedactionsApplied,
    bool StrictlyCanned);

/// <summary>
/// Deterministic PII, member-ID, and family-name scrubber for feedback review
/// and strictly canned public GitHub escalation drafts. Arbitrary free text is
/// never appended to public GitHub issue bodies.
/// </summary>
public static class FeedbackPiiSanitizer
{
    private const string RedactedId = "[REDACTED_ID]";
    private const string RedactedEmail = "[REDACTED_EMAIL]";
    private const string RedactedPhone = "[REDACTED_PHONE]";
    private const string RedactedUrl = "[REDACTED_URL]";
    private const string RedactedIp = "[REDACTED_IP]";
    private const string RedactedDate = "[REDACTED_DATE]";
    private const string RedactedHandle = "[REDACTED_HANDLE]";
    private const string RedactedPii = "[REDACTED_PII]";
    private const string RedactedAddress = "[REDACTED_ADDRESS]";
    private const string RedactedTerm = "[REDACTED_TERM]";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex GuidPattern = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b|\b[0-9a-fA-F]{32}\b",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex EmailPattern = new(
        @"[A-Za-z0-9._%+\-]+(?:\s*(?:@|\[at\]|\(at\))\s*)[A-Za-z0-9.\-]+(?:\s*(?:\.|\[dot\]|\(dot\))\s*)[A-Za-z]{2,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);

    private static readonly Regex UrlPattern = new(
        @"(?:https?://|ftp://|www\.)\S+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);

    private static readonly Regex Ipv4Pattern = new(
        @"\b(?:\d{1,3}\.){3}\d{1,3}\b",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex SsnPattern = new(
        @"\b\d{3}-\d{2}-\d{4}\b",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex AddressPattern = new(
        @"\b\d{1,6}\s+[A-Za-z0-9.'\-]+(?:\s+[A-Za-z0-9.'\-]+){0,3}\s+(?:St(?:reet)?|Ave(?:nue)?|Rd|Road|Ln|Lane|Dr(?:ive)?|Blvd|Boulevard|Ct|Court|Pl|Place|Way|Cir(?:cle)?|Pkwy|Parkway|Terr?(?:ace)?|Apt|Suite|Unit)\b\.?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);

    private static readonly Regex ZipPattern = new(
        @"\b\d{5}(?:-\d{4})?\b",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex FamilyPhrasePattern = new(
        @"\b(?!(?:the|this|that|our|your|his|her|its|one|any|each|every|same|other|main|local|private|public|sample|test)\b)[A-Za-z]{3,}\s+(?:family|branch|household|clan)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);

    private static readonly Regex PhonePattern = new(
        @"(?<!\w)(?:\+?\d{1,3}[\s.\-]?)?(?:\(\d{2,4}\)|\d{2,4})[\s.\-]?\d{3,4}[\s.\-]?\d{3,4}(?!\w)|\b\d{3}[\s.\-]\d{4}\b",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex DatePattern = new(
        @"\b(?:\d{4}[-/]\d{1,2}[-/]\d{1,2}|\d{1,2}[-/]\d{1,2}[-/]\d{2,4}|(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:t(?:ember)?)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\s+\d{1,2},?\s+\d{4}|\d{1,2}\s+(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:t(?:ember)?)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?),?\s+\d{4})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);

    private static readonly Regex HandlePattern = new(
        @"(?<!\w)@[A-Za-z0-9_.\-]{2,}",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex WhitespacePattern = new(
        @"\s+",
        RegexOptions.Compiled, RegexTimeout);

    public static string NormalizeForToken(string text) =>
        WhitespacePattern.Replace(StripFormatAndNormalize(text).Trim(), " ").ToLowerInvariant();

    public static string ComputeContentHash(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeForToken(text)));
        return Convert.ToHexStringLower(bytes);
    }

    public static SanitizedFeedbackText StripSensitiveData(
        string? input,
        IReadOnlyCollection<string>? forbiddenTerms = null,
        IReadOnlyCollection<Guid>? forbiddenIds = null)
    {
        if (string.IsNullOrWhiteSpace(input))
            return new SanitizedFeedbackText(string.Empty, 0, true);
        if (input.Length > 1000 || CollaborationTextGuard.HasForbiddenControlCharacters(input))
            throw new ArgumentException("Feedback text is invalid.");

        var normalizedTerms = PrepareForbiddenTerms(forbiddenTerms);
        var normalizedIds = PrepareForbiddenIds(forbiddenIds);
        var text = StripFormatAndNormalize(input).Trim();
        var redactions = 0;

        foreach (var idToken in normalizedIds)
            text = ReplaceLiteral(text, idToken, RedactedId, ref redactions);

        text = ReplacePattern(text, GuidPattern, RedactedId, ref redactions);
        text = ReplacePattern(text, EmailPattern, RedactedEmail, ref redactions);
        text = ReplacePattern(text, UrlPattern, RedactedUrl, ref redactions);
        text = ReplacePattern(text, Ipv4Pattern, RedactedIp, ref redactions);
        text = ReplacePattern(text, SsnPattern, RedactedPii, ref redactions);
        text = ReplacePattern(text, AddressPattern, RedactedAddress, ref redactions);
        text = ReplacePattern(text, ZipPattern, RedactedAddress, ref redactions);
        text = ReplacePattern(text, DatePattern, RedactedDate, ref redactions);
        text = ReplacePattern(text, PhonePattern, RedactedPhone, ref redactions);
        text = ReplacePattern(text, HandlePattern, RedactedHandle, ref redactions);
        text = ReplacePattern(text, FamilyPhrasePattern, RedactedTerm, ref redactions);

        foreach (var term in normalizedTerms)
            text = ReplaceTermFlexible(text, term, ref redactions);

        var cleaned = WhitespacePattern.Replace(text, " ").Trim();
        var passed = !ContainsSensitiveLeak(cleaned, normalizedTerms, normalizedIds);
        return new SanitizedFeedbackText(passed ? cleaned : string.Empty, redactions, passed);
    }

    /// <summary>
    /// Builds a fail-closed public GitHub escalation draft. Always runs
    /// deterministic PII scrubbing on any internal summary note for audit
    /// telemetry, and emits strictly canned category/severity text so arbitrary
    /// free text can never leak private names, dates, addresses, or IDs.
    /// </summary>
    public static PublicFeedbackEscalationPayload BuildPublicEscalationPayload(
        FeedbackTopic topic,
        FeedbackSeverity severity,
        string? internalSummaryNote = null,
        IReadOnlyCollection<string>? forbiddenTerms = null,
        IReadOnlyCollection<Guid>? forbiddenIds = null)
    {
        if (!Enum.IsDefined(topic) || !Enum.IsDefined(severity))
            throw new ArgumentException("Feedback classification is invalid.");

        var scrubbed = StripSensitiveData(internalSummaryNote, forbiddenTerms, forbiddenIds);
        var canned = PrivateFeedback.CreateCannedDraft(topic);
        var labels = new[]
        {
            canned.Label,
            $"topic:{topic.ToString().ToLowerInvariant()}",
            $"severity:{severity.ToString().ToLowerInvariant()}"
        };
        var title = $"[Feedback][{severity}] {topic} follow-up";
        var body = $"{canned.Body} Severity classification: {severity.ToString().ToLowerInvariant()}.";

        return new PublicFeedbackEscalationPayload(
            title, body, labels, topic, severity, scrubbed.RedactionsApplied, StrictlyCanned: true);
    }

    public static bool ContainsSensitiveLeak(
        string candidate,
        IReadOnlyCollection<string>? forbiddenTerms = null,
        IReadOnlyCollection<Guid>? forbiddenIds = null) =>
        ContainsSensitiveLeak(
            candidate,
            PrepareForbiddenTerms(forbiddenTerms),
            PrepareForbiddenIds(forbiddenIds));

    private static bool ContainsSensitiveLeak(
        string candidate,
        List<string> normalizedTerms,
        List<string> normalizedIds)
    {
        var normalized = StripDiacritics(StripFormatAndNormalize(candidate));
        if (GuidPattern.IsMatch(normalized) ||
            EmailPattern.IsMatch(normalized) ||
            UrlPattern.IsMatch(normalized) ||
            Ipv4Pattern.IsMatch(normalized) ||
            SsnPattern.IsMatch(normalized) ||
            AddressPattern.IsMatch(normalized) ||
            ZipPattern.IsMatch(normalized) ||
            PhonePattern.IsMatch(normalized) ||
            DatePattern.IsMatch(normalized) ||
            HandlePattern.IsMatch(normalized) ||
            FamilyPhrasePattern.IsMatch(normalized))
            return true;

        var collapsedCandidate = CollapseAlphanumerics(normalized);
        foreach (var id in normalizedIds)
        {
            if (normalized.Contains(id, StringComparison.OrdinalIgnoreCase))
                return true;
            if (id.Length == 32 && collapsedCandidate.Contains(id, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        foreach (var term in normalizedTerms)
        {
            if (normalized.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
            var collapsedTerm = CollapseAlphanumerics(term);
            if (collapsedTerm.Length >= 3 &&
                collapsedCandidate.Contains(collapsedTerm, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static List<string> PrepareForbiddenTerms(IReadOnlyCollection<string>? terms)
    {
        if (terms is null) return [];
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in terms.Where(static t => !string.IsNullOrWhiteSpace(t)))
        {
            var normalized = StripDiacritics(StripFormatAndNormalize(raw)).Trim();
            if (normalized.Length >= 2 && normalized.Any(char.IsLetterOrDigit))
                set.Add(normalized);
            foreach (var part in normalized
                .Split([' ', '-', '_', '.', ','], StringSplitOptions.RemoveEmptyEntries)
                .Where(static p => p.Length >= 3 && p.Any(char.IsLetterOrDigit)))
            {
                set.Add(part);
            }
        }

        return [.. set.OrderByDescending(static s => s.Length)];
    }

    private static List<string> PrepareForbiddenIds(IReadOnlyCollection<Guid>? ids)
    {
        if (ids is null) return [];
        var list = new List<string>();
        foreach (var id in ids.Where(static g => g != Guid.Empty))
        {
            list.Add(id.ToString("B"));
            list.Add(id.ToString("P"));
            list.Add(id.ToString("D"));
            list.Add(id.ToString("N"));
        }

        return list;
    }

    private static string ReplaceLiteral(string input, string token, string replacement, ref int count)
    {
        var index = input.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return input;
        var sb = new StringBuilder(input.Length);
        var pos = 0;
        while (index >= 0)
        {
            sb.Append(input, pos, index - pos);
            sb.Append(replacement);
            count++;
            pos = index + token.Length;
            index = input.IndexOf(token, pos, StringComparison.OrdinalIgnoreCase);
        }

        sb.Append(input, pos, input.Length - pos);
        return sb.ToString();
    }

    private static string ReplacePattern(string input, Regex regex, string replacement, ref int count)
    {
        var localCount = 0;
        var result = regex.Replace(input, _ =>
        {
            localCount++;
            return replacement;
        });
        count += localCount;
        return result;
    }

    private static string ReplaceTermFlexible(string input, string normalizedTerm, ref int count)
    {
        var stripped = StripDiacritics(input);
        var tokens = normalizedTerm
            .Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Regex.Escape);
        var pattern = string.Join(@"[\s\-_.]*", tokens);
        var regex = new Regex(pattern, RegexOptions.IgnoreCase, RegexTimeout);
        return ReplacePattern(stripped, regex, RedactedTerm, ref count);
    }

    private static string StripFormatAndNormalize(string input)
    {
        var nfkc = input.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(nfkc.Length);
        foreach (var ch in nfkc.Where(static c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format))
            sb.Append(ch);

        return sb.ToString();
    }

    private static string StripDiacritics(string input)
    {
        var decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed.Where(static c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark))
            sb.Append(ch);

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private static string CollapseAlphanumerics(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Where(char.IsLetterOrDigit))
            sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }
}

/// <summary>
/// Non-sensitive intake receipt. It never includes private prose, contacts, or member identifiers.
/// </summary>
public sealed record FeedbackReceipt(
    Guid ReceiptId,
    FeedbackTopic Topic,
    FeedbackSeverity Severity,
    FeedbackWorkflowStatus Status);

/// <summary>
/// Full in-app feedback entry supporting categorization, severity, lifecycle
/// moderation, rate-limited intake, and PII-stripped public escalation drafts.
/// </summary>
public sealed class CollaborationFeedbackEntry
{
    private readonly string _privateDetails;

    public Guid Id { get; }
    public Guid FamilyId { get; }
    public Guid BranchId { get; }
    public Guid SubmitterPrincipalId { get; }
    public FeedbackTopic Topic { get; }
    public FeedbackSeverity Severity { get; }
    public FeedbackWorkflowStatus Status { get; }
    public Guid? ModeratorPrincipalId { get; }
    public DateTimeOffset CreatedUtc { get; }
    public DateTimeOffset UpdatedUtc { get; }

    private CollaborationFeedbackEntry(
        Guid id,
        Guid familyId,
        Guid branchId,
        Guid submitterPrincipalId,
        FeedbackTopic topic,
        FeedbackSeverity severity,
        FeedbackWorkflowStatus status,
        Guid? moderatorPrincipalId,
        DateTimeOffset createdUtc,
        DateTimeOffset updatedUtc,
        string privateDetails)
    {
        Id = id;
        FamilyId = familyId;
        BranchId = branchId;
        SubmitterPrincipalId = submitterPrincipalId;
        Topic = topic;
        Severity = severity;
        Status = status;
        ModeratorPrincipalId = moderatorPrincipalId;
        CreatedUtc = createdUtc;
        UpdatedUtc = updatedUtc;
        _privateDetails = privateDetails;
    }

    public static CollaborationFeedbackEntry Submit(
        Guid familyId,
        Guid branchId,
        Guid submitterPrincipalId,
        FeedbackTopic topic,
        FeedbackSeverity severity,
        string? privateDetails,
        DateTimeOffset createdUtc,
        FeedbackRateLimiter? rateLimiter = null)
    {
        ValidateCoreFields(familyId, branchId, submitterPrincipalId, topic, severity, privateDetails);
        var trimmed = privateDetails!.Trim();
        rateLimiter?.CheckAndRecord(
            familyId, submitterPrincipalId, FeedbackPiiSanitizer.ComputeContentHash(trimmed), createdUtc);

        return new CollaborationFeedbackEntry(
            Guid.NewGuid(), familyId, branchId, submitterPrincipalId,
            topic, severity, FeedbackWorkflowStatus.Submitted,
            null, createdUtc, createdUtc, trimmed);
    }

    public static CollaborationFeedbackEntry Rehydrate(
        Guid id,
        Guid familyId,
        Guid branchId,
        Guid submitterPrincipalId,
        FeedbackTopic topic,
        FeedbackSeverity severity,
        FeedbackWorkflowStatus status,
        Guid? moderatorPrincipalId,
        DateTimeOffset createdUtc,
        DateTimeOffset updatedUtc,
        string privateDetails)
    {
        if (id == Guid.Empty || !Enum.IsDefined(status))
            throw new InvalidDataException("Persisted feedback metadata is invalid.");
        if (moderatorPrincipalId == Guid.Empty || moderatorPrincipalId == submitterPrincipalId)
            throw new InvalidDataException("Persisted feedback moderator is invalid.");
        if (status != FeedbackWorkflowStatus.Submitted && moderatorPrincipalId is null)
            throw new InvalidDataException("Persisted feedback moderation state is incomplete.");
        try
        {
            ValidateCoreFields(familyId, branchId, submitterPrincipalId, topic, severity, privateDetails);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Persisted feedback payload is invalid.", ex);
        }

        return new CollaborationFeedbackEntry(
            id, familyId, branchId, submitterPrincipalId, topic, severity, status,
            moderatorPrincipalId, createdUtc, updatedUtc, privateDetails.Trim());
    }

    public CollaborationFeedbackEntry Triage(
        Guid moderatorId,
        Guid moderatorFamilyId,
        Guid moderatorBranchId,
        bool canModerate,
        FeedbackWorkflowStatus nextStatus,
        DateTimeOffset triagedUtc,
        FeedbackRateLimiter? abuseGuard = null)
    {
        if (moderatorId == Guid.Empty ||
            moderatorId == SubmitterPrincipalId ||
            moderatorFamilyId != FamilyId ||
            moderatorBranchId != BranchId ||
            !canModerate)
            throw new UnauthorizedAccessException("Feedback moderation denied.");

        var validTransition = (Status, nextStatus) switch
        {
            (FeedbackWorkflowStatus.Submitted, FeedbackWorkflowStatus.Triaged) => true,
            (FeedbackWorkflowStatus.Submitted, FeedbackWorkflowStatus.Closed) => true,
            (FeedbackWorkflowStatus.Submitted, FeedbackWorkflowStatus.RejectedAsAbuse) => true,
            (FeedbackWorkflowStatus.Triaged, FeedbackWorkflowStatus.Closed) => true,
            (FeedbackWorkflowStatus.Triaged, FeedbackWorkflowStatus.RejectedAsAbuse) => true,
            (FeedbackWorkflowStatus.Escalated, FeedbackWorkflowStatus.Closed) => true,
            _ => false
        };
        if (!validTransition)
            throw new InvalidOperationException("Feedback lifecycle transition denied.");

        if (nextStatus == FeedbackWorkflowStatus.RejectedAsAbuse)
            abuseGuard?.RecordAbuseRejection(FamilyId, SubmitterPrincipalId, triagedUtc);

        return new CollaborationFeedbackEntry(
            Id, FamilyId, BranchId, SubmitterPrincipalId, Topic, Severity,
            nextStatus, moderatorId, CreatedUtc, triagedUtc, _privateDetails);
    }

    public (CollaborationFeedbackEntry Updated, PublicFeedbackEscalationPayload Payload) PreparePublicEscalation(
        Guid moderatorId,
        Guid moderatorFamilyId,
        Guid moderatorBranchId,
        bool canModerate,
        bool submitterConsented,
        string? internalSummaryNote,
        IReadOnlyCollection<string>? forbiddenTerms,
        DateTimeOffset escalatedUtc)
    {
        if (moderatorId == Guid.Empty ||
            moderatorId == SubmitterPrincipalId ||
            moderatorFamilyId != FamilyId ||
            moderatorBranchId != BranchId ||
            !canModerate ||
            !submitterConsented ||
            Status != FeedbackWorkflowStatus.Triaged)
            throw new UnauthorizedAccessException("Public feedback escalation denied.");

        var allForbiddenIds = new[] { Id, FamilyId, BranchId, SubmitterPrincipalId, moderatorId };
        var payload = FeedbackPiiSanitizer.BuildPublicEscalationPayload(
            Topic, Severity, internalSummaryNote, forbiddenTerms, allForbiddenIds);

        var updated = new CollaborationFeedbackEntry(
            Id, FamilyId, BranchId, SubmitterPrincipalId, Topic, Severity,
            FeedbackWorkflowStatus.Escalated, moderatorId, CreatedUtc, escalatedUtc, _privateDetails);
        return (updated, payload);
    }

    public FeedbackReceipt CreateReceipt() => new(Id, Topic, Severity, Status);

    public string RevealToTrustedSubmitter(Guid verifiedPrincipal, Guid viewerFamilyId, Guid viewerBranchId) =>
        verifiedPrincipal == SubmitterPrincipalId && viewerFamilyId == FamilyId && viewerBranchId == BranchId
            ? _privateDetails
            : throw new UnauthorizedAccessException("Feedback details denied.");

    public string RevealForModeration(
        Guid moderatorId,
        Guid moderatorFamilyId,
        Guid moderatorBranchId,
        bool canModerate) =>
        moderatorId != Guid.Empty &&
        moderatorId != SubmitterPrincipalId &&
        moderatorFamilyId == FamilyId &&
        moderatorBranchId == BranchId &&
        canModerate
            ? _privateDetails
            : throw new UnauthorizedAccessException("Feedback moderation read denied.");

    private static void ValidateCoreFields(
        Guid familyId,
        Guid branchId,
        Guid submitterPrincipalId,
        FeedbackTopic topic,
        FeedbackSeverity severity,
        string? privateDetails)
    {
        if (familyId == Guid.Empty || branchId == Guid.Empty ||
            submitterPrincipalId == Guid.Empty ||
            !Enum.IsDefined(topic) || !Enum.IsDefined(severity) ||
            string.IsNullOrWhiteSpace(privateDetails) || privateDetails.Length > 1000 ||
            CollaborationTextGuard.HasForbiddenControlCharacters(privateDetails))
            throw new ArgumentException("Feedback entry is incomplete or invalid.");
    }
}

internal static class CollaborationTextGuard
{
    internal static bool HasForbiddenControlCharacters(string value)
    {
        foreach (var ch in value)
            if (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t'))
                return true;
        return false;
    }
}
