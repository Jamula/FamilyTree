using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using Microsoft.Data.Sqlite;

internal static class CollaborationWorkflowAssertions
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string SampleSha256 = new('a', 64);

    [ModuleInitializer]
    internal static void Run()
    {
        VerifyCorePolicyEnhancements();
        VerifySourcedContributionWorkflow();
        VerifyGratitudeWorkflow();
        VerifyFeedbackRateLimitingAndSanitization();
        VerifySqliteCollaborationPersistence();
        Console.WriteLine("PASS M03 collaboration workflows, encrypted SQLite persistence, privacy gates, and PII-stripped escalation");
    }

    private static void VerifyCorePolicyEnhancements()
    {
        var family = Guid.NewGuid();
        var contributor = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var moderator = Guid.NewGuid();

        var lifeEvent = MemberContribution.Submit(family, contributor, subject,
            MemberContributionKind.LifeEvent, "Fictional graduation milestone");
        Check(!lifeEvent.CanPublishStoryOrEvent(true, true, false, false),
            "pending life event cannot publish");
        var approvedEvent = lifeEvent.Review(moderator, family, true, true);
        Check(approvedEvent.CanPublishStoryOrEvent(true, true, false, false),
            "approved adult life event with consent publishes");
        Check(!approvedEvent.CanPublishStoryOrEvent(false, true, false, false),
            "life event fails closed without subject consent");
        Check(!approvedEvent.CanPublishStoryOrEvent(true, false, false, false),
            "life event requires viewer field permission");
        Check(!approvedEvent.CanPublishStoryOrEvent(true, true, true, false),
            "minor life event requires guardian consent");
        Check(approvedEvent.CanPublishStoryOrEvent(true, true, true, true),
            "minor life event with guardian consent publishes");

        var photo = MemberContribution.Submit(family, contributor, subject,
            MemberContributionKind.Photo, null, Guid.NewGuid())
            .Review(moderator, family, true, true);
        Check(!photo.CanPublishStoryOrEvent(true, true, false, false),
            "photo cannot bypass media consent via story gate");

        Check(GratitudePrivacyGate.CanDisplayGratitudeBroadly(true, true, true, true, false),
            "broad gratitude requires all gates");
        Check(!GratitudePrivacyGate.CanDisplayGratitudeBroadly(false, true, true, true, false),
            "broad gratitude requires sender consent");
        Check(!GratitudePrivacyGate.CanDisplayGratitudeBroadly(true, false, true, true, false),
            "broad gratitude requires recipient consent");
        Check(!GratitudePrivacyGate.CanDisplayGratitudeBroadly(true, true, false, true, false),
            "broad gratitude requires moderation");
        Check(!GratitudePrivacyGate.CanDisplayGratitudeBroadly(true, true, true, false, false),
            "broad gratitude requires viewer branch authorization");
        Check(!GratitudePrivacyGate.CanDisplayGratitudeBroadly(true, true, true, true, true),
            "revoked gratitude cannot display broadly");
        Expect<ArgumentNullException>(() => GratitudePrivacyGate.CanRead(null!, false, false, false, false, false, false, false, revoked: false),
            "null gratitude rejected");
        var adminGratitude = new Gratitude(Guid.NewGuid(), contributor, subject, "admin note", Visibility.AdministratorsOnly);
        Check(GratitudePrivacyGate.CanRead(adminGratitude, false, false, true, false, false, false, false, revoked: false) &&
            !GratitudePrivacyGate.CanRead(adminGratitude, false, false, false, true, true, true, true, revoked: false),
            "admin-only gratitude requires admin authorization");
        var unknownVis = adminGratitude with { Visibility = (Visibility)99 };
        Check(!GratitudePrivacyGate.CanRead(unknownVis, true, true, true, true, true, true, true, revoked: false),
            "unknown visibility fails closed");

        var draft = PrivateFeedback.CreateCannedDraft(FeedbackTopic.Accessibility);
        Check(draft.Title.Contains("Accessibility", StringComparison.Ordinal) && draft.Label == "feedback",
            "canned draft uses topic");
        Expect<ArgumentException>(() => PrivateFeedback.CreateCannedDraft((FeedbackTopic)777),
            "invalid topic rejected");
    }

    private static void VerifySourcedContributionWorkflow()
    {
        var family = Guid.NewGuid();
        var otherFamily = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var otherBranch = Guid.NewGuid();
        var contributor = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var moderator = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var media = SourcedMediaDescriptor.Create(
            Guid.NewGuid(), " IMAGE/PNG ", SampleSha256.ToUpperInvariant(), 4096, "Synthetic family album box 3");

        Check(media.ContentType == "image/png" && media.Sha256Hex == SampleSha256,
            "media descriptor normalizes fields");

        // Descriptor validation edge cases
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.Empty, "image/png", SampleSha256, 10, "src"), "empty asset");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/svg+xml", SampleSha256, 10, "src"), "disallowed mime");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), null, SampleSha256, 10, "src"), "null mime");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", "short", 10, "src"), "short sha");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", new string('z', 64), 10, "src"), "non-hex sha > f");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", new string('/', 64), 10, "src"), "non-hex sha < 0");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", new string(':', 64), 10, "src"), "non-hex sha between 9 and a");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", null, 10, "src"), "null sha");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", SampleSha256, 0, "src"), "zero bytes");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", SampleSha256, SourcedMediaDescriptor.MaxByteLength + 1, "src"), "oversized bytes");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", SampleSha256, 10, "  "), "blank source");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", SampleSha256, 10, null), "null source");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", SampleSha256, 10, new string('s', 301)), "long source");
        Expect<ArgumentException>(() => SourcedMediaDescriptor.Create(Guid.NewGuid(), "image/png", SampleSha256, 10, "bad\0src"), "control char source");

        // Story / LifeEvent submission & serialization privacy
        const string secretStory = "Fictional Pinehollow harvest memory with tabs\tand\nnewlines.";
        const string secretCitation = "Oral history notebook #12";
        var story = SourcedContribution.Submit(
            family, branch, contributor, subject, MemberContributionKind.LifeEvent,
            secretStory, secretCitation, null, subjectIsMinor: true,
            new DateOnly(1998, 9, 14), BaseTime);

        Check(story.Status == CollaborationContributionStatus.PendingReview &&
            story.Visibility == Visibility.PersonAndRecipient &&
            !story.HasMedia &&
            story.CreatedUtc == BaseTime && story.ReviewedUtc is null &&
            story.ModeratorPrincipalId is null,
            "contribution starts private, pending, without consent");

        var json = JsonSerializer.Serialize(story);
        var encodedSecretStory = JsonSerializer.Serialize(secretStory);
        Check(!json.Contains("Pinehollow harvest", StringComparison.Ordinal) &&
            !json.Contains(encodedSecretStory, StringComparison.Ordinal) &&
            !json.Contains(secretCitation, StringComparison.Ordinal) &&
            !json.Contains("1998-09-14", StringComparison.Ordinal) &&
            typeof(SourcedContribution).GetProperty("OccurredOn") is null &&
            typeof(SourcedContribution).GetConstructors().Length == 0,
            "private contribution narrative, citation, and event date are never serialized");

        // Submission validation errors
        Expect<ArgumentException>(() => SourcedContribution.Submit(Guid.Empty, branch, contributor, subject, MemberContributionKind.Story, "a", "b", null, false, null, BaseTime), "empty family");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, Guid.Empty, contributor, subject, MemberContributionKind.Story, "a", "b", null, false, null, BaseTime), "empty branch");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, Guid.Empty, subject, MemberContributionKind.Story, "a", "b", null, false, null, BaseTime), "empty contributor");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, Guid.Empty, MemberContributionKind.Story, "a", "b", null, false, null, BaseTime), "empty subject");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, (MemberContributionKind)99, "a", "b", null, false, null, BaseTime), "bad kind");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.Photo, null, "b", null, false, null, BaseTime), "photo missing media");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.Story, "a", "b", media, false, null, BaseTime), "story with media");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.Story, "  ", "b", null, false, null, BaseTime), "blank story");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.Story, new string('x', 4001), "b", null, false, null, BaseTime), "oversized story");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.Story, "bad\u0007text", "b", null, false, null, BaseTime), "control char story");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.Story, "ok", " ", null, false, null, BaseTime), "blank citation");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.Story, "ok", new string('c', 501), null, false, null, BaseTime), "long citation");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.Story, "ok", "bad\u0001cite", null, false, null, BaseTime), "control char citation");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.LifeEvent, "ok", "cite", null, false, new DateOnly(999, 1, 1), BaseTime), "year too early");
        Expect<ArgumentException>(() => SourcedContribution.Submit(family, branch, contributor, subject, MemberContributionKind.LifeEvent, "ok", "cite", null, false, new DateOnly(2101, 1, 1), BaseTime), "year too late");

        // Access checks while pending
        var ownerPayload = story.RevealPayload(contributor, family, branch, false, false, false);
        Check(ownerPayload.PrivateDetails == secretStory &&
            ownerPayload.OccurredOn == new DateOnly(1998, 9, 14),
            "contributor can view own pending contribution and event date");
        Check(story.CanView(moderator, family, branch, true, false, false),
            "moderator can inspect pending contribution");
        Check(!story.CanView(Guid.Empty, family, branch, true, true, true), "empty viewer denied");
        Check(!story.CanView(viewer, otherFamily, branch, false, true, true), "cross-family denied");
        Check(!story.CanView(viewer, family, otherBranch, false, true, true), "cross-branch denied");
        Expect<UnauthorizedAccessException>(() => story.RevealPayload(viewer, family, branch, false, true, true),
            "branch viewer cannot view pending contribution");

        // Review guards
        Expect<UnauthorizedAccessException>(() => story.Review(Guid.Empty, family, branch, true, true, BaseTime), "empty mod");
        Expect<UnauthorizedAccessException>(() => story.Review(contributor, family, branch, true, true, BaseTime), "no self-approval");
        Expect<UnauthorizedAccessException>(() => story.Review(moderator, otherFamily, branch, true, true, BaseTime), "cross-family mod");
        Expect<UnauthorizedAccessException>(() => story.Review(moderator, family, otherBranch, true, true, BaseTime), "cross-branch mod");
        Expect<UnauthorizedAccessException>(() => story.Review(moderator, family, branch, false, true, BaseTime), "unprivileged mod");

        var approvedStory = story.Review(moderator, family, branch, true, true, BaseTime.AddMinutes(5));
        Check(approvedStory.Status == CollaborationContributionStatus.Approved &&
            approvedStory.ModeratorPrincipalId == moderator &&
            approvedStory.ReviewedUtc == BaseTime.AddMinutes(5),
            "independent moderator approved contribution");
        Check(!approvedStory.CanView(moderator, family, branch, true, true, true),
            "moderator preview ends once the contribution is decided");
        Expect<UnauthorizedAccessException>(() => approvedStory.Review(moderator, family, branch, true, false, BaseTime.AddMinutes(6)),
            "cannot re-review approved contribution");

        // Fail-closed without subject + guardian consent for minor
        Check(!approvedStory.CanView(viewer, family, branch, false, true, true),
            "approved story fails closed without subject consent");
        var subjectOnly = approvedStory.UpdateConsent(moderator, family, branch, true, true, false, false);
        Check(!subjectOnly.CanView(viewer, family, branch, false, true, true),
            "minor story fails closed without guardian consent");
        var consentedStory = subjectOnly.UpdateConsent(moderator, family, branch, true, true, false, true);
        Check(!consentedStory.CanView(viewer, family, branch, false, false, true), "needs branch permission");
        Check(!consentedStory.CanView(viewer, family, branch, false, true, false), "needs field permission");
        Check(consentedStory.RevealPayload(viewer, family, branch, false, true, true).SourceCitation == secretCitation,
            "authorized viewer sees approved consented story");

        // Consent update guards
        Expect<UnauthorizedAccessException>(() => approvedStory.UpdateConsent(Guid.Empty, family, branch, true, true, false, true), "empty actor");
        Expect<UnauthorizedAccessException>(() => approvedStory.UpdateConsent(moderator, otherFamily, branch, true, true, false, true), "cross-family consent");
        Expect<UnauthorizedAccessException>(() => approvedStory.UpdateConsent(moderator, family, otherBranch, true, true, false, true), "cross-branch consent");
        Expect<UnauthorizedAccessException>(() => approvedStory.UpdateConsent(moderator, family, branch, false, true, false, true), "unauthorized consent actor");

        // Rejection path
        var rejected = story.Review(moderator, family, branch, true, false, BaseTime.AddMinutes(1));
        Check(rejected.Status == CollaborationContributionStatus.Rejected, "rejection recorded");
        Expect<UnauthorizedAccessException>(() => rejected.UpdateConsent(moderator, family, branch, true, true, false, true),
            "cannot update consent on rejected contribution");

        // Photo media consent & revocation
        var photo = SourcedContribution.Submit(
            family, branch, contributor, subject, MemberContributionKind.Photo,
            null, "Synthetic porch portrait 1995", media, subjectIsMinor: false, null, BaseTime);
        Check(photo.HasMedia, "photo has media descriptor");
        var approvedPhoto = photo.Review(moderator, family, branch, true, true, BaseTime.AddMinutes(2));
        var partialConsent = approvedPhoto.UpdateConsent(moderator, family, branch, true, true, false, false);
        Check(!partialConsent.CanView(viewer, family, branch, false, true, true),
            "photo fails closed without media-owner consent");
        var fullPhotoConsent = partialConsent.UpdateConsent(moderator, family, branch, true, true, true, false);
        Expect<UnauthorizedAccessException>(() => fullPhotoConsent.RevealPayload(viewer, family, branch, false, true, true),
            "approved consented photo stays hidden until a trusted scan is clean");
        var scanner = Guid.NewGuid();
        Expect<UnauthorizedAccessException>(() => fullPhotoConsent.RecordMediaScan(contributor, family, branch, true, MediaScanVerdict.Clean),
            "contributor cannot self-attest a media scan");
        Expect<UnauthorizedAccessException>(() => fullPhotoConsent.RecordMediaScan(scanner, otherFamily, branch, true, MediaScanVerdict.Clean),
            "cross-family scanner cannot record a media scan");
        Expect<UnauthorizedAccessException>(() => fullPhotoConsent.RecordMediaScan(scanner, family, branch, false, MediaScanVerdict.Clean),
            "untrusted scanner cannot record a media scan");
        Expect<ArgumentException>(() => fullPhotoConsent.RecordMediaScan(scanner, family, branch, true, MediaScanVerdict.Unscanned),
            "scan update requires a clean or rejected verdict");
        var rejectedScan = fullPhotoConsent.RecordMediaScan(scanner, family, branch, true, MediaScanVerdict.Rejected);
        Expect<UnauthorizedAccessException>(() => rejectedScan.RevealPayload(viewer, family, branch, false, true, true),
            "rejected media scan blocks an otherwise authorized branch viewer");
        Check(rejectedScan.RevealPayload(contributor, family, branch, false, false, false).Media == media,
            "rejected scan preserves contributor access to the descriptor");
        var scannedPhoto = fullPhotoConsent.RecordMediaScan(scanner, family, branch, true, MediaScanVerdict.Clean);
        Check(scannedPhoto.Consent.MediaScan == MediaScanVerdict.Clean &&
            scannedPhoto.RevealPayload(viewer, family, branch, false, true, true).Media == media,
            "clean trusted scan permits protected photo access");
        var subjectWithdrawn = scannedPhoto.UpdateConsent(moderator, family, branch, true, false, true, false);
        Expect<UnauthorizedAccessException>(() => subjectWithdrawn.RevealPayload(viewer, family, branch, false, true, true),
            "withdrawing subject consent blocks a scanned photo");
        VerifyPhotoMediaConsentWithdrawal(scannedPhoto, media, family, branch, moderator, contributor, viewer);

        var adultStory = SourcedContribution.Submit(
            family, branch, contributor, subject, MemberContributionKind.Story,
            "Fictional creek story", "Fictional notebook", null, subjectIsMinor: false, null, BaseTime)
            .Review(moderator, family, branch, true, true, BaseTime.AddMinutes(1));
        Check(!adultStory.CanView(viewer, family, branch, false, true, true),
            "approved story stays hidden without subject consent");
        var visibleStory = adultStory.UpdateConsent(moderator, family, branch, true, true, false, false);
        Check(visibleStory.RevealPayload(viewer, family, branch, false, true, true).PrivateDetails == "Fictional creek story" &&
            visibleStory.Consent.MediaScan == MediaScanVerdict.Unscanned,
            "approved adult story is readable without a media scan");
        Expect<UnauthorizedAccessException>(() => visibleStory.RecordMediaScan(scanner, family, branch, true, MediaScanVerdict.Clean),
            "stories do not accept media scan verdicts");
        var rejectedPhoto = photo.Review(moderator, family, branch, true, false, BaseTime.AddMinutes(2));
        Expect<UnauthorizedAccessException>(() => rejectedPhoto.RecordMediaScan(scanner, family, branch, true, MediaScanVerdict.Clean),
            "rejected photo cannot receive a media scan");

        // Revocation by contributor and by moderator
        Expect<UnauthorizedAccessException>(() => fullPhotoConsent.Revoke(Guid.Empty, family, branch, true, BaseTime), "empty revoker");
        Expect<UnauthorizedAccessException>(() => fullPhotoConsent.Revoke(viewer, family, branch, false, BaseTime), "unrelated revoker");
        Expect<UnauthorizedAccessException>(() => fullPhotoConsent.Revoke(moderator, otherFamily, branch, true, BaseTime), "cross-family revoker");
        Expect<UnauthorizedAccessException>(() => fullPhotoConsent.Revoke(moderator, family, otherBranch, true, BaseTime), "cross-branch revoker");
        var revokedByContributor = fullPhotoConsent.Revoke(contributor, family, branch, false, BaseTime.AddMinutes(9));
        Check(revokedByContributor.Status == CollaborationContributionStatus.Revoked &&
            !revokedByContributor.CanView(viewer, family, branch, false, true, true) &&
            !revokedByContributor.CanView(moderator, family, branch, true, true, true),
            "revoked contribution blocks viewers and moderators");
        Expect<UnauthorizedAccessException>(() => revokedByContributor.Revoke(moderator, family, branch, true, BaseTime.AddMinutes(10)),
            "double revoke denied");
        var revokedByModerator = approvedStory.Revoke(moderator, family, branch, true, BaseTime.AddMinutes(11));
        Check(revokedByModerator.ModeratorPrincipalId == moderator, "moderator revoke records actor");

        // Rehydrate corruption checks
        Expect<ArgumentNullException>(() => SourcedContribution.Rehydrate(
            Guid.NewGuid(), family, branch, contributor, subject, MemberContributionKind.Story,
            Visibility.PersonAndRecipient, CollaborationContributionStatus.PendingReview, null,
            null!, null, BaseTime, null, "ok", "src", null), "null consent");
        Expect<InvalidDataException>(() => SourcedContribution.Rehydrate(
            Guid.Empty, family, branch, contributor, subject, MemberContributionKind.Story,
            Visibility.PersonAndRecipient, CollaborationContributionStatus.PendingReview, null,
            new ContributionConsentState(false, false, false, false), null, BaseTime, null, "ok", "src", null), "empty id");
        Expect<InvalidDataException>(() => SourcedContribution.Rehydrate(
            Guid.NewGuid(), family, branch, contributor, subject, MemberContributionKind.Story,
            (Visibility)99, CollaborationContributionStatus.PendingReview, null,
            new ContributionConsentState(false, false, false, false), null, BaseTime, null, "ok", "src", null), "bad visibility");
        Expect<InvalidDataException>(() => SourcedContribution.Rehydrate(
            Guid.NewGuid(), family, branch, contributor, subject, MemberContributionKind.Story,
            Visibility.PersonAndRecipient, (CollaborationContributionStatus)99, null,
            new ContributionConsentState(false, false, false, false), null, BaseTime, null, "ok", "src", null), "bad status");
        Expect<InvalidDataException>(() => SourcedContribution.Rehydrate(
            Guid.NewGuid(), family, branch, contributor, subject, MemberContributionKind.Story,
            Visibility.PersonAndRecipient, CollaborationContributionStatus.PendingReview, null,
            new ContributionConsentState(false, false, false, false), Guid.Empty, BaseTime, null, "ok", "src", null), "empty mod");
        Expect<InvalidDataException>(() => SourcedContribution.Rehydrate(
            Guid.NewGuid(), family, branch, contributor, subject, MemberContributionKind.Story,
            Visibility.PersonAndRecipient, CollaborationContributionStatus.Approved, null,
            new ContributionConsentState(false, false, false, false), contributor, BaseTime, BaseTime, "ok", "src", null), "self mod");
        Expect<InvalidDataException>(() => SourcedContribution.Rehydrate(
            Guid.NewGuid(), family, branch, contributor, subject, MemberContributionKind.Story,
            Visibility.PersonAndRecipient, CollaborationContributionStatus.Approved, null,
            new ContributionConsentState(false, false, false, false), null, BaseTime, BaseTime, "ok", "src", null), "approved missing mod");
        Expect<InvalidDataException>(() => SourcedContribution.Rehydrate(
            Guid.NewGuid(), family, branch, contributor, subject, MemberContributionKind.Story,
            Visibility.PersonAndRecipient, CollaborationContributionStatus.Rejected, null,
            new ContributionConsentState(false, false, false, false), moderator, BaseTime, null, "ok", "src", null), "rejected missing timestamp");
        Expect<InvalidDataException>(() => SourcedContribution.Rehydrate(
            Guid.NewGuid(), family, branch, contributor, subject, MemberContributionKind.Photo,
            Visibility.PersonAndRecipient, CollaborationContributionStatus.PendingReview, null,
            new ContributionConsentState(false, false, false, false), null, BaseTime, null, "ok", "src", null), "photo missing media rehydrate");
    }

    private static void VerifyPhotoMediaConsentWithdrawal(
        SourcedContribution approvedPhoto, SourcedMediaDescriptor media,
        Guid family, Guid branch, Guid moderator, Guid contributor, Guid viewer)
    {
        var withdrawn = approvedPhoto.UpdateConsent(moderator, family, branch, isAuthorizedConsentAuthority: true,
            subjectConsentVerified: true, mediaOwnerConsentVerified: false, guardianConsentVerified: false);

        Expect<UnauthorizedAccessException>(() => withdrawn.RevealPayload(viewer, family, branch, false, true, true),
            "withdrawing media-owner consent blocks an otherwise authorized branch viewer");
        Check(withdrawn.RevealPayload(contributor, family, branch, false, false, false).Media == media,
            "withdrawing media-owner consent preserves contributor access");
    }

    private static void VerifyGratitudeWorkflow()
    {
        var family = Guid.NewGuid();
        var otherFamily = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var otherBranch = Guid.NewGuid();
        var sender = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        var moderator = Guid.NewGuid();
        var member = Guid.NewGuid();
        const string message = "Thank you for mentoring the synthetic youth robotics team.";

        var entry = GratitudeWorkflowEntry.Create(family, branch, sender, recipient, message, BaseTime);
        Check(entry.Visibility == Visibility.PersonAndRecipient &&
            !entry.SenderConsentGranted && !entry.RecipientConsentGranted &&
            entry.ModerationStatus == GratitudeModerationStatus.None &&
            entry.ModeratorPrincipalId is null && entry.CreatedUtc == BaseTime && entry.UpdatedUtc == BaseTime,
            "gratitude defaults strictly to recipient-private");

        var serialized = JsonSerializer.Serialize(entry);
        Check(!serialized.Contains(message, StringComparison.Ordinal) &&
            typeof(GratitudeWorkflowEntry).GetConstructors().Length == 0,
            "gratitude message is never serialized publicly");

        // Validation
        Expect<ArgumentException>(() => GratitudeWorkflowEntry.Create(Guid.Empty, branch, sender, recipient, message, BaseTime), "empty family");
        Expect<ArgumentException>(() => GratitudeWorkflowEntry.Create(family, Guid.Empty, sender, recipient, message, BaseTime), "empty branch");
        Expect<ArgumentException>(() => GratitudeWorkflowEntry.Create(family, branch, Guid.Empty, recipient, message, BaseTime), "empty sender");
        Expect<ArgumentException>(() => GratitudeWorkflowEntry.Create(family, branch, sender, Guid.Empty, message, BaseTime), "empty recipient");
        Expect<ArgumentException>(() => GratitudeWorkflowEntry.Create(family, branch, sender, sender, message, BaseTime), "self gratitude");
        Expect<ArgumentException>(() => GratitudeWorkflowEntry.Create(family, branch, sender, recipient, " ", BaseTime), "blank message");
        Expect<ArgumentException>(() => GratitudeWorkflowEntry.Create(family, branch, sender, recipient, new string('g', 1001), BaseTime), "long message");
        Expect<ArgumentException>(() => GratitudeWorkflowEntry.Create(family, branch, sender, recipient, "bad\u0002msg", BaseTime), "control char message");

        // Private default access
        Check(entry.RevealMessage(sender, family, branch, false) == message, "sender reads own gratitude");
        Check(entry.RevealMessage(recipient, family, branch, false) == message, "recipient reads own gratitude");
        Check(!entry.CanRead(Guid.Empty, family, branch, true), "empty viewer denied");
        Check(!entry.CanRead(member, otherFamily, branch, true), "cross-family denied");
        Check(!entry.CanRead(member, family, otherBranch, true), "cross-branch denied");
        Expect<UnauthorizedAccessException>(() => entry.RevealMessage(member, family, branch, true),
            "branch member cannot read recipient-private gratitude");

        // Consent transitions
        Expect<UnauthorizedAccessException>(() => entry.GrantConsent(Guid.Empty, family, branch, true, BaseTime), "empty actor");
        Expect<UnauthorizedAccessException>(() => entry.GrantConsent(member, family, branch, true, BaseTime), "third-party cannot consent");
        Expect<UnauthorizedAccessException>(() => entry.GrantConsent(sender, otherFamily, branch, true, BaseTime), "cross-family consent");
        Expect<UnauthorizedAccessException>(() => entry.GrantConsent(sender, family, otherBranch, true, BaseTime), "cross-branch consent");

        var senderConsented = entry.GrantConsent(sender, family, branch, requestBroaderDisplay: false, BaseTime.AddMinutes(1));
        Check(senderConsented.SenderConsentGranted && !senderConsented.RecipientConsentGranted &&
            senderConsented.ModerationStatus == GratitudeModerationStatus.None &&
            senderConsented.Visibility == Visibility.PersonAndRecipient,
            "sender consent without display request stays unqueued and private");

        var pendingWithOnlySender = entry.GrantConsent(sender, family, branch, requestBroaderDisplay: true, BaseTime.AddMinutes(2));
        Check(pendingWithOnlySender.ModerationStatus == GratitudeModerationStatus.PendingModeration,
            "display request queues moderation");
        Expect<UnauthorizedAccessException>(() =>
            pendingWithOnlySender.ModerateDisplay(moderator, family, branch, true, true, BaseTime.AddMinutes(3)),
            "moderator cannot approve broader display without explicit recipient consent");

        var pendingWithOnlyRecipient = entry.GrantConsent(recipient, family, branch, requestBroaderDisplay: true, BaseTime.AddMinutes(2));
        Expect<UnauthorizedAccessException>(() =>
            pendingWithOnlyRecipient.ModerateDisplay(moderator, family, branch, true, true, BaseTime.AddMinutes(3)),
            "moderator cannot approve broader display without sender consent");

        var bothConsented = senderConsented.GrantConsent(recipient, family, branch, requestBroaderDisplay: false, BaseTime.AddMinutes(4));
        Check(bothConsented.SenderConsentGranted && bothConsented.RecipientConsentGranted &&
            bothConsented.ModerationStatus == GratitudeModerationStatus.PendingModeration &&
            bothConsented.Visibility == Visibility.PersonAndRecipient &&
            !bothConsented.CanRead(member, family, branch, true),
            "both consents require independent moderation before branch visibility");

        // Moderator inspection allowed ONLY for consented pending broader-display review
        Check(bothConsented.RevealForModeration(moderator, family, branch, true) == message,
            "independent moderator can inspect consented pending gratitude");
        Expect<UnauthorizedAccessException>(() => entry.RevealForModeration(moderator, family, branch, true), "private gratitude not readable by moderator");
        Expect<UnauthorizedAccessException>(() => pendingWithOnlySender.RevealForModeration(moderator, family, branch, true), "single-consent gratitude not readable by moderator");
        Expect<UnauthorizedAccessException>(() => pendingWithOnlyRecipient.RevealForModeration(moderator, family, branch, true), "recipient-only gratitude not readable by moderator");
        Expect<UnauthorizedAccessException>(() => bothConsented.RevealForModeration(Guid.Empty, family, branch, true), "empty mod denied");
        Expect<UnauthorizedAccessException>(() => bothConsented.RevealForModeration(sender, family, branch, true), "sender cannot moderate-read");
        Expect<UnauthorizedAccessException>(() => bothConsented.RevealForModeration(recipient, family, branch, true), "recipient cannot moderate-read");
        Expect<UnauthorizedAccessException>(() => bothConsented.RevealForModeration(moderator, otherFamily, branch, true), "cross-family mod read denied");
        Expect<UnauthorizedAccessException>(() => bothConsented.RevealForModeration(moderator, family, otherBranch, true), "cross-branch mod read denied");
        Expect<UnauthorizedAccessException>(() => bothConsented.RevealForModeration(moderator, family, branch, false), "unprivileged mod read denied");

        // Moderation guards
        Expect<UnauthorizedAccessException>(() => bothConsented.ModerateDisplay(Guid.Empty, family, branch, true, true, BaseTime), "empty mod");
        Expect<UnauthorizedAccessException>(() => bothConsented.ModerateDisplay(sender, family, branch, true, true, BaseTime), "sender cannot moderate");
        Expect<UnauthorizedAccessException>(() => bothConsented.ModerateDisplay(recipient, family, branch, true, true, BaseTime), "recipient cannot moderate");
        Expect<UnauthorizedAccessException>(() => bothConsented.ModerateDisplay(moderator, otherFamily, branch, true, true, BaseTime), "cross-family mod");
        Expect<UnauthorizedAccessException>(() => bothConsented.ModerateDisplay(moderator, family, otherBranch, true, true, BaseTime), "cross-branch mod");
        Expect<UnauthorizedAccessException>(() => bothConsented.ModerateDisplay(moderator, family, branch, false, true, BaseTime), "unprivileged mod");
        Expect<UnauthorizedAccessException>(() => entry.ModerateDisplay(moderator, family, branch, true, true, BaseTime), "unrequested gratitude cannot be moderated");

        var rejected = bothConsented.ModerateDisplay(moderator, family, branch, true, false, BaseTime.AddMinutes(5));
        Check(rejected.ModerationStatus == GratitudeModerationStatus.Rejected &&
            rejected.Visibility == Visibility.PersonAndRecipient &&
            !rejected.CanRead(member, family, branch, true),
            "rejected gratitude remains private");

        var approved = bothConsented.ModerateDisplay(moderator, family, branch, true, true, BaseTime.AddMinutes(6));
        Check(approved.Visibility == Visibility.BranchMembers &&
            approved.ModerationStatus == GratitudeModerationStatus.Approved &&
            approved.ModeratorPrincipalId == moderator &&
            !approved.CanRead(member, family, branch, false) &&
            approved.RevealMessage(member, family, branch, true) == message,
            "approved gratitude displays to authorized branch members");
        var repeatedConsent = approved.GrantConsent(sender, family, branch, requestBroaderDisplay: false, BaseTime.AddMinutes(6).AddSeconds(30));
        Check(repeatedConsent.Visibility == Visibility.BranchMembers &&
            repeatedConsent.ModerationStatus == GratitudeModerationStatus.Approved &&
            repeatedConsent.ModeratorPrincipalId == moderator &&
            repeatedConsent.RevealMessage(member, family, branch, true) == message,
            "repeated consent does not withdraw approved broader display");

        // Revocation by recipient, sender, and moderator
        Expect<UnauthorizedAccessException>(() => approved.RevokeDisplay(Guid.Empty, family, branch, true, BaseTime), "empty revoker");
        Expect<UnauthorizedAccessException>(() => approved.RevokeDisplay(member, family, branch, false, BaseTime), "unauthorized revoker");
        Expect<UnauthorizedAccessException>(() => approved.RevokeDisplay(recipient, otherFamily, branch, false, BaseTime), "cross-family revoke");
        Expect<UnauthorizedAccessException>(() => approved.RevokeDisplay(recipient, family, otherBranch, false, BaseTime), "cross-branch revoke");

        var recipientRevoked = approved.RevokeDisplay(recipient, family, branch, false, BaseTime.AddMinutes(7));
        Check(recipientRevoked.Visibility == Visibility.PersonAndRecipient &&
            !recipientRevoked.RecipientConsentGranted &&
            recipientRevoked.SenderConsentGranted &&
            recipientRevoked.ModerationStatus == GratitudeModerationStatus.Revoked &&
            !recipientRevoked.CanRead(member, family, branch, true) &&
            recipientRevoked.CanRead(recipient, family, branch, false),
            "recipient revocation immediately restores recipient-private visibility");

        var senderRevoked = approved.RevokeDisplay(sender, family, branch, false, BaseTime.AddMinutes(8));
        Check(!senderRevoked.SenderConsentGranted && senderRevoked.RecipientConsentGranted,
            "sender revocation clears sender consent");

        var modRevoked = approved.RevokeDisplay(moderator, family, branch, true, BaseTime.AddMinutes(9));
        Check(modRevoked.ModerationStatus == GratitudeModerationStatus.Revoked &&
            modRevoked.ModeratorPrincipalId == moderator &&
            !modRevoked.CanRead(member, family, branch, true),
            "moderator revocation restores private visibility");

        // Rehydrate corruption checks
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.Empty, family, branch, sender, recipient, Visibility.PersonAndRecipient,
            false, false, GratitudeModerationStatus.None, null, BaseTime, BaseTime, message), "empty id");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, recipient, (Visibility)99,
            false, false, GratitudeModerationStatus.None, null, BaseTime, BaseTime, message), "bad vis");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, recipient, Visibility.PersonAndRecipient,
            false, false, (GratitudeModerationStatus)99, null, BaseTime, BaseTime, message), "bad mod status");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, recipient, Visibility.PersonAndRecipient,
            false, false, GratitudeModerationStatus.None, Guid.Empty, BaseTime, BaseTime, message), "empty mod");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, recipient, Visibility.PersonAndRecipient,
            false, false, GratitudeModerationStatus.None, sender, BaseTime, BaseTime, message), "sender as mod");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, recipient, Visibility.PersonAndRecipient,
            false, false, GratitudeModerationStatus.None, recipient, BaseTime, BaseTime, message), "recipient as mod");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, recipient, Visibility.BranchMembers,
            true, false, GratitudeModerationStatus.Approved, moderator, BaseTime, BaseTime, message), "shared without recipient consent");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, recipient, Visibility.BranchMembers,
            false, true, GratitudeModerationStatus.Approved, moderator, BaseTime, BaseTime, message), "shared without sender consent");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, recipient, Visibility.BranchMembers,
            true, true, GratitudeModerationStatus.PendingModeration, moderator, BaseTime, BaseTime, message), "shared without approval");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, recipient, Visibility.BranchMembers,
            true, true, GratitudeModerationStatus.Approved, null, BaseTime, BaseTime, message), "shared without moderator");
        Expect<InvalidDataException>(() => GratitudeWorkflowEntry.Rehydrate(
            Guid.NewGuid(), family, branch, sender, sender, Visibility.PersonAndRecipient,
            false, false, GratitudeModerationStatus.None, null, BaseTime, BaseTime, message), "invalid core fields");
    }

    private static void VerifyFeedbackRateLimitingAndSanitization()
    {
        // Policy validation bounds
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(MaxSubmissionsPerPrincipalPerWindow: 0).Validate(), "zero principal cap");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(MaxSubmissionsPerFamilyPerWindow: 0).Validate(), "zero family cap");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(MaxSubmissionsPerPrincipalPerWindow: 5, MaxSubmissionsPerFamilyPerWindow: 3).Validate(), "family cap < principal cap");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(Window: TimeSpan.FromSeconds(10)).Validate(), "window too short");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(Window: TimeSpan.FromHours(25)).Validate(), "window too long");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(Cooldown: TimeSpan.FromSeconds(-1)).Validate(), "negative cooldown");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(Window: TimeSpan.FromMinutes(5), Cooldown: TimeSpan.FromMinutes(10)).Validate(), "cooldown > window");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(DuplicateWindow: TimeSpan.FromSeconds(-1)).Validate(), "negative dup window");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(DuplicateWindow: TimeSpan.FromHours(25)).Validate(), "dup window too long");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(MaxTrackedPrincipals: 0).Validate(), "zero tracked principals");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(MaxTrackedFamilies: 0).Validate(), "zero tracked families");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(AbuseBlock: TimeSpan.FromSeconds(-1)).Validate(), "negative abuse block");
        Expect<ArgumentException>(() => new FeedbackAbusePolicy(AbuseBlock: TimeSpan.FromHours(25)).Validate(), "abuse block too long");

        // In-memory rate limiter tests
        var family = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var member1 = Guid.NewGuid();
        var member2 = Guid.NewGuid();
        var moderator = Guid.NewGuid();

        var limiter = new FeedbackRateLimiter(new FeedbackAbusePolicy(
            MaxSubmissionsPerPrincipalPerWindow: 2,
            MaxSubmissionsPerFamilyPerWindow: 3,
            Window: TimeSpan.FromMinutes(10),
            Cooldown: TimeSpan.FromSeconds(30),
            DuplicateWindow: TimeSpan.FromMinutes(5),
            MaxTrackedPrincipals: 2,
            MaxTrackedFamilies: 1));

        Expect<ArgumentException>(() => limiter.CheckAndRecord(Guid.Empty, member1, "abc", BaseTime), "empty family key");
        Expect<ArgumentException>(() => limiter.CheckAndRecord(family, Guid.Empty, "abc", BaseTime), "empty submitter key");
        Expect<ArgumentException>(() => limiter.CheckAndRecord(family, member1, " ", BaseTime), "blank hash");

        var fb1 = CollaborationFeedbackEntry.Submit(
            family, branch, member1, FeedbackTopic.Usability, FeedbackSeverity.Medium,
            "Tree zoom button overlaps label on narrow viewport.", BaseTime, limiter);
        Expect<FeedbackRateLimitException>(() => CollaborationFeedbackEntry.Submit(
            family, branch, member1, FeedbackTopic.Usability, FeedbackSeverity.Low,
            "Different message inside cooldown window.", BaseTime.AddSeconds(10), limiter),
            "cooldown blocks burst");
        Expect<FeedbackRateLimitException>(() => CollaborationFeedbackEntry.Submit(
            family, branch, member1, FeedbackTopic.Usability, FeedbackSeverity.Low,
            "  tree   zoom button overlaps label on narrow viewport.  ", BaseTime.AddSeconds(40), limiter),
            "normalized duplicate blocked");
        _ = CollaborationFeedbackEntry.Submit(
            family, branch, member1, FeedbackTopic.Accessibility, FeedbackSeverity.High,
            "Keyboard focus skips timeline heading.", BaseTime.AddMinutes(1), limiter);
        Expect<FeedbackRateLimitException>(() => CollaborationFeedbackEntry.Submit(
            family, branch, member1, FeedbackTopic.Correctness, FeedbackSeverity.Low,
            "Third submission exceeds per-member window.", BaseTime.AddMinutes(2), limiter),
            "per-member rate limit enforced");
        Expect<FeedbackRateLimitException>(() => CollaborationFeedbackEntry.Submit(
            Guid.NewGuid(), branch, member2, FeedbackTopic.Other, FeedbackSeverity.Low,
            "Second family exceeds MaxTrackedFamilies.", BaseTime.AddMinutes(2), limiter),
            "max tracked families fails closed");
        _ = CollaborationFeedbackEntry.Submit(
            family, branch, member2, FeedbackTopic.Interoperability, FeedbackSeverity.Low,
            "GEDCOM preview spacing issue.", BaseTime.AddMinutes(2), limiter);
        Expect<FeedbackRateLimitException>(() => CollaborationFeedbackEntry.Submit(
            family, branch, Guid.NewGuid(), FeedbackTopic.Other, FeedbackSeverity.Low,
            "Third member exceeds MaxTrackedPrincipals.", BaseTime.AddMinutes(3), limiter),
            "max tracked principals fails closed");
        Expect<FeedbackRateLimitException>(() => CollaborationFeedbackEntry.Submit(
            family, branch, member2, FeedbackTopic.Other, FeedbackSeverity.Low,
            "Fourth family submission exceeds family cap.", BaseTime.AddMinutes(4), limiter),
            "per-family rate limit enforced");

        var abuseLimiter = new FeedbackRateLimiter(new FeedbackAbusePolicy(
            Cooldown: TimeSpan.Zero,
            DuplicateWindow: TimeSpan.Zero,
            AbuseBlock: TimeSpan.FromMinutes(20)));
        var abuseFamily = Guid.NewGuid();
        var abuseBranch = Guid.NewGuid();
        var abuser = Guid.NewGuid();
        var abuseModerator = Guid.NewGuid();
        var abuseReport = CollaborationFeedbackEntry.Submit(
            abuseFamily, abuseBranch, abuser, FeedbackTopic.Security, FeedbackSeverity.High,
            "Synthetic repeated report.", BaseTime, abuseLimiter);
        abuseReport.Triage(abuseModerator, abuseFamily, abuseBranch, true,
            FeedbackWorkflowStatus.RejectedAsAbuse, BaseTime.AddMinutes(1), abuseLimiter);
        Expect<FeedbackRateLimitException>(() => CollaborationFeedbackEntry.Submit(
            abuseFamily, abuseBranch, abuser, FeedbackTopic.Other, FeedbackSeverity.Low,
            "Still blocked in the same family.", BaseTime.AddMinutes(5), abuseLimiter),
            "abuse rejection blocks the same family member");
        _ = CollaborationFeedbackEntry.Submit(
            Guid.NewGuid(), abuseBranch, abuser, FeedbackTopic.Other, FeedbackSeverity.Low,
            "Other family is not blocked.", BaseTime.AddMinutes(5), abuseLimiter);
        _ = CollaborationFeedbackEntry.Submit(
            abuseFamily, abuseBranch, abuser, FeedbackTopic.Other, FeedbackSeverity.Low,
            "Block expired.", BaseTime.AddMinutes(25), abuseLimiter);

        // After window elapses, expired entries prune cleanly and new submissions succeed
        var afterExpiry = CollaborationFeedbackEntry.Submit(
            family, branch, member1, FeedbackTopic.Usability, FeedbackSeverity.Low,
            "Tree zoom button overlaps label on narrow viewport.", BaseTime.AddMinutes(12), limiter);
        Check(afterExpiry.Status == FeedbackWorkflowStatus.Submitted, "expired rate-limit window prunes cleanly");

        // Concurrent rate limiter thread-safety check
        var concurrentLimiter = new FeedbackRateLimiter(new FeedbackAbusePolicy(
            MaxSubmissionsPerPrincipalPerWindow: 5,
            MaxSubmissionsPerFamilyPerWindow: 5,
            Window: TimeSpan.FromMinutes(10),
            Cooldown: TimeSpan.Zero,
            DuplicateWindow: TimeSpan.Zero,
            MaxTrackedPrincipals: 16,
            MaxTrackedFamilies: 16));
        var allowedCount = 0;
        var blockedCount = 0;
        Parallel.For(0, 32, i =>
        {
            try
            {
                concurrentLimiter.CheckAndRecord(family, member1, $"hash-{i}", BaseTime);
                Interlocked.Increment(ref allowedCount);
            }
            catch (FeedbackRateLimitException)
            {
                Interlocked.Increment(ref blockedCount);
            }
        });
        Check(allowedCount == 5 && blockedCount == 27,
            "concurrent rate-limit checks enforce exact cap without races");

        // Deterministic PII / member-ID / family-name scrubber tests (including day-first dates & obfuscated GUIDs)
        var forbiddenTerms = new[] { "Oakridge", "Avery North", "Pinehollow Branch", "x", " ", "---" };
        var leakedId = Guid.Parse("a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d");
        var adversarialInput =
            $"User A\u200bvery N\u00f3rth from Óakridge ({leakedId:D} / {leakedId:N} / {leakedId:B} / {leakedId:P}) " +
            $"reported keyboard focus trap. Contact avery.north@example.invalid or avery [at] example [dot] invalid, " +
            $"phone +1-555-014-2233 / 555-0199, DOB 1984-05-12, 12 May 1984, and May 12, 1984, SSN 123-45-6789, " +
            $"IP 192.0.2.44, handle @avery_north, URL https://private.example.invalid/oakridge/tree, " +
            $"The fictional Alderwick family lives at 42 Example Lane, ZIP 98101.";

        var scrubbed = FeedbackPiiSanitizer.StripSensitiveData(
            adversarialInput, forbiddenTerms, [family, branch, member1, moderator, leakedId]);
        Check(scrubbed.PassedLeakCheck && scrubbed.RedactionsApplied >= 15,
            "adversarial text scrubbed cleanly");
        foreach (var forbidden in new[]
        {
            "Avery", "North", "Oakridge", "Pinehollow", "Alderwick", "42 Example Lane", "98101",
            "example.invalid", "555-014-2233", "555-0199", "1984-05-12", "12 May 1984", "May 12, 1984",
            "123-45-6789", "192.0.2.44", "@avery_north", "https://",
            leakedId.ToString("D"), leakedId.ToString("N"), family.ToString("D"), member1.ToString("D")
        })
        {
            Check(!scrubbed.RedactedText.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                $"forbidden token survived scrubbing: {forbidden}");
        }

        // Obfuscated character-split name AND separator-obfuscated GUID fail closed
        var splitNameScrub = FeedbackPiiSanitizer.StripSensitiveData(
            "Bug seen in O.a.k.r.i.d.g.e tree view", ["Oakridge"], [family]);
        Check(!splitNameScrub.PassedLeakCheck && splitNameScrub.RedactedText.Length == 0,
            "obfuscated split family name fails closed");

        var dottedGuid = string.Join('.', leakedId.ToString("N").Chunk(4).Select(c => new string(c)));
        var splitGuidScrub = FeedbackPiiSanitizer.StripSensitiveData(
            $"Issue linked to {dottedGuid}", null, [leakedId]);
        Check(!splitGuidScrub.PassedLeakCheck && splitGuidScrub.RedactedText.Length == 0,
            "separator-obfuscated GUID fails closed");

        // Public GitHub escalation payloads are ALWAYS strictly canned (zero arbitrary free text)
        var publicPayload = FeedbackPiiSanitizer.BuildPublicEscalationPayload(
            FeedbackTopic.Accessibility, FeedbackSeverity.High,
            adversarialInput, forbiddenTerms, [family, branch, member1, moderator, leakedId]);
        var serializedPayload = JsonSerializer.Serialize(publicPayload);
        Check(publicPayload.StrictlyCanned && publicPayload.RedactionsApplied >= 15 &&
            !serializedPayload.Contains("Alderwick", StringComparison.OrdinalIgnoreCase) &&
            !serializedPayload.Contains("42 Example Lane", StringComparison.OrdinalIgnoreCase) &&
            !serializedPayload.Contains("12 May 1984", StringComparison.OrdinalIgnoreCase) &&
            !serializedPayload.Contains("keyboard focus trap", StringComparison.OrdinalIgnoreCase) &&
            !FeedbackPiiSanitizer.ContainsSensitiveLeak(
                publicPayload.Title + "\n" + publicPayload.Body, forbiddenTerms, [family, branch, member1, moderator, leakedId]),
            "public GitHub escalation is strictly canned and leaks zero private data or free text");

        var cannedOnly = FeedbackPiiSanitizer.BuildPublicEscalationPayload(
            FeedbackTopic.Correctness, FeedbackSeverity.Medium, null);
        Check(cannedOnly.StrictlyCanned && cannedOnly.RedactionsApplied == 0,
            "null summary uses strictly canned template");

        // Invalid inputs to sanitizer
        Expect<ArgumentException>(() => FeedbackPiiSanitizer.BuildPublicEscalationPayload((FeedbackTopic)99, FeedbackSeverity.Low, "ok"), "bad topic");
        Expect<ArgumentException>(() => FeedbackPiiSanitizer.BuildPublicEscalationPayload(FeedbackTopic.Other, (FeedbackSeverity)99, "ok"), "bad severity");
        Expect<ArgumentException>(() => FeedbackPiiSanitizer.BuildPublicEscalationPayload(FeedbackTopic.Other, FeedbackSeverity.Low, new string('a', 1001)), "long summary");
        Expect<ArgumentException>(() => FeedbackPiiSanitizer.BuildPublicEscalationPayload(FeedbackTopic.Other, FeedbackSeverity.Low, "bad\0summary"), "control char summary");

        // ContainsSensitiveLeak direct checks
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("contact a@b.co"), "email leak detected");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("lives at 42 Example Lane"), "address leak detected");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("zip 98101"), "zip leak detected");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("DOB 12 May 1984"), "day-first date leak detected");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("Alderwick family notes"), "title-case family phrase leak detected");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("Zoom clips in the alderwick family tree"), "lowercase family phrase leak detected");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("Zoom clips in ALDERWICK FAMILY view"), "uppercase family phrase leak detected");
        Check(!FeedbackPiiSanitizer.StripSensitiveData("Zoom clips in the alderwick family tree and ALDERWICK FAMILY view", ["Oakridge"]).RedactedText
            .Contains("alderwick", StringComparison.OrdinalIgnoreCase),
            "lowercase and uppercase family phrases are scrubbed");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("id " + leakedId.ToString("D"), null, [Guid.Empty, leakedId]), "guid leak detected");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("id " + dottedGuid, null, [leakedId]), "separator-obfuscated guid leak detected");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("token Oakridge", ["Oakridge"]), "term leak detected");
        Check(FeedbackPiiSanitizer.ContainsSensitiveLeak("token O-a-k-r-i-d-g-e", ["Oakridge"]), "collapsed term leak detected");
        Check(!FeedbackPiiSanitizer.ContainsSensitiveLeak("Tree layout overlaps on small screens.", ["Oakridge"], [leakedId]), "clean text passes");

        // Feedback lifecycle, moderator read & serialization
        var fbJson = JsonSerializer.Serialize(fb1);
        var receipt = fb1.CreateReceipt();
        var receiptJson = JsonSerializer.Serialize(receipt);
        Check(receipt.ReceiptId == fb1.Id && receipt.Topic == FeedbackTopic.Usability &&
            receipt.Severity == FeedbackSeverity.Medium && receipt.Status == FeedbackWorkflowStatus.Submitted &&
            !receiptJson.Contains("Tree zoom", StringComparison.Ordinal) &&
            !receiptJson.Contains(family.ToString(), StringComparison.Ordinal) &&
            !receiptJson.Contains(member1.ToString(), StringComparison.Ordinal) &&
            !receiptJson.Contains(branch.ToString(), StringComparison.Ordinal),
            "feedback receipt exposes only id, topic, severity, and status");
        Check(!fbJson.Contains("Tree zoom button", StringComparison.Ordinal) &&
            typeof(CollaborationFeedbackEntry).GetConstructors().Length == 0,
            "feedback private text is never serialized");

        Check(fb1.RevealToTrustedSubmitter(member1, family, branch).Contains("Tree zoom", StringComparison.Ordinal),
            "submitter reads own feedback");
        Expect<UnauthorizedAccessException>(() => fb1.RevealToTrustedSubmitter(moderator, family, branch), "non-submitter denied");
        Expect<UnauthorizedAccessException>(() => fb1.RevealToTrustedSubmitter(member1, Guid.NewGuid(), branch), "wrong family denied");
        Expect<UnauthorizedAccessException>(() => fb1.RevealToTrustedSubmitter(member1, family, Guid.NewGuid()), "wrong branch denied");

        Check(fb1.RevealForModeration(moderator, family, branch, true).Contains("Tree zoom", StringComparison.Ordinal),
            "independent moderator can inspect feedback for triage");
        Expect<UnauthorizedAccessException>(() => fb1.RevealForModeration(Guid.Empty, family, branch, true), "empty mod denied");
        Expect<UnauthorizedAccessException>(() => fb1.RevealForModeration(member1, family, branch, true), "submitter cannot moderate-read own feedback");
        Expect<UnauthorizedAccessException>(() => fb1.RevealForModeration(moderator, Guid.NewGuid(), branch, true), "cross-family mod read denied");
        Expect<UnauthorizedAccessException>(() => fb1.RevealForModeration(moderator, family, Guid.NewGuid(), true), "cross-branch mod read denied");
        Expect<UnauthorizedAccessException>(() => fb1.RevealForModeration(moderator, family, branch, false), "unprivileged mod read denied");

        // Triage & escalation guards
        Expect<UnauthorizedAccessException>(() => fb1.Triage(Guid.Empty, family, branch, true, FeedbackWorkflowStatus.Triaged, BaseTime), "empty mod");
        Expect<UnauthorizedAccessException>(() => fb1.Triage(member1, family, branch, true, FeedbackWorkflowStatus.Triaged, BaseTime), "self triage");
        Expect<UnauthorizedAccessException>(() => fb1.Triage(moderator, Guid.NewGuid(), branch, true, FeedbackWorkflowStatus.Triaged, BaseTime), "cross-family triage");
        Expect<UnauthorizedAccessException>(() => fb1.Triage(moderator, family, Guid.NewGuid(), true, FeedbackWorkflowStatus.Triaged, BaseTime), "cross-branch triage");
        Expect<UnauthorizedAccessException>(() => fb1.Triage(moderator, family, branch, false, FeedbackWorkflowStatus.Triaged, BaseTime), "unprivileged triage");
        Expect<InvalidOperationException>(() => fb1.Triage(moderator, family, branch, true, FeedbackWorkflowStatus.Escalated, BaseTime), "cannot jump directly to escalated");

        var closedFromSubmitted = fb1.Triage(moderator, family, branch, true, FeedbackWorkflowStatus.Closed, BaseTime.AddMinutes(1));
        Check(closedFromSubmitted.Status == FeedbackWorkflowStatus.Closed, "submitted -> closed allowed");
        Expect<InvalidOperationException>(() => closedFromSubmitted.Triage(moderator, family, branch, true, FeedbackWorkflowStatus.Triaged, BaseTime.AddMinutes(2)),
            "closed cannot revert to triaged");
        Check(fb1.Triage(moderator, family, branch, true, FeedbackWorkflowStatus.RejectedAsAbuse, BaseTime.AddMinutes(1)).Status == FeedbackWorkflowStatus.RejectedAsAbuse,
            "submitted -> rejected as abuse allowed");

        var triaged = fb1.Triage(moderator, family, branch, true, FeedbackWorkflowStatus.Triaged, BaseTime.AddMinutes(1));
        Check(triaged.Triage(moderator, family, branch, true, FeedbackWorkflowStatus.Closed, BaseTime.AddMinutes(2)).Status == FeedbackWorkflowStatus.Closed,
            "triaged -> closed allowed");
        Check(triaged.Triage(moderator, family, branch, true, FeedbackWorkflowStatus.RejectedAsAbuse, BaseTime.AddMinutes(2)).Status == FeedbackWorkflowStatus.RejectedAsAbuse,
            "triaged -> rejected as abuse allowed");

        Expect<UnauthorizedAccessException>(() => fb1.PreparePublicEscalation(moderator, family, branch, true, true, "ok", null, BaseTime), "untriaged escalation denied");
        Expect<UnauthorizedAccessException>(() => triaged.PreparePublicEscalation(Guid.Empty, family, branch, true, true, "ok", null, BaseTime), "empty mod escalation");
        Expect<UnauthorizedAccessException>(() => triaged.PreparePublicEscalation(member1, family, branch, true, true, "ok", null, BaseTime), "self escalation");
        Expect<UnauthorizedAccessException>(() => triaged.PreparePublicEscalation(moderator, Guid.NewGuid(), branch, true, true, "ok", null, BaseTime), "cross-family escalation");
        Expect<UnauthorizedAccessException>(() => triaged.PreparePublicEscalation(moderator, family, Guid.NewGuid(), true, true, "ok", null, BaseTime), "cross-branch escalation");
        Expect<UnauthorizedAccessException>(() => triaged.PreparePublicEscalation(moderator, family, branch, false, true, "ok", null, BaseTime), "unprivileged escalation");
        Expect<UnauthorizedAccessException>(() => triaged.PreparePublicEscalation(moderator, family, branch, true, false, "ok", null, BaseTime), "no consent escalation");

        var (escalated, escPayload) = triaged.PreparePublicEscalation(
            moderator, family, branch, true, true,
            $"Zoom overlaps in Oakridge branch for {member1:D}", ["Oakridge"], BaseTime.AddMinutes(3));
        Check(escalated.Status == FeedbackWorkflowStatus.Escalated &&
            escPayload.StrictlyCanned &&
            !escPayload.Body.Contains("Oakridge", StringComparison.OrdinalIgnoreCase) &&
            !escPayload.Body.Contains(member1.ToString("D"), StringComparison.OrdinalIgnoreCase),
            "escalated feedback emits strictly canned payload with zero family name or member ID");
        Check(escalated.Triage(moderator, family, branch, true, FeedbackWorkflowStatus.Closed, BaseTime.AddMinutes(4)).Status == FeedbackWorkflowStatus.Closed,
            "escalated -> closed allowed");

        // Submission validation & Rehydrate corruption checks
        Expect<ArgumentException>(() => CollaborationFeedbackEntry.Submit(Guid.Empty, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, "ok", BaseTime), "empty family");
        Expect<ArgumentException>(() => CollaborationFeedbackEntry.Submit(family, Guid.Empty, member1, FeedbackTopic.Other, FeedbackSeverity.Low, "ok", BaseTime), "empty branch");
        Expect<ArgumentException>(() => CollaborationFeedbackEntry.Submit(family, branch, Guid.Empty, FeedbackTopic.Other, FeedbackSeverity.Low, "ok", BaseTime), "empty submitter");
        Expect<ArgumentException>(() => CollaborationFeedbackEntry.Submit(family, branch, member1, (FeedbackTopic)99, FeedbackSeverity.Low, "ok", BaseTime), "bad topic");
        Expect<ArgumentException>(() => CollaborationFeedbackEntry.Submit(family, branch, member1, FeedbackTopic.Other, (FeedbackSeverity)99, "ok", BaseTime), "bad severity");
        Expect<ArgumentException>(() => CollaborationFeedbackEntry.Submit(family, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, " ", BaseTime), "blank details");
        Expect<ArgumentException>(() => CollaborationFeedbackEntry.Submit(family, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, new string('f', 1001), BaseTime), "long details");
        Expect<ArgumentException>(() => CollaborationFeedbackEntry.Submit(family, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, "bad\0details", BaseTime), "control char details");

        Expect<InvalidDataException>(() => CollaborationFeedbackEntry.Rehydrate(
            Guid.Empty, family, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, FeedbackWorkflowStatus.Submitted, null, BaseTime, BaseTime, "ok"), "empty id");
        Expect<InvalidDataException>(() => CollaborationFeedbackEntry.Rehydrate(
            Guid.NewGuid(), family, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, (FeedbackWorkflowStatus)99, null, BaseTime, BaseTime, "ok"), "bad status");
        Expect<InvalidDataException>(() => CollaborationFeedbackEntry.Rehydrate(
            Guid.NewGuid(), family, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, FeedbackWorkflowStatus.Submitted, Guid.Empty, BaseTime, BaseTime, "ok"), "empty mod");
        Expect<InvalidDataException>(() => CollaborationFeedbackEntry.Rehydrate(
            Guid.NewGuid(), family, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, FeedbackWorkflowStatus.Triaged, member1, BaseTime, BaseTime, "ok"), "self mod");
        Expect<InvalidDataException>(() => CollaborationFeedbackEntry.Rehydrate(
            Guid.NewGuid(), family, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, FeedbackWorkflowStatus.Triaged, null, BaseTime, BaseTime, "ok"), "missing mod");
        Expect<InvalidDataException>(() => CollaborationFeedbackEntry.Rehydrate(
            Guid.NewGuid(), family, branch, member1, FeedbackTopic.Other, FeedbackSeverity.Low, FeedbackWorkflowStatus.Submitted, null, BaseTime, BaseTime, " "), "bad payload");
    }

    private static void VerifySqliteCollaborationPersistence()
    {
        var tempDir = Path.Join(Path.GetTempPath(), "familytree-collab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Join(tempDir, "collab.sqlite");
        var key = RandomNumberGenerator.GetBytes(32);
        var wrongKey = RandomNumberGenerator.GetBytes(32);

        try
        {
            // Constructor validation
            Expect<ArgumentException>(() => new SqliteCollaborationStore("relative.db", key), "relative path rejected");
            Expect<ArgumentException>(() => new SqliteCollaborationStore(" ", key), "blank path rejected");
            Expect<ArgumentNullException>(() => new SqliteCollaborationStore(dbPath, null!), "null key rejected");
            Expect<ArgumentException>(() => new SqliteCollaborationStore(dbPath, new byte[16]), "short key rejected");

            var familyA = Guid.NewGuid();
            var familyB = Guid.NewGuid();
            var branchA = Guid.NewGuid();
            var branchB = Guid.NewGuid();
            var contributor = Guid.NewGuid();
            var subject = Guid.NewGuid();
            var recipient = Guid.NewGuid();
            var moderator = Guid.NewGuid();
            var viewer = Guid.NewGuid();

            const string storySecret = "Fictional Oakridge lantern walk on 1991-10-12.";
            const string storyCitation = "Fictional diary page 17";
            const string gratitudeSecret = "Thank you for helping organize the fictional reunion.";
            const string feedbackSecret = "Avery North (avery@example.invalid) saw zoom clipping in Oakridge.";
            var photoDescriptor = SourcedMediaDescriptor.Create(
                Guid.NewGuid(), "image/webp", new string('b', 64), 2048, "Fictional album roll 4");

            Guid storyId, photoId, rejectedId, gratitudeId, rejectedGratitudeId, feedbackId;
            var durablePolicy = new FeedbackAbusePolicy(
                MaxSubmissionsPerPrincipalPerWindow: 2,
                MaxSubmissionsPerFamilyPerWindow: 3,
                Window: TimeSpan.FromMinutes(30),
                Cooldown: TimeSpan.FromSeconds(30),
                DuplicateWindow: TimeSpan.FromMinutes(10),
                MaxTrackedPrincipals: 2,
                MaxTrackedFamilies: 1);

            // Phase 1: Write records, moderate, update consent, and dispose store
            using (var store = new SqliteCollaborationStore(dbPath, key))
            {
                var story = store.SubmitContribution(
                    familyA, branchA, contributor, subject, MemberContributionKind.Story,
                    storySecret, storyCitation, null, subjectIsMinor: true,
                    new DateOnly(1991, 10, 12), BaseTime);
                storyId = story.Id;

                var photo = store.SubmitContribution(
                    familyA, branchA, contributor, subject, MemberContributionKind.Photo,
                    null, "Fictional photo index 9", photoDescriptor, subjectIsMinor: false,
                    null, BaseTime.AddSeconds(1));
                photoId = photo.Id;

                var toReject = store.SubmitContribution(
                    familyA, branchA, contributor, subject, MemberContributionKind.LifeEvent,
                    "Fictional unverified rumor", "Unknown", null, subjectIsMinor: false,
                    null, BaseTime.AddSeconds(2));
                rejectedId = toReject.Id;

                store.ReviewContribution(familyA, branchA, storyId, moderator, true, true, BaseTime.AddMinutes(1));
                store.UpdateContributionConsent(familyA, branchA, storyId, moderator, true,
                    subjectConsentVerified: true, mediaOwnerConsentVerified: false, guardianConsentVerified: true,
                    BaseTime.AddMinutes(2));

                store.ReviewContribution(familyA, branchA, photoId, moderator, true, true, BaseTime.AddMinutes(1));
                store.UpdateContributionConsent(familyA, branchA, photoId, moderator, true,
                    subjectConsentVerified: true, mediaOwnerConsentVerified: true, guardianConsentVerified: false,
                    BaseTime.AddMinutes(2));
                var beforeScan = store.ListVisibleContributions(familyA, branchA, viewer, false, true, true);
                Check(beforeScan.Count == 1 && beforeScan[0].Metadata.Kind == MemberContributionKind.Story,
                    "unscanned photo is excluded from branch listing");
                var scanner = Guid.NewGuid();
                Expect<UnauthorizedAccessException>(() => store.RecordContributionMediaScan(
                    familyA, branchA, photoId, contributor, true, MediaScanVerdict.Clean, BaseTime.AddMinutes(2)),
                    "persisted scan rejects contributor self-attestation");
                store.RecordContributionMediaScan(
                    familyA, branchA, photoId, scanner, true, MediaScanVerdict.Clean, BaseTime.AddMinutes(3));

                store.ReviewContribution(familyA, branchA, rejectedId, moderator, true, false, BaseTime.AddMinutes(1));

                var gratitude = store.CreateGratitude(familyA, branchA, contributor, recipient, gratitudeSecret, BaseTime);
                gratitudeId = gratitude.Id;
                Expect<UnauthorizedAccessException>(() => store.ReadGratitudeForModeration(familyA, branchA, gratitudeId, moderator, true),
                    "moderator cannot inspect unrequested private gratitude");
                store.GrantGratitudeConsent(familyA, branchA, gratitudeId, contributor, true, BaseTime.AddMinutes(1));
                store.GrantGratitudeConsent(familyA, branchA, gratitudeId, recipient, true, BaseTime.AddMinutes(2));
                Check(store.ReadGratitudeForModeration(familyA, branchA, gratitudeId, moderator, true).Message == gratitudeSecret,
                    "independent moderator can inspect consented gratitude awaiting review");
                store.ModerateGratitudeDisplay(familyA, branchA, gratitudeId, moderator, true, true, BaseTime.AddMinutes(3));

                var rejGrat = store.CreateGratitude(familyA, branchA, contributor, recipient, "Private synthetic thanks.", BaseTime.AddSeconds(5));
                rejectedGratitudeId = rejGrat.Id;
                store.GrantGratitudeConsent(familyA, branchA, rejectedGratitudeId, contributor, true, BaseTime.AddMinutes(1));
                store.GrantGratitudeConsent(familyA, branchA, rejectedGratitudeId, recipient, true, BaseTime.AddMinutes(2));
                store.ModerateGratitudeDisplay(familyA, branchA, rejectedGratitudeId, moderator, true, false, BaseTime.AddMinutes(3));

                var fb = store.SubmitFeedback(
                    familyA, branchA, contributor, FeedbackTopic.Usability, FeedbackSeverity.High,
                    feedbackSecret, BaseTime, durablePolicy);
                feedbackId = fb.Id;
                Check(store.ReadFeedbackForModeration(familyA, branchA, feedbackId, moderator, true).PrivateDetails == feedbackSecret,
                    "independent moderator can inspect feedback before triage");
                Expect<UnauthorizedAccessException>(() => store.ReadFeedbackForModeration(familyA, branchA, feedbackId, contributor, true),
                    "submitter cannot use moderator feedback read");
                store.TriageFeedback(familyA, branchA, feedbackId, moderator, true, FeedbackWorkflowStatus.Triaged, BaseTime.AddMinutes(1));

                // Audit read requires moderator permission
                Expect<UnauthorizedAccessException>(() => store.CountAuditEntries(familyA, branchA, viewer, false), "non-mod audit denied");
                Check(store.CountAuditEntries(familyA, branchA, moderator, true) >= 12, "audit entries recorded");
                Check(store.CountAuditEntries(familyB, branchA, moderator, true) == 0, "audit isolated per family");
            }

            // Verify sensitive text, standalone event date, AND unkeyed SHA-256 hash NEVER appear in SQLite file
            AssertNoPlaintextInDatabase(dbPath, [
                storySecret, storyCitation, "1991-10-12",
                gratitudeSecret, feedbackSecret, "avery@example.invalid",
                FeedbackPiiSanitizer.ComputeContentHash(feedbackSecret)
            ]);

            // Wrong key on reopen fails closed
            Expect<InvalidDataException>(() => new SqliteCollaborationStore(dbPath, wrongKey),
                "wrong encryption key fails closed on reopen");

            // Phase 2: Reopen with right key (restart durability + isolation + revocation + escalation + durable rate limits)
            using (var reopened = new SqliteCollaborationStore(dbPath, key))
            {
                var (loadedStory, loadedStoryPayload) = reopened.ReadContribution(
                    familyA, branchA, storyId, viewer, false, true, true);
                Check(loadedStory.Status == CollaborationContributionStatus.Approved &&
                    loadedStoryPayload.OccurredOn == new DateOnly(1991, 10, 12) &&
                    loadedStoryPayload.PrivateDetails == storySecret &&
                    loadedStoryPayload.SourceCitation == storyCitation,
                    "approved story and encrypted occurred-on date survive restart");

                var visible = reopened.ListVisibleContributions(familyA, branchA, viewer, false, true, true);
                Check(visible.Count == 2, "only approved & consented contributions listed (rejected excluded)");
                Check(reopened.ListVisibleContributions(familyB, branchA, viewer, false, true, true).Count == 0,
                    "cross-family listing isolated");
                Check(reopened.ListVisibleContributions(familyA, branchB, viewer, false, true, true).Count == 0,
                    "cross-branch listing isolated");

                // Cross-family & cross-branch direct read denied
                Expect<UnauthorizedAccessException>(() => reopened.ReadContribution(familyB, branchA, storyId, contributor, false, true, true), "cross-family contrib denied");
                Expect<UnauthorizedAccessException>(() => reopened.ReadContribution(familyA, branchB, storyId, contributor, false, true, true), "cross-branch contrib denied");
                Expect<ArgumentException>(() => reopened.ReadContribution(Guid.Empty, branchA, storyId, viewer, false, true, true), "empty family id rejected");

                // Revoke photo and verify persisted revocation
                reopened.RevokeContribution(familyA, branchA, photoId, contributor, false, BaseTime.AddMinutes(4));
                Expect<UnauthorizedAccessException>(() => reopened.ReadContribution(familyA, branchA, photoId, viewer, false, true, true),
                    "revoked photo blocked after revoke");

                // Gratitude survives restart, enforces isolation, and revokes durably
                var (loadedGrat, loadedMsg) = reopened.ReadGratitude(familyA, branchA, gratitudeId, viewer, true);
                Check(loadedGrat.Visibility == Visibility.BranchMembers && loadedMsg == gratitudeSecret,
                    "approved gratitude survives restart");
                var regranted = reopened.GrantGratitudeConsent(
                    familyA, branchA, gratitudeId, contributor, false, BaseTime.AddMinutes(4));
                Check(regranted.Visibility == Visibility.BranchMembers &&
                    regranted.ModerationStatus == GratitudeModerationStatus.Approved &&
                    regranted.ModeratorPrincipalId == moderator,
                    "repeated consent does not withdraw persisted broader gratitude");
                Expect<UnauthorizedAccessException>(() => reopened.ReadGratitude(familyB, branchA, gratitudeId, viewer, true), "cross-family gratitude denied");
                Expect<UnauthorizedAccessException>(() => reopened.ReadGratitude(familyA, branchB, gratitudeId, viewer, true), "cross-branch gratitude denied");
                Expect<UnauthorizedAccessException>(() => reopened.ReadGratitude(familyA, branchA, rejectedGratitudeId, viewer, true), "rejected gratitude stays private");

                reopened.RevokeGratitudeDisplay(familyA, branchA, gratitudeId, recipient, false, BaseTime.AddMinutes(5));
                Expect<UnauthorizedAccessException>(() => reopened.ReadGratitude(familyA, branchA, gratitudeId, viewer, true),
                    "revoked gratitude blocked for branch viewer");
                Check(reopened.ReadGratitude(familyA, branchA, gratitudeId, recipient, false).Message == gratitudeSecret,
                    "recipient still reads revoked gratitude privately");

                // Feedback survives restart + escalation strips PII + durable rate limits enforced across restart
                var (loadedFb, loadedDetails) = reopened.ReadFeedbackForSubmitter(familyA, branchA, feedbackId, contributor);
                Check(loadedFb.Status == FeedbackWorkflowStatus.Triaged && loadedDetails == feedbackSecret,
                    "feedback survives restart");
                Expect<UnauthorizedAccessException>(() => reopened.ReadFeedbackForSubmitter(familyB, branchA, feedbackId, contributor), "cross-family feedback denied");
                Expect<UnauthorizedAccessException>(() => reopened.ReadFeedbackForSubmitter(familyA, branchB, feedbackId, contributor), "cross-branch feedback denied");

                var (escalatedFb, payload) = reopened.PreparePublicFeedbackEscalation(
                    familyA, branchA, feedbackId, moderator, true, true,
                    $"Zoom clipping reported by Avery North ({contributor:D}) in Oakridge, email avery@example.invalid",
                    ["Oakridge", "Avery North"], BaseTime.AddMinutes(6));
                Check(escalatedFb.Status == FeedbackWorkflowStatus.Escalated &&
                    payload.StrictlyCanned &&
                    !payload.Body.Contains("Oakridge", StringComparison.OrdinalIgnoreCase) &&
                    !payload.Body.Contains("Avery", StringComparison.OrdinalIgnoreCase) &&
                    !payload.Body.Contains("avery@example.invalid", StringComparison.OrdinalIgnoreCase) &&
                    !payload.Body.Contains(contributor.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                    !payload.Title.Contains(feedbackId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                    !payload.Body.Contains(feedbackId.ToString("D"), StringComparison.OrdinalIgnoreCase),
                    "persisted escalation emits strictly canned payload with zero PII or IDs");

                // Durable rate limits survive restart!
                Expect<FeedbackRateLimitException>(() => reopened.SubmitFeedback(
                    familyA, branchA, contributor, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Burst inside cooldown after restart.", BaseTime.AddSeconds(10), durablePolicy),
                    "durable cooldown survives restart");
                Expect<FeedbackRateLimitException>(() => reopened.SubmitFeedback(
                    familyA, branchA, contributor, FeedbackTopic.Other, FeedbackSeverity.Low,
                    feedbackSecret, BaseTime.AddMinutes(2), durablePolicy),
                    "durable duplicate check survives restart");
                Expect<FeedbackRateLimitException>(() => reopened.SubmitFeedback(
                    familyB, branchA, viewer, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Exceeds durable MaxTrackedFamilies.", BaseTime.AddMinutes(2), durablePolicy),
                    "durable max tracked families enforced");

                // Second valid submission for contributor reaches per-principal cap (2)
                reopened.SubmitFeedback(familyA, branchA, contributor, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Distinct second feedback message.", BaseTime.AddMinutes(3), durablePolicy);
                Expect<FeedbackRateLimitException>(() => reopened.SubmitFeedback(
                    familyA, branchA, contributor, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Third submission hits per-principal cap.", BaseTime.AddMinutes(4), durablePolicy),
                    "durable per-principal cap enforced");

                // Second principal reaches family cap (3) and tracked principal cap (2)
                reopened.SubmitFeedback(familyA, branchA, viewer, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Second member distinct feedback.", BaseTime.AddMinutes(4), durablePolicy);
                Expect<FeedbackRateLimitException>(() => reopened.SubmitFeedback(
                    familyA, branchA, recipient, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Third member hits tracked principals cap.", BaseTime.AddMinutes(5), durablePolicy),
                    "durable max tracked principals enforced");
                Expect<FeedbackRateLimitException>(() => reopened.SubmitFeedback(
                    familyA, branchA, viewer, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Fourth family submission hits family cap.", BaseTime.AddMinutes(5), durablePolicy),
                    "durable per-family cap enforced");

                // Default policy submission works after window expires
                reopened.SubmitFeedback(familyA, branchA, contributor, FeedbackTopic.Correctness, FeedbackSeverity.Low,
                    "Fresh submission with default policy.", BaseTime.AddHours(2));

                // Cross-family rate-event retention isolation: a shorter-window call by Family B
                // must NOT delete Family A's 2-minute-old event under Family A's 1-hour policy.
                var shortPolicy = new FeedbackAbusePolicy(
                    MaxSubmissionsPerPrincipalPerWindow: 5,
                    MaxSubmissionsPerFamilyPerWindow: 20,
                    Window: TimeSpan.FromMinutes(1),
                    Cooldown: TimeSpan.Zero,
                    DuplicateWindow: TimeSpan.Zero,
                    MaxTrackedPrincipals: 64,
                    MaxTrackedFamilies: 64);
                reopened.SubmitFeedback(familyB, branchB, viewer, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Family B short-window submission.", BaseTime.AddHours(2).AddMinutes(2), shortPolicy);
                Expect<FeedbackRateLimitException>(() => reopened.SubmitFeedback(
                    familyA, branchA, contributor, FeedbackTopic.Correctness, FeedbackSeverity.Low,
                    "Fresh submission with default policy.", BaseTime.AddHours(2).AddMinutes(3)),
                    "shorter policy call from another family must not purge active duplicate/rate history");

                var abusePolicy = new FeedbackAbusePolicy(
                    MaxSubmissionsPerPrincipalPerWindow: 5,
                    MaxSubmissionsPerFamilyPerWindow: 20,
                    Window: TimeSpan.FromHours(1),
                    Cooldown: TimeSpan.Zero,
                    DuplicateWindow: TimeSpan.Zero,
                    AbuseBlock: TimeSpan.FromMinutes(30),
                    MaxTrackedPrincipals: 64,
                    MaxTrackedFamilies: 64);
                var abuseAt = BaseTime.AddDays(3);
                var abuseEntry = reopened.SubmitFeedback(
                    familyA, branchA, contributor, FeedbackTopic.Security, FeedbackSeverity.High,
                    "Synthetic durable abuse report.", abuseAt, abusePolicy);
                reopened.TriageFeedback(familyA, branchA, abuseEntry.Id, moderator, true,
                    FeedbackWorkflowStatus.RejectedAsAbuse, abuseAt.AddMinutes(1));
                Expect<FeedbackRateLimitException>(() => reopened.SubmitFeedback(
                    familyA, branchA, contributor, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Durable follow-up remains blocked.", abuseAt.AddMinutes(10), abusePolicy),
                    "persisted abuse rejection blocks the same family member");
                reopened.SubmitFeedback(
                    familyB, branchB, contributor, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Other family remains open after abuse rejection.", abuseAt.AddMinutes(10), abusePolicy);
                reopened.SubmitFeedback(
                    familyA, branchA, contributor, FeedbackTopic.Other, FeedbackSeverity.Low,
                    "Durable abuse block expired.", abuseAt.AddMinutes(40), abusePolicy);
            }

            // Phase 3: Tamper & corrupt-row fail-closed tests
            VerifyTamperAndCorruptRowHandling(dbPath, key, familyA, familyB, branchA, branchB,
                storyId, gratitudeId, feedbackId, contributor, subject, recipient, viewer, moderator);

            // Dispose behavior
            var disposable = new SqliteCollaborationStore(dbPath, key);
            disposable.Dispose();
            disposable.Dispose(); // idempotent
            Expect<ObjectDisposedException>(() => disposable.CountAuditEntries(familyA, branchA, moderator, true),
                "disposed store throws ObjectDisposedException");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void VerifyTamperAndCorruptRowHandling(
        string dbPath, byte[] key,
        Guid familyA, Guid familyB, Guid branchA, Guid branchB,
        Guid storyId, Guid gratitudeId, Guid feedbackId,
        Guid contributor, Guid subject, Guid recipient, Guid viewer, Guid moderator)
    {
        // 1. Tamper ciphertext bit-flip in contribution -> InvalidDataException
        var contribCopy = dbPath + ".tamper-bit";
        File.Copy(dbPath, contribCopy, overwrite: true);
        FlipBlobByte(contribCopy, "collab_contributions", storyId, "encrypted_payload");
        using (var s = new SqliteCollaborationStore(contribCopy, key))
            Expect<InvalidDataException>(() => s.ReadContribution(familyA, branchA, storyId, contributor, false, true, true),
                "bit-flipped contribution ciphertext fails closed");

        // 2. Truncated ciphertext (<28 bytes) -> InvalidDataException
        var truncCopy = dbPath + ".tamper-trunc";
        File.Copy(dbPath, truncCopy, overwrite: true);
        RunRawSql(truncCopy, "UPDATE collab_gratitudes SET encrypted_message=$b WHERE id=$id;",
            ("$b", new byte[12]), ("$id", gratitudeId.ToString("D")));
        using (var s = new SqliteCollaborationStore(truncCopy, key))
            Expect<InvalidDataException>(() => s.ReadGratitude(familyA, branchA, gratitudeId, recipient, false),
                "truncated gratitude ciphertext fails closed");

        // 3. Cross-family row transplantation -> AAD mismatch fails closed
        var swapCopy = dbPath + ".tamper-swap";
        File.Copy(dbPath, swapCopy, overwrite: true);
        RunRawSql(swapCopy, "UPDATE collab_feedback SET family_id=$fb WHERE id=$id;",
            ("$fb", familyB.ToString("D")), ("$id", feedbackId.ToString("D")));
        using (var s = new SqliteCollaborationStore(swapCopy, key))
            Expect<InvalidDataException>(() => s.ReadFeedbackForSubmitter(familyB, branchA, feedbackId, contributor),
                "cross-family transplanted feedback fails AAD authentication");

        // 3b. Forged valid consent/moderation metadata without encryption key -> AAD mismatch fails closed!
        var forgeCopy = dbPath + ".tamper-forge";
        File.Copy(dbPath, forgeCopy, overwrite: true);
        Guid unconsentedStoryId, privateGratId, submittedFbId;
        using (var s = new SqliteCollaborationStore(forgeCopy, key))
        {
            var s1 = s.SubmitContribution(
                familyA, branchA, contributor, subject, MemberContributionKind.Story,
                "Fictional adult unconsented story.", "Fictional source", null, subjectIsMinor: false,
                null, BaseTime.AddHours(3));
            s.ReviewContribution(familyA, branchA, s1.Id, moderator, true, true, BaseTime.AddHours(3).AddMinutes(1));
            unconsentedStoryId = s1.Id;

            var g1 = s.CreateGratitude(familyA, branchA, contributor, recipient, "Fictional private thanks.", BaseTime.AddHours(3));
            privateGratId = g1.Id;

            var f1 = s.SubmitFeedback(familyA, branchA, recipient, FeedbackTopic.Usability, FeedbackSeverity.Low,
                "Fictional submitted feedback.", BaseTime.AddHours(4));
            submittedFbId = f1.Id;
        }

        // Attacker flips subject_consent 0 -> 1 directly in SQLite on approved adult story
        RunRawSql(forgeCopy, "UPDATE collab_contributions SET subject_consent=1 WHERE id=$id;",
            ("$id", unconsentedStoryId.ToString("D")));
        // Attacker forges valid BranchMembers + consents + Approved + moderator on private gratitude
        RunRawSql(forgeCopy, """
            UPDATE collab_gratitudes
            SET visibility='BranchMembers', sender_consent=1, recipient_consent=1,
                moderation_status='Approved', moderator_id=$mod
            WHERE id=$id;
            """,
            ("$mod", moderator.ToString("D")), ("$id", privateGratId.ToString("D")));
        // Attacker forges valid Triaged + moderator on submitted feedback
        RunRawSql(forgeCopy, "UPDATE collab_feedback SET status='Triaged', moderator_id=$mod WHERE id=$id;",
            ("$mod", moderator.ToString("D")), ("$id", submittedFbId.ToString("D")));

        using (var s = new SqliteCollaborationStore(forgeCopy, key))
        {
            Expect<InvalidDataException>(() => s.ReadContribution(familyA, branchA, unconsentedStoryId, viewer, false, true, true),
                "forged subject_consent=1 fails AES-GCM AAD authentication");
            Expect<InvalidDataException>(() => s.ReadGratitude(familyA, branchA, privateGratId, viewer, true),
                "forged gratitude visibility/consent/moderation metadata fails AES-GCM AAD authentication");
            Expect<InvalidDataException>(() => s.ReadFeedbackForSubmitter(familyA, branchA, submittedFbId, recipient),
                "forged feedback moderation metadata fails AES-GCM AAD authentication");
        }

        // 4. Corrupt JSON and "null" JSON inside validly encrypted contribution payload -> InvalidDataException
        var jsonCopy = dbPath + ".tamper-json";
        File.Copy(dbPath, jsonCopy, overwrite: true);
        var aad = BuildStoryAad(familyA, branchA, storyId, contributor, subject, moderator);
        RunRawSql(jsonCopy, "UPDATE collab_contributions SET encrypted_payload=$b WHERE id=$id;",
            ("$b", EncryptWithKey(key, aad, "{not-valid-json")), ("$id", storyId.ToString("D")));
        using (var s = new SqliteCollaborationStore(jsonCopy, key))
            Expect<InvalidDataException>(() => s.ReadContribution(familyA, branchA, storyId, contributor, false, true, true),
                "corrupt JSON payload fails closed");

        RunRawSql(jsonCopy, "UPDATE collab_contributions SET encrypted_payload=$b WHERE id=$id;",
            ("$b", EncryptWithKey(key, aad, "null")), ("$id", storyId.ToString("D")));
        using (var s = new SqliteCollaborationStore(jsonCopy, key))
            Expect<InvalidDataException>(() => s.ReadContribution(familyA, branchA, storyId, contributor, false, true, true),
                "null JSON payload fails closed");

        // 5. Corrupt metadata columns (GUID, enum, flag, date, timestamp)
        var metaCopy = dbPath + ".tamper-meta";
        File.Copy(dbPath, metaCopy, overwrite: true);
        RunRawSql(metaCopy, "UPDATE collab_contributions SET contributor_id='not-a-guid' WHERE id=$id;", ("$id", storyId.ToString("D")));
        using (var s = new SqliteCollaborationStore(metaCopy, key))
            Expect<InvalidDataException>(() => s.ReadContribution(familyA, branchA, storyId, viewer, false, true, true), "corrupt guid fails closed");

        File.Copy(dbPath, metaCopy, overwrite: true);
        RunRawSql(metaCopy, "UPDATE collab_contributions SET kind='BogusKind' WHERE id=$id;", ("$id", storyId.ToString("D")));
        using (var s = new SqliteCollaborationStore(metaCopy, key))
            Expect<InvalidDataException>(() => s.ReadContribution(familyA, branchA, storyId, viewer, false, true, true), "corrupt enum fails closed");

        File.Copy(dbPath, metaCopy, overwrite: true);
        RunRawSql(metaCopy, "UPDATE collab_contributions SET subject_consent=2 WHERE id=$id;", ("$id", storyId.ToString("D")));
        using (var s = new SqliteCollaborationStore(metaCopy, key))
            Expect<InvalidDataException>(() => s.ReadContribution(familyA, branchA, storyId, viewer, false, true, true), "corrupt flag fails closed");

        File.Copy(dbPath, metaCopy, overwrite: true);
        RunRawSql(metaCopy, "UPDATE collab_contributions SET created_utc='not-a-timestamp' WHERE id=$id;", ("$id", storyId.ToString("D")));
        using (var s = new SqliteCollaborationStore(metaCopy, key))
            Expect<InvalidDataException>(() => s.ReadContribution(familyA, branchA, storyId, viewer, false, true, true), "corrupt timestamp fails closed");

        // 6. Missing key verifier on populated DB -> InvalidDataException
        var missingVerifierCopy = dbPath + ".missing-verifier";
        File.Copy(dbPath, missingVerifierCopy, overwrite: true);
        RunRawSql(missingVerifierCopy, "DELETE FROM collab_key_verifier;");
        Expect<InvalidDataException>(() => new SqliteCollaborationStore(missingVerifierCopy, key),
            "missing key verifier on populated DB fails closed");

        // 7. Wrong verifier plaintext encrypted with same key -> InvalidDataException
        var badVerifierCopy = dbPath + ".bad-verifier";
        File.Copy(dbPath, badVerifierCopy, overwrite: true);
        var verifierAad = Encoding.UTF8.GetBytes("collab.key-verifier.v1");
        RunRawSql(badVerifierCopy, "UPDATE collab_key_verifier SET envelope=$e WHERE id=1;",
            ("$e", EncryptWithKey(key, verifierAad, "wrong-verifier-value")));
        Expect<InvalidDataException>(() => new SqliteCollaborationStore(badVerifierCopy, key),
            "mismatched key verifier plaintext fails closed");
    }

    private static void AssertNoPlaintextInDatabase(string dbPath, string[] forbiddenSnippets)
    {
        var rawBytes = File.ReadAllBytes(dbPath);
        var rawText = Encoding.UTF8.GetString(rawBytes);
        foreach (var snippet in forbiddenSnippets)
            Check(!rawText.Contains(snippet, StringComparison.OrdinalIgnoreCase),
                $"sensitive plaintext found in SQLite file: {snippet}");
    }

    private static void FlipBlobByte(string dbPath, string table, Guid id, string column)
    {
        using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        con.Open();
        byte[] blob;
        using (var select = con.CreateCommand())
        {
            select.CommandText = $"SELECT {column} FROM {table} WHERE id=$id;";
            select.Parameters.AddWithValue("$id", id.ToString("D"));
            blob = (byte[])select.ExecuteScalar()!;
        }
        blob[^1] ^= 0xFF;
        using var update = con.CreateCommand();
        update.CommandText = $"UPDATE {table} SET {column}=$b WHERE id=$id;";
        update.Parameters.AddWithValue("$b", blob);
        update.Parameters.AddWithValue("$id", id.ToString("D"));
        update.ExecuteNonQuery();
    }

    private static void RunRawSql(string dbPath, string sql, params (string Name, object Value)[] parameters)
    {
        using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private static byte[] BuildStoryAad(Guid family, Guid branch, Guid id, Guid contributor, Guid subject, Guid moderator) =>
        Encoding.UTF8.GetBytes(string.Join('|',
            "collab.contribution.v1",
            family.ToString("D"),
            branch.ToString("D"),
            id.ToString("D"),
            contributor.ToString("D"),
            subject.ToString("D"),
            "Story",
            "PersonAndRecipient",
            "Approved",
            "1", "1", "0", "1",
            moderator.ToString("D"),
            BaseTime.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            BaseTime.AddMinutes(1).ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture)));

    private static byte[] EncryptWithKey(byte[] key, byte[] aad, string plaintext)
    {
        var clear = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[clear.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, clear, cipher, tag, aad);
        return [.. nonce, .. tag, .. cipher];
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Expect<TException>(Action action, string reason) where TException : Exception
    {
        var caught = false;
        try { action(); }
        catch (TException) { caught = true; }
        Check(caught, reason);
    }
}
