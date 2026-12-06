using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FamilyTree.Domain;
using Microsoft.Data.Sqlite;

namespace FamilyTree.Persistence;

/// <summary>
/// Durable, encrypted, moderation-gated SQLite GEDCOM import provider.
/// Obtains the verified actor exclusively from server-trusted context, stages
/// integrity-bound canonical commit plans with zero graph writes, and applies
/// approved plans atomically inside one SQLite transaction after rechecking
/// independent moderator authority, submitter active membership, binding, and
/// reconciliation snapshot freshness.
/// </summary>
public sealed class SqliteReviewedGedcomImportProvider : IReviewedGedcomImportResolutionProvider, IDisposable
{
    public const string CommitPlanSchemaVersion = "familytree.gedcom-import-plan.v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string _path;
    private readonly byte[] _key;
    private readonly Func<Guid> _getVerifiedActor;
    private bool _disposed;

    public SqliteReviewedGedcomImportProvider(string absoluteDatabasePath, byte[] encryptionKey,
        Func<Guid> getVerifiedActor)
    {
        if (string.IsNullOrWhiteSpace(absoluteDatabasePath) || !Path.IsPathFullyQualified(absoluteDatabasePath))
            throw new ArgumentException("Absolute database path required.", nameof(absoluteDatabasePath));
        ArgumentNullException.ThrowIfNull(encryptionKey);
        if (encryptionKey.Length != 32)
            throw new ArgumentException("A 256-bit encryption key is required.", nameof(encryptionKey));
        ArgumentNullException.ThrowIfNull(getVerifiedActor);

        _path = Path.GetFullPath(absoluteDatabasePath);
        _key = (byte[])encryptionKey.Clone();
        _getVerifiedActor = getVerifiedActor;

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        VerifyDatabaseKey(con, tx);
        Exec(con, tx, """
            CREATE TABLE IF NOT EXISTS gedcom_import_proposals (
                id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                submitter TEXT NOT NULL,
                state TEXT NOT NULL CHECK(state IN ('Pending','Approved','Rejected')),
                reviewer TEXT NULL,
                encrypted_payload BLOB NOT NULL,
                payload_binding TEXT NOT NULL,
                identity_envelope BLOB NOT NULL,
                candidates_digest TEXT NOT NULL,
                FOREIGN KEY(family_id) REFERENCES families(id)
            );
            CREATE TABLE IF NOT EXISTS gedcom_imported_metadata (
                proposal_id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                encrypted_metadata BLOB NOT NULL,
                FOREIGN KEY(family_id) REFERENCES families(id),
                FOREIGN KEY(proposal_id) REFERENCES gedcom_import_proposals(id)
            );
            """);
        tx.Commit();
    }

    public Task<Guid> StageAsync(Guid familyId, Guid branchId, ReadOnlyMemory<byte> gedcom,
        CancellationToken cancellationToken = default) =>
        StageWithResolutionsAsync(familyId, branchId, gedcom, [], cancellationToken);

    public Task<Guid> StageWithResolutionsAsync(Guid familyId, Guid branchId,
        ReadOnlyMemory<byte> gedcom, IReadOnlyList<GedcomConflictResolution> resolutions,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(resolutions);
        if (familyId == Guid.Empty || branchId == Guid.Empty)
            throw new ArgumentException("Family and branch identifiers are required.");

        var snapshot = gedcom.ToArray();
        var submitterId = ResolveVerifiedActor();

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        RequireMember(con, tx, familyId, submitterId, administrator: false);

        var (candidates, candidatesDigest) = LoadAuthorizedCandidates(con, tx, familyId, branchId, submitterId);
        var preview = GedcomInteroperability.Preview(snapshot, candidates, cancellationToken);
        if (!preview.Valid || preview.Document is null)
            throw new InvalidOperationException(preview.Errors[0]);

        var resolutionMap = ValidateResolutions(preview.Document, preview.Matches, candidates, resolutions);
        var plan = BuildCommitPlan(familyId, branchId, preview.Document, preview.Warnings,
            resolutionMap, snapshot, candidatesDigest);

        var proposalId = Guid.NewGuid();
        var canonicalPayload = JsonSerializer.Serialize(plan, JsonOptions);
        var payloadBinding = ComputePayloadBinding(familyId, branchId, proposalId, submitterId, canonicalPayload);
        var encryptedPayload = Encrypt(familyId, proposalId, canonicalPayload,
            PayloadContext(branchId, submitterId));
        var identityEnvelope = EncryptIdentityEnvelope(familyId, branchId, proposalId, submitterId,
            payloadBinding, candidatesDigest);

        Exec(con, tx, """
            INSERT INTO gedcom_import_proposals
            (id, family_id, branch_id, submitter, state, reviewer, encrypted_payload,
             payload_binding, identity_envelope, candidates_digest)
            VALUES($id, $family, $branch, $submitter, 'Pending', NULL, $payload,
                   $binding, $identity, $digest);
            """,
            ("$id", proposalId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")),
            ("$submitter", submitterId.ToString("D")),
            ("$payload", encryptedPayload),
            ("$binding", payloadBinding),
            ("$identity", identityEnvelope),
            ("$digest", candidatesDigest));

        Audit(con, tx, familyId, proposalId, submitterId, "gedcom-import-staged");
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        return Task.FromResult(proposalId);
    }

    public Task<GedcomImportReviewMaterial> ReadForReviewAsync(Guid proposalId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (proposalId == Guid.Empty)
            throw new ArgumentException("Proposal identifier is required.", nameof(proposalId));
        var reviewerId = ResolveVerifiedActor();

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: true);
        var row = LoadProposalForModerator(con, tx, proposalId, reviewerId);
        var payload = VerifyAndDecryptProposal(row);
        tx.Commit();
        return Task.FromResult(new GedcomImportReviewMaterial(proposalId, payload, row.PayloadBinding));
    }

    public Task ApproveAsync(Guid proposalId, string payloadBinding,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (proposalId == Guid.Empty)
            throw new ArgumentException("Proposal identifier is required.", nameof(proposalId));
        if (string.IsNullOrWhiteSpace(payloadBinding))
            throw new ArgumentException("Payload binding is required.", nameof(payloadBinding));
        var reviewerId = ResolveVerifiedActor();

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var row = LoadProposalForModerator(con, tx, proposalId, reviewerId);
        if (row.State != "Pending")
            throw new InvalidOperationException("Proposal is no longer pending.");

        if (!IsActiveMember(con, tx, row.FamilyId, row.SubmitterId, administrator: false))
            throw new UnauthorizedAccessException("Submitter membership is no longer active.");

        var canonicalPayload = VerifyAndDecryptProposal(row);
        VerifyBindingEquals(payloadBinding, row.PayloadBinding);

        var (_, currentDigest) = LoadAuthorizedCandidates(con, tx, row.FamilyId, row.BranchId, row.SubmitterId);
        if (!string.Equals(currentDigest, row.CandidatesDigest, StringComparison.Ordinal))
            throw new InvalidOperationException("Reconciliation snapshot is stale; re-stage a new preview.");

        var plan = JsonSerializer.Deserialize<GedcomImportCommitPlan>(canonicalPayload, JsonOptions)
            ?? throw new InvalidDataException("Proposal commit plan is unreadable.");
        if (plan.SchemaVersion != CommitPlanSchemaVersion ||
            plan.FamilyId != row.FamilyId || plan.BranchId != row.BranchId ||
            !string.Equals(plan.AuthorizedCandidatesDigest, row.CandidatesDigest, StringComparison.Ordinal))
            throw new InvalidDataException("Proposal commit plan failed integrity verification.");

        foreach (var merge in plan.PeopleToMerge)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var exists = Scalar<long>(con, tx,
                "SELECT COUNT(*) FROM people WHERE family_id=$f AND id=$p;",
                ("$f", row.FamilyId.ToString("D")), ("$p", merge.ExistingPersonId.ToString("D")));
            if (exists != 1)
                throw new InvalidOperationException("Merge target person is no longer available.");
        }

        foreach (var person in plan.PeopleToAdd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Scalar<long>(con, tx,
                "SELECT COUNT(*) FROM people WHERE family_id=$f AND id=$p;",
                ("$f", row.FamilyId.ToString("D")), ("$p", person.PersonId.ToString("D"))) != 0)
                throw new InvalidOperationException("Planned person already exists.");

            Exec(con, tx, """
                INSERT INTO people(family_id, id, encrypted_name, living)
                VALUES($f, $p, $name, $living);
                """,
                ("$f", row.FamilyId.ToString("D")),
                ("$p", person.PersonId.ToString("D")),
                ("$name", Encrypt(row.FamilyId, person.PersonId, person.DisplayName)),
                ("$living", person.IsLiving ? 1 : 0));
        }

        foreach (var rel in plan.RelationshipsToAdd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var encryptedLabel = Encrypt(row.FamilyId, rel.RelationshipId,
                rel.Label is null ? "\u0000" : "\u0001" + rel.Label,
                RelationshipContext(proposalId, row.SubmitterId, rel.RelationshipId,
                    rel.FromPersonId, rel.ToPersonId, rel.Kind));

            Exec(con, tx, """
                INSERT INTO relationships
                (family_id, id, from_id, to_id, kind, encrypted_label, proposal_id, submitter)
                VALUES($f, $id, $from, $to, $kind, $label, $proposal, $submitter);
                """,
                ("$f", row.FamilyId.ToString("D")),
                ("$id", rel.RelationshipId.ToString("D")),
                ("$from", rel.FromPersonId.ToString("D")),
                ("$to", rel.ToPersonId.ToString("D")),
                ("$kind", rel.Kind.ToString()),
                ("$label", encryptedLabel),
                ("$proposal", proposalId.ToString("D")),
                ("$submitter", row.SubmitterId.ToString("D")));
        }

        Exec(con, tx, """
            INSERT INTO gedcom_imported_metadata(proposal_id, family_id, branch_id, encrypted_metadata)
            VALUES($proposal, $f, $branch, $meta);
            """,
            ("$proposal", proposalId.ToString("D")),
            ("$f", row.FamilyId.ToString("D")),
            ("$branch", row.BranchId.ToString("D")),
            ("$meta", Encrypt(row.FamilyId, proposalId, canonicalPayload,
                MetadataContext(row.BranchId))));

        Exec(con, tx, """
            UPDATE gedcom_import_proposals SET state='Approved', reviewer=$reviewer
            WHERE id=$id AND state='Pending';
            """,
            ("$reviewer", reviewerId.ToString("D")),
            ("$id", proposalId.ToString("D")));

        Audit(con, tx, row.FamilyId, proposalId, reviewerId, "gedcom-import-approved");
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        return Task.CompletedTask;
    }

    public Task RejectAsync(Guid proposalId, string payloadBinding,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (proposalId == Guid.Empty)
            throw new ArgumentException("Proposal identifier is required.", nameof(proposalId));
        if (string.IsNullOrWhiteSpace(payloadBinding))
            throw new ArgumentException("Payload binding is required.", nameof(payloadBinding));
        var reviewerId = ResolveVerifiedActor();

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        var row = LoadProposalForModerator(con, tx, proposalId, reviewerId);
        if (row.State != "Pending")
            throw new InvalidOperationException("Proposal is no longer pending.");

        VerifyIdentityEnvelope(row);
        VerifyBindingEquals(payloadBinding, row.PayloadBinding);

        Exec(con, tx, """
            UPDATE gedcom_import_proposals SET state='Rejected', reviewer=$reviewer
            WHERE id=$id AND state='Pending';
            """,
            ("$reviewer", reviewerId.ToString("D")),
            ("$id", proposalId.ToString("D")));

        Audit(con, tx, row.FamilyId, proposalId, reviewerId, "gedcom-import-rejected");
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        return Task.CompletedTask;
    }

    public Task<GedcomImportCommitPlan?> ReadAppliedPlanAsync(Guid familyId, Guid branchId,
        Guid proposalId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (familyId == Guid.Empty || branchId == Guid.Empty || proposalId == Guid.Empty)
            throw new ArgumentException("Family, branch, and proposal identifiers are required.");
        var actorId = ResolveVerifiedActor();

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: true);
        RequireMember(con, tx, familyId, actorId, administrator: true);

        byte[] encrypted;
        using (var cmd = Cmd(con, tx, """
            SELECT encrypted_metadata FROM gedcom_imported_metadata
            WHERE family_id=$f AND branch_id=$b AND proposal_id=$p;
            """, ("$f", familyId.ToString("D")), ("$b", branchId.ToString("D")),
            ("$p", proposalId.ToString("D"))))
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read())
            {
                tx.Commit();
                return Task.FromResult<GedcomImportCommitPlan?>(null);
            }
            encrypted = reader.GetFieldValue<byte[]>(0);
        }

        var json = Decrypt(familyId, proposalId, encrypted, MetadataContext(branchId));
        var plan = JsonSerializer.Deserialize<GedcomImportCommitPlan>(json, JsonOptions);
        tx.Commit();
        return Task.FromResult(plan);
    }

    private Guid ResolveVerifiedActor()
    {
        var actor = _getVerifiedActor();
        if (actor == Guid.Empty)
            throw new UnauthorizedAccessException("Verified actor identity is required.");
        return actor;
    }

    private (IReadOnlyList<GedcomExistingPersonCandidate> Candidates, string Digest) LoadAuthorizedCandidates(
        SqliteConnection con, SqliteTransaction tx, Guid familyId, Guid branchId, Guid principalId)
    {
        var hasGrants = Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name IN ('person_visibility','person_display_name_visibility');
            """) == 2;

        var list = new List<GedcomExistingPersonCandidate>();
        var digestInput = new StringBuilder();

        if (hasGrants)
        {
            using var cmd = Cmd(con, tx, """
                SELECT p.id, p.encrypted_name
                FROM person_visibility AS v
                JOIN person_display_name_visibility AS d
                  ON d.family_id=v.family_id AND d.branch_id=v.branch_id
                 AND d.principal_id=v.principal_id AND d.person_id=v.person_id
                JOIN people AS p
                  ON p.family_id=v.family_id AND p.id=v.person_id
                WHERE v.family_id=$f AND v.branch_id=$b AND v.principal_id=$p
                ORDER BY p.id;
                """,
                ("$f", familyId.ToString("D")),
                ("$b", branchId.ToString("D")),
                ("$p", principalId.ToString("D")));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var idText = reader.GetString(0);
                var personId = Guid.Parse(idText);
                var displayName = Decrypt(familyId, personId, reader.GetFieldValue<byte[]>(1));
                list.Add(new GedcomExistingPersonCandidate(idText, displayName));
                digestInput.Append(idText).Append('|').Append(displayName).Append('\n');
            }
        }

        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(digestInput.ToString())));
        return (list, digest);
    }

    private static Dictionary<string, GedcomConflictResolution> ValidateResolutions(
        GedcomDocument document,
        IReadOnlyList<GedcomReconciliationMatch> matches,
        IReadOnlyList<GedcomExistingPersonCandidate> authorizedCandidates,
        IReadOnlyList<GedcomConflictResolution> resolutions)
    {
        var incomingPointers = document.People.Select(p => p.Pointer).ToHashSet(StringComparer.Ordinal);
        var candidateIds = authorizedCandidates.Select(c => c.CandidateId).ToHashSet(StringComparer.Ordinal);
        var map = new Dictionary<string, GedcomConflictResolution>(StringComparer.Ordinal);

        foreach (var resolution in resolutions)
        {
            if (resolution is null || !incomingPointers.Contains(resolution.IncomingPointer) ||
                !Enum.IsDefined(resolution.Action) || !map.TryAdd(resolution.IncomingPointer, resolution))
                throw new InvalidOperationException("Invalid or duplicate conflict resolution.");

            if (resolution.Action == GedcomConflictResolutionAction.MergeIntoExisting)
            {
                if (resolution.TargetCandidateId is null || !candidateIds.Contains(resolution.TargetCandidateId) ||
                    !Guid.TryParse(resolution.TargetCandidateId, out var targetGuid) || targetGuid == Guid.Empty)
                    throw new UnauthorizedAccessException("Merge target is not in authorized candidates.");
            }
        }

        foreach (var match in matches)
        {
            if (match.Scope == "existing" && !map.ContainsKey(match.IncomingPointer))
                throw new InvalidOperationException("Unresolved duplicates or conflicts require explicit resolutions.");
            if (match.Scope == "incoming" &&
                (!map.ContainsKey(match.IncomingPointer) || !map.ContainsKey(match.TargetId)))
                throw new InvalidOperationException("Unresolved duplicates or conflicts require explicit resolutions.");
        }

        return map;
    }

    private static GedcomImportCommitPlan BuildCommitPlan(
        Guid familyId, Guid branchId, GedcomDocument document, IReadOnlyList<string> warnings,
        Dictionary<string, GedcomConflictResolution> resolutions, byte[] sourceBytes,
        string candidatesDigest)
    {
        var peopleToAdd = new List<GedcomPlannedPerson>();
        var peopleToMerge = new List<GedcomPlannedMerge>();
        var resolvedIds = new Dictionary<string, Guid>(StringComparer.Ordinal);

        foreach (var person in document.People.OrderBy(p => p.Pointer, StringComparer.Ordinal))
        {
            if (resolutions.TryGetValue(person.Pointer, out var res))
            {
                if (res.Action == GedcomConflictResolutionAction.SkipIncoming)
                    continue;
                if (res.Action == GedcomConflictResolutionAction.MergeIntoExisting)
                {
                    var existingId = Guid.Parse(res.TargetCandidateId!);
                    resolvedIds[person.Pointer] = existingId;
                    peopleToMerge.Add(new(person.Pointer, existingId));
                    continue;
                }
            }

            var newId = Guid.NewGuid();
            resolvedIds[person.Pointer] = newId;
            var isLiving = !person.Events.Any(e => e.Kind is "DEAT" or "BURI" or "CREM");
            peopleToAdd.Add(new(newId, person.Pointer, person.DisplayName, isLiving, person.Sex, person.Events));
        }

        var seenEdges = new HashSet<(Guid From, Guid To, RelationKind Kind, string? Label)>();
        var relationships = new List<GedcomPlannedRelationship>();

        void AddEdge(Guid from, Guid to, RelationKind kind, string? label, GedcomPedigree pedigree)
        {
            if (from == to || !seenEdges.Add((from, to, kind, label)))
                return;
            relationships.Add(new(Guid.NewGuid(), from, to, kind, label, pedigree));
        }

        foreach (var family in document.Families.OrderBy(f => f.Pointer, StringComparer.Ordinal))
        {
            var resolvedParents = family.Parents
                .Where(p => resolvedIds.ContainsKey(p.PersonPointer))
                .Select(p => resolvedIds[p.PersonPointer])
                .Distinct()
                .ToArray();

            if (resolvedParents.Length == 2)
                AddEdge(resolvedParents[0], resolvedParents[1], RelationKind.Spouse, null, GedcomPedigree.Birth);

            foreach (var child in family.Children)
            {
                if (!resolvedIds.TryGetValue(child.PersonPointer, out var childId))
                    continue;
                var label = child.Pedigree == GedcomPedigree.Birth ? null : child.Pedigree.ToString();
                foreach (var parentId in resolvedParents)
                    AddEdge(parentId, childId, RelationKind.Parent, label, child.Pedigree);
            }
        }

        foreach (var person in document.People.OrderBy(p => p.Pointer, StringComparer.Ordinal))
        {
            if (!resolvedIds.TryGetValue(person.Pointer, out var fromId))
                continue;
            foreach (var assoc in person.Associations)
            {
                if (!resolvedIds.TryGetValue(assoc.TargetPersonPointer, out var toId))
                    continue;
                var (kind, label) = assoc.Role switch
                {
                    "FRIEND" => (RelationKind.Friend, assoc.Phrase),
                    "NEIGHBOR" => (RelationKind.Neighbor, assoc.Phrase),
                    "MENTOR" => (RelationKind.Mentor, assoc.Phrase),
                    _ => (RelationKind.Other, assoc.Phrase ?? assoc.Role)
                };
                AddEdge(fromId, toId, kind, label, GedcomPedigree.Birth);
            }
        }

        var sourceSha = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));
        return new GedcomImportCommitPlan(
            CommitPlanSchemaVersion, familyId, branchId, document.SourceVersion,
            peopleToAdd, peopleToMerge, relationships, document.Sources,
            warnings, sourceSha, candidatesDigest);
    }

    private ProposalRow LoadProposalForModerator(SqliteConnection con, SqliteTransaction tx,
        Guid proposalId, Guid reviewerId)
    {
        ProposalRow? row = null;
        using (var cmd = Cmd(con, tx, """
            SELECT family_id, branch_id, submitter, state, encrypted_payload,
                   payload_binding, identity_envelope, candidates_digest
            FROM gedcom_import_proposals WHERE id=$id;
            """, ("$id", proposalId.ToString("D"))))
        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                row = new ProposalRow(
                    proposalId,
                    Guid.Parse(reader.GetString(0)),
                    Guid.Parse(reader.GetString(1)),
                    Guid.Parse(reader.GetString(2)),
                    reader.GetString(3),
                    reader.GetFieldValue<byte[]>(4),
                    reader.GetString(5),
                    reader.GetFieldValue<byte[]>(6),
                    reader.GetString(7));
            }
        }

        if (row is null ||
            row.SubmitterId == reviewerId ||
            !IsActiveMember(con, tx, row.FamilyId, reviewerId, administrator: true))
            throw new UnauthorizedAccessException("Proposal unavailable.");

        return row;
    }

    private string VerifyAndDecryptProposal(ProposalRow row)
    {
        VerifyIdentityEnvelope(row);
        var payload = Decrypt(row.FamilyId, row.ProposalId, row.EncryptedPayload,
            PayloadContext(row.BranchId, row.SubmitterId));
        var recomputed = ComputePayloadBinding(row.FamilyId, row.BranchId, row.ProposalId, row.SubmitterId, payload);
        VerifyBindingEquals(recomputed, row.PayloadBinding);
        return payload;
    }

    private void VerifyIdentityEnvelope(ProposalRow row)
    {
        var marker = Decrypt(row.FamilyId, row.ProposalId, row.IdentityEnvelope,
            IdentityContext(row.BranchId, row.SubmitterId, row.PayloadBinding, row.CandidatesDigest));
        if (!string.Equals(marker, "gedcom-import-proposal.v1", StringComparison.Ordinal))
            throw new InvalidDataException("Proposal identity envelope invalid.");
    }

    private static void VerifyBindingEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
            throw new InvalidDataException("Proposal payload binding mismatch.");
    }

    private string ComputePayloadBinding(Guid familyId, Guid branchId, Guid proposalId,
        Guid submitterId, string canonicalPayload)
    {
        var data = Encoding.UTF8.GetBytes(
            $"familytree.gedcom-import-binding.v1|{familyId:D}|{branchId:D}|{proposalId:D}|{submitterId:D}|{canonicalPayload}");
        return Convert.ToHexStringLower(HMACSHA256.HashData(_key, data));
    }

    private byte[] EncryptIdentityEnvelope(Guid familyId, Guid branchId, Guid proposalId,
        Guid submitterId, string payloadBinding, string candidatesDigest) =>
        Encrypt(familyId, proposalId, "gedcom-import-proposal.v1",
            IdentityContext(branchId, submitterId, payloadBinding, candidatesDigest));

    private static byte[] PayloadContext(Guid branchId, Guid submitterId) =>
        [.."familytree.gedcom-import-payload.v1"u8.ToArray(),
         ..branchId.ToByteArray(), ..submitterId.ToByteArray()];

    private static byte[] MetadataContext(Guid branchId) =>
        [.."familytree.gedcom-import-metadata.v1"u8.ToArray(), ..branchId.ToByteArray()];

    private static byte[] IdentityContext(Guid branchId, Guid submitterId,
        string payloadBinding, string candidatesDigest) =>
        [.."familytree.gedcom-import-identity.v1"u8.ToArray(),
         ..branchId.ToByteArray(), ..submitterId.ToByteArray(),
         ..Encoding.UTF8.GetBytes(payloadBinding), ..Encoding.UTF8.GetBytes(candidatesDigest)];

    private static byte[] RelationshipContext(Guid proposalId, Guid submitter,
        Guid relationId, Guid from, Guid to, RelationKind kind) =>
        [.."familytree.relationship-proposal-label.v1"u8.ToArray(),
         ..proposalId.ToByteArray(), ..submitter.ToByteArray(),
         ..relationId.ToByteArray(), ..from.ToByteArray(), ..to.ToByteArray(),
         ..Encoding.ASCII.GetBytes(((int)kind).ToString(CultureInfo.InvariantCulture))];

    private void VerifyDatabaseKey(SqliteConnection con, SqliteTransaction tx)
    {
        var tableExists = Scalar<long>(con, tx,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='key_verifier';") == 1;
        if (!tableExists)
            throw new InvalidDataException("Database is not initialized by SqliteFamilyStore.");
        var envelope = Scalar<object?>(con, tx, "SELECT envelope FROM key_verifier WHERE id=1;") as byte[];
        if (envelope is null ||
            !string.Equals(Decrypt(Guid.Empty, Guid.Empty, envelope),
                "familytree-sqlite-db-key-v1", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid database encryption key.");
    }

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

    private static bool IsActiveMember(SqliteConnection con, SqliteTransaction tx,
        Guid familyId, Guid principalId, bool administrator) =>
        Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM memberships
            WHERE family_id=$f AND principal_id=$p AND state='Active'
              AND ($admin=0 OR administrator=1);
            """,
            ("$f", familyId.ToString("D")),
            ("$p", principalId.ToString("D")),
            ("$admin", administrator ? 1 : 0)) == 1;

    private static void RequireMember(SqliteConnection con, SqliteTransaction tx,
        Guid familyId, Guid principalId, bool administrator)
    {
        if (!IsActiveMember(con, tx, familyId, principalId, administrator))
            throw new UnauthorizedAccessException("Access denied.");
    }

    private static void Audit(SqliteConnection con, SqliteTransaction tx,
        Guid familyId, Guid subjectId, Guid actorId, string action) =>
        Exec(con, tx, """
            INSERT INTO audit(family_id, subject_id, reviewer, action, created_utc)
            VALUES($f, $subject, $actor, $action, $created);
            """,
            ("$f", familyId.ToString("D")),
            ("$subject", subjectId.ToString("D")),
            ("$actor", actorId.ToString("D")),
            ("$action", action),
            ("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)));

    private static SqliteCommand Cmd(SqliteConnection con, SqliteTransaction tx,
        string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static int Exec(SqliteConnection con, SqliteTransaction tx,
        string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = Cmd(con, tx, sql, parameters);
        return cmd.ExecuteNonQuery();
    }

    private static T Scalar<T>(SqliteConnection con, SqliteTransaction tx,
        string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = Cmd(con, tx, sql, parameters);
        return (T)cmd.ExecuteScalar()!;
    }

    private byte[] Encrypt(Guid familyId, Guid subjectId, string plaintext,
        byte[]? additionalContext = null)
    {
        var clear = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var cipher = new byte[clear.Length];
            var tag = new byte[16];
            using var aes = new AesGcm(_key, 16);
            aes.Encrypt(nonce, clear, cipher, tag, AssociatedData(familyId, subjectId, additionalContext));
            return [..nonce, ..tag, ..cipher];
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private string Decrypt(Guid familyId, Guid subjectId, byte[] envelope,
        byte[]? additionalContext = null)
    {
        if (envelope.Length < 28)
            throw new InvalidDataException("Encrypted record invalid.");
        var clear = new byte[envelope.Length - 28];
        try
        {
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28),
                envelope.AsSpan(12, 16), clear,
                AssociatedData(familyId, subjectId, additionalContext));
            return Encoding.UTF8.GetString(clear);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("Encrypted record invalid.", ex);
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private static byte[] AssociatedData(Guid familyId, Guid subjectId, byte[]? additionalContext) =>
        [..familyId.ToByteArray(), ..subjectId.ToByteArray(), ..(additionalContext ?? [])];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_key);
    }

    private sealed record ProposalRow(
        Guid ProposalId, Guid FamilyId, Guid BranchId, Guid SubmitterId, string State,
        byte[] EncryptedPayload, string PayloadBinding, byte[] IdentityEnvelope, string CandidatesDigest);
}
