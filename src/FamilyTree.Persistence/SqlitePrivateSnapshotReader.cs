using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FamilyTree.Domain;
using Microsoft.Data.Sqlite;

namespace FamilyTree.Persistence;

/// <summary>
/// Single-transaction authorized snapshot readers for private API tree projection,
/// GEDCOM preview/export, and scoped-mode GEDCOM import staging/moderation.
/// Every read evaluates active membership, visibility grants, and graph records
/// inside one consistent SQLite transaction.
/// </summary>
public sealed partial class SqliteFamilyStore
{
    private const int MaxSnapshotPeople = 10_000;
    private const int MaxSnapshotRelationships = 20_000;

    private static readonly JsonSerializerOptions GedcomPlanJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public bool IsScopedFamilyMode(Guid familyId)
    {
        RequireIds(familyId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: true);
        return IsScopedFamilyCore(con, tx, familyId);
    }

    public TrustedTreeReadSnapshot? LoadAuthorizedTreeSnapshot(
        Guid viewer, Guid family, Guid branch, Guid center, TreeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (viewer == Guid.Empty || family == Guid.Empty || branch == Guid.Empty || center == Guid.Empty)
            return null;

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: true);
        if (!IsActiveVisibilityMember(con, tx, family, viewer) || !HasPersonVisibilityTables(con, tx))
            return null;

        var centerPerson = ReadAuthorizedPersonInTx(con, tx, family, branch, viewer, center);
        if (centerPerson is null)
            return null;

        if (options.GenerationsAbove == 0 && options.GenerationsBelow == 0 &&
            !options.Spouses && !options.SiblingBranches && !options.SocialConnections)
        {
            var singleGrant = new BranchVisibilityGrant(viewer, family, branch,
                MembershipState.Active, new HashSet<Guid> { center }, new HashSet<Guid>());
            var singleFields = new FieldPrivacyPolicy(family,
                [new FamilyFieldGrant(viewer, family, center, MembershipState.Active,
                    new HashSet<ProfileField> { ProfileField.DisplayName })]);
            tx.Commit();
            return new TrustedTreeReadSnapshot(viewer, family, branch, true,
                [centerPerson], [], [singleGrant], singleFields);
        }

        var candidateLinks = ReadAuthorizedBranchLinksInTx(con, tx, family, branch, viewer, cancellationToken);
        if (candidateLinks.Count == 0)
        {
            var singleGrant = new BranchVisibilityGrant(viewer, family, branch,
                MembershipState.Active, new HashSet<Guid> { center }, new HashSet<Guid>());
            var singleFields = new FieldPrivacyPolicy(family,
                [new FamilyFieldGrant(viewer, family, center, MembershipState.Active,
                    new HashSet<ProfileField> { ProfileField.DisplayName })]);
            tx.Commit();
            return new TrustedTreeReadSnapshot(viewer, family, branch, true,
                [centerPerson], [], [singleGrant], singleFields);
        }

        // Bound hop distance by requested tree reach so narrow projections never materialize distant nodes.
        var maxHops = Math.Max(options.GenerationsAbove, options.GenerationsBelow) +
            (options.SiblingBranches ? 2 : 0) +
            (options.Spouses ? 1 : 0) +
            (options.SocialConnections ? 1 : 0);
        var adjacency = new Dictionary<Guid, List<Guid>>();
        foreach (var link in candidateLinks)
        {
            if (!adjacency.TryGetValue(link.FromPersonId, out var fromNeighbors))
                adjacency[link.FromPersonId] = fromNeighbors = [];
            fromNeighbors.Add(link.ToPersonId);
            if (!adjacency.TryGetValue(link.ToPersonId, out var toNeighbors))
                adjacency[link.ToPersonId] = toNeighbors = [];
            toNeighbors.Add(link.FromPersonId);
        }

        var reachable = new HashSet<Guid> { center };
        var frontier = new Queue<(Guid Id, int Depth)>();
        frontier.Enqueue((center, 0));
        while (frontier.Count > 0 && reachable.Count < MaxSnapshotPeople)
        {
            var (current, depth) = frontier.Dequeue();
            if (depth >= maxHops || !adjacency.TryGetValue(current, out var neighbors))
                continue;
            foreach (var neighbor in neighbors.Where(reachable.Add))
            {
                frontier.Enqueue((neighbor, depth + 1));
                if (reachable.Count >= MaxSnapshotPeople)
                    break;
            }
        }

        var people = new Dictionary<Guid, Person> { [center] = centerPerson };
        foreach (var personId in reachable.Where(id => id != center))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var person = ReadAuthorizedPersonInTx(con, tx, family, branch, viewer, personId);
            if (person is not null)
                people[personId] = person;
        }

        var authorizedLinks = candidateLinks
            .Where(link => people.ContainsKey(link.FromPersonId) && people.ContainsKey(link.ToPersonId))
            .ToArray();
        var visiblePeople = people.Keys.ToHashSet();
        var visibleLinks = authorizedLinks.Select(link => link.Id).ToHashSet();
        var branchGrant = new BranchVisibilityGrant(viewer, family, branch,
            MembershipState.Active, visiblePeople, visibleLinks);
        var fieldGrants = visiblePeople.Select(id => new FamilyFieldGrant(
            viewer, family, id, MembershipState.Active,
            new HashSet<ProfileField> { ProfileField.DisplayName })).ToArray();
        tx.Commit();
        return new TrustedTreeReadSnapshot(viewer, family, branch, true,
            people.Values.ToArray(), authorizedLinks, [branchGrant],
            new FieldPrivacyPolicy(family, fieldGrants));
    }

    public IReadOnlyList<GedcomExistingPersonCandidate>? LoadAuthorizedGedcomPreviewCandidates(
        Guid viewer, Guid family, Guid branch, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (viewer == Guid.Empty || family == Guid.Empty || branch == Guid.Empty)
            return null;

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: true);
        if (!IsActiveVisibilityMember(con, tx, family, viewer))
            return null;

        var (candidates, _) = LoadAuthorizedCandidatesInTx(con, tx, family, branch, viewer, cancellationToken);
        tx.Commit();
        return candidates;
    }

    public GedcomAuthorizedExportRequest? LoadAuthorizedGedcomExportRequest(
        Guid viewer, Guid family, Guid branch, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (viewer == Guid.Empty || family == Guid.Empty || branch == Guid.Empty)
            return null;

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: true);
        if (!IsActiveVisibilityMember(con, tx, family, viewer) || !HasPersonVisibilityTables(con, tx))
            return null;

        var visiblePeople = new List<GedcomExportPerson>();
        var authorizedPersonIds = new HashSet<Guid>();
        using (var cmd = Cmd(con, tx, """
            SELECT p.id, p.encrypted_name, p.living
            FROM person_visibility AS v
            JOIN person_display_name_visibility AS d
              ON d.family_id=v.family_id AND d.branch_id=v.branch_id
             AND d.principal_id=v.principal_id AND d.person_id=v.person_id
            JOIN people AS p
              ON p.family_id=v.family_id AND p.id=v.person_id
            WHERE v.family_id=$f AND v.branch_id=$b AND v.principal_id=$p
            ORDER BY p.id
            LIMIT $limit;
            """,
            ("$f", family.ToString("D")), ("$b", branch.ToString("D")),
            ("$p", viewer.ToString("D")), ("$limit", GedcomInteroperability.MaxRecords + 1)))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = Guid.ParseExact(reader.GetString(0), "D");
                var name = Decrypt(family, id, reader.GetFieldValue<byte[]>(1));
                var living = reader.GetInt64(2) != 0;
                authorizedPersonIds.Add(id);
                visiblePeople.Add(new GedcomExportPerson(new Person(id, name, living)));
            }
        }

        if (visiblePeople.Count == 0)
            return null;

        var importedPlans = ReadImportPlansInTx(con, tx, family, branch);
        var pedigreeByRelId = new Dictionary<Guid, GedcomPedigree>();
        foreach (var plan in importedPlans)
            foreach (var rel in plan.RelationshipsToAdd ?? [])
                pedigreeByRelId[rel.RelationshipId] = rel.Pedigree;
        var exportLinks = new List<GedcomExportRelationship>();
        var authorizedLinkIds = new HashSet<Guid>();

        if (IsScopedFamilyCore(con, tx, family))
        {
            if (HasRelationshipVisibilitySchema(con, tx))
            {
                foreach (var provenance in ReadVisibleScopedPublicationsInTx(con, tx, family, branch, viewer, cancellationToken)
                    .Where(p => authorizedPersonIds.Contains(p.Link.FromPersonId) &&
                                authorizedPersonIds.Contains(p.Link.ToPersonId)))
                {
                    var pedigree = pedigreeByRelId.GetValueOrDefault(provenance.Link.Id, GedcomPedigree.Birth);
                    authorizedLinkIds.Add(provenance.Link.Id);
                    exportLinks.Add(new GedcomExportRelationship(provenance.Link, pedigree, provenance));
                }
            }
        }
        else
        {
            foreach (var link in ReadBranchGedcomLegacyLinksInTx(con, tx, family, branch, viewer, pedigreeByRelId, cancellationToken)
                .Where(l => authorizedPersonIds.Contains(l.FromPersonId) &&
                            authorizedPersonIds.Contains(l.ToPersonId)))
            {
                var pedigree = pedigreeByRelId.GetValueOrDefault(link.Id, GedcomPedigree.Birth);
                authorizedLinkIds.Add(link.Id);
                exportLinks.Add(new GedcomExportRelationship(link, pedigree));
            }
        }

        var imported = AttachImportedFacts(importedPlans, authorizedPersonIds, visiblePeople, exportLinks);
        var branchGrant = new BranchVisibilityGrant(
            viewer, family, branch, MembershipState.Active, authorizedPersonIds, authorizedLinkIds);
        var fieldGrants = visiblePeople
            .Select(person =>
            {
                var fields = new HashSet<ProfileField> { ProfileField.DisplayName };
                if (person.Events?.Any(evt => evt.Kind == "BIRT") == true)
                    fields.Add(ProfileField.BirthDate);
                if (person.Events?.Any(evt => evt.Kind != "BIRT") == true ||
                    exportLinks.Any(link =>
                        (link.Link.FromPersonId == person.Person.Id || link.Link.ToPersonId == person.Person.Id) &&
                        link.FamilyEvents is { Count: > 0 }))
                    fields.Add(ProfileField.LifeEvent);
                return new FamilyFieldGrant(viewer, family, person.Person.Id, MembershipState.Active, fields);
            })
            .ToArray();
        tx.Commit();
        return new GedcomAuthorizedExportRequest(
            viewer, family, branch, visiblePeople, exportLinks, imported,
            [branchGrant], new FieldPrivacyPolicy(family, fieldGrants));
    }

    private List<GedcomImportCommitPlan> ReadImportPlansInTx(
        SqliteConnection con, SqliteTransaction tx, Guid family, Guid branch)
    {
        var plans = new List<GedcomImportCommitPlan>();
        if (Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='gedcom_imported_metadata';
            """) != 1)
            return plans;

        using var cmd = Cmd(con, tx, """
            SELECT proposal_id, encrypted_metadata
            FROM gedcom_imported_metadata
            WHERE family_id=$f AND branch_id=$b;
            """, ("$f", family.ToString("D")), ("$b", branch.ToString("D")));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!Guid.TryParseExact(reader.GetString(0), "D", out var proposalId))
                continue;
            GedcomImportCommitPlan? plan;
            try
            {
                var json = Decrypt(family, proposalId, reader.GetFieldValue<byte[]>(1), GedcomMetadataContext(branch));
                plan = JsonSerializer.Deserialize<GedcomImportCommitPlan>(json, GedcomPlanJsonOptions);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            catch (JsonException)
            {
                continue;
            }
            if (plan is null || plan.FamilyId != family || plan.BranchId != branch)
                continue;
            plans.Add(plan);
        }
        return plans;
    }

    private static List<GedcomExportSource> AttachImportedFacts(
        IReadOnlyList<GedcomImportCommitPlan> plans,
        IReadOnlySet<Guid> authorizedPeople,
        List<GedcomExportPerson> people,
        List<GedcomExportRelationship> links)
    {
        var personEvents = new Dictionary<Guid, List<GedcomExportEvent>>();
        var familyEvents = new Dictionary<Guid, List<GedcomExportEvent>>();
        var sourcesByPointer = new Dictionary<string, GedcomSourceRecord>(StringComparer.Ordinal);
        var pointerToPerson = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            foreach (var source in plan.Sources ?? [])
                if (!string.IsNullOrWhiteSpace(source.Pointer))
                    sourcesByPointer.TryAdd(source.Pointer, source);
            foreach (var source in plan.ParsedDocument?.Sources ?? [])
                if (!string.IsNullOrWhiteSpace(source.Pointer))
                    sourcesByPointer.TryAdd(source.Pointer, source);
            foreach (var person in plan.PeopleToAdd ?? [])
            {
                if (!string.IsNullOrWhiteSpace(person.SourcePointer))
                    pointerToPerson.TryAdd(person.SourcePointer, person.PersonId);
                AddPersonEvents(personEvents, authorizedPeople, person.PersonId, person.Events, sourcesByPointer, plan.FamilyId);
            }
            foreach (var merge in plan.PeopleToMerge ?? [])
            {
                if (!string.IsNullOrWhiteSpace(merge.SourcePointer))
                    pointerToPerson.TryAdd(merge.SourcePointer, merge.ExistingPersonId);
                AddPersonEvents(personEvents, authorizedPeople, merge.ExistingPersonId, merge.IncomingEvents, sourcesByPointer, plan.FamilyId);
            }
            foreach (var familyRecord in plan.ParsedDocument?.Families ?? [])
                AddFamilyEvents(familyEvents, links, authorizedPeople, pointerToPerson, familyRecord, sourcesByPointer, plan.FamilyId);
        }

        for (var i = 0; i < people.Count; i++)
        {
            if (!personEvents.TryGetValue(people[i].Person.Id, out var events) || events.Count == 0)
                continue;
            people[i] = people[i] with
            {
                Events = events,
                MediaPaths = null,
                PrivateNote = null,
                ContactInfo = null
            };
        }
        for (var i = 0; i < links.Count; i++)
        {
            if (!familyEvents.TryGetValue(links[i].Link.Id, out var events) || events.Count == 0)
                continue;
            links[i] = links[i] with { FamilyEvents = events };
        }

        var familyId = plans.Count == 0 ? Guid.Empty : plans[0].FamilyId;
        return sourcesByPointer.Values
            .Select(source => new GedcomExportSource(
                StableSourceId(familyId, source.Pointer),
                Exportable(source.Title, 200) ?? "",
                Exportable(source.Author, 200),
                Exportable(source.Publication, 200)))
            .Where(source => source.SourceId != Guid.Empty && source.Title.Length > 0 &&
                (personEvents.Values.SelectMany(events => events)
                    .SelectMany(evt => evt.Citations ?? [])
                    .Any(citation => citation.SourceId == source.SourceId) ||
                 familyEvents.Values.SelectMany(events => events)
                    .SelectMany(evt => evt.Citations ?? [])
                    .Any(citation => citation.SourceId == source.SourceId)))
            .ToList();
    }

    private static void AddPersonEvents(
        Dictionary<Guid, List<GedcomExportEvent>> target,
        IReadOnlySet<Guid> authorizedPeople,
        Guid personId,
        IReadOnlyList<GedcomEvent>? events,
        IReadOnlyDictionary<string, GedcomSourceRecord> sources,
        Guid familyId)
    {
        if (!authorizedPeople.Contains(personId) || events is null)
            return;
        if (!target.TryGetValue(personId, out var list))
            target[personId] = list = [];
        foreach (var evt in events)
        {
            if (list.Count >= 64 || !IndividualEventKinds.Contains(evt.Kind))
                continue;
            var mapped = MapEvent(evt, sources, familyId);
            if (mapped is not null)
                list.Add(mapped);
        }
    }

    private static void AddFamilyEvents(
        Dictionary<Guid, List<GedcomExportEvent>> target,
        IReadOnlyList<GedcomExportRelationship> links,
        IReadOnlySet<Guid> authorizedPeople,
        IReadOnlyDictionary<string, Guid> pointerToPerson,
        GedcomFamilyRecord family,
        IReadOnlyDictionary<string, GedcomSourceRecord> sources,
        Guid familyId)
    {
        var parents = family.Parents?
            .Select(parent => pointerToPerson.TryGetValue(parent.PersonPointer, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty && authorizedPeople.Contains(id))
            .Distinct()
            .ToArray() ?? [];
        if (parents.Length != (family.Parents?.Count ?? 0) || parents.Length == 0 || family.Events is null)
            return;
        var link = links.FirstOrDefault(candidate =>
            parents.Contains(candidate.Link.FromPersonId) && parents.Contains(candidate.Link.ToPersonId) &&
            candidate.Link.Kind is RelationKind.Spouse or RelationKind.Partner);
        if (link is null)
            return;
        if (!target.TryGetValue(link.Link.Id, out var list))
            target[link.Link.Id] = list = [];
        foreach (var evt in family.Events)
        {
            if (list.Count >= 64 || !FamilyEventKinds.Contains(evt.Kind))
                continue;
            var mapped = MapEvent(evt, sources, familyId);
            if (mapped is not null)
                list.Add(mapped);
        }
    }

    private static GedcomExportEvent? MapEvent(
        GedcomEvent evt,
        IReadOnlyDictionary<string, GedcomSourceRecord> sources,
        Guid familyId)
    {
        var citations = new List<GedcomExportCitation>();
        foreach (var citation in evt.Citations ?? [])
        {
            if (string.IsNullOrWhiteSpace(citation.SourcePointer) ||
                !sources.ContainsKey(citation.SourcePointer))
                continue;
            citations.Add(new GedcomExportCitation(
                StableSourceId(familyId, citation.SourcePointer),
                Exportable(citation.Page, 200),
                Exportable(citation.Quote, 200)));
        }
        var date = Exportable(evt.DateText, 120);
        var place = Exportable(evt.Place, 200);
        var eventType = Exportable(evt.EventType, 200);
        if (date is null && place is null && eventType is null && !evt.OccurrenceConfirmed && citations.Count == 0)
            return null;
        return new GedcomExportEvent(evt.Kind, date, place, null, citations, eventType, evt.OccurrenceConfirmed);
    }

    private static string? Exportable(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = value.Trim();
        if (text.Length is 0 || text.Length > max || text.Any(char.IsControl))
            return null;
        if (text.Contains('@') || text.Contains('\\') || text.Contains('/') ||
            text.Contains("http", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("mailto:", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("file:", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("phone", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("note", StringComparison.OrdinalIgnoreCase))
            return null;
        return text;
    }

    private static Guid StableSourceId(Guid family, string pointer)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"familytree.gedcom-source.v1|{family:D}|{pointer}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static readonly HashSet<string> IndividualEventKinds = new(StringComparer.Ordinal)
    {
        "BIRT", "DEAT", "BURI", "CREM", "ADOP", "BAPM", "CHR", "CONF", "GRAD",
        "RETI", "EMIG", "IMMI", "NATU", "CENS", "RESI", "OCCU", "EDUC", "EVEN"
    };

    private static readonly HashSet<string> FamilyEventKinds = new(StringComparer.Ordinal)
    {
        "MARR", "DIV", "DIVF", "ANUL", "ENGA", "MARB", "MARC", "MARL", "MARS", "EVEN"
    };

    public void GrantLegacyGedcomRelationshipVisibility(Guid family, Guid branch, Guid administrator,
        Guid recipient, Guid relationship)
    {
        RequireIds(family, branch, administrator, recipient, relationship);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        RequireMember(con, tx, family, administrator, administrator: true);
        RequireMember(con, tx, family, recipient, administrator: false);
        EnsureLegacyGedcomRelationshipVisibility(con, tx);
        if (IsScopedFamilyCore(con, tx, family) ||
            !LoadBranchGedcomPedigreesInTx(con, tx, family, branch).ContainsKey(relationship))
            throw new UnauthorizedAccessException("Access denied.");
        using (var cmd = Cmd(con, tx, """
            SELECT from_id, to_id FROM relationships WHERE family_id=$f AND id=$r;
            """, ("$f", family.ToString("D")), ("$r", relationship.ToString("D"))))
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read() || !Guid.TryParseExact(reader.GetString(0), "D", out var from) ||
                !Guid.TryParseExact(reader.GetString(1), "D", out var to) ||
                !HasVisibleEndpoints(con, tx, family, branch, recipient, from, to))
                throw new UnauthorizedAccessException("Access denied.");
        }
        var envelope = Encrypt(family, relationship, "gedcom-legacy-relationship-visibility-v1",
            LegacyGedcomVisibilityContext(branch, recipient));
        Exec(con, tx, """
            INSERT INTO gedcom_legacy_relationship_visibility
                (family_id,branch_id,principal_id,relationship_id,envelope)
            VALUES($f,$b,$p,$r,$e)
            ON CONFLICT(family_id,branch_id,principal_id,relationship_id)
            DO UPDATE SET envelope=excluded.envelope;
            """, ("$f", family.ToString("D")), ("$b", branch.ToString("D")),
            ("$p", recipient.ToString("D")), ("$r", relationship.ToString("D")), ("$e", envelope));
        tx.Commit();
    }

    public void RevokeLegacyGedcomRelationshipVisibility(Guid family, Guid branch, Guid administrator,
        Guid recipient, Guid relationship)
    {
        RequireIds(family, branch, administrator, recipient, relationship);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        RequireMember(con, tx, family, administrator, administrator: true);
        if (HasLegacyGedcomRelationshipVisibility(con, tx))
            Exec(con, tx, """
                DELETE FROM gedcom_legacy_relationship_visibility
                WHERE family_id=$f AND branch_id=$b AND principal_id=$p AND relationship_id=$r;
                """, ("$f", family.ToString("D")), ("$b", branch.ToString("D")),
                ("$p", recipient.ToString("D")), ("$r", relationship.ToString("D")));
        tx.Commit();
    }

    public Guid StageScopedGedcomImport(
        Guid familyId, Guid branchId, Guid submitterId,
        ReadOnlyMemory<byte> gedcom, IReadOnlyList<GedcomConflictResolution> resolutions,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(resolutions);
        RequireIds(familyId, branchId, submitterId);
        if (gedcom.Length == 0 || gedcom.Length > GedcomInteroperability.MaxBytes)
            throw new InvalidOperationException("Input absent or exceeds byte limit.");
        var snapshot = gedcom.ToArray();

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        RequireMember(con, tx, familyId, submitterId, administrator: false);
        EnsureScopedPersonSchema(con, tx);
        EnsureScopedRelationshipSchema(con, tx);
        RequireGedcomBranchAuthority(con, tx, familyId, branchId, submitterId, requireSubmit: true, requireReview: false);

        var (candidates, candidatesDigest) = LoadAuthorizedCandidatesInTx(con, tx, familyId, branchId, submitterId, cancellationToken);
        var preview = GedcomInteroperability.Preview(snapshot, candidates, cancellationToken);
        if (!preview.Valid || preview.Document is null)
            throw new InvalidOperationException(preview.Errors[0]);

        var resolutionMap = SqliteReviewedGedcomImportProvider.ValidateResolutions(
            preview.Document, preview.Matches, candidates, resolutions);
        var plan = SqliteReviewedGedcomImportProvider.BuildCommitPlan(
            familyId, branchId, preview.Document, preview.Warnings,
            resolutionMap, snapshot, candidatesDigest);

        if (plan.PeopleToAdd.Count > 0 || plan.PeopleToMerge.Count > 0)
            RequireScopedPersonPermission(con, tx, familyId, branchId, submitterId, ScopedPersonPermission.CreatePerson);
        if (plan.RelationshipsToAdd.Count > 0 && Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM scoped_relationship_grants
            WHERE family_id=$f AND branch_id=$b AND principal_id=$p AND permission='Propose';
            """, ("$f", familyId.ToString("D")), ("$b", branchId.ToString("D")), ("$p", submitterId.ToString("D"))) != 1)
            throw new UnauthorizedAccessException("Access denied.");

        var proposalId = Guid.NewGuid();
        var canonicalPayload = JsonSerializer.Serialize(plan, GedcomPlanJsonOptions);
        var payloadBinding = ComputeGedcomBinding(familyId, branchId, proposalId, submitterId, canonicalPayload);
        var encryptedPayload = Encrypt(familyId, proposalId, canonicalPayload, GedcomPayloadContext(branchId, submitterId));
        var identityEnvelope = Encrypt(familyId, proposalId, "gedcom-import-proposal.v1",
            GedcomIdentityContext(branchId, submitterId, payloadBinding, candidatesDigest));
        var stateEnvelope = Encrypt(familyId, proposalId, "gedcom-import-state.v1",
            GedcomStateContext(branchId, submitterId, "Pending", null, payloadBinding));

        Exec(con, tx, """
            INSERT INTO gedcom_import_proposals
            (id, family_id, branch_id, submitter, state, reviewer, encrypted_payload,
             payload_binding, identity_envelope, state_envelope, candidates_digest)
            VALUES($id, $family, $branch, $submitter, 'Pending', NULL, $payload,
                   $binding, $identity, $stateEnv, $digest);
            """,
            ("$id", proposalId.ToString("D")),
            ("$family", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")),
            ("$submitter", submitterId.ToString("D")),
            ("$payload", encryptedPayload),
            ("$binding", payloadBinding),
            ("$identity", identityEnvelope),
            ("$stateEnv", stateEnvelope),
            ("$digest", candidatesDigest));
        Audit(con, tx, familyId, proposalId, submitterId, "gedcom-import-staged");
        tx.Commit();
        return proposalId;
    }

    public void ApproveScopedGedcomImport(
        Guid familyId, Guid branchId, Guid reviewerId, Guid proposalId, string payloadBinding,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireIds(familyId, branchId, reviewerId, proposalId);
        if (string.IsNullOrWhiteSpace(payloadBinding))
            throw new ArgumentException("Payload binding is required.", nameof(payloadBinding));

        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        EnsureScopedPersonSchema(con, tx);
        EnsureScopedRelationshipSchema(con, tx);
        RequireMember(con, tx, familyId, reviewerId, administrator: true);
        RequireGedcomBranchAuthority(con, tx, familyId, branchId, reviewerId, requireSubmit: false, requireReview: true);

        Guid submitterId;
        string state, storedBinding, candidatesDigest;
        string? existingReviewer;
        byte[] encryptedPayload, identityEnvelope, stateEnvelope;
        using (var cmd = Cmd(con, tx, """
            SELECT submitter, state, reviewer, encrypted_payload, payload_binding,
                   identity_envelope, state_envelope, candidates_digest
            FROM gedcom_import_proposals
            WHERE id=$id AND family_id=$f AND branch_id=$b;
            """, ("$id", proposalId.ToString("D")), ("$f", familyId.ToString("D")), ("$b", branchId.ToString("D"))))
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read())
                throw new UnauthorizedAccessException("Proposal unavailable.");
            submitterId = Guid.ParseExact(reader.GetString(0), "D");
            state = reader.GetString(1);
            existingReviewer = reader.IsDBNull(2) ? null : reader.GetString(2);
            encryptedPayload = reader.GetFieldValue<byte[]>(3);
            storedBinding = reader.GetString(4);
            identityEnvelope = reader.GetFieldValue<byte[]>(5);
            stateEnvelope = reader.GetFieldValue<byte[]>(6);
            candidatesDigest = reader.GetString(7);
        }

        if (submitterId == reviewerId)
            throw new UnauthorizedAccessException("Independent moderator required.");
        if (state != "Pending")
            throw new InvalidOperationException("Proposal is no longer pending.");

        // Verify cryptographic envelopes and binding
        if (!string.Equals(Decrypt(familyId, proposalId, identityEnvelope,
                GedcomIdentityContext(branchId, submitterId, storedBinding, candidatesDigest)),
                "gedcom-import-proposal.v1", StringComparison.Ordinal) ||
            !string.Equals(Decrypt(familyId, proposalId, stateEnvelope,
                GedcomStateContext(branchId, submitterId, state, existingReviewer, storedBinding)),
                "gedcom-import-state.v1", StringComparison.Ordinal))
            throw new InvalidDataException("Proposal envelope invalid.");

        var canonicalPayload = Decrypt(familyId, proposalId, encryptedPayload, GedcomPayloadContext(branchId, submitterId));
        var recomputedBinding = ComputeGedcomBinding(familyId, branchId, proposalId, submitterId, canonicalPayload);
        if (!FixedTimeEqualsUtf8(recomputedBinding, storedBinding) ||
            !FixedTimeEqualsUtf8(payloadBinding, storedBinding))
            throw new InvalidDataException("Proposal payload binding mismatch.");

        // Recheck submitter active membership, GEDCOM authority, and candidate snapshot freshness
        RequireMember(con, tx, familyId, submitterId, administrator: false);
        RequireGedcomBranchAuthority(con, tx, familyId, branchId, submitterId, requireSubmit: true, requireReview: false);
        var (_, currentDigest) = LoadAuthorizedCandidatesInTx(con, tx, familyId, branchId, submitterId, cancellationToken);
        if (!string.Equals(currentDigest, candidatesDigest, StringComparison.Ordinal))
            throw new InvalidOperationException("Reconciliation snapshot is stale; re-stage a new preview.");

        var plan = JsonSerializer.Deserialize<GedcomImportCommitPlan>(canonicalPayload, GedcomPlanJsonOptions)
            ?? throw new InvalidDataException("Proposal commit plan invalid.");

        if (plan.PeopleToAdd.Count > 0 || plan.PeopleToMerge.Count > 0)
        {
            RequireScopedPersonPermission(con, tx, familyId, branchId, submitterId, ScopedPersonPermission.CreatePerson);
            RequireScopedPersonPermission(con, tx, familyId, branchId, reviewerId, ScopedPersonPermission.ReviewPerson);
        }
        if (plan.RelationshipsToAdd.Count > 0 &&
            (Scalar<long>(con, tx, """
                SELECT COUNT(*) FROM scoped_relationship_grants
                WHERE family_id=$f AND branch_id=$b AND principal_id=$p AND permission='Propose';
                """, ("$f", familyId.ToString("D")), ("$b", branchId.ToString("D")), ("$p", submitterId.ToString("D"))) != 1 ||
             Scalar<long>(con, tx, """
                SELECT COUNT(*) FROM scoped_relationship_grants
                WHERE family_id=$f AND branch_id=$b AND principal_id=$p AND permission='Review';
                """, ("$f", familyId.ToString("D")), ("$b", branchId.ToString("D")), ("$p", reviewerId.ToString("D"))) != 1))
            throw new UnauthorizedAccessException("Access denied.");

        // Verify reviewer visibility on merge targets
        foreach (var merge in plan.PeopleToMerge)
        {
            if (ReadAuthorizedPersonInTx(con, tx, familyId, branchId, reviewerId, merge.ExistingPersonId) is null)
                throw new UnauthorizedAccessException("Proposal unavailable.");
            if (merge.IncomingIsLiving == false)
                Exec(con, tx, "UPDATE people SET living=0 WHERE family_id=$f AND id=$p;",
                    ("$f", familyId.ToString("D")), ("$p", merge.ExistingPersonId.ToString("D")));
        }

        // Commit planned people as full sealed scoped_person_proposals + people (default-hidden!)
        foreach (var planned in plan.PeopleToAdd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Scalar<long>(con, tx, "SELECT COUNT(*) FROM people WHERE family_id=$f AND id=$p;",
                ("$f", familyId.ToString("D")), ("$p", planned.PersonId.ToString("D"))) != 0)
                throw new InvalidOperationException("Planned person already exists.");

            var person = new Person(planned.PersonId, planned.DisplayName, planned.IsLiving);
            var spId = Guid.NewGuid();
            var personPayload = Encrypt(familyId, person.Id, person.DisplayName,
                ScopedPersonContext(spId, branchId, submitterId, person.IsLiving));
            var pendingSeal = SealScopedState(familyId, branchId, spId, submitterId, person, "Pending", null, null);
            var publishedName = Encrypt(familyId, person.Id, person.DisplayName);
            var approvedSeal = SealScopedState(familyId, branchId, spId, submitterId, person, "Approved", reviewerId, publishedName);

            Exec(con, tx, "INSERT INTO people(family_id,id,encrypted_name,living) VALUES($f,$p,$name,$living);",
                ("$f", familyId.ToString("D")), ("$p", person.Id.ToString("D")),
                ("$name", publishedName), ("$living", person.IsLiving ? 1 : 0));
            Exec(con, tx, """
                INSERT INTO scoped_person_proposals
                  (id,family_id,branch_id,person_id,submitter,living,payload,state,reviewer,state_envelope)
                VALUES($id,$f,$b,$p,$author,$living,$payload,'Approved',$reviewer,$seal);
                """, ("$id", spId.ToString("D")), ("$f", familyId.ToString("D")),
                ("$b", branchId.ToString("D")), ("$p", person.Id.ToString("D")),
                ("$author", submitterId.ToString("D")), ("$living", person.IsLiving ? 1 : 0),
                ("$payload", personPayload), ("$reviewer", reviewerId.ToString("D")), ("$seal", approvedSeal));
            PersonEvent(con, tx, familyId, branchId, spId, submitterId, person, personPayload, pendingSeal, "Pending", null);
            PersonEvent(con, tx, familyId, branchId, spId, submitterId, person, personPayload, approvedSeal, "Approved", reviewerId);
            Audit(con, tx, familyId, spId, submitterId, "scoped-person-proposed");
            Audit(con, tx, familyId, spId, reviewerId, "scoped-person-approved");
        }

        // Commit planned relationships as full sealed scoped_relationship_proposals + publications (default-hidden!)
        Exec(con, tx, "INSERT OR IGNORE INTO scoped_relationship_families(family_id) VALUES($f);",
            ("$f", familyId.ToString("D")));
        foreach (var rel in plan.RelationshipsToAdd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var srId = Guid.NewGuid();
            var category = rel.Kind is RelationKind.Parent or RelationKind.Spouse or RelationKind.Partner or RelationKind.Sibling
                ? AssociationCategory.Genealogical
                : AssociationCategory.Social;
            var edge = new Relationship(rel.RelationshipId, rel.FromPersonId, rel.ToPersonId, rel.Kind, rel.Label);
            var linkPayload = Encrypt(familyId, edge.Id, JsonSerializer.Serialize(new ScopedLinkPayload(
                edge.Id, edge.FromPersonId, edge.ToPersonId, edge.Kind, edge.Label, category,
                "GEDCOM 7 moderated import", null, null,
                PersonFingerprint(con, tx, familyId, edge.FromPersonId),
                PersonFingerprint(con, tx, familyId, edge.ToPersonId))),
                LinkContext(srId, branchId, submitterId, edge.FromPersonId, edge.ToPersonId));
            var pendingSeal = SealLink(familyId, edge.Id, srId, branchId, submitterId,
                edge.FromPersonId, edge.ToPersonId, linkPayload, "Pending", null, 1, null);
            var approvedSeal = SealLink(familyId, edge.Id, srId, branchId, submitterId,
                edge.FromPersonId, edge.ToPersonId, linkPayload, "Approved", reviewerId, 2, pendingSeal);

            Exec(con, tx, """
                INSERT INTO scoped_relationship_proposals
                  (id,family_id,branch_id,relation_id,from_id,to_id,author,payload,state,reviewer,seal,identity_envelope)
                VALUES($id,$f,$b,$r,$from,$to,$author,$payload,'Approved',$reviewer,$seal,$identity);
                """, ("$id", srId.ToString("D")), ("$f", familyId.ToString("D")),
                ("$b", branchId.ToString("D")), ("$r", edge.Id.ToString("D")),
                ("$from", edge.FromPersonId.ToString("D")), ("$to", edge.ToPersonId.ToString("D")),
                ("$author", submitterId.ToString("D")), ("$payload", linkPayload),
                ("$reviewer", reviewerId.ToString("D")), ("$seal", approvedSeal),
                ("$identity", Encrypt(familyId, edge.Id, "scoped-relationship-identity-v1",
                    LinkContext(srId, branchId, submitterId, edge.FromPersonId, edge.ToPersonId))));
            Exec(con, tx, "INSERT INTO scoped_relationship_publications VALUES($f,$b,$r,$id,$payload);",
                ("$f", familyId.ToString("D")), ("$b", branchId.ToString("D")),
                ("$r", edge.Id.ToString("D")), ("$id", srId.ToString("D")), ("$payload", linkPayload));
            LinkEvent(con, tx, familyId, srId, submitterId, pendingSeal, "scoped-relationship-proposed");
            LinkEvent(con, tx, familyId, srId, reviewerId, approvedSeal, "scoped-relationship-approved");
        }

        Exec(con, tx, """
            INSERT INTO gedcom_imported_metadata(proposal_id, family_id, branch_id, encrypted_metadata)
            VALUES($proposal, $f, $branch, $meta);
            """,
            ("$proposal", proposalId.ToString("D")),
            ("$f", familyId.ToString("D")),
            ("$branch", branchId.ToString("D")),
            ("$meta", Encrypt(familyId, proposalId, canonicalPayload, GedcomMetadataContext(branchId))));

        var approvedStateEnvelope = Encrypt(familyId, proposalId, "gedcom-import-state.v1",
            GedcomStateContext(branchId, submitterId, "Approved", reviewerId.ToString("D"), storedBinding));
        Exec(con, tx, """
            UPDATE gedcom_import_proposals SET state='Approved', reviewer=$reviewer, state_envelope=$stateEnv
            WHERE id=$id AND state='Pending';
            """, ("$reviewer", reviewerId.ToString("D")), ("$stateEnv", approvedStateEnvelope),
            ("$id", proposalId.ToString("D")));
        Audit(con, tx, familyId, proposalId, reviewerId, "gedcom-import-approved");
        tx.Commit();
    }

    private Person? ReadAuthorizedPersonInTx(SqliteConnection con, SqliteTransaction tx,
        Guid family, Guid branch, Guid viewer, Guid personId)
    {
        using var cmd = Cmd(con, tx, """
            SELECT p.encrypted_name, p.living
            FROM person_visibility AS v
            JOIN person_display_name_visibility AS d
              ON d.family_id=v.family_id AND d.branch_id=v.branch_id
             AND d.principal_id=v.principal_id AND d.person_id=v.person_id
            JOIN people AS p
              ON p.family_id=v.family_id AND p.id=v.person_id
            WHERE v.family_id=$f AND v.branch_id=$b AND v.principal_id=$p AND p.id=$id;
            """,
            ("$f", family.ToString("D")), ("$b", branch.ToString("D")),
            ("$p", viewer.ToString("D")), ("$id", personId.ToString("D")));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new Person(personId, Decrypt(family, personId, reader.GetFieldValue<byte[]>(0)),
            reader.GetInt64(1) != 0);
    }

    private List<Relationship> ReadAuthorizedBranchLinksInTx(SqliteConnection con, SqliteTransaction tx,
        Guid family, Guid branch, Guid viewer, CancellationToken cancellationToken)
    {
        if (IsScopedFamilyCore(con, tx, family))
        {
            return HasRelationshipVisibilitySchema(con, tx)
                ? ReadVisibleScopedPublicationsInTx(con, tx, family, branch, viewer, cancellationToken)
                    .Select(p => p.Link).ToList()
                : [];
        }

        // Missing relationship storage yields no links; it must not throw.
        if (Scalar<long>(con, tx, """
                SELECT COUNT(*) FROM sqlite_master
                WHERE type='table' AND name='relationships';
                """) != 1)
            return [];

        var pedigrees = LoadBranchGedcomPedigreesInTx(con, tx, family, branch);
        return ReadBranchGedcomLegacyLinksInTx(con, tx, family, branch, viewer, pedigrees, cancellationToken);
    }

    private List<RelationshipProvenance> ReadVisibleScopedPublicationsInTx(
        SqliteConnection con, SqliteTransaction tx, Guid family, Guid branch, Guid viewer,
        CancellationToken cancellationToken)
    {
        var result = new List<RelationshipProvenance>();
        var ids = new List<string>();
        using (var cmd = Cmd(con, tx, """
            SELECT relation_id FROM scoped_relationship_visibility
            WHERE family_id=$f AND branch_id=$b AND principal_id=$p AND typeof(relation_id)='text'
            ORDER BY relation_id LIMIT $limit;
            """, ("$f", family.ToString("D")), ("$b", branch.ToString("D")),
            ("$p", viewer.ToString("D")), ("$limit", MaxSnapshotRelationships)))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                ids.Add(reader.GetString(0));

        foreach (var value in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty)
                continue;
            var item = ReadVisiblePublication(con, tx, family, branch, viewer, id, requireGrant: true);
            if (item is not null)
                result.Add(item);
        }
        return result;
    }

    private List<Relationship> ReadBranchGedcomLegacyLinksInTx(
        SqliteConnection con, SqliteTransaction tx, Guid family, Guid branch, Guid viewer,
        Dictionary<Guid, GedcomPedigree> branchGedcomRelIds, CancellationToken cancellationToken)
    {
        if (branchGedcomRelIds.Count == 0 || !HasLegacyGedcomRelationshipVisibility(con, tx))
            return [];

        var result = new List<Relationship>();
        using var cmd = Cmd(con, tx, """
            SELECT r.id, r.from_id, r.to_id, r.kind, r.encrypted_label, r.proposal_id, r.submitter, v.envelope
            FROM relationships AS r
            JOIN gedcom_legacy_relationship_visibility AS v
              ON v.family_id=r.family_id AND v.relationship_id=r.id
            WHERE r.family_id=$f AND v.branch_id=$b AND v.principal_id=$p
              AND EXISTS (
                SELECT 1 FROM person_visibility AS pv
                JOIN person_display_name_visibility AS pd
                  ON pd.family_id=pv.family_id AND pd.branch_id=pv.branch_id
                 AND pd.principal_id=pv.principal_id AND pd.person_id=pv.person_id
                WHERE pv.family_id=r.family_id AND pv.branch_id=v.branch_id
                  AND pv.principal_id=v.principal_id AND pv.person_id=r.from_id)
              AND EXISTS (
                SELECT 1 FROM person_visibility AS pv
                JOIN person_display_name_visibility AS pd
                  ON pd.family_id=pv.family_id AND pd.branch_id=pv.branch_id
                 AND pd.principal_id=pv.principal_id AND pd.person_id=pv.person_id
                WHERE pv.family_id=r.family_id AND pv.branch_id=v.branch_id
                  AND pv.principal_id=v.principal_id AND pv.person_id=r.to_id)
            ORDER BY r.id;
            """, ("$f", family.ToString("D")), ("$b", branch.ToString("D")), ("$p", viewer.ToString("D")));
        using var reader = cmd.ExecuteReader();
        while (reader.Read() && result.Count < MaxSnapshotRelationships)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var idText = reader.GetString(0);
            if (!Guid.TryParseExact(idText, "D", out var id) || !branchGedcomRelIds.ContainsKey(id))
                continue;
            if (Decrypt(family, id, reader.GetFieldValue<byte[]>(7), LegacyGedcomVisibilityContext(branch, viewer)) !=
                "gedcom-legacy-relationship-visibility-v1")
                continue;
            result.Add(MaterializeRelationship(family,
                Guid.Parse(reader.GetString(5)), Guid.Parse(reader.GetString(6)),
                idText, reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetFieldValue<byte[]>(4)));
        }
        return result;
    }

    private static bool HasLegacyGedcomRelationshipVisibility(SqliteConnection con, SqliteTransaction tx) =>
        Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name='gedcom_legacy_relationship_visibility';
            """) == 1;

    private static void EnsureLegacyGedcomRelationshipVisibility(SqliteConnection con, SqliteTransaction tx) =>
        Exec(con, tx, """
            CREATE TABLE IF NOT EXISTS gedcom_legacy_relationship_visibility (
                family_id TEXT NOT NULL, branch_id TEXT NOT NULL, principal_id TEXT NOT NULL,
                relationship_id TEXT NOT NULL, envelope BLOB NOT NULL,
                PRIMARY KEY(family_id,branch_id,principal_id,relationship_id),
                FOREIGN KEY(family_id,principal_id) REFERENCES memberships(family_id,principal_id),
                FOREIGN KEY(family_id,relationship_id) REFERENCES relationships(family_id,id) ON DELETE CASCADE);
            CREATE TRIGGER IF NOT EXISTS gedcom_legacy_visibility_membership_change
            AFTER UPDATE OF state ON memberships
            WHEN OLD.state <> NEW.state
            BEGIN
                DELETE FROM gedcom_legacy_relationship_visibility
                WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
            END;
            """);

    private static byte[] LegacyGedcomVisibilityContext(Guid branch, Guid viewer) =>
        [.."familytree.gedcom-legacy-relationship-visibility.v1"u8.ToArray(), ..branch.ToByteArray(), ..viewer.ToByteArray()];

    private Dictionary<Guid, GedcomPedigree> LoadBranchGedcomPedigreesInTx(
        SqliteConnection con, SqliteTransaction tx, Guid family, Guid branch)
    {
        var map = new Dictionary<Guid, GedcomPedigree>();
        if (Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='gedcom_imported_metadata';
            """) != 1)
            return map;

        using var cmd = Cmd(con, tx, """
            SELECT proposal_id, encrypted_metadata
            FROM gedcom_imported_metadata
            WHERE family_id=$f AND branch_id=$b;
            """, ("$f", family.ToString("D")), ("$b", branch.ToString("D")));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var proposalId = Guid.ParseExact(reader.GetString(0), "D");
            var json = Decrypt(family, proposalId, reader.GetFieldValue<byte[]>(1), GedcomMetadataContext(branch));
            var plan = JsonSerializer.Deserialize<GedcomImportCommitPlan>(json, GedcomPlanJsonOptions);
            if (plan is null || plan.FamilyId != family || plan.BranchId != branch)
                continue;
            foreach (var rel in plan.RelationshipsToAdd)
                map[rel.RelationshipId] = rel.Pedigree;
        }
        return map;
    }

    private (IReadOnlyList<GedcomExistingPersonCandidate> Candidates, string Digest) LoadAuthorizedCandidatesInTx(
        SqliteConnection con, SqliteTransaction tx, Guid familyId, Guid branchId, Guid principalId,
        CancellationToken cancellationToken)
    {
        var list = new List<GedcomExistingPersonCandidate>();
        var digestInput = new StringBuilder();
        if (HasPersonVisibilityTables(con, tx))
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
                ORDER BY p.id
                LIMIT $limit;
                """,
                ("$f", familyId.ToString("D")), ("$b", branchId.ToString("D")),
                ("$p", principalId.ToString("D")), ("$limit", GedcomInteroperability.MaxRecords + 1));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (list.Count >= GedcomInteroperability.MaxRecords)
                    throw new InvalidOperationException("Authorized candidate count exceeds safe bounds.");
                var idText = reader.GetString(0);
                var personId = Guid.ParseExact(idText, "D");
                var displayName = Decrypt(familyId, personId, reader.GetFieldValue<byte[]>(1));
                list.Add(new GedcomExistingPersonCandidate(idText, displayName));
                digestInput.Append(idText).Append('|').Append(displayName).Append('\n');
            }
        }

        var digestData = Encoding.UTF8.GetBytes(
            $"familytree.gedcom-candidates-digest.v1|{familyId:D}|{branchId:D}|{digestInput}");
        var digest = Convert.ToHexStringLower(HMACSHA256.HashData(_key, digestData));
        return (list, digest);
    }

    private static bool IsScopedFamilyCore(SqliteConnection con, SqliteTransaction tx, Guid familyId)
    {
        var familyText = familyId.ToString("D");
        foreach (var table in new[]
        {
            "scoped_relationship_families",
            "scoped_person_grants",
            "scoped_person_proposals",
            "scoped_person_grant_audit"
        })
        {
            if (Scalar<long>(con, tx, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$t;", ("$t", table)) == 1 &&
                Scalar<long>(con, tx, $"SELECT COUNT(*) FROM {table} WHERE family_id=$f;", ("$f", familyText)) != 0)
                return true;
        }
        return false;
    }

    private static bool HasPersonVisibilityTables(SqliteConnection con, SqliteTransaction tx) =>
        Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name IN ('person_visibility','person_display_name_visibility');
            """) == 2;

    private static void RequireGedcomBranchAuthority(SqliteConnection con, SqliteTransaction tx,
        Guid familyId, Guid branchId, Guid principalId, bool requireSubmit, bool requireReview)
    {
        if (Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='gedcom_branch_authority';
            """) != 1 ||
            Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM gedcom_branch_authority
            WHERE family_id=$f AND branch_id=$b AND principal_id=$p
              AND ($sub=0 OR can_submit=1) AND ($rev=0 OR can_review=1);
            """,
            ("$f", familyId.ToString("D")), ("$b", branchId.ToString("D")), ("$p", principalId.ToString("D")),
            ("$sub", requireSubmit ? 1 : 0), ("$rev", requireReview ? 1 : 0)) != 1)
            throw new UnauthorizedAccessException("Branch authority required.");
    }

    private string ComputeGedcomBinding(Guid familyId, Guid branchId, Guid proposalId,
        Guid submitterId, string canonicalPayload) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(
            $"familytree.gedcom-import-binding.v1|{familyId:D}|{branchId:D}|{proposalId:D}|{submitterId:D}|{canonicalPayload}")));

    private static bool FixedTimeEqualsUtf8(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static byte[] GedcomPayloadContext(Guid branchId, Guid submitterId) =>
        [.."familytree.gedcom-import-payload.v1"u8.ToArray(), ..branchId.ToByteArray(), ..submitterId.ToByteArray()];

    private static byte[] GedcomMetadataContext(Guid branchId) =>
        [.."familytree.gedcom-import-metadata.v1"u8.ToArray(), ..branchId.ToByteArray()];

    private static byte[] GedcomIdentityContext(Guid branchId, Guid submitterId,
        string payloadBinding, string candidatesDigest) =>
        [.."familytree.gedcom-import-identity.v1"u8.ToArray(), ..branchId.ToByteArray(), ..submitterId.ToByteArray(),
         ..Encoding.UTF8.GetBytes(payloadBinding), ..Encoding.UTF8.GetBytes(candidatesDigest)];

    private static byte[] GedcomStateContext(Guid branchId, Guid submitterId,
        string state, string? reviewerId, string payloadBinding) =>
        [.."familytree.gedcom-import-state.v1"u8.ToArray(), ..branchId.ToByteArray(), ..submitterId.ToByteArray(),
         ..Encoding.UTF8.GetBytes($"{state}|{reviewerId ?? ""}|{payloadBinding}")];
}
