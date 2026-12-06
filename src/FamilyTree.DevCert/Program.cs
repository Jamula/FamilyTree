using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FamilyTree.DevCert;

internal interface ICertificateBackend : IDisposable
{
    X509Certificate2Collection GetCertificates();
    void ValidateCertificate(X509Certificate2 cert, DateTimeOffset now);
    ISigningKey CreateSigningKey();
    void AddCertificate(X509Certificate2 cert);
}

internal interface ISigningKey : IDisposable
{
    RSA CreateRsa();
    void Delete();
}

internal sealed class OwnedCertificates(X509Certificate2Collection certificates) : IDisposable
{
    public X509Certificate2Collection Certificates { get; } = certificates;

    public void Dispose()
    {
        foreach (var cert in Certificates) cert.Dispose();
    }
}

internal static class Program
{
    private const string Usage = """
        FamilyTree developer signing certificate (Windows CurrentUser/My only)
          setup <new-public-certificate.cer>
          status <exact-40-hex-thumbprint>
          renew <exact-40-hex-thumbprint> <new-public-certificate.cer>

        Specify a new destination explicitly; existing files are never overwritten.
        Renew keeps the old certificate. Upload the public .cer manually if needed.
        Microsoft login and Graph registration are not integrated by this utility.
        """;

    private static int Main(string[] args) =>
        Run(
            args,
            OperatingSystem.IsWindows(),
            (command, thumbprint, destination) => OperatingSystem.IsWindows()
                ? RunWindows(command, thumbprint, destination)
                : throw new PlatformNotSupportedException(),
            Console.Out,
            Console.Error);

    internal static int Run(
        string[] args,
        bool isWindows,
        Func<string, string?, string?, int> execute,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            stdout.WriteLine(Usage);
            return 0;
        }

        if (!TryParse(args, out var command, out var thumbprint, out var destination))
        {
            stderr.WriteLine(Usage);
            return 2;
        }
        if (!isWindows)
        {
            stderr.WriteLine("This utility requires Windows and the current user's certificate store.");
            return 1;
        }

        try
        {
            return execute(command, thumbprint, destination);
        }
        catch (ArgumentException) { return ReportFailure(stderr); }
        catch (CryptographicException) { return ReportFailure(stderr); }
        catch (InvalidOperationException) { return ReportFailure(stderr); }
        catch (IOException) { return ReportFailure(stderr); }
        catch (NotSupportedException) { return ReportFailure(stderr); }
        catch (SecurityException) { return ReportFailure(stderr); }
        catch (UnauthorizedAccessException) { return ReportFailure(stderr); }
    }

    private static int ReportFailure(TextWriter stderr)
    {
        stderr.WriteLine("Certificate operation failed. No exception details are logged. A newly created public output file may remain; inspect it before retrying.");
        return 1;
    }

    internal static bool TryParse(string[] args, out string command, out string? thumbprint, out string? destination)
    {
        command = args.Length > 0 ? args[0] : "";
        thumbprint = null;
        destination = null;
        if (command == "setup" && args.Length == 2)
            destination = args[1];
        else if (command == "status" && args.Length == 2)
            thumbprint = args[1];
        else if (command == "renew" && args.Length == 3)
        {
            thumbprint = args[1];
            destination = args[2];
        }
        else
            return false;

        return (thumbprint is null || IsThumbprint(thumbprint)) &&
               (destination is null || (!string.IsNullOrWhiteSpace(destination) &&
                                        destination.EndsWith(".cer", StringComparison.OrdinalIgnoreCase)));
    }

    internal static bool IsThumbprint(string value) =>
        value.Length == 40 && value.All(c => char.IsAsciiHexDigit(c));

    [SupportedOSPlatform("windows")]
    private static int RunWindows(string command, string? thumbprint, string? destination)
    {
        using var backend = new WindowsCertificateBackend(command != "status");
        return RunCommand(command, thumbprint, destination, backend, Console.Out, DateTimeOffset.UtcNow);
    }

    internal static int RunCommand(
        string command,
        string? thumbprint,
        string? destination,
        ICertificateBackend backend,
        TextWriter stdout,
        DateTimeOffset now)
    {
        if (thumbprint is not null)
        {
            using var owned = new OwnedCertificates(backend.GetCertificates());
            var cert = CertificatePolicy.Select(owned.Certificates, thumbprint);
            backend.ValidateCertificate(cert, now);
            if (command == "status")
            {
                PrintStatus(cert, now, stdout);
                return 0;
            }
        }

        // CreateNew never follows an existing leaf symlink or overwrites a file.
        using var output = new FileStream(destination!, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var key = backend.CreateSigningKey();
        var stored = false;
        try
        {
            using var rsa = key.CreateRsa();
            var request = CertificatePolicy.CreateRequest(rsa);
            using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
            backend.ValidateCertificate(cert, now);
            var publicBytes = cert.Export(X509ContentType.Cert);
            output.Write(publicBytes);
            output.Flush(flushToDisk: true);
            backend.AddCertificate(cert);
            stored = true;
            PrintStatus(cert, now, stdout);
            stdout.WriteLine("Public certificate exported. No registration or login was performed; retain the old certificate during rotation.");
            return 0;
        }
        finally
        {
            if (!stored) key.Delete();
        }
    }

    internal static void PrintStatus(X509Certificate2 cert, DateTimeOffset now, TextWriter stdout)
    {
        stdout.WriteLine($"Thumbprint: {cert.Thumbprint}");
        stdout.WriteLine($"Expires (UTC): {cert.NotAfter.ToUniversalTime():O}");
        if (cert.NotAfter.ToUniversalTime() <= now.UtcDateTime.AddDays(30))
            stdout.WriteLine("Warning: certificate expires within 30 days.");
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsCertificateBackend : ICertificateBackend
    {
        private readonly X509Store _store;

        public WindowsCertificateBackend(bool readWrite)
        {
            _store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            _store.Open((readWrite ? OpenFlags.ReadWrite : OpenFlags.ReadOnly) | OpenFlags.OpenExistingOnly);
        }

        public X509Certificate2Collection GetCertificates() => _store.Certificates;

        public void ValidateCertificate(X509Certificate2 cert, DateTimeOffset now) =>
            CertificatePolicy.ValidateWindows(cert, now);

        public ISigningKey CreateSigningKey() => new WindowsSigningKey(
            CngKey.Create(CngAlgorithm.Rsa, "FamilyTree.DevCert." + Guid.NewGuid().ToString("N"),
                new CngKeyCreationParameters
                {
                    Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
                    ExportPolicy = CngExportPolicies.None,
                    KeyUsage = CngKeyUsages.Signing,
                    Parameters = { new CngProperty("Length", BitConverter.GetBytes(3072), CngPropertyOptions.None) }
                }));

        public void AddCertificate(X509Certificate2 cert) => _store.Add(cert);

        public void Dispose() => _store.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsSigningKey(CngKey key) : ISigningKey
    {
        public RSA CreateRsa() => new RSACng(key);
        public void Delete() => key.Delete();
        public void Dispose() => key.Dispose();
    }
}
