using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using Microsoft.Data.Sqlite;

internal static class AuthorizedGedcomExportReloadAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        var folder = Path.Join(Path.GetTempPath(), "familytree-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Join(folder, "fictional.sqlite");
        var key = RandomNumberGenerator.GetBytes(32);
        var family = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var member = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var proposal = Guid.NewGuid();
        try
        {
            using var store = new SqliteFamilyStore(path, key);
            store.CreateFictionalFamily(family, admin);
            Invite(store, family, admin, member);
            var visiblePerson = new Person(Guid.NewGuid(), "Fictional Export Person");
            var hiddenPerson = new Person(Guid.NewGuid(), "Fictional Hidden Export");
            Approve(store, family, admin, member, visiblePerson);
            Approve(store, family, admin, member, hiddenPerson);
            var visible = visiblePerson.Id;
            var hidden = hiddenPerson.Id;
            var grants = new SqliteGraphGrantStore(path);
            foreach (var person in new[] { visible, hidden })
            {
                grants.GrantPerson(family, branch, admin, admin, person);
                grants.GrantDisplayName(family, branch, admin, admin, person);
            }
            grants.GrantPerson(family, branch, admin, member, visible);
            grants.GrantDisplayName(family, branch, admin, member, visible);

            var source = new GedcomSourceRecord("@S1@", "Fictional Parish Register",
                "synthetic-private-note@hidden.example", "https://hidden.example/photo.jpg");
            var hiddenSource = new GedcomSourceRecord("@S2@", "Fictional Hidden Register");
            var plan = new GedcomImportCommitPlan(
                "familytree.gedcom-import-plan.v1", family, branch, GedcomVersion.Gedcom70,
                new GedcomDocument(GedcomVersion.Gedcom70, [], [], [source, hiddenSource]),
                [],
                [
                    new GedcomPlannedPerson(visible, "@I1@", "Fictional Export Person", false, "U",
                    [
                        new GedcomEvent("BIRT", "12 MAR 1901", "Fictional Parish",
                            "synthetic-private-note", [new GedcomSourceCitation("@S1@", "p. 4")],
                            null, false),
                        new GedcomEvent("OCCU", "1905", "Fictional Mill",
                            "C:\\hidden\\photo.jpg", [], null, true)
                    ]),
                    new GedcomPlannedPerson(hidden, "@I2@", "Fictional Hidden Export", false, null,
                    [
                        new GedcomEvent("BIRT", "1 JAN 1899", null, "synthetic-private-note",
                            [new GedcomSourceCitation("@S2@")], null, false)
                    ])
                ],
                [], [], [source, hiddenSource], ["synthetic-private-note"], "00", "00");
            InsertMetadata(path, key, family, branch, proposal, plan);

            var loaded = store.LoadAuthorizedGedcomExportRequest(member, family, branch);
            Check(loaded is not null, "granted member receives an export request");
            var exported = loaded!.People.Single(entry => entry.Person.Id == visible);
            Check(exported.Events is null && exported.Citations is null &&
                exported.MediaPaths is null && exported.PrivateNote is null &&
                exported.ContactInfo is null && !exported.IsMinor &&
                loaded.Sources.Count == 0 &&
                !loaded.TrustedFieldPolicy.CanRead(member, visible, ProfileField.BirthDate) &&
                !loaded.TrustedFieldPolicy.CanRead(member, visible, ProfileField.LifeEvent) &&
                !loaded.TrustedFieldPolicy.CanRead(member, visible, ProfileField.MinorDetails) &&
                !loaded.TrustedFieldPolicy.CanRead(member, visible, ProfileField.Contact) &&
                !loaded.TrustedFieldPolicy.CanRead(member, visible, ProfileField.Photograph) &&
                loaded.TrustedFieldPolicy.CanRead(member, visible, ProfileField.DisplayName),
                "name-only visibility does not grant imported dates, events, sources, or minor details");
            var disclosed = JsonSerializer.Serialize(loaded);
            Check(disclosed.Contains("Fictional Export Person", StringComparison.Ordinal) &&
                !disclosed.Contains("Fictional Hidden Export", StringComparison.Ordinal) &&
                !disclosed.Contains("12 MAR 1901", StringComparison.Ordinal) &&
                !disclosed.Contains("1 JAN 1899", StringComparison.Ordinal) &&
                !disclosed.Contains("synthetic-private-note", StringComparison.Ordinal) &&
                !disclosed.Contains("photo.jpg", StringComparison.Ordinal) &&
                !disclosed.Contains("@hidden.example", StringComparison.Ordinal) &&
                !disclosed.Contains("Fictional Hidden Register", StringComparison.Ordinal) &&
                !disclosed.Contains("Fictional Parish Register", StringComparison.Ordinal),
                "imported dates, notes, media, and source titles are absent");
            Check(store.LoadAuthorizedGedcomExportRequest(Guid.NewGuid(), family, branch) is null,
                "forbidden viewer export is null");
            InsertDamagedMetadata(path, family, branch);
            try
            {
                store.LoadAuthorizedGedcomExportRequest(member, family, branch);
                throw new InvalidOperationException("damaged import metadata was treated as absent");
            }
            catch (InvalidDataException)
            {
            }
            Console.WriteLine("PASS authorized GEDCOM export keeps name-only facts denied and fails closed");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(folder, true);
        }
    }

    private static void InsertMetadata(string path, byte[] key, Guid family, Guid branch,
        Guid proposal, GedcomImportCommitPlan plan)
    {
        var json = JsonSerializer.Serialize(plan, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        var payload = Encoding.UTF8.GetBytes(json);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[payload.Length];
        var tag = new byte[16];
        var context = Encoding.UTF8.GetBytes("familytree.gedcom-import-metadata.v1");
        var branchBytes = branch.ToByteArray();
        var aad = new byte[16 + 16 + context.Length + branchBytes.Length];
        family.ToByteArray().CopyTo(aad, 0);
        proposal.ToByteArray().CopyTo(aad, 16);
        context.CopyTo(aad, 32);
        branchBytes.CopyTo(aad, 32 + context.Length);
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, payload, cipher, tag, aad);
        var envelope = new byte[12 + 16 + cipher.Length];
        nonce.CopyTo(envelope, 0);
        tag.CopyTo(envelope, 12);
        cipher.CopyTo(envelope, 28);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS gedcom_imported_metadata (
                proposal_id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                encrypted_metadata BLOB NOT NULL);
            INSERT INTO gedcom_imported_metadata(proposal_id, family_id, branch_id, encrypted_metadata)
            VALUES($id, $f, $b, $meta);
            """;
        command.Parameters.AddWithValue("$id", proposal.ToString("D"));
        command.Parameters.AddWithValue("$f", family.ToString("D"));
        command.Parameters.AddWithValue("$b", branch.ToString("D"));
        command.Parameters.AddWithValue("$meta", envelope);
        command.ExecuteNonQuery();
    }

    private static void InsertDamagedMetadata(string path, Guid family, Guid branch)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO gedcom_imported_metadata(proposal_id, family_id, branch_id, encrypted_metadata)
            VALUES($id, $f, $b, $meta);
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$f", family.ToString("D"));
        command.Parameters.AddWithValue("$b", branch.ToString("D"));
        command.Parameters.AddWithValue("$meta", RandomNumberGenerator.GetBytes(40));
        command.ExecuteNonQuery();
    }

    private static void Approve(SqliteFamilyStore store, Guid family, Guid admin, Guid member, Person person)
    {
        var proposal = store.ProposePerson(family, member, person);
        store.ReviewPerson(family, admin, proposal, true);
    }

    private static void Invite(SqliteFamilyStore store, Guid family, Guid admin, Guid member)
    {
        var now = DateTimeOffset.UtcNow;
        var invitation = store.IssueInvitation(family, admin, member, now.AddDays(1), now);
        store.AcceptInvitation(family, member, invitation, now);
        store.ApproveMember(family, admin, member);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
