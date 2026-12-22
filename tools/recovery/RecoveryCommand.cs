using System.Security.Cryptography;
using System.Text;
using FamilyTree.Persistence;

namespace FamilyTree.Recovery;

public static class RecoveryCommand
{
    public static int Execute(string[] args) =>
        Execute(args, Console.Out, Console.Error);

    public static int Execute(string[] args, TextWriter output, TextWriter error) =>
        Execute(args, output, error, observeKey: null);

    internal static int Execute(
        string[] args, TextWriter output, TextWriter error, Action<byte[]>? observeKey)
    {
        if (args.Length != 7)
            return Usage(error);

        var action = args[0];
        var sourceOption = action == "backup" ? "--database" : "--backup";
        var targetOption = action == "backup" ? "--output" : "--database";
        if (action is not ("backup" or "restore") ||
            args[1] != sourceOption || args[3] != targetOption || args[5] != "--key-file")
            return Usage(error);

        byte[]? key = null;
        try
        {
            var keyPath = ResolveKeyPath(args[6], args[2], args[4]);
            key = File.ReadAllBytes(keyPath);
            observeKey?.Invoke(key);
            if (key.Length != 32)
                throw new InvalidDataException();

            if (action == "backup")
                SqliteRecovery.CreateBackup(args[2], args[4], key);
            else
                SqliteRecovery.Restore(args[2], args[4], key);

            output.WriteLine(action == "backup"
                ? "Encrypted backup created."
                : "Database restored.");
            return 0;
        }
        catch (Exception)
        {
            error.WriteLine("Recovery failed; verify the paths, key and snapshot.");
            return 2;
        }
        finally
        {
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
        }
    }

    private static int Usage(TextWriter error)
    {
        error.WriteLine(
            "Usage: backup --database <file> --output <encrypted-file> --key-file <32-byte-file>");
        error.WriteLine(
            "   or: restore --backup <encrypted-file> --database <new-file> --key-file <32-byte-file>");
        return 2;
    }

    internal static string ResolveKeyPath(string keyPath, string sourcePath, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(keyPath) || !Path.IsPathFullyQualified(keyPath))
            throw new ArgumentException();
        var fullPath = Path.GetFullPath(keyPath);
        var root = Path.GetPathRoot(fullPath)!;
        var current = root;
        foreach (var segment in fullPath[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = JoinChildPath(current, segment);
            var entry = new FileInfo(current);
            RejectLinkTarget(entry.LinkTarget);
            var fileExists = File.Exists(current);
            var directoryExists = Directory.Exists(current);
            RejectReparseAttributes(
                fileExists,
                directoryExists,
                fileExists || directoryExists ? File.GetAttributes(current) : default);
        }

        var keyFileExists = File.Exists(fullPath);
        RejectUnavailableKeyFile(
            keyFileExists,
            keyFileExists ? File.GetAttributes(fullPath) : default);

        foreach (var path in new[] { sourcePath, targetPath })
            if (string.Equals(fullPath.Normalize(NormalizationForm.FormC),
                    Path.GetFullPath(path).Normalize(NormalizationForm.FormC),
                    StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException();
        return fullPath;
    }

    internal static void RejectLinkTarget(string? linkTarget)
    {
        if (linkTarget is not null)
            throw new IOException();
    }

    internal static void RejectReparseAttributes(
        bool fileExists, bool directoryExists, FileAttributes attributes)
    {
        if ((fileExists || directoryExists) &&
            (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException();
    }

    internal static void RejectUnavailableKeyFile(bool fileExists, FileAttributes attributes)
    {
        if (!fileExists || (attributes & FileAttributes.Directory) != 0)
            throw new FileNotFoundException();
    }

    internal static string JoinChildPath(string directory, string child)
    {
        if (string.IsNullOrEmpty(child) || child is "." or ".." ||
            Path.IsPathFullyQualified(child) || Path.GetFileName(child) != child ||
            child.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException();
        return Path.Join(directory, child);
    }
}
