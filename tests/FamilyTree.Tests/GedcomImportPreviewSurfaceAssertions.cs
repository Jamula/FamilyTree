using System.Runtime.CompilerServices;
using System.Text.Json;
using FamilyTree.Api;
using FamilyTree.Domain;

internal static class GedcomImportPreviewSurfaceAssertions
{
    private const string SecretPathToken = "ada-oak-secret-path";
    private const string SecretUrlToken = "ada-oak-secret-url";
    private const string SecretNote = "private-oak-diary-note";
    private const string SecretEmail = "ada-oak-secret@example.test";
    private const string SecretPhone = "+1-555-010-1999";
    private const string HiddenCandidateName = "Hidden Existing Cedar";
    private const string HiddenCandidateBirth = "9 FEB 1812";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [ModuleInitializer]
    internal static void Run()
    {
        var gedcom = """
            0 HEAD
            1 GEDC
            2 VERS 7.0
            0 @I1@ INDI
            1 NAME Fictional Ada /Oak/
            1 SEX F
            1 BIRT
            2 DATE 12 MAR 1901
            2 PLAC Fictional Harbor
            2 TYPE Civil
            2 SOUR @S1@
            3 PAGE ledger 4
            1 RESI
            2 PLAC https://secret.example/ada-oak-secret-url
            2 SOUR @S1@
            3 PAGE C:\media\ada-oak-secret-path.jpg
            1 OCCU private-oak-diary-note
            1 FAMC @F1@
            2 PEDI BIRTH
            1 FAMS @F2@
            1 ASSO @I2@
            2 ROLE OTHER
            2 PHRASE private-oak-diary-note
            1 NOTE private-oak-diary-note
            1 EMAIL ada-oak-secret@example.test
            1 WWW https://secret.example/ada-oak-secret-url
            0 @I2@ INDI
            1 NAME Fictional Bram /Oak/
            1 SEX M
            1 FAMS @F2@
            0 @I3@ INDI
            1 NAME Fictional Cora /Oak/
            1 SEX F
            1 FAMC @F2@
            2 PEDI BIRTH
            0 @I9@ INDI
            1 NAME Fictional Dale /Oak/
            1 SEX M
            1 FAMS @F1@
            0 @F1@ FAM
            1 HUSB @I9@
            1 CHIL @I1@
            0 @F2@ FAM
            1 HUSB @I2@
            1 WIFE @I1@
            1 CHIL @I3@
            1 MARR
            2 DATE 4 JUN 1922
            0 @S1@ SOUR
            1 TITL Fictional Oak Ledger
            1 AUTH Archivist
            1 PUBL +1-555-010-1999
            0 @M1@ OBJE
            1 FILE https://secret.example/ada-oak-secret-url
            0 NOTE private-oak-diary-note
            0 TRLR
            """.Replace("\r\n", "\n", StringComparison.Ordinal);

        var preview = GedcomInteroperability.PreviewText(gedcom);
        Check(preview.Valid && preview.Document is not null,
            "synthetic preview valid: " + string.Join("; ", preview.Errors));

        var parsed = PrivateApiGedcomEndpoints.MapImportPreview(
            preview.Document!,
            [new GedcomReconciliationMatch("@I1@", "candidate-ada", "existing", "possible-duplicate")],
            preview.Warnings.Append(PoisonedWarning()).ToArray(),
            [PoisonedError(), "Malformed GEDCOM line."]);
        var parsedJson = Serialize(parsed);
        AssertParsedSurface(parsedJson);
        AssertNoSecrets(parsedJson);

        var leaked = BuildLeakedDocument();
        var leakedJson = Serialize(PrivateApiGedcomEndpoints.MapImportPreview(
            leaked,
            [new GedcomReconciliationMatch("@I1@", "candidate-ada", "existing", "possible-duplicate")],
            [PoisonedWarning()],
            [PoisonedError()]));
        AssertLeakedDocumentStripped(leakedJson);
        AssertNoSecrets(leakedJson);
        AssertBranchSweep();
        Console.WriteLine("PASS import preview surfaces links, dates, events, and sources without private echoes");
    }

    private static void AssertBranchSweep()
    {
        var document = new GedcomDocument(
            GedcomVersion.Gedcom551,
            [
                new GedcomPersonRecord(
                    "bad pointer",
                    "   ",
                    "raw",
                    "Z",
                    [
                        new GedcomEvent("birt", null, "   ", null, [], " "),
                        new GedcomEvent("A", "BET 1921 AND 1923", "www.example.test/file.txt", "OK", []),
                        new GedcomEvent("EVEN_1", "4 JUN 1922", "1234567890", null, []),
                        new GedcomEvent(new string('B', 33), "..\\secret", "(555)010-1999", null, [])
                    ],
                    [new GedcomFamilyChildLink("nope", GedcomPedigree.Other)],
                    ["@F_2@", "not-a-pointer"],
                    [],
                    [
                        new GedcomSourceCitation("bad", "ledger 4", []),
                        new GedcomSourceCitation("@S1@", "ledger 4", []),
                        new GedcomSourceCitation("@S1@", "ledger 4", [])
                    ])
            ],
            [
                new GedcomFamilyRecord(
                    "@F1@",
                    [
                        new GedcomFamilyParent("HUSB", "@I9@"),
                        new GedcomFamilyParent("CHIL", "@I1@"),
                        new GedcomFamilyParent("WIFE", "bad")
                    ],
                    [
                        new GedcomFamilyChild("bad", GedcomPedigree.Foster),
                        new GedcomFamilyChild("@I1@", GedcomPedigree.Adopted, GedcomAdoptedBy.Husband)
                    ],
                    [
                        new GedcomEvent("MARR", "/etc/passwd", null, null, []),
                        new GedcomEvent("MARR", "4 JUN 1922", "Fictional Harbor", null,
                            [new GedcomSourceCitation("@S1@", "ledger 4", [])], OccurrenceConfirmed: true)
                    ],
                    [])
            ],
            [new GedcomSourceRecord("@S1@", new string('T', 501), null, null)]);
        var warnings = new string[4];
        warnings[1] = GedcomInteroperability.LegacyWarning;
        warnings[2] = GedcomInteroperability.InlineSourceWarning;
        warnings[3] = "Ignored /home/ada/secret.txt";
        var json = Serialize(PrivateApiGedcomEndpoints.MapImportPreview(
            document,
            [],
            warnings,
            ["0 NOTE secret\r\nhttps://secret.example/ada", "Malformed GEDCOM line."]));
        Check(json.Contains("Redacted", StringComparison.Ordinal) &&
            json.Contains("Omitted", StringComparison.Ordinal) &&
            json.Contains("Sensitive locator omitted from preview.", StringComparison.Ordinal) &&
            !json.Contains("www.example.test", StringComparison.Ordinal) &&
            !json.Contains("1234567890", StringComparison.Ordinal) &&
            !json.Contains("/etc/passwd", StringComparison.Ordinal) &&
            !json.Contains("(555)010-1999", StringComparison.Ordinal) &&
            json.Contains("\"adoptedBy\":\"Husband\"", StringComparison.Ordinal) &&
            json.Contains("\"occurrenceConfirmed\":true", StringComparison.Ordinal) &&
            json.Contains("Fictional Harbor", StringComparison.Ordinal) &&
            json.Contains("BET 1921 AND 1923", StringComparison.Ordinal),
            "preview branch sweep redacts unsafe upload fields and keeps adoption detail");
    }

    private static void AssertParsedSurface(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Check(root.GetProperty("valid").GetBoolean(), "valid preserved");
        Check(root.GetProperty("sourceVersion").GetString() == "Gedcom70", "sourceVersion preserved");
        Check(root.GetProperty("peopleCount").GetInt32() == 4, "peopleCount preserved");
        Check(root.GetProperty("familiesCount").GetInt32() == 2, "familiesCount preserved");
        Check(root.GetProperty("sourcesCount").GetInt32() == 1, "sourcesCount preserved");
        Check(root.GetProperty("matches").GetArrayLength() == 1, "matches length preserved");
        var match = root.GetProperty("matches")[0];
        Check(match.GetProperty("incomingPointer").GetString() == "@I1@" &&
            match.GetProperty("targetId").GetString() == "candidate-ada" &&
            match.GetProperty("scope").GetString() == "existing" &&
            match.GetProperty("kind").GetString() == "possible-duplicate" &&
            match.GetProperty("recommendedAction").GetString() == "RequiresHumanReview",
            "reconciliation match preserved without candidate fields");
        var matchNames = match.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        Check(matchNames.SetEquals(["incomingPointer", "targetId", "scope", "kind", "recommendedAction"]),
            "match JSON fields unchanged");

        var ada = root.GetProperty("people").EnumerateArray()
            .Single(person => person.GetProperty("displayName").GetString() == "Fictional Ada Oak");
        Check(ada.GetProperty("pointer").GetString() == "@I1@" &&
            ada.GetProperty("sex").GetString() == "F" &&
            ada.GetProperty("eventCount").GetInt32() == 3,
            "existing person summary fields preserved");
        var birt = ada.GetProperty("events").EnumerateArray()
            .Single(evt => evt.GetProperty("kind").GetString() == "BIRT");
        Check(birt.GetProperty("dateText").GetString() == "12 MAR 1901" &&
            birt.GetProperty("place").GetString() == "Fictional Harbor" &&
            birt.GetProperty("eventType").GetString() == "Civil" &&
            !birt.GetProperty("occurrenceConfirmed").GetBoolean() &&
            birt.GetProperty("citations")[0].GetProperty("sourcePointer").GetString() == "@S1@",
            "event kind, date, place, type, confirmation, and citation surfaced");
        Check(ada.GetProperty("events").EnumerateArray().Any(evt => evt.GetProperty("kind").GetString() == "RESI") &&
            ada.GetProperty("events").EnumerateArray().Any(evt => evt.GetProperty("kind").GetString() == "OCCU"),
            "additional event kinds surfaced");
        Check(ada.GetProperty("citations").EnumerateArray().Any(citation =>
            citation.GetProperty("sourcePointer").GetString() == "@S1@" &&
            citation.TryGetProperty("page", out var page) && page.GetString() == "ledger 4"),
            "source citation surfaced");
        Check(ada.GetProperty("childOf").EnumerateArray().Any(link =>
            link.GetProperty("familyPointer").GetString() == "@F1@" &&
            link.GetProperty("pedigree").GetString() == "Birth" &&
            link.GetProperty("adoptedBy").GetString() == "Both"),
            "child family link surfaced");
        Check(ada.GetProperty("spouseOf").EnumerateArray().Any(pointer => pointer.GetString() == "@F2@"),
            "spouse family link surfaced");

        var marriage = root.GetProperty("families").EnumerateArray()
            .Single(family => family.GetProperty("pointer").GetString() == "@F2@");
        Check(marriage.GetProperty("parents").EnumerateArray().Any(parent =>
            parent.GetProperty("role").GetString() == "WIFE" &&
            parent.GetProperty("personPointer").GetString() == "@I1@") &&
            marriage.GetProperty("children").EnumerateArray().Any(child =>
                child.GetProperty("personPointer").GetString() == "@I3@" &&
                child.GetProperty("pedigree").GetString() == "Birth"),
            "family parents and children surfaced");
        Check(marriage.GetProperty("events").EnumerateArray().Any(evt =>
            evt.GetProperty("kind").GetString() == "MARR" &&
            evt.GetProperty("dateText").GetString() == "4 JUN 1922"),
            "family event date surfaced");
        Check(root.GetProperty("sources").EnumerateArray().Any(source =>
            source.GetProperty("pointer").GetString() == "@S1@" &&
            source.GetProperty("title").GetString() == "Fictional Oak Ledger"),
            "source title surfaced");
        Check(json.Contains(GedcomInteroperability.MediaOmittedWarning, StringComparison.Ordinal) &&
            json.Contains("Sensitive locator omitted from preview.", StringComparison.Ordinal) &&
            json.Contains("Malformed GEDCOM line.", StringComparison.Ordinal),
            "safe warnings and errors preserved while unsafe messages are replaced");
        AssertNoForbiddenProperties(root);
    }

    private static void AssertLeakedDocumentStripped(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var ada = root.GetProperty("people")[0];
        Check(ada.GetProperty("displayName").GetString() == "Fictional Ada Oak" &&
            ada.GetProperty("events")[0].GetProperty("kind").GetString() == "BIRT" &&
            ada.GetProperty("events")[0].GetProperty("dateText").GetString() == "12 MAR 1901" &&
            ada.GetProperty("childOf")[0].GetProperty("familyPointer").GetString() == "@F1@" &&
            ada.GetProperty("spouseOf").EnumerateArray().Any(pointer => pointer.GetString() == "@F2@") &&
            root.GetProperty("sources")[0].GetProperty("title").GetString() == "Fictional Oak Ledger",
            "hand-built upload still surfaces safe family, date, event, and source fields");
        Check(!ada.GetProperty("events")[0].TryGetProperty("place", out _),
            "URL place omitted");
        AssertNoForbiddenProperties(root);
    }

    private static void AssertNoSecrets(string json)
    {
        foreach (var secret in new[]
        {
            SecretPathToken, SecretUrlToken, SecretNote, SecretEmail, SecretPhone,
            HiddenCandidateName, HiddenCandidateBirth
        })
        {
            Check(!json.Contains(secret, StringComparison.Ordinal),
                $"mapped payload echoed '{secret}'");
        }
    }

    private static void AssertNoForbiddenProperties(JsonElement element)
    {
        var forbidden = new HashSet<string>(StringComparer.Ordinal)
        {
            "description", "quotes", "quote", "rawName", "author", "publication",
            "file", "url", "email", "phone", "notes", "note", "mediaPath",
            "birthDateText", "deathDateText", "candidateId", "associations",
            "adoptionFamilyPointer"
        };
        Walk(element);
        void Walk(JsonElement current)
        {
            switch (current.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in current.EnumerateObject())
                    {
                        Check(!forbidden.Contains(property.Name),
                            $"forbidden preview property '{property.Name}'");
                        Walk(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in current.EnumerateArray())
                        Walk(item);
                    break;
            }
        }
    }

    private static GedcomDocument BuildLeakedDocument() => new(
        GedcomVersion.Gedcom70,
        [
            new GedcomPersonRecord(
                "@I1@",
                "Fictional Ada Oak",
                SecretNote,
                "F",
                [
                    new GedcomEvent(
                        "BIRT",
                        "12 MAR 1901",
                        "https://secret.example/" + SecretUrlToken,
                        @"C:\media\" + SecretPathToken + ".jpg",
                        [new GedcomSourceCitation("@S1@", "ledger 4", [SecretNote])],
                        "Civil")
                ],
                [new GedcomFamilyChildLink("@F1@", GedcomPedigree.Birth)],
                ["@F2@", @"C:\media\" + SecretPathToken + ".jpg"],
                [new GedcomAssociation("@I2@", "OTHER", SecretNote)],
                [new GedcomSourceCitation("@S9@", @"C:\media\" + SecretPathToken + ".jpg", [SecretNote])])
        ],
        [
            new GedcomFamilyRecord(
                "@F2@",
                [new GedcomFamilyParent("WIFE", "@I1@")],
                [new GedcomFamilyChild("@I1@", GedcomPedigree.Birth)],
                [new GedcomEvent("MARR", "4 JUN 1922", "https://secret.example/" + SecretUrlToken, SecretNote, [])],
                [new GedcomSourceCitation("@S1@", "https://secret.example/" + SecretUrlToken, [SecretNote])])
        ],
        [
            new GedcomSourceRecord("@S1@", "Fictional Oak Ledger", SecretEmail, SecretPhone),
            new GedcomSourceRecord("@S2@", "https://secret.example/" + SecretUrlToken, SecretEmail, SecretPhone)
        ]);

    private static string PoisonedWarning() =>
        "Ignored C:\\media\\" + SecretPathToken + ".jpg https://secret.example/" + SecretUrlToken +
        " " + SecretNote + " " + SecretEmail + " " + SecretPhone;

    private static string PoisonedError() =>
        "0 NOTE " + SecretNote + " https://secret.example/" + SecretUrlToken;

    private static string Serialize(object payload) =>
        JsonSerializer.Serialize(payload, JsonOptions);

    private static void Check(bool value, string reason)
    {
        if (!value)
            throw new Exception(reason);
    }
}
