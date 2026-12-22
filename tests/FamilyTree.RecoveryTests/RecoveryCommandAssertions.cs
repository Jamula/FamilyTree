using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using FamilyTree.Recovery;

internal static class RecoveryCommandAssertions
{
    private static readonly string UsageText =
        "Usage: backup --database <file> --output <encrypted-file> --key-file <32-byte-file>" +
        Environment.NewLine +
        "   or: restore --backup <encrypted-file> --database <new-file> --key-file <32-byte-file>" +
        Environment.NewLine;

    private static readonly string FailureText =
        "Recovery failed; verify the paths, key and snapshot." + Environment.NewLine;

    private static readonly string BackupText =
        "Encrypted backup created." + Environment.NewLine;

    private static readonly string RestoreText =
        "Database restored." + Environment.NewLine;

    public static void RunIsolated()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "familytree-recovery-cmd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "synthetic.sqlite");
        var keyPath = Path.Combine(directory, "recovery.key");
        var familyKey = RandomNumberGenerator.GetBytes(32);
        var backupKey = RandomNumberGenerator.GetBytes(32);
        var familyId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var memberId = Guid.NewGuid();
        var person = new Person(Guid.NewGuid(), "Fictional Cypress Person");
        try
        {
            File.WriteAllBytes(keyPath, backupKey);
            using (var store = new SqliteFamilyStore(databasePath, familyKey))
            {
                store.CreateFictionalFamily(familyId, adminId);
                var invitation = store.IssueInvitation(
                    familyId, adminId, memberId, DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow);
                store.AcceptInvitation(familyId, memberId, invitation, DateTimeOffset.UtcNow);
                store.ApproveMember(familyId, adminId, memberId);
                var proposal = store.ProposePerson(familyId, memberId, person);
                store.ReviewPerson(familyId, adminId, proposal, approve: true);
            }

            Run(databasePath, keyPath, backupKey, familyKey, familyId, memberId, person,
                exerciseEntryPointAndLinks: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(familyKey);
            CryptographicOperations.ZeroMemory(backupKey);
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    public static void RunForCoverageCollection()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "familytree-recovery-cover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "synthetic.sqlite");
        var keyPath = Path.Combine(directory, "recovery.key");
        var familyKey = RandomNumberGenerator.GetBytes(32);
        var backupKey = RandomNumberGenerator.GetBytes(32);
        var familyId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var memberId = Guid.NewGuid();
        var person = new Person(Guid.NewGuid(), "Fictional Cypress Person");
        try
        {
            File.WriteAllBytes(keyPath, backupKey);
            using (var store = new SqliteFamilyStore(databasePath, familyKey))
            {
                store.CreateFictionalFamily(familyId, adminId);
                var invitation = store.IssueInvitation(
                    familyId, adminId, memberId, DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow);
                store.AcceptInvitation(familyId, memberId, invitation, DateTimeOffset.UtcNow);
                store.ApproveMember(familyId, adminId, memberId);
                var proposal = store.ProposePerson(familyId, memberId, person);
                store.ReviewPerson(familyId, adminId, proposal, approve: true);
            }

            Run(databasePath, keyPath, backupKey, familyKey, familyId, memberId, person,
                exerciseEntryPointAndLinks: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(familyKey);
            CryptographicOperations.ZeroMemory(backupKey);
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    public static void Run(
        string databasePath, string keyPath, byte[] backupKey, byte[] familyKey,
        Guid familyId, Guid memberId, Person person)
        => Run(databasePath, keyPath, backupKey, familyKey, familyId, memberId, person,
            exerciseEntryPointAndLinks: true);

    private static void Run(
        string databasePath, string keyPath, byte[] backupKey, byte[] familyKey,
        Guid familyId, Guid memberId, Person person, bool exerciseEntryPointAndLinks)
    {
        var directory = Path.GetDirectoryName(databasePath)!;
        AssertUsageBranches(databasePath, keyPath, directory, exerciseEntryPointAndLinks);
        AssertPathAndKeyFailures(databasePath, keyPath, backupKey, directory);
        AssertPathDecisions();
        AssertSuccessfulRoundTrip(
            databasePath, keyPath, backupKey, familyKey, familyId, memberId, person, directory);
        if (exerciseEntryPointAndLinks)
            AssertLinkRejection(databasePath, keyPath, backupKey, directory);
    }

    private static void AssertUsageBranches(
        string databasePath, string keyPath, string directory, bool exerciseEntryPoint)
    {
        var output = Path.Combine(directory, "usage-rejected.backup");
        var missingKey = Path.Combine(directory, "missing-usage.key");
        var inProcess = Run();
        AssertUsage(inProcess, "in-process command reports the same usage as the entry point");
        if (exerciseEntryPoint)
        {
            AssertUsage(RunMain(), "entry point reports both command forms when arguments are missing");
            Check(RunMain().Error == inProcess.Error && RunMain().ExitCode == inProcess.ExitCode,
                "entry point usage text matches the in-process command");
        }

        AssertUsage(Run("backup"), "too few arguments are usage, not a recovery failure");
        AssertUsage(Run("backup", "--database", databasePath, "--output", output, "--key-file"),
            "six arguments are usage");
        AssertUsage(Run("backup", "--database", databasePath, "--output", output,
                "--key-file", keyPath, "extra"),
            "too many arguments are usage and do not run a backup");
        Check(!File.Exists(output), "usage rejection does not create an output file");

        AssertUsage(Run("delete", "--database", databasePath, "--output", output, "--key-file", keyPath),
            "unsupported command names are usage and do not create a backup");
        AssertUsage(Run("BACKUP", "--database", databasePath, "--output", output, "--key-file", keyPath),
            "command names are case-sensitive");
        AssertUsage(Run("", "--database", databasePath, "--output", output, "--key-file", keyPath),
            "an empty command name is usage");
        var nullAction = new string[7];
        nullAction[1] = "--database";
        nullAction[2] = databasePath;
        nullAction[3] = "--output";
        nullAction[4] = output;
        nullAction[5] = "--key-file";
        nullAction[6] = keyPath;
        AssertUsage(Run(nullAction), "a missing command name is usage");

        AssertUsage(Run("backup", "--backup", databasePath, "--database", output, "--key-file", missingKey),
            "backup rejects restore option names before reading the key");
        AssertUsage(Run("backup", "--Database", databasePath, "--output", output, "--key-file", missingKey),
            "option names are case-sensitive");
        AssertUsage(Run("backup", "--database", databasePath, "--backup", output, "--key-file", missingKey),
            "backup rejects a mismatched output option before reading the key");
        AssertUsage(Run("backup", "--database", databasePath, "--output", output, "--key", missingKey),
            "backup rejects a mismatched key option before reading the key");
        AssertUsage(Run("restore", "--database", databasePath, "--output", output, "--key-file", missingKey),
            "restore rejects backup option names before reading the key");
        AssertUsage(Run("restore", "--backup", databasePath, "--output", output, "--key-file", missingKey),
            "restore rejects a mismatched database option before reading the key");
        AssertUsage(Run("restore", "--backup", databasePath, "--database", output, "--key", missingKey),
            "restore rejects a mismatched key option before reading the key");
        Check(!File.Exists(output) && !File.Exists(missingKey),
            "option rejection does not create files or require the key to exist");

        if (exerciseEntryPoint)
        {
            var relativeFailure = RunMain("backup", "--database", databasePath, "--output", output,
                "--key-file", "relative.key");
            AssertFailure(relativeFailure, "entry point maps a relative key path to the generic failure");
            Check(!File.Exists(output), "entry-point failure does not create an output file");
        }
    }

    private static void AssertPathAndKeyFailures(
        string databasePath, string keyPath, byte[] backupKey, string directory)
    {
        var output = Path.Combine(directory, "failure-rejected.backup");
        AssertFailure(Run("backup", "--database", databasePath, "--output", output, "--key-file", "   "),
            "whitespace key paths fail closed");
        AssertFailure(Run("backup", "--database", databasePath, "--output", output, "--key-file", ""),
            "empty key paths fail closed");
        var nullKey = new[]
        {
            "backup", "--database", databasePath, "--output", output, "--key-file", keyPath
        };
        nullKey[6] = null!;
        AssertFailure(Run(nullKey), "a missing key path fails closed");
        AssertFailure(Run("backup", "--database", databasePath, "--output", output,
                "--key-file", "relative.key"),
            "relative key paths fail closed without usage text");
        AssertFailure(Run("backup", "--database", databasePath, "--output", output,
                "--key-file", "C:relative.key"),
            "drive-relative key paths fail closed");
        var missingKey = Path.Combine(directory, "missing", "recovery.key");
        AssertFailure(Run("backup", "--database", databasePath, "--output", output, "--key-file", missingKey),
            "a missing key file fails closed");
        AssertFailure(Run("backup", "--database", databasePath, "--output", output, "--key-file", directory),
            "a directory key path fails closed");
        AssertFailure(Run("backup", "--database", databasePath, "--output", output,
                "--key-file", Path.Combine(directory, "bad|name.key")),
            "a key path with an invalid file name fails closed");
        AssertFailure(Run("backup", "--database", databasePath, "--output", output,
                "--key-file", Path.Combine(directory, "notes.txt:stream")),
            "an alternate-data-stream key path fails closed");
        Check(!File.Exists(output), "path failures do not publish a backup");

        var sourceAlias = Path.Combine(directory, "source-alias.backup");
        AssertFailure(Run("backup", "--database", keyPath, "--output", sourceAlias, "--key-file", keyPath),
            "a key file reused as the database source is rejected");
        Check(!File.Exists(sourceAlias), "source alias rejection does not create a backup");
        var targetAlias = Path.Combine(directory, "target-alias.backup");
        AssertFailure(Run("backup", "--database", databasePath, "--output", keyPath.ToUpperInvariant(),
                "--key-file", keyPath),
            "a case-variant alias of the key file is rejected as output");
        Check(!File.Exists(targetAlias) && File.ReadAllBytes(keyPath).SequenceEqual(backupKey),
            "alias rejection leaves the key file unchanged");

        var unicodeKey = Path.Combine(directory, "in-process-\u00e9.key");
        File.Copy(keyPath, unicodeKey);
        AssertFailure(Run("backup", "--database", databasePath,
                "--output", Path.Combine(directory, "in-process-e\u0301.key"),
                "--key-file", unicodeKey),
            "a canonically equivalent Unicode alias of the key file is rejected");
        Check(File.ReadAllBytes(unicodeKey).SequenceEqual(backupKey),
            "Unicode alias rejection leaves the key copy unchanged");

        var emptySource = new[]
        {
            "backup", "--database", databasePath, "--output", output, "--key-file", keyPath
        };
        emptySource[2] = "";
        byte[]? emptySourceKey = null;
        var emptySourceResult = RunObserved(emptySource, key => emptySourceKey = key);
        AssertFailure(emptySourceResult, "an empty source path fails closed");
        Check(emptySourceKey is null, "alias validation rejects an empty source before the key is read");

        var nullSource = new[]
        {
            "backup", "--database", databasePath, "--output", output, "--key-file", keyPath
        };
        nullSource[2] = null!;
        AssertFailure(Run(nullSource), "a missing source path fails closed");

        var shortKey = Path.Combine(directory, "short.key");
        var shortBytes = new byte[16];
        shortBytes[0] = 0x11;
        File.WriteAllBytes(shortKey, shortBytes);
        byte[]? observedShort = null;
        var sawShort = false;
        AssertFailure(RunObserved(
            ["backup", "--database", databasePath, "--output", output, "--key-file", shortKey],
            key =>
            {
                sawShort = key.Length == 16 && key[0] == 0x11;
                observedShort = key;
            }), "a short key fails closed without reporting its length");
        Check(sawShort && observedShort is not null && observedShort.All(b => b == 0),
            "a rejected short key buffer is zeroed");
        Check(File.ReadAllBytes(shortKey).SequenceEqual(shortBytes), "the short key file is unchanged");
        CryptographicOperations.ZeroMemory(shortBytes);

        var longKey = Path.Combine(directory, "long.key");
        var longBytes = new byte[33];
        longBytes[0] = 0x5A;
        File.WriteAllBytes(longKey, longBytes);
        byte[]? observedLong = null;
        var sawLong = false;
        AssertFailure(RunObserved(
            ["backup", "--database", databasePath, "--output", output, "--key-file", longKey],
            key =>
            {
                sawLong = key.Length == 33 && key[0] == 0x5A;
                observedLong = key;
            }), "an overlong key fails closed");
        Check(sawLong && observedLong is not null && observedLong.All(b => b == 0),
            "a rejected overlong key buffer is zeroed");
        CryptographicOperations.ZeroMemory(longBytes);

        var missingDatabase = Path.Combine(directory, "missing-database.sqlite");
        byte[]? observedMissing = null;
        var sawMissingKey = false;
        AssertFailure(RunObserved(
            ["backup", "--database", missingDatabase, "--output", output, "--key-file", keyPath],
            key =>
            {
                sawMissingKey = key.SequenceEqual(backupKey);
                observedMissing = key;
            }), "backup of a missing database fails closed");
        Check(sawMissingKey && observedMissing is not null && observedMissing.All(b => b == 0),
            "the key is zeroed when backup fails after the key is read");
        Check(!File.Exists(output) && File.ReadAllBytes(keyPath).SequenceEqual(backupKey),
            "a failed backup publishes nothing and leaves the key file unchanged");

        AssertFailure(Run("backup", "--database", databasePath, "--output", "relative-output.backup",
                "--key-file", keyPath),
            "a relative output path fails closed");
        var relativeOutput = Path.Combine(Directory.GetCurrentDirectory(), "relative-output.backup");
        Check(!File.Exists(relativeOutput), "a relative output path is not created in the working directory");
    }

    private static void AssertPathDecisions()
    {
        var root = Path.GetTempPath();
        Check(RecoveryCommand.JoinChildPath(root, "safe-child") == Path.Join(root, "safe-child"),
            "path composition accepts one safe child segment");
        var unsafeChildren = new List<string>
        {
            "", ".", "..", Path.Combine(root, "absolute-child"), Path.Join("nested", "child")
        };
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            if (invalid is '/' or '\\')
                continue;
            unsafeChildren.Add(invalid.ToString());
        }
        foreach (var child in unsafeChildren)
            Expect<IOException>(() => RecoveryCommand.JoinChildPath(root, child),
                "path composition rejects an unsafe child segment");
        Expect<IOException>(() => RecoveryCommand.JoinChildPath(root, null!),
            "path composition rejects a missing child segment");

        RecoveryCommand.RejectLinkTarget(null);
        Expect<IOException>(() => RecoveryCommand.RejectLinkTarget("synthetic-link-target"),
            "a link target is rejected");
        Expect<IOException>(() => RecoveryCommand.RejectLinkTarget(""),
            "an empty link target is still a link");

        Expect<IOException>(() => RecoveryCommand.RejectReparseAttributes(
                true, false, FileAttributes.ReparsePoint),
            "a file reparse point is rejected");
        Expect<IOException>(() => RecoveryCommand.RejectReparseAttributes(
                false, true, FileAttributes.Directory | FileAttributes.ReparsePoint),
            "a directory reparse point is rejected");
        Expect<IOException>(() => RecoveryCommand.RejectReparseAttributes(
                true, true, FileAttributes.ReparsePoint),
            "a reparse point that also appears as a file is rejected");
        RecoveryCommand.RejectReparseAttributes(false, false, FileAttributes.ReparsePoint);
        RecoveryCommand.RejectReparseAttributes(true, false, FileAttributes.Normal);
        RecoveryCommand.RejectReparseAttributes(false, true, FileAttributes.Directory);

        Expect<FileNotFoundException>(() => RecoveryCommand.RejectUnavailableKeyFile(
                false, default),
            "a missing key file is rejected");
        Expect<FileNotFoundException>(() => RecoveryCommand.RejectUnavailableKeyFile(
                true, FileAttributes.Directory),
            "a directory key path is rejected");
        Expect<FileNotFoundException>(() => RecoveryCommand.RejectUnavailableKeyFile(
                false, FileAttributes.Directory),
            "a missing directory key path is rejected");
        RecoveryCommand.RejectUnavailableKeyFile(true, FileAttributes.Normal);
        RecoveryCommand.RejectUnavailableKeyFile(true, FileAttributes.Archive);
    }

    private static void AssertSuccessfulRoundTrip(
        string databasePath, string keyPath, byte[] backupKey, byte[] familyKey,
        Guid familyId, Guid memberId, Person person, string directory)
    {
        var backupPath = Path.Combine(directory, "in-process.backup");
        var restoredDirectory = Path.Combine(directory, "in-process-restored");
        Directory.CreateDirectory(restoredDirectory);
        var restoredPath = Path.Combine(restoredDirectory, "recovered.sqlite");
        byte[]? observed = null;
        var sawKey = false;
        var slashKey = keyPath.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var backup = RunObserved(
            ["backup", "--database", databasePath, "--output", backupPath, "--key-file", slashKey],
            key =>
            {
                sawKey = key.SequenceEqual(backupKey);
                observed = key;
            });
        Check(backup.ExitCode == 0 && backup.Output == BackupText && backup.Error.Length == 0,
            "in-process backup reports only the success line");
        Check(sawKey && observed is not null && observed.All(b => b == 0),
            "the backup key buffer is zeroed after success");
        Check(File.Exists(backupPath) &&
              !Contains(File.ReadAllBytes(backupPath), Encoding.UTF8.GetBytes(person.DisplayName)),
            "in-process backup contains no plaintext synthetic record");
        Check(File.ReadAllBytes(keyPath).SequenceEqual(backupKey),
            "successful backup leaves the key file unchanged");

        var restore = Run("restore", "--backup", backupPath, "--database", restoredPath,
            "--key-file", keyPath);
        Check(restore.ExitCode == 0 && restore.Output == RestoreText && restore.Error.Length == 0,
            "in-process restore reports only the success line");
        using (var restored = new SqliteFamilyStore(restoredPath, familyKey))
            Check(restored.ReadPeople(familyId, memberId).Single() == person,
                "in-process restore reopens with the application key");

        var wrongKeyPath = Path.Combine(directory, "wrong-in-process.key");
        var wrongKey = RandomNumberGenerator.GetBytes(32);
        var wrongTarget = Path.Combine(restoredDirectory, "wrong.sqlite");
        try
        {
            File.WriteAllBytes(wrongKeyPath, wrongKey);
            var failed = Run("restore", "--backup", backupPath, "--database", wrongTarget,
                "--key-file", wrongKeyPath);
            AssertFailure(failed, "a wrong key fails closed without record text");
            Check(!failed.Error.Contains(person.DisplayName, StringComparison.Ordinal) &&
                  !File.Exists(wrongTarget),
                "a wrong key does not create a destination or echo the synthetic name");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrongKey);
        }

        var preserved = Path.Combine(restoredDirectory, "preserved.sqlite");
        var sentinel = Encoding.UTF8.GetBytes("synthetic rollback sentinel");
        File.WriteAllBytes(preserved, sentinel);
        var conflict = Run("restore", "--backup", backupPath, "--database", preserved,
            "--key-file", keyPath);
        AssertFailure(conflict, "restore refuses an existing destination without its inner error");
        Check(!conflict.Error.Contains("isolated", StringComparison.Ordinal) &&
              File.ReadAllBytes(preserved).SequenceEqual(sentinel),
            "a refused restore leaves the existing destination unchanged");

        var missingBackup = Path.Combine(directory, "missing-in-process.backup");
        var missingTarget = Path.Combine(restoredDirectory, "missing-backup.sqlite");
        AssertFailure(Run("restore", "--backup", missingBackup, "--database", missingTarget,
                "--key-file", keyPath),
            "restore of a missing backup fails closed");
        Check(!File.Exists(missingTarget), "a missing backup does not create a destination");
    }

    private static void AssertLinkRejection(
        string databasePath, string keyPath, byte[] backupKey, string directory)
    {
        var linkParent = Path.Combine(directory, "link-parent");
        Directory.CreateDirectory(linkParent);
        var link = Path.Combine(linkParent, "key-link");
        var target = Path.GetDirectoryName(keyPath)!;
        if (!TryCreateDirectoryLink(link, target))
        {
            Console.WriteLine("SKIP recovery key-path link assertion: filesystem did not permit a directory link");
            return;
        }

        try
        {
            var linkedKey = Path.Combine(link, Path.GetFileName(keyPath));
            var output = Path.Combine(directory, "linked-key.backup");
            var result = Run("backup", "--database", databasePath, "--output", output,
                "--key-file", linkedKey);
            AssertFailure(result, "a key path through a directory link fails closed");
            Check(!File.Exists(output) && File.ReadAllBytes(keyPath).SequenceEqual(backupKey),
                "link rejection publishes nothing and leaves the key file unchanged");
        }
        finally
        {
            try
            {
                RemoveDirectoryLink(link);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            Check(File.Exists(keyPath), "removing a directory link leaves the key file in place");
        }
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return Directory.Exists(linkPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        {
        }

        if (!OperatingSystem.IsWindows())
            return false;
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/d /c mklink /J \"" + linkPath + "\" \"" + targetPath + "\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (process is null)
            return false;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(linkPath);
    }

    private static void RemoveDirectoryLink(string linkPath)
    {
        if (!Directory.Exists(linkPath))
            return;
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/d /c rmdir \"" + linkPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is not null)
            {
                process.StandardOutput.ReadToEnd();
                process.StandardError.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode == 0)
                    return;
            }
        }

        Directory.Delete(linkPath);
    }

    private static (int ExitCode, string Output, string Error) Run(params string[] args) =>
        RunObserved(args, observeKey: null);

    private static (int ExitCode, string Output, string Error) RunObserved(
        string[] args, Action<byte[]>? observeKey)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = RecoveryCommand.Execute(args, output, error, observeKey);
        return (exit, output.ToString(), error.ToString());
    }

    private static (int ExitCode, string Output, string Error) RunMain(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var exit = FamilyTree.Recovery.Program.Main(args);
            return (exit, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    private static void AssertUsage((int ExitCode, string Output, string Error) result, string reason)
    {
        Check(result.ExitCode == 2 && result.Output.Length == 0 && result.Error == UsageText, reason);
    }

    private static void AssertFailure((int ExitCode, string Output, string Error) result, string reason)
    {
        Check(result.ExitCode == 2 && result.Output.Length == 0 && result.Error == FailureText, reason);
    }

    private static bool Contains(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;

    private static void Check(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
    }

    private static void Expect<TException>(Action action, string reason) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException(reason);
    }
}
