using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FamilyTree.DevCert;
using DevCertProgram = FamilyTree.DevCert.Program;

internal static class GraphKeyRegistrationTests
{
    private const string CanaryToken = "fictional-delegated-graph-token-canary-never-leak";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var objectId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

        var tempDir = Path.Join(Path.GetTempPath(), "FamilyTree.DevCert.GraphTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var rsa1 = RSA.Create(2048);
            using var rsa2 = RSA.Create(2048);
            using var weakRsa = RSA.Create(1024);
            using var cert1 = CertificatePolicy.CreateRequest(rsa1).CreateSelfSigned(now.AddMinutes(-5), now.AddDays(180));
            using var cert2 = CertificatePolicy.CreateRequest(rsa2).CreateSelfSigned(now.AddMinutes(-5), now.AddDays(180));
            using var expiringCert = CertificatePolicy.CreateRequest(rsa2).CreateSelfSigned(now.AddMinutes(-5), now.AddDays(10));
            using var expiredCert = CertificatePolicy.CreateRequest(rsa2).CreateSelfSigned(now.AddDays(-60), now.AddDays(-1));
            using var wrongSubjectCert = new CertificateRequest("CN=Other", rsa1, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(now.AddMinutes(-5), now.AddDays(90));
            using var weakCert = CertificatePolicy.CreateRequest(weakRsa).CreateSelfSigned(now.AddMinutes(-5), now.AddDays(90));

            var cer1Path = Path.Join(tempDir, "cert1.cer");
            var cer2Path = Path.Join(tempDir, "cert2.cer");
            var expiringCerPath = Path.Join(tempDir, "expiring.cer");
            var expiredCerPath = Path.Join(tempDir, "expired.cer");
            var wrongSubjectCerPath = Path.Join(tempDir, "wrong.cer");
            var weakCerPath = Path.Join(tempDir, "weak.cer");
            var pfxDisguisedAsCer = Path.Join(tempDir, "private.cer");

            File.WriteAllBytes(cer1Path, cert1.Export(X509ContentType.Cert));
            File.WriteAllBytes(cer2Path, cert2.Export(X509ContentType.Cert));
            File.WriteAllBytes(expiringCerPath, expiringCert.Export(X509ContentType.Cert));
            File.WriteAllBytes(expiredCerPath, expiredCert.Export(X509ContentType.Cert));
            File.WriteAllBytes(wrongSubjectCerPath, wrongSubjectCert.Export(X509ContentType.Cert));
            File.WriteAllBytes(weakCerPath, weakCert.Export(X509ContentType.Cert));
            File.WriteAllBytes(pfxDisguisedAsCer, cert1.Export(X509ContentType.Pfx));

            // 1. ValidateCertificatePolicy.ValidatePublicCertificate rejects cert with private key
            var privateKeyRejected = false;
            try { CertificatePolicy.ValidatePublicCertificate(cert1, now); }
            catch (InvalidOperationException) { privateKeyRejected = true; }
            check(privateKeyRejected, "ValidatePublicCertificate rejects cert with private key");

            // 2. CLI argument parsing tests
            check(GraphKeyRegistration.TryParseArgs(
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                 "--object-id", objectId.ToString("D"), "--cer", cer1Path], out var parsedDefault) &&
                parsedDefault is not null && !parsedDefault.Apply,
                "graph-register defaults to dry-run");
            check(GraphKeyRegistration.TryParseArgs(
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                 "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--dry-run"], out var parsedDry) &&
                parsedDry is not null && !parsedDry.Apply,
                "graph-register explicit --dry-run parsed");
            check(GraphKeyRegistration.TryParseArgs(
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                 "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"], out var parsedApply) &&
                parsedApply is not null && parsedApply.Apply,
                "graph-register explicit --apply parsed");
            check(GraphKeyRegistration.TryParseArgs(
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                 "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint.ToLowerInvariant(),
                 "--confirm-login-validated", "--apply"], out var parsedRetire) &&
                parsedRetire is not null && parsedRetire.Apply && parsedRetire.RetireThumbprint == cert1.Thumbprint,
                "graph-retire explicit args parsed");

            string[][] invalidArgSets =
            [
                ["graph-register"],
                ["unknown-cmd", "--tenant-id", tenantId.ToString("D")],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--dry-run", "--apply"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply", "--dry-run"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--dry-run", "--dry-run"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply", "--apply"],
                ["graph-register", "--tenant-id", "not-a-guid", "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--tenant-id", Guid.Empty.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", "bad", "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", "bad", "--cer", cer1Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--cer", cer2Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", "secret.pfx"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", "   "],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--token", "never-allow"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--confirm-login-validated"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D")],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint, "--retire-thumbprint", cert2.Thumbprint, "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint, "--confirm-login-validated", "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", "BAD", "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--confirm-login-validated"],
                ["graph-retire", "--tenant-id"]
            ];
            foreach (var badArgs in invalidArgSets)
                check(!GraphKeyRegistration.TryParseArgs(badArgs, out _), $"invalid graph args rejected: {string.Join(' ', badArgs)}");

            // Invalid args via RunGraphAsync returns exit 2
            {
                using var handler = new MockGraphHandler(_ => throw new InvalidOperationException("should not send"));
                var (code, _, err) = await RunGraph(["graph-register", "--bad"], handler, _ => null, now);
                check(code == 2 && err.Contains("graph-register", StringComparison.Ordinal), "RunGraphAsync returns 2 on invalid args");
            }

            // 3. Offline dry-run (default, no token, zero HTTP calls)
            {
                var calls = 0;
                using var handler = new MockGraphHandler(_ => { calls++; return JsonResponse("{}"); });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                    handler, _ => null, now);
                check(code == 0 && calls == 0 &&
                      outText.Contains("DRY RUN (offline)", StringComparison.Ordinal) &&
                      outText.Contains(GraphKeyRegistration.RequiredDelegatedScopes, StringComparison.Ordinal) &&
                      outText.Contains("Manual fallback", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "offline dry-run makes zero HTTP calls and prints delegated scope plan + fallback");
            }

            // Offline dry-run for graph-retire
            {
                var calls = 0;
                using var handler = new MockGraphHandler(_ => { calls++; return JsonResponse("{}"); });
                var (code, outText, errText) = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--confirm-login-validated"],
                    handler, _ => null, now);
                check(code == 0 && calls == 0 &&
                      outText.Contains("DRY RUN (offline)", StringComparison.Ordinal) &&
                      outText.Contains("delete only thumbprint", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "offline dry-run for graph-retire succeeds without HTTP calls");
            }

            // 4. Online dry-run (with mocked GETs, verifies zero PATCH sent and expiry warnings printed)
            {
                var methods = new List<HttpMethod>();
                using var handler = new MockGraphHandler(req =>
                {
                    methods.Add(req.Method);
                    check(req.Headers.Authorization?.Parameter == CanaryToken, "bearer token sent in header");
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    return JsonResponse(AppJson(objectId, appId, [
                        ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddDays(-5), now.AddDays(10)),
                        ExistingKeyJson(expiredCert, "22222222-2222-2222-2222-222222222222", now.AddDays(-60), now.AddDays(-1)),
                        $"{{\"keyId\":\"33333333-3333-3333-3333-333333333333\",\"endDateTime\":\"{now.AddDays(5):O}\"}}",
                        $"{{\"endDateTime\":\"{now.AddDays(-2):O}\"}}",
                        "{\"keyId\":\"44444444-4444-4444-4444-444444444444\"}"
                    ]));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", expiringCerPath, "--dry-run"],
                    handler, _ => CanaryToken, now);
                check(code == 0 &&
                      methods.SequenceEqual([HttpMethod.Get, HttpMethod.Get]) &&
                      outText.Contains("DRY RUN: No Microsoft Graph changes were applied.", StringComparison.Ordinal) &&
                      outText.Contains("Warning: target certificate expires within 30 days.", StringComparison.Ordinal) &&
                      outText.Contains("expires within 30 days", StringComparison.Ordinal) &&
                      outText.Contains("expired at", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "online dry-run checks tenant/app, warns on expiring/expired keys, sends zero PATCH, leaks zero tokens");
            }

            // 5. First registration (--apply with empty existing keyCredentials)
            {
                string? capturedPatch = null;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    if (req.Method == HttpMethod.Get)
                        return JsonResponse(AppJson(objectId, appId, []));
                    if (req.Method == HttpMethod.Patch)
                    {
                        capturedPatch = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                        return new HttpResponseMessage(HttpStatusCode.NoContent);
                    }
                    throw new InvalidOperationException("Unexpected request");
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 0 && capturedPatch is not null && !ContainsSecret(outText, errText),
                    "first registration succeeds without token leakage");
                using var patchDoc = JsonDocument.Parse(capturedPatch!);
                var creds = patchDoc.RootElement.GetProperty("keyCredentials");
                check(creds.GetArrayLength() == 1 &&
                      creds[0].GetProperty("type").GetString() == "AsymmetricX509Cert" &&
                      creds[0].GetProperty("usage").GetString() == "Verify" &&
                      creds[0].GetProperty("key").GetString() == Convert.ToBase64String(File.ReadAllBytes(cer1Path)) &&
                      creds[0].GetProperty("customKeyIdentifier").GetString() == Convert.ToBase64String(cert1.GetCertHash(HashAlgorithmName.SHA1)),
                    "first registration PATCH contains exact public .cer payload");
            }

            // 6. Idempotency: skip PATCH if thumbprint already registered
            {
                var patchCount = 0;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Patch) { patchCount++; return new HttpResponseMessage(HttpStatusCode.NoContent); }
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    return JsonResponse(AppJson(objectId, appId, [
                        ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddMinutes(-5), now.AddDays(180))
                    ]));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 0 && patchCount == 0 &&
                      outText.Contains("already registered", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "idempotent registration skips PATCH when thumbprint already exists");
            }

            // 7. Rotation alongside active key: preserves existing keyCredentials in PATCH
            {
                string? capturedPatch = null;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    if (req.Method == HttpMethod.Get)
                        return JsonResponse(AppJson(objectId, appId, [
                            ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddMinutes(-5), now.AddDays(180))
                        ]));
                    capturedPatch = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer2Path, "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 0 && capturedPatch is not null &&
                      outText.Contains("preserving 1 existing key credential", StringComparison.Ordinal) &&
                      outText.Contains("Rotation guidance", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "rotation adds new key alongside existing active key");
                using var patchDoc = JsonDocument.Parse(capturedPatch!);
                var creds = patchDoc.RootElement.GetProperty("keyCredentials");
                check(creds.GetArrayLength() == 2 &&
                      creds[0].GetProperty("keyId").GetString() == "11111111-1111-1111-1111-111111111111" &&
                      creds[1].GetProperty("customKeyIdentifier").GetString() == Convert.ToBase64String(cert2.GetCertHash(HashAlgorithmName.SHA1)),
                    "rotation PATCH preserves existing keyId and appends new public .cer");
            }

            // 8. Explicit retire (dry-run, apply, idempotent absent, and safe rollback refusal for last active key)
            {
                var patchCount = 0;
                string? capturedPatch = null;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    if (req.Method == HttpMethod.Get)
                        return JsonResponse(AppJson(objectId, appId, [
                            ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddMinutes(-5), now.AddDays(180)),
                            ExistingKeyJson(cert2, "22222222-2222-2222-2222-222222222222", now.AddMinutes(-5), now.AddDays(180))
                        ]));
                    patchCount++;
                    capturedPatch = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                });

                // Online retire dry-run
                var dryRes = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--confirm-login-validated", "--dry-run"],
                    handler, _ => CanaryToken, now);
                check(dryRes.Code == 0 && patchCount == 0 &&
                      dryRes.Out.Contains("Would retire thumbprint", StringComparison.Ordinal) &&
                      !ContainsSecret(dryRes.Out, dryRes.Err),
                    "online retire dry-run sends no PATCH");

                // Live retire --apply
                var applyRes = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, now);
                check(applyRes.Code == 0 && patchCount == 1 && capturedPatch is not null &&
                      applyRes.Out.Contains("Retired certificate thumbprint", StringComparison.Ordinal) &&
                      !ContainsSecret(applyRes.Out, applyRes.Err),
                    "live retire removes retired key and preserves active replacement");
                using var patchDoc = JsonDocument.Parse(capturedPatch!);
                var creds = patchDoc.RootElement.GetProperty("keyCredentials");
                check(creds.GetArrayLength() == 1 &&
                      creds[0].GetProperty("keyId").GetString() == "22222222-2222-2222-2222-222222222222",
                    "retire PATCH retains only active replacement key");

                // Idempotent retire when thumbprint is not present
                var absentRes = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", new string('F', 40),
                     "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, now);
                check(absentRes.Code == 0 && patchCount == 1 &&
                      absentRes.Out.Contains("Nothing to retire", StringComparison.Ordinal),
                    "idempotent retire skips PATCH when thumbprint already absent");
            }

            // Refuse retiring last active key (safe rollback guard)
            {
                var patchCount = 0;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Patch) { patchCount++; return new HttpResponseMessage(HttpStatusCode.NoContent); }
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    return JsonResponse(AppJson(objectId, appId, [
                        ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddMinutes(-5), now.AddDays(180)),
                        ExistingKeyJson(expiredCert, "22222222-2222-2222-2222-222222222222", now.AddDays(-60), now.AddDays(-1)),
                        ExistingKeyJson(cert2, "33333333-3333-3333-3333-333333333333", now.AddDays(5), now.AddDays(180))
                    ]));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 1 && patchCount == 0 &&
                      errText.Contains("Refusing to retire the last active key", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "safe rollback guard refuses retiring last active key");
            }

            // 9. Apply without token & control chars in token rejected
            {
                using var handler = new MockGraphHandler(_ => throw new InvalidOperationException("should not call"));
                var noTok = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => null, now);
                check(noTok.Code == 1 && noTok.Err.Contains("Manual fallback", StringComparison.Ordinal),
                    "--apply without token fails closed with manual fallback");

                var badTok = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken + "\r\nEvil: header", now);
                check(badTok.Code == 1 && !ContainsSecret(badTok.Out, badTok.Err),
                    "token with control characters rejected without leaking token");
            }

            // 10. Tenant mismatch & App/Object mismatch fail closed without PATCH
            {
                var patchCount = 0;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Patch) patchCount++;
                    return JsonResponse(OrgJson(otherTenantId));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 1 && patchCount == 0 &&
                      errText.Contains("tenant check failed", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "tenant mismatch fails closed without PATCH");
            }
            {
                var patchCount = 0;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Patch) patchCount++;
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    return JsonResponse(AppJson(objectId, Guid.NewGuid(), []));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 1 && patchCount == 0 &&
                      errText.Contains("application check failed", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "appId mismatch fails closed without PATCH");
            }

            // 11. HTTP 401 and 403 consent/policy block fallback (at org, app, and PATCH stages) + HTTP 500
            foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
            {
                using var orgDenied = new MockGraphHandler(_ => new HttpResponseMessage(status)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"secret-echo-" + CanaryToken + "\"}}")
                });
                var res1 = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    orgDenied, _ => CanaryToken, now);
                check(res1.Code == 1 &&
                      res1.Err.Contains($"HTTP {(int)status}", StringComparison.Ordinal) &&
                      res1.Err.Contains("Manual fallback", StringComparison.Ordinal) &&
                      !ContainsSecret(res1.Out, res1.Err),
                    $"HTTP {(int)status} on organization prints manual fallback and never leaks response/token");

                using var patchDenied = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    if (req.Method == HttpMethod.Get)
                        return JsonResponse(AppJson(objectId, appId, []));
                    return new HttpResponseMessage(status);
                });
                var res2 = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    patchDenied, _ => CanaryToken, now);
                check(res2.Code == 1 &&
                      res2.Err.Contains("Manual fallback", StringComparison.Ordinal) &&
                      !ContainsSecret(res2.Out, res2.Err),
                    $"HTTP {(int)status} on PATCH prints manual fallback and leaks zero tokens");
            }

            // HTTP 500 on app lookup and retire PATCH
            {
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 1 && errText.Contains("HTTP 500", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "HTTP 500 fails closed without leaking token");
            }
            {
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    if (req.Method == HttpMethod.Get)
                        return JsonResponse(AppJson(objectId, appId, [
                            ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddMinutes(-5), now.AddDays(180)),
                            ExistingKeyJson(cert2, "22222222-2222-2222-2222-222222222222", now.AddMinutes(-5), now.AddDays(180))
                        ]));
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 1 && errText.Contains("Manual fallback", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "HTTP 403 on retire PATCH prints manual fallback");
            }

            // 12. Malformed Graph JSON responses fail closed
            string[] badOrgPayloads = ["not-json{", "[]", "{\"value\":[]}", "{\"value\":[{\"id\":\"bad\"}]}"];
            foreach (var badPayload in badOrgPayloads)
            {
                using var handler = new MockGraphHandler(_ => JsonResponse(badPayload));
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 1 && !ContainsSecret(outText, errText),
                    $"malformed org JSON rejected: {badPayload}");
            }

            string[] badAppPayloads =
            [
                "not-json",
                "[]",
                $"{{\"id\":\"{objectId:D}\",\"appId\":\"{appId:D}\"}}",
                $"{{\"id\":\"{objectId:D}\",\"appId\":\"{appId:D}\",\"keyCredentials\":[123]}}",
                $"{{\"id\":\"{objectId:D}\",\"appId\":\"{appId:D}\",\"keyCredentials\":[{{\"customKeyIdentifier\":\"!!!bad-base64\"}}]}}",
                $"{{\"id\":\"{objectId:D}\",\"appId\":\"{appId:D}\",\"keyCredentials\":[{{\"customKeyIdentifier\":\"AQIDBA==\"}}]}}"
            ];
            foreach (var badPayload in badAppPayloads)
            {
                using var handler = new MockGraphHandler(req =>
                    req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal)
                        ? JsonResponse(OrgJson(tenantId))
                        : JsonResponse(badPayload));
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, now);
                check(code == 1 && !ContainsSecret(outText, errText),
                    $"malformed app JSON rejected: {badPayload}");
            }

            // 13. Timeout / cancellation and HttpRequestException fail closed
            {
                using var timeoutHandler = new MockGraphHandler(_ => throw new TaskCanceledException("simulated timeout " + CanaryToken));
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    timeoutHandler, _ => CanaryToken, now);
                check(code == 1 &&
                      errText.Contains("timed out or was cancelled", StringComparison.Ordinal) &&
                      !ContainsSecret(outText, errText),
                    "timeout/cancellation fails closed without leaking token");
            }
            {
                using var netHandler = new MockGraphHandler(_ => throw new HttpRequestException("network fail " + CanaryToken));
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    netHandler, _ => CanaryToken, now);
                check(code == 1 && !ContainsSecret(outText, errText),
                    "HttpRequestException fails closed without leaking token");
            }

            // 14. Invalid .cer files rejected fail-closed
            foreach (var badCer in new[] { expiredCerPath, wrongSubjectCerPath, weakCerPath, pfxDisguisedAsCer, Path.Join(tempDir, "missing.cer") })
            {
                using var handler = new MockGraphHandler(_ => throw new InvalidOperationException("should not call"));
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", badCer],
                    handler, _ => null, now);
                check(code == 1 && !ContainsSecret(outText, errText),
                    $"invalid public .cer rejected: {Path.GetFileName(badCer)}");
            }

            // 15. Interactive hidden token reader tests (non-echo + backspace + redirected console fail-closed)
            {
                var keys = new Queue<ConsoleKeyInfo>(
                [
                    new ConsoleKeyInfo('a', ConsoleKey.A, false, false, false),
                    new ConsoleKeyInfo('x', ConsoleKey.X, false, false, false),
                    new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false),
                    new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false),
                    new ConsoleKeyInfo('b', ConsoleKey.B, false, false, false),
                    new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)
                ]);
                using var stdout = new StringWriter();
                var token = DevCertProgram.ReadHiddenToken(() => false, () => keys.Dequeue(), stdout);
                check(token == "ab" && !stdout.ToString().Contains("ab", StringComparison.Ordinal),
                    "ReadHiddenToken handles backspace and never echoes token");

                var redirectedRejected = false;
                try { DevCertProgram.ReadHiddenToken(() => true, () => default, stdout); }
                catch (InvalidOperationException) { redirectedRejected = true; }
                check(redirectedRejected, "ReadHiddenToken rejects redirected console");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task<(int Code, string Out, string Err)> RunGraph(
        string[] args,
        HttpMessageHandler handler,
        Func<bool, string?> tokenProvider,
        DateTimeOffset now)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await DevCertProgram.RunGraphAsync(
            args,
            handler,
            (apply, _) => Task.FromResult(tokenProvider(apply)),
            stdout,
            stderr,
            now);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static bool ContainsSecret(string stdout, string stderr) =>
        stdout.Contains(CanaryToken, StringComparison.Ordinal) ||
        stderr.Contains(CanaryToken, StringComparison.Ordinal);

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string OrgJson(Guid tenantId) =>
        $"{{\"value\":[{{\"id\":\"{tenantId:D}\"}}]}}";

    private static string AppJson(Guid objectId, Guid appId, string[] keyCredentials) =>
        $"{{\"id\":\"{objectId:D}\",\"appId\":\"{appId:D}\",\"displayName\":\"FamilyTree Dev\",\"keyCredentials\":[{string.Join(',', keyCredentials)}]}}";

    private static string ExistingKeyJson(X509Certificate2 cert, string keyId, DateTimeOffset start, DateTimeOffset end)
    {
        var customKeyId = Convert.ToBase64String(cert.GetCertHash(HashAlgorithmName.SHA1));
        return $"{{\"keyId\":\"{keyId}\",\"type\":\"AsymmetricX509Cert\",\"usage\":\"Verify\",\"displayName\":\"FamilyTree Developer Signing\",\"customKeyIdentifier\":\"{customKeyId}\",\"startDateTime\":\"{start:O}\",\"endDateTime\":\"{end:O}\"}}";
    }

    private sealed class MockGraphHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
