using System.Net;
using System.Net.Http.Headers;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace FamilyTree.DevCert;

internal enum GraphOperation
{
    Register,
    Retire
}

internal sealed record GraphCommandOptions(
    GraphOperation Operation,
    Guid TenantId,
    Guid AppId,
    Guid ObjectId,
    string? CertificatePath,
    string? RetireThumbprint,
    bool Apply,
    bool ConfirmLoginValidated);

internal sealed record ExistingKeyCredential(
    string? KeyId,
    string? Type,
    string? Usage,
    string? DisplayName,
    string? CustomKeyIdentifier,
    string? StartDateTime,
    string? EndDateTime,
    string? Key,
    string? ThumbprintHex,
    DateTimeOffset? ParsedStart,
    DateTimeOffset? ParsedEnd);

/// <summary>
/// Optional, owner-authorized Microsoft Graph application key credential
/// registration and rotation helper. Dry-run by default; live mutations require
/// explicit <c>--apply</c> and a short-lived, unpersisted delegated Graph token.
/// </summary>
internal static class GraphKeyRegistration
{
    internal const string GraphBaseUrl = "https://graph.microsoft.com/v1.0";
    internal const string RequiredDelegatedScope = "Application.ReadWrite.OwnedBy";
    internal static readonly TimeSpan ExpiryWarningWindow = TimeSpan.FromDays(30);

    internal static bool TryParseArgs(string[] args, out GraphCommandOptions? options)
    {
        options = null;
        if (args.Length < 2 || args[0] is not ("graph-register" or "graph-retire"))
            return false;

        var operation = args[0] == "graph-register" ? GraphOperation.Register : GraphOperation.Retire;
        Guid? tenantId = null;
        Guid? appId = null;
        Guid? objectId = null;
        string? cerPath = null;
        string? retireThumbprint = null;
        var seenDryRun = false;
        var seenApply = false;
        var confirmLoginValidated = false;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i];
            switch (flag)
            {
                case "--tenant-id":
                    if (tenantId is not null || !TryReadGuidArg(args, ref i, out var parsedTenant)) return false;
                    tenantId = parsedTenant;
                    break;
                case "--app-id":
                    if (appId is not null || !TryReadGuidArg(args, ref i, out var parsedApp)) return false;
                    appId = parsedApp;
                    break;
                case "--object-id":
                    if (objectId is not null || !TryReadGuidArg(args, ref i, out var parsedObject)) return false;
                    objectId = parsedObject;
                    break;
                case "--cer":
                    if (operation != GraphOperation.Register || cerPath is not null || i + 1 >= args.Length)
                        return false;
                    cerPath = args[++i];
                    if (string.IsNullOrWhiteSpace(cerPath) ||
                        !cerPath.EndsWith(".cer", StringComparison.OrdinalIgnoreCase))
                        return false;
                    break;
                case "--retire-thumbprint":
                    if (operation != GraphOperation.Retire || retireThumbprint is not null || i + 1 >= args.Length)
                        return false;
                    retireThumbprint = args[++i];
                    if (!Program.IsThumbprint(retireThumbprint)) return false;
                    retireThumbprint = retireThumbprint.ToUpperInvariant();
                    break;
                case "--dry-run":
                    if (seenDryRun || seenApply) return false;
                    seenDryRun = true;
                    break;
                case "--apply":
                    if (seenApply || seenDryRun) return false;
                    seenApply = true;
                    break;
                case "--confirm-login-validated":
                    if (operation != GraphOperation.Retire || confirmLoginValidated) return false;
                    confirmLoginValidated = true;
                    break;
                default:
                    return false;
            }
        }

        if (tenantId is null || appId is null || objectId is null)
            return false;

        if (operation == GraphOperation.Register && cerPath is null)
            return false;

        if (operation == GraphOperation.Retire && (retireThumbprint is null || !confirmLoginValidated))
            return false;

        options = new GraphCommandOptions(
            operation,
            tenantId.Value,
            appId.Value,
            objectId.Value,
            cerPath,
            retireThumbprint,
            seenApply,
            confirmLoginValidated);
        return true;
    }

    private static bool TryReadGuidArg(string[] args, ref int index, out Guid value)
    {
        value = Guid.Empty;
        if (index + 1 >= args.Length) return false;
        var raw = args[++index];
        return Guid.TryParseExact(raw, "D", out value) && value != Guid.Empty;
    }

    internal static async Task<int> ExecuteAsync(
        GraphCommandOptions options,
        HttpMessageHandler httpHandler,
        Func<CancellationToken, Task<string?>> readAccessTokenAsync,
        TextWriter stdout,
        TextWriter stderr,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpHandler);
        ArgumentNullException.ThrowIfNull(readAccessTokenAsync);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        byte[]? publicCerBytes = null;
        string? newThumbprint = null;
        string? newCustomKeyId = null;
        DateTimeOffset newNotBefore = default;
        DateTimeOffset newNotAfter = default;

        try
        {
            if (options.Operation == GraphOperation.Register)
            {
                publicCerBytes = await File.ReadAllBytesAsync(options.CertificatePath!, cancellationToken);
                using var cert = X509CertificateLoader.LoadCertificate(publicCerBytes);
                CertificatePolicy.ValidatePublicCertificate(cert, now);
                newThumbprint = cert.Thumbprint.ToUpperInvariant();
                newCustomKeyId = Convert.ToBase64String(cert.GetCertHash(HashAlgorithmName.SHA1));
                newNotBefore = new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero);
                newNotAfter = new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                stdout.WriteLine($"Target public certificate thumbprint: {newThumbprint}");
                stdout.WriteLine($"Target certificate expires (UTC): {newNotAfter:O}");
                if (newNotAfter <= now.Add(ExpiryWarningWindow))
                    stdout.WriteLine("Warning: target certificate expires within 30 days.");
            }

            var accessToken = await readAccessTokenAsync(cancellationToken);
            var hasToken = !string.IsNullOrWhiteSpace(accessToken);
            if (hasToken && accessToken!.Any(char.IsControl))
            {
                stderr.WriteLine("Delegated Graph token contains invalid characters. Tokens are never persisted or logged.");
                return 1;
            }

            if (!hasToken)
            {
                if (options.Apply)
                {
                    stderr.WriteLine("Live --apply requires a short-lived owner-provided delegated Microsoft Graph access token.");
                    WriteManualFallbackInstructions(stderr, options);
                    return 1;
                }

                WriteOfflineDryRunPlan(stdout, options, newThumbprint);
                return 0;
            }

            using var client = new HttpClient(httpHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };

            // Step 1: Verify exact tenant GUID via Microsoft Graph /organization.
            var orgUri = new Uri($"{GraphBaseUrl}/organization?$select=id");
            using (var orgResponse = await SendGraphAsync(client, HttpMethod.Get, orgUri, accessToken!, null, cancellationToken))
            {
                if (!HandleGraphStatus(orgResponse.StatusCode, options, stderr, "tenant verification"))
                    return 1;
                var orgBody = await orgResponse.Content.ReadAsStringAsync(cancellationToken);
                if (!VerifyOrganizationTenant(orgBody, options.TenantId))
                {
                    stderr.WriteLine("Microsoft Graph tenant check failed: authenticated token tenant does not match --tenant-id.");
                    return 1;
                }
            }

            // Step 2: Verify exact application objectId & appId and read existing keyCredentials.
            var appUri = new Uri($"{GraphBaseUrl}/applications/{options.ObjectId:D}?$select=id,appId,displayName,keyCredentials");
            IReadOnlyList<ExistingKeyCredential> existingKeys;
            using (var appResponse = await SendGraphAsync(client, HttpMethod.Get, appUri, accessToken!, null, cancellationToken))
            {
                if (!HandleGraphStatus(appResponse.StatusCode, options, stderr, "application lookup"))
                    return 1;
                var appBody = await appResponse.Content.ReadAsStringAsync(cancellationToken);
                if (!TryParseApplicationKeys(appBody, options.ObjectId, options.AppId, out existingKeys))
                {
                    stderr.WriteLine("Microsoft Graph application check failed: objectId/appId mismatch or malformed keyCredentials.");
                    return 1;
                }
            }

            ReportExistingKeyExpiryWarnings(existingKeys, now, stdout);

            var patchUri = new Uri($"{GraphBaseUrl}/applications/{options.ObjectId:D}");
            string patchJson;
            if (options.Operation == GraphOperation.Register)
            {
                if (existingKeys.Any(k => string.Equals(k.ThumbprintHex, newThumbprint, StringComparison.OrdinalIgnoreCase)))
                {
                    stdout.WriteLine($"Thumbprint {newThumbprint} is already registered on the application. Skipping (idempotent).");
                    return 0;
                }

                patchJson = BuildPatchPayload(
                    existingKeys,
                    newKey: new NewKeyPayload(
                        Convert.ToBase64String(publicCerBytes!),
                        newCustomKeyId!,
                        CertificatePolicy.Subject,
                        newNotBefore,
                        newNotAfter));

                if (!options.Apply)
                {
                    stdout.WriteLine("DRY RUN: No Microsoft Graph changes were applied.");
                    stdout.WriteLine($"Planned request: PATCH {patchUri}");
                    stdout.WriteLine($"Required least-privilege delegated scope: {RequiredDelegatedScope}");
                    stdout.WriteLine($"Preserved existing key credentials: {existingKeys.Count}; adding thumbprint: {newThumbprint}");
                    stdout.WriteLine("Re-run with --apply to execute, or use the manual portal upload fallback below.");
                    WriteManualFallbackInstructions(stdout, options);
                    return 0;
                }

                using var patchContent = new StringContent(patchJson, Encoding.UTF8, "application/json");
                using var patchResponse = await SendGraphAsync(client, HttpMethod.Patch, patchUri, accessToken!, patchContent, cancellationToken);
                if (!HandleGraphStatus(patchResponse.StatusCode, options, stderr, "key registration"))
                    return 1;

                stdout.WriteLine($"Registered public certificate {newThumbprint} while preserving {existingKeys.Count} existing key credential(s).");
                stdout.WriteLine("Rotation guidance: validate Microsoft OIDC sign-in with the new thumbprint before retiring any previous key.");
                stdout.WriteLine("Rollback: keep using the previous thumbprint if sign-in fails, then retire the unused thumbprint explicitly.");
                return 0;
            }
            else
            {
                var target = options.RetireThumbprint!;
                var matching = existingKeys
                    .Where(k => string.Equals(k.ThumbprintHex, target, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (matching.Length == 0)
                {
                    stdout.WriteLine($"Thumbprint {target} is not registered on the application. Nothing to retire (idempotent).");
                    return 0;
                }

                var remaining = existingKeys
                    .Where(k => !string.Equals(k.ThumbprintHex, target, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                var activeRemaining = remaining.Count(k =>
                    k.ParsedEnd is not null && k.ParsedEnd.Value > now &&
                    (k.ParsedStart is null || k.ParsedStart.Value <= now));
                if (activeRemaining == 0)
                {
                    stderr.WriteLine("Refusing to retire the last active key credential. Register and validate a replacement certificate first.");
                    return 1;
                }

                patchJson = BuildPatchPayload(remaining, newKey: null);
                if (!options.Apply)
                {
                    stdout.WriteLine("DRY RUN: No Microsoft Graph changes were applied.");
                    stdout.WriteLine($"Planned request: PATCH {patchUri}");
                    stdout.WriteLine($"Would retire thumbprint {target} while preserving {remaining.Length} key credential(s) ({activeRemaining} active).");
                    return 0;
                }

                using var patchContent = new StringContent(patchJson, Encoding.UTF8, "application/json");
                using var patchResponse = await SendGraphAsync(client, HttpMethod.Patch, patchUri, accessToken!, patchContent, cancellationToken);
                if (!HandleGraphStatus(patchResponse.StatusCode, options, stderr, "key retirement"))
                    return 1;

                stdout.WriteLine($"Retired certificate thumbprint {target}. Remaining key credentials: {remaining.Length} ({activeRemaining} active).");
                return 0;
            }
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Microsoft Graph request timed out or was cancelled. No credentials or tokens were logged.");
            WriteManualFallbackInstructions(stderr, options);
            return 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or CryptographicException
            or IOException or InvalidOperationException or ArgumentException or SecurityException
            or UnauthorizedAccessException)
        {
            stderr.WriteLine("Microsoft Graph key operation failed. No token or raw response details were logged.");
            WriteManualFallbackInstructions(stderr, options);
            return 1;
        }
    }

    private static async Task<HttpResponseMessage> SendGraphAsync(
        HttpClient client,
        HttpMethod method,
        Uri uri,
        string accessToken,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = content;
        return await client.SendAsync(request, cancellationToken);
    }

    private static bool HandleGraphStatus(
        HttpStatusCode statusCode,
        GraphCommandOptions options,
        TextWriter stderr,
        string stage)
    {
        if ((int)statusCode is >= 200 and < 300)
            return true;

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            stderr.WriteLine($"Microsoft Graph denied {stage} (HTTP {(int)statusCode}). Consent or tenant policy may block automated Graph updates.");
            WriteManualFallbackInstructions(stderr, options);
            return false;
        }

        stderr.WriteLine($"Microsoft Graph {stage} failed with HTTP {(int)statusCode}. No response details were logged.");
        return false;
    }

    private static void WriteOfflineDryRunPlan(
        TextWriter stdout,
        GraphCommandOptions options,
        string? newThumbprint)
    {
        stdout.WriteLine("DRY RUN (offline): No Microsoft Graph calls or changes were made.");
        stdout.WriteLine($"Target tenant: {options.TenantId:D}");
        stdout.WriteLine($"Target application appId: {options.AppId:D}, objectId: {options.ObjectId:D}");
        stdout.WriteLine($"Required least-privilege delegated scope: {RequiredDelegatedScope}");
        stdout.WriteLine($"Planned verification: GET {GraphBaseUrl}/organization?$select=id");
        stdout.WriteLine($"Planned lookup: GET {GraphBaseUrl}/applications/{options.ObjectId:D}?$select=id,appId,displayName,keyCredentials");
        if (options.Operation == GraphOperation.Register)
            stdout.WriteLine($"Planned mutation: PATCH {GraphBaseUrl}/applications/{options.ObjectId:D} (preserve existing keyCredentials, append public .cer {newThumbprint})");
        else
            stdout.WriteLine($"Planned mutation: PATCH {GraphBaseUrl}/applications/{options.ObjectId:D} (retire thumbprint {options.RetireThumbprint}, preserving active keys)");
        stdout.WriteLine("Pass --apply with an interactive owner-authorized delegated Graph token (never persisted) to execute.");
        WriteManualFallbackInstructions(stdout, options);
    }

    internal static void WriteManualFallbackInstructions(TextWriter writer, GraphCommandOptions options)
    {
        writer.WriteLine("Manual fallback (if tenant policy or consent blocks Microsoft Graph):");
        writer.WriteLine($"  1. Open Microsoft Entra admin center -> App registrations -> appId {options.AppId:D} (objectId {options.ObjectId:D}).");
        if (options.Operation == GraphOperation.Register)
        {
            writer.WriteLine("  2. Go to Certificates & secrets -> Certificates -> Upload certificate.");
            writer.WriteLine("  3. Upload ONLY the public .cer file (never upload a private key or .pfx).");
            writer.WriteLine("  4. Keep any active previous certificate during rotation until sign-in with the new thumbprint succeeds.");
        }
        else
        {
            writer.WriteLine("  2. Go to Certificates & secrets -> Certificates.");
            writer.WriteLine($"  3. Verify sign-in succeeds with the active replacement key, then delete only thumbprint {options.RetireThumbprint}.");
        }
    }

    private static bool VerifyOrganizationTenant(string json, Guid expectedTenantId)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("value", out var value) ||
            value.ValueKind != JsonValueKind.Array ||
            value.GetArrayLength() != 1)
            return false;

        var entry = value[0];
        return entry.ValueKind == JsonValueKind.Object &&
            entry.TryGetProperty("id", out var idProp) &&
            idProp.ValueKind == JsonValueKind.String &&
            Guid.TryParseExact(idProp.GetString(), "D", out var actualTenantId) &&
            actualTenantId == expectedTenantId;
    }

    private static bool TryParseApplicationKeys(
        string json,
        Guid expectedObjectId,
        Guid expectedAppId,
        out IReadOnlyList<ExistingKeyCredential> keys)
    {
        keys = [];
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetGuidProperty(root, "id", out var actualObjectId) || actualObjectId != expectedObjectId ||
            !TryGetGuidProperty(root, "appId", out var actualAppId) || actualAppId != expectedAppId ||
            !root.TryGetProperty("keyCredentials", out var credsElem) ||
            credsElem.ValueKind != JsonValueKind.Array)
            return false;

        var list = new List<ExistingKeyCredential>();
        foreach (var item in credsElem.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            var customKeyId = GetOptionalString(item, "customKeyIdentifier");
            string? thumbprintHex = null;
            if (!string.IsNullOrEmpty(customKeyId))
            {
                if (!TryDecodeSha1Thumbprint(customKeyId, out thumbprintHex))
                    return false;
            }
            var startRaw = GetOptionalString(item, "startDateTime");
            var endRaw = GetOptionalString(item, "endDateTime");
            DateTimeOffset? parsedStart = DateTimeOffset.TryParse(startRaw, out var s) ? s.ToUniversalTime() : null;
            DateTimeOffset? parsedEnd = DateTimeOffset.TryParse(endRaw, out var e) ? e.ToUniversalTime() : null;

            list.Add(new ExistingKeyCredential(
                GetOptionalString(item, "keyId"),
                GetOptionalString(item, "type"),
                GetOptionalString(item, "usage"),
                GetOptionalString(item, "displayName"),
                customKeyId,
                startRaw,
                endRaw,
                GetOptionalString(item, "key"),
                thumbprintHex,
                parsedStart,
                parsedEnd));
        }

        keys = list;
        return true;
    }

    private static bool TryGetGuidProperty(JsonElement obj, string name, out Guid value)
    {
        value = Guid.Empty;
        return obj.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.String &&
            Guid.TryParseExact(prop.GetString(), "D", out value);
    }

    private static string? GetOptionalString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool TryDecodeSha1Thumbprint(string base64, out string? hex)
    {
        hex = null;
        var buffer = new byte[32];
        if (!Convert.TryFromBase64String(base64, buffer, out var written) || written != 20)
            return false;
        hex = Convert.ToHexString(buffer.AsSpan(0, 20));
        return true;
    }

    private static void ReportExistingKeyExpiryWarnings(
        IReadOnlyList<ExistingKeyCredential> keys,
        DateTimeOffset now,
        TextWriter stdout)
    {
        foreach (var key in keys)
        {
            if (key.ParsedEnd is null) continue;
            var label = key.ThumbprintHex ?? key.KeyId ?? "unknown-key";
            if (key.ParsedEnd.Value <= now)
                stdout.WriteLine($"Warning: existing application key {label} expired at {key.ParsedEnd.Value:O}.");
            else if (key.ParsedEnd.Value <= now.Add(ExpiryWarningWindow))
                stdout.WriteLine($"Warning: existing application key {label} expires within 30 days ({key.ParsedEnd.Value:O}).");
        }
    }

    private sealed record NewKeyPayload(
        string KeyBase64,
        string CustomKeyIdentifierBase64,
        string DisplayName,
        DateTimeOffset StartDateTime,
        DateTimeOffset EndDateTime);

    private static string BuildPatchPayload(
        IReadOnlyList<ExistingKeyCredential> preservedKeys,
        NewKeyPayload? newKey)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("keyCredentials");
            writer.WriteStartArray();

            foreach (var existing in preservedKeys)
            {
                writer.WriteStartObject();
                WriteIfPresent(writer, "keyId", existing.KeyId);
                WriteIfPresent(writer, "type", existing.Type);
                WriteIfPresent(writer, "usage", existing.Usage);
                WriteIfPresent(writer, "displayName", existing.DisplayName);
                WriteIfPresent(writer, "customKeyIdentifier", existing.CustomKeyIdentifier);
                WriteIfPresent(writer, "startDateTime", existing.StartDateTime);
                WriteIfPresent(writer, "endDateTime", existing.EndDateTime);
                WriteIfPresent(writer, "key", existing.Key);
                writer.WriteEndObject();
            }

            if (newKey is not null)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "AsymmetricX509Cert");
                writer.WriteString("usage", "Verify");
                writer.WriteString("key", newKey.KeyBase64);
                writer.WriteString("displayName", newKey.DisplayName);
                writer.WriteString("customKeyIdentifier", newKey.CustomKeyIdentifierBase64);
                writer.WriteString("startDateTime", newKey.StartDateTime.ToString("O"));
                writer.WriteString("endDateTime", newKey.EndDateTime.ToString("O"));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteIfPresent(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
            writer.WriteString(name, value);
    }
}
