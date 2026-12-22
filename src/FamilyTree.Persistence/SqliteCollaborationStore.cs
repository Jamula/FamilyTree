using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FamilyTree.Domain;
using Microsoft.Data.Sqlite;

namespace FamilyTree.Persistence;

/// <summary>
/// Isolated, encrypted SQLite persistence for synthetic-verified collaboration
/// workflows: sourced member contributions, recipient-private gratitude, and
/// rate-limited private feedback with PII-stripped escalation drafts.
/// Sensitive payloads are AES-256-GCM authenticated with row-bound AAD so wrong
/// keys, bit-flips, truncation, or cross-family/branch row swaps fail closed.
/// </summary>
public sealed class SqliteCollaborationStore : IDisposable
{
    private const string KeyVerifierValue = "familytree-collab-key-v1";
    private const string ContributionPurpose = "collab.contribution.v1";
    private const string GratitudePurpose = "collab.gratitude.v1";
    private const string FeedbackPurpose = "collab.feedback.v1";
    private const string KeyVerifierPurpose = "collab.key-verifier.v1";
    private static readonly byte[] DuplicateTokenKeyInfo =
        "familytree.collab.feedback-dup-token.v1"u8.ToArray();
    private static readonly TimeSpan MaxRateEventRetention = TimeSpan.FromHours(24);

    private sealed record EncryptedContributionEnvelope(
        string PrivateDetails,
        string SourceCitation,
        SourcedMediaDescriptor? Media,
        DateOnly? OccurredOn);

    private readonly string _path;
    private readonly byte[] _key;
    private readonly byte[] _dupTokenKey;
    private bool _disposed;

    public SqliteCollaborationStore(string absolutePath, byte[] encryptionKey)
    {
        if (string.IsNullOrWhiteSpace(absolutePath) || !Path.IsPathFullyQualified(absolutePath))
            throw new ArgumentException("Absolute database path required.", nameof(absolutePath));
        ArgumentNullException.ThrowIfNull(encryptionKey);
        if (encryptionKey.Length != 32)
            throw new ArgumentException("A 256-bit encryption key is required.", nameof(encryptionKey));

        _path = Path.GetFullPath(absolutePath);
        _key = (byte[])encryptionKey.Clone();
        _dupTokenKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, 32, info: DuplicateTokenKeyInfo);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        try
        {
            using var con = Open();
            using var tx = con.BeginTransaction(deferred: false);
            Exec(con, tx, """
            CREATE TABLE IF NOT EXISTS collab_key_verifier (
                id INTEGER PRIMARY KEY CHECK(id=1),
                envelope BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS collab_contributions (
                id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                contributor_id TEXT NOT NULL,
                subject_person_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                visibility TEXT NOT NULL,
                status TEXT NOT NULL,
                subject_is_minor INTEGER NOT NULL,
                subject_consent INTEGER NOT NULL,
                media_owner_consent INTEGER NOT NULL,
                guardian_consent INTEGER NOT NULL,
                media_scan TEXT NOT NULL DEFAULT 'Unscanned',
                moderator_id TEXT NULL,
                created_utc TEXT NOT NULL,
                reviewed_utc TEXT NULL,
                encrypted_payload BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS collab_gratitudes (
                id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                sender_id TEXT NOT NULL,
                recipient_id TEXT NOT NULL,
                visibility TEXT NOT NULL,
                sender_consent INTEGER NOT NULL,
                recipient_consent INTEGER NOT NULL,
                moderation_status TEXT NOT NULL,
                moderator_id TEXT NULL,
                created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL,
                encrypted_message BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS collab_feedback (
                id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                submitter_id TEXT NOT NULL,
                topic TEXT NOT NULL,
                severity TEXT NOT NULL,
                status TEXT NOT NULL,
                moderator_id TEXT NULL,
                created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL,
                encrypted_details BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS collab_feedback_rate_events (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                family_id TEXT NOT NULL,
                submitter_id TEXT NOT NULL,
                content_hash TEXT NOT NULL,
                submitted_unix_ms INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_collab_rate_submitted
                ON collab_feedback_rate_events(submitted_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_collab_rate_submitter_ts
                ON collab_feedback_rate_events(submitter_id, submitted_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_collab_rate_family_ts
                ON collab_feedback_rate_events(family_id, submitted_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_collab_rate_submitter_hash_ts
                ON collab_feedback_rate_events(submitter_id, content_hash, submitted_unix_ms);
            CREATE TABLE IF NOT EXISTS collab_audit (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                subject_id TEXT NOT NULL,
                actor_id TEXT NOT NULL,
                action TEXT NOT NULL,
                created_utc TEXT NOT NULL
            );
            """);
            EnsureMediaScanColumn(con, tx);
            VerifyDatabaseKey(con, tx);
            tx.Commit();
        }
        catch
        {
            CryptographicOperations.ZeroMemory(_key);
            CryptographicOperations.ZeroMemory(_dupTokenKey);
            throw;
        }
    }

    public SourcedContribution SubmitContribution(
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
        var contribution = SourcedContribution.Submit(
            familyId, branchId, contributorPrincipalId, subjectPersonId,
            kind, privateDetails, sourceCitation, media, subjectIsMinor, occurredOn, createdUtc);
        var encrypted = EncryptContribution(contribution);

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        Exec(con, tx, """
            INSERT INTO collab_contributions (
                id, family_id, branch_id, contributor_id, subject_person_id,
                kind, visibility, status,
                subject_is_minor, subject_consent, media_owner_consent, guardian_consent,
                media_scan, moderator_id, created_utc, reviewed_utc, encrypted_payload)
            VALUES (
                $id, $family, $branch, $contributor, $subject,
                $kind, $visibility, $status,
                $minor, 0, 0, 0, 'Unscanned',
                NULL, $created, NULL, $payload);
            """,
            ("$id", contribution.Id.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")),
            ("$contributor", contributorPrincipalId.ToString("D")),
            ("$subject", subjectPersonId.ToString("D")),
            ("$kind", kind.ToString()),
            ("$visibility", contribution.Visibility.ToString()),
            ("$status", contribution.Status.ToString()),
            ("$minor", subjectIsMinor ? 1 : 0),
            ("$created", FormatUtc(createdUtc)),
            ("$payload", encrypted));
        Audit(con, tx, familyId, branchId, contribution.Id, contributorPrincipalId, "contribution-submitted", createdUtc);
        tx.Commit();
        return contribution;
    }

    public SourcedContribution ReviewContribution(
        Guid familyId,
        Guid branchId,
        Guid contributionId,
        Guid moderatorId,
        bool canModerate,
        bool approve,
        DateTimeOffset reviewedUtc)
    {
        RequireIds(familyId, branchId, contributionId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var existing = LoadContributionRow(con, tx, familyId, branchId, contributionId);
        var reviewed = existing.Review(moderatorId, familyId, branchId, canModerate, approve, reviewedUtc);
        var reencrypted = EncryptContribution(reviewed);

        Exec(con, tx, """
            UPDATE collab_contributions
            SET status=$status, moderator_id=$mod, reviewed_utc=$reviewed, encrypted_payload=$payload
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$status", reviewed.Status.ToString()),
            ("$mod", moderatorId.ToString("D")),
            ("$reviewed", FormatUtc(reviewedUtc)),
            ("$payload", reencrypted),
            ("$id", contributionId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        Audit(con, tx, familyId, branchId, contributionId, moderatorId,
            approve ? "contribution-approved" : "contribution-rejected", reviewedUtc);
        tx.Commit();
        return reviewed;
    }

    public SourcedContribution UpdateContributionConsent(
        Guid familyId,
        Guid branchId,
        Guid contributionId,
        Guid actorId,
        bool isAuthorizedConsentAuthority,
        bool subjectConsentVerified,
        bool mediaOwnerConsentVerified,
        bool guardianConsentVerified,
        DateTimeOffset updatedUtc)
    {
        RequireIds(familyId, branchId, contributionId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var existing = LoadContributionRow(con, tx, familyId, branchId, contributionId);
        var updated = existing.UpdateConsent(
            actorId, familyId, branchId, isAuthorizedConsentAuthority,
            subjectConsentVerified, mediaOwnerConsentVerified, guardianConsentVerified);
        var reencrypted = EncryptContribution(updated);

        Exec(con, tx, """
            UPDATE collab_contributions
            SET subject_consent=$sub, media_owner_consent=$media, guardian_consent=$guard,
                encrypted_payload=$payload
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$sub", subjectConsentVerified ? 1 : 0),
            ("$media", mediaOwnerConsentVerified ? 1 : 0),
            ("$guard", guardianConsentVerified ? 1 : 0),
            ("$payload", reencrypted),
            ("$id", contributionId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        Audit(con, tx, familyId, branchId, contributionId, actorId, "contribution-consent-updated", updatedUtc);
        tx.Commit();
        return updated;
    }

    public SourcedContribution RevokeContribution(
        Guid familyId,
        Guid branchId,
        Guid contributionId,
        Guid actorId,
        bool canModerate,
        DateTimeOffset revokedUtc)
    {
        RequireIds(familyId, branchId, contributionId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var existing = LoadContributionRow(con, tx, familyId, branchId, contributionId);
        var revoked = existing.Revoke(actorId, familyId, branchId, canModerate, revokedUtc);
        var reencrypted = EncryptContribution(revoked);

        Exec(con, tx, """
            UPDATE collab_contributions
            SET visibility=$vis, status=$status,
                subject_consent=0, media_owner_consent=0, guardian_consent=0,
                media_scan='Unscanned',
                moderator_id=$mod, reviewed_utc=$revoked, encrypted_payload=$payload
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$vis", revoked.Visibility.ToString()),
            ("$status", revoked.Status.ToString()),
            ("$mod", (object?)revoked.ModeratorPrincipalId?.ToString("D") ?? DBNull.Value),
            ("$revoked", FormatUtc(revokedUtc)),
            ("$payload", reencrypted),
            ("$id", contributionId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        Audit(con, tx, familyId, branchId, contributionId, actorId, "contribution-revoked", revokedUtc);
        tx.Commit();
        return revoked;
    }

    public SourcedContribution RecordContributionMediaScan(
        Guid familyId,
        Guid branchId,
        Guid contributionId,
        Guid scannerId,
        bool isTrustedScanAuthority,
        MediaScanVerdict verdict,
        DateTimeOffset recordedUtc)
    {
        RequireIds(familyId, branchId, contributionId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var existing = LoadContributionRow(con, tx, familyId, branchId, contributionId);
        var scanned = existing.RecordMediaScan(
            scannerId, familyId, branchId, isTrustedScanAuthority, verdict);
        var reencrypted = EncryptContribution(scanned);

        Exec(con, tx, """
            UPDATE collab_contributions
            SET media_scan=$scan, encrypted_payload=$payload
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$scan", scanned.Consent.MediaScan.ToString()),
            ("$payload", reencrypted),
            ("$id", contributionId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        Audit(con, tx, familyId, branchId, contributionId, scannerId,
            scanned.Consent.MediaScan == MediaScanVerdict.Clean
                ? "contribution-media-scan-clean"
                : "contribution-media-scan-rejected",
            recordedUtc);
        tx.Commit();
        return scanned;
    }

    public (SourcedContribution Metadata, SourcedContributionPayload Payload) ReadContribution(
        Guid familyId,
        Guid branchId,
        Guid contributionId,
        Guid viewerId,
        bool isModerator,
        bool viewerHasBranchPermission,
        bool viewerHasFieldPermission)
    {
        RequireIds(familyId, branchId, contributionId, viewerId);
        using var con = Open();
        using var tx = con.BeginTransaction();
        var contribution = LoadContributionRow(con, tx, familyId, branchId, contributionId);
        var payload = contribution.RevealPayload(
            viewerId, familyId, branchId, isModerator, viewerHasBranchPermission, viewerHasFieldPermission);
        tx.Commit();
        return (contribution, payload);
    }

    public IReadOnlyList<(SourcedContribution Metadata, SourcedContributionPayload Payload)> ListVisibleContributions(
        Guid familyId,
        Guid branchId,
        Guid viewerId,
        bool isModerator,
        bool viewerHasBranchPermission,
        bool viewerHasFieldPermission)
    {
        RequireIds(familyId, branchId, viewerId);
        using var con = Open();
        using var tx = con.BeginTransaction();
        var results = new List<(SourcedContribution, SourcedContributionPayload)>();
        using (var cmd = Cmd(con, tx, """
            SELECT id, family_id, branch_id, contributor_id, subject_person_id,
                   kind, visibility, status,
                   subject_is_minor, subject_consent, media_owner_consent, guardian_consent,
                   media_scan, moderator_id, created_utc, reviewed_utc, encrypted_payload
            FROM collab_contributions
            WHERE family_id=$family AND branch_id=$branch
            ORDER BY created_utc, id;
            """,
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D"))))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var entry = ReadContributionFromReader(reader, familyId, branchId);
                if (entry.CanView(viewerId, familyId, branchId, isModerator,
                    viewerHasBranchPermission, viewerHasFieldPermission))
                {
                    results.Add((entry, entry.RevealPayload(
                        viewerId, familyId, branchId, isModerator,
                        viewerHasBranchPermission, viewerHasFieldPermission)));
                }
            }
        }

        tx.Commit();
        return results;
    }

    public GratitudeWorkflowEntry CreateGratitude(
        Guid familyId,
        Guid branchId,
        Guid senderPrincipalId,
        Guid recipientPrincipalId,
        string? message,
        DateTimeOffset createdUtc)
    {
        var entry = GratitudeWorkflowEntry.Create(
            familyId, branchId, senderPrincipalId, recipientPrincipalId, message, createdUtc);
        var encrypted = EncryptText(BuildGratitudeAad(entry),
            entry.RevealMessage(senderPrincipalId, familyId, branchId, viewerHasBranchPermission: false));

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        Exec(con, tx, """
            INSERT INTO collab_gratitudes (
                id, family_id, branch_id, sender_id, recipient_id,
                visibility, sender_consent, recipient_consent, moderation_status,
                moderator_id, created_utc, updated_utc, encrypted_message)
            VALUES (
                $id, $family, $branch, $sender, $recipient,
                $vis, 0, 0, $modStatus,
                NULL, $created, $created, $msg);
            """,
            ("$id", entry.Id.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")),
            ("$sender", senderPrincipalId.ToString("D")),
            ("$recipient", recipientPrincipalId.ToString("D")),
            ("$vis", entry.Visibility.ToString()),
            ("$modStatus", entry.ModerationStatus.ToString()),
            ("$created", FormatUtc(createdUtc)),
            ("$msg", encrypted));
        Audit(con, tx, familyId, branchId, entry.Id, senderPrincipalId, "gratitude-created", createdUtc);
        tx.Commit();
        return entry;
    }

    public GratitudeWorkflowEntry GrantGratitudeConsent(
        Guid familyId,
        Guid branchId,
        Guid gratitudeId,
        Guid actorId,
        bool requestBroaderDisplay,
        DateTimeOffset updatedUtc)
    {
        RequireIds(familyId, branchId, gratitudeId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var existing = LoadGratitudeRow(con, tx, familyId, branchId, gratitudeId);
        var updated = existing.GrantConsent(actorId, familyId, branchId, requestBroaderDisplay, updatedUtc);
        var reencrypted = EncryptText(BuildGratitudeAad(updated),
            updated.RevealMessage(updated.SenderPrincipalId, familyId, branchId, viewerHasBranchPermission: false));

        Exec(con, tx, """
            UPDATE collab_gratitudes
            SET visibility=$vis, sender_consent=$sc, recipient_consent=$rc,
                moderation_status=$ms, moderator_id=$mod, updated_utc=$updated,
                encrypted_message=$msg
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$vis", updated.Visibility.ToString()),
            ("$sc", updated.SenderConsentGranted ? 1 : 0),
            ("$rc", updated.RecipientConsentGranted ? 1 : 0),
            ("$ms", updated.ModerationStatus.ToString()),
            ("$mod", (object?)updated.ModeratorPrincipalId?.ToString("D") ?? DBNull.Value),
            ("$updated", FormatUtc(updatedUtc)),
            ("$msg", reencrypted),
            ("$id", gratitudeId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        Audit(con, tx, familyId, branchId, gratitudeId, actorId, "gratitude-consent-granted", updatedUtc);
        tx.Commit();
        return updated;
    }

    public GratitudeWorkflowEntry ModerateGratitudeDisplay(
        Guid familyId,
        Guid branchId,
        Guid gratitudeId,
        Guid moderatorId,
        bool canModerate,
        bool approve,
        DateTimeOffset reviewedUtc)
    {
        RequireIds(familyId, branchId, gratitudeId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var existing = LoadGratitudeRow(con, tx, familyId, branchId, gratitudeId);
        var updated = existing.ModerateDisplay(moderatorId, familyId, branchId, canModerate, approve, reviewedUtc);
        var reencrypted = EncryptText(BuildGratitudeAad(updated),
            updated.RevealMessage(updated.SenderPrincipalId, familyId, branchId, viewerHasBranchPermission: false));

        Exec(con, tx, """
            UPDATE collab_gratitudes
            SET visibility=$vis, moderation_status=$ms, moderator_id=$mod, updated_utc=$updated,
                encrypted_message=$msg
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$vis", updated.Visibility.ToString()),
            ("$ms", updated.ModerationStatus.ToString()),
            ("$mod", moderatorId.ToString("D")),
            ("$updated", FormatUtc(reviewedUtc)),
            ("$msg", reencrypted),
            ("$id", gratitudeId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        Audit(con, tx, familyId, branchId, gratitudeId, moderatorId,
            approve ? "gratitude-display-approved" : "gratitude-display-rejected", reviewedUtc);
        tx.Commit();
        return updated;
    }

    public GratitudeWorkflowEntry RevokeGratitudeDisplay(
        Guid familyId,
        Guid branchId,
        Guid gratitudeId,
        Guid actorId,
        bool canModerate,
        DateTimeOffset revokedUtc)
    {
        RequireIds(familyId, branchId, gratitudeId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var existing = LoadGratitudeRow(con, tx, familyId, branchId, gratitudeId);
        var updated = existing.RevokeDisplay(actorId, familyId, branchId, canModerate, revokedUtc);
        var reencrypted = EncryptText(BuildGratitudeAad(updated),
            updated.RevealMessage(updated.SenderPrincipalId, familyId, branchId, viewerHasBranchPermission: false));

        Exec(con, tx, """
            UPDATE collab_gratitudes
            SET visibility=$vis, sender_consent=$sc, recipient_consent=$rc,
                moderation_status=$ms, moderator_id=$mod, updated_utc=$updated,
                encrypted_message=$msg
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$vis", updated.Visibility.ToString()),
            ("$sc", updated.SenderConsentGranted ? 1 : 0),
            ("$rc", updated.RecipientConsentGranted ? 1 : 0),
            ("$ms", updated.ModerationStatus.ToString()),
            ("$mod", (object?)updated.ModeratorPrincipalId?.ToString("D") ?? DBNull.Value),
            ("$updated", FormatUtc(revokedUtc)),
            ("$msg", reencrypted),
            ("$id", gratitudeId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        Audit(con, tx, familyId, branchId, gratitudeId, actorId, "gratitude-display-revoked", revokedUtc);
        tx.Commit();
        return updated;
    }

    public (GratitudeWorkflowEntry Metadata, string Message) ReadGratitude(
        Guid familyId,
        Guid branchId,
        Guid gratitudeId,
        Guid viewerId,
        bool viewerHasBranchPermission)
    {
        RequireIds(familyId, branchId, gratitudeId, viewerId);
        using var con = Open();
        using var tx = con.BeginTransaction();
        var entry = LoadGratitudeRow(con, tx, familyId, branchId, gratitudeId);
        var message = entry.RevealMessage(viewerId, familyId, branchId, viewerHasBranchPermission);
        tx.Commit();
        return (entry, message);
    }

    public (GratitudeWorkflowEntry Metadata, string Message) ReadGratitudeForModeration(
        Guid familyId,
        Guid branchId,
        Guid gratitudeId,
        Guid moderatorId,
        bool canModerate)
    {
        RequireIds(familyId, branchId, gratitudeId, moderatorId);
        using var con = Open();
        using var tx = con.BeginTransaction();
        var entry = LoadGratitudeRow(con, tx, familyId, branchId, gratitudeId);
        var message = entry.RevealForModeration(moderatorId, familyId, branchId, canModerate);
        tx.Commit();
        return (entry, message);
    }

    public CollaborationFeedbackEntry SubmitFeedback(
        Guid familyId,
        Guid branchId,
        Guid submitterPrincipalId,
        FeedbackTopic topic,
        FeedbackSeverity severity,
        string? privateDetails,
        DateTimeOffset submittedUtc,
        FeedbackAbusePolicy? policy = null)
    {
        var effectivePolicy = policy ?? FeedbackAbusePolicy.Default;
        effectivePolicy.Validate();
        var entry = CollaborationFeedbackEntry.Submit(
            familyId, branchId, submitterPrincipalId, topic, severity, privateDetails, submittedUtc);
        var plaintext = entry.RevealToTrustedSubmitter(submitterPrincipalId, familyId, branchId);
        var contentToken = ComputeKeyedDuplicateToken(plaintext);
        var encrypted = EncryptText(BuildFeedbackAad(entry), plaintext);

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        EnforceDurableRateLimit(con, tx, familyId, submitterPrincipalId, contentToken, submittedUtc, effectivePolicy);

        Exec(con, tx, """
            INSERT INTO collab_feedback (
                id, family_id, branch_id, submitter_id, topic, severity,
                status, moderator_id, created_utc, updated_utc, encrypted_details)
            VALUES (
                $id, $family, $branch, $submitter, $topic, $severity,
                $status, NULL, $created, $created, $details);
            """,
            ("$id", entry.Id.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")),
            ("$submitter", submitterPrincipalId.ToString("D")),
            ("$topic", topic.ToString()),
            ("$severity", severity.ToString()),
            ("$status", entry.Status.ToString()),
            ("$created", FormatUtc(submittedUtc)),
            ("$details", encrypted));
        Exec(con, tx, """
            INSERT INTO collab_feedback_rate_events (family_id, submitter_id, content_hash, submitted_unix_ms)
            VALUES ($family, $submitter, $hash, $ts);
            """,
            ("$family", familyId.ToString("D")),
            ("$submitter", submitterPrincipalId.ToString("D")),
            ("$hash", contentToken),
            ("$ts", submittedUtc.ToUnixTimeMilliseconds()));
        Audit(con, tx, familyId, branchId, entry.Id, submitterPrincipalId, "feedback-submitted", submittedUtc);
        tx.Commit();
        return entry;
    }

    public CollaborationFeedbackEntry TriageFeedback(
        Guid familyId,
        Guid branchId,
        Guid feedbackId,
        Guid moderatorId,
        bool canModerate,
        FeedbackWorkflowStatus nextStatus,
        DateTimeOffset triagedUtc)
    {
        RequireIds(familyId, branchId, feedbackId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var existing = LoadFeedbackRow(con, tx, familyId, branchId, feedbackId);
        var updated = existing.Triage(moderatorId, familyId, branchId, canModerate, nextStatus, triagedUtc);
        var reencrypted = EncryptText(BuildFeedbackAad(updated),
            updated.RevealToTrustedSubmitter(updated.SubmitterPrincipalId, familyId, branchId));

        Exec(con, tx, """
            UPDATE collab_feedback
            SET status=$status, moderator_id=$mod, updated_utc=$updated, encrypted_details=$details
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$status", updated.Status.ToString()),
            ("$mod", moderatorId.ToString("D")),
            ("$updated", FormatUtc(triagedUtc)),
            ("$details", reencrypted),
            ("$id", feedbackId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        Audit(con, tx, familyId, branchId, feedbackId, moderatorId,
            $"feedback-{nextStatus.ToString().ToLowerInvariant()}", triagedUtc);
        tx.Commit();
        return updated;
    }

    public (CollaborationFeedbackEntry Metadata, PublicFeedbackEscalationPayload Payload) PreparePublicFeedbackEscalation(
        Guid familyId,
        Guid branchId,
        Guid feedbackId,
        Guid moderatorId,
        bool canModerate,
        bool submitterConsented,
        string? internalSummaryNote,
        IReadOnlyCollection<string>? forbiddenTerms,
        DateTimeOffset escalatedUtc)
    {
        RequireIds(familyId, branchId, feedbackId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var existing = LoadFeedbackRow(con, tx, familyId, branchId, feedbackId);
        var (updated, payload) = existing.PreparePublicEscalation(
            moderatorId, familyId, branchId, canModerate, submitterConsented,
            internalSummaryNote, forbiddenTerms, escalatedUtc);
        var reencrypted = EncryptText(BuildFeedbackAad(updated),
            updated.RevealToTrustedSubmitter(updated.SubmitterPrincipalId, familyId, branchId));

        Exec(con, tx, """
            UPDATE collab_feedback
            SET status=$status, moderator_id=$mod, updated_utc=$updated, encrypted_details=$details
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$status", updated.Status.ToString()),
            ("$mod", moderatorId.ToString("D")),
            ("$updated", FormatUtc(escalatedUtc)),
            ("$details", reencrypted),
            ("$id", feedbackId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        Audit(con, tx, familyId, branchId, feedbackId, moderatorId, "feedback-escalated-draft", escalatedUtc);
        tx.Commit();
        return (updated, payload);
    }

    public (CollaborationFeedbackEntry Metadata, string PrivateDetails) ReadFeedbackForSubmitter(
        Guid familyId,
        Guid branchId,
        Guid feedbackId,
        Guid verifiedSubmitterId)
    {
        RequireIds(familyId, branchId, feedbackId, verifiedSubmitterId);
        using var con = Open();
        using var tx = con.BeginTransaction();
        var entry = LoadFeedbackRow(con, tx, familyId, branchId, feedbackId);
        var details = entry.RevealToTrustedSubmitter(verifiedSubmitterId, familyId, branchId);
        tx.Commit();
        return (entry, details);
    }

    public (CollaborationFeedbackEntry Metadata, string PrivateDetails) ReadFeedbackForModeration(
        Guid familyId,
        Guid branchId,
        Guid feedbackId,
        Guid moderatorId,
        bool canModerate)
    {
        RequireIds(familyId, branchId, feedbackId, moderatorId);
        using var con = Open();
        using var tx = con.BeginTransaction();
        var entry = LoadFeedbackRow(con, tx, familyId, branchId, feedbackId);
        var details = entry.RevealForModeration(moderatorId, familyId, branchId, canModerate);
        tx.Commit();
        return (entry, details);
    }

    public long CountAuditEntries(Guid familyId, Guid branchId, Guid moderatorId, bool canModerate)
    {
        RequireIds(familyId, branchId, moderatorId);
        if (!canModerate)
            throw new UnauthorizedAccessException("Audit read denied.");
        using var con = Open();
        using var tx = con.BeginTransaction();
        var count = Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM collab_audit
            WHERE family_id=$family AND branch_id=$branch;
            """,
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        tx.Commit();
        return count;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_key);
        CryptographicOperations.ZeroMemory(_dupTokenKey);
    }

    private byte[] EncryptContribution(SourcedContribution contribution)
    {
        var payload = contribution.RevealPayload(
            contribution.ContributorPrincipalId, contribution.FamilyId, contribution.BranchId,
            isModerator: false, viewerHasBranchPermission: false, viewerHasFieldPermission: false);
        var envelope = new EncryptedContributionEnvelope(
            payload.PrivateDetails, payload.SourceCitation, payload.Media, payload.OccurredOn);
        return EncryptJson(BuildContributionAad(contribution), envelope);
    }

    private string ComputeKeyedDuplicateToken(string plaintext)
    {
        var normalized = Encoding.UTF8.GetBytes(FeedbackPiiSanitizer.NormalizeForToken(plaintext));
        try
        {
            return Convert.ToHexStringLower(HMACSHA256.HashData(_dupTokenKey, normalized));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(normalized);
        }
    }

    private void EnforceDurableRateLimit(
        SqliteConnection con,
        SqliteTransaction tx,
        Guid familyId,
        Guid submitterId,
        string contentToken,
        DateTimeOffset nowUtc,
        FeedbackAbusePolicy policy)
    {
        var nowMs = nowUtc.ToUnixTimeMilliseconds();
        var windowCutoffMs = (nowUtc - policy.EffectiveWindow).ToUnixTimeMilliseconds();
        var dupCutoffMs = (nowUtc - policy.EffectiveDuplicateWindow).ToUnixTimeMilliseconds();
        var activeCutoffMs = Math.Min(windowCutoffMs, dupCutoffMs);
        var retentionCutoffMs = (nowUtc - MaxRateEventRetention).ToUnixTimeMilliseconds();

        // Retain events across the full maximum 24-hour policy horizon so a caller
        // with a shorter window cannot purge another family's still-active events.
        Exec(con, tx, "DELETE FROM collab_feedback_rate_events WHERE submitted_unix_ms <= $retain;",
            ("$retain", retentionCutoffMs));

        var familyStr = familyId.ToString("D");
        var submitterStr = submitterId.ToString("D");

        var familyTracked = Scalar<long>(con, tx,
            "SELECT COUNT(DISTINCT family_id) FROM collab_feedback_rate_events WHERE submitted_unix_ms > $cut AND family_id != $f;",
            ("$cut", windowCutoffMs), ("$f", familyStr));
        if (familyTracked >= policy.MaxTrackedFamilies)
            throw new FeedbackRateLimitException("Feedback capacity temporarily reached.");

        var principalTracked = Scalar<long>(con, tx,
            "SELECT COUNT(DISTINCT submitter_id) FROM collab_feedback_rate_events WHERE submitted_unix_ms > $active AND submitter_id != $s;",
            ("$active", activeCutoffMs), ("$s", submitterStr));
        if (principalTracked >= policy.MaxTrackedPrincipals)
            throw new FeedbackRateLimitException("Feedback capacity temporarily reached.");

        using (var latestCmd = Cmd(con, tx,
            "SELECT MAX(submitted_unix_ms) FROM collab_feedback_rate_events WHERE submitter_id=$s;",
            ("$s", submitterStr)))
        {
            var latestObj = latestCmd.ExecuteScalar();
            if (latestObj is long latestMs &&
                nowMs - latestMs < (long)policy.EffectiveCooldown.TotalMilliseconds)
                throw new FeedbackRateLimitException("Feedback cooldown active.");
        }

        var principalCount = Scalar<long>(con, tx,
            "SELECT COUNT(*) FROM collab_feedback_rate_events WHERE submitter_id=$s AND submitted_unix_ms > $cut;",
            ("$s", submitterStr), ("$cut", windowCutoffMs));
        if (principalCount >= policy.MaxSubmissionsPerPrincipalPerWindow)
            throw new FeedbackRateLimitException("Per-member feedback rate limit exceeded.");

        var familyCount = Scalar<long>(con, tx,
            "SELECT COUNT(*) FROM collab_feedback_rate_events WHERE family_id=$f AND submitted_unix_ms > $cut;",
            ("$f", familyStr), ("$cut", windowCutoffMs));
        if (familyCount >= policy.MaxSubmissionsPerFamilyPerWindow)
            throw new FeedbackRateLimitException("Per-family feedback rate limit exceeded.");

        if (policy.EffectiveDuplicateWindow > TimeSpan.Zero)
        {
            var dupCount = Scalar<long>(con, tx, """
                SELECT COUNT(*) FROM collab_feedback_rate_events
                WHERE submitter_id=$s AND content_hash=$hash AND submitted_unix_ms > $cut;
                """,
                ("$s", submitterStr), ("$hash", contentToken), ("$cut", dupCutoffMs));
            if (dupCount > 0)
                throw new FeedbackRateLimitException("Duplicate feedback submission blocked.");
        }
    }

    private SourcedContribution LoadContributionRow(
        SqliteConnection con, SqliteTransaction tx, Guid familyId, Guid branchId, Guid contributionId)
    {
        using var cmd = Cmd(con, tx, """
            SELECT id, family_id, branch_id, contributor_id, subject_person_id,
                   kind, visibility, status,
                   subject_is_minor, subject_consent, media_owner_consent, guardian_consent,
                   media_scan, moderator_id, created_utc, reviewed_utc, encrypted_payload
            FROM collab_contributions
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$id", contributionId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new UnauthorizedAccessException("Contribution unavailable.");
        return ReadContributionFromReader(reader, familyId, branchId);
    }

    private SourcedContribution ReadContributionFromReader(
        SqliteDataReader reader, Guid familyId, Guid branchId)
    {
        var id = ParseGuid(reader.GetString(0), "contribution id");
        var contributorId = ParseGuid(reader.GetString(3), "contributor id");
        var subjectId = ParseGuid(reader.GetString(4), "subject id");
        var kind = ParseEnum<MemberContributionKind>(reader.GetString(5), "contribution kind");
        var visibility = ParseEnum<Visibility>(reader.GetString(6), "visibility");
        var status = ParseEnum<CollaborationContributionStatus>(reader.GetString(7), "status");
        var consent = new ContributionConsentState(
            ParseFlag(reader.GetInt64(8)),
            ParseFlag(reader.GetInt64(9)),
            ParseFlag(reader.GetInt64(10)),
            ParseFlag(reader.GetInt64(11)),
            ParseEnum<MediaScanVerdict>(reader.GetString(12), "media scan"));
        Guid? moderatorId = reader.IsDBNull(13) ? null : ParseGuid(reader.GetString(13), "moderator id");
        var createdUtc = ParseUtc(reader.GetString(14));
        DateTimeOffset? reviewedUtc = reader.IsDBNull(15) ? null : ParseUtc(reader.GetString(15));
        var blob = reader.GetFieldValue<byte[]>(16);
        var aad = BuildContributionAad(
            familyId, branchId, id, contributorId, subjectId,
            kind, visibility, status, consent, moderatorId, createdUtc, reviewedUtc);
        var envelope = DecryptJson<EncryptedContributionEnvelope>(aad, blob);

        return SourcedContribution.Rehydrate(
            id, familyId, branchId, contributorId, subjectId,
            kind, visibility, status, envelope.OccurredOn, consent, moderatorId,
            createdUtc, reviewedUtc,
            envelope.PrivateDetails, envelope.SourceCitation, envelope.Media);
    }

    private GratitudeWorkflowEntry LoadGratitudeRow(
        SqliteConnection con, SqliteTransaction tx, Guid familyId, Guid branchId, Guid gratitudeId)
    {
        using var cmd = Cmd(con, tx, """
            SELECT id, family_id, branch_id, sender_id, recipient_id,
                   visibility, sender_consent, recipient_consent, moderation_status,
                   moderator_id, created_utc, updated_utc, encrypted_message
            FROM collab_gratitudes
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$id", gratitudeId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new UnauthorizedAccessException("Gratitude unavailable.");

        var id = ParseGuid(reader.GetString(0), "gratitude id");
        var senderId = ParseGuid(reader.GetString(3), "sender id");
        var recipientId = ParseGuid(reader.GetString(4), "recipient id");
        var visibility = ParseEnum<Visibility>(reader.GetString(5), "visibility");
        var senderConsent = ParseFlag(reader.GetInt64(6));
        var recipientConsent = ParseFlag(reader.GetInt64(7));
        var modStatus = ParseEnum<GratitudeModerationStatus>(reader.GetString(8), "moderation status");
        Guid? moderatorId = reader.IsDBNull(9) ? null : ParseGuid(reader.GetString(9), "moderator id");
        var createdUtc = ParseUtc(reader.GetString(10));
        var updatedUtc = ParseUtc(reader.GetString(11));
        var aad = BuildGratitudeAad(
            familyId, branchId, id, senderId, recipientId,
            visibility, senderConsent, recipientConsent, modStatus,
            moderatorId, createdUtc, updatedUtc);
        var message = DecryptText(aad, reader.GetFieldValue<byte[]>(12));

        return GratitudeWorkflowEntry.Rehydrate(
            id, familyId, branchId, senderId, recipientId,
            visibility, senderConsent, recipientConsent, modStatus,
            moderatorId, createdUtc, updatedUtc, message);
    }

    private CollaborationFeedbackEntry LoadFeedbackRow(
        SqliteConnection con, SqliteTransaction tx, Guid familyId, Guid branchId, Guid feedbackId)
    {
        using var cmd = Cmd(con, tx, """
            SELECT id, family_id, branch_id, submitter_id, topic, severity,
                   status, moderator_id, created_utc, updated_utc, encrypted_details
            FROM collab_feedback
            WHERE id=$id AND family_id=$family AND branch_id=$branch;
            """,
            ("$id", feedbackId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new UnauthorizedAccessException("Feedback unavailable.");

        var id = ParseGuid(reader.GetString(0), "feedback id");
        var submitterId = ParseGuid(reader.GetString(3), "submitter id");
        var topic = ParseEnum<FeedbackTopic>(reader.GetString(4), "topic");
        var severity = ParseEnum<FeedbackSeverity>(reader.GetString(5), "severity");
        var status = ParseEnum<FeedbackWorkflowStatus>(reader.GetString(6), "status");
        Guid? moderatorId = reader.IsDBNull(7) ? null : ParseGuid(reader.GetString(7), "moderator id");
        var createdUtc = ParseUtc(reader.GetString(8));
        var updatedUtc = ParseUtc(reader.GetString(9));
        var aad = BuildFeedbackAad(
            familyId, branchId, id, submitterId, topic, severity, status,
            moderatorId, createdUtc, updatedUtc);
        var details = DecryptText(aad, reader.GetFieldValue<byte[]>(10));

        return CollaborationFeedbackEntry.Rehydrate(
            id, familyId, branchId, submitterId, topic, severity, status,
            moderatorId, createdUtc, updatedUtc, details);
    }

    private static void EnsureMediaScanColumn(SqliteConnection con, SqliteTransaction tx)
    {
        var exists = Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM pragma_table_info('collab_contributions') WHERE name='media_scan';
            """);
        if (exists == 0)
            Exec(con, tx, """
                ALTER TABLE collab_contributions
                ADD COLUMN media_scan TEXT NOT NULL DEFAULT 'Unscanned';
                """);
    }

    private void VerifyDatabaseKey(SqliteConnection con, SqliteTransaction tx)
    {
        byte[]? envelope;
        using (var cmd = Cmd(con, tx, "SELECT envelope FROM collab_key_verifier WHERE id=1;"))
            envelope = cmd.ExecuteScalar() as byte[];

        var verifierAad = Encoding.UTF8.GetBytes(KeyVerifierPurpose);
        if (envelope is null)
        {
            var populated = Scalar<long>(con, tx, """
                SELECT (SELECT COUNT(*) FROM collab_contributions)
                     + (SELECT COUNT(*) FROM collab_gratitudes)
                     + (SELECT COUNT(*) FROM collab_feedback);
                """);
            if (populated != 0)
                throw new InvalidDataException("Unverified existing collaboration database key.");

            Exec(con, tx, "INSERT INTO collab_key_verifier(id, envelope) VALUES(1, $env);",
                ("$env", EncryptText(verifierAad, KeyVerifierValue)));
        }
        else if (!string.Equals(
            DecryptText(verifierAad, envelope),
            KeyVerifierValue, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Invalid collaboration database encryption key.");
        }
    }

    private byte[] EncryptJson<T>(byte[] associatedData, T value) =>
        EncryptText(associatedData, JsonSerializer.Serialize(value));

    private T DecryptJson<T>(byte[] associatedData, byte[] envelope)
    {
        var json = DecryptText(associatedData, envelope);
        try
        {
            return JsonSerializer.Deserialize<T>(json)
                ?? throw new InvalidDataException("Encrypted collaboration payload is invalid.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Encrypted collaboration payload is corrupt.", ex);
        }
    }

    private byte[] EncryptText(byte[] associatedData, string plaintext)
    {
        var clear = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var cipher = new byte[clear.Length];
            var tag = new byte[16];
            using var aes = new AesGcm(_key, 16);
            aes.Encrypt(nonce, clear, cipher, tag, associatedData);
            return [.. nonce, .. tag, .. cipher];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private string DecryptText(byte[] associatedData, byte[] envelope)
    {
        if (envelope.Length < 28)
            throw new InvalidDataException("Encrypted collaboration record is invalid.");
        var clear = new byte[envelope.Length - 28];
        try
        {
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28),
                envelope.AsSpan(12, 16), clear, associatedData);
            return Encoding.UTF8.GetString(clear);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("Encrypted collaboration record failed authentication.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private static byte[] BuildContributionAad(SourcedContribution entry) =>
        BuildContributionAad(
            entry.FamilyId, entry.BranchId, entry.Id, entry.ContributorPrincipalId, entry.SubjectPersonId,
            entry.Kind, entry.Visibility, entry.Status, entry.Consent,
            entry.ModeratorPrincipalId, entry.CreatedUtc, entry.ReviewedUtc);

    private static byte[] BuildContributionAad(
        Guid familyId, Guid branchId, Guid id, Guid contributorId, Guid subjectId,
        MemberContributionKind kind, Visibility visibility, CollaborationContributionStatus status,
        ContributionConsentState consent, Guid? moderatorId,
        DateTimeOffset createdUtc, DateTimeOffset? reviewedUtc) =>
        Encoding.UTF8.GetBytes(string.Join('|',
            ContributionPurpose,
            familyId.ToString("D"),
            branchId.ToString("D"),
            id.ToString("D"),
            contributorId.ToString("D"),
            subjectId.ToString("D"),
            kind.ToString(),
            visibility.ToString(),
            status.ToString(),
            consent.SubjectIsMinor ? "1" : "0",
            consent.SubjectConsentVerified ? "1" : "0",
            consent.MediaOwnerConsentVerified ? "1" : "0",
            consent.GuardianConsentVerified ? "1" : "0",
            consent.MediaScan.ToString(),
            moderatorId?.ToString("D") ?? "-",
            FormatUtc(createdUtc),
            reviewedUtc is DateTimeOffset rev ? FormatUtc(rev) : "-"));

    private static byte[] BuildGratitudeAad(GratitudeWorkflowEntry entry) =>
        BuildGratitudeAad(
            entry.FamilyId, entry.BranchId, entry.Id, entry.SenderPrincipalId, entry.RecipientPrincipalId,
            entry.Visibility, entry.SenderConsentGranted, entry.RecipientConsentGranted,
            entry.ModerationStatus, entry.ModeratorPrincipalId, entry.CreatedUtc, entry.UpdatedUtc);

    private static byte[] BuildGratitudeAad(
        Guid familyId, Guid branchId, Guid id, Guid senderId, Guid recipientId,
        Visibility visibility, bool senderConsent, bool recipientConsent,
        GratitudeModerationStatus moderationStatus, Guid? moderatorId,
        DateTimeOffset createdUtc, DateTimeOffset updatedUtc) =>
        Encoding.UTF8.GetBytes(string.Join('|',
            GratitudePurpose,
            familyId.ToString("D"),
            branchId.ToString("D"),
            id.ToString("D"),
            senderId.ToString("D"),
            recipientId.ToString("D"),
            visibility.ToString(),
            senderConsent ? "1" : "0",
            recipientConsent ? "1" : "0",
            moderationStatus.ToString(),
            moderatorId?.ToString("D") ?? "-",
            FormatUtc(createdUtc),
            FormatUtc(updatedUtc)));

    private static byte[] BuildFeedbackAad(CollaborationFeedbackEntry entry) =>
        BuildFeedbackAad(
            entry.FamilyId, entry.BranchId, entry.Id, entry.SubmitterPrincipalId,
            entry.Topic, entry.Severity, entry.Status, entry.ModeratorPrincipalId,
            entry.CreatedUtc, entry.UpdatedUtc);

    private static byte[] BuildFeedbackAad(
        Guid familyId, Guid branchId, Guid id, Guid submitterId,
        FeedbackTopic topic, FeedbackSeverity severity, FeedbackWorkflowStatus status,
        Guid? moderatorId, DateTimeOffset createdUtc, DateTimeOffset updatedUtc) =>
        Encoding.UTF8.GetBytes(string.Join('|',
            FeedbackPurpose,
            familyId.ToString("D"),
            branchId.ToString("D"),
            id.ToString("D"),
            submitterId.ToString("D"),
            topic.ToString(),
            severity.ToString(),
            status.ToString(),
            moderatorId?.ToString("D") ?? "-",
            FormatUtc(createdUtc),
            FormatUtc(updatedUtc)));

    private SqliteConnection Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var con = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        con.Open();
        return con;
    }

    private static SqliteCommand Cmd(
        SqliteConnection con, SqliteTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static int Exec(
        SqliteConnection con, SqliteTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var cmd = Cmd(con, tx, sql, parameters);
        return cmd.ExecuteNonQuery();
    }

    private static T Scalar<T>(
        SqliteConnection con, SqliteTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var cmd = Cmd(con, tx, sql, parameters);
        return (T)cmd.ExecuteScalar()!;
    }

    private static void Audit(
        SqliteConnection con, SqliteTransaction tx,
        Guid familyId, Guid branchId, Guid subjectId, Guid actorId,
        string action, DateTimeOffset atUtc) =>
        Exec(con, tx, """
            INSERT INTO collab_audit (family_id, branch_id, subject_id, actor_id, action, created_utc)
            VALUES ($family, $branch, $subject, $actor, $action, $created);
            """,
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")),
            ("$subject", subjectId.ToString("D")),
            ("$actor", actorId.ToString("D")),
            ("$action", action),
            ("$created", FormatUtc(atUtc)));

    private static void RequireIds(params Guid[] ids)
    {
        foreach (var id in ids)
            if (id == Guid.Empty)
                throw new ArgumentException("Identifiers must be nonempty.");
    }

    private static string FormatUtc(DateTimeOffset utc) =>
        utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static Guid ParseGuid(string value, string field) =>
        Guid.TryParseExact(value, "D", out var parsed) && parsed != Guid.Empty
            ? parsed
            : throw new InvalidDataException($"Corrupt {field}.");

    private static TEnum ParseEnum<TEnum>(string value, string field) where TEnum : struct, Enum =>
        Enum.TryParse<TEnum>(value, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new InvalidDataException($"Corrupt {field}.");

    private static bool ParseFlag(long value) => value switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("Corrupt boolean flag.")
    };

    private static DateTimeOffset ParseUtc(string value) =>
        DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : throw new InvalidDataException("Corrupt timestamp value.");
}
