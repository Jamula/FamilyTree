using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace FamilyTree.Persistence;

public static class SqliteRecovery
{
    private static readonly byte[] Magic = "FTSQLBK1"u8.ToArray();
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int HeaderLength = 8 + NonceLength + TagLength;
    private const int MaximumSnapshotLength = 1024 * 1024 * 1024;

    public static void CreateBackup(string databasePath, string backupPath, byte[] backupKey)
    {
        ValidateKey(backupKey);
        var sourcePath = ResolvePath(databasePath, nameof(databasePath));
        var targetPath = ResolvePath(backupPath, nameof(backupPath));
        RequireDistinct(sourcePath, targetPath);
        RequireNotSidecar(sourcePath, targetPath);
        RequireExistingFile(sourcePath);
        RequireExistingDirectory(Path.GetDirectoryName(targetPath)!);
        RejectDirectory(targetPath);

        try
        {
            using var source = Open(sourcePath, SqliteOpenMode.ReadOnly);
            EnsureDatabaseSizeValid(source);
            using var snapshot = OpenMemory();
            source.BackupDatabase(snapshot);
            EnsureDatabaseSizeValid(snapshot);
            ValidateDatabase(snapshot);

            var database = Serialize(snapshot);
            try
            {
                var encrypted = Encrypt(database, backupKey);
                try
                {
                    WriteAtomically(targetPath, encrypted);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(encrypted);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(database);
            }
        }
        catch (SqliteException)
        {
            throw new InvalidDataException("SQLite snapshot could not be validated.");
        }
    }

    public static void Restore(string backupPath, string databasePath, byte[] backupKey)
        => Restore(backupPath, databasePath, backupKey, null);

    internal static void Restore(string backupPath, string databasePath, byte[] backupKey,
        Action? beforePublish)
    {
        ValidateKey(backupKey);
        var sourcePath = ResolvePath(backupPath, nameof(backupPath));
        var targetPath = ResolvePath(databasePath, nameof(databasePath));
        RequireDistinct(sourcePath, targetPath);
        RequireExistingFile(sourcePath);
        RequireExistingDirectory(Path.GetDirectoryName(targetPath)!);
        RejectDirectory(targetPath);
        if (File.Exists(targetPath) || HasSidecar(targetPath))
            throw new IOException("Restore destination must be new and isolated.");

        byte[] encrypted;
        using (var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var length = stream.Length;
            if (length <= HeaderLength || length > (long)HeaderLength + MaximumSnapshotLength)
                throw new InvalidDataException("Encrypted backup format is invalid.");
            encrypted = new byte[checked((int)length)];
            try
            {
                stream.ReadExactly(encrypted);
                if (stream.ReadByte() != -1)
                    throw new InvalidDataException("Encrypted backup format is invalid.");
            }
            catch (EndOfStreamException)
            {
                CryptographicOperations.ZeroMemory(encrypted);
                throw new InvalidDataException("Encrypted backup format is invalid.");
            }
            catch
            {
                CryptographicOperations.ZeroMemory(encrypted);
                throw;
            }
        }
        byte[] database;
        try
        {
            database = Decrypt(encrypted, backupKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
        }
        try
        {
            RestoreDatabase(database, targetPath, beforePublish);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(database);
        }
    }

    private static void RestoreDatabase(byte[] database, string targetPath, Action? beforePublish)
    {
        var stagedPath = JoinChildPath(Path.GetDirectoryName(targetPath)!,
            ".ft-recovery-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            CreateEmptyFile(stagedPath);
            using (var stream = new FileStream(stagedPath, FileMode.Truncate, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(database);
                stream.Flush(flushToDisk: true);
            }
            try
            {
                using var restored = Open(stagedPath, SqliteOpenMode.ReadWrite);
                NormalizeJournalMode(restored);
                ValidateDatabase(restored);
            }
            catch (SqliteException)
            {
                throw new InvalidDataException("SQLite snapshot could not be validated.");
            }
            FlushFile(stagedPath);
            beforePublish?.Invoke();
            if (File.Exists(targetPath) || HasSidecar(targetPath))
                throw new IOException("Restore destination must be new and isolated.");
            File.Move(stagedPath, targetPath);
        }
        finally
        {
            DeleteIfExists(stagedPath);
            DeleteIfExists(stagedPath + "-wal");
            DeleteIfExists(stagedPath + "-shm");
            DeleteIfExists(stagedPath + "-journal");
        }
    }

    private static void NormalizeJournalMode(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE;";
        EnsureDeleteJournalMode(command.ExecuteScalar() as string);
    }

    internal static bool IsDeleteJournalMode(string? journalMode) =>
        string.Equals(journalMode, "delete", StringComparison.OrdinalIgnoreCase);

    internal static void EnsureDeleteJournalMode(string? journalMode)
    {
        if (!IsDeleteJournalMode(journalMode))
            throw new InvalidDataException("SQLite snapshot journal mode is invalid.");
    }

    private static byte[] Serialize(SqliteConnection connection)
    {
        var pointer = SQLitePCL.raw.sqlite3_serialize(connection.Handle, "main", out var length, 0);
        EnsureSerializedBufferValid(pointer, length);

        try
        {
            var result = new byte[checked((int)length)];
            Marshal.Copy(pointer, result, 0, result.Length);
            return result;
        }

        finally
        {
            SQLitePCL.raw.sqlite3_free(pointer);
        }
    }

    private static void EnsureDatabaseSizeValid(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size();";
        var length = Convert.ToInt64(command.ExecuteScalar());
        if (length <= 0 || length > MaximumSnapshotLength)
            throw new InvalidDataException("SQLite snapshot size is invalid.");
    }

    internal static bool IsSerializedBufferValid(IntPtr pointer, long length) =>
        pointer != IntPtr.Zero && length > 0 && length <= MaximumSnapshotLength;

    internal static void EnsureSerializedBufferValid(IntPtr pointer, long length)
    {
        if (IsSerializedBufferValid(pointer, length))
            return;
        if (pointer != IntPtr.Zero)
            SQLitePCL.raw.sqlite3_free(pointer);
        throw new InvalidDataException("SQLite snapshot could not be serialized.");
    }

    private static byte[] Encrypt(byte[] database, byte[] key)
    {
        EnsureSnapshotSizeValid(database.Length);

        var envelope = new byte[checked(HeaderLength + database.Length)];
        Magic.CopyTo(envelope, 0);
        var nonce = envelope.AsSpan(Magic.Length, NonceLength);
        var tag = envelope.AsSpan(Magic.Length + NonceLength, TagLength);
        var ciphertext = envelope.AsSpan(HeaderLength);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = new AesGcm(key, TagLength);
        cipher.Encrypt(nonce, database, ciphertext, tag, Magic);
        return envelope;
    }

    internal static bool IsSnapshotSizeValid(int length) =>
        length > 0 && length <= MaximumSnapshotLength;

    internal static void EnsureSnapshotSizeValid(int length)
    {
        if (!IsSnapshotSizeValid(length))
            throw new InvalidDataException("SQLite snapshot size is invalid.");
    }

    private static byte[] Decrypt(byte[] envelope, byte[] key)
    {
        if (envelope.Length <= HeaderLength ||
            envelope.Length > HeaderLength + MaximumSnapshotLength ||
            !envelope.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException("Encrypted backup format is invalid.");

        var database = new byte[envelope.Length - HeaderLength];
        try
        {
            using var cipher = new AesGcm(key, TagLength);
            cipher.Decrypt(
                envelope.AsSpan(Magic.Length, NonceLength),
                envelope.AsSpan(HeaderLength),
                envelope.AsSpan(Magic.Length + NonceLength, TagLength),
                database,
                Magic);
            return database;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(database);
            throw new InvalidDataException("Encrypted backup authentication failed.");
        }
    }

    private static void ValidateDatabase(SqliteConnection connection)
    {
        using (var check = connection.CreateCommand())
        {
            check.CommandText = "PRAGMA integrity_check;";
            using var reader = check.ExecuteReader();
            EnsureIntegrityCheckValid(reader.Read, () => reader.GetString(0));
        }

        using (var check = connection.CreateCommand())
        {
            check.CommandText = "PRAGMA foreign_key_check;";
            using var reader = check.ExecuteReader();
            EnsureForeignKeyCheckClean(reader.Read());
        }

        ValidateSchema(connection);
    }

    internal static bool IsIntegrityCheckValid(
        bool hasFirstRow, string? firstResult, bool hasAdditionalRows) =>
        hasFirstRow &&
        string.Equals(firstResult, "ok", StringComparison.OrdinalIgnoreCase) &&
        !hasAdditionalRows;

    internal static bool IsForeignKeyCheckClean(bool hasViolations) => !hasViolations;

    internal static void EnsureIntegrityCheckValid(Func<bool> read, Func<string> readResult)
    {
        var hasFirstRow = read();
        var firstResult = hasFirstRow ? readResult() : null;
        var hasAdditionalRows = hasFirstRow && read();
        if (!IsIntegrityCheckValid(hasFirstRow, firstResult, hasAdditionalRows))
            throw new InvalidDataException("SQLite snapshot integrity check failed.");
    }

    internal static void EnsureForeignKeyCheckClean(bool hasViolations)
    {
        if (!IsForeignKeyCheckClean(hasViolations))
            throw new InvalidDataException("SQLite snapshot relationship check failed.");
    }

    private static void ValidateSchema(SqliteConnection connection)
    {
        var presentTables = ValidateSchemaObjects(connection, "table", SchemaDefinitions,
            allowLegacyAudit: true);
        var presentIndexes = ValidateSchemaObjects(connection, "index", IndexDefinitions,
            allowLegacyAudit: false);
        var presentTriggers = ValidateSchemaObjects(connection, "trigger", TriggerDefinitions,
            allowLegacyAudit: false);

        using (var views = connection.CreateCommand())
        {
            views.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='view';";
            if (Convert.ToInt64(views.ExecuteScalar()) != 0)
                throw new InvalidDataException("SQLite snapshot schema is unsupported.");
        }

        ValidateOptionalSchemaGroups(presentTables, presentIndexes, presentTriggers);

        using var verifiers = connection.CreateCommand();
        verifiers.CommandText = """
            SELECT (EXISTS(SELECT 1 FROM families) AND
                    NOT EXISTS(SELECT 1 FROM key_verifier WHERE id=1))
                   OR EXISTS(SELECT 1 FROM key_verifier
                             WHERE typeof(envelope) != 'blob' OR length(envelope) != 55);
            """;
        if (Convert.ToInt64(verifiers.ExecuteScalar()) != 0)
            throw new InvalidDataException("SQLite snapshot key metadata is incomplete.");
        if (presentTables.Contains("external_principals"))
        {
            verifiers.CommandText = """
                SELECT (EXISTS(SELECT 1 FROM external_principals) AND
                        NOT EXISTS(SELECT 1 FROM identity_key_verifier WHERE id=1))
                       OR EXISTS(SELECT 1 FROM identity_key_verifier
                                 WHERE typeof(digest) != 'text' OR length(digest) != 64
                                    OR digest GLOB '*[^0-9A-F]*');
                """;
            if (Convert.ToInt64(verifiers.ExecuteScalar()) != 0)
                throw new InvalidDataException("SQLite snapshot key metadata is incomplete.");
        }
        if (presentTables.Contains("collab_key_verifier"))
        {
            verifiers.CommandText = """
                SELECT ((EXISTS(SELECT 1 FROM collab_contributions)
                         OR EXISTS(SELECT 1 FROM collab_gratitudes)
                         OR EXISTS(SELECT 1 FROM collab_feedback))
                        AND NOT EXISTS(SELECT 1 FROM collab_key_verifier WHERE id=1))
                       OR EXISTS(SELECT 1 FROM collab_key_verifier
                                 WHERE typeof(envelope) != 'blob' OR length(envelope) != 52);
                """;
            if (Convert.ToInt64(verifiers.ExecuteScalar()) != 0)
                throw new InvalidDataException("SQLite snapshot key metadata is incomplete.");
        }
    }

    private static HashSet<string> ValidateSchemaObjects(
        SqliteConnection connection,
        string objectType,
        IReadOnlyList<(string Name, bool Required, string Definition)> definitions,
        bool allowLegacyAudit)
    {
        var expected = definitions.ToDictionary(item => item.Name, StringComparer.Ordinal);
        var present = new HashSet<string>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = objectType == "table"
                ? "SELECT name, sql FROM sqlite_master WHERE type='table' AND name NOT GLOB 'sqlite_*';"
                : $"SELECT name, sql FROM sqlite_master WHERE type='{objectType}' AND sql IS NOT NULL;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(0);
                var actual = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (!expected.TryGetValue(name, out var definition) || actual is null)
                    throw new InvalidDataException("SQLite snapshot schema is unsupported.");
                var normalizedActual = NormalizeSchema(actual);
                if (normalizedActual != NormalizeSchema(definition.Definition) &&
                    !(allowLegacyAudit && name == "audit" &&
                      normalizedActual == NormalizeSchema(LegacyAuditDefinition)))
                    throw new InvalidDataException("SQLite snapshot schema is unsupported.");
                present.Add(name);
            }
        }
        foreach (var (name, required, _) in definitions)
            if (required && !present.Contains(name))
                throw new InvalidDataException("SQLite snapshot schema is unsupported.");
        return present;
    }

    private static void ValidateOptionalSchemaGroups(
        HashSet<string> tables, HashSet<string> indexes, HashSet<string> triggers)
    {
        foreach (var group in OptionalSchemaGroups)
        {
            var matched = group.Tables.Count(tables.Contains) +
                group.Indexes.Count(indexes.Contains) +
                group.Triggers.Count(triggers.Contains);
            var total = group.Tables.Length + group.Indexes.Length + group.Triggers.Length;
            if (matched != 0 && matched != total)
                throw new InvalidDataException("SQLite snapshot schema is incomplete.");
        }
    }

    private sealed record SchemaGroup(string[] Tables, string[] Indexes, string[] Triggers);

    private static readonly SchemaGroup[] OptionalSchemaGroups =
    [
        new(["external_principals", "identity_key_verifier"], [], []),
        new(["person_visibility", "person_display_name_visibility"], [], []),
        new(["person_field_visibility"], [], ["person_field_visibility_membership_change"]),
        new(["relationships", "relationship_proposals"], [], []),
        new(["profile_claims"],
            ["profile_claim_person_active", "profile_claim_principal_active"], []),
        new(["gedcom_branch_authority", "gedcom_import_proposals", "gedcom_imported_metadata"],
            [], ["gedcom_branch_authority_membership_change"]),
        new(["gedcom_legacy_relationship_visibility"], [], ["gedcom_legacy_visibility_membership_change"]),
        new(["scoped_person_grants", "scoped_person_proposals",
             "scoped_person_events", "scoped_person_grant_audit"],
            ["scoped_person_pending_id", "scoped_person_family_person",
             "scoped_person_events_proposal"],
            ["scoped_person_grants_membership_change", "scoped_person_legacy_pending_conflict"]),
        new(["scoped_relationship_grants", "scoped_relationship_families",
             "scoped_relationship_grant_audit", "scoped_relationship_proposals",
             "scoped_relationship_publications", "scoped_relationship_events",
             "scoped_relationship_visibility", "scoped_relationship_visibility_audit"],
            ["scoped_relationship_event_latest"],
            ["scoped_relationship_membership_change", "scoped_relationship_protect_endpoints",
             "scoped_relationship_protect_endpoint_identity",
             "relationship_visibility_membership_change",
             "relationship_visibility_publication_delete"]),
        new(["collab_key_verifier", "collab_contributions", "collab_gratitudes",
             "collab_feedback", "collab_feedback_rate_events", "collab_audit"],
            ["ix_collab_rate_submitted", "ix_collab_rate_submitter_ts",
             "ix_collab_rate_family_ts", "ix_collab_rate_submitter_hash_ts"], [])
    ];

    private static string NormalizeSchema(string sql)
    {
        var result = new StringBuilder(sql.Length);
        var inString = false;
        var whitespace = false;
        foreach (var character in sql)
        {
            if (!inString && (character == ' ' || character is >= '\t' and <= '\r'))
            {
                whitespace = true;
                continue;
            }
            if (whitespace && result.Length > 0 &&
                (char.IsLetterOrDigit(result[^1]) || result[^1] == '_') &&
                (char.IsLetterOrDigit(character) || character == '_'))
                result.Append(' ');
            whitespace = false;
            if (character == '\'')
                inString = !inString;
            result.Append(character);
        }
        return result.ToString();
    }

    // Definitions are deliberately strict: an unknown schema needs an explicit
    // recovery compatibility decision before it can be accepted.
    private const string LegacyAuditDefinition = """
        CREATE TABLE audit (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            family_id TEXT NOT NULL, subject_id TEXT NOT NULL,
            reviewer TEXT NOT NULL, action TEXT NOT NULL)
        """;
    private static readonly (string Name, bool Required, string Definition)[] SchemaDefinitions =
    [
        ("families", true, "CREATE TABLE families (id TEXT PRIMARY KEY NOT NULL)"),
        ("memberships", true, """
            CREATE TABLE memberships (
                family_id TEXT NOT NULL, principal_id TEXT NOT NULL,
                state TEXT NOT NULL CHECK (state IN ('Pending', 'Active', 'Left')),
                administrator INTEGER NOT NULL CHECK (administrator IN (0,1)),
                PRIMARY KEY(family_id, principal_id),
                FOREIGN KEY(family_id) REFERENCES families(id))
            """),
        ("invitations", true, """
            CREATE TABLE invitations (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, issuer TEXT NOT NULL,
                intended TEXT NOT NULL, expires_unix INTEGER NOT NULL,
                state TEXT NOT NULL CHECK (state IN ('Offered','Accepted','Revoked')),
                FOREIGN KEY(family_id) REFERENCES families(id))
            """),
        ("people", true, """
            CREATE TABLE people (
                family_id TEXT NOT NULL, id TEXT NOT NULL,
                encrypted_name BLOB NOT NULL, living INTEGER NOT NULL,
                PRIMARY KEY(family_id, id), FOREIGN KEY(family_id) REFERENCES families(id))
            """),
        ("person_proposals", true, """
            CREATE TABLE person_proposals (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, person_id TEXT NOT NULL,
                submitter TEXT NOT NULL, encrypted_name BLOB NOT NULL,
                living INTEGER NOT NULL, state TEXT NOT NULL
                    CHECK(state IN ('Pending','Approved','Rejected')),
                reviewer TEXT NULL, FOREIGN KEY(family_id) REFERENCES families(id))
            """),
        ("audit", true, """
            CREATE TABLE audit (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                family_id TEXT NOT NULL, subject_id TEXT NOT NULL,
                reviewer TEXT NOT NULL, action TEXT NOT NULL,
                created_utc TEXT)
            """),
        ("key_verifier", true, """
            CREATE TABLE key_verifier (
                id INTEGER PRIMARY KEY CHECK(id=1), envelope BLOB NOT NULL)
            """),
        ("relationships", false, """
            CREATE TABLE relationships (
                family_id TEXT NOT NULL, id TEXT NOT NULL,
                from_id TEXT NOT NULL, to_id TEXT NOT NULL,
                kind TEXT NOT NULL, encrypted_label BLOB NOT NULL,
                proposal_id TEXT NOT NULL, submitter TEXT NOT NULL,
                PRIMARY KEY(family_id, id),
                FOREIGN KEY(family_id) REFERENCES families(id),
                FOREIGN KEY(family_id,from_id) REFERENCES people(family_id,id),
                FOREIGN KEY(family_id,to_id) REFERENCES people(family_id,id))
            """),
        ("relationship_proposals", false, """
            CREATE TABLE relationship_proposals (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL,
                relation_id TEXT NOT NULL, from_id TEXT NOT NULL,
                to_id TEXT NOT NULL, kind TEXT NOT NULL,
                encrypted_label BLOB NOT NULL, submitter TEXT NOT NULL,
                identity_envelope BLOB NOT NULL,
                state TEXT NOT NULL CHECK(state IN
                    ('Pending','Approved','Rejected','Undone')),
                reviewer TEXT NULL, FOREIGN KEY(family_id) REFERENCES families(id))
            """),
        ("external_principals", false, """
            CREATE TABLE external_principals (
                subject_digest TEXT NOT NULL PRIMARY KEY, principal_id TEXT NOT NULL UNIQUE)
            """),
        ("identity_key_verifier", false, """
            CREATE TABLE identity_key_verifier (
                id INTEGER NOT NULL PRIMARY KEY CHECK(id=1), digest TEXT NOT NULL)
            """),
        ("person_visibility", false, """
            CREATE TABLE person_visibility (
                family_id TEXT NOT NULL, branch_id TEXT NOT NULL,
                principal_id TEXT NOT NULL, person_id TEXT NOT NULL,
                PRIMARY KEY (family_id,branch_id,principal_id,person_id),
                FOREIGN KEY (family_id,principal_id)
                    REFERENCES memberships(family_id,principal_id),
                FOREIGN KEY (family_id,person_id) REFERENCES people(family_id,id))
            """),
        ("person_display_name_visibility", false, """
            CREATE TABLE person_display_name_visibility (
                family_id TEXT NOT NULL, branch_id TEXT NOT NULL,
                principal_id TEXT NOT NULL, person_id TEXT NOT NULL,
                PRIMARY KEY (family_id,branch_id,principal_id,person_id),
                FOREIGN KEY (family_id,branch_id,principal_id,person_id)
                    REFERENCES person_visibility(family_id,branch_id,principal_id,person_id)
                    ON DELETE CASCADE)
            """),
        ("person_field_visibility", false, """
            CREATE TABLE person_field_visibility (
                family_id TEXT NOT NULL, branch_id TEXT NOT NULL,
                principal_id TEXT NOT NULL, person_id TEXT NOT NULL,
                field TEXT NOT NULL CHECK(field IN
                    ('BirthDate','Contact','Photograph','MinorDetails','LifeEvent')),
                PRIMARY KEY (family_id,branch_id,principal_id,person_id,field),
                FOREIGN KEY (family_id,branch_id,principal_id,person_id)
                    REFERENCES person_visibility(family_id,branch_id,principal_id,person_id)
                    ON DELETE CASCADE)
            """),
        ("owner_bootstraps", false, """
            CREATE TABLE owner_bootstraps (
                principal_id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL UNIQUE,
                FOREIGN KEY(family_id) REFERENCES families(id))
            """),
        ("profile_claims", false, """
            CREATE TABLE profile_claims (
                id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                person_id TEXT NOT NULL,
                principal_id TEXT NOT NULL,
                identity_envelope BLOB NOT NULL,
                state TEXT NOT NULL CHECK(state IN ('Pending','Approved','Rejected','Withdrawn')),
                reviewed_by TEXT NULL,
                FOREIGN KEY(family_id,person_id) REFERENCES people(family_id,id),
                FOREIGN KEY(family_id,principal_id) REFERENCES memberships(family_id,principal_id),
                FOREIGN KEY(family_id,reviewed_by) REFERENCES memberships(family_id,principal_id))
            """),
        ("gedcom_branch_authority", false, """
            CREATE TABLE gedcom_branch_authority (
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                principal_id TEXT NOT NULL,
                can_submit INTEGER NOT NULL CHECK(can_submit IN (0,1)),
                can_review INTEGER NOT NULL CHECK(can_review IN (0,1)),
                PRIMARY KEY(family_id, branch_id, principal_id),
                FOREIGN KEY(family_id, principal_id)
                    REFERENCES memberships(family_id, principal_id))
            """),
        ("gedcom_import_proposals", false, """
            CREATE TABLE gedcom_import_proposals (
                id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                submitter TEXT NOT NULL,
                state TEXT NOT NULL CHECK(state IN ('Pending','Approved','Rejected')),
                reviewer TEXT NULL,
                encrypted_payload BLOB NOT NULL,
                payload_binding TEXT NOT NULL,
                identity_envelope BLOB NOT NULL,
                state_envelope BLOB NOT NULL,
                candidates_digest TEXT NOT NULL,
                FOREIGN KEY(family_id) REFERENCES families(id))
            """),
        ("gedcom_imported_metadata", false, """
            CREATE TABLE gedcom_imported_metadata (
                proposal_id TEXT PRIMARY KEY NOT NULL,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                encrypted_metadata BLOB NOT NULL,
                FOREIGN KEY(family_id) REFERENCES families(id),
                FOREIGN KEY(proposal_id) REFERENCES gedcom_import_proposals(id))
            """),
        ("gedcom_legacy_relationship_visibility", false, """
            CREATE TABLE gedcom_legacy_relationship_visibility (
                family_id TEXT NOT NULL, branch_id TEXT NOT NULL, principal_id TEXT NOT NULL,
                relationship_id TEXT NOT NULL, envelope BLOB NOT NULL,
                PRIMARY KEY(family_id,branch_id,principal_id,relationship_id),
                FOREIGN KEY(family_id,principal_id) REFERENCES memberships(family_id,principal_id),
                FOREIGN KEY(family_id,relationship_id) REFERENCES relationships(family_id,id) ON DELETE CASCADE)
            """),
        ("scoped_person_grants", false, """
            CREATE TABLE scoped_person_grants (
                family_id TEXT NOT NULL, branch_id TEXT NOT NULL,
                principal_id TEXT NOT NULL, permission TEXT NOT NULL
                    CHECK(permission IN ('CreatePerson','ReviewPerson','UndoPerson')),
                PRIMARY KEY(family_id,branch_id,principal_id,permission),
                FOREIGN KEY(family_id,principal_id)
                    REFERENCES memberships(family_id,principal_id))
            """),
        ("scoped_person_proposals", false, """
            CREATE TABLE scoped_person_proposals (
                id TEXT PRIMARY KEY NOT NULL, family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL, person_id TEXT NOT NULL,
                submitter TEXT NOT NULL, living INTEGER NOT NULL CHECK(living IN (0,1)),
                payload BLOB NOT NULL, state_envelope BLOB NOT NULL,
                state TEXT NOT NULL CHECK(state IN ('Pending','Approved','Rejected','Undone')),
                reviewer TEXT NULL,
                FOREIGN KEY(family_id) REFERENCES families(id))
            """),
        ("scoped_person_events", false, """
            CREATE TABLE scoped_person_events (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, proposal_id TEXT NOT NULL,
                envelope BLOB NOT NULL)
            """),
        ("scoped_person_grant_audit", false, """
            CREATE TABLE scoped_person_grant_audit (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL, actor_id TEXT NULL, recipient_id TEXT NOT NULL,
                permission TEXT NOT NULL, action TEXT NOT NULL, created_utc TEXT NOT NULL)
            """),
        ("scoped_relationship_grants", false, """
            CREATE TABLE scoped_relationship_grants (
                family_id TEXT NOT NULL, branch_id TEXT NOT NULL, principal_id TEXT NOT NULL,
                permission TEXT NOT NULL CHECK(permission IN ('Propose','Review','Undo')),
                PRIMARY KEY(family_id,branch_id,principal_id,permission),
                FOREIGN KEY(family_id,principal_id) REFERENCES memberships(family_id,principal_id))
            """),
        ("scoped_relationship_families", false, """
            CREATE TABLE scoped_relationship_families (
                family_id TEXT PRIMARY KEY NOT NULL REFERENCES families(id))
            """),
        ("scoped_relationship_grant_audit", false, """
            CREATE TABLE scoped_relationship_grant_audit (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL, actor_id TEXT, recipient_id TEXT NOT NULL,
                permission TEXT NOT NULL, action TEXT NOT NULL, created_utc TEXT NOT NULL)
            """),
        ("scoped_relationship_proposals", false, """
            CREATE TABLE scoped_relationship_proposals (
                id TEXT PRIMARY KEY NOT NULL, family_id TEXT NOT NULL, branch_id TEXT NOT NULL,
                relation_id TEXT NOT NULL, from_id TEXT NOT NULL, to_id TEXT NOT NULL,
                author TEXT NOT NULL, payload BLOB NOT NULL,
                state TEXT NOT NULL CHECK(state IN ('Pending','Approved','Rejected','Undone')),
                reviewer TEXT, seal BLOB NOT NULL, identity_envelope BLOB,
                UNIQUE(family_id,relation_id), FOREIGN KEY(family_id) REFERENCES families(id))
            """),
        ("scoped_relationship_publications", false, """
            CREATE TABLE scoped_relationship_publications (
                family_id TEXT NOT NULL, branch_id TEXT NOT NULL, relation_id TEXT NOT NULL,
                proposal_id TEXT NOT NULL UNIQUE, payload BLOB NOT NULL,
                PRIMARY KEY(family_id,relation_id),
                FOREIGN KEY(proposal_id) REFERENCES scoped_relationship_proposals(id))
            """),
        ("scoped_relationship_events", false, """
            CREATE TABLE scoped_relationship_events (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, proposal_id TEXT NOT NULL,
                seal BLOB NOT NULL, FOREIGN KEY(proposal_id) REFERENCES scoped_relationship_proposals(id))
            """),
        ("scoped_relationship_visibility", false, """
            CREATE TABLE scoped_relationship_visibility (
                family_id TEXT NOT NULL, branch_id TEXT NOT NULL, principal_id TEXT NOT NULL,
                relation_id TEXT NOT NULL, envelope BLOB NOT NULL,
                PRIMARY KEY(family_id,branch_id,principal_id,relation_id),
                FOREIGN KEY(family_id,principal_id) REFERENCES memberships(family_id,principal_id),
                FOREIGN KEY(family_id,relation_id) REFERENCES scoped_relationship_publications(family_id,relation_id))
            """),
        ("scoped_relationship_visibility_audit", false, """
            CREATE TABLE scoped_relationship_visibility_audit (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, family_id TEXT NOT NULL, branch_id TEXT NOT NULL,
                principal_id TEXT NOT NULL, relation_id TEXT NOT NULL, actor_id TEXT,
                action TEXT NOT NULL, created_utc TEXT NOT NULL)
            """),
        ("collab_key_verifier", false, """
            CREATE TABLE collab_key_verifier (
                id INTEGER PRIMARY KEY CHECK(id=1),
                envelope BLOB NOT NULL)
            """),
        ("collab_contributions", false, """
            CREATE TABLE collab_contributions (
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
                moderator_id TEXT NULL,
                created_utc TEXT NOT NULL,
                reviewed_utc TEXT NULL,
                encrypted_payload BLOB NOT NULL)
            """),
        ("collab_gratitudes", false, """
            CREATE TABLE collab_gratitudes (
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
                encrypted_message BLOB NOT NULL)
            """),
        ("collab_feedback", false, """
            CREATE TABLE collab_feedback (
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
                encrypted_details BLOB NOT NULL)
            """),
        ("collab_feedback_rate_events", false, """
            CREATE TABLE collab_feedback_rate_events (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                family_id TEXT NOT NULL,
                submitter_id TEXT NOT NULL,
                content_hash TEXT NOT NULL,
                submitted_unix_ms INTEGER NOT NULL)
            """),
        ("collab_audit", false, """
            CREATE TABLE collab_audit (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                family_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                subject_id TEXT NOT NULL,
                actor_id TEXT NOT NULL,
                action TEXT NOT NULL,
                created_utc TEXT NOT NULL)
            """)
    ];

    private static readonly (string Name, bool Required, string Definition)[] IndexDefinitions =
    [
        ("profile_claim_person_active", false, """
            CREATE UNIQUE INDEX profile_claim_person_active
                ON profile_claims(family_id,person_id)
                WHERE state IN ('Pending','Approved')
            """),
        ("profile_claim_principal_active", false, """
            CREATE UNIQUE INDEX profile_claim_principal_active
                ON profile_claims(family_id,principal_id)
                WHERE state IN ('Pending','Approved')
            """),
        ("scoped_person_pending_id", false, """
            CREATE UNIQUE INDEX scoped_person_pending_id
                ON scoped_person_proposals(family_id,person_id) WHERE state='Pending'
            """),
        ("scoped_person_family_person", false, """
            CREATE INDEX scoped_person_family_person
                ON scoped_person_proposals(family_id,person_id)
            """),
        ("scoped_person_events_proposal", false, """
            CREATE INDEX scoped_person_events_proposal
                ON scoped_person_events(proposal_id,seq)
            """),
        ("scoped_relationship_event_latest", false, """
            CREATE INDEX scoped_relationship_event_latest
                ON scoped_relationship_events(proposal_id,seq DESC)
            """),
        ("ix_collab_rate_submitted", false, """
            CREATE INDEX ix_collab_rate_submitted
                ON collab_feedback_rate_events(submitted_unix_ms)
            """),
        ("ix_collab_rate_submitter_ts", false, """
            CREATE INDEX ix_collab_rate_submitter_ts
                ON collab_feedback_rate_events(submitter_id, submitted_unix_ms)
            """),
        ("ix_collab_rate_family_ts", false, """
            CREATE INDEX ix_collab_rate_family_ts
                ON collab_feedback_rate_events(family_id, submitted_unix_ms)
            """),
        ("ix_collab_rate_submitter_hash_ts", false, """
            CREATE INDEX ix_collab_rate_submitter_hash_ts
                ON collab_feedback_rate_events(submitter_id, content_hash, submitted_unix_ms)
            """)
    ];

    private static readonly (string Name, bool Required, string Definition)[] TriggerDefinitions =
    [
        ("person_field_visibility_membership_change", false, """
            CREATE TRIGGER person_field_visibility_membership_change
            AFTER UPDATE OF state ON memberships
            WHEN OLD.state <> NEW.state
            BEGIN
                DELETE FROM person_field_visibility
                WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
            END
            """),
        ("gedcom_branch_authority_membership_change", false, """
            CREATE TRIGGER gedcom_branch_authority_membership_change
            AFTER UPDATE OF state ON memberships
            WHEN OLD.state <> NEW.state
            BEGIN
                DELETE FROM gedcom_branch_authority
                WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
            END
            """),
        ("gedcom_legacy_visibility_membership_change", false, """
            CREATE TRIGGER gedcom_legacy_visibility_membership_change
            AFTER UPDATE OF state ON memberships
            WHEN OLD.state <> NEW.state
            BEGIN
                DELETE FROM gedcom_legacy_relationship_visibility
                WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
            END
            """),
        ("scoped_person_grants_membership_change", false, """
            CREATE TRIGGER scoped_person_grants_membership_change
            AFTER UPDATE OF state ON memberships
            WHEN OLD.state <> NEW.state
            BEGIN
                INSERT INTO scoped_person_grant_audit
                  (family_id,branch_id,actor_id,recipient_id,permission,action,created_utc)
                SELECT family_id,branch_id,NULL,principal_id,permission,'membership-changed',
                       strftime('%Y-%m-%dT%H:%M:%fZ','now')
                FROM scoped_person_grants
                WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
                DELETE FROM scoped_person_grants
                WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
            END
            """),
        ("scoped_person_legacy_pending_conflict", false, """
            CREATE TRIGGER scoped_person_legacy_pending_conflict
            BEFORE INSERT ON person_proposals
            WHEN NEW.state='Pending' AND EXISTS (
                SELECT 1 FROM scoped_person_proposals
                WHERE family_id=NEW.family_id AND person_id=NEW.person_id AND state='Pending')
            BEGIN
                SELECT RAISE(ABORT,'Pending person ID unavailable.');
            END
            """),
        ("scoped_relationship_membership_change", false, """
            CREATE TRIGGER scoped_relationship_membership_change
            AFTER UPDATE OF state ON memberships WHEN OLD.state<>NEW.state BEGIN
              INSERT INTO scoped_relationship_grant_audit
                (family_id,branch_id,actor_id,recipient_id,permission,action,created_utc)
              SELECT family_id,branch_id,NULL,principal_id,permission,'membership-changed',
                strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM scoped_relationship_grants
                WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
              DELETE FROM scoped_relationship_grants
                WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
            END
            """),
        ("scoped_relationship_protect_endpoints", false, """
            CREATE TRIGGER scoped_relationship_protect_endpoints
            BEFORE DELETE ON people WHEN EXISTS (
              SELECT 1 FROM scoped_relationship_proposals
              WHERE family_id=OLD.family_id AND state IN ('Pending','Approved')
                AND (from_id=OLD.id OR to_id=OLD.id))
            BEGIN SELECT RAISE(ABORT,'Person has scoped relationships.'); END
            """),
        ("scoped_relationship_protect_endpoint_identity", false, """
            CREATE TRIGGER scoped_relationship_protect_endpoint_identity
            BEFORE UPDATE OF family_id,id ON people WHEN EXISTS (
              SELECT 1 FROM scoped_relationship_proposals
              WHERE family_id=OLD.family_id AND state IN ('Pending','Approved')
                AND (from_id=OLD.id OR to_id=OLD.id))
            BEGIN SELECT RAISE(ABORT,'Person has scoped relationships.'); END
            """),
        ("relationship_visibility_membership_change", false, """
            CREATE TRIGGER relationship_visibility_membership_change
            AFTER UPDATE OF state ON memberships WHEN OLD.state<>NEW.state BEGIN
              INSERT INTO scoped_relationship_visibility_audit
                (family_id,branch_id,principal_id,relation_id,actor_id,action,created_utc)
              SELECT family_id,branch_id,principal_id,relation_id,NULL,'membership-changed',
                strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM scoped_relationship_visibility
              WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
              DELETE FROM scoped_relationship_visibility
              WHERE family_id=OLD.family_id AND principal_id=OLD.principal_id;
            END
            """),
        ("relationship_visibility_publication_delete", false, """
            CREATE TRIGGER relationship_visibility_publication_delete
            BEFORE DELETE ON scoped_relationship_publications BEGIN
              INSERT INTO scoped_relationship_visibility_audit
                (family_id,branch_id,principal_id,relation_id,actor_id,action,created_utc)
              SELECT family_id,branch_id,principal_id,relation_id,NULL,'publication-removed',
                strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM scoped_relationship_visibility
              WHERE family_id=OLD.family_id AND relation_id=OLD.relation_id;
              DELETE FROM scoped_relationship_visibility
              WHERE family_id=OLD.family_id AND relation_id=OLD.relation_id;
            END
            """)
    ];

    private static SqliteConnection OpenMemory()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = ":memory:",
            Mode = SqliteOpenMode.Memory,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 30
        }.ToString());
        connection.Open();
        return connection;
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 30
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void WriteAtomically(string targetPath, byte[] content)
    {
        var temporaryPath = JoinChildPath(Path.GetDirectoryName(targetPath)!,
            ".ft-recovery-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = NewFile(temporaryPath))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, targetPath);
        }
        finally
        {
            DeleteIfExists(temporaryPath);
        }
    }

    private static FileStream NewFile(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.WriteThrough
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private static void CreateEmptyFile(string path)
    {
        using var stream = NewFile(path);
        stream.Flush(flushToDisk: true);
    }

    private static void FlushFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
            FileShare.None, 4096, FileOptions.WriteThrough);
        stream.Flush(flushToDisk: true);
    }

    private static void ValidateKey(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32)
            throw new ArgumentException("A 256-bit backup key is required.", nameof(key));
    }

    private static string ResolvePath(string path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("An absolute path is required.", parameterName);
        var fullPath = Path.GetFullPath(path);
        RejectReparsePoints(fullPath);
        return fullPath;
    }

    private static void RejectReparsePoints(string path)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        foreach (var segment in path[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = JoinChildPath(current, segment);
            var entry = new FileInfo(current);
            if (entry.LinkTarget is not null)
                throw new IOException("Recovery paths cannot contain symbolic links.");
            var fileExists = File.Exists(current);
            var directoryExists = Directory.Exists(current);
            var attributes = fileExists || directoryExists
                ? File.GetAttributes(current)
                : default;
            if (HasReparseAttributes(fileExists, directoryExists, attributes))
                throw new IOException("Recovery paths cannot contain symbolic links.");
        }
    }

    internal static bool HasReparseAttributes(
        bool fileExists, bool directoryExists, FileAttributes attributes) =>
        (fileExists || directoryExists) &&
        (attributes & FileAttributes.ReparsePoint) != 0;

    internal static string JoinChildPath(string directory, string child)
    {
        if (string.IsNullOrEmpty(child) || child is "." or ".." ||
            Path.IsPathFullyQualified(child) || Path.GetFileName(child) != child ||
            child.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("Recovery path component is invalid.");
        return Path.Join(directory, child);
    }

    private static void RequireExistingFile(string path)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.Directory) != 0)
            throw new FileNotFoundException("Recovery input file is unavailable.");
    }

    private static void RequireExistingDirectory(string path)
    {
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException("Recovery directory is unavailable.");
    }

    private static void RejectDirectory(string path)
    {
        if (Directory.Exists(path))
            throw new IOException("Recovery file path is a directory.");
    }

    private static void RequireDistinct(string first, string second)
    {
        if (PathsEqual(first, second))
            throw new ArgumentException("Recovery input and output paths must differ.");
    }

    private static void RequireNotSidecar(string databasePath, string outputPath)
    {
        if (new[] { "-wal", "-shm", "-journal" }.Any(suffix =>
                PathsEqual(databasePath + suffix, outputPath)))
            throw new ArgumentException("Backup output cannot replace a SQLite sidecar.");
    }

    private static bool PathsEqual(string first, string second) =>
        string.Equals(first.Normalize(NormalizationForm.FormC),
            second.Normalize(NormalizationForm.FormC), StringComparison.OrdinalIgnoreCase);

    private static bool HasSidecar(string path)
    {
        var sidecars = new[] { path + "-wal", path + "-shm", path + "-journal" };
        foreach (var sidecar in sidecars)
            RejectReparsePoints(sidecar);
        return sidecars.Any(File.Exists);
    }

    private static void DeleteIfExists(string path)
    {
        File.Delete(path);
    }
}
