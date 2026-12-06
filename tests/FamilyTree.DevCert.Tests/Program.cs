using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FamilyTree.DevCert;
using DevCertProgram = FamilyTree.DevCert.Program;

var failures = 0;
void Check(bool condition, string name)
{
    if (!condition) { Console.Error.WriteLine("FAIL: " + name); failures++; }
    else Console.WriteLine("PASS: " + name);
}
void Reject(Action action, string name)
{
    try { action(); Check(false, name); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or CryptographicException or IOException)
    { Check(true, name); }
}

var hash = new string('A', 40);
Check(DevCertProgram.TryParse(["setup", "new.cer"], out _, out _, out _), "setup requires destination");
Check(!DevCertProgram.TryParse([], out _, out _, out _), "empty arguments rejected");
Check(!DevCertProgram.TryParse(["setup"], out _, out _, out _), "missing destination rejected");
Check(!DevCertProgram.TryParse(["setup", "   "], out _, out _, out _), "blank destination rejected");
Check(!DevCertProgram.TryParse(["setup", "new.pfx"], out _, out _, out _), "private-key extension rejected");
Check(DevCertProgram.TryParse(["renew", hash, "new.cer"], out _, out _, out _), "renew explicit inputs");
Check(!DevCertProgram.TryParse(["renew", "AA", "new.cer"], out _, out _, out _), "short thumbprint rejected");
Check(!DevCertProgram.TryParse(["status", new string('G', 40)], out _, out _, out _), "non-hex thumbprint rejected");
Check(!DevCertProgram.TryParse(["setup", "new.cer", "extra"], out _, out _, out _), "extra argument rejected");
Check(CertificatePolicy.IsDedicatedKeyName("FamilyTree.DevCert." + Guid.NewGuid().ToString("N")), "dedicated key name accepted");
Check(!CertificatePolicy.IsDedicatedKeyName(null), "null key name rejected");
Check(!CertificatePolicy.IsDedicatedKeyName("Other." + Guid.NewGuid().ToString("N")), "wrong key prefix rejected");
Check(!CertificatePolicy.IsDedicatedKeyName("FamilyTree.DevCert.not-a-guid"), "non-dedicated key name rejected");

using var rsa = RSA.Create(2048);
using var otherRsa = RSA.Create(2048);
var now = DateTimeOffset.UtcNow;
using var valid = CertificatePolicy.CreateRequest(rsa).CreateSelfSigned(now.AddMinutes(-1), now.AddDays(45));
CertificatePolicy.ValidateCertificate(valid, now);
Check(true, "dedicated certificate metadata accepted");
CertificatePolicy.VerifySigningRoundTrip(rsa, rsa);
Check(true, "signing round trip accepted");
Reject(() => CertificatePolicy.VerifySigningRoundTrip(rsa, otherRsa), "mismatched signing key rejected");

var dedicatedKeyName = "FamilyTree.DevCert." + Guid.NewGuid().ToString("N");
CertificatePolicy.ValidateKeyPolicy(3072, false, false, CertificatePolicy.SoftwareKeyStorageProvider,
    dedicatedKeyName, CngExportPolicies.None, CngKeyUsages.Signing);
Check(true, "valid key policy accepted");
Reject(() => CertificatePolicy.ValidateKeyPolicy(1024, false, false, CertificatePolicy.SoftwareKeyStorageProvider,
    dedicatedKeyName, CngExportPolicies.None, CngKeyUsages.Signing), "weak key size rejected");
Reject(() => CertificatePolicy.ValidateKeyPolicy(3072, true, false, CertificatePolicy.SoftwareKeyStorageProvider,
    dedicatedKeyName, CngExportPolicies.None, CngKeyUsages.Signing), "ephemeral key rejected");
Reject(() => CertificatePolicy.ValidateKeyPolicy(3072, false, true, CertificatePolicy.SoftwareKeyStorageProvider,
    dedicatedKeyName, CngExportPolicies.None, CngKeyUsages.Signing), "machine key rejected");
Reject(() => CertificatePolicy.ValidateKeyPolicy(3072, false, false, "Other Provider",
    dedicatedKeyName, CngExportPolicies.None, CngKeyUsages.Signing), "wrong provider rejected");
Reject(() => CertificatePolicy.ValidateKeyPolicy(3072, false, false, CertificatePolicy.SoftwareKeyStorageProvider,
    "Unrelated." + Guid.NewGuid().ToString("N"), CngExportPolicies.None, CngKeyUsages.Signing), "unrelated key name rejected");
Reject(() => CertificatePolicy.ValidateKeyPolicy(3072, false, false, CertificatePolicy.SoftwareKeyStorageProvider,
    dedicatedKeyName, CngExportPolicies.AllowExport, CngKeyUsages.Signing), "exportable policy rejected");
Reject(() => CertificatePolicy.ValidateKeyPolicy(3072, false, false, CertificatePolicy.SoftwareKeyStorageProvider,
    dedicatedKeyName, CngExportPolicies.None, CngKeyUsages.Decryption), "non-signing key usage rejected");

var collection = new X509Certificate2Collection { valid };
Check(ReferenceEquals(CertificatePolicy.Select(collection, valid.Thumbprint.ToLowerInvariant()), valid), "exact case-insensitive selection");
Reject(() => CertificatePolicy.Select(collection, "invalid"), "invalid thumbprint rejected by Select");
Reject(() => CertificatePolicy.Select(collection, hash), "missing certificate rejected");
collection.Add(valid);
Reject(() => CertificatePolicy.Select(collection, valid.Thumbprint), "ambiguous certificate rejected");
Reject(() => CertificatePolicy.ValidateCertificate(valid, now.AddDays(60)), "expired certificate rejected");
Reject(() => CertificatePolicy.ValidateCertificate(valid, now.AddDays(-2)), "not-yet-valid certificate rejected");
using var publicOnly = X509CertificateLoader.LoadCertificate(valid.Export(X509ContentType.Cert));
Reject(() => CertificatePolicy.ValidateCertificate(publicOnly, now), "missing private key rejected");
var otherRequest = new CertificateRequest("CN=Other", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
using var other = otherRequest.CreateSelfSigned(now.AddMinutes(-1), now.AddDays(1));
Reject(() => CertificatePolicy.ValidateCertificate(other, now), "unrelated certificate rejected");

// Test CLI routing, help, non-Windows fail-closed, and sanitized exception handling
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    var helpCode = DevCertProgram.Run(["--help"], isWindows: true, (_, _, _) => 99, stdout, stderr);
    Check(helpCode == 0 && stdout.ToString().Contains("setup <new-public-certificate.cer>", StringComparison.Ordinal), "help flag prints usage");
}
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    var shortHelpCode = DevCertProgram.Run(["-h"], isWindows: false, (_, _, _) => 99, stdout, stderr);
    Check(shortHelpCode == 0 && stdout.ToString().Contains("renew <exact-40-hex-thumbprint>", StringComparison.Ordinal), "short help flag prints usage");
}
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    var invalidCode = DevCertProgram.Run(["bogus"], isWindows: true, (_, _, _) => 99, stdout, stderr);
    Check(invalidCode == 2 && stderr.ToString().Contains("FamilyTree developer signing certificate", StringComparison.Ordinal), "invalid command returns exit 2");
}
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    var nonWinCode = DevCertProgram.Run(["status", hash], isWindows: false, (_, _, _) => 99, stdout, stderr);
    Check(nonWinCode == 1 && stderr.ToString().Contains("requires Windows", StringComparison.Ordinal), "non-Windows guard returns exit 1");
}

Exception[] handledExceptions =
[
    new ArgumentException("fictional-secret-arg"),
    new CryptographicException("fictional-secret-crypto"),
    new InvalidOperationException("fictional-secret-invalid"),
    new IOException("fictional-secret-io"),
    new NotSupportedException("fictional-secret-notsupported"),
    new SecurityException("fictional-secret-security"),
    new UnauthorizedAccessException("fictional-secret-unauth")
];
foreach (var ex in handledExceptions)
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    var code = DevCertProgram.Run(["status", hash], isWindows: true, (_, _, _) => throw ex, stdout, stderr);
    var errText = stderr.ToString();
    Check(code == 1 && errText.Contains("No exception details are logged", StringComparison.Ordinal) &&
          !errText.Contains("fictional-secret", StringComparison.Ordinal),
        $"sanitized failure for {ex.GetType().Name}");
}

// Test RunCommand, OwnedCertificates, PrintStatus, rollback, and collision protection cross-platform
var tempDir = Path.Join(Path.GetTempPath(), "FamilyTree.DevCert.Unit-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
try
{
    using var backend = new FakeCertificateBackend();
    var firstCer = Path.Join(tempDir, "first.cer");
    using (var stdout = new StringWriter())
    {
        var code = DevCertProgram.RunCommand("setup", null, firstCer, backend, stdout, now);
        var text = stdout.ToString();
        Check(code == 0 && File.Exists(firstCer) && text.Contains("Public certificate exported", StringComparison.Ordinal),
            "RunCommand setup exports public cer and stores cert");
    }

    var firstThumbprint = backend.Stored[0].Thumbprint;
    var exportedBytes = File.ReadAllBytes(firstCer);
    using (var loaded = X509CertificateLoader.LoadCertificate(exportedBytes))
        Check(!loaded.HasPrivateKey && loaded.Thumbprint == firstThumbprint, "RunCommand exported public cert only");

    // Collision does not overwrite existing file
    Reject(() =>
    {
        using var stdout = new StringWriter();
        DevCertProgram.RunCommand("setup", null, firstCer, backend, stdout, now);
    }, "RunCommand refuses to overwrite existing .cer");
    Check(File.ReadAllBytes(firstCer).SequenceEqual(exportedBytes), "existing .cer unchanged on collision");

    // Status without expiry warning
    using (var stdout = new StringWriter())
    {
        var code = DevCertProgram.RunCommand("status", firstThumbprint, null, backend, stdout, now);
        var text = stdout.ToString();
        Check(code == 0 && text.Contains(firstThumbprint, StringComparison.Ordinal) &&
              !text.Contains("Warning:", StringComparison.Ordinal), "RunCommand status prints thumbprint without early warning");
    }

    // Status with <=30 day expiry warning
    using (var stdout = new StringWriter())
    {
        var nearExpiryNow = new DateTimeOffset(backend.Stored[0].NotAfter.ToUniversalTime(), TimeSpan.Zero).AddDays(-10);
        var code = DevCertProgram.RunCommand("status", firstThumbprint, null, backend, stdout, nearExpiryNow);
        Check(code == 0 && stdout.ToString().Contains("Warning: certificate expires within 30 days.", StringComparison.Ordinal),
            "RunCommand status warns within 30 days");
    }

    // Renew retains old cert and adds new cert
    var secondCer = Path.Join(tempDir, "second.cer");
    using (var stdout = new StringWriter())
    {
        var code = DevCertProgram.RunCommand("renew", firstThumbprint, secondCer, backend, stdout, now);
        Check(code == 0 && backend.Stored.Count == 2 && backend.Stored[0].Thumbprint != backend.Stored[1].Thumbprint,
            "RunCommand renew retains old cert and creates new cert");
    }

    // Rollback deletes newly created key when AddCertificate fails
    backend.FailOnAdd = true;
    var failedCer = Path.Join(tempDir, "failed.cer");
    Reject(() =>
    {
        using var stdout = new StringWriter();
        DevCertProgram.RunCommand("setup", null, failedCer, backend, stdout, now);
    }, "RunCommand propagates store failure");
    Check(backend.DeletedKeys == 1, "RunCommand deletes key on failure rollback");
}
finally
{
    if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
}

await GraphKeyRegistrationTests.RunAsync(Check);

var helpProcess = Invoke("--help");
Check(helpProcess.ExitCode == 0 && helpProcess.Output.Contains("FamilyTree developer signing certificate", StringComparison.Ordinal),
    "process --help exits 0");

var graphDryRunProcess = Invoke("graph-register", "--bad-flag");
Check(graphDryRunProcess.ExitCode == 2 && graphDryRunProcess.Error.Contains("graph-register", StringComparison.Ordinal),
    "process graph-register invalid flag exits 2");

var procTempDir = Path.Join(Path.GetTempPath(), "FamilyTree.DevCert.Proc-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(procTempDir);
try
{
    var procCer = Path.Join(procTempDir, "proc.cer");
    File.WriteAllBytes(procCer, valid.Export(X509ContentType.Cert));
    var tid = Guid.NewGuid().ToString("D");
    var aid = Guid.NewGuid().ToString("D");
    var oid = Guid.NewGuid().ToString("D");
    var offlineProc = Invoke("graph-register", "--tenant-id", tid, "--app-id", aid, "--object-id", oid, "--cer", procCer);
    Check(offlineProc.ExitCode == 0 && offlineProc.Output.Contains("DRY RUN (offline)", StringComparison.Ordinal),
        "process graph-register offline dry-run exits 0");
    var applyRedirectedProc = Invoke("graph-register", "--tenant-id", tid, "--app-id", aid, "--object-id", oid, "--cer", procCer, "--apply");
    Check(applyRedirectedProc.ExitCode == 1 && applyRedirectedProc.Error.Contains("Manual fallback", StringComparison.Ordinal),
        "process graph-register --apply under redirected console fails closed");
}
finally
{
    if (Directory.Exists(procTempDir)) Directory.Delete(procTempDir, recursive: true);
}

var unsupported = Invoke("status", hash);
if (!OperatingSystem.IsWindows())
{
    Check(unsupported.ExitCode != 0 && unsupported.Error.Contains("requires Windows", StringComparison.Ordinal), "non-Windows fails closed");
    Console.WriteLine("SKIP: Windows CNG/store persistence and rotation integration tests (Windows required).");
}
else
{
    Check(unsupported.ExitCode == 1 && unsupported.Error.Contains("No exception details are logged", StringComparison.Ordinal),
        "Windows missing thumbprint fails closed without exception details");
    var outputDirectory = Environment.GetEnvironmentVariable("FAMILYTREE_DEVCERT_TEST_OUTPUT_DIR");
    if (string.IsNullOrWhiteSpace(outputDirectory) || !Path.IsPathFullyQualified(outputDirectory) || !Directory.Exists(outputDirectory))
    {
        Console.WriteLine("SKIP: Set FAMILYTREE_DEVCERT_TEST_OUTPUT_DIR to an existing absolute output directory outside the repository to run Windows integration tests.");
    }
    else
    {
        RunWindowsTests(Check, outputDirectory);
    }
}
return failures == 0 ? 0 : 1;

static (int ExitCode, string Output, string Error) Invoke(params string[] args)
{
    var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
    start.ArgumentList.Add(typeof(CertificatePolicy).Assembly.Location);
    foreach (var arg in args) start.ArgumentList.Add(arg);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start test process.");
    var stdout = process.StandardOutput.ReadToEnd();
    var stderr = process.StandardError.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, stdout, stderr);
}

[SupportedOSPlatform("windows")]
static void RunWindowsTests(Action<bool, string> check, string directory)
{
    var created = new List<string>();
    var createdFiles = new List<string>();
    try
    {
        var firstPath = Path.Join(directory, "FamilyTree.DevCert.Tests-" + Guid.NewGuid().ToString("N") + ".cer");
        var first = Invoke("setup", firstPath);
        check(first.ExitCode == 0, "Windows setup succeeds");
        if (first.ExitCode != 0) return;
        createdFiles.Add(firstPath);
        var firstHash = ExtractThumbprint(first.Output);
        created.Add(firstHash);
        var status = Invoke("status", firstHash);
        check(status.ExitCode == 0, "persisted key signs after setup process exits");
        var bytes = File.ReadAllBytes(firstPath);
        using var publicCert = X509CertificateLoader.LoadCertificate(bytes);
        check(!publicCert.HasPrivateKey && publicCert.Thumbprint == firstHash, "export is public certificate only");
        var collision = Invoke("setup", firstPath);
        check(collision.ExitCode != 0 && File.ReadAllBytes(firstPath).SequenceEqual(bytes), "existing file is not overwritten");
        var secondPath = Path.Join(directory, "FamilyTree.DevCert.Tests-" + Guid.NewGuid().ToString("N") + ".cer");
        var renewed = Invoke("renew", firstHash, secondPath);
        check(renewed.ExitCode == 0, "renew succeeds");
        if (renewed.ExitCode != 0) return;
        createdFiles.Add(secondPath);
        var secondHash = ExtractThumbprint(renewed.Output);
        created.Add(secondHash);
        check(firstHash != secondHash && Invoke("status", firstHash).ExitCode == 0 &&
              Invoke("status", secondHash).ExitCode == 0, "renew retains old key and creates new persisted key");
        CheckRejectedKey(check, CngExportPolicies.AllowExport, "FamilyTree.DevCert." + Guid.NewGuid().ToString("N"),
            "exportable key rejected");
        CheckRejectedKey(check, CngExportPolicies.None, "Unrelated." + Guid.NewGuid().ToString("N"),
            "non-dedicated key rejected");
    }
    finally
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
        using var owned = new OwnedCertificates(store.Certificates);
        foreach (var cert in owned.Certificates)
        {
            if (!created.Contains(cert.Thumbprint, StringComparer.OrdinalIgnoreCase)) continue;
            using var rsa = cert.GetRSAPrivateKey() as RSACng;
            store.Remove(cert);
            rsa?.Key.Delete();
        }
        foreach (var file in createdFiles) File.Delete(file);
    }
}

[SupportedOSPlatform("windows")]
static void CheckRejectedKey(Action<bool, string> check, CngExportPolicies policy, string name, string test)
{
    using var key = CngKey.Create(CngAlgorithm.Rsa, name, new CngKeyCreationParameters
    {
        Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
        ExportPolicy = policy,
        KeyUsage = CngKeyUsages.Signing,
        Parameters = { new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None) }
    });
    try
    {
        using var rsa = new RSACng(key);
        var now = DateTimeOffset.UtcNow;
        using var cert = CertificatePolicy.CreateRequest(rsa).CreateSelfSigned(now.AddMinutes(-1), now.AddDays(1));
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
        store.Add(cert);
        try { check(Invoke("status", cert.Thumbprint).ExitCode != 0, test); }
        finally { store.Remove(cert); }
    }
    finally { key.Delete(); }
}

static string ExtractThumbprint(string output) =>
    output.Split('\n').Single(line => line.StartsWith("Thumbprint: ", StringComparison.Ordinal))[12..].Trim();

sealed class FakeCertificateBackend : ICertificateBackend
{
    public List<X509Certificate2> Stored { get; } = [];
    public bool FailOnAdd { get; set; }
    public int DeletedKeys { get; private set; }

    public X509Certificate2Collection GetCertificates()
    {
        var collection = new X509Certificate2Collection();
        foreach (var pfx in Stored.Select(cert => cert.Export(X509ContentType.Pfx)))
            collection.Add(X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable));
        return collection;
    }

    public void ValidateCertificate(X509Certificate2 cert, DateTimeOffset now) =>
        CertificatePolicy.ValidateCertificate(cert, now);

    public ISigningKey CreateSigningKey() => new FakeSigningKey(() => DeletedKeys++);

    public void AddCertificate(X509Certificate2 cert)
    {
        if (FailOnAdd) throw new CryptographicException("fictional-store-error");
        var pfx = cert.Export(X509ContentType.Pfx);
        Stored.Add(X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable));
    }

    public void Dispose()
    {
        foreach (var cert in Stored) cert.Dispose();
        Stored.Clear();
    }

    private sealed class FakeSigningKey(Action onDelete) : ISigningKey
    {
        public RSA CreateRsa() => RSA.Create(2048);
        public void Delete() => onDelete();
        public void Dispose() { }
    }
}
