using System.Runtime.CompilerServices;
using FamilyTree.Api;
using FamilyTree.Domain;
using FamilyTree.ServiceDefaults;

internal static class GedcomEndpointRoundTripAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        var cancelled = PrivateApiGedcomEndpoints.ClassifyGedcomException(
            new OperationCanceledException("cancelled"));
        Check(cancelled.Outcome == FamilyOutcome.Failed &&
            cancelled.Category == GedcomFailureCategory.Cancelled,
            "cancelled GEDCOM workflow classified as cancelled");

        var denied = PrivateApiGedcomEndpoints.ClassifyGedcomException(
            new UnauthorizedAccessException("denied"));
        Check(denied.Outcome == FamilyOutcome.Denied &&
            denied.Category == GedcomFailureCategory.Unauthorized,
            "unauthorized GEDCOM workflow classified as denied");

        var bounds = PrivateApiGedcomEndpoints.ClassifyGedcomException(
            new InvalidOperationException("Export input exceeds safe bounds."));
        Check(bounds.Outcome == FamilyOutcome.Failed &&
            bounds.Category == GedcomFailureCategory.BoundsExceeded,
            "bounds failure classified as bounds_exceeded");

        var invalid = PrivateApiGedcomEndpoints.ClassifyGedcomException(
            new InvalidDataException("Malformed GEDCOM line."));
        Check(invalid.Outcome == FamilyOutcome.Failed &&
            invalid.Category == GedcomFailureCategory.InvalidFormat,
            "malformed export classified as invalid_format");

        var unexpected = PrivateApiGedcomEndpoints.ClassifyGedcomException(
            new InvalidCastException("unexpected"));
        Check(unexpected.Outcome == FamilyOutcome.Failed &&
            unexpected.Category == GedcomFailureCategory.Unexpected,
            "unexpected GEDCOM exception classified without echoing details");

        var exported = RoundTripResult(ValidGedcom);
        var accepted = PrivateApiGedcomEndpoints.EnsureExportRoundTrips(
            exported, ["https://secret.example/hidden-media"], CancellationToken.None);
        Check(ReferenceEquals(accepted, exported), "valid authorized export round-trips");

        var echoed = false;
        try
        {
            PrivateApiGedcomEndpoints.EnsureExportRoundTrips(
                RoundTripResult(ValidGedcom.Replace("\r\n", "\n", StringComparison.Ordinal).Replace(
                    "1 SEX F\n0 TRLR",
                    "1 SEX F\n1 NOTE https://secret.example/hidden-media\n0 TRLR",
                    StringComparison.Ordinal)),
                ["https://secret.example/hidden-media"], CancellationToken.None);
        }
        catch (InvalidDataException)
        {
            echoed = true;
        }
        Check(echoed, "export that echoes a forbidden locator fails closed");

        var malformed = false;
        try
        {
            PrivateApiGedcomEndpoints.EnsureExportRoundTrips(
                RoundTripResult("not gedcom"), [], CancellationToken.None);
        }
        catch (InvalidDataException)
        {
            malformed = true;
        }
        Check(malformed, "export that does not re-parse fails closed");

        foreach (var message in new[] { "byte limit", "too large", "line count", "Input absent" })
        {
            var classified = PrivateApiGedcomEndpoints.ClassifyGedcomException(
                new FormatException(message));
            Check(classified.Category == GedcomFailureCategory.BoundsExceeded,
                "bounds message classified: " + message);
        }
        var empty = false;
        try
        {
            PrivateApiGedcomEndpoints.EnsureExportRoundTrips(
                RoundTripResult(""), null, CancellationToken.None);
        }
        catch (InvalidDataException)
        {
            empty = true;
        }
        Check(empty, "empty export fails closed");
        Check(PrivateApiGedcomEndpoints.EnsureExportRoundTrips(
            exported, null, CancellationToken.None).GedcomText.Contains("Fictional Ada", StringComparison.Ordinal),
            "null forbidden-echo list still round-trips");

        var escaped = false;
        try
        {
            PrivateApiGedcomEndpoints.EnsureExportRoundTrips(
                new GedcomAuthorizedExportResult(
                    ValidGedcom.Replace("\r\n", "\n", StringComparison.Ordinal),
                    new GedcomExportSidecar(
                        GedcomAuthorizedExporter.SidecarSchemaVersion, "7.0", [], [], [], [], []),
                    "{\"path\":\"C:\\\\media\\\\fictional-hidden.jpg\"}",
                    []),
                ["C:\\media\\fictional-hidden.jpg"],
                CancellationToken.None);
        }
        catch (InvalidDataException)
        {
            escaped = true;
        }
        Check(escaped, "JSON-escaped locator in the sidecar fails closed");

        var family = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var from = Guid.NewGuid();
        var to = Guid.NewGuid();
        var link = new Relationship(Guid.NewGuid(), from, to, RelationKind.Friend,
            "https://example.test/private");
        var provenance = RelationshipProvenance.Create(
            family, branch, link, AssociationCategory.Social, "https://example.test/private");
        var request = new GedcomAuthorizedExportRequest(
            viewer, family, branch,
            [new GedcomExportPerson(new Person(from, "Fictional Ada Oak"),
                MediaPaths: ["C:\\media\\fictional-hidden.jpg"])],
            [new GedcomExportRelationship(link, Provenance: provenance)],
            [],
            [new BranchVisibilityGrant(viewer, family, branch, MembershipState.Active,
                new HashSet<Guid> { from, to }, new HashSet<Guid> { link.Id })],
            new FieldPrivacyPolicy(family, []));
        Check(PrivateApiGedcomEndpoints.ExportEchoes(request, "https://example.test/private") &&
            PrivateApiGedcomEndpoints.ExportEchoes(request, "C:\\media\\fictional-hidden.jpg"),
            "relationship labels and media paths are forbidden export echoes");

        var benign = new Relationship(Guid.NewGuid(), from, to, RelationKind.Friend, "Friend/colleague");
        var benignRequest = request with
        {
            Relationships = [new GedcomExportRelationship(benign)]
        };
        Check(!PrivateApiGedcomEndpoints.ExportEchoes(benignRequest, "Friend/colleague"),
            "ordinary slash-bearing relationship text is not a locator");
        var benignExport = RoundTripResult(ValidGedcom.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("1 SEX F\n", "1 SEX F\n1 NOTE Friend/colleague\n", StringComparison.Ordinal));
        Check(PrivateApiGedcomEndpoints.EnsureExportRoundTrips(
            benignExport, [], CancellationToken.None).GedcomText.Contains(
                "Friend/colleague", StringComparison.Ordinal),
            "benign relationship text still round-trips");
        Console.WriteLine("PASS GEDCOM endpoint round-trip and telemetry classification");
    }

    private const string ValidGedcom = """
        0 HEAD
        1 GEDC
        2 VERS 7.0
        0 @I1@ INDI
        1 NAME Fictional Ada /Oak/
        1 SEX F
        0 TRLR
        """;

    private static GedcomAuthorizedExportResult RoundTripResult(string gedcom) => new(
        gedcom.Replace("\r\n", "\n", StringComparison.Ordinal),
        new GedcomExportSidecar(
            GedcomAuthorizedExporter.SidecarSchemaVersion, "7.0", [], [], [], [], []),
        "{}",
        []);

    private static void Check(bool value, string reason)
    {
        if (!value)
            throw new Exception(reason);
    }
}
