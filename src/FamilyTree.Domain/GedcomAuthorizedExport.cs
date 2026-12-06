using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FamilyTree.Domain;

public sealed record GedcomExportCitation(Guid SourceId, string? Page = null, string? Quote = null);
public sealed record GedcomExportEvent(string Kind, string? DateText = null, string? Place = null,
    string? Description = null, IReadOnlyList<GedcomExportCitation>? Citations = null,
    string? EventType = null, bool OccurrenceConfirmed = false);
public sealed record GedcomExportSource(Guid SourceId, string Title, string? Author = null,
    string? Publication = null);
public sealed record GedcomExportPerson(Person Person, string? Sex = null, bool IsMinor = false,
    IReadOnlyList<GedcomExportEvent>? Events = null, IReadOnlyList<GedcomExportCitation>? Citations = null,
    IReadOnlyList<string>? MediaPaths = null, string? PrivateNote = null, string? ContactInfo = null);
public sealed record GedcomExportRelationship(Relationship Link, GedcomPedigree Pedigree = GedcomPedigree.Birth,
    RelationshipProvenance? Provenance = null, IReadOnlyList<GedcomExportEvent>? FamilyEvents = null,
    IReadOnlyList<GedcomExportCitation>? Citations = null);

public sealed record GedcomAuthorizedExportRequest(
    Guid ViewerId,
    Guid FamilyId,
    Guid BranchId,
    IReadOnlyList<GedcomExportPerson> People,
    IReadOnlyList<GedcomExportRelationship> Relationships,
    IReadOnlyList<GedcomExportSource> Sources,
    IReadOnlyList<BranchVisibilityGrant> TrustedBranchGrants,
    FieldPrivacyPolicy TrustedFieldPolicy);

public sealed record GedcomSidecarPersonMetadata(string Pointer, string VisibilityScope,
    IReadOnlyList<string> AuthorizedFields);
public sealed record GedcomSidecarCoupleLink(string FamilyPointer, string FromPointer,
    string ToPointer, string Kind);
public sealed record GedcomSidecarSiblingLink(string FromPointer, string ToPointer,
    string? Label, string? Citation, string? StartDate, string? EndDate);
public sealed record GedcomSidecarSocialLink(string FromPointer, string ToPointer, string Kind,
    string? Label, string? Citation, string? StartDate, string? EndDate);
public sealed record GedcomSidecarProvenance(string FromPointer, string ToPointer, string Kind,
    string Pedigree, string Citation, string? StartDate, string? EndDate);

public sealed record GedcomExportSidecar(
    string SchemaVersion,
    string GedcomVersion,
    IReadOnlyList<GedcomSidecarPersonMetadata> PeopleMetadata,
    IReadOnlyList<GedcomSidecarCoupleLink> CoupleLinks,
    IReadOnlyList<GedcomSidecarSiblingLink> SiblingLinks,
    IReadOnlyList<GedcomSidecarSocialLink> SocialLinks,
    IReadOnlyList<GedcomSidecarProvenance> Provenance);

public sealed record GedcomAuthorizedExportResult(
    string GedcomText,
    GedcomExportSidecar Sidecar,
    string SidecarJson,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Deny-by-default GEDCOM 7.0 exporter with versioned JSON sidecar.
/// Emits only records, links, dates, events, and sources explicitly authorized
/// for the active principal's branch and field privacy policy. Never emits
/// hidden people, hidden links, restricted dates, private notes, contacts, or media.
/// </summary>
public static class GedcomAuthorizedExporter
{
    public const string SidecarSchemaVersion = "familytree.gedcom-sidecar.v1";
    private const int MaxInputPeople = 10_000;
    private const int MaxInputRelationships = 20_000;
    private const int MaxSidecarBytes = 256_000;

    private const string PrivacyOmissionWarning =
        "Media, private notes, contact details, and unauthorized records or fields are omitted from GEDCOM export.";
    private const string SidecarWarning =
        "Application-specific social links, provenance citations, and visibility metadata require the versioned JSON sidecar for lossless backup.";

    private static readonly HashSet<string> StandardGedcom7Roles = new(StringComparer.Ordinal)
    {
        "CHIL", "CLERGY", "FATH", "FRIEND", "GODP", "HUSB", "MOTH", "MULTIPLE",
        "NGHBR", "OFFICIATOR", "PARENT", "SPOU", "WIFE", "WITN", "OTHER"
    };

    private static readonly HashSet<string> AttributePayloadTags = new(StringComparer.Ordinal)
    {
        "OCCU", "EDUC", "RESI", "EVEN", "CAST", "DSCR", "IDNO", "NATI", "NMR", "PROP", "RELI", "SSN", "TITL"
    };

    private static (string Role, string? Phrase) NormalizeGedcom7Role(string role, string? phrase)
    {
        var upper = role.Trim().ToUpperInvariant();
        if (upper == "NEIGHBOR")
            return ("NGHBR", phrase);
        if (StandardGedcom7Roles.Contains(upper))
            return (upper, phrase);
        var label = char.ToUpperInvariant(role.Trim()[0]) + role.Trim()[1..].ToLowerInvariant();
        var mergedPhrase = string.IsNullOrWhiteSpace(phrase) ? label : $"{label}: {phrase.Trim()}";
        if (mergedPhrase.Length > 200)
            mergedPhrase = mergedPhrase[..200];
        return ("OTHER", mergedPhrase);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static async Task<GedcomAuthorizedExportResult> ExportAuthorizedAsync(
        GedcomAuthorizedExportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.People);
        ArgumentNullException.ThrowIfNull(request.Relationships);
        ArgumentNullException.ThrowIfNull(request.Sources);
        ArgumentNullException.ThrowIfNull(request.TrustedBranchGrants);
        ArgumentNullException.ThrowIfNull(request.TrustedFieldPolicy);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.ViewerId == Guid.Empty || request.FamilyId == Guid.Empty ||
            request.BranchId == Guid.Empty || request.TrustedFieldPolicy.FamilyId != request.FamilyId)
            throw new UnauthorizedAccessException("Valid family, branch, viewer, and matching field policy are required.");

        if (request.People.Count > MaxInputPeople ||
            request.Relationships.Count > MaxInputRelationships ||
            request.Sources.Count > GedcomInteroperability.MaxRecords)
            throw new InvalidOperationException("Export input exceeds safe bounds.");

        var branchAuth = new BranchScopedAuthorization(
            request.ViewerId, request.FamilyId, request.BranchId, request.TrustedBranchGrants);
        var fieldPolicy = request.TrustedFieldPolicy;

        var seenPeopleIds = new HashSet<Guid>();
        var visiblePeople = new List<GedcomExportPerson>();
        foreach (var entry in request.People)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is null || entry.Person is null || entry.Person.Id == Guid.Empty ||
                !seenPeopleIds.Add(entry.Person.Id))
                throw new InvalidOperationException("Export contains malformed or duplicate people.");

            if (await branchAuth.CanSeePersonAsync(request.ViewerId, entry.Person.Id, cancellationToken) &&
                fieldPolicy.CanRead(request.ViewerId, entry.Person.Id, ProfileField.DisplayName))
            {
                if (visiblePeople.Count >= GedcomInteroperability.MaxRecords)
                    throw new InvalidOperationException("Exported people exceed safe bounds.");
                var canSeeMinor = !entry.IsMinor ||
                    fieldPolicy.CanRead(request.ViewerId, entry.Person.Id, ProfileField.MinorDetails);
                var safeSex = canSeeMinor && entry.Sex is "M" or "F" or "X" or "U" ? entry.Sex : null;
                visiblePeople.Add(entry with { Sex = safeSex });
            }
        }

        visiblePeople.Sort((a, b) => a.Person.Id.CompareTo(b.Person.Id));
        var pointerByPersonId = new Dictionary<Guid, string>(visiblePeople.Count);
        var personById = new Dictionary<Guid, GedcomExportPerson>(visiblePeople.Count);
        for (var i = 0; i < visiblePeople.Count; i++)
        {
            var id = visiblePeople[i].Person.Id;
            pointerByPersonId[id] = $"@I{i + 1}@";
            personById[id] = visiblePeople[i];
        }

        var sourceById = new Dictionary<Guid, GedcomExportSource>();
        foreach (var src in request.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (src is null || src.SourceId == Guid.Empty ||
                !GedcomInteroperability.IsSafeText(src.Title) ||
                (src.Author is not null && !GedcomInteroperability.IsSafeText(src.Author)) ||
                (src.Publication is not null && !GedcomInteroperability.IsSafeText(src.Publication)) ||
                !sourceById.TryAdd(src.SourceId, src))
                throw new InvalidOperationException("Export contains malformed or duplicate sources.");
        }

        var seenRelIds = new HashSet<Guid>();
        var visibleRels = new List<GedcomExportRelationship>();
        foreach (var rel in request.Relationships)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rel is null || rel.Link is null || rel.Link.Id == Guid.Empty ||
                rel.Link.FromPersonId == Guid.Empty || rel.Link.ToPersonId == Guid.Empty ||
                rel.Link.FromPersonId == rel.Link.ToPersonId ||
                !seenRelIds.Add(rel.Link.Id))
                throw new InvalidOperationException("Export contains malformed or duplicate relationships.");

            if (pointerByPersonId.ContainsKey(rel.Link.FromPersonId) &&
                pointerByPersonId.ContainsKey(rel.Link.ToPersonId) &&
                await branchAuth.CanSeeRelationshipAsync(request.ViewerId, rel.Link, cancellationToken))
            {
                visibleRels.Add(rel);
            }
        }

        visibleRels.Sort((a, b) => a.Link.Id.CompareTo(b.Link.Id));

        var usedSourcePointers = new Dictionary<Guid, string>();
        string RegisterSource(Guid sourceId)
        {
            if (!sourceById.ContainsKey(sourceId))
                throw new InvalidOperationException("Authorized citation references an unknown source.");
            if (!usedSourcePointers.TryGetValue(sourceId, out var ptr))
            {
                ptr = $"@S{usedSourcePointers.Count + 1}@";
                usedSourcePointers[sourceId] = ptr;
            }
            return ptr;
        }

        IReadOnlyList<GedcomSourceCitation> MapCitations(IReadOnlyList<GedcomExportCitation>? raw)
        {
            if (raw is null || raw.Count == 0) return [];
            var mapped = new List<GedcomSourceCitation>(raw.Count);
            foreach (var c in raw)
            {
                if (c is null || (c.Page is not null && !GedcomInteroperability.IsSafeText(c.Page, 200)) ||
                    (c.Quote is not null && !GedcomInteroperability.IsSafeText(c.Quote)))
                    throw new InvalidOperationException("Export contains malformed citation.");
                mapped.Add(new(RegisterSource(c.SourceId), c.Page?.Trim(),
                    c.Quote is null ? [] : [c.Quote.Trim()]));
            }
            return mapped;
        }

        bool CanReadMinor(GedcomExportPerson person) =>
            !person.IsMinor || fieldPolicy.CanRead(request.ViewerId, person.Person.Id, ProfileField.MinorDetails);

        bool CanReadBirthDate(GedcomExportPerson person) =>
            CanReadMinor(person) && fieldPolicy.CanRead(request.ViewerId, person.Person.Id, ProfileField.BirthDate);

        bool CanReadLifeEvents(GedcomExportPerson person) =>
            CanReadMinor(person) && fieldPolicy.CanRead(request.ViewerId, person.Person.Id, ProfileField.LifeEvent);

        foreach (var rel in visibleRels)
        {
            if (rel.Provenance is not null &&
                (rel.Provenance.FamilyId != request.FamilyId ||
                 rel.Provenance.BranchId != request.BranchId ||
                 rel.Provenance.Link.Id != rel.Link.Id))
                throw new UnauthorizedAccessException("Relationship provenance scope does not match export scope.");
        }

        GedcomEvent ValidateAndMapEvent(GedcomExportEvent evt, HashSet<string> allowedKinds,
            bool allowDate, bool allowDetails, bool allowCitations = true)
        {
            if (evt is null || !allowedKinds.Contains(evt.Kind))
                throw new InvalidOperationException("Export contains unsupported event tag.");
            var date = allowDate ? evt.DateText?.Trim() : null;
            var place = allowDetails ? evt.Place?.Trim() : null;
            var desc = allowDetails ? evt.Description?.Trim() : null;
            var evtType = allowDetails ? evt.EventType?.Trim() : null;
            if ((date is not null && !GedcomInteroperability.IsSafeText(date, 120)) ||
                (place is not null && !GedcomInteroperability.IsSafeText(place)) ||
                (desc is not null && !GedcomInteroperability.IsSafeText(desc)) ||
                (evtType is not null && !GedcomInteroperability.IsSafeText(evtType, 200)))
                throw new InvalidOperationException("Export contains unsafe event text.");
            var cites = allowDetails && allowCitations ? MapCitations(evt.Citations) : [];
            return new(evt.Kind, date, place, desc, cites, evtType, allowDetails && evt.OccurrenceConfirmed);
        }

        // Group authorized genealogical links into GEDCOM FAM records and collect social links/provenance.
        var familyUnits = new List<FamilyUnit>();
        var socialByFrom = new Dictionary<Guid, List<GedcomAssociation>>();
        var sidecarCouples = new List<(FamilyUnit Unit, Guid FromId, Guid ToId, string Kind)>();
        var sidecarSiblings = new List<GedcomSidecarSiblingLink>();
        var sidecarSocial = new List<GedcomSidecarSocialLink>();
        var sidecarProvenance = new List<GedcomSidecarProvenance>();

        FamilyUnit GetOrCreateCoupleFamily(Guid first, Guid second)
        {
            var a = first.CompareTo(second) <= 0 ? first : second;
            var b = first.CompareTo(second) <= 0 ? second : first;
            var existing = familyUnits.FirstOrDefault(u => u.IsExplicitCouple && u.ParentIds.Count == 2 &&
                u.ParentIds.Contains(a) && u.ParentIds.Contains(b));
            if (existing is not null) return existing;
            var created = new FamilyUnit([a, b], isExplicitCouple: true);
            familyUnits.Add(created);
            return created;
        }

        FamilyUnit AttachChildWithPedigree(List<Guid> parentIds, bool isExplicitCouple, Guid childId, GedcomPedigree pedigree)
        {
            var candidate = familyUnits.FirstOrDefault(u =>
                u.IsExplicitCouple == isExplicitCouple &&
                u.ParentIds.Count == parentIds.Count &&
                parentIds.All(u.ParentIds.Contains) &&
                !u.Children.Any(c => c.PersonId == childId && c.Pedigree != pedigree));
            if (candidate is null)
            {
                candidate = new FamilyUnit(parentIds, isExplicitCouple);
                familyUnits.Add(candidate);
            }
            if (!candidate.Children.Any(c => c.PersonId == childId && c.Pedigree == pedigree))
                candidate.Children.Add((childId, pedigree));
            return candidate;
        }

        foreach (var rel in visibleRels.Where(r => r.Link.Kind is RelationKind.Spouse or RelationKind.Partner))
        {
            var unit = GetOrCreateCoupleFamily(rel.Link.FromPersonId, rel.Link.ToPersonId);
            sidecarCouples.Add((unit, rel.Link.FromPersonId, rel.Link.ToPersonId, rel.Link.Kind.ToString()));
            var p1 = personById[rel.Link.FromPersonId];
            var p2 = personById[rel.Link.ToPersonId];
            var allowPairEvents = CanReadLifeEvents(p1) && CanReadLifeEvents(p2);
            if (allowPairEvents)
            {
                if (rel.FamilyEvents is not null)
                    foreach (var evt in rel.FamilyEvents)
                        unit.Events.Add(ValidateAndMapEvent(evt, GedcomInteroperability.FamilyEventTags,
                            allowDate: true, allowDetails: true));
                if (rel.Citations is not null)
                    unit.Citations.AddRange(MapCitations(rel.Citations));
                if (rel.Provenance is not null)
                    sidecarProvenance.Add(new(
                        pointerByPersonId[rel.Link.FromPersonId],
                        pointerByPersonId[rel.Link.ToPersonId],
                        rel.Link.Kind.ToString(),
                        rel.Pedigree.ToString(),
                        rel.Provenance.Citation,
                        rel.Provenance.StartDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                        rel.Provenance.EndDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
            }
        }

        // Preserve explicit sibling links in sidecar without inventing unknown parents.
        foreach (var rel in visibleRels.Where(r => r.Link.Kind == RelationKind.Sibling))
        {
            var p1 = personById[rel.Link.FromPersonId];
            var p2 = personById[rel.Link.ToPersonId];
            var allowMinor = CanReadMinor(p1) && CanReadMinor(p2);
            var safeLabel = allowMinor && rel.Link.Label is not null ? rel.Link.Label.Trim() : null;
            if (safeLabel is not null && !GedcomInteroperability.IsSafeText(safeLabel, 200))
                throw new InvalidOperationException("Export contains unsafe relationship label.");
            var prov = allowMinor && CanReadLifeEvents(p1) && CanReadLifeEvents(p2) ? rel.Provenance : null;
            sidecarSiblings.Add(new(
                pointerByPersonId[rel.Link.FromPersonId],
                pointerByPersonId[rel.Link.ToPersonId],
                safeLabel,
                prov?.Citation,
                prov?.StartDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                prov?.EndDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
        }

        // Group visible parent edges per child; only pair co-parents into one FAM
        // when an authorized Spouse/Partner link exists between them.
        var parentEdgesByChild = visibleRels
            .Where(r => r.Link.Kind == RelationKind.Parent)
            .GroupBy(r => r.Link.ToPersonId)
            .OrderBy(g => g.Key);

        foreach (var childGroup in parentEdgesByChild)
        {
            var childId = childGroup.Key;
            var parents = childGroup.OrderBy(e => e.Link.FromPersonId).ToArray();
            foreach (var pEdge in parents.Where(e =>
                e.Provenance is not null &&
                CanReadLifeEvents(personById[e.Link.FromPersonId]) &&
                CanReadLifeEvents(personById[e.Link.ToPersonId])))
            {
                sidecarProvenance.Add(new(
                    pointerByPersonId[pEdge.Link.FromPersonId],
                    pointerByPersonId[pEdge.Link.ToPersonId],
                    pEdge.Link.Kind.ToString(),
                    pEdge.Pedigree.ToString(),
                    pEdge.Provenance!.Citation,
                    pEdge.Provenance.StartDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    pEdge.Provenance.EndDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
            }

            var remaining = parents.ToList();
            while (remaining.Count > 0)
            {
                var first = remaining[0];
                remaining.RemoveAt(0);
                var paired = remaining.FirstOrDefault(other =>
                    other.Link.FromPersonId != first.Link.FromPersonId &&
                    other.Pedigree == first.Pedigree &&
                    familyUnits.Any(u => u.IsExplicitCouple && u.ParentIds.Count == 2 &&
                        u.ParentIds.Contains(first.Link.FromPersonId) &&
                        u.ParentIds.Contains(other.Link.FromPersonId)));
                void AttachParentCitations(FamilyUnit targetUnit, GedcomExportRelationship parentEdge)
                {
                    if (parentEdge.Citations is { Count: > 0 } &&
                        CanReadLifeEvents(personById[parentEdge.Link.FromPersonId]) &&
                        CanReadLifeEvents(personById[parentEdge.Link.ToPersonId]))
                        targetUnit.Citations.AddRange(MapCitations(parentEdge.Citations));
                }

                if (paired is not null)
                {
                    remaining.Remove(paired);
                    var a = first.Link.FromPersonId.CompareTo(paired.Link.FromPersonId) <= 0
                        ? first.Link.FromPersonId : paired.Link.FromPersonId;
                    var b = a == first.Link.FromPersonId ? paired.Link.FromPersonId : first.Link.FromPersonId;
                    var unit = AttachChildWithPedigree([a, b], isExplicitCouple: true, childId, first.Pedigree);
                    AttachParentCitations(unit, first);
                    AttachParentCitations(unit, paired);
                }
                else
                {
                    var unit = AttachChildWithPedigree([first.Link.FromPersonId], isExplicitCouple: false, childId, first.Pedigree);
                    AttachParentCitations(unit, first);
                }
            }
        }

        // Social links stay strictly in ASSO + sidecar, never FAM.
        foreach (var rel in visibleRels.Where(r => r.Link.Kind is RelationKind.Friend
            or RelationKind.Neighbor or RelationKind.Mentor or RelationKind.Other))
        {
            var fromPerson = personById[rel.Link.FromPersonId];
            var toPerson = personById[rel.Link.ToPersonId];
            var allowMinorDetails = CanReadMinor(fromPerson) && CanReadMinor(toPerson);
            var safeLabel = allowMinorDetails && rel.Link.Label is not null ? rel.Link.Label.Trim() : null;
            if (safeLabel is not null && !GedcomInteroperability.IsSafeText(safeLabel, 200))
                throw new InvalidOperationException("Export contains unsafe relationship label.");

            var fromPtr = pointerByPersonId[rel.Link.FromPersonId];
            var toPtr = pointerByPersonId[rel.Link.ToPersonId];
            var (gedRole, gedPhrase) = NormalizeGedcom7Role(rel.Link.Kind.ToString(), safeLabel);
            if (!socialByFrom.TryGetValue(rel.Link.FromPersonId, out var list))
            {
                list = [];
                socialByFrom[rel.Link.FromPersonId] = list;
            }
            list.Add(new GedcomAssociation(toPtr, gedRole, gedPhrase));
            var prov = allowMinorDetails && CanReadLifeEvents(fromPerson) && CanReadLifeEvents(toPerson)
                ? rel.Provenance : null;
            sidecarSocial.Add(new(
                fromPtr, toPtr, rel.Link.Kind.ToString(), safeLabel,
                prov?.Citation,
                prov?.StartDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                prov?.EndDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
        }

        var famsByPerson = new Dictionary<Guid, List<string>>();
        var famcByPerson = new Dictionary<Guid, List<GedcomFamilyChildLink>>();
        var builtFamilies = new List<GedcomFamilyRecord>(familyUnits.Count);
        var pointerByUnit = new Dictionary<FamilyUnit, string>(familyUnits.Count);

        for (var i = 0; i < familyUnits.Count; i++)
        {
            var famPtr = $"@F{i + 1}@";
            var unit = familyUnits[i];
            pointerByUnit[unit] = famPtr;
            var roles = AssignParentRoles(unit.ParentIds, personById, pointerByPersonId);
            foreach (var parentId in unit.ParentIds)
            {
                if (!famsByPerson.TryGetValue(parentId, out var fl))
                    famsByPerson[parentId] = fl = [];
                fl.Add(famPtr);
            }
            var children = new List<GedcomFamilyChild>(unit.Children.Count);
            foreach (var (childId, pedigree) in unit.Children.OrderBy(c => c.PersonId))
            {
                children.Add(new(pointerByPersonId[childId], pedigree));
                if (!famcByPerson.TryGetValue(childId, out var cl))
                    famcByPerson[childId] = cl = [];
                cl.Add(new(famPtr, pedigree));
            }
            builtFamilies.Add(new(famPtr, roles, children, unit.Events, unit.Citations));
        }

        var builtPeople = new List<GedcomPersonRecord>(visiblePeople.Count);
        var sidecarPeople = new List<GedcomSidecarPersonMetadata>(visiblePeople.Count);
        foreach (var entry in visiblePeople)
        {
            var id = entry.Person.Id;
            var ptr = pointerByPersonId[id];
            if (!GedcomInteroperability.IsSafeName(entry.Person.DisplayName))
                throw new InvalidOperationException("Authorized display name cannot be safely exported.");

            var allowBirth = CanReadBirthDate(entry);
            var allowEvents = CanReadLifeEvents(entry);
            var allowedFields = new List<string> { nameof(ProfileField.DisplayName) };
            if (allowBirth) allowedFields.Add(nameof(ProfileField.BirthDate));
            if (allowEvents) allowedFields.Add(nameof(ProfileField.LifeEvent));

            var exportedEvents = new List<GedcomEvent>();
            if (entry.Events is not null)
            {
                foreach (var evt in entry.Events)
                {
                    if (evt.Kind == "BIRT")
                    {
                        var mapped = ValidateAndMapEvent(evt, GedcomInteroperability.IndividualEventTags,
                            allowDate: allowBirth, allowDetails: allowEvents, allowCitations: allowBirth);
                        if (mapped.DateText is not null || mapped.Place is not null ||
                            mapped.Description is not null || mapped.EventType is not null ||
                            mapped.OccurrenceConfirmed || mapped.Citations.Count > 0)
                            exportedEvents.Add(mapped);
                    }
                    else if (allowEvents)
                    {
                        exportedEvents.Add(ValidateAndMapEvent(evt, GedcomInteroperability.IndividualEventTags,
                            allowDate: true, allowDetails: true));
                    }
                }
            }

            var personCitations = allowEvents ? MapCitations(entry.Citations) : [];

            builtPeople.Add(new GedcomPersonRecord(
                ptr,
                GedcomInteroperability.FormatDisplayName(entry.Person.DisplayName),
                entry.Person.DisplayName.Trim(),
                entry.Sex,
                exportedEvents,
                famcByPerson.GetValueOrDefault(id) ?? [],
                famsByPerson.GetValueOrDefault(id) ?? [],
                socialByFrom.GetValueOrDefault(id) ?? [],
                personCitations));

            sidecarPeople.Add(new(ptr, nameof(Visibility.BranchMembers), allowedFields));
        }

        var builtSources = usedSourcePointers
            .OrderBy(kvp => kvp.Value, StringComparer.Ordinal)
            .Select(kvp =>
            {
                var s = sourceById[kvp.Key];
                return new GedcomSourceRecord(kvp.Value, s.Title.Trim(), s.Author?.Trim(), s.Publication?.Trim());
            })
            .ToArray();

        var doc = new GedcomDocument(GedcomVersion.Gedcom70, builtPeople, builtFamilies, builtSources);
        var gedcomText = ExportDocument(doc, cancellationToken);

        var mappedCouples = sidecarCouples
            .Select(c => new GedcomSidecarCoupleLink(
                pointerByUnit[c.Unit], pointerByPersonId[c.FromId], pointerByPersonId[c.ToId], c.Kind))
            .ToArray();

        var sidecar = new GedcomExportSidecar(
            SidecarSchemaVersion, "7.0", sidecarPeople, mappedCouples,
            sidecarSiblings, sidecarSocial, sidecarProvenance);
        var sidecarJson = JsonSerializer.Serialize(sidecar, JsonOptions);
        if (Encoding.UTF8.GetByteCount(sidecarJson) > MaxSidecarBytes)
            throw new InvalidOperationException("Exported sidecar JSON exceeds safe bounds.");
        var warnings = new List<string> { PrivacyOmissionWarning, SidecarWarning };

        return new GedcomAuthorizedExportResult(gedcomText, sidecar, sidecarJson, warnings);
    }

    public static string ExportDocument(GedcomDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();

        // Synthesize deterministic @S...@ source records for any legacy inline citations.
        var existingSourceIds = document.Sources.Select(s => s.Pointer).ToHashSet(StringComparer.Ordinal);
        var inlineSources = new Dictionary<string, string>(StringComparer.Ordinal);
        var extraSources = new List<GedcomSourceRecord>();
        string ResolveCitationPointer(GedcomSourceCitation citation)
        {
            if (!string.IsNullOrEmpty(citation.SourcePointer))
                return citation.SourcePointer;
            var title = citation.Quotes.Count > 0 ? citation.Quotes[0] : "Legacy inline citation";
            if (!inlineSources.TryGetValue(title, out var ptr))
            {
                var n = inlineSources.Count + 1;
                do { ptr = $"@S_INLINE_{n++}@"; } while (!existingSourceIds.Add(ptr));
                inlineSources[title] = ptr;
                extraSources.Add(new GedcomSourceRecord(ptr, title));
            }
            return ptr;
        }

        var sb = new StringBuilder();
        void Line(string text)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (text.Length > GedcomInteroperability.MaxLineLength ||
                text.Any(char.IsControl) ||
                sb.Length + text.Length + 1 > GedcomInteroperability.MaxBytes)
                throw new InvalidOperationException("Exported GEDCOM exceeds safe bounds or contains control characters.");
            sb.Append(text).Append('\n');
        }

        void WriteCitations(int level, IReadOnlyList<GedcomSourceCitation> citations)
        {
            foreach (var c in citations)
            {
                var pointer = ResolveCitationPointer(c);
                Line($"{level} SOUR {pointer}");
                if (!string.IsNullOrWhiteSpace(c.Page))
                    Line($"{level + 1} PAGE {c.Page}");
                var retainedQuotes = (string.IsNullOrEmpty(c.SourcePointer) ? c.Quotes.Skip(1) : c.Quotes)
                    .Where(q => !string.IsNullOrWhiteSpace(q))
                    .ToArray();
                if (retainedQuotes.Length > 0)
                {
                    Line($"{level + 1} DATA");
                    foreach (var quote in retainedQuotes)
                        Line($"{level + 2} TEXT {quote}");
                }
            }
        }

        void WriteEvents(IReadOnlyList<GedcomEvent> events, IReadOnlyList<GedcomFamilyChildLink>? childLinks = null)
        {
            var emittedAdoptionSelectors = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in events)
            {
                var allowPayload = !string.IsNullOrWhiteSpace(e.Description) && AttributePayloadTags.Contains(e.Kind);
                var payload = allowPayload ? $" {e.Description}" : (e.OccurrenceConfirmed ? " Y" : "");
                Line($"1 {e.Kind}{payload}");
                var typeValue = !string.IsNullOrWhiteSpace(e.EventType)
                    ? e.EventType
                    : (!allowPayload && !string.IsNullOrWhiteSpace(e.Description) ? e.Description : null);
                if (!string.IsNullOrWhiteSpace(typeValue))
                    Line($"2 TYPE {typeValue}");
                if (!string.IsNullOrWhiteSpace(e.DateText))
                    Line($"2 DATE {e.DateText}");
                if (!string.IsNullOrWhiteSpace(e.Place))
                    Line($"2 PLAC {e.Place}");
                if (e.Kind == "ADOP" && e.AdoptionFamilyPointer is not null)
                {
                    emittedAdoptionSelectors.Add(e.AdoptionFamilyPointer);
                    Line($"2 FAMC {e.AdoptionFamilyPointer}");
                    if (e.AdoptedBy != GedcomAdoptedBy.Both)
                        Line($"3 ADOP {(e.AdoptedBy == GedcomAdoptedBy.Husband ? "HUSB" : "WIFE")}");
                }
                WriteCitations(2, e.Citations);
            }

            if (childLinks is not null)
            {
                foreach (var adopted in childLinks.Where(l =>
                    l.Pedigree == GedcomPedigree.Adopted &&
                    l.AdoptedBy != GedcomAdoptedBy.Both &&
                    emittedAdoptionSelectors.Add(l.FamilyPointer)))
                {
                    Line("1 ADOP");
                    Line($"2 FAMC {adopted.FamilyPointer}");
                    Line($"3 ADOP {(adopted.AdoptedBy == GedcomAdoptedBy.Husband ? "HUSB" : "WIFE")}");
                }
            }
        }

        Line("0 HEAD");
        Line("1 GEDC");
        Line("2 VERS 7.0");
        Line("1 SOUR FamilyTree");

        foreach (var p in document.People)
        {
            Line($"0 {p.Pointer} INDI");
            Line($"1 NAME {p.RawName}");
            if (p.Sex is not null)
                Line($"1 SEX {p.Sex}");
            WriteEvents(p.Events, p.ChildOfFamilies);
            foreach (var fams in p.SpouseOfFamilies)
                Line($"1 FAMS {fams}");
            foreach (var famc in p.ChildOfFamilies)
            {
                Line($"1 FAMC {famc.FamilyPointer}");
                if (famc.Pedigree != GedcomPedigree.Birth)
                    Line($"2 PEDI {famc.Pedigree.ToString().ToUpperInvariant()}");
            }
            foreach (var assoc in p.Associations)
            {
                var (role, phrase) = NormalizeGedcom7Role(assoc.Role, assoc.Phrase);
                Line($"1 ASSO {assoc.TargetPersonPointer}");
                Line($"2 ROLE {role}");
                if (!string.IsNullOrWhiteSpace(phrase))
                    Line($"3 PHRASE {phrase}");
            }
            WriteCitations(1, p.Citations);
        }

        foreach (var f in document.Families)
        {
            Line($"0 {f.Pointer} FAM");
            foreach (var parent in f.Parents)
                Line($"1 {parent.Role} {parent.PersonPointer}");
            foreach (var childPtr in f.Children.Select(c => c.PersonPointer).Distinct(StringComparer.Ordinal))
                Line($"1 CHIL {childPtr}");
            WriteEvents(f.Events);
            WriteCitations(1, f.Citations);
        }

        foreach (var s in document.Sources.Concat(extraSources))
        {
            Line($"0 {s.Pointer} SOUR");
            Line($"1 TITL {s.Title}");
            if (!string.IsNullOrWhiteSpace(s.Author))
                Line($"1 AUTH {s.Author}");
            if (!string.IsNullOrWhiteSpace(s.Publication))
                Line($"1 PUBL {s.Publication}");
        }

        Line("0 TRLR");
        var text = sb.ToString();

        var verification = GedcomInteroperability.PreviewText(text, cancellationToken: cancellationToken);
        if (!verification.Valid)
            throw new InvalidOperationException("Exported GEDCOM failed self-validation.");
        return text;
    }

    public static GedcomExportSidecar ParseSidecar(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaxSidecarBytes)
            throw new InvalidDataException("Sidecar JSON is absent or exceeds safe bounds.");
        GedcomExportSidecar? parsed;
        try { parsed = JsonSerializer.Deserialize<GedcomExportSidecar>(json, JsonOptions); }
        catch (JsonException ex) { throw new InvalidDataException("Malformed sidecar JSON.", ex); }

        if (parsed is null || parsed.SchemaVersion != SidecarSchemaVersion ||
            parsed.GedcomVersion != "7.0" ||
            parsed.PeopleMetadata is null || parsed.CoupleLinks is null ||
            parsed.SiblingLinks is null || parsed.SocialLinks is null || parsed.Provenance is null)
            throw new InvalidDataException("Unsupported or incomplete sidecar schema.");
        return parsed;
    }

    private static IReadOnlyList<GedcomFamilyParent> AssignParentRoles(
        List<Guid> parentIds, Dictionary<Guid, GedcomExportPerson> personById,
        Dictionary<Guid, string> pointerByPersonId)
    {
        if (parentIds.Count == 1)
        {
            var id = parentIds[0];
            var role = personById[id].Sex == "F" ? "WIFE" : "HUSB";
            return [new(role, pointerByPersonId[id])];
        }
        var first = parentIds[0];
        var second = parentIds[1];
        if (personById[first].Sex == "F" && personById[second].Sex != "F")
            return [new("WIFE", pointerByPersonId[first]), new("HUSB", pointerByPersonId[second])];
        return [new("HUSB", pointerByPersonId[first]), new("WIFE", pointerByPersonId[second])];
    }

    private sealed class FamilyUnit(List<Guid> parentIds, bool isExplicitCouple)
    {
        public List<Guid> ParentIds { get; } = parentIds;
        public bool IsExplicitCouple { get; } = isExplicitCouple;
        public List<(Guid PersonId, GedcomPedigree Pedigree)> Children { get; } = [];
        public List<GedcomEvent> Events { get; } = [];
        public List<GedcomSourceCitation> Citations { get; } = [];
    }
}
