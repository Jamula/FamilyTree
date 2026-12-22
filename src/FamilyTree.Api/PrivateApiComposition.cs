using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using FamilyTree.Domain;
using FamilyTree.Persistence;
using FamilyTree.ServiceDefaults;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;

namespace FamilyTree.Api;

internal static class PrivateApiComposition
{
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static bool Configure(WebApplicationBuilder builder,
        IReadOnlyList<InteractiveOidc.Provider> providers)
    {
        builder.Services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-TOKEN";
            options.Cookie.Name = "__Host-FamilyTreeAntiforgery";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = "/";
        });

        if (!string.Equals(builder.Configuration["FAMILYTREE_PRIVATE_API_ENABLED"],
                "true", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton<VerifiedFamilyMembership>(_ =>
                throw new InvalidOperationException("The private API is disabled."));
            builder.Services.AddSingleton<SqlitePersonReadService>(_ =>
                throw new InvalidOperationException("The private API is disabled."));
            builder.Services.AddSingleton<PrivateTreeReadService>(_ =>
                throw new InvalidOperationException("The private API is disabled."));
            builder.Services.AddSingleton<SqliteFamilyStore>(_ =>
                throw new InvalidOperationException("The private API is disabled."));
            builder.Services.AddSingleton<SqliteGraphGrantStore>(_ =>
                throw new InvalidOperationException("The private API is disabled."));
            builder.Services.AddSingleton<ProfileClaimService>(_ =>
                throw new InvalidOperationException("The private API is disabled."));
            builder.Services.AddSingleton<PrivateApiBootstrapOwner>(_ =>
                throw new InvalidOperationException("The private API is disabled."));
            builder.Services.AddSingleton<VerifiedGedcomActorContext>(_ =>
                throw new InvalidOperationException("The private API is disabled."));
            builder.Services.AddSingleton<SqliteReviewedGedcomImportProvider>(_ =>
                throw new InvalidOperationException("The private API is disabled."));
            return false;
        }

        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);
        if (!builder.Environment.IsDevelopment() ||
            !(OperatingSystem.IsLinux() || OperatingSystem.IsWindows()))
            throw new InvalidOperationException(EnvironmentBlocker(
                builder.Environment.IsDevelopment(), OperatingSystem.IsLinux(),
                OperatingSystem.IsWindows()));
        if (providers.Count == 0)
            throw new InvalidOperationException(
                "The private API requires an explicitly configured OIDC provider.");
        var bootstrapOwner = PrivateApiBootstrapOwner.Read(builder.Configuration, providers);
        builder.Services.AddSingleton(bootstrapOwner);

        var configuredDirectory = builder.Configuration["FAMILYTREE_PRIVATE_API_DATA_DIRECTORY"];
        if (string.IsNullOrWhiteSpace(configuredDirectory) ||
            !Path.IsPathFullyQualified(configuredDirectory))
            throw new InvalidOperationException(
                "An absolute private API data directory is required.");
        var dataDirectory = Path.GetFullPath(configuredDirectory);
        EnsurePrivateDirectory(dataDirectory);
        var keyDirectory = ResolvePrivateChildPath(dataDirectory, "data-protection");
        EnsurePrivateDirectory(keyDirectory);
        var certificatePath = ReadCertificatePath(builder.Configuration, dataDirectory);
        var certificatePassword = builder.Configuration[
            "FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE_PASSWORD"];
        if (string.IsNullOrWhiteSpace(certificatePassword))
            throw new InvalidOperationException(
                "A Data Protection certificate password is required.");

        byte[]? encryptionKey = null;
        byte[]? identityKey = null;
        using var resources = new PrivateApiResourceLifetime();
        try
        {
            encryptionKey = ReadKey(builder.Configuration["FAMILYTREE_PRIVATE_API_ENCRYPTION_KEY"]);
            identityKey = ReadKey(builder.Configuration["FAMILYTREE_PRIVATE_API_IDENTITY_KEY"]);
            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath,
                certificatePassword, X509KeyStorageFlags.EphemeralKeySet);
            using (var privateKey = certificate.GetRSAPrivateKey())
                if (privateKey is null || privateKey.KeySize < 2048 ||
                    DateTimeOffset.UtcNow < certificate.NotBefore ||
                    DateTimeOffset.UtcNow > certificate.NotAfter)
                    throw new InvalidOperationException(
                        "A current RSA Data Protection certificate is required.");

            var databasePath = ResolvePrivateChildPath(dataDirectory, "familytree.sqlite");
            EnsureNoReparsePointAncestors(databasePath);
            if (OperatingSystem.IsWindows())
            {
                if (!File.Exists(databasePath))
                    using (new FileStream(databasePath, FileMode.CreateNew,
                               FileAccess.ReadWrite, FileShare.None)) { }
                SetPrivateWindowsFilePermissions(databasePath);
            }
            var familyStore = resources.Track(
                new SqliteFamilyStore(databasePath, encryptionKey));
            var grantStore = new SqliteGraphGrantStore(databasePath);
            var registry = resources.Track(
                new SqlitePrincipalRegistry(databasePath, identityKey));
            var readSource = resources.Track(
                new SqliteTreeReadSource(databasePath, encryptionKey));
            var gedcomActorContext = new VerifiedGedcomActorContext();
            var gedcomImportProvider = resources.Track(
                new SqliteReviewedGedcomImportProvider(
                    databasePath, encryptionKey, () => gedcomActorContext.Current));
            var isLinux = OperatingSystem.IsLinux();
            var isWindows = OperatingSystem.IsWindows();
            if (isLinux)
                File.SetUnixFileMode(databasePath, PrivateFileMode);
            if (isWindows) SetPrivateWindowsFilePermissions(databasePath);
            if (!isLinux && !isWindows)
                throw new InvalidOperationException("Unsupported private API storage platform.");
            builder.Services.AddSingleton<SqliteFamilyStore>(_ => familyStore);
            builder.Services.AddSingleton(grantStore);
            builder.Services.AddSingleton<SqlitePrincipalRegistry>(_ => registry);
            builder.Services.AddSingleton<SqliteTreeReadSource>(_ => readSource);
            builder.Services.AddSingleton<SqlitePersonReadService>();
            builder.Services.AddSingleton<PrivateTreeReadService>(_ =>
                new PrivateTreeReadService(readSource));
            builder.Services.AddSingleton(new VerifiedFamilyMembership(
                registry, familyStore, providers));
            builder.Services.AddSingleton<ProfileClaimService>();
            builder.Services.AddSingleton(gedcomActorContext);
            builder.Services.AddSingleton<SqliteReviewedGedcomImportProvider>(_ => gedcomImportProvider);

            var dataProtectionCertificate = resources.Track(
                new X509Certificate2(certificate));
            builder.Services.AddSingleton<X509Certificate2>(_ => dataProtectionCertificate);
            builder.Services.AddDataProtection()
                .SetApplicationName("FamilyTree.Api.Private.Local")
                .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory))
                .ProtectKeysWithCertificate(dataProtectionCertificate);
            resources.TransferToHost();
            return true;
        }
        finally
        {
            if (encryptionKey is not null)
                CryptographicOperations.ZeroMemory(encryptionKey);
            if (identityKey is not null)
                CryptographicOperations.ZeroMemory(identityKey);
        }
    }

    private sealed class PrivateApiResourceLifetime : IDisposable
    {
        private readonly List<IDisposable> _resources = [];
        private bool _transferred;

        internal T Track<T>(T resource) where T : IDisposable
        {
            _resources.Add(resource);
            return resource;
        }

        internal void TransferToHost() => _transferred = true;

        public void Dispose()
        {
            if (_transferred) return;
            for (var index = _resources.Count - 1; index >= 0; index--)
                _resources[index].Dispose();
        }
    }

    internal static string EnvironmentBlocker(bool isDevelopment, bool isLinux,
        bool isWindows = false) =>
        isDevelopment && (isLinux || isWindows)
            ? string.Empty
            : "The private API requires local Development on Linux or Windows.";

    internal static string ResolvePrivateChildPath(string parent, string child)
    {
        if (string.IsNullOrWhiteSpace(parent) || !Path.IsPathFullyQualified(parent) ||
            string.IsNullOrWhiteSpace(child) || Path.IsPathRooted(child))
            throw new ArgumentException("A private child path is required.");

        var normalizedParent = Path.GetFullPath(parent);
        var fullPath = Path.GetFullPath(Path.Join(normalizedParent, child));
        var relativePath = Path.GetRelativePath(normalizedParent, fullPath);
        if (relativePath == "." || relativePath == ".." ||
            relativePath.StartsWith(".." + Path.DirectorySeparatorChar,
                StringComparison.Ordinal) ||
            Path.IsPathFullyQualified(relativePath))
            throw new ArgumentException("The private path must remain below its configured directory.");
        return fullPath;
    }

    private static byte[] ReadKey(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded))
            throw new InvalidOperationException("Private API key configuration is incomplete.");
        byte[] key;
        try { key = Convert.FromBase64String(encoded); }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("Private API key configuration is invalid.", exception);
        }
        if (key.Length == 32)
            return key;
        CryptographicOperations.ZeroMemory(key);
        throw new InvalidOperationException("Private API keys must contain 256 bits.");
    }

    internal static void EnsurePrivateDirectory(string path)
    {
        var isLinux = OperatingSystem.IsLinux();
        var isWindows = OperatingSystem.IsWindows();
        if (isLinux) EnsurePrivateLinuxDirectory(path);
        if (isWindows) EnsurePrivateWindowsDirectory(path);
        if (!isLinux && !isWindows)
            throw new InvalidOperationException("Unsupported private API storage platform.");
    }

    [SupportedOSPlatform("linux")]
    private static void EnsurePrivateLinuxDirectory(string path)
    {
        EnsureNoReparsePointAncestors(path);
        Directory.CreateDirectory(path, PrivateDirectoryMode);
        EnsureNoReparsePointAncestors(path);
        var mode = File.GetUnixFileMode(path);
        if ((mode & PrivateDirectoryMode) != PrivateDirectoryMode ||
            (mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                     UnixFileMode.GroupExecute | UnixFileMode.OtherRead |
                     UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new InvalidOperationException(
                "Private API directories must be accessible only to the current user.");
    }

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsDirectory(string path)
    {
        EnsureNoReparsePointAncestors(path);
        var security = CreatePrivateWindowsDirectorySecurity();
        var directory = new DirectoryInfo(path);
        directory.Create(security);
        directory.SetAccessControl(security);
        EnsureNoReparsePointAncestors(path);
        VerifyPrivateWindowsAccess(directory.GetAccessControl(
            AccessControlSections.Access | AccessControlSections.Owner));
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity CreatePrivateWindowsDirectorySecurity()
    {
        var sid = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("The current Windows user SID is unavailable.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(sid);
        security.AddAccessRule(new FileSystemAccessRule(sid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    internal static void SetPrivateWindowsFilePermissions(string path)
    {
        var sid = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("The current Windows user SID is unavailable.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(sid);
        security.AddAccessRule(new FileSystemAccessRule(sid,
            FileSystemRights.FullControl, AccessControlType.Allow));
        var file = new FileInfo(path);
        file.SetAccessControl(security);
        VerifyPrivateWindowsAccess(file.GetAccessControl(
            AccessControlSections.Access | AccessControlSections.Owner));
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyPrivateWindowsAccess(FileSystemSecurity security)
    {
        var sid = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("The current Windows user SID is unavailable.");
        var rules = security.GetAccessRules(includeExplicit: true,
                includeInherited: true, targetType: typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToArray();
        if (!security.AreAccessRulesProtected ||
            !sid.Equals(security.GetOwner(typeof(SecurityIdentifier))) ||
            rules.Length == 0 ||
            rules.Any(rule => !sid.Equals(rule.IdentityReference) ||
                              rule.AccessControlType != AccessControlType.Allow))
            throw new InvalidOperationException(
                "Private API storage must grant access only to the current Windows user.");
    }

    internal static void EnsureNoReparsePointAncestors(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("An absolute storage path is required.", nameof(path));

        var fullPath = Path.GetFullPath(path);
        var current = Path.GetPathRoot(fullPath)!;
        foreach (var segment in fullPath[current.Length..]
                     .Split(Path.DirectorySeparatorChar,
                         StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Join(current, segment);
            if (TryGetAttributes(current, out var attributes) &&
                (attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException(
                    "Private API storage cannot use symbolic links or reparse points.");
        }
    }

    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            attributes = default;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    private static string ReadCertificatePath(IConfiguration configuration,
        string dataDirectory)
    {
        var configuredPath = configuration[
            "FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE"];
        if (string.IsNullOrWhiteSpace(configuredPath) ||
            !Path.IsPathFullyQualified(configuredPath))
            throw new InvalidOperationException(
                "An absolute Data Protection certificate path is required.");
        var fullPath = Path.GetFullPath(configuredPath);
        var relativePath = Path.GetRelativePath(dataDirectory, fullPath);
        EnsureNoReparsePointAncestors(fullPath);
        if (relativePath == "." || relativePath == ".." ||
            relativePath.StartsWith(".." + Path.DirectorySeparatorChar,
                StringComparison.Ordinal) ||
            Path.IsPathFullyQualified(relativePath) || !File.Exists(fullPath) ||
            (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException(
                "The Data Protection certificate must be a regular file in private storage.");
        if (OperatingSystem.IsLinux())
        {
            var mode = File.GetUnixFileMode(fullPath);
            if ((mode & UnixFileMode.UserRead) == 0 ||
                (mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                         UnixFileMode.GroupExecute | UnixFileMode.OtherRead |
                         UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                throw new InvalidOperationException(
                    "The Data Protection certificate must be readable only by the current user.");
        }
        if (OperatingSystem.IsWindows()) SetPrivateWindowsFilePermissions(fullPath);
        return fullPath;
    }
}

internal sealed record PrivateApiBootstrapOwner(
    bool IsConfigured, string Provider, string Issuer, string Subject)
{
    internal static PrivateApiBootstrapOwner Read(IConfiguration configuration,
        IReadOnlyList<InteractiveOidc.Provider> providers)
    {
        var provider = configuration["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER"];
        var issuer = configuration["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER"];
        var subject = configuration["FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT"];
        var configuredValues = new[] { provider, issuer, subject };
        if (configuredValues.All(string.IsNullOrWhiteSpace))
            return new(false, string.Empty, string.Empty, string.Empty);
        if (configuredValues.Any(string.IsNullOrWhiteSpace) ||
            subject!.Length > 256 || subject.Any(char.IsControl) ||
            subject != subject.Trim() ||
            !providers.Any(candidate =>
                string.Equals(candidate.Name, provider, StringComparison.Ordinal) &&
                string.Equals(candidate.Authority, issuer, StringComparison.Ordinal)))
            throw new InvalidOperationException(
                "Private API bootstrap owner must match a configured OIDC provider and subject.");
        return new(true, provider!, issuer!, subject);
    }

    internal bool Authorizes((string Provider, string Issuer, string Subject) identity) =>
        IsConfigured &&
        string.Equals(identity.Provider, Provider, StringComparison.Ordinal) &&
        string.Equals(identity.Issuer, Issuer, StringComparison.Ordinal) &&
        string.Equals(identity.Subject, Subject, StringComparison.Ordinal);
}

internal static class PrivateApiEndpoints
{
    private const int MaxJsonBodyBytes = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 8
    };

    internal sealed record InvitationRequest(Guid IntendedPrincipalId);
    internal sealed record ReviewDecisionRequest(bool? Approve);
    internal sealed record PersonVisibilityRequest(Guid RecipientPrincipalId, bool DisplayName = true);
    internal const string FamilyBranchPath =
        "/api/v1/families/{familyId:guid}/branches/{branchId:guid}";

    internal static void MapPrivateApiEndpoints(this WebApplication app,
        IReadOnlyList<InteractiveOidc.Provider> providers)
    {
        app.MapGet("/api/v1/csrf", async (HttpContext context,
            IAntiforgery antiforgery) =>
        {
            var timer = Stopwatch.StartNew();
            using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.Authorization);
            if (!await VerifiedOidcSession.ReadAsync(context, providers))
            {
                RecordBoundedWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Denied,
                    timer.Elapsed, activity);
                return Results.StatusCode(StatusCodes.Status404NotFound);
            }
            var tokens = antiforgery.GetAndStoreTokens(context);
            context.Response.Headers.CacheControl = "no-store";
            RecordBoundedWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Allowed,
                timer.Elapsed, activity);
            return Results.Ok(new { requestToken = tokens.RequestToken });
        }).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet("/api/v1/me", async (HttpContext context,
            VerifiedFamilyMembership membership) =>
            await ExecuteReadAsync(context, providers, membership, principalId =>
                Task.FromResult<IResult>(Results.Ok(new { principalId }))))
            .WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet("/api/v1/families", async (HttpContext context,
            VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
            await ExecuteReadAsync(context, providers, membership, principalId =>
                Task.FromResult<IResult>(Results.Ok(families.ListActiveFamilyIds(principalId)))))
            .WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet("/api/v1/families/{familyId:guid}/branches",
            async (Guid familyId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
                await ExecuteReadAsync(context, providers, membership, principalId =>
                    Task.FromResult<IResult>(Results.Ok(
                        families.ListGrantedBranchIds(familyId, principalId)))))
            .WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet("/api/v1/families/{familyId:guid}/members",
            async (Guid familyId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
                await ExecuteReadAsync(context, providers, membership, principalId =>
                    Task.FromResult<IResult>(Results.Ok(
                        families.ListMembersForAdministrator(familyId, principalId)))))
            .WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{FamilyBranchPath}/people/{{personId:guid}}",
            async (Guid familyId, Guid branchId, Guid personId, HttpContext context,
                VerifiedFamilyMembership membership, SqlitePersonReadService people) =>
                await ExecuteReadAsync(context, providers, membership, async principalId =>
                {
                    var person = await people.GetAsync(principalId, familyId, branchId, personId,
                        context.RequestAborted);
                    return person is null ? Results.StatusCode(StatusCodes.Status404NotFound) :
                        Results.Ok(person);
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{FamilyBranchPath}/search",
            async (Guid familyId, Guid branchId, HttpContext context,
                VerifiedFamilyMembership membership, SqlitePersonReadService people) =>
                await ExecuteReadAsync(context, providers, membership, async principalId =>
                    Results.Ok(await people.SearchAsync(principalId, familyId, branchId,
                        context.Request.Query["q"], context.RequestAborted))))
            .WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapGet($"{FamilyBranchPath}/tree/{{centerId:guid}}",
            async (Guid familyId, Guid branchId, Guid centerId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteFamilyStore families) =>
            {
                var viewer = await GetRegisteredViewerAsync(context, providers, membership);
                if (viewer is null)
                    return Results.StatusCode(StatusCodes.Status404NotFound);
                var timer = Stopwatch.StartNew();
                using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.GraphTraversal);
                if (!TryReadTreeOptions(context, out var options))
                {
                    RecordBoundedWorkflow(FamilyWorkload.GraphTraversal, FamilyOutcome.Denied,
                        timer.Elapsed, activity);
                    return Results.StatusCode(StatusCodes.Status404NotFound);
                }
                try
                {
                    var trees = new PrivateTreeReadService(
                        new SingleTransactionTreeReadSource(families, options));
                    var tree = await trees.GetAsync(viewer.Value, familyId, branchId, centerId,
                        options, context.RequestAborted);
                    var outcome = tree is null ? FamilyOutcome.Denied : FamilyOutcome.Allowed;
                    RecordBoundedWorkflow(FamilyWorkload.GraphTraversal, outcome, timer.Elapsed, activity);
                    return tree is null ? Results.StatusCode(StatusCodes.Status404NotFound) :
                        Results.Ok(tree);
                }
                catch (Exception exception) when (exception is not
                    (OutOfMemoryException or AccessViolationException))
                {
                    var outcome = exception is UnauthorizedAccessException or InvalidOperationException
                        or ArgumentException or InvalidDataException
                        ? FamilyOutcome.Denied
                        : FamilyOutcome.Failed;
                    RecordBoundedWorkflow(FamilyWorkload.GraphTraversal, outcome, timer.Elapsed, activity);
                    throw;
                }
            }).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost($"{FamilyBranchPath}/people/{{personId:guid}}/visibility",
            async (Guid familyId, Guid branchId, Guid personId, HttpContext context,
                VerifiedFamilyMembership membership, SqliteGraphGrantStore grants,
                IAntiforgery antiforgery) =>
                await ExecuteRegisteredWriteAsync(context, providers, membership, antiforgery,
                    async principalId =>
                    {
                        var timer = Stopwatch.StartNew();
                        var request = await TryReadJsonAsync<PersonVisibilityRequest>(context);
                        if (request is null || request.RecipientPrincipalId == Guid.Empty)
                        {
                            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
                            return Results.StatusCode(StatusCodes.Status404NotFound);
                        }
                        try
                        {
                            grants.GrantPerson(familyId, branchId, principalId,
                                request.RecipientPrincipalId, personId);
                            if (request.DisplayName)
                                grants.GrantDisplayName(familyId, branchId, principalId,
                                    request.RecipientPrincipalId, personId);
                            FamilyTelemetry.RecordAuthorizationDecision(true, timer.Elapsed);
                            return Results.NoContent();
                        }
                        catch
                        {
                            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
                            throw;
                        }
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete($"{FamilyBranchPath}/people/{{personId:guid}}/visibility/{{recipientId:guid}}",
            async (Guid familyId, Guid branchId, Guid personId, Guid recipientId,
                HttpContext context, VerifiedFamilyMembership membership,
                SqliteGraphGrantStore grants, IAntiforgery antiforgery) =>
                await ExecuteRegisteredWriteAsync(context, providers, membership, antiforgery,
                    principalId =>
                    {
                        var timer = Stopwatch.StartNew();
                        try
                        {
                            grants.RevokePerson(familyId, branchId, principalId,
                                recipientId, personId);
                            FamilyTelemetry.RecordAuthorizationDecision(true, timer.Elapsed);
                            return Task.FromResult(Results.NoContent());
                        }
                        catch
                        {
                            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
                            throw;
                        }
                    })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/me", async (HttpContext context,
            VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
            await ExecuteWriteAsync(context, providers, antiforgery, async () =>
            {
                var principalId = await membership.RegisterAsync(context);
                return principalId is { } id
                    ? Results.Ok(new { principalId = id })
                    : Results.StatusCode(StatusCodes.Status404NotFound);
            })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/admin/bootstrap", async (HttpContext context,
            VerifiedFamilyMembership membership, SqliteFamilyStore families,
            PrivateApiBootstrapOwner bootstrapOwner, IAntiforgery antiforgery) =>
            await ExecuteWriteAsync(context, providers, antiforgery, async () =>
            {
                var identity = await VerifiedOidcSession.ReadBindingAsync(context, providers);
                if (identity is not { } verifiedIdentity ||
                    !bootstrapOwner.Authorizes(verifiedIdentity))
                    return Results.StatusCode(StatusCodes.Status404NotFound);
                var administratorId = await membership.RegisterAsync(context);
                if (administratorId is not { } principalId)
                    return Results.StatusCode(StatusCodes.Status404NotFound);
                var familyId = families.CreateFamilyForBootstrapOwner(principalId);
                return Results.Ok(new { familyId });
            })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/families/{familyId:guid}/invitations",
            async (Guid familyId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    var request = await TryReadJsonAsync<InvitationRequest>(context);
                    if (request is null)
                        return Results.StatusCode(StatusCodes.Status404NotFound);
                    var invitationId = await membership.IssueInvitationAsync(context,
                        familyId, request.IntendedPrincipalId,
                        DateTimeOffset.UtcNow.AddDays(7));
                    return Results.Ok(new { invitationId });
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/families/{familyId:guid}/invitations/{invitationId:guid}/accept",
            async (Guid familyId, Guid invitationId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    await membership.AcceptInvitationAsync(context, familyId, invitationId);
                    return Results.NoContent();
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/families/{familyId:guid}/invitations/{invitationId:guid}/decline",
            async (Guid familyId, Guid invitationId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    await membership.DeclineInvitationAsync(context, familyId, invitationId);
                    return Results.NoContent();
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/families/{familyId:guid}/members/{memberId:guid}/approve",
            async (Guid familyId, Guid memberId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    await membership.ApproveMemberAsync(context, familyId, memberId);
                    return Results.NoContent();
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/families/{familyId:guid}/members/{memberId:guid}/promote",
            async (Guid familyId, Guid memberId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    await membership.PromoteAdministratorAsync(context, familyId, memberId);
                    return Results.NoContent();
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/families/{familyId:guid}/members/{memberId:guid}/decline",
            async (Guid familyId, Guid memberId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    await membership.DeclineMemberAsync(context, familyId, memberId);
                    return Results.NoContent();
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/families/{familyId:guid}/members/{memberId:guid}/pause",
            async (Guid familyId, Guid memberId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    await membership.PauseMemberAsync(context, familyId, memberId);
                    return Results.NoContent();
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/families/{familyId:guid}/members/{memberId:guid}/resume",
            async (Guid familyId, Guid memberId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    await membership.ResumeMemberAsync(context, familyId, memberId);
                    return Results.NoContent();
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPost("/api/v1/families/{familyId:guid}/members/{memberId:guid}/leave",
            async (Guid familyId, Guid memberId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    await membership.LeaveMemberAsync(context, familyId, memberId);
                    return Results.NoContent();
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapDelete("/api/v1/families/{familyId:guid}/members/{memberId:guid}",
            async (Guid familyId, Guid memberId, HttpContext context,
                VerifiedFamilyMembership membership, IAntiforgery antiforgery) =>
                await ExecuteWriteAsync(context, providers, antiforgery, async () =>
                {
                    await membership.RevokeMemberAsync(context, familyId, memberId);
                    return Results.NoContent();
                })).WithMetadata(PrivateApiBoundary.EnabledPrivateEndpoint.Instance);

        app.MapPrivateApiMutationEndpoints(providers);
        app.MapPrivateApiProfileClaimEndpoints(providers);
        app.MapPrivateApiGedcomEndpoints(providers);
    }

    internal static async Task<IResult> ExecuteReadAsync(HttpContext context,
        IReadOnlyList<InteractiveOidc.Provider> providers,
        VerifiedFamilyMembership membership,
        Func<Guid, Task<IResult>> operation)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.Authorization);
        var viewer = await GetRegisteredViewerAsync(context, providers, membership);
        if (viewer is null)
        {
            RecordBoundedWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Denied,
                timer.Elapsed, activity);
            return Results.StatusCode(StatusCodes.Status404NotFound);
        }
        try
        {
            var result = await operation(viewer.Value);
            RecordBoundedWorkflow(FamilyWorkload.Authorization,
                OutcomeForStatus(StatusCodeOf(result)), timer.Elapsed, activity);
            return result;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or
                                           InvalidOperationException or ArgumentException or
                                           InvalidDataException)
        {
            RecordBoundedWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Denied,
                timer.Elapsed, activity);
            return Results.StatusCode(StatusCodes.Status404NotFound);
        }
        catch (Exception exception) when (exception is not
            (OutOfMemoryException or AccessViolationException))
        {
            RecordBoundedWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Failed,
                timer.Elapsed, activity);
            throw;
        }
    }

    internal static async Task<IResult> ExecuteWriteAsync(HttpContext context,
        IReadOnlyList<InteractiveOidc.Provider> providers, IAntiforgery antiforgery,
        Func<Task<IResult>> operation)
    {
        var timer = Stopwatch.StartNew();
        using var activity = FamilyTelemetry.StartWorkflow(FamilyWorkload.Authorization);
        if (!await VerifiedOidcSession.ReadAsync(context, providers) ||
            !HasSameOrigin(context))
        {
            RecordBoundedWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Denied,
                timer.Elapsed, activity);
            return Results.StatusCode(StatusCodes.Status404NotFound);
        }

        try
        {
            await antiforgery.ValidateRequestAsync(context);
            var result = await operation();
            RecordBoundedWorkflow(FamilyWorkload.Authorization,
                OutcomeForStatus(StatusCodeOf(result)), timer.Elapsed, activity);
            return result;
        }
        catch (AntiforgeryValidationException)
        {
            RecordBoundedWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Denied,
                timer.Elapsed, activity);
            return Results.StatusCode(StatusCodes.Status404NotFound);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or
                                           InvalidOperationException or ArgumentException or
                                           InvalidDataException)
        {
            RecordBoundedWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Denied,
                timer.Elapsed, activity);
            return Results.StatusCode(StatusCodes.Status404NotFound);
        }
        catch (Exception exception) when (exception is not
            (OutOfMemoryException or AccessViolationException))
        {
            RecordBoundedWorkflow(FamilyWorkload.Authorization, FamilyOutcome.Failed,
                timer.Elapsed, activity);
            throw;
        }
    }

    internal static int StatusCodeOf(IResult result) =>
        result is IStatusCodeHttpResult coded && coded.StatusCode is int status
            ? status
            : StatusCodes.Status200OK;

    internal static FamilyOutcome OutcomeForStatus(int statusCode) =>
        statusCode is >= 200 and < 400 ? FamilyOutcome.Allowed :
        statusCode is >= 400 and < 500 ? FamilyOutcome.Denied :
        FamilyOutcome.Failed;

    internal static void RecordBoundedWorkflow(FamilyWorkload workload, FamilyOutcome outcome,
        TimeSpan elapsed, Activity? activity = null)
    {
        FamilyTelemetry.CompleteWorkflowSpan(activity, outcome);
        FamilyTelemetry.RecordWorkflow(workload, outcome, elapsed);
    }

    internal static async Task<IResult> ExecuteRegisteredWriteAsync(HttpContext context,
        IReadOnlyList<InteractiveOidc.Provider> providers,
        VerifiedFamilyMembership membership, IAntiforgery antiforgery,
        Func<Guid, Task<IResult>> operation) =>
        await ExecuteWriteAsync(context, providers, antiforgery, async () =>
        {
            var principalId = await membership.FindRegisteredPrincipalAsync(context);
            return principalId is { } id
                ? await operation(id)
                : Results.StatusCode(StatusCodes.Status404NotFound);
        });

    internal static async Task<T?> TryReadJsonAsync<T>(HttpContext context) where T : class
    {
        if (context.Request.ContentLength is > MaxJsonBodyBytes)
            return null;
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
        {
            if (buffer.Length + read > MaxJsonBodyBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(
                buffer.GetBuffer().AsSpan(0, (int)buffer.Length), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool TryReadOptionalGuidQuery(HttpContext context, string name, out Guid? value)
    {
        value = null;
        if (!context.Request.Query.TryGetValue(name, out var values))
            return true;
        if (values.Count != 1 || !Guid.TryParseExact(values[0], "D", out var parsed) ||
            parsed == Guid.Empty)
            return false;
        value = parsed;
        return true;
    }

    internal static bool TryParseEnumName<TEnum>(string? raw, out TEnum value)
        where TEnum : struct, Enum
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(ch => !char.IsAsciiLetter(ch)))
            return false;
        return Enum.TryParse(raw, ignoreCase: true, out value) && Enum.IsDefined(value);
    }

    internal static bool TryReadTreeOptions(HttpContext context, out TreeOptions options)
    {
        var defaults = new TreeOptions();
        options = defaults;
        if (!TryReadBoundedIntQuery(context, "above", 0, 8, defaults.GenerationsAbove, out var above) ||
            !TryReadBoundedIntQuery(context, "below", 0, 8, defaults.GenerationsBelow, out var below) ||
            !TryReadBoolQuery(context, "spouses", defaults.Spouses, out var spouses) ||
            !TryReadBoolQuery(context, "siblings", defaults.SiblingBranches, out var siblings) ||
            !TryReadBoolQuery(context, "social", defaults.SocialConnections, out var social))
            return false;

        options = new TreeOptions(above, below, spouses, siblings, social).Validate();
        return true;
    }

    private static bool TryReadBoundedIntQuery(HttpContext context, string name,
        int min, int max, int defaultValue, out int value)
    {
        value = defaultValue;
        if (!context.Request.Query.TryGetValue(name, out var values))
            return true;
        if (values.Count != 1 ||
            !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < min || parsed > max)
            return false;
        value = parsed;
        return true;
    }

    private static bool TryReadBoolQuery(HttpContext context, string name,
        bool defaultValue, out bool value)
    {
        value = defaultValue;
        if (!context.Request.Query.TryGetValue(name, out var values))
            return true;
        if (values.Count != 1 || !bool.TryParse(values[0], out var parsed))
            return false;
        value = parsed;
        return true;
    }

    internal static async Task<Guid?> GetRegisteredViewerAsync(HttpContext context,
        IReadOnlyList<InteractiveOidc.Provider> providers,
        VerifiedFamilyMembership membership)
    {
        var timer = Stopwatch.StartNew();
        if (!await VerifiedOidcSession.ReadAsync(context, providers))
        {
            FamilyTelemetry.RecordAuthorizationDecision(false, timer.Elapsed);
            return null;
        }
        var principalId = await membership.FindRegisteredPrincipalAsync(context);
        FamilyTelemetry.RecordAuthorizationDecision(principalId.HasValue, timer.Elapsed);
        return principalId;
    }

    internal static bool HasSameOrigin(HttpContext context)
    {
        if (!Uri.TryCreate(context.Request.Headers.Origin, UriKind.Absolute, out var origin))
            return false;
        return origin.UserInfo.Length == 0 && origin.AbsolutePath == "/" &&
            origin.Query.Length == 0 && origin.Fragment.Length == 0 &&
            string.Equals(origin.Scheme, context.Request.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(origin.Authority, context.Request.Host.Value,
                StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class SingleTransactionTreeReadSource(
    SqliteFamilyStore familyStore, TreeOptions options) : ITrustedTreeReadSource
{
    public Task<TrustedTreeReadSnapshot?> LoadAsync(Guid viewer, Guid family,
        Guid branch, Guid center, CancellationToken cancellationToken) =>
        Task.FromResult(familyStore.LoadAuthorizedTreeSnapshot(
            viewer, family, branch, center, options, cancellationToken));
}

internal sealed class VerifiedGedcomActorContext
{
    private readonly AsyncLocal<Guid> _current = new();

    internal Guid Current => _current.Value;

    internal IDisposable Enter(Guid verifiedPrincipalId)
    {
        if (verifiedPrincipalId == Guid.Empty)
            throw new UnauthorizedAccessException("Verified principal is required.");
        var prior = _current.Value;
        _current.Value = verifiedPrincipalId;
        return new Scope(this, prior);
    }

    private sealed class Scope(VerifiedGedcomActorContext owner, Guid prior) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._current.Value = prior;
        }
    }
}
