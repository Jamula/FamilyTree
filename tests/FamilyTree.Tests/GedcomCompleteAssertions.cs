using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using Microsoft.Data.Sqlite;

internal static class GedcomCompleteAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        RunCorpusAndRoundTripTests();
        RunLegacy551AndNormalizationTests();
        RunReconciliationTests();
        RunAuthorizedExportAndSidecarTests();
        RunModerationPersistenceTests();
        RunAdversarialAndBoundaryTests();
        RunReferenceAndEncodingBoundaryTests();
        Console.WriteLine("PASS complete GEDCOM 7/5.5.1 interoperability, reconciliation, moderation persistence, authorized export + sidecar, and adversarial suite");
    }

    private static string ReadFixture(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Join(dir.FullName, "tests", "fixtures", "gedcom7", fileName);
            if (File.Exists(candidate))
                return File.ReadAllText(candidate, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal);
            dir = dir.Parent;
        }
        var cwdCandidate = Path.Join(Directory.GetCurrentDirectory(), "tests", "fixtures", "gedcom7", fileName);
        if (File.Exists(cwdCandidate))
            return File.ReadAllText(cwdCandidate, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal);
        throw new FileNotFoundException($"Synthetic GEDCOM fixture not found: {fileName}");
    }

    private static void RunCorpusAndRoundTripTests()
    {
        foreach (var file in new[]
        {
            "synthetic-family.ged.txt",
            "multi-generation-blended.ged.txt",
            "social-and-events.ged.txt"
        })
        {
            var text = ReadFixture(file);
            var preview = GedcomInteroperability.Preview(Encoding.UTF8.GetBytes(text));
            Check(preview.Valid && preview.SourceVersion == GedcomVersion.Gedcom70 && preview.Document is not null,
                $"fixture {file} preview valid");

            var doc = preview.Document!;
            var exported = GedcomAuthorizedExporter.ExportDocument(doc);
            var reimported = GedcomInteroperability.PreviewText(exported);
            Check(reimported.Valid && reimported.Document is not null, $"fixture {file} re-import valid");
            Check(GedcomGraphNormalizer.AreEquivalent(doc, reimported.Document!),
                $"fixture {file} normalized graph round-trip equivalent");
        }

        // Verify detailed semantics of multi-generation-blended fixture.
        var blended = GedcomInteroperability.PreviewText(ReadFixture("multi-generation-blended.ged.txt"));
        var blendedDoc = blended.Document!;
        Check(blendedDoc.People.Count == 8 && blendedDoc.Families.Count == 3 && blendedDoc.Sources.Count == 2,
            "blended fixture record counts");

        var rowan = blendedDoc.People.Single(p => p.DisplayName == "Rowan Cedar");
        Check(rowan.Sex == "M" && rowan.SpouseOfFamilies.Count == 2 && rowan.Events.Count == 3,
            "multi-spouse and BIRT/DEAT/BURI events retained");
        var birt = rowan.Events.Single(e => e.Kind == "BIRT");
        Check(birt.DateText == "ABT 1920" && birt.Place == "Northbridge, Fictional" &&
            birt.Citations.Single().Page == "p. 12" &&
            birt.Citations.Single().Quote == "Synthetic birth ledger entry for Rowan Cedar",
            "approximate date, place, page, and quote citation preserved");
        Check(rowan.Associations.Single() == new GedcomAssociation("@I7@", "OTHER", "Mentor: Apprenticeship instructor"),
            "ASSO mentor preserved on individual using conforming GEDCOM 7 ROLE OTHER + PHRASE");

        var fam1 = blendedDoc.Families.Single(f => f.Pointer == "@F1@");
        Check(fam1.Events.Any(e => e.Kind == "MARR" && e.DateText == "10 JUN 1945") &&
            fam1.Events.Any(e => e.Kind == "DIV" && e.DateText == "1955"),
            "MARR and DIV family events preserved");

        var fam3 = blendedDoc.Families.Single(f => f.Pointer == "@F3@");
        var sage = fam3.Children.Single(c => c.PersonPointer == "@I6@");
        var fern = fam3.Children.Single(c => c.PersonPointer == "@I8@");
        Check(sage.Pedigree == GedcomPedigree.Adopted && fern.Pedigree == GedcomPedigree.Foster,
            "adopted and foster pedigree semantics preserved");

        var cypress = blendedDoc.People.Single(p => p.DisplayName == "Cypress Maple");
        Check(cypress.Events.Single(e => e.Kind == "BIRT").DateText == "JULIAN 12 MAR 1750" &&
            cypress.Events.Single(e => e.Kind == "OCCU").Description == "Clockmaker",
            "calendar date and OCCU description preserved");

        // Verify pointer renumbering invariance in GedcomGraphNormalizer.
        var renumberedText = ReadFixture("multi-generation-blended.ged.txt")
            .Replace("@I1@", "@I91@", StringComparison.Ordinal)
            .Replace("@F1@", "@F91@", StringComparison.Ordinal)
            .Replace("@S1@", "@S91@", StringComparison.Ordinal);
        var renumbered = GedcomInteroperability.PreviewText(renumberedText);
        Check(renumbered.Valid && GedcomGraphNormalizer.AreEquivalent(blendedDoc, renumbered.Document!),
            "normalized graph comparison is pointer-independent");

        // Social-and-events fixture keeps ASSO separate from FAM ancestry, preserves OCCU payload + TYPE separately.
        var social = GedcomInteroperability.PreviewText(ReadFixture("social-and-events.ged.txt")).Document!;
        Check(social.Families.Count == 0 && social.People[0].Associations.Count == 4 &&
            social.People[0].Events.Any(e => e.Kind == "EVEN" && e.EventType == "Community Award") &&
            social.People[0].Events.Any(e => e.Kind == "OCCU" && e.Description == "Botanist" && e.EventType == "Employment") &&
            social.People[0].Citations.Count == 1,
            "social associations remain outside FAM and OCCU payload + TYPE + EVEN/TYPE + person citation preserved");

        // Regression: identical people with different relationships remain equivalent when pointers are swapped!
        var twinA = """
            0 HEAD
            1 GEDC
            2 VERS 7.0
            0 @I1@ INDI
            1 NAME Same /Cedar/
            1 FAMS @F1@
            0 @I2@ INDI
            1 NAME Same /Cedar/
            0 @I3@ INDI
            1 NAME Child /Cedar/
            1 FAMC @F1@
            0 @F1@ FAM
            1 HUSB @I1@
            1 CHIL @I3@
            0 TRLR
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        var twinB = twinA
            .Replace("@I1@", "@TEMP@", StringComparison.Ordinal)
            .Replace("@I2@", "@I1@", StringComparison.Ordinal)
            .Replace("@TEMP@", "@I2@", StringComparison.Ordinal);
        Check(GedcomGraphNormalizer.AreEquivalent(
            GedcomInteroperability.PreviewText(twinA).Document!,
            GedcomInteroperability.PreviewText(twinB).Document!),
            "pointer swap of identical-name people with distinct relationships compares equal");

        // Regression: one-parent adoption selector (3 ADOP HUSB / WIFE) + multiple DATA/TEXT quotes + CONT/CONC!
        var adopAndQuotes = """
            0 HEAD
            1 GEDC
            2 VERS 7.0
            0 @I1@ INDI
            1 NAME Rowan /Cedar/
            1 FAMS @F1@
            0 @I2@ INDI
            1 NAME Willow /Linden/
            1 FAMS @F1@
            0 @I3@ INDI
            1 NAME Sage /Cedar/
            1 BIRT
            2 DATE 1990
            2 SOUR @S1@
            3 DATA
            4 TEXT First quote line
            5 CONT continued
            5 CONC !
            3 DATA
            4 TEXT Second independent quote
            1 ADOP
            2 DATE 1995
            2 FAMC @F1@
            3 ADOP HUSB
            1 FAMC @F1@
            2 PEDI ADOPTED
            0 @F1@ FAM
            1 HUSB @I1@
            1 WIFE @I2@
            1 CHIL @I3@
            0 @S1@ SOUR
            1 TITL Dual Quote Ledger
            0 TRLR
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        var adopDoc = GedcomInteroperability.PreviewText(adopAndQuotes).Document!;
        Check(adopDoc.Families[0].Children[0].AdoptedBy == GedcomAdoptedBy.Husband &&
            adopDoc.People[2].Events[0].Citations[0].Quotes.Count == 2 &&
            adopDoc.People[2].Events[0].Citations[0].Quotes[0] == "First quote line continued!" &&
            adopDoc.People[2].Events[0].Citations[0].Quotes[1] == "Second independent quote",
            "ADOP HUSB selector and multiple DATA/TEXT quotes with CONT/CONC parsed");
        var adopRoundTrip = GedcomInteroperability.PreviewText(GedcomAuthorizedExporter.ExportDocument(adopDoc)).Document!;
        Check(GedcomGraphNormalizer.AreEquivalent(adopDoc, adopRoundTrip) &&
            adopRoundTrip.Families[0].Children[0].AdoptedBy == GedcomAdoptedBy.Husband &&
            adopRoundTrip.People[2].Events[0].Citations[0].Quotes.Count == 2,
            "ADOP HUSB selector and multiple quotes survive export round-trip");
        var wifeAdop = adopAndQuotes.Replace("3 ADOP HUSB", "3 ADOP WIFE", StringComparison.Ordinal);
        Check(GedcomInteroperability.PreviewText(GedcomAuthorizedExporter.ExportDocument(
            GedcomInteroperability.PreviewText(wifeAdop).Document!)).Document!.Families[0].Children[0].AdoptedBy == GedcomAdoptedBy.Wife,
            "ADOP WIFE selector survives round-trip");
        Check(GedcomInteroperability.PreviewText(adopAndQuotes.Replace("3 ADOP HUSB", "3 ADOP BOTH", StringComparison.Ordinal)).Valid,
            "ADOP BOTH accepted");
        Check(!GedcomInteroperability.PreviewText(adopAndQuotes.Replace("3 ADOP HUSB", "3 ADOP BAD", StringComparison.Ordinal)).Valid,
            "invalid ADOP selector rejected");

        // Regression: ONE DATA block for multiple TEXT quotes, DEAT Y vs bare DEAT, dual ADOP events,
        // same-family FOSTER+ADOPTED FAMC, delimiter non-collision, and directed 3-cycle pointer permutation!
        var exportedAdopText = GedcomAuthorizedExporter.ExportDocument(adopDoc);
        Check(exportedAdopText.Split("3 DATA\n").Length == 2,
            "multiple citation quotes emit one DATA block with multiple TEXT children");

        var multiAdopAndDualFamc = """
            0 HEAD
            1 GEDC
            2 VERS 7.0
            0 @I1@ INDI
            1 NAME Rowan /Cedar/
            1 DEAT Y
            1 FAMS @F1@
            0 @I2@ INDI
            1 NAME Willow /Linden/
            1 DEAT
            1 FAMS @F2@
            0 @I3@ INDI
            1 NAME Sage /Cedar/
            1 ADOP
            2 DATE 1991
            2 FAMC @F1@
            3 ADOP HUSB
            1 ADOP
            2 DATE 1995
            2 FAMC @F2@
            3 ADOP WIFE
            1 FAMC @F1@
            2 PEDI FOSTER
            1 FAMC @F1@
            2 PEDI ADOPTED
            1 FAMC @F2@
            2 PEDI ADOPTED
            0 @F1@ FAM
            1 HUSB @I1@
            1 CHIL @I3@
            0 @F2@ FAM
            1 WIFE @I2@
            1 CHIL @I3@
            0 TRLR
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        var multiAdopDoc = GedcomInteroperability.PreviewText(multiAdopAndDualFamc).Document!;
        Check(multiAdopDoc.People[0].Events[0].OccurrenceConfirmed &&
            !multiAdopDoc.People[1].Events[0].OccurrenceConfirmed &&
            multiAdopDoc.People[2].ChildOfFamilies.Count(c => c.FamilyPointer == "@F1@") == 2 &&
            multiAdopDoc.People[2].Events[0].AdoptionFamilyPointer == "@F1@" &&
            multiAdopDoc.People[2].Events[1].AdoptionFamilyPointer == "@F2@",
            "DEAT Y vs bare DEAT, dual same-family FOSTER+ADOPTED FAMC, and separate ADOP event mappings parsed");
        var multiAdopRt = GedcomInteroperability.PreviewText(GedcomAuthorizedExporter.ExportDocument(multiAdopDoc)).Document!;
        Check(GedcomGraphNormalizer.AreEquivalent(multiAdopDoc, multiAdopRt) &&
            multiAdopRt.People[0].Events[0].OccurrenceConfirmed &&
            multiAdopRt.People[2].ChildOfFamilies.Count(c => c.FamilyPointer == "@F1@") == 2,
            "DEAT Y, dual same-family FAMC, and separate ADOP events round-trip identically");

        // Delimiter collision safety: "Town|Ledger" + "Clerk" != "Town" + "Ledger|Clerk" and ["a,b"] != ["a","b"].
        var delimA = "0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME Alex /Cedar/\n1 SOUR @S1@\n2 DATA\n3 TEXT a,b\n0 @S1@ SOUR\n1 TITL Town|Ledger\n1 AUTH Clerk\n0 TRLR\n";
        var delimB = "0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME Alex /Cedar/\n1 SOUR @S1@\n2 DATA\n3 TEXT a\n3 TEXT b\n0 @S1@ SOUR\n1 TITL Town\n1 AUTH Ledger|Clerk\n0 TRLR\n";
        Check(!GedcomGraphNormalizer.AreEquivalent(
            GedcomInteroperability.PreviewText(delimA).Document!,
            GedcomInteroperability.PreviewText(delimB).Document!),
            "structured JSON normalization prevents pipe and comma delimiter collisions");

        // Directed 3-cycle of identically named people remains equivalent under I1<->I2 swap!
        var cycleA = "0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME Twin /Cedar/\n1 ASSO @I2@\n2 ROLE FRIEND\n0 @I2@ INDI\n1 NAME Twin /Cedar/\n1 ASSO @I3@\n2 ROLE FRIEND\n0 @I3@ INDI\n1 NAME Twin /Cedar/\n1 ASSO @I1@\n2 ROLE FRIEND\n0 TRLR\n";
        var cycleB = cycleA.Replace("@I1@", "@T@", StringComparison.Ordinal)
            .Replace("@I2@", "@I1@", StringComparison.Ordinal)
            .Replace("@T@", "@I2@", StringComparison.Ordinal);
        Check(GedcomGraphNormalizer.AreEquivalent(
            GedcomInteroperability.PreviewText(cycleA).Document!,
            GedcomInteroperability.PreviewText(cycleB).Document!),
            "directed 3-cycle of identical-name people compares equal after pointer swap");

        // Regression: 16 identical disconnected people normalize instantly; HUSB+WIFE dual ADOP events merge to Both;
        // unsupported level-2 event sub-tag (CAUS) emits ReviewWarning!
        var sixteenIdentical = "0 HEAD\n1 GEDC\n2 VERS 7.0\n" +
            string.Concat(Enumerable.Range(1, 16).Select(i => $"0 @I{i}@ INDI\n1 NAME Same /Cedar/\n")) + "0 TRLR\n";
        var sixteenDoc = GedcomInteroperability.PreviewText(sixteenIdentical).Document!;
        Check(GedcomGraphNormalizer.AreEquivalent(sixteenDoc, sixteenDoc),
            "16 identical disconnected people normalize within strict work budget");

        var dualAdopSameFam = """
            0 HEAD
            1 GEDC
            2 VERS 7.0
            0 @I1@ INDI
            1 NAME Rowan /Cedar/
            1 DEAT
            2 CAUS Synthetic accident
            1 FAMS @F1@
            0 @I2@ INDI
            1 NAME Willow /Linden/
            1 FAMS @F1@
            0 @I3@ INDI
            1 NAME Sage /Cedar/
            1 ADOP
            2 DATE 1991
            2 FAMC @F1@
            3 ADOP HUSB
            1 ADOP
            2 DATE 1992
            2 FAMC @F1@
            3 ADOP WIFE
            1 FAMC @F1@
            2 PEDI ADOPTED
            0 @F1@ FAM
            1 HUSB @I1@
            1 WIFE @I2@
            1 CHIL @I3@
            0 TRLR
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        var dualAdopRes = GedcomInteroperability.PreviewText(dualAdopSameFam);
        Check(dualAdopRes.Valid &&
            dualAdopRes.Warnings.Contains(GedcomInteroperability.ReviewWarning) &&
            dualAdopRes.Document!.Families[0].Children[0].AdoptedBy == GedcomAdoptedBy.Both,
            "HUSB+WIFE ADOP events on same FAM merge to Both and unsupported level-2 CAUS emits ReviewWarning");
    }

    private static void RunLegacy551AndNormalizationTests()
    {
        var legacyText = ReadFixture("legacy-551-utf8.ged.txt");
        var preview = GedcomInteroperability.Preview(Encoding.UTF8.GetBytes(legacyText));
        Check(preview.Valid && preview.SourceVersion == GedcomVersion.Gedcom551 && preview.Document is not null,
            "5.5.1 UTF-8 fixture valid");
        Check(preview.Warnings.Contains(GedcomInteroperability.LegacyWarning),
            "5.5.1 compatibility warning emitted");

        var doc = preview.Document!;
        var rowan = doc.People.Single(p => p.DisplayName == "Rowan Cedar");
        Check(rowan.Events.Single(e => e.Kind == "BIRT").DateText == "JULIAN 12 MAR 1750",
            "5.5.1 @#DJULIAN@ calendar escape normalized to GEDCOM 7 JULIAN");
        Check(rowan.Associations.Single() == new GedcomAssociation("@I3@", "FRIEND", "Harbor guild colleague"),
            "5.5.1 ASSO RELA normalized to role");
        Check(doc.Families.Single().Children.Single().Pedigree == GedcomPedigree.Adopted,
            "5.5.1 PEDI adopted preserved");
        Check(doc.Sources.Single().Title == "Fictional Legacy Parish Register Volume One(Synthetic)",
            "5.5.1 CONT and CONC assembled cleanly");

        // Export 5.5.1 -> GEDCOM 7.0 -> re-import -> normalized graph equivalent!
        var upgraded70 = GedcomAuthorizedExporter.ExportDocument(doc);
        var reimported70 = GedcomInteroperability.PreviewText(upgraded70);
        Check(reimported70.Valid && reimported70.SourceVersion == GedcomVersion.Gedcom70 &&
            GedcomGraphNormalizer.AreEquivalent(doc, reimported70.Document!),
            "5.5.1 to 7.0 upgrade round-trips identically");

        // Calendar escapes for HEBREW, FRENCH R, GREGORIAN and inline 5.5.1 source citation.
        var calAndInline = """
            0 HEAD
            1 GEDC
            2 VERS 5.5.1
            1 CHAR UTF-8
            0 @I1@ INDI
            1 NAME Aria /Pine/
            1 BIRT
            2 DATE @#DHEBREW@ 15 TISHREI 5700
            2 SOUR Inline legacy note source
            1 DEAT
            2 DATE @#DFRENCH R@ 5 VEND 10
            1 BURI
            2 DATE @#DGREGORIAN@ 1805
            1 FAMC @F1@
            2 PEDI SEALING
            0 @I2@ INDI
            1 NAME Nova /Pine/
            1 FAMC @F1@
            2 PEDI OTHER
            0 @I3@ INDI
            1 NAME Eden /Pine/
            1 FAMS @F1@
            0 @F1@ FAM
            1 WIFE @I3@
            1 CHIL @I1@
            1 CHIL @I2@
            1 SOUR Inline family citation
            0 TRLR
            """;
        var calPreview = GedcomInteroperability.PreviewText(calAndInline);
        Check(calPreview.Valid && calPreview.Warnings.Contains(GedcomInteroperability.InlineSourceWarning),
            "5.5.1 calendar escapes and inline SOUR accepted with warning");
        Check(calPreview.Document!.People[0].Events[0].DateText == "HEBREW 15 TISHREI 5700" &&
            calPreview.Document.People[0].Events[1].DateText == "FRENCH_R 5 VEND 10" &&
            calPreview.Document.People[0].Events[2].DateText == "GREGORIAN 1805",
            "all 5.5.1 calendars converted cleanly");

        // Regression: 5.5.1 inline SOUR citations convert to referenced @S_INLINE_N@ records instead of being dropped!
        var convertedInline70 = GedcomAuthorizedExporter.ExportDocument(calPreview.Document);
        var reimportedInline = GedcomInteroperability.PreviewText(convertedInline70).Document!;
        Check(reimportedInline.Sources.Count == 2 &&
            reimportedInline.Sources.Any(s => s.Title == "Inline legacy note source") &&
            reimportedInline.Sources.Any(s => s.Title == "Inline family citation"),
            "5.5.1 inline SOUR citations converted to referenced GEDCOM 7 SOUR records");

        // 5.5.1 negative encoding/calendar cases.
        Check(!GedcomInteroperability.PreviewText(legacyText.Replace("1 CHAR UTF-8\n", "", StringComparison.Ordinal)).Valid,
            "5.5.1 without CHAR UTF-8 rejected");
        Check(!GedcomInteroperability.PreviewText(legacyText.Replace("1 CHAR UTF-8", "1 CHAR ANSI", StringComparison.Ordinal)).Valid,
            "5.5.1 ANSI rejected");
        Check(!GedcomInteroperability.PreviewText(legacyText.Replace("1 CHAR UTF-8", "1 CHAR UTF-8\n1 CHAR UTF-8", StringComparison.Ordinal)).Valid,
            "duplicate CHAR rejected");
        Check(!GedcomInteroperability.PreviewText(legacyText.Replace("@#DJULIAN@", "@#DUNKNOWN@", StringComparison.Ordinal)).Valid,
            "unsupported 5.5.1 calendar escape rejected");
        Check(!GedcomInteroperability.PreviewText(legacyText.Replace("@#DJULIAN@ 12 MAR 1750", "@#DJULIAN 12 MAR 1750", StringComparison.Ordinal)).Valid,
            "unclosed 5.5.1 calendar escape rejected");
    }

    private static void RunReconciliationTests()
    {
        const string input = """
            0 HEAD
            1 GEDC
            2 VERS 7.0
            0 @I1@ INDI
            1 NAME Avery /Linden/
            1 BIRT
            2 DATE 1950
            1 DEAT
            2 DATE 2010
            0 @I2@ INDI
            1 NAME AVERY /LINDEN/
            1 BIRT
            2 DATE 1951
            0 @I3@ INDI
            1 NAME Ann/Abel/
            0 @I4@ INDI
            1 NAME Annabel
            0 TRLR
            """;

        var candidates = new[]
        {
            new GedcomExistingPersonCandidate("cand-death-conflict", "Avery Linden", "1950", "2012"),
            new GedcomExistingPersonCandidate("cand-exact", "avery /linden/", "1950", "2010"),
            new GedcomExistingPersonCandidate("cand-possible", "Avery Linden", null, null),
            new GedcomExistingPersonCandidate("cand-annabel", "Annabel", null, null)
        };

        var resultA = GedcomInteroperability.PreviewText(input, candidates);
        var resultB = GedcomInteroperability.PreviewText(input, candidates.Reverse().ToArray());
        Check(resultA.Valid && resultB.Valid && resultA.Matches.SequenceEqual(resultB.Matches),
            "reconciliation matches are deterministic regardless of candidate order");

        Check(resultA.Matches.Contains(new GedcomReconciliationMatch("@I1@", "@I2@", "incoming", "birth-date-conflict")),
            "incoming birth date conflict classified");
        Check(resultA.Matches.Contains(new GedcomReconciliationMatch("@I1@", "cand-exact", "existing", "exact-match")),
            "existing exact match classified");
        Check(resultA.Matches.Contains(new GedcomReconciliationMatch("@I1@", "cand-death-conflict", "existing", "death-date-conflict")),
            "existing death date conflict classified");
        Check(resultA.Matches.Contains(new GedcomReconciliationMatch("@I1@", "cand-possible", "existing", "possible-duplicate")),
            "existing possible duplicate classified");
        Check(resultA.Matches.All(m => m.IncomingPointer != "@I3@"),
            "surname delimiter boundary prevents false Ann/Abel vs Annabel match");
        Check(resultA.Matches.Contains(new GedcomReconciliationMatch("@I4@", "cand-annabel", "existing", "possible-duplicate")),
            "Annabel matches only Annabel");

        // Invalid candidate and duplicate candidate ID rejected.
        Check(!GedcomInteroperability.PreviewText(input,
            [new("dup", "Avery Linden"), new("dup", "Other Person")]).Valid,
            "duplicate candidate IDs rejected");
        Check(!GedcomInteroperability.PreviewText(input,
            Enumerable.Range(0, 1001).Select(i => new GedcomExistingPersonCandidate($"c{i}", $"Person {i}")).ToArray()).Valid,
            "candidate count > 1000 rejected");
    }

    private static void RunAuthorizedExportAndSidecarTests()
    {
        var viewer = Guid.NewGuid();
        var family = Guid.NewGuid();
        var branch = Guid.NewGuid();

        var pParent1 = new Person(Guid.NewGuid(), "Rowan /Cedar/", IsLiving: false);
        var pParent2 = new Person(Guid.NewGuid(), "Willow /Linden/", IsLiving: true);
        var pChild = new Person(Guid.NewGuid(), "Sage /Cedar/", IsLiving: true);
        var pMinor = new Person(Guid.NewGuid(), "Pip /Cedar/", IsLiving: true);
        var pFriend = new Person(Guid.NewGuid(), "Cypress /Maple/", IsLiving: true);
        var pHidden = new Person(Guid.NewGuid(), "SECRET HIDDEN RELATIVE", IsLiving: true);

        var srcVisible = new GedcomExportSource(Guid.NewGuid(), "Fictional Town Ledger", "Archivist", "Northbridge");
        var srcHiddenOnly = new GedcomExportSource(Guid.NewGuid(), "SECRET PRIVATE DIARY");

        var relSpouse = Relationship.Create(pParent1.Id, pParent2.Id, RelationKind.Spouse);
        var relParent1 = Relationship.Create(pParent1.Id, pChild.Id, RelationKind.Parent);
        var relParent2 = Relationship.Create(pParent2.Id, pChild.Id, RelationKind.Parent);
        var relSingleParent = Relationship.Create(pParent2.Id, pMinor.Id, RelationKind.Parent);
        var relMinorFriend = Relationship.Create(pFriend.Id, pMinor.Id, RelationKind.Friend, "SECRET-MINOR-CLUB");
        var relFriend = Relationship.Create(pParent1.Id, pFriend.Id, RelationKind.Friend, "Workshop colleague");
        var relMentor = Relationship.Create(pFriend.Id, pChild.Id, RelationKind.Mentor, "Botany advisor");
        var relHiddenEdge = Relationship.Create(pParent1.Id, pHidden.Id, RelationKind.Parent);
        var relUnauthorizedEdge = Relationship.Create(pParent2.Id, pFriend.Id, RelationKind.Neighbor);

        var provSpouse = RelationshipProvenance.Create(family, branch, relSpouse,
            AssociationCategory.Genealogical, "Civil marriage ledger", new DateOnly(1972, 6, 10));
        var provParent = RelationshipProvenance.Create(family, branch, relParent1,
            AssociationCategory.Genealogical, "Adoption decree");
        var provMinorParent = RelationshipProvenance.Create(family, branch, relSingleParent,
            AssociationCategory.Genealogical, "SECRET-MINOR-PROVENANCE", new DateOnly(2019, 1, 1));
        var provFriend = RelationshipProvenance.Create(family, branch, relFriend,
            AssociationCategory.Social, "Workshop chronicle", new DateOnly(1960, 1, 1), new DateOnly(1990, 1, 1));

        var people = new[]
        {
            new GedcomExportPerson(pParent1, Sex: "M", IsMinor: false,
                Events:
                [
                    new("BIRT", "ABT 1945", "Northbridge", null, [new(srcVisible.SourceId, "p. 4", "Birth line")]),
                    new("DEAT", "2020", "Northbridge", null, null)
                ],
                Citations: [new(srcVisible.SourceId)],
                MediaPaths: [@"C:\private\photo.jpg"],
                PrivateNote: "SECRET PERSONAL NOTE",
                ContactInfo: "secret@private.invalid"),
            new GedcomExportPerson(pParent2, Sex: "F", IsMinor: false,
                Events:
                [
                    new("BIRT", "1947-SECRET-BIRTH", "Northbridge", null,
                        [new(srcVisible.SourceId, "p. 9", "Born 1947-SECRET-BIRTH")]),
                    new("RESI", "1995", "Westvale", null, null)
                ]),
            new GedcomExportPerson(pChild, Sex: "X", IsMinor: false,
                Events: [new("BIRT", "1976", null, null, null)]),
            new GedcomExportPerson(pMinor, Sex: "F", IsMinor: true,
                Events: [new("BIRT", "2018-MINOR-SECRET", "Secret School", null, null)]),
            new GedcomExportPerson(pFriend, Sex: "U", IsMinor: false,
                Events: [new("BIRT", null, null, null, null, null, OccurrenceConfirmed: true)]),
            new GedcomExportPerson(pHidden, Sex: "M", IsMinor: false,
                Events: [new("BIRT", "1955-HIDDEN", null, null, [new(srcHiddenOnly.SourceId)])])
        };

        var srcAdoptionDecree = new GedcomExportSource(Guid.NewGuid(), "Fictional Adoption Decree Book");
        var rels = new[]
        {
            new GedcomExportRelationship(relSpouse, GedcomPedigree.Birth, provSpouse,
                FamilyEvents: [new("MARR", "10 JUN 1972", "Northbridge", null, [new(srcVisible.SourceId)])],
                Citations: [new(srcVisible.SourceId)]),
            new GedcomExportRelationship(relParent1, GedcomPedigree.Adopted, provParent,
                Citations: [new(srcAdoptionDecree.SourceId)]),
            new GedcomExportRelationship(relParent2, GedcomPedigree.Adopted),
            new GedcomExportRelationship(relSingleParent, GedcomPedigree.Foster, provMinorParent),
            new GedcomExportRelationship(relMinorFriend),
            new GedcomExportRelationship(relFriend, GedcomPedigree.Birth, provFriend),
            new GedcomExportRelationship(relMentor),
            new GedcomExportRelationship(relHiddenEdge),
            new GedcomExportRelationship(relUnauthorizedEdge)
        };

        var branchGrants = new[]
        {
            new BranchVisibilityGrant(viewer, family, branch, MembershipState.Active,
                new HashSet<Guid> { pParent1.Id, pParent2.Id, pChild.Id, pMinor.Id, pFriend.Id },
                new HashSet<Guid> { relSpouse.Id, relParent1.Id, relParent2.Id, relSingleParent.Id, relMinorFriend.Id, relFriend.Id, relMentor.Id, relHiddenEdge.Id })
        };

        // Notice: pParent2 has DisplayName + LifeEvent, NO BirthDate!
        // pMinor has DisplayName + BirthDate + LifeEvent, NO MinorDetails!
        var fieldPolicy = new FieldPrivacyPolicy(family,
        [
            new FamilyFieldGrant(viewer, family, pParent1.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName, ProfileField.BirthDate, ProfileField.LifeEvent }),
            new FamilyFieldGrant(viewer, family, pParent2.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName, ProfileField.LifeEvent }),
            new FamilyFieldGrant(viewer, family, pChild.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName, ProfileField.BirthDate, ProfileField.LifeEvent }),
            new FamilyFieldGrant(viewer, family, pMinor.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName, ProfileField.BirthDate, ProfileField.LifeEvent }),
            new FamilyFieldGrant(viewer, family, pFriend.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName, ProfileField.LifeEvent })
        ]);

        var request = new GedcomAuthorizedExportRequest(
            viewer, family, branch, people, rels, [srcVisible, srcAdoptionDecree, srcHiddenOnly], branchGrants, fieldPolicy);
        var result = GedcomAuthorizedExporter.ExportAuthorizedAsync(request).GetAwaiter().GetResult();

        // Zero private leaks in GEDCOM, sidecar JSON, or warnings!
        var combinedOutput = result.GedcomText + "\n" + result.SidecarJson + "\n" + string.Join("\n", result.Warnings);
        foreach (var forbidden in new[]
        {
            "SECRET HIDDEN RELATIVE",
            "SECRET PRIVATE DIARY",
            "SECRET PERSONAL NOTE",
            "secret@private.invalid",
            "photo.jpg",
            "1947-SECRET-BIRTH",
            "2018-MINOR-SECRET",
            "Secret School",
            "SECRET-MINOR-PROVENANCE",
            "SECRET-MINOR-CLUB",
            "1955-HIDDEN",
            pHidden.Id.ToString("D"),
            "NEIGHBOR"
        })
        {
            Check(!combinedOutput.Contains(forbidden, StringComparison.Ordinal),
                $"authorized export must never leak forbidden value: {forbidden}");
        }

        // Verify valid GEDCOM 7.0 round-trip & sidecar semantics.
        var reimported = GedcomInteroperability.PreviewText(result.GedcomText);
        Check(reimported.Valid && reimported.Document is not null, "authorized export re-imports cleanly");
        var reDoc = reimported.Document!;
        Check(reDoc.People.Count == 5 &&
            reDoc.Sources.Count == 2 &&
            reDoc.Sources.Any(s => s.Title == "Fictional Town Ledger") &&
            reDoc.Sources.Any(s => s.Title == "Fictional Adoption Decree Book") &&
            reDoc.People.Single(p => p.DisplayName == "Cypress Maple").Events.Single().OccurrenceConfirmed,
            "authorized export omits hidden person/source, retains parent-edge decree citation, and retains BIRT Y");

        var reRowan = reDoc.People.Single(p => p.DisplayName == "Rowan Cedar");
        Check(reRowan.Events.Any(e => e.Kind == "BIRT" && e.DateText == "ABT 1945") &&
            reRowan.Events.Any(e => e.Kind == "DEAT" && e.DateText == "2020") &&
            reRowan.Associations.Any(a => a.Role == "FRIEND" && a.Phrase == "Workshop colleague"),
            "authorized events and social ASSO preserved");

        var reWillow = reDoc.People.Single(p => p.DisplayName == "Willow Linden");
        Check(reWillow.Events.Single(e => e.Kind == "BIRT").DateText is null &&
            reWillow.Events.Single(e => e.Kind == "BIRT").Place == "Northbridge",
            "restricted birth date omitted while permitted place retained");

        var rePip = reDoc.People.Single(p => p.DisplayName == "Pip Cedar");
        Check(rePip.Events.Count == 0 && rePip.Sex is null,
            "minor details and SEX omitted without MinorDetails field grant");

        Check(reDoc.Families.Any(f => f.Children.Any(c => c.Pedigree == GedcomPedigree.Adopted)) &&
            reDoc.Families.Any(f => f.Children.Any(c => c.Pedigree == GedcomPedigree.Foster)),
            "adopted and foster pedigrees preserved in export");

        // Sidecar JSON round-trip.
        var parsedSidecar = GedcomAuthorizedExporter.ParseSidecar(result.SidecarJson);
        Check(parsedSidecar.SchemaVersion == GedcomAuthorizedExporter.SidecarSchemaVersion &&
            parsedSidecar.PeopleMetadata.Count == 5 &&
            parsedSidecar.CoupleLinks.Count == 1 &&
            parsedSidecar.CoupleLinks[0].Kind == "Spouse" &&
            parsedSidecar.SocialLinks.Count == 3 &&
            parsedSidecar.SocialLinks.Any(s => s.Kind == "Friend" && s.Citation == "Workshop chronicle") &&
            parsedSidecar.Provenance.Count == 2 &&
            result.Warnings.Count == 2,
            "versioned sidecar JSON round-trips couple kinds, social links, provenance, and visibility metadata");

        // Security regressions: GEDCOM line/record injection & cross-branch provenance denied!
        var injectedLabelRel = Relationship.Create(pParent1.Id, pFriend.Id, RelationKind.Friend,
            "Colleague\n0 @I99@ INDI\n1 NAME Injected /Person/");
        var injectedGrants = new[]
        {
            new BranchVisibilityGrant(viewer, family, branch, MembershipState.Active,
                new HashSet<Guid> { pParent1.Id, pFriend.Id }, new HashSet<Guid> { injectedLabelRel.Id })
        };
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(
            request with { Relationships = [new(injectedLabelRel)], TrustedBranchGrants = injectedGrants }).GetAwaiter().GetResult(),
            "newline injection via Relationship.Label rejected");
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(
            request with
            {
                People = [new(pParent1, Events: [new("BIRT", "1945", "City\n1 DEAT\n2 DATE 2000")])],
                Relationships = [],
                TrustedBranchGrants = injectedGrants
            }).GetAwaiter().GetResult(), "newline injection via event Place rejected");
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(
            request with
            {
                People = [new(pParent1, Events: [new("BADTAG", "1945")])],
                Relationships = [],
                TrustedBranchGrants = injectedGrants
            }).GetAwaiter().GetResult(), "unsupported event tag rejected");
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportDocument(new GedcomDocument(
            GedcomVersion.Gedcom70,
            [new("@I1@", "Rowan", "Rowan\n0 @I99@ INDI\n1 NAME Injected", null, [], [], [], [], [])], [], [])),
            "ExportDocument rejects embedded newline record injection");
        var wrongBranchProv = RelationshipProvenance.Create(family, Guid.NewGuid(), relSpouse,
            AssociationCategory.Genealogical, "Other branch citation");
        Throws<UnauthorizedAccessException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(
            request with { Relationships = [new(relSpouse, Provenance: wrongBranchProv)] }).GetAwaiter().GetResult(),
            "cross-branch RelationshipProvenance rejected");

        // Regression: co-parents WITHOUT Spouse/Partner edge stay in separate single-parent FAMs (no invented couple!),
        // multiple pedigrees for the same child+parent survive export, and explicit Sibling + Partner + Neighbor (NGHBR) preserved!
        var coParentRel1 = Relationship.Create(pParent1.Id, pChild.Id, RelationKind.Parent);
        var coParentRel2 = Relationship.Create(pParent2.Id, pChild.Id, RelationKind.Parent);
        var secondPedRel = Relationship.Create(pParent1.Id, pChild.Id, RelationKind.Parent);
        var siblingRel = Relationship.Create(pChild.Id, pFriend.Id, RelationKind.Sibling, "Half-sibling");
        var partnerRel = Relationship.Create(pParent1.Id, pFriend.Id, RelationKind.Partner);
        var neighborRel = Relationship.Create(pParent2.Id, pFriend.Id, RelationKind.Neighbor, "Across street");
        var coGrants = new[]
        {
            new BranchVisibilityGrant(viewer, family, branch, MembershipState.Active,
                new HashSet<Guid> { pParent1.Id, pParent2.Id, pChild.Id, pFriend.Id },
                new HashSet<Guid> { coParentRel1.Id, coParentRel2.Id, secondPedRel.Id, siblingRel.Id, partnerRel.Id, neighborRel.Id })
        };
        var coResult = GedcomAuthorizedExporter.ExportAuthorizedAsync(new GedcomAuthorizedExportRequest(
            viewer, family, branch,
            [new(pParent1, Sex: "F"), new(pParent2, Sex: "M"), new(pChild), new(pFriend)],
            [
                new(coParentRel1, GedcomPedigree.Birth),
                new(secondPedRel, GedcomPedigree.Adopted),
                new(coParentRel2, GedcomPedigree.Birth),
                new(siblingRel),
                new(partnerRel),
                new(neighborRel)
            ], [], coGrants, fieldPolicy)).GetAwaiter().GetResult();
        var coDoc = GedcomInteroperability.PreviewText(coResult.GedcomText).Document!;
        Check(coDoc.Families.Count == 4 &&
            coDoc.Families.Count(f => f.Parents.Count == 1) == 3 &&
            coDoc.Families.Any(f => f.Children.Any(c => c.Pedigree == GedcomPedigree.Birth)) &&
            coDoc.Families.Any(f => f.Children.Any(c => c.Pedigree == GedcomPedigree.Adopted)) &&
            coResult.Sidecar.CoupleLinks.Single().Kind == "Partner" &&
            coResult.Sidecar.SiblingLinks.Single().Label == "Half-sibling" &&
            coDoc.People.Any(p => p.Associations.Any(a => a.Role == "NGHBR" && a.Phrase == "Across street")),
            "unrelated co-parents never invent couples, dual pedigrees survive, Sibling/Partner preserved, Neighbor uses NGHBR");

        // Regression: duplicate parent links for same (parent, child, pedigree) in a couple never pair a parent with themselves!
        var dupParentEdge1 = Relationship.Create(pParent1.Id, pChild.Id, RelationKind.Parent);
        var dupParentEdge2 = Relationship.Create(pParent1.Id, pChild.Id, RelationKind.Parent);
        var dupPairGrants = new[]
        {
            new BranchVisibilityGrant(viewer, family, branch, MembershipState.Active,
                new HashSet<Guid> { pParent1.Id, pParent2.Id, pChild.Id },
                new HashSet<Guid> { relSpouse.Id, dupParentEdge1.Id, dupParentEdge2.Id })
        };
        var dupPairExport = GedcomAuthorizedExporter.ExportAuthorizedAsync(new GedcomAuthorizedExportRequest(
            viewer, family, branch,
            [new(pParent1, Sex: "M"), new(pParent2, Sex: "F"), new(pChild)],
            [new(relSpouse), new(dupParentEdge1), new(dupParentEdge2)], [], dupPairGrants, fieldPolicy)).GetAwaiter().GetResult();
        Check(GedcomInteroperability.PreviewText(dupPairExport.GedcomText).Valid,
            "duplicate parent links for same parent in couple do not self-pair or fail export");

        // Regression: sidecar size cap > 256 KiB fails closed on export even when GEDCOM fits!
        var bigSocialLinks = Enumerable.Range(0, 600)
            .Select(_ =>
            {
                var link = Relationship.Create(pParent1.Id, pFriend.Id, RelationKind.Friend, new string('L', 100));
                var prov = RelationshipProvenance.Create(family, branch, link, AssociationCategory.Social, new string('C', 400));
                return new GedcomExportRelationship(link, GedcomPedigree.Birth, prov);
            })
            .ToArray();
        var bigSocialGrants = new[]
        {
            new BranchVisibilityGrant(viewer, family, branch, MembershipState.Active,
                new HashSet<Guid> { pParent1.Id, pFriend.Id },
                bigSocialLinks.Select(r => r.Link.Id).ToHashSet())
        };
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(
            new GedcomAuthorizedExportRequest(viewer, family, branch,
                [new(pParent1), new(pFriend)], bigSocialLinks, [], bigSocialGrants, fieldPolicy)).GetAwaiter().GetResult(),
            "oversized sidecar JSON > 256 KiB fails closed");

        // Negative export and sidecar tests.
        Throws<UnauthorizedAccessException>(() =>
            GedcomAuthorizedExporter.ExportAuthorizedAsync(request with { ViewerId = Guid.Empty }).GetAwaiter().GetResult(),
            "empty viewer denied");
        Throws<UnauthorizedAccessException>(() =>
            GedcomAuthorizedExporter.ExportAuthorizedAsync(request with { FamilyId = Guid.NewGuid() }).GetAwaiter().GetResult(),
            "mismatched field policy family denied");
        Throws<InvalidOperationException>(() =>
            GedcomAuthorizedExporter.ExportAuthorizedAsync(request with { People = [people[0], people[0]] }).GetAwaiter().GetResult(),
            "duplicate export people rejected");
        Throws<InvalidOperationException>(() =>
            GedcomAuthorizedExporter.ExportAuthorizedAsync(request with { Sources = [srcVisible, srcVisible] }).GetAwaiter().GetResult(),
            "duplicate export sources rejected");
        Throws<InvalidOperationException>(() =>
            GedcomAuthorizedExporter.ExportAuthorizedAsync(request with { Relationships = [rels[0], rels[0]] }).GetAwaiter().GetResult(),
            "duplicate export relationships rejected");
        Throws<InvalidOperationException>(() =>
            GedcomAuthorizedExporter.ExportAuthorizedAsync(request with { Sources = [] }).GetAwaiter().GetResult(),
            "citation to unknown source fails closed");
        Throws<InvalidDataException>(() => GedcomAuthorizedExporter.ParseSidecar(""), "empty sidecar rejected");
        Throws<InvalidDataException>(() => GedcomAuthorizedExporter.ParseSidecar("{bad json"), "malformed sidecar JSON rejected");
        Throws<InvalidDataException>(() => GedcomAuthorizedExporter.ParseSidecar("""{"schemaVersion":"wrong","gedcomVersion":"7.0","peopleMetadata":[],"socialLinks":[],"provenance":[]}"""),
            "wrong sidecar schema version rejected");
    }

    private static void RunModerationPersistenceTests()
    {
        var folder = Path.Join(Path.GetTempPath(), "familytree-gedcom-mod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var dbPath = Path.Join(folder, "fictional.sqlite");
        var key = RandomNumberGenerator.GetBytes(32);

        try
        {
            var family = Guid.NewGuid();
            var otherFamily = Guid.NewGuid();
            var branch = Guid.NewGuid();
            var admin1 = Guid.NewGuid();
            var admin2 = Guid.NewGuid();
            var member = Guid.NewGuid();
            var outsider = Guid.NewGuid();

            using var store = new SqliteFamilyStore(dbPath, key);
            store.CreateFictionalFamily(family, admin1);
            store.CreateFictionalFamily(otherFamily, outsider);
            EnrollActive(store, family, admin1, admin2);
            store.PromoteAdministrator(family, admin1, admin2);
            EnrollActive(store, family, admin1, member);

            // Seed one authorized existing living person and one hidden existing person.
            var existingVisible = new Person(Guid.NewGuid(), "Rowan Cedar", IsLiving: true);
            var existingHidden = new Person(Guid.NewGuid(), "Briar Meadow", IsLiving: true);
            store.ReviewPerson(family, admin1, store.ProposePerson(family, member, existingVisible), true);
            store.ReviewPerson(family, admin1, store.ProposePerson(family, member, existingHidden), true);

            var grants = new SqliteGraphGrantStore(dbPath);
            grants.GrantPerson(family, branch, admin1, member, existingVisible.Id);
            grants.GrantDisplayName(family, branch, admin1, member, existingVisible.Id);
            // Notice: existingHidden is NOT granted to member!

            var currentActor = admin1;
            using var provider = new SqliteReviewedGedcomImportProvider(dbPath, key, () => currentActor);

            var gedcomNoConflict = """
                0 HEAD
                1 GEDC
                2 VERS 7.0
                0 @I1@ INDI
                1 NAME Linden /Oak/
                1 SEX M
                1 BIRT
                2 DATE 1970
                1 FAMS @F1@
                1 ASSO @I3@
                2 ROLE FRIEND
                3 PHRASE Cycling partner
                0 @I2@ INDI
                1 NAME Maple /Oak/
                1 SEX F
                1 FAMS @F1@
                0 @I3@ INDI
                1 NAME Juniper /Oak/
                1 ADOP
                2 FAMC @F1@
                3 ADOP HUSB
                1 FAMC @F1@
                2 PEDI ADOPTED
                0 @F1@ FAM
                1 HUSB @I1@
                1 WIFE @I2@
                1 CHIL @I3@
                1 MARR
                2 DATE 1995
                0 TRLR
                """.Replace("\r\n", "\n", StringComparison.Ordinal);
            var cleanBytes = Encoding.UTF8.GetBytes(gedcomNoConflict);

            // 0. Branch authority required: member without branch grant is denied!
            currentActor = member;
            Throws<UnauthorizedAccessException>(() => provider.StageAsync(family, branch, cleanBytes).GetAwaiter().GetResult(),
                "membership alone without branch submission authority denied");

            // Grant branch submit/review authorities via active admin1.
            currentActor = admin1;
            provider.GrantBranchAuthority(family, branch, member, canSubmit: true, canReview: false);
            provider.GrantBranchAuthority(family, branch, admin1, canSubmit: true, canReview: true);
            provider.GrantBranchAuthority(family, branch, admin2, canSubmit: true, canReview: true);
            grants.GrantPerson(family, branch, admin1, admin1, existingVisible.Id);
            grants.GrantDisplayName(family, branch, admin1, admin1, existingVisible.Id);
            currentActor = member;

            // 1. Stage writes ZERO rows to people/relationships.
            var peopleBefore = store.ReadPeople(family, admin1).Count;
            var relsBefore = store.ReadRelationships(family, admin1).Count;
            var auditBefore = store.CountAudit(family, admin1);

            var proposalId = provider.StageAsync(family, branch, cleanBytes).GetAwaiter().GetResult();
            Check(proposalId != Guid.Empty, "staged proposal returns ID");
            Check(store.ReadPeople(family, admin1).Count == peopleBefore &&
                store.ReadRelationships(family, admin1).Count == relsBefore &&
                store.CountAudit(family, admin1) == auditBefore + 1,
                "staging mutates zero graph rows and records privacy-safe audit");

            // 2. Access control on ReadForReviewAsync (uniform denial, no existence oracle).
            currentActor = member; // submitter + non-admin
            Throws<UnauthorizedAccessException>(() => provider.ReadForReviewAsync(proposalId).GetAwaiter().GetResult(),
                "submitter cannot read own proposal for review");
            currentActor = outsider; // admin of another family
            Throws<UnauthorizedAccessException>(() => provider.ReadForReviewAsync(proposalId).GetAwaiter().GetResult(),
                "cross-family admin cannot read proposal");
            currentActor = admin1;
            Throws<UnauthorizedAccessException>(() => provider.ReadForReviewAsync(Guid.NewGuid()).GetAwaiter().GetResult(),
                "missing proposal returns same UnauthorizedAccessException");

            // Admin2 without branch review authority is denied!
            provider.RevokeBranchAuthority(family, branch, admin2);
            currentActor = admin2;
            Throws<UnauthorizedAccessException>(() => provider.ReadForReviewAsync(proposalId).GetAwaiter().GetResult(),
                "admin without branch review authority denied");
            currentActor = admin1;
            provider.GrantBranchAuthority(family, branch, admin2, canSubmit: true, canReview: true);

            // 3. Independent admin reads review material and approves atomically.
            var material = provider.ReadForReviewAsync(proposalId).GetAwaiter().GetResult();
            Check(material.ProposalId == proposalId && material.CanonicalPayload.Contains("Linden Oak", StringComparison.Ordinal),
                "independent admin receives exact canonical payload and binding");

            // Wrong binding fails closed.
            Throws<InvalidDataException>(() => provider.ApproveAsync(proposalId, "0000").GetAwaiter().GetResult(),
                "wrong payload binding rejected");

            // Self-approval blocked even when submitter is an administrator.
            currentActor = admin1;
            var adminStaged = provider.StageAsync(family, branch, cleanBytes).GetAwaiter().GetResult();
            Throws<UnauthorizedAccessException>(() => provider.ReadForReviewAsync(adminStaged).GetAwaiter().GetResult(),
                "admin cannot review own staged import");
            Throws<UnauthorizedAccessException>(() => provider.ApproveAsync(adminStaged, material.PayloadBinding).GetAwaiter().GetResult(),
                "admin cannot self-approve own staged import");

            // Admin2 rejects admin1's proposal -> zero writes, replay blocked, state rollback tampering blocked!
            currentActor = admin2;
            var adminStagedMaterial = provider.ReadForReviewAsync(adminStaged).GetAwaiter().GetResult();
            provider.RejectAsync(adminStaged, adminStagedMaterial.PayloadBinding).GetAwaiter().GetResult();
            Check(store.ReadPeople(family, admin1).Count == peopleBefore &&
                store.ReadRelationships(family, admin1).Count == relsBefore &&
                provider.ReadAppliedPlanAsync(family, branch, adminStaged).GetAwaiter().GetResult() is null,
                "rejected proposal leaves zero graph writes and zero applied metadata");
            Throws<InvalidOperationException>(() => provider.ApproveAsync(adminStaged, adminStagedMaterial.PayloadBinding).GetAwaiter().GetResult(),
                "cannot approve an already rejected proposal");
            Throws<InvalidOperationException>(() => provider.RejectAsync(adminStaged, adminStagedMaterial.PayloadBinding).GetAwaiter().GetResult(),
                "cannot reject an already rejected proposal");
            using (var rawState = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
            {
                rawState.Open();
                using var cmd = rawState.CreateCommand();
                cmd.CommandText = "UPDATE gedcom_import_proposals SET state='Pending', reviewer=NULL WHERE id=$id;";
                cmd.Parameters.AddWithValue("$id", adminStaged.ToString("D"));
                cmd.ExecuteNonQuery();
            }
            Throws<InvalidDataException>(() => provider.ApproveAsync(adminStaged, adminStagedMaterial.PayloadBinding).GetAwaiter().GetResult(),
                "plaintext state rollback tampering fails state_envelope check");

            // Verify candidates_digest is keyed (does not match unkeyed SHA-256 of visible person name).
            using (var rawDigest = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
            {
                rawDigest.Open();
                using var cmd = rawDigest.CreateCommand();
                cmd.CommandText = "SELECT candidates_digest FROM gedcom_import_proposals WHERE id=$id;";
                cmd.Parameters.AddWithValue("$id", proposalId.ToString("D"));
                var storedDigest = (string)cmd.ExecuteScalar()!;
                var unkeyedGuess = Convert.ToHexStringLower(SHA256.HashData(
                    Encoding.UTF8.GetBytes($"{existingVisible.Id:D}|{existingVisible.DisplayName}\n")));
                Check(!string.Equals(storedDigest, unkeyedGuess, StringComparison.Ordinal),
                    "candidates_digest must be keyed and resist offline name guessing");
            }

            // Approve member's clean proposal via admin1.
            currentActor = admin1;
            provider.ApproveAsync(proposalId, material.PayloadBinding).GetAwaiter().GetResult();
            var peopleAfter = store.ReadPeople(family, admin1);
            var relsAfter = store.ReadRelationships(family, admin1);
            Check(peopleAfter.Count == peopleBefore + 3, "approval atomically commits all 3 people");
            Check(relsAfter.Count == relsBefore + 4,
                "approval atomically commits 1 spouse + 1 adopted parent (HUSB) + 1 birth parent (WIFE) + 1 social friend link");
            Check(relsAfter.Count(r => r.Kind == RelationKind.Parent && r.Label == "Adopted") == 1 &&
                relsAfter.Count(r => r.Kind == RelationKind.Parent && r.Label is null) == 1 &&
                relsAfter.Any(r => r.Kind == RelationKind.Friend && r.Label == "Cycling partner") &&
                relsAfter.Any(r => r.Kind == RelationKind.Spouse),
                "SqliteFamilyStore decrypts all approved GEDCOM relationships with ADOP HUSB selectivity");
            var appliedPlan = provider.ReadAppliedPlanAsync(family, branch, proposalId).GetAwaiter().GetResult();
            Check(appliedPlan is not null && appliedPlan.PeopleToAdd.Count == 3 &&
                appliedPlan.ParsedDocument.Families[0].Events.Any(e => e.Kind == "MARR" && e.DateText == "1995"),
                "encrypted imported metadata preserves full ParsedDocument including MARR event");
            Throws<UnauthorizedAccessException>(() => provider.ReadAppliedPlanAsync(family, Guid.NewGuid(), proposalId).GetAwaiter().GetResult(),
                "cross-branch ReadAppliedPlanAsync without branch review authority denied");
            currentActor = member;
            Throws<UnauthorizedAccessException>(() => provider.ReadAppliedPlanAsync(family, branch, proposalId).GetAwaiter().GetResult(),
                "non-admin member denied unredacted ReadAppliedPlanAsync");
            currentActor = admin1;

            // Replay approval blocked.
            Throws<InvalidOperationException>(() => provider.ApproveAsync(proposalId, material.PayloadBinding).GetAwaiter().GetResult(),
                "approved proposal cannot be replayed");

            // 4. Conflict resolution: unresolved duplicate fails closed; MergeIntoExisting + SkipIncoming works; merging into hidden person denied;
            // admin without visibility to merge target denied!
            var gedcomWithConflict = """
                0 HEAD
                1 GEDC
                2 VERS 7.0
                0 @I1@ INDI
                1 NAME Rowan /Cedar/
                1 SEX M
                1 DEAT
                2 DATE 2005
                1 FAMS @F1@
                0 @I2@ INDI
                1 NAME Briar /Meadow/
                1 FAMS @F1@
                0 @I3@ INDI
                1 NAME Rowan /Cedar/
                0 @I4@ INDI
                1 NAME Hazel /Cedar/
                1 FAMC @F1@
                0 @F1@ FAM
                1 HUSB @I1@
                1 WIFE @I2@
                1 CHIL @I4@
                0 TRLR
                """.Replace("\r\n", "\n", StringComparison.Ordinal);
            var conflictBytes = Encoding.UTF8.GetBytes(gedcomWithConflict);
            currentActor = member;

            // Unresolved conflict fails closed.
            Throws<InvalidOperationException>(() => provider.StageAsync(family, branch, conflictBytes).GetAwaiter().GetResult(),
                "StageAsync fails closed when duplicates/conflicts exist");

            // Attempting to merge into existingHidden (not granted to member!) fails closed!
            Throws<UnauthorizedAccessException>(() => provider.StageWithResolutionsAsync(family, branch, conflictBytes,
            [
                new("@I1@", existingVisible.Id.ToString("D"), GedcomConflictResolutionAction.MergeIntoExisting),
                new("@I2@", existingHidden.Id.ToString("D"), GedcomConflictResolutionAction.MergeIntoExisting),
                new("@I3@", null, GedcomConflictResolutionAction.SkipIncoming)
            ]).GetAwaiter().GetResult(), "cannot merge into hidden unauthorized person");

            // Valid resolutions: merge @I1@ into existingVisible, skip duplicate @I3@, create new @I2@ & @I4@.
            var resolvedProposal = provider.StageWithResolutionsAsync(family, branch, conflictBytes,
            [
                new("@I1@", existingVisible.Id.ToString("D"), GedcomConflictResolutionAction.MergeIntoExisting),
                new("@I3@", null, GedcomConflictResolutionAction.SkipIncoming)
            ]).GetAwaiter().GetResult();

            // Admin2 has branch review authority, but does NOT have visibility to existingVisible -> denied!
            currentActor = admin2;
            Throws<UnauthorizedAccessException>(() => provider.ReadForReviewAsync(resolvedProposal).GetAwaiter().GetResult(),
                "admin without visibility to merge target denied on ReadForReviewAsync");

            currentActor = admin1;
            var resolvedMaterial = provider.ReadForReviewAsync(resolvedProposal).GetAwaiter().GetResult();
            var countBeforeMerge = store.ReadPeople(family, admin1).Count;
            provider.ApproveAsync(resolvedProposal, resolvedMaterial.PayloadBinding).GetAwaiter().GetResult();
            Check(store.ReadPeople(family, admin1).Count == countBeforeMerge + 2 &&
                !store.ReadPeople(family, admin1).Single(p => p.Id == existingVisible.Id).IsLiving &&
                store.ReadRelationships(family, admin1).Any(r => r.Kind == RelationKind.Partner) &&
                provider.ReadAppliedPlanAsync(family, branch, resolvedProposal).GetAwaiter().GetResult()!
                    .PeopleToMerge.Single().IncomingSex == "M",
                "merged person updates living flag, retains incoming sex/events, skipped duplicate not inserted, 2-parent FAM without MARR maps to Partner");

            // 5. Stale reconciliation detection: changing submitter's authorized candidates invalidates pending proposal!
            currentActor = member;
            var staleProposal = provider.StageAsync(family, branch, cleanBytes).GetAwaiter().GetResult();
            currentActor = admin1;
            var staleMaterial = provider.ReadForReviewAsync(staleProposal).GetAwaiter().GetResult();
            grants.GrantPerson(family, branch, admin1, member, existingHidden.Id);
            grants.GrantDisplayName(family, branch, admin1, member, existingHidden.Id);
            Throws<InvalidOperationException>(() => provider.ApproveAsync(staleProposal, staleMaterial.PayloadBinding).GetAwaiter().GetResult(),
                "stale reconciliation snapshot fails closed on approve");

            // 6. Tampered ciphertext fails closed.
            currentActor = member;
            var tamperedProposal = provider.StageAsync(family, branch, cleanBytes).GetAwaiter().GetResult();
            currentActor = admin1;
            var tamperedMaterial = provider.ReadForReviewAsync(tamperedProposal).GetAwaiter().GetResult();
            using (var rawCon = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
            {
                rawCon.Open();
                using var cmd = rawCon.CreateCommand();
                cmd.CommandText = "UPDATE gedcom_import_proposals SET encrypted_payload = zeroblob(40) WHERE id=$id;";
                cmd.Parameters.AddWithValue("$id", tamperedProposal.ToString("D"));
                cmd.ExecuteNonQuery();
            }
            Throws<InvalidDataException>(() => provider.ApproveAsync(tamperedProposal, tamperedMaterial.PayloadBinding).GetAwaiter().GetResult(),
                "tampered encrypted payload fails closed");

            // 7. Concurrent revocation of submitter blocks approval!
            currentActor = member;
            var revokedSubmitterProposal = provider.StageAsync(family, branch, cleanBytes).GetAwaiter().GetResult();
            currentActor = admin1;
            var revokedMaterial = provider.ReadForReviewAsync(revokedSubmitterProposal).GetAwaiter().GetResult();
            store.RevokeMember(family, admin1, member);
            Throws<UnauthorizedAccessException>(() => provider.ApproveAsync(revokedSubmitterProposal, revokedMaterial.PayloadBinding).GetAwaiter().GetResult(),
                "revoked submitter fails closed on approve");

            // 8. Empty verified actor & constructor / wrong-key / disposed checks.
            currentActor = Guid.Empty;
            Throws<UnauthorizedAccessException>(() => provider.StageAsync(family, branch, cleanBytes).GetAwaiter().GetResult(),
                "empty verified actor denied");
            Throws<ArgumentException>(() => new SqliteReviewedGedcomImportProvider("relative.sqlite", key, () => admin1),
                "relative path rejected");
            Throws<ArgumentException>(() => new SqliteReviewedGedcomImportProvider(dbPath, new byte[16], () => admin1),
                "short encryption key rejected");
            Throws<InvalidDataException>(() => new SqliteReviewedGedcomImportProvider(dbPath, RandomNumberGenerator.GetBytes(32), () => admin1),
                "wrong encryption key rejected");

            provider.Dispose();
            provider.Dispose();
            currentActor = admin1;
            Throws<ObjectDisposedException>(() => provider.ReadForReviewAsync(proposalId).GetAwaiter().GetResult(),
                "disposed provider fails closed");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    private static void RunAdversarialAndBoundaryTests()
    {
        var validBase = """
            0 HEAD
            1 GEDC
            2 VERS 7.0
            0 @I1@ INDI
            1 NAME Rowan /Cedar/
            1 BIRT
            2 DATE 1980
            2 SOUR @S1@
            1 FAMS @F1@
            0 @I2@ INDI
            1 NAME Sage /Cedar/
            1 FAMC @F1@
            0 @F1@ FAM
            1 HUSB @I1@
            1 CHIL @I2@
            0 @S1@ SOUR
            1 TITL Synthetic Register
            0 TRLR
            """.Replace("\r\n", "\n", StringComparison.Ordinal);

        // Strict UTF-8, null, empty, oversized bytes, lone surrogate, CRLF, BOM.
        Check(!GedcomInteroperability.Preview(null).Valid, "null bytes rejected");
        Check(!GedcomInteroperability.Preview([]).Valid, "empty bytes rejected");
        Check(!GedcomInteroperability.Preview(new byte[GedcomInteroperability.MaxBytes + 1]).Valid, "oversized bytes rejected");
        Check(!GedcomInteroperability.Preview([0xC3, 0x28]).Valid, "invalid UTF-8 rejected");
        Check(!GedcomInteroperability.PreviewText("").Valid, "empty string rejected");
        Check(!GedcomInteroperability.PreviewText(validBase.Replace("Rowan", "Rowan\uD800", StringComparison.Ordinal)).Valid,
            "unpaired surrogate rejected");
        Check(GedcomInteroperability.PreviewText("\uFEFF" + validBase.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal)).Valid,
            "BOM and CRLF accepted");

        // Deep nesting (> 32) and level jump rejected.
        var deepNested = new StringBuilder("0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME Rowan /Cedar/\n");
        for (var lvl = 1; lvl <= 33; lvl++)
            deepNested.Append(lvl).Append(" NOTE level\n");
        deepNested.Append("0 TRLR\n");
        Check(!GedcomInteroperability.PreviewText(deepNested.ToString()).Valid, "nesting > 32 rejected");

        // Excessive line count (> 5000) and excessive record count (> 1000) rejected.
        var tooManyRecords = new StringBuilder("0 HEAD\n1 GEDC\n2 VERS 7.0\n");
        for (var i = 1; i <= 1001; i++)
            tooManyRecords.Append("0 @I").Append(i).Append("@ INDI\n1 NAME Synthetic /Person/\n");
        tooManyRecords.Append("0 TRLR\n");
        Check(!GedcomInteroperability.PreviewText(tooManyRecords.ToString()).Valid, "record count > 1000 rejected");

        var tooManyLines = "0 HEAD\n1 GEDC\n2 VERS 7.0\n" +
            string.Concat(Enumerable.Repeat("0 NOTE filler\n", 5000)) + "0 TRLR\n";
        Check(!GedcomInteroperability.PreviewText(tooManyLines).Valid, "line count > 5000 rejected");

        // Media (OBJE) with unsafe paths / URLs warns safely and never touches disk/network.
        var withUnsafeMedia = validBase.Replace("0 TRLR",
            "0 @M1@ OBJE\n1 FILE ../../../etc/passwd\n0 @M2@ OBJE\n1 FILE https://untrusted.invalid/secret.jpg\n0 @M3@ OBJE\n1 FILE C:\\Windows\\System32\\secret.dat\n0 TRLR",
            StringComparison.Ordinal);
        var mediaPreview = GedcomInteroperability.PreviewText(withUnsafeMedia);
        Check(mediaPreview.Valid &&
            mediaPreview.Warnings.Contains(GedcomInteroperability.MediaOmittedWarning) &&
            mediaPreview.Warnings.Contains(GedcomInteroperability.UnsafeMediaPathWarning),
            "media paths emit warnings and never access filesystem or network");

        // Hostile malformed inputs (errors must never echo raw input!).
        const string secretToken = "TOP_SECRET_NEVER_ECHO";
        var invalidInputs = new[]
        {
            "0 HEAD\n0 TRLR",
            validBase.Replace("0 HEAD", "0 NOTE " + secretToken, StringComparison.Ordinal),
            validBase.Replace("0 TRLR", "0 TRLR\n0 NOTE trailing", StringComparison.Ordinal),
            validBase.Replace("0 TRLR", "0 HEAD\n0 TRLR", StringComparison.Ordinal),
            validBase.Replace("0 TRLR", "0 BOGUS\n0 TRLR", StringComparison.Ordinal),
            validBase.Replace("1 NAME Rowan /Cedar/", "1\tNAME Rowan /Cedar/", StringComparison.Ordinal),
            validBase.Replace("1 NAME Rowan /Cedar/", "1 NAME " + new string('A', 1025), StringComparison.Ordinal),
            validBase.Replace("1 NAME Rowan /Cedar/", "1 NAME Rowan\rCedar", StringComparison.Ordinal),
            validBase.Replace("1 NAME Rowan /Cedar/", "01 NAME Rowan /Cedar/", StringComparison.Ordinal),
            validBase.Replace("1 NAME Rowan /Cedar/", "1 @BAD@ NAME Rowan /Cedar/", StringComparison.Ordinal),
            validBase.Replace("1 NAME Rowan /Cedar/", "1 NAME " + secretToken + "@evil", StringComparison.Ordinal),
            validBase.Replace("1 NAME Rowan /Cedar/", "1 NAME ///", StringComparison.Ordinal),
            validBase.Replace("1 NAME Rowan /Cedar/", "1 NAME Rowan /Cedar/\n1 NAME Duplicate /Name/", StringComparison.Ordinal),
            validBase.Replace("1 NAME Rowan /Cedar/", "1 NAME Rowan /Cedar/\n1 SEX INVALID", StringComparison.Ordinal),
            validBase.Replace("2 VERS 7.0", "2 VERS 6.0", StringComparison.Ordinal),
            validBase.Replace("2 VERS 7.0", "2 VERS 7.0\n2 VERS 7.0", StringComparison.Ordinal),
            validBase.Replace("1 GEDC", "1 GEDC extra", StringComparison.Ordinal),
            validBase.Replace("2 SOUR @S1@", "2 SOUR @MISSING@", StringComparison.Ordinal),
            validBase.Replace("2 SOUR @S1@", "2 SOUR not-a-pointer", StringComparison.Ordinal),
            validBase.Replace("1 HUSB @I1@", "1 HUSB @MISSING@", StringComparison.Ordinal),
            validBase.Replace("1 HUSB @I1@", "1 HUSB @F1@", StringComparison.Ordinal),
            validBase.Replace("1 HUSB @I1@", "1 HUSB @I1@\n1 HUSB @I2@", StringComparison.Ordinal),
            validBase.Replace("1 HUSB @I1@", "1 HUSB @I1@\n1 CHIL @I1@", StringComparison.Ordinal),
            validBase.Replace("1 FAMS @F1@", "1 FAMS @MISSING@", StringComparison.Ordinal),
            validBase.Replace("1 FAMS @F1@", "1 FAMS @F1@\n1 FAMS @F1@", StringComparison.Ordinal),
            validBase.Replace("1 FAMC @F1@", "1 FAMC @F1@\n2 PEDI BOGUS", StringComparison.Ordinal),
            validBase.Replace("1 FAMC @F1@", "1 FAMC @MISSING@", StringComparison.Ordinal),
            validBase.Replace("1 FAMS @F1@", "1 FAMS @F1@\n1 ASSO @I1@\n2 ROLE FRIEND", StringComparison.Ordinal),
            validBase.Replace("1 FAMS @F1@", "1 FAMS @F1@\n1 ASSO @F1@\n2 ROLE FRIEND", StringComparison.Ordinal),
            validBase.Replace("1 TITL Synthetic Register", "1 AUTH Only Author", StringComparison.Ordinal),
            validBase.Replace("0 @I2@ INDI", "0 @I1@ INDI", StringComparison.Ordinal),
            validBase.Replace("2 DATE 1980", "2 DATE 1980\n2 DATE 1981", StringComparison.Ordinal),
            validBase.Replace("2 DATE 1980", "3 DATE 1980", StringComparison.Ordinal),
            validBase.Replace("0 @I2@ INDI\n1 NAME Sage /Cedar/", "0 @I2@ INDI", StringComparison.Ordinal)
        };

        foreach (var res in invalidInputs.Select(bad => GedcomInteroperability.PreviewText(bad)))
        {
            Check(!res.Valid && res.Document is null && res.Errors.Count > 0, "malformed GEDCOM rejected");
            Check(res.Errors.All(e => !e.Contains(secretToken, StringComparison.Ordinal)),
                "errors never echo raw input");
        }

        // Duplicate match cap (> 10,000) fails closed.
        var manyDup = "0 HEAD\n1 GEDC\n2 VERS 7.0\n" +
            string.Concat(Enumerable.Range(1, 142).Select(i => $"0 @I{i}@ INDI\n1 NAME Same /Fiction/\n")) +
            "0 TRLR\n";
        Check(!GedcomInteroperability.PreviewText(manyDup).Valid, "duplicate match cap > 10,000 fails closed");

        // Cancellation honored immediately.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Throws<OperationCanceledException>(() => GedcomInteroperability.Preview(Encoding.UTF8.GetBytes(validBase), cancellationToken: cts.Token),
            "preview cancellation");
        Throws<OperationCanceledException>(() => GedcomAuthorizedExporter.ExportDocument(
            GedcomInteroperability.PreviewText(validBase).Document!, cts.Token),
            "export cancellation");

        RunAdditionalBranchCoverageTests(validBase);
    }

    private static void RunReferenceAndEncodingBoundaryTests()
    {
        const string header = "0 HEAD\n1 GEDC\n2 VERS 7.0\n";
        const string people = "0 @I1@ INDI\n1 NAME Rowan /Cedar/\n0 @I2@ INDI\n1 NAME Sage /Cedar/\n";
        const string trailer = "0 TRLR\n";
        const string media = "0 @M1@ OBJE\n1 FILE https://fictional.invalid/media.jpg\n";
        var baseText = header + people + trailer;
        var records = "0 @S1@ SOUR\n1 TITL Synthetic Ledger\n" + media +
            "0 @R1@ REPO\n0 @U1@ SUBM\n0 @N1@ SNOTE\n";

        string Add(string tag, string value) =>
            header + people.Replace("1 NAME Rowan /Cedar/\n", $"1 NAME Rowan /Cedar/\n1 {tag} {value}\n",
                StringComparison.Ordinal) + records + trailer;

        foreach (var (tag, target) in new[] { ("OBJE", "@M1@"), ("SNOTE", "@N1@"), ("ALIA", "@I2@") })
        {
            var valid = GedcomInteroperability.PreviewText(Add(tag, target));
            Check(valid.Valid && (tag != "OBJE" || valid.Warnings.Contains(GedcomInteroperability.MediaOmittedWarning)),
                $"GEDCOM known reference accepted: {tag}");
            foreach (var bad in new[] { "@MISSING@", "@S1@" })
            {
                var invalid = GedcomInteroperability.PreviewText(Add(tag, bad));
                Check(!invalid.Valid && invalid.Document is null &&
                    invalid.Errors.All(e => !e.Contains("MISSING", StringComparison.Ordinal) &&
                        !e.Contains("@S1@", StringComparison.Ordinal)),
                    $"GEDCOM dangling or wrong-type reference rejected without echo: {tag} {bad}");
            }
        }
        Check(!GedcomInteroperability.PreviewText(Add("OBJE", "not-a-pointer")).Valid,
            "GEDCOM 7 malformed media reference rejected");
        Check(!GedcomInteroperability.PreviewText(Add("OBJE", "@M1@@")).Valid,
            "GEDCOM malformed media reference syntax rejected");
        Check(!GedcomInteroperability.PreviewText(Add("NOTE", "@I2@")).Valid,
            "GEDCOM 7 shared NOTE reference requires SNOTE");
        Check(!GedcomInteroperability.PreviewText(Add("NOTE", "@unclosed")).Valid,
            "GEDCOM malformed NOTE reference rejected");
        Check(GedcomInteroperability.PreviewText(Add("NOTE", "@@literal")).Valid,
            "GEDCOM escaped literal NOTE accepted");

        var headerRefs = header.Replace("2 VERS 7.0\n", "2 VERS 7.0\n1 SUBM @U1@\n", StringComparison.Ordinal) +
            people + records + trailer;
        Check(GedcomInteroperability.PreviewText(headerRefs).Valid, "GEDCOM header submitter reference accepted");
        foreach (var bad in new[] { "@MISSING@", "@I1@" })
            Check(!GedcomInteroperability.PreviewText(headerRefs.Replace("1 SUBM @U1@", $"1 SUBM {bad}",
                StringComparison.Ordinal)).Valid,
                "GEDCOM header submitter dangling or wrong type rejected");

        var sourceRepo = header + people + records.Replace("1 TITL Synthetic Ledger\n",
            "1 TITL Synthetic Ledger\n1 REPO @R1@\n", StringComparison.Ordinal) + trailer;
        Check(GedcomInteroperability.PreviewText(sourceRepo).Valid, "GEDCOM source repository reference accepted");
        Check(!GedcomInteroperability.PreviewText(sourceRepo.Replace("@R1@", "@I1@", StringComparison.Ordinal)).Valid,
            "GEDCOM source repository wrong type rejected");

        var legacy = baseText.Replace("2 VERS 7.0\n", "2 VERS 5.5.1\n1 CHAR UTF-8\n1 SUBN @N2@\n",
            StringComparison.Ordinal);
        var legacyRecords = "0 @N2@ SUBN\n1 SUBM @U1@\n0 @U1@ SUBM\n0 @N1@ NOTE\n";
        Check(GedcomInteroperability.PreviewText(legacy.Replace(trailer, legacyRecords + trailer,
            StringComparison.Ordinal)).Valid, "GEDCOM 5.5.1 submission and submitter references accepted");
        Check(!GedcomInteroperability.PreviewText(legacy.Replace(trailer, "0 @U1@ SUBM\n" + trailer,
            StringComparison.Ordinal)).Valid, "GEDCOM 5.5.1 dangling submission rejected");
        Check(!GedcomInteroperability.PreviewText(baseText.Replace(trailer, "0 @N2@ SUBN\n" + trailer,
            StringComparison.Ordinal)).Valid, "GEDCOM 7 legacy submission record rejected");
        Check(GedcomInteroperability.PreviewText(legacy.Replace("1 SUBN @N2@\n", "", StringComparison.Ordinal)
            .Replace("1 NAME Rowan /Cedar/\n", "1 NAME Rowan /Cedar/\n1 NOTE @N1@\n", StringComparison.Ordinal)
            .Replace(trailer, legacyRecords + trailer, StringComparison.Ordinal)).Valid,
            "GEDCOM 5.5.1 shared NOTE reference accepted");

        var duplicatePedigree = header + people.Replace("1 NAME Rowan /Cedar/\n",
            "1 NAME Rowan /Cedar/\n1 FAMC @F1@\n2 PEDI BIRTH\n2 PEDI FOSTER\n", StringComparison.Ordinal) +
            "0 @F1@ FAM\n1 CHIL @I1@\n" + trailer;
        Check(!GedcomInteroperability.PreviewText(duplicatePedigree).Valid,
            "GEDCOM duplicate pedigree rejected");
        var duplicateAssociationRole = Add("ASSO", "@I2@").Replace("1 ASSO @I2@\n",
            "1 ASSO @I2@\n2 ROLE FRIEND\n2 ROLE NEIGHBOR\n", StringComparison.Ordinal);
        Check(!GedcomInteroperability.PreviewText(duplicateAssociationRole).Valid,
            "GEDCOM duplicate association role rejected");
        var duplicatePhrase = Add("ASSO", "@I2@").Replace("1 ASSO @I2@\n",
            "1 ASSO @I2@\n2 ROLE FRIEND\n3 PHRASE One\n3 PHRASE Two\n", StringComparison.Ordinal);
        Check(!GedcomInteroperability.PreviewText(duplicatePhrase).Valid,
            "GEDCOM duplicate association phrase rejected");

        var associations = string.Concat(Enumerable.Range(1, GedcomInteroperability.MaxLinksPerFamily)
            .Select(_ => "1 ASSO @I2@\n"));
        var atAssociationLimit = header + people.Replace("1 NAME Rowan /Cedar/\n",
            "1 NAME Rowan /Cedar/\n" + associations, StringComparison.Ordinal) + trailer;
        Check(GedcomInteroperability.PreviewText(atAssociationLimit).Valid,
            "GEDCOM association limit accepts exactly 256");
        Check(!GedcomInteroperability.PreviewText(atAssociationLimit.Replace("1 ASSO @I2@\n",
            "1 ASSO @I2@\n1 ASSO @I2@\n", StringComparison.Ordinal)).Valid,
            "GEDCOM association limit rejects 257");

        var unicode = baseText.Replace("Rowan", "R\u00f6wan", StringComparison.Ordinal);
        Check(GedcomInteroperability.PreviewText(unicode).Document!.People[0].DisplayName == "R\u00f6wan Cedar",
            "GEDCOM Unicode UTF-8 person accepted");
        var utf16 = Encoding.Unicode.GetBytes(baseText);
        Check(!GedcomInteroperability.Preview(utf16).Valid, "GEDCOM UTF-16 BOM rejected");
        Check(!GedcomInteroperability.Preview([0xEF, 0xBB, 0xBF, 0xC3, 0x28]).Valid,
            "GEDCOM invalid UTF-8 after BOM rejected");
        var multibyteAtLimit = header + "0 @I1@ INDI\n1 NAME " + new string('\u00e9', 120) + "\n" + trailer;
        var multibyte = GedcomInteroperability.PreviewText(multibyteAtLimit);
        Check(multibyte.Valid && multibyte.Document!.People[0].DisplayName == new string('\u00e9', 120),
            "GEDCOM multibyte UTF-8 names remain bounded without truncation");
    }

    private static void RunAdditionalBranchCoverageTests(string validBase)
    {
        // Additional GEDCOM parser branches: SUBM/REPO/SNOTE/NOTE, OBJE inside INDI/FAM/event,
        // citation sub-lines on INDI/FAM, PEDI BIRTH, ASSO without ROLE, FAM EVEN description,
        // SOUR unknown tag, calendar-only date, and GraphNormalizer inequality cases.
        var richExtras = """
            0 HEAD
            1 GEDC
            2 VERS 7.0
            0 @I1@ INDI
            1 NAME Rowan /Cedar/
            1 BIRT
            2 DATE 1980
            2 OBJE @M1@
            1 FAMS @F1@
            1 ASSO @I2@
            1 SOUR @S1@
            2 PAGE p. 1
            2 DATA
            3 TEXT Person quote
            1 OBJE @M1@
            0 @I2@ INDI
            1 NAME Sage /Cedar/
            1 FAMC @F1@
            2 PEDI BIRTH
            0 @F1@ FAM
            1 HUSB @I1@
            1 CHIL @I2@
            1 EVEN Reunion
            1 SOUR @S1@
            2 PAGE p. 2
            2 DATA
            3 TEXT Family quote
            1 OBJE @M1@
            1 NOTE Family note
            0 @S1@ SOUR
            1 TITL Synthetic Ledger
            1 AUTH Archivist
            1 PUBL Press
            1 NOTE Source note
            0 @M1@ OBJE
            1 FILE /abs/path.jpg
            0 @U1@ SUBM
            1 NAME Submitter
            0 @R1@ REPO
            1 NAME Repo
            0 @T1@ SNOTE
            0 @N1@ NOTE
            0 NOTE bare note
            0 TRLR
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        var richRes = GedcomInteroperability.PreviewText(richExtras);
        Check(richRes.Valid &&
            richRes.Document!.People[0].Associations.Single().Role == "OTHER" &&
            richRes.Document.People[0].Citations.Single().Quote == "Person quote" &&
            richRes.Document.Families[0].Citations.Single().Quote == "Family quote" &&
            richRes.Warnings.Contains(GedcomInteroperability.ReviewWarning) &&
            richRes.Warnings.Contains(GedcomInteroperability.MediaOmittedWarning) &&
            richRes.Warnings.Contains(GedcomInteroperability.UnsafeMediaPathWarning),
            "rich GEDCOM extras parsed with warnings");

        var baseDoc = GedcomInteroperability.PreviewText(validBase).Document!;
        Check(!GedcomGraphNormalizer.AreEquivalent(baseDoc, richRes.Document!),
            "different graphs are not equivalent");
        Check(!GedcomGraphNormalizer.AreEquivalent(baseDoc,
            GedcomInteroperability.PreviewText(validBase.Replace("Synthetic Register", "Different Register", StringComparison.Ordinal)).Document!),
            "different source titles are not equivalent");
        Check(!GedcomGraphNormalizer.AreEquivalent(baseDoc,
            GedcomInteroperability.PreviewText(validBase.Replace("1 HUSB @I1@", "1 WIFE @I1@", StringComparison.Ordinal)).Document!),
            "different family parent roles are not equivalent");

        // Oversized PreviewText, missing TRLR, malformed records/sub-lines, and per-scope limits.
        Check(!GedcomInteroperability.PreviewText(new string('A', GedcomInteroperability.MaxBytes + 1)).Valid,
            "oversized PreviewText rejected");
        Check(!GedcomInteroperability.PreviewText(validBase.Replace("0 TRLR", "0 NOTE end", StringComparison.Ordinal)).Valid,
            "missing TRLR rejected");
        Check(!GedcomInteroperability.PreviewText(validBase.Replace("0 @I1@ INDI", "0 INDI", StringComparison.Ordinal)).Valid,
            "level-0 INDI without pointer rejected");
        Check(!GedcomInteroperability.PreviewText(validBase.Replace("0 @I1@ INDI", "0 @I1@ INDI extra", StringComparison.Ordinal)).Valid,
            "level-0 INDI with payload rejected");
        Check(!GedcomInteroperability.PreviewText(validBase.Replace("0 TRLR", "0 @I1@ NOTE\n0 TRLR", StringComparison.Ordinal)).Valid,
            "duplicate pointer on NOTE rejected");

        var moreInvalid = new[]
        {
            validBase.Replace("1 TITL Synthetic Register", "1 TITL bad@title", StringComparison.Ordinal),
            validBase.Replace("1 TITL Synthetic Register", "1 TITL A\n1 TITL B", StringComparison.Ordinal),
            validBase.Replace("1 TITL Synthetic Register", "1 TITL A\n1 AUTH bad@auth", StringComparison.Ordinal),
            validBase.Replace("1 TITL Synthetic Register", "1 TITL A\n1 PUBL bad@publ", StringComparison.Ordinal),
            validBase.Replace("1 TITL Synthetic Register", "1 TITL " + new string('x', 490) + "\n2 CONT " + new string('y', 20), StringComparison.Ordinal),
            validBase.Replace("1 FAMS @F1@", "1 FAMS notptr", StringComparison.Ordinal),
            validBase.Replace("1 FAMC @F1@", "1 FAMC notptr", StringComparison.Ordinal),
            validBase.Replace("1 FAMS @F1@", "1 FAMS @F1@\n1 ASSO notptr", StringComparison.Ordinal),
            validBase.Replace("1 FAMS @F1@", "1 FAMS @F1@\n1 ASSO @I2@\n2 ROLE bad@role", StringComparison.Ordinal),
            validBase.Replace("1 FAMS @F1@", "1 FAMS @F1@\n1 ASSO @I2@\n2 ROLE FRIEND\n3 PHRASE bad@phrase", StringComparison.Ordinal),
            validBase.Replace("1 BIRT", "1 OCCU bad@desc", StringComparison.Ordinal),
            validBase.Replace("1 BIRT", "1 ADOP\n2 FAMC notptr", StringComparison.Ordinal),
            validBase.Replace("1 BIRT", "1 ADOP\n2 FAMC @F1@", StringComparison.Ordinal),
            validBase.Replace("2 DATE 1980", "2 DATE bad@date", StringComparison.Ordinal),
            validBase.Replace("2 DATE 1980", "2 DATE 1980\n2 PLAC bad@place", StringComparison.Ordinal),
            validBase.Replace("2 DATE 1980", "2 DATE 1980\n2 TYPE bad@type", StringComparison.Ordinal),
            validBase.Replace("2 SOUR @S1@", "2 SOUR @S1@\n3 PAGE bad@page", StringComparison.Ordinal),
            validBase.Replace("2 SOUR @S1@", "2 SOUR @S1@\n3 DATA\n4 TEXT bad@quote", StringComparison.Ordinal),
            validBase.Replace("1 HUSB @I1@", "1 HUSB notptr", StringComparison.Ordinal),
            validBase.Replace("1 CHIL @I2@", "1 CHIL notptr", StringComparison.Ordinal),
            validBase.Replace("1 CHIL @I2@", "1 CHIL @I2@\n1 EVEN bad@desc", StringComparison.Ordinal)
        };
        foreach (var bad in moreInvalid)
            Check(!GedcomInteroperability.PreviewText(bad).Valid, "malformed sub-structure rejected");

        // Limits: >64 events on INDI/FAM, >32 citations on event/INDI/FAM, >256 children on FAM.
        var manyEvents = validBase.Replace("1 BIRT\n2 DATE 1980\n2 SOUR @S1@",
            string.Concat(Enumerable.Repeat("1 RESI\n", 65)).TrimEnd('\n'), StringComparison.Ordinal);
        Check(!GedcomInteroperability.PreviewText(manyEvents).Valid, ">64 INDI events rejected");
        var manyFamEvents = validBase.Replace("1 CHIL @I2@",
            "1 CHIL @I2@\n" + string.Concat(Enumerable.Repeat("1 MARR\n", 65)).TrimEnd('\n'), StringComparison.Ordinal);
        Check(!GedcomInteroperability.PreviewText(manyFamEvents).Valid, ">64 FAM events rejected");
        var manyEvtCites = validBase.Replace("2 SOUR @S1@",
            string.Concat(Enumerable.Repeat("2 SOUR @S1@\n", 33)).TrimEnd('\n'), StringComparison.Ordinal);
        Check(!GedcomInteroperability.PreviewText(manyEvtCites).Valid, ">32 event citations rejected");
        var manyIndiCites = validBase.Replace("1 FAMS @F1@",
            "1 FAMS @F1@\n" + string.Concat(Enumerable.Repeat("1 SOUR @S1@\n", 33)).TrimEnd('\n'), StringComparison.Ordinal);
        Check(!GedcomInteroperability.PreviewText(manyIndiCites).Valid, ">32 INDI citations rejected");
        var manyFamCites = validBase.Replace("1 CHIL @I2@",
            "1 CHIL @I2@\n" + string.Concat(Enumerable.Repeat("1 SOUR @S1@\n", 33)).TrimEnd('\n'), StringComparison.Ordinal);
        Check(!GedcomInteroperability.PreviewText(manyFamCites).Valid, ">32 FAM citations rejected");
        var manyChildren = validBase.Replace("1 CHIL @I2@",
            string.Concat(Enumerable.Repeat("1 CHIL @I2@\n", 257)).TrimEnd('\n'), StringComparison.Ordinal);
        Check(!GedcomInteroperability.PreviewText(manyChildren).Valid, ">256 FAM children rejected");

        // Export bounds, single-male parent, bad citation/name, ExportDocument self-validation & line limit.
        var viewer = Guid.NewGuid();
        var family = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var p1 = new Person(Guid.NewGuid(), "Alder /Pine/");
        var p2 = new Person(Guid.NewGuid(), "Birch /Pine/");
        var src = new GedcomExportSource(Guid.NewGuid(), "Ledger");
        var edge = Relationship.Create(p1.Id, p2.Id, RelationKind.Parent);
        var grants = new[]
        {
            new BranchVisibilityGrant(viewer, family, branch, MembershipState.Active,
                new HashSet<Guid> { p1.Id, p2.Id }, new HashSet<Guid> { edge.Id })
        };
        var policy = new FieldPrivacyPolicy(family,
        [
            new FamilyFieldGrant(viewer, family, p1.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName, ProfileField.BirthDate, ProfileField.LifeEvent }),
            new FamilyFieldGrant(viewer, family, p2.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName })
        ]);
        var maleSingle = GedcomAuthorizedExporter.ExportAuthorizedAsync(new GedcomAuthorizedExportRequest(
            viewer, family, branch,
            [new(p1, Sex: "M", Events: [new("BIRT", null, null, null, null)]), new(p2)],
            [new(edge)], [src], grants, policy)).GetAwaiter().GetResult();
        Check(maleSingle.GedcomText.Contains("1 HUSB @I", StringComparison.Ordinal), "single male parent uses HUSB");

        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(new GedcomAuthorizedExportRequest(
            viewer, family, branch,
            [new(new Person(p1.Id, "Bad@Name")), new(p2)], [], [], grants, policy)).GetAwaiter().GetResult(),
            "unsafe export display name rejected");
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(new GedcomAuthorizedExportRequest(
            viewer, family, branch,
            [new(new Person(p1.Id, "Surrogate\uD800")), new(p2)], [], [], grants, policy)).GetAwaiter().GetResult(),
            "lone surrogate export display name rejected");
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(new GedcomAuthorizedExportRequest(
            viewer, family, branch,
            [new(p1, Citations: [new(src.SourceId, Page: "bad@page")]), new(p2)], [], [src], grants, policy)).GetAwaiter().GetResult(),
            "malformed export citation page rejected");
        var overPeople = Enumerable.Range(0, 1001).Select(i => new GedcomExportPerson(new Person(Guid.NewGuid(), $"Synth {i}"))).ToArray();
        var overGrants = new[]
        {
            new BranchVisibilityGrant(viewer, family, branch, MembershipState.Active,
                overPeople.Select(x => x.Person.Id).ToHashSet(), new HashSet<Guid>())
        };
        var overPolicy = new FieldPrivacyPolicy(family,
            overPeople.Select(x => new FamilyFieldGrant(viewer, family, x.Person.Id, MembershipState.Active,
                new HashSet<ProfileField> { ProfileField.DisplayName })));
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(new GedcomAuthorizedExportRequest(
            viewer, family, branch, overPeople, [], [], overGrants, overPolicy)).GetAwaiter().GetResult(),
            ">1000 visible exported people rejected");
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportAuthorizedAsync(new GedcomAuthorizedExportRequest(
            viewer, family, branch, [], [],
            Enumerable.Range(0, 1001).Select(i => new GedcomExportSource(Guid.NewGuid(), $"S{i}")).ToArray(),
            grants, policy)).GetAwaiter().GetResult(),
            ">1000 export sources rejected");
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportDocument(new GedcomDocument(
            GedcomVersion.Gedcom70,
            [new("@I1@", "A", "A", null, [], [], ["@MISSING@"], [], [])], [], [])),
            "ExportDocument fails self-validation on invalid graph");
        Throws<InvalidOperationException>(() => GedcomAuthorizedExporter.ExportDocument(new GedcomDocument(
            GedcomVersion.Gedcom70,
            [new("@I1@", "A", new string('A', 1030), null, [], [], [], [], [])], [], [])),
            "ExportDocument rejects line > 1024");

        // Persistence provider edge-case & error-path coverage.
        var folder = Path.Join(Path.GetTempPath(), "familytree-gedcom-edge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var emptyDb = Path.Join(folder, "uninit.sqlite");
            Throws<InvalidDataException>(() => new SqliteReviewedGedcomImportProvider(emptyDb, key, () => Guid.NewGuid()),
                "uninitialized DB without key_verifier rejected");

            var dbPath = Path.Join(folder, "edge.sqlite");
            var famId = Guid.NewGuid();
            var brId = Guid.NewGuid();
            var adm1 = Guid.NewGuid();
            var adm2 = Guid.NewGuid();
            var mem = Guid.NewGuid();
            var nonMem = Guid.NewGuid();
            using var store = new SqliteFamilyStore(dbPath, key);
            store.CreateFictionalFamily(famId, adm1);
            EnrollActive(store, famId, adm1, adm2);
            store.PromoteAdministrator(famId, adm1, adm2);
            EnrollActive(store, famId, adm1, mem);

            var actor = adm1;
            using var prov = new SqliteReviewedGedcomImportProvider(dbPath, key, () => actor);
            prov.GrantBranchAuthority(famId, brId, mem, canSubmit: true, canReview: false);
            prov.GrantBranchAuthority(famId, brId, adm1, canSubmit: true, canReview: true);
            Throws<ArgumentException>(() => prov.GrantBranchAuthority(Guid.Empty, brId, mem, true, false), "empty family on grant");
            Throws<ArgumentException>(() => prov.RevokeBranchAuthority(Guid.Empty, brId, mem), "empty family on revoke");
            actor = mem;

            // Empty/oversized byte buffer rejected before allocation; scoped-mode family fails closed!
            Throws<InvalidOperationException>(() => prov.StageAsync(famId, brId, ReadOnlyMemory<byte>.Empty).GetAwaiter().GetResult(),
                "empty GEDCOM memory rejected before allocation");
            Throws<InvalidOperationException>(() => prov.StageAsync(famId, brId, new byte[GedcomInteroperability.MaxBytes + 1]).GetAwaiter().GetResult(),
                "oversized GEDCOM memory rejected before allocation");
            var scopedFam = Guid.NewGuid();
            store.CreateFictionalFamily(scopedFam, adm1);
            actor = adm1;
            prov.GrantBranchAuthority(scopedFam, brId, adm1, canSubmit: true, canReview: true);
            store.GrantScopedPersonPermission(scopedFam, brId, adm1, adm1, SqliteFamilyStore.ScopedPersonPermission.CreatePerson);
            Throws<InvalidOperationException>(() => prov.StageAsync(scopedFam, brId, Encoding.UTF8.GetBytes(validBase)).GetAwaiter().GetResult(),
                "scoped-mode family fails closed on legacy GEDCOM provider");
            // Revoking the last scoped-person permission MUST still keep the family fail-closed via durable audit history!
            store.RevokeScopedPersonPermission(scopedFam, brId, adm1, adm1, SqliteFamilyStore.ScopedPersonPermission.CreatePerson);
            Throws<InvalidOperationException>(() => prov.StageAsync(scopedFam, brId, Encoding.UTF8.GetBytes(validBase)).GetAwaiter().GetResult(),
                "scoped-mode family stays fail-closed even after last scoped grant is revoked");
            actor = mem;
            Throws<ArgumentException>(() => prov.StageAsync(Guid.Empty, brId, ReadOnlyMemory<byte>.Empty).GetAwaiter().GetResult(), "empty familyId");
            Throws<ArgumentException>(() => prov.StageAsync(famId, Guid.Empty, ReadOnlyMemory<byte>.Empty).GetAwaiter().GetResult(), "empty branchId");
            Throws<ArgumentException>(() => prov.ReadForReviewAsync(Guid.Empty).GetAwaiter().GetResult(), "empty proposalId on read");
            Throws<ArgumentException>(() => prov.ApproveAsync(Guid.Empty, "abc").GetAwaiter().GetResult(), "empty proposalId on approve");
            Throws<ArgumentException>(() => prov.ApproveAsync(Guid.NewGuid(), " ").GetAwaiter().GetResult(), "blank binding on approve");
            Throws<ArgumentException>(() => prov.RejectAsync(Guid.Empty, "abc").GetAwaiter().GetResult(), "empty proposalId on reject");
            Throws<ArgumentException>(() => prov.RejectAsync(Guid.NewGuid(), " ").GetAwaiter().GetResult(), "blank binding on reject");
            Throws<ArgumentException>(() => prov.ReadAppliedPlanAsync(Guid.Empty, brId, Guid.NewGuid()).GetAwaiter().GetResult(), "empty familyId on read plan");
            Throws<ArgumentException>(() => prov.ReadAppliedPlanAsync(famId, Guid.Empty, Guid.NewGuid()).GetAwaiter().GetResult(), "empty branchId on read plan");
            Throws<ArgumentException>(() => prov.ReadAppliedPlanAsync(famId, brId, Guid.Empty).GetAwaiter().GetResult(), "empty proposalId on read plan");

            // Non-member denied, invalid GEDCOM denied, incoming duplicate unresolved denied, invalid resolution denied.
            actor = nonMem;
            Throws<UnauthorizedAccessException>(() => prov.StageAsync(famId, brId, Encoding.UTF8.GetBytes(validBase)).GetAwaiter().GetResult(),
                "non-member stage denied");
            actor = mem;
            Throws<InvalidOperationException>(() => prov.StageAsync(famId, brId, Encoding.UTF8.GetBytes("bad")).GetAwaiter().GetResult(),
                "invalid GEDCOM stage rejected");

            var incomingDup = """
                0 HEAD
                1 GEDC
                2 VERS 7.0
                0 @I1@ INDI
                1 NAME Same /Pine/
                1 DEAT
                2 DATE 2001
                1 ASSO @I2@
                2 ROLE NGHBR
                3 PHRASE Next door
                1 ASSO @I2@
                2 ROLE MENTOR
                3 PHRASE Legacy advisor
                1 ASSO @I2@
                2 ROLE OTHER
                3 PHRASE Mentor: Guide
                1 ASSO @I2@
                2 ROLE CUSTOMROLE
                1 ASSO @I2@
                2 ROLE NGHBR
                3 PHRASE Next door
                0 @I2@ INDI
                1 NAME Same /Pine/
                0 TRLR
                """.Replace("\r\n", "\n", StringComparison.Ordinal);
            var dupBytes = Encoding.UTF8.GetBytes(incomingDup);
            Throws<InvalidOperationException>(() => prov.StageAsync(famId, brId, dupBytes).GetAwaiter().GetResult(),
                "unresolved incoming duplicate fails closed");
            Throws<InvalidOperationException>(() => prov.StageWithResolutionsAsync(famId, brId, dupBytes,
                [new("@MISSING@", null, GedcomConflictResolutionAction.CreateNew)]).GetAwaiter().GetResult(),
                "resolution for unknown pointer rejected");

            // Stage with CreateNew for both, approve via adm1, verify NEIGHBOR/MENTOR/OTHER + dedup + IsLiving=false!
            var pDupId = prov.StageWithResolutionsAsync(famId, brId, dupBytes,
            [
                new("@I1@", null, GedcomConflictResolutionAction.CreateNew),
                new("@I2@", null, GedcomConflictResolutionAction.CreateNew)
            ]).GetAwaiter().GetResult();
            actor = adm1;
            var dupMat = prov.ReadForReviewAsync(pDupId).GetAwaiter().GetResult();
            prov.ApproveAsync(pDupId, dupMat.PayloadBinding).GetAwaiter().GetResult();
            var rels = store.ReadRelationships(famId, adm1);
            Check(rels.Any(r => r.Kind == RelationKind.Neighbor && r.Label == "Next door") &&
                rels.Count(r => r.Kind == RelationKind.Mentor) == 2 &&
                rels.Any(r => r.Kind == RelationKind.Other && r.Label == "CUSTOMROLE") &&
                rels.Count == 4,
                "neighbor/mentor/other associations committed and duplicate edge deduplicated");
            Check(store.ReadPeople(famId, adm1).Any(p => !p.IsLiving),
                "DEAT sets IsLiving=false");

            // Corrupted short envelope (<28 bytes) triggers InvalidDataException.
            actor = mem;
            var shortCorruptId = prov.StageAsync(famId, brId, Encoding.UTF8.GetBytes(validBase)).GetAwaiter().GetResult();
            actor = adm1;
            var shortMat = prov.ReadForReviewAsync(shortCorruptId).GetAwaiter().GetResult();
            using (var raw = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
            {
                raw.Open();
                using var cmd = raw.CreateCommand();
                cmd.CommandText = "UPDATE gedcom_import_proposals SET identity_envelope = zeroblob(10) WHERE id=$id;";
                cmd.Parameters.AddWithValue("$id", shortCorruptId.ToString("D"));
                cmd.ExecuteNonQuery();
            }
            Throws<InvalidDataException>(() => prov.RejectAsync(shortCorruptId, shortMat.PayloadBinding).GetAwaiter().GetResult(),
                "truncated envelope fails closed");

            // Planned person colliding with an existing person ID fails closed atomically.
            actor = mem;
            var collideId = prov.StageAsync(famId, brId, Encoding.UTF8.GetBytes(validBase)).GetAwaiter().GetResult();
            actor = adm1;
            var collideMat = prov.ReadForReviewAsync(collideId).GetAwaiter().GetResult();
            var collidePlan = System.Text.Json.JsonSerializer.Deserialize<GedcomImportCommitPlan>(
                collideMat.CanonicalPayload, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            store.ReviewPerson(famId, adm1, store.ProposePerson(famId, mem,
                new Person(collidePlan.PeopleToAdd[0].PersonId, "Preexisting /Person/")), true);
            Throws<InvalidOperationException>(() => prov.ApproveAsync(collideId, collideMat.PayloadBinding).GetAwaiter().GetResult(),
                "colliding planned person ID fails closed");

            // Deleted merge target fails closed atomically.
            var mergePerson = new Person(Guid.NewGuid(), "MergeTarget /Cedar/");
            store.ReviewPerson(famId, adm1, store.ProposePerson(famId, mem, mergePerson), true);
            var edgeGrants = new SqliteGraphGrantStore(dbPath);
            edgeGrants.GrantPerson(famId, brId, adm1, mem, mergePerson.Id);
            edgeGrants.GrantDisplayName(famId, brId, adm1, mem, mergePerson.Id);
            edgeGrants.GrantPerson(famId, brId, adm1, adm1, mergePerson.Id);
            edgeGrants.GrantDisplayName(famId, brId, adm1, adm1, mergePerson.Id);
            actor = mem;
            var mergeGed = "0 HEAD\n1 GEDC\n2 VERS 7.0\n0 @I1@ INDI\n1 NAME MergeTarget /Cedar/\n0 TRLR\n";
            var mergePropId = prov.StageWithResolutionsAsync(famId, brId, Encoding.UTF8.GetBytes(mergeGed),
                [new("@I1@", mergePerson.Id.ToString("D"), GedcomConflictResolutionAction.MergeIntoExisting)]).GetAwaiter().GetResult();
            actor = adm1;
            var mergeMat = prov.ReadForReviewAsync(mergePropId).GetAwaiter().GetResult();
            using (var raw = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
            {
                raw.Open();
                using var cmd = raw.CreateCommand();
                cmd.CommandText = "PRAGMA foreign_keys = OFF; DELETE FROM people WHERE id=$id;";
                cmd.Parameters.AddWithValue("$id", mergePerson.Id.ToString("D"));
                cmd.ExecuteNonQuery();
            }
            Throws<InvalidOperationException>(() => prov.ApproveAsync(mergePropId, mergeMat.PayloadBinding).GetAwaiter().GetResult(),
                "deleted merge target fails closed");

            // Empty key_verifier table fails closed.
            var noRowDb = Path.Join(folder, "empty-verifier.sqlite");
            using (var raw = new SqliteConnection($"Data Source={noRowDb};Pooling=false"))
            {
                raw.Open();
                using var cmd = raw.CreateCommand();
                cmd.CommandText = "CREATE TABLE key_verifier (id INTEGER PRIMARY KEY, envelope BLOB NOT NULL);";
                cmd.ExecuteNonQuery();
            }
            Throws<InvalidDataException>(() => new SqliteReviewedGedcomImportProvider(noRowDb, key, () => adm1),
                "empty key_verifier table rejected");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    private static void EnrollActive(SqliteFamilyStore store, Guid family, Guid admin, Guid principal)
    {
        var now = DateTimeOffset.UtcNow;
        var invite = store.IssueInvitation(family, admin, principal, now.AddHours(1), now);
        store.AcceptInvitation(family, principal, invite, now);
        store.ApproveMember(family, admin, principal);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(message);
    }
}
