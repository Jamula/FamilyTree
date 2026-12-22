namespace FamilyTree.Domain;

/// <summary>
/// All boolean permissions must come from a trusted server authorization
/// service, not client-submitted flags. This is a pure policy primitive.
/// </summary>
public static class GratitudePrivacyGate
{
    public static bool CanRead(Gratitude gratitude, bool senderClaimVerified,
        bool recipientClaimVerified, bool administratorAuthorized,
        bool branchMemberAuthorized, bool senderConsent, bool recipientConsent,
        bool moderated, bool revoked)
    {
        ArgumentNullException.ThrowIfNull(gratitude);
        return gratitude.Visibility switch
        {
            Visibility.AdministratorsOnly => administratorAuthorized,
            Visibility.PersonAndRecipient => senderClaimVerified || recipientClaimVerified,
            Visibility.BranchMembers => (senderClaimVerified || recipientClaimVerified) ||
                CanDisplayGratitudeBroadly(senderConsent, recipientConsent, moderated,
                    branchMemberAuthorized, revoked),
            _ => false
        };
    }

    /// <summary>Never publish media without separate consent and moderation.</summary>
    public static bool CanPublishMedia(bool subjectConsentVerified,
        bool mediaOwnerConsentVerified, bool moderatorApproved,
        bool viewerHasFieldPermission, bool subjectIsMinor,
        bool guardianConsentVerified, bool mediaScanClean) =>
        subjectConsentVerified && mediaOwnerConsentVerified && moderatorApproved &&
        viewerHasFieldPermission && mediaScanClean &&
        (!subjectIsMinor || guardianConsentVerified);

    /// <summary>Never publish a non-media story or life event without subject consent, moderation, and minor protection.</summary>
    public static bool CanPublishContribution(bool subjectConsentVerified,
        bool moderatorApproved, bool viewerHasFieldPermission,
        bool subjectIsMinor, bool guardianConsentVerified) =>
        subjectConsentVerified && moderatorApproved && viewerHasFieldPermission &&
        (!subjectIsMinor || guardianConsentVerified);

    /// <summary>Broader gratitude display requires explicit recipient and sender consent, independent moderation, and no revocation.</summary>
    public static bool CanDisplayGratitudeBroadly(bool senderConsentVerified,
        bool recipientConsentVerified, bool independentModeratorApproved,
        bool viewerBranchAuthorized, bool revoked) =>
        !revoked && senderConsentVerified && recipientConsentVerified &&
        independentModeratorApproved && viewerBranchAuthorized;
}