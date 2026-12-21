using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FamilyTree.Domain;

public enum GedcomVersion { Gedcom70, Gedcom551 }
public enum GedcomPedigree { Birth, Adopted, Foster, Sealing, Other }
public enum GedcomAdoptedBy { Both, Husband, Wife }

public sealed record GedcomSourceCitation(string SourcePointer, string? Page = null,
    IReadOnlyList<string>? Quotes = null)
{
    public IReadOnlyList<string> Quotes { get; init; } = Quotes ?? [];
    public string? Quote => Quotes.Count > 0 ? Quotes[0] : null;
}
public sealed record GedcomSourceRecord(string Pointer, string Title, string? Author = null, string? Publication = null);
public sealed record GedcomEvent(string Kind, string? DateText, string? Place, string? Description,
    IReadOnlyList<GedcomSourceCitation> Citations, string? EventType = null,
    bool OccurrenceConfirmed = false, string? AdoptionFamilyPointer = null,
    GedcomAdoptedBy AdoptedBy = GedcomAdoptedBy.Both);
public sealed record GedcomFamilyChildLink(string FamilyPointer, GedcomPedigree Pedigree = GedcomPedigree.Birth,
    GedcomAdoptedBy AdoptedBy = GedcomAdoptedBy.Both);
public sealed record GedcomAssociation(string TargetPersonPointer, string Role, string? Phrase = null);
public sealed record GedcomPersonRecord(string Pointer, string DisplayName, string RawName, string? Sex,
    IReadOnlyList<GedcomEvent> Events, IReadOnlyList<GedcomFamilyChildLink> ChildOfFamilies,
    IReadOnlyList<string> SpouseOfFamilies, IReadOnlyList<GedcomAssociation> Associations,
    IReadOnlyList<GedcomSourceCitation> Citations);
public sealed record GedcomFamilyParent(string Role, string PersonPointer);
public sealed record GedcomFamilyChild(string PersonPointer, GedcomPedigree Pedigree = GedcomPedigree.Birth,
    GedcomAdoptedBy AdoptedBy = GedcomAdoptedBy.Both);
public sealed record GedcomFamilyRecord(string Pointer, IReadOnlyList<GedcomFamilyParent> Parents,
    IReadOnlyList<GedcomFamilyChild> Children, IReadOnlyList<GedcomEvent> Events,
    IReadOnlyList<GedcomSourceCitation> Citations);
public sealed record GedcomDocument(GedcomVersion SourceVersion, IReadOnlyList<GedcomPersonRecord> People,
    IReadOnlyList<GedcomFamilyRecord> Families, IReadOnlyList<GedcomSourceRecord> Sources);

public sealed record GedcomExistingPersonCandidate(string CandidateId, string DisplayName,
    string? BirthDateText = null, string? DeathDateText = null);
public sealed record GedcomReconciliationMatch(string IncomingPointer, string TargetId,
    string Scope, string Kind, string RecommendedAction = "RequiresHumanReview");
public sealed record GedcomImportPreviewResult(bool Valid, GedcomVersion? SourceVersion,
    GedcomDocument? Document, IReadOnlyList<GedcomReconciliationMatch> Matches,
    IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors);

/// <summary>
/// Strictly bounded, read-only GEDCOM 7.0 and 5.5.1 (UTF-8) preview and
/// deterministic reconciliation engine. Never writes persistence, never reads
/// external media files or URLs, and never echoes raw input lines in errors.
/// </summary>
public static class GedcomInteroperability
{
    public const int MaxBytes = 256_000;
    public const int MaxLines = 5_000;
    public const int MaxLineLength = 1_024;
    public const int MaxRecords = 1_000;
    public const int MaxNestingDepth = 32;
    public const int MaxEventsPerRecord = 64;
    public const int MaxCitationsPerScope = 32;
    public const int MaxLinksPerFamily = 256;
    public const int MaxMatches = 10_000;

    public const string LegacyWarning =
        "GEDCOM 5.5.1 UTF-8 normalized for preview; review converted structures before approval.";
    public const string MediaOmittedWarning =
        "Media records (OBJE) are omitted; external files and URLs are never read or fetched.";
    public const string UnsafeMediaPathWarning =
        "Unsafe or external media file path ignored without access.";
    public const string ReviewWarning =
        "Additional GEDCOM structures require review before approval.";
    public const string InlineSourceWarning =
        "Legacy inline source citation requires review before approval.";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Regex LineRegex = new(
        @"^(0|[1-9][0-9]?) (?:(@[A-Za-z0-9_-]{1,40}@) )?([A-Z_][A-Z0-9_]{0,31})(?: (.*))?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PointerRegex = new(
        @"^@[A-Za-z0-9_-]{1,40}@$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly HashSet<string> ReferenceRecordTags = new(StringComparer.Ordinal)
    {
        "INDI", "FAM", "SOUR", "OBJE", "SUBM", "REPO", "SNOTE", "NOTE"
    };

    internal static readonly HashSet<string> IndividualEventTags = new(StringComparer.Ordinal)
    {
        "BIRT", "DEAT", "BURI", "CREM", "ADOP", "BAPM", "CHR", "CONF", "GRAD",
        "RETI", "EMIG", "IMMI", "NATU", "CENS", "RESI", "OCCU", "EDUC", "EVEN"
    };

    internal static readonly HashSet<string> FamilyEventTags = new(StringComparer.Ordinal)
    {
        "MARR", "DIV", "DIVF", "ANUL", "ENGA", "MARB", "MARC", "MARL", "MARS", "EVEN"
    };

    public static GedcomImportPreviewResult Preview(byte[]? bytes,
        IReadOnlyList<GedcomExistingPersonCandidate>? existingCandidates = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes is null || bytes.Length == 0 || bytes.Length > MaxBytes)
            return Fail("Input absent or exceeds byte limit.");

        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return Fail("Input is not valid UTF-8."); }

        return PreviewText(text, existingCandidates, cancellationToken);
    }

    public static GedcomImportPreviewResult PreviewText(string? text,
        IReadOnlyList<GedcomExistingPersonCandidate>? existingCandidates = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(text))
            return Fail("Input absent or exceeds byte limit.");
        int byteCount;
        try { byteCount = StrictUtf8.GetByteCount(text); }
        catch (EncoderFallbackException) { return Fail("Input is not valid UTF-8."); }
        if (byteCount > MaxBytes)
            return Fail("Input absent or exceeds byte limit.");

        if (text[0] == '\uFEFF')
            text = text[1..];
        if (text.Replace("\r\n", "", StringComparison.Ordinal).Contains('\r'))
            return Fail("Malformed line endings.");

        var rawLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var lineCount = rawLines.Length;
        if (lineCount > 0 && rawLines[^1].Length == 0)
            lineCount--;
        if (lineCount is < 4 or > MaxLines)
            return Fail("Invalid line count.");

        try
        {
            var (document, warnings) = ParseLines(rawLines, lineCount, cancellationToken);
            var matches = Reconcile(document, existingCandidates ?? [], cancellationToken);
            return new(true, document.SourceVersion, document, matches, warnings, []);
        }
        catch (FormatException ex)
        {
            return Fail(ex.Message);
        }
    }

    internal static bool IsPointer(string value) =>
        PointerRegex.IsMatch(value);

    internal static string NormalizeNameKey(string name) =>
        string.Join(' ', name.Replace("/", " ", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    internal static string FormatDisplayName(string rawName) =>
        string.Join(' ', rawName.Replace("/", " ", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    internal static bool IsSafeText(string? value, int maxLength = 500, bool allowAt = false)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength ||
            (!allowAt && value.Contains('@')) || value.Any(char.IsControl))
            return false;
        try { _ = StrictUtf8.GetByteCount(value); return true; }
        catch (EncoderFallbackException) { return false; }
    }

    internal static bool IsSafeName(string? value) =>
        IsSafeText(value, 200) && FormatDisplayName(value!).Length > 0;

    internal static string NormalizeDateValue(string value, GedcomVersion version)
    {
        var trimmed = value.Trim();
        if (version == GedcomVersion.Gedcom551 && trimmed.StartsWith("@#D", StringComparison.Ordinal))
        {
            var end = trimmed.IndexOf('@', 3);
            if (end < 4)
                throw new FormatException("Malformed calendar escape in date.");
            var calendar = trimmed[3..end].ToUpperInvariant();
            var rest = trimmed[(end + 1)..].Trim();
            var mapped = calendar switch
            {
                "GREGORIAN" => "GREGORIAN",
                "JULIAN" => "JULIAN",
                "HEBREW" => "HEBREW",
                "FRENCH R" => "FRENCH_R",
                _ => throw new FormatException("Unsupported calendar escape in date.")
            };
            trimmed = rest.Length == 0 ? mapped : $"{mapped} {rest}";
        }
        if (!IsSafeText(trimmed, 120))
            throw new FormatException("Malformed date value.");
        return trimmed;
    }

    internal static GedcomPedigree ParsePedigree(string value) =>
        value.Trim().ToUpperInvariant() switch
        {
            "BIRTH" => GedcomPedigree.Birth,
            "ADOPTED" => GedcomPedigree.Adopted,
            "FOSTER" => GedcomPedigree.Foster,
            "SEALING" => GedcomPedigree.Sealing,
            "OTHER" => GedcomPedigree.Other,
            _ => throw new FormatException("Unsupported pedigree value.")
        };

    private static (GedcomDocument Document, IReadOnlyList<string> Warnings) ParseLines(
        string[] lines, int lineCount, CancellationToken ct)
    {
        var people = new List<PersonState>();
        var families = new List<FamilyState>();
        var sources = new List<SourceState>();
        var declaredRecords = new Dictionary<string, string>(StringComparer.Ordinal);
        var references = new List<(string Pointer, string? Kind)>();
        var warnings = new HashSet<string>(StringComparer.Ordinal);

        var previousLevel = 0;
        var trailerSeen = false;
        string? recordTag = null;
        string? headerSection = null;
        GedcomVersion? detectedVersion = null;
        var versionCount = 0;
        var hasUtf8Char = false;
        var charCount = 0;

        PersonState? currentPerson = null;
        FamilyState? currentFamily = null;
        SourceState? currentSource = null;
        EventState? currentEvent = null;
        CitationState? currentCitation = null;
        int citationLevel = -1;
        bool inCitationData = false;
        string? currentAdoptionFamc = null;
        AssociationState? currentAssociation = null;
        FamilyChildState? currentFamc = null;
        bool inSourceTitle = false;

        void AddReference(string pointer, string? kind)
        {
            if (references.Count >= MaxLines)
                throw new FormatException("Reference limit exceeded.");
            references.Add((pointer, kind));
        }

        void FlushCitation()
        {
            if (currentCitation is null) return;
            var citation = new GedcomSourceCitation(currentCitation.Pointer, currentCitation.Page,
                currentCitation.Quotes.ToArray());
            if (currentEvent is not null)
            {
                if (currentEvent.Citations.Count >= MaxCitationsPerScope)
                    throw new FormatException("Citation limit exceeded.");
                currentEvent.Citations.Add(citation);
            }
            else if (currentPerson is not null)
            {
                if (currentPerson.Citations.Count >= MaxCitationsPerScope)
                    throw new FormatException("Citation limit exceeded.");
                currentPerson.Citations.Add(citation);
            }
            else if (currentFamily is not null)
            {
                if (currentFamily.Citations.Count >= MaxCitationsPerScope)
                    throw new FormatException("Citation limit exceeded.");
                currentFamily.Citations.Add(citation);
            }
            currentCitation = null;
            citationLevel = -1;
            inCitationData = false;
        }

        void FlushLevelOne()
        {
            FlushCitation();
            if (currentEvent is not null)
            {
                var built = new GedcomEvent(currentEvent.Kind, currentEvent.DateText,
                    currentEvent.Place, currentEvent.Description, currentEvent.Citations.ToArray(),
                    currentEvent.EventType, currentEvent.OccurrenceConfirmed,
                    currentEvent.AdoptionFamilyPointer, currentEvent.AdoptedBy);
                if (currentPerson is not null)
                {
                    if (currentPerson.Events.Count >= MaxEventsPerRecord)
                        throw new FormatException("Event limit exceeded.");
                    currentPerson.Events.Add(built);
                }
                else if (currentFamily is not null)
                {
                    if (currentFamily.Events.Count >= MaxEventsPerRecord)
                        throw new FormatException("Event limit exceeded.");
                    currentFamily.Events.Add(built);
                }
                currentEvent = null;
                currentAdoptionFamc = null;
            }
            if (currentAssociation is not null && currentPerson is not null)
            {
                currentPerson.Associations.Add(new(currentAssociation.TargetPointer,
                    currentAssociation.Role ?? "OTHER", currentAssociation.Phrase));
                currentAssociation = null;
            }
            if (currentFamc is not null && currentPerson is not null)
            {
                currentPerson.FamcLinks.Add(new(currentFamc.FamilyPointer, currentFamc.Pedigree));
                currentFamc = null;
            }
            inSourceTitle = false;
        }

        void FlushRecord()
        {
            FlushLevelOne();
            currentPerson = null;
            currentFamily = null;
            currentSource = null;
        }

        for (var i = 0; i < lineCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var line = lines[i];
            if (line.Length > MaxLineLength || line.Any(char.IsControl))
                throw new FormatException("Malformed or oversized line.");

            var match = LineRegex.Match(line);
            if (!match.Success)
                throw new FormatException("Malformed GEDCOM line.");

            var level = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var id = match.Groups[2].Value;
            var tag = match.Groups[3].Value;
            var value = match.Groups[4].Success ? match.Groups[4].Value : "";

            if (level > MaxNestingDepth || (i == 0 ? level != 0 : level > previousLevel + 1))
                throw new FormatException("Invalid nesting depth.");
            if (level > 0 && id.Length > 0)
                throw new FormatException("Cross-reference ID outside level-zero record.");

            if (currentCitation is not null && level <= citationLevel)
                FlushCitation();
            if (level <= 1)
                FlushLevelOne();

            if (level == 0)
            {
                FlushRecord();
                if (tag == "SUBN" && detectedVersion != GedcomVersion.Gedcom551)
                    throw new FormatException("Unsupported level-zero record.");
                if (i == 0)
                {
                    if (tag != "HEAD" || id.Length > 0 || value.Length > 0)
                        throw new FormatException("Missing or invalid HEAD.");
                    recordTag = "HEAD";
                    headerSection = null;
                }
                else if (tag == "TRLR")
                {
                    if (id.Length > 0 || value.Length > 0 || i != lineCount - 1)
                        throw new FormatException("Malformed or misplaced TRLR.");
                    trailerSeen = true;
                    recordTag = "TRLR";
                }
                else if (tag == "HEAD")
                {
                    throw new FormatException("Duplicate HEAD record.");
                }
                else
                {
                    if (recordTag == "HEAD" && (versionCount != 1 || detectedVersion is null))
                        throw new FormatException("Missing or conflicting GEDCOM version.");
                    recordTag = tag;
                    if (ReferenceRecordTags.Contains(tag) && tag != "NOTE" || tag == "SUBN")
                    {
                        if (id.Length == 0 || value.Length > 0)
                            throw new FormatException("Malformed level-zero record.");
                        if (declaredRecords.Count >= MaxRecords || !declaredRecords.TryAdd(id, tag))
                            throw new FormatException("Duplicate or excessive record pointers.");
                        if (tag == "INDI")
                        {
                            currentPerson = new PersonState(id);
                            people.Add(currentPerson);
                        }
                        else if (tag == "FAM")
                        {
                            currentFamily = new FamilyState(id);
                            families.Add(currentFamily);
                        }
                        else if (tag == "SOUR")
                        {
                            currentSource = new SourceState(id);
                            sources.Add(currentSource);
                        }
                        else if (tag == "OBJE")
                        {
                            warnings.Add(MediaOmittedWarning);
                        }
                        else
                        {
                            warnings.Add(ReviewWarning);
                        }
                    }
                    else if (tag == "NOTE")
                    {
                        if (id.Length > 0 && (declaredRecords.Count >= MaxRecords || !declaredRecords.TryAdd(id, tag)))
                            throw new FormatException("Duplicate or excessive record pointers.");
                        warnings.Add(ReviewWarning);
                    }
                    else
                    {
                        throw new FormatException("Unsupported level-zero record.");
                    }
                }
                previousLevel = level;
                continue;
            }

            if (recordTag == "HEAD")
            {
                if (level == 1)
                {
                    headerSection = tag;
                    if (tag is "SUBM" or "SUBN")
                    {
                        if (!IsPointer(value))
                            throw new FormatException("Malformed reference pointer.");
                        AddReference(value, tag);
                    }
                    if (tag == "CHAR")
                    {
                        if (++charCount > 1 || value != "UTF-8")
                            throw new FormatException("Unsupported or duplicate character encoding.");
                        hasUtf8Char = true;
                    }
                    else if (tag == "GEDC" && value.Length > 0)
                    {
                        throw new FormatException("Malformed GEDC header.");
                    }
                }
                else if (level == 2 && headerSection == "GEDC" && tag == "VERS")
                {
                    versionCount++;
                    detectedVersion = value switch
                    {
                        "7.0" => GedcomVersion.Gedcom70,
                        "5.5.1" => GedcomVersion.Gedcom551,
                        _ => throw new FormatException("Unsupported GEDCOM version.")
                    };
                }
                previousLevel = level;
                continue;
            }

            var parsedVersion = detectedVersion!.Value;

            if (level > 0 && recordTag != "HEAD" && value.StartsWith('@') &&
                !value.StartsWith("@@", StringComparison.Ordinal) &&
                !value.StartsWith("@#", StringComparison.Ordinal) &&
                tag is not ("OBJE" or "SNOTE" or "REPO" or "SUBM" or "SUBN" or "ALIA" or "ANCI" or "DESI" or "NOTE"))
            {
                if (IsPointer(value))
                    AddReference(value, null);
                else
                    throw new FormatException("Malformed reference pointer.");
            }

            if (tag is "OBJE" or "SNOTE" or "REPO" or "SUBM" or "SUBN" or "ALIA" or "ANCI" or "DESI")
            {
                var optionalMedia = tag == "OBJE" && parsedVersion == GedcomVersion.Gedcom551 &&
                    value.Length == 0;
                if (!optionalMedia && !IsPointer(value))
                    throw new FormatException("Malformed reference pointer.");
                if (optionalMedia)
                {
                    if (recordTag is "INDI" or "FAM" && level == 1)
                        warnings.Add(MediaOmittedWarning);
                    previousLevel = level;
                    continue;
                }
                if (tag == "REPO" && (recordTag != "SOUR" || level != 1))
                    throw new FormatException("Invalid repository reference.");
                else if (tag is "ALIA" or "ANCI" or "DESI" &&
                    (recordTag != "INDI" || level != 1))
                    throw new FormatException("Invalid individual reference.");
                else if (tag == "SUBM" && (recordTag is not ("INDI" or "FAM" or "SUBN") || level != 1))
                    throw new FormatException("Invalid submitter reference.");
                else if (tag == "SUBN")
                    throw new FormatException("Invalid submission reference.");
                AddReference(value, tag switch
                {
                    "OBJE" => "OBJE",
                    "SNOTE" => "SNOTE",
                    "REPO" => "REPO",
                    "SUBM" => "SUBM",
                    "SUBN" => "SUBN",
                    _ => "INDI"
                });
            }
            else if (tag == "NOTE" && value.StartsWith('@') &&
                !value.StartsWith("@@", StringComparison.Ordinal) &&
                !value.StartsWith("@#", StringComparison.Ordinal))
            {
                if (!IsPointer(value))
                    throw new FormatException("Malformed reference pointer.");
                if (recordTag == "HEAD" || parsedVersion == GedcomVersion.Gedcom70)
                    throw new FormatException("Shared notes require SNOTE in GEDCOM 7.");
                AddReference(value, "NOTE");
            }

            if (recordTag == "OBJE")
            {
                if (tag == "FILE" && IsUnsafeMediaPath(value))
                    warnings.Add(UnsafeMediaPathWarning);
                previousLevel = level;
                continue;
            }

            if (currentSource is not null)
            {
                if (level == 1)
                {
                    if (tag == "TITL")
                    {
                        if (currentSource.Title is not null || !IsSafeText(value))
                            throw new FormatException("Malformed source title.");
                        currentSource.Title = value.Trim();
                        inSourceTitle = true;
                    }
                    else if (tag == "AUTH")
                    {
                        if (currentSource.Author is not null || !IsSafeText(value))
                            throw new FormatException("Malformed source author.");
                        currentSource.Author = value.Trim();
                    }
                    else if (tag == "PUBL")
                    {
                        if (currentSource.Publication is not null || !IsSafeText(value))
                            throw new FormatException("Malformed source publication.");
                        currentSource.Publication = value.Trim();
                    }
                    else
                    {
                        warnings.Add(ReviewWarning);
                    }
                }
                else if (level == 2 && inSourceTitle && tag is "CONT" or "CONC")
                {
                    var separator = tag == "CONT" ? " " : "";
                    var combined = (currentSource.Title ?? "") + separator + value;
                    if (!IsSafeText(combined))
                        throw new FormatException("Source title exceeds safe bounds.");
                    currentSource.Title = combined.Trim();
                }
                previousLevel = level;
                continue;
            }

            if (currentPerson is not null)
            {
                HandlePersonLine(currentPerson, parsedVersion, level, tag, value, warnings,
                    ref currentEvent, ref currentAdoptionFamc, ref currentCitation, ref citationLevel,
                    ref inCitationData, ref currentAssociation, ref currentFamc);
                previousLevel = level;
                continue;
            }

            if (currentFamily is not null)
            {
                HandleFamilyLine(currentFamily, parsedVersion, level, tag, value, warnings,
                    ref currentEvent, ref currentCitation, ref citationLevel, ref inCitationData);
                previousLevel = level;
                continue;
            }

            previousLevel = level;
        }

        FlushRecord();
        if (!trailerSeen)
            throw new FormatException("Missing TRLR.");
        if (versionCount != 1 || detectedVersion is null)
            throw new FormatException("Missing or conflicting GEDCOM version.");

        var finalVersion = detectedVersion.Value;

        if (finalVersion == GedcomVersion.Gedcom551)
        {
            if (!hasUtf8Char)
                throw new FormatException("GEDCOM 5.5.1 input must explicitly declare CHAR UTF-8.");
            warnings.Add(LegacyWarning);
        }
        else if (references.Any(r => r.Kind == "SUBN"))
            throw new FormatException("Invalid submission reference.");

        foreach (var (pointer, kind) in references)
        {
            ct.ThrowIfCancellationRequested();
            if (!declaredRecords.TryGetValue(pointer, out var targetKind) ||
                (kind is not null && !string.Equals(kind, targetKind, StringComparison.Ordinal)))
                throw new FormatException("Unresolved or incorrect reference pointer.");
        }
        var builtDocument = ValidateAndBuildDocument(finalVersion, people, families, sources, declaredRecords, ct);
        return (builtDocument, warnings.OrderBy(w => w, StringComparer.Ordinal).ToArray());
    }

    private static void HandlePersonLine(PersonState person, GedcomVersion version, int level,
        string tag, string value, HashSet<string> warnings,
        ref EventState? currentEvent, ref string? currentAdoptionFamc, ref CitationState? currentCitation,
        ref int citationLevel, ref bool inCitationData, ref AssociationState? currentAssociation,
        ref FamilyChildState? currentFamc)
    {
        if (level == 1)
        {
            if (tag == "NAME")
            {
                if (person.RawName is not null || !IsSafeName(value))
                    throw new FormatException("Malformed or duplicate individual name.");
                person.RawName = value.Trim();
            }
            else if (tag == "SEX")
            {
                if (person.Sex is not null || value is not ("M" or "F" or "X" or "U"))
                    throw new FormatException("Malformed SEX value.");
                person.Sex = value;
            }
            else if (tag == "FAMS")
            {
                if (!IsPointer(value) || person.FamsLinks.Count >= MaxLinksPerFamily)
                    throw new FormatException("Malformed or excessive FAMS pointer.");
                person.FamsLinks.Add(value);
            }
            else if (tag == "FAMC")
            {
                if (!IsPointer(value) || person.FamcLinks.Count >= MaxLinksPerFamily)
                    throw new FormatException("Malformed or excessive FAMC pointer.");
                if (currentFamc is not null)
                    throw new FormatException("Malformed FAMC structure.");
                currentFamc = new FamilyChildState(value);
            }
            else if (tag == "ASSO")
            {
                if (!IsPointer(value) || person.Associations.Count >= MaxLinksPerFamily)
                    throw new FormatException("Malformed or excessive ASSO pointer.");
                if (currentAssociation is not null)
                    throw new FormatException("Malformed association structure.");
                currentAssociation = new AssociationState(value);
            }
            else if (tag == "SOUR")
            {
                currentCitation = BeginCitation(value, version, warnings);
                citationLevel = 1;
                inCitationData = false;
            }
            else if (IndividualEventTags.Contains(tag))
            {
                string? desc = null;
                var confirmed = value == "Y";
                if (value.Length > 0 && !confirmed)
                {
                    if (!IsSafeText(value))
                        throw new FormatException("Malformed event description.");
                    desc = value.Trim();
                }
                currentEvent = new EventState(tag, desc, confirmed);
            }
            else if (tag == "OBJE")
            {
                warnings.Add(MediaOmittedWarning);
            }
            else
            {
                warnings.Add(ReviewWarning);
            }
            return;
        }

        if (currentFamc is not null && level == 2 && tag == "PEDI")
        {
            if (currentFamc.HasPedigree)
                throw new FormatException("Duplicate pedigree value.");
            currentFamc.HasPedigree = true;
            currentFamc.Pedigree = ParsePedigree(value);
            return;
        }

        if (currentAssociation is not null)
        {
            if (level == 2 && (tag == "ROLE" || (version == GedcomVersion.Gedcom551 && tag == "RELA")))
            {
                if (currentAssociation.Role is not null || !IsSafeText(value, 100))
                    throw new FormatException("Malformed association role.");
                currentAssociation.Role = value.Trim().ToUpperInvariant();
            }
            else if ((level == 3 || level == 2) && tag == "PHRASE")
            {
                if (currentAssociation.Phrase is not null || !IsSafeText(value, 200))
                    throw new FormatException("Malformed association phrase.");
                currentAssociation.Phrase = value.Trim();
            }
            return;
        }

        if (currentEvent is not null)
        {
            if (level == 2 && tag == "FAMC" && currentEvent.Kind == "ADOP")
            {
                if (!IsPointer(value))
                    throw new FormatException("Malformed adoption FAMC pointer.");
                currentAdoptionFamc = value;
                currentEvent.AdoptionFamilyPointer = value;
                return;
            }
            if (level == 3 && tag == "ADOP" && currentEvent.Kind == "ADOP" && currentAdoptionFamc is not null)
            {
                currentEvent.AdoptedBy = value.Trim().ToUpperInvariant() switch
                {
                    "BOTH" => GedcomAdoptedBy.Both,
                    "HUSB" => GedcomAdoptedBy.Husband,
                    "WIFE" => GedcomAdoptedBy.Wife,
                    _ => throw new FormatException("Unsupported ADOP selector.")
                };
                return;
            }
            if (level == 2)
                currentAdoptionFamc = null;
            HandleEventSubLine(currentEvent, version, level, tag, value, warnings,
                ref currentCitation, ref citationLevel, ref inCitationData);
            return;
        }

        if (currentCitation is not null)
            HandleCitationSubLine(currentCitation, citationLevel, level, tag, value, ref inCitationData);
    }

    private static void HandleFamilyLine(FamilyState family, GedcomVersion version, int level,
        string tag, string value, HashSet<string> warnings,
        ref EventState? currentEvent, ref CitationState? currentCitation, ref int citationLevel,
        ref bool inCitationData)
    {
        if (level == 1)
        {
            if (tag is "HUSB" or "WIFE")
            {
                if (!IsPointer(value))
                    throw new FormatException("Malformed family parent pointer.");
                family.Parents.Add(new(tag, value));
            }
            else if (tag == "CHIL")
            {
                if (!IsPointer(value) || family.Children.Count >= MaxLinksPerFamily)
                    throw new FormatException("Malformed or excessive family child pointer.");
                family.Children.Add(value);
            }
            else if (tag == "SOUR")
            {
                currentCitation = BeginCitation(value, version, warnings);
                citationLevel = 1;
                inCitationData = false;
            }
            else if (FamilyEventTags.Contains(tag))
            {
                string? desc = null;
                var confirmed = value == "Y";
                if (value.Length > 0 && !confirmed)
                {
                    if (!IsSafeText(value))
                        throw new FormatException("Malformed event description.");
                    desc = value.Trim();
                }
                currentEvent = new EventState(tag, desc, confirmed);
            }
            else if (tag == "OBJE")
            {
                warnings.Add(MediaOmittedWarning);
            }
            else
            {
                warnings.Add(ReviewWarning);
            }
            return;
        }

        if (currentEvent is not null)
        {
            HandleEventSubLine(currentEvent, version, level, tag, value, warnings,
                ref currentCitation, ref citationLevel, ref inCitationData);
            return;
        }

        if (currentCitation is not null)
            HandleCitationSubLine(currentCitation, citationLevel, level, tag, value, ref inCitationData);
    }

    private static CitationState BeginCitation(string value, GedcomVersion version, HashSet<string> warnings)
    {
        if (IsPointer(value))
            return new CitationState(value);
        if (version == GedcomVersion.Gedcom551 && IsSafeText(value))
        {
            warnings.Add(InlineSourceWarning);
            var state = new CitationState("");
            state.Quotes.Add(value.Trim());
            return state;
        }
        throw new FormatException("Malformed source citation pointer.");
    }

    private static void HandleEventSubLine(EventState evt, GedcomVersion version, int level,
        string tag, string value, HashSet<string> warnings,
        ref CitationState? currentCitation, ref int citationLevel, ref bool inCitationData)
    {
        if (level == 2)
        {
            if (tag == "DATE")
            {
                if (evt.DateText is not null)
                    throw new FormatException("Duplicate DATE in event.");
                evt.DateText = NormalizeDateValue(value, version);
            }
            else if (tag == "PLAC")
            {
                if (evt.Place is not null || !IsSafeText(value))
                    throw new FormatException("Malformed event place.");
                evt.Place = value.Trim();
            }
            else if (tag == "TYPE")
            {
                if (evt.EventType is not null || !IsSafeText(value, 200))
                    throw new FormatException("Malformed event type.");
                evt.EventType = value.Trim();
            }
            else if (tag == "SOUR")
            {
                currentCitation = BeginCitation(value, version, warnings);
                citationLevel = 2;
                inCitationData = false;
            }
            else if (tag == "OBJE")
            {
                warnings.Add(MediaOmittedWarning);
            }
            else
            {
                warnings.Add(ReviewWarning);
            }
            return;
        }

        if (currentCitation is not null)
            HandleCitationSubLine(currentCitation, citationLevel, level, tag, value, ref inCitationData);
    }

    private static void HandleCitationSubLine(CitationState citation, int baseLevel, int level,
        string tag, string value, ref bool inCitationData)
    {
        if (level == baseLevel + 1)
        {
            inCitationData = tag == "DATA";
            if (tag == "PAGE")
            {
                if (!IsSafeText(value, 200))
                    throw new FormatException("Malformed citation page.");
                citation.Page = value.Trim();
            }
        }
        else if (level == baseLevel + 2 && inCitationData && tag == "TEXT")
        {
            if (citation.Quotes.Count >= MaxCitationsPerScope || !IsSafeText(value))
                throw new FormatException("Malformed citation text.");
            citation.Quotes.Add(value.Trim());
        }
        else if (level == baseLevel + 3 && inCitationData && citation.Quotes.Count > 0 && tag is "CONT" or "CONC")
        {
            var separator = tag == "CONT" ? " " : "";
            var combined = citation.Quotes[^1] + separator + value;
            if (!IsSafeText(combined))
                throw new FormatException("Citation text exceeds safe bounds.");
            citation.Quotes[^1] = combined.Trim();
        }
    }

    private static bool IsUnsafeMediaPath(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains("://", StringComparison.Ordinal) ||
            trimmed.StartsWith('/') || trimmed.StartsWith('\\') ||
            (trimmed.Length >= 2 && trimmed[1] == ':');
    }

    private static GedcomDocument ValidateAndBuildDocument(GedcomVersion version,
        List<PersonState> people, List<FamilyState> families, List<SourceState> sources,
        Dictionary<string, string> declaredRecords, CancellationToken ct)
    {
        var peopleIds = people.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var familyMap = families.ToDictionary(f => f.Id, StringComparer.Ordinal);
        var sourceIds = sources.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var src in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (src.Title is null)
                throw new FormatException("Source record missing title.");
        }

        void ValidateCitations(IEnumerable<GedcomSourceCitation> citations)
        {
            foreach (var c in citations)
                if (c.SourcePointer.Length > 0 && !sourceIds.Contains(c.SourcePointer))
                    throw new FormatException("Unresolved source pointer.");
        }

        foreach (var fam in families)
        {
            ct.ThrowIfCancellationRequested();
            var memberPointers = fam.Parents.Select(p => p.PersonPointer).Concat(fam.Children).ToArray();
            if (fam.Parents.Count > 2 || memberPointers.Length == 0 ||
                fam.Parents.Select(p => p.Role).Distinct(StringComparer.Ordinal).Count() != fam.Parents.Count ||
                memberPointers.Distinct(StringComparer.Ordinal).Count() != memberPointers.Length ||
                memberPointers.Any(id => !peopleIds.Contains(id)))
                throw new FormatException("Invalid family membership pointers.");
            ValidateCitations(fam.Citations);
            foreach (var evt in fam.Events)
                ValidateCitations(evt.Citations);
        }

        var childPedigreeMap = new Dictionary<(string FamilyId, string ChildId), List<(GedcomPedigree Pedigree, GedcomAdoptedBy AdoptedBy)>>();
        var builtPeople = new List<GedcomPersonRecord>(people.Count);
        foreach (var person in people)
        {
            ct.ThrowIfCancellationRequested();
            if (person.RawName is null)
                throw new FormatException("Individual missing NAME.");
            ValidateCitations(person.Citations);
            foreach (var evt in person.Events)
                ValidateCitations(evt.Citations);

            if (person.FamsLinks.Distinct(StringComparer.Ordinal).Count() != person.FamsLinks.Count)
                throw new FormatException("Duplicate FAMS pointer.");
            foreach (var fams in person.FamsLinks)
                if (!familyMap.TryGetValue(fams, out var fam) ||
                    !fam.Parents.Any(p => p.PersonPointer == person.Id))
                    throw new FormatException("Inconsistent FAMS family link.");

            var famcSet = new Dictionary<(string FamilyId, GedcomPedigree Pedigree), GedcomAdoptedBy>();
            foreach (var link in person.FamcLinks)
            {
                if (!familyMap.TryGetValue(link.FamilyPointer, out var fam) ||
                    !fam.Children.Contains(person.Id) ||
                    !famcSet.TryAdd((link.FamilyPointer, link.Pedigree), GedcomAdoptedBy.Both))
                    throw new FormatException("Inconsistent or duplicate FAMC family link.");
            }
            var mergedAdoptions = new Dictionary<string, GedcomAdoptedBy>(StringComparer.Ordinal);
            foreach (var adopEvt in person.Events.Where(e => e.Kind == "ADOP" && e.AdoptionFamilyPointer is not null))
            {
                var famPtr = adopEvt.AdoptionFamilyPointer!;
                if (!mergedAdoptions.TryGetValue(famPtr, out var existing))
                    mergedAdoptions[famPtr] = adopEvt.AdoptedBy;
                else if (existing != adopEvt.AdoptedBy)
                    mergedAdoptions[famPtr] = GedcomAdoptedBy.Both;
            }
            foreach (var (adoptedFam, adoptedBy) in mergedAdoptions)
            {
                if (!familyMap.TryGetValue(adoptedFam, out var fam) || !fam.Children.Contains(person.Id))
                    throw new FormatException("Inconsistent adoption FAMC pointer.");
                famcSet[(adoptedFam, GedcomPedigree.Adopted)] = adoptedBy;
            }
            foreach (var pair in famcSet)
            {
                var key = (pair.Key.FamilyId, person.Id);
                if (!childPedigreeMap.TryGetValue(key, out var entries))
                    childPedigreeMap[key] = entries = [];
                entries.Add((pair.Key.Pedigree, pair.Value));
            }

            foreach (var assoc in person.Associations)
                if (assoc.TargetPersonPointer == person.Id ||
                    !declaredRecords.TryGetValue(assoc.TargetPersonPointer, out var targetKind) ||
                    targetKind != "INDI")
                    throw new FormatException("Invalid association target pointer.");

            builtPeople.Add(new GedcomPersonRecord(
                person.Id,
                FormatDisplayName(person.RawName),
                person.RawName,
                person.Sex,
                person.Events.ToArray(),
                famcSet.OrderBy(k => k.Key.FamilyId, StringComparer.Ordinal)
                    .ThenBy(k => k.Key.Pedigree)
                    .Select(k => new GedcomFamilyChildLink(k.Key.FamilyId, k.Key.Pedigree, k.Value)).ToArray(),
                person.FamsLinks.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                person.Associations.ToArray(),
                person.Citations.ToArray()));
        }

        var builtFamilies = families.Select(f => new GedcomFamilyRecord(
            f.Id,
            f.Parents.ToArray(),
            f.Children.SelectMany(childId =>
                childPedigreeMap.TryGetValue((f.Id, childId), out var list) && list.Count > 0
                    ? list.OrderBy(x => x.Pedigree)
                        .Select(x => new GedcomFamilyChild(childId, x.Pedigree, x.AdoptedBy))
                    : [new GedcomFamilyChild(childId, GedcomPedigree.Birth, GedcomAdoptedBy.Both)]).ToArray(),
            f.Events.ToArray(),
            f.Citations.ToArray())).ToArray();

        var builtSources = sources.Select(s => new GedcomSourceRecord(
            s.Id, s.Title!, s.Author, s.Publication)).ToArray();

        return new GedcomDocument(version, builtPeople, builtFamilies, builtSources);
    }

    public static IReadOnlyList<GedcomReconciliationMatch> Reconcile(GedcomDocument document,
        IReadOnlyList<GedcomExistingPersonCandidate> existingCandidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(existingCandidates);
        if (existingCandidates.Count > MaxRecords)
            throw new FormatException("Existing candidate set exceeds safe bounds.");

        var candidateIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in existingCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate is null || !IsSafeText(candidate.CandidateId, 128) ||
                !IsSafeName(candidate.DisplayName) ||
                (candidate.BirthDateText is not null && !IsSafeText(candidate.BirthDateText, 120)) ||
                (candidate.DeathDateText is not null && !IsSafeText(candidate.DeathDateText, 120)) ||
                !candidateIds.Add(candidate.CandidateId))
                throw new FormatException("Invalid or duplicate existing candidate.");
        }

        static string? EventDate(GedcomPersonRecord person, string kind) =>
            person.Events.FirstOrDefault(e => e.Kind == kind && e.DateText is not null)?.DateText;

        static string Classify(string? birthA, string? birthB, string? deathA, string? deathB)
        {
            if (birthA is not null && birthB is not null &&
                !string.Equals(birthA.Trim(), birthB.Trim(), StringComparison.OrdinalIgnoreCase))
                return "birth-date-conflict";
            if (deathA is not null && deathB is not null &&
                !string.Equals(deathA.Trim(), deathB.Trim(), StringComparison.OrdinalIgnoreCase))
                return "death-date-conflict";
            if (birthA is not null && birthB is not null)
                return "exact-match";
            return "possible-duplicate";
        }

        var matches = new List<GedcomReconciliationMatch>();
        void AddMatch(GedcomReconciliationMatch match)
        {
            if (matches.Count >= MaxMatches)
                throw new FormatException("Reconciliation match limit exceeded.");
            matches.Add(match);
        }

        var groupedPeople = document.People
            .OrderBy(p => p.Pointer, StringComparer.Ordinal)
            .GroupBy(p => NormalizeNameKey(p.RawName), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);

        var groupedCandidates = existingCandidates
            .GroupBy(c => NormalizeNameKey(c.DisplayName), StringComparer.Ordinal)
            .ToDictionary(g => g.Key,
                g => g.OrderBy(c => c.CandidateId, StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);

        foreach (var group in groupedPeople)
        {
            for (var i = 0; i < group.Value.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var person = group.Value[i];
                var birth = EventDate(person, "BIRT");
                var death = EventDate(person, "DEAT");

                for (var j = i + 1; j < group.Value.Length; j++)
                {
                    var peer = group.Value[j];
                    AddMatch(new(person.Pointer, peer.Pointer, "incoming",
                        Classify(birth, EventDate(peer, "BIRT"), death, EventDate(peer, "DEAT"))));
                }

                if (groupedCandidates.TryGetValue(group.Key, out var candidates))
                    foreach (var candidate in candidates)
                        AddMatch(new(person.Pointer, candidate.CandidateId, "existing",
                            Classify(birth, candidate.BirthDateText, death, candidate.DeathDateText)));
            }
        }

        return matches
            .OrderBy(m => m.IncomingPointer, StringComparer.Ordinal)
            .ThenBy(m => m.Scope, StringComparer.Ordinal)
            .ThenBy(m => m.TargetId, StringComparer.Ordinal)
            .ThenBy(m => m.Kind, StringComparer.Ordinal)
            .ToArray();
    }

    private static GedcomImportPreviewResult Fail(string error) =>
        new(false, null, null, [], [], [error]);

    private sealed class PersonState(string id)
    {
        public string Id { get; } = id;
        public string? RawName;
        public string? Sex;
        public List<GedcomEvent> Events { get; } = [];
        public List<GedcomFamilyChildLink> FamcLinks { get; } = [];
        public List<string> FamsLinks { get; } = [];
        public List<GedcomAssociation> Associations { get; } = [];
        public List<GedcomSourceCitation> Citations { get; } = [];
    }

    private sealed class FamilyState(string id)
    {
        public string Id { get; } = id;
        public List<GedcomFamilyParent> Parents { get; } = [];
        public List<string> Children { get; } = [];
        public List<GedcomEvent> Events { get; } = [];
        public List<GedcomSourceCitation> Citations { get; } = [];
    }

    private sealed class SourceState(string id)
    {
        public string Id { get; } = id;
        public string? Title;
        public string? Author;
        public string? Publication;
    }

    private sealed class EventState(string kind, string? description, bool occurrenceConfirmed)
    {
        public string Kind { get; } = kind;
        public string? DateText;
        public string? Place;
        public string? Description { get; set; } = description;
        public string? EventType;
        public bool OccurrenceConfirmed { get; } = occurrenceConfirmed;
        public string? AdoptionFamilyPointer;
        public GedcomAdoptedBy AdoptedBy = GedcomAdoptedBy.Both;
        public List<GedcomSourceCitation> Citations { get; } = [];
    }

    private sealed class CitationState(string pointer)
    {
        public string Pointer { get; } = pointer;
        public string? Page;
        public List<string> Quotes { get; } = [];
    }

    private sealed class AssociationState(string targetPointer)
    {
        public string TargetPointer { get; } = targetPointer;
        public string? Role;
        public string? Phrase;
    }

    private sealed class FamilyChildState(string familyPointer)
    {
        public string FamilyPointer { get; } = familyPointer;
        public GedcomPedigree Pedigree { get; set; } = GedcomPedigree.Birth;
        public bool HasPedigree { get; set; }
    }
}

/// <summary>
/// Pointer-independent canonical graph comparison for GEDCOM round-trip verification.
/// </summary>
public static class GedcomGraphNormalizer
{
    public sealed record NormalizedGraph(
        IReadOnlyList<string> People,
        IReadOnlyList<string> Families,
        IReadOnlyList<string> Sources);

    public static NormalizedGraph Normalize(GedcomDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        static string Encode(params object?[] parts) => JsonSerializer.Serialize(parts);
        static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        var sourceKeys = document.Sources.ToDictionary(
            s => s.Pointer,
            s => Encode(s.Title, s.Author, s.Publication),
            StringComparer.Ordinal);

        string FormatCitations(IReadOnlyList<GedcomSourceCitation> citations) =>
            Encode(citations
                .Select(c => Encode(
                    c.SourcePointer.Length == 0 ? null : sourceKeys[c.SourcePointer],
                    c.Page,
                    c.Quotes.ToArray()))
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray());

        string FormatEvents(IReadOnlyList<GedcomEvent> events, Dictionary<string, string>? familyKeys = null) =>
            Encode(events
                .Select(e => Encode(
                    e.Kind, e.DateText, e.Place, e.Description, e.EventType, e.OccurrenceConfirmed,
                    e.AdoptionFamilyPointer is null ? null
                        : (familyKeys is not null && familyKeys.TryGetValue(e.AdoptionFamilyPointer, out var fk) ? fk : "ADOP_FAM"),
                    e.AdoptionFamilyPointer is null ? null : e.AdoptedBy.ToString(),
                    FormatCitations(e.Citations)))
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray());

        var baseSigs = document.People.ToDictionary(
            p => p.Pointer,
            p => Digest(Encode(GedcomInteroperability.NormalizeNameKey(p.RawName), p.Sex,
                FormatEvents(p.Events), FormatCitations(p.Citations))),
            StringComparer.Ordinal);

        Dictionary<string, string> RefineLabels(Dictionary<string, string> seed)
        {
            var labels = new Dictionary<string, string>(seed, StringComparer.Ordinal);
            for (var round = 0; round < 3; round++)
            {
                var prev = labels;
                var next = new Dictionary<string, string>(prev.Count, StringComparer.Ordinal);
                foreach (var p in document.People)
                {
                    var famContext = document.Families
                        .Where(f => f.Parents.Any(par => par.PersonPointer == p.Pointer) ||
                                    f.Children.Any(ch => ch.PersonPointer == p.Pointer))
                        .Select(f => Encode(
                            f.Parents.Select(par => Encode(par.Role, prev[par.PersonPointer]))
                                .OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                            f.Children.Select(ch => Encode(ch.Pedigree.ToString(), ch.AdoptedBy.ToString(), prev[ch.PersonPointer]))
                                .OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                            FormatEvents(f.Events)))
                        .OrderBy(x => x, StringComparer.Ordinal)
                        .ToArray();
                    var assocOut = p.Associations
                        .Select(a => Encode("OUT", a.Role, a.Phrase, prev[a.TargetPersonPointer]))
                        .OrderBy(x => x, StringComparer.Ordinal)
                        .ToArray();
                    var assocIn = document.People
                        .SelectMany(other => other.Associations
                            .Where(a => a.TargetPersonPointer == p.Pointer)
                            .Select(a => Encode("IN", a.Role, a.Phrase, prev[other.Pointer])))
                        .OrderBy(x => x, StringComparer.Ordinal)
                        .ToArray();
                    next[p.Pointer] = Digest(Encode(prev[p.Pointer], famContext, assocOut, assocIn));
                }
                labels = next;
            }
            return labels;
        }

        NormalizedGraph BuildGraph(Dictionary<string, string> personKeys)
        {
            var famKeyMap = document.Families.ToDictionary(
                f => f.Pointer,
                f => Encode(
                    f.Parents.Select(p => Encode(p.Role, personKeys[p.PersonPointer]))
                        .OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                    f.Children.Select(c => Encode(c.Pedigree.ToString(), c.AdoptedBy.ToString(), personKeys[c.PersonPointer]))
                        .OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                    FormatEvents(f.Events),
                    FormatCitations(f.Citations)),
                StringComparer.Ordinal);

            var normalizedPeople = document.People
                .Select(p => Encode(
                    personKeys[p.Pointer],
                    GedcomInteroperability.NormalizeNameKey(p.RawName),
                    p.Sex,
                    FormatEvents(p.Events, famKeyMap),
                    FormatCitations(p.Citations),
                    p.Associations
                        .Select(a => Encode(personKeys[a.TargetPersonPointer], a.Role, a.Phrase))
                        .OrderBy(x => x, StringComparer.Ordinal).ToArray()))
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();

            var normalizedFamilies = famKeyMap.Values
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();

            var normalizedSources = sourceKeys.Values
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();

            return new NormalizedGraph(normalizedPeople, normalizedFamilies, normalizedSources);
        }

        var connectedPointers = document.Families
            .SelectMany(f => f.Parents.Select(p => p.PersonPointer).Concat(f.Children.Select(c => c.PersonPointer)))
            .Concat(document.People.SelectMany(p => p.Associations.SelectMany(a => new[] { p.Pointer, a.TargetPersonPointer })))
            .ToHashSet(StringComparer.Ordinal);
        var remainingBudget = 64;

        // Canonical pointer-independent individualization-refinement with strict work budget.
        NormalizedGraph Canonicalize(Dictionary<string, string> labels, int depth)
        {
            var firstTie = document.People
                .Where(p => connectedPointers.Contains(p.Pointer))
                .GroupBy(p => labels[p.Pointer], StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .FirstOrDefault(g => g.Count() > 1);

            if (firstTie is null || depth >= 8 || remainingBudget <= 0)
            {
                var keys = new Dictionary<string, string>(document.People.Count, StringComparer.Ordinal);
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var p in document.People.OrderBy(p => labels[p.Pointer], StringComparer.Ordinal)
                    .ThenBy(p => p.Pointer, StringComparer.Ordinal))
                {
                    var sig = labels[p.Pointer];
                    var idx = counts.GetValueOrDefault(sig);
                    counts[sig] = idx + 1;
                    keys[p.Pointer] = $"{sig}#{idx}";
                }
                return BuildGraph(keys);
            }

            NormalizedGraph? best = null;
            string? bestSerialized = null;
            foreach (var choice in firstTie.Take(8))
            {
                if (remainingBudget-- <= 0) break;
                var branched = new Dictionary<string, string>(labels, StringComparer.Ordinal);
                branched[choice.Pointer] = Digest(Encode(branched[choice.Pointer], "PIN", depth));
                var candidate = Canonicalize(RefineLabels(branched), depth + 1);
                var serialized = Encode(candidate.People, candidate.Families, candidate.Sources);
                if (bestSerialized is null || string.CompareOrdinal(serialized, bestSerialized) < 0)
                {
                    best = candidate;
                    bestSerialized = serialized;
                }
            }
            return best!;
        }

        return Canonicalize(RefineLabels(baseSigs), 0);
    }

    public static bool AreEquivalent(GedcomDocument left, GedcomDocument right)
    {
        var a = Normalize(left);
        var b = Normalize(right);
        return a.People.SequenceEqual(b.People, StringComparer.Ordinal) &&
            a.Families.SequenceEqual(b.Families, StringComparer.Ordinal) &&
            a.Sources.SequenceEqual(b.Sources, StringComparer.Ordinal);
    }
}
