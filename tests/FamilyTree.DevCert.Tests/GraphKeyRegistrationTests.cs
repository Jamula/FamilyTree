using System.Buffers.Text;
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
            using var publicOnly1 = X509CertificateLoader.LoadCertificate(cert1.Export(X509ContentType.Cert));

            var cer1Path = Path.Join(tempDir, "cert1.cer");
            var cer2Path = Path.Join(tempDir, "cert2.cer");
            var pemWithAppendedPrivateKeyPath = Path.Join(tempDir, "pem-with-private.cer");
            var expiringCerPath = Path.Join(tempDir, "expiring.cer");
            var expiredCerPath = Path.Join(tempDir, "expired.cer");
            var wrongSubjectCerPath = Path.Join(tempDir, "wrong.cer");
            var weakCerPath = Path.Join(tempDir, "weak.cer");
            var pfxDisguisedAsCer = Path.Join(tempDir, "private.cer");

            File.WriteAllBytes(cer1Path, cert1.Export(X509ContentType.Cert));
            File.WriteAllBytes(cer2Path, cert2.Export(X509ContentType.Cert));
            var pemWithPrivate = cert1.ExportCertificatePem() + "\n" + rsa1.ExportPkcs8PrivateKeyPem();
            File.WriteAllText(pemWithAppendedPrivateKeyPath, pemWithPrivate, Encoding.ASCII);
            File.WriteAllBytes(expiringCerPath, expiringCert.Export(X509ContentType.Cert));
            File.WriteAllBytes(expiredCerPath, expiredCert.Export(X509ContentType.Cert));
            File.WriteAllBytes(wrongSubjectCerPath, wrongSubjectCert.Export(X509ContentType.Cert));
            File.WriteAllBytes(weakCerPath, weakCert.Export(X509ContentType.Cert));
            File.WriteAllBytes(pfxDisguisedAsCer, cert1.Export(X509ContentType.Pfx));

            string ProofSigner(string thumbprint, Guid oId, DateTimeOffset ts)
            {
                if (string.Equals(thumbprint, cert1.Thumbprint, StringComparison.OrdinalIgnoreCase))
                    return GraphKeyRegistration.CreateProofJwt(cert1, oId, ts);
                if (string.Equals(thumbprint, cert2.Thumbprint, StringComparison.OrdinalIgnoreCase))
                    return GraphKeyRegistration.CreateProofJwt(cert2, oId, ts);
                throw new InvalidOperationException("Unknown test proof certificate.");
            }

            // 1. ValidatePublicCertificate & CreateProofJwt checks
            var privateKeyRejected = false;
            try { CertificatePolicy.ValidatePublicCertificate(cert1, now); }
            catch (InvalidOperationException) { privateKeyRejected = true; }
            check(privateKeyRejected, "ValidatePublicCertificate rejects cert with private key");

            var noPrivateKeyProofRejected = false;
            try { GraphKeyRegistration.CreateProofJwt(publicOnly1, objectId, now); }
            catch (InvalidOperationException) { noPrivateKeyProofRejected = true; }
            check(noPrivateKeyProofRejected, "CreateProofJwt rejects public-only certificate");

            var weakProofRejected = false;
            try { GraphKeyRegistration.CreateProofJwt(weakCert, objectId, now); }
            catch (InvalidOperationException) { weakProofRejected = true; }
            check(weakProofRejected, "CreateProofJwt rejects weak 1024-bit RSA key");

            // 2. CLI argument parsing tests
            check(GraphKeyRegistration.TryParseArgs(
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                 "--object-id", objectId.ToString("D"), "--cer", cer1Path], out var parsedDefault) &&
                parsedDefault is not null && !parsedDefault.Apply && parsedDefault.ProofThumbprint is null,
                "graph-register defaults to dry-run");
            check(GraphKeyRegistration.TryParseArgs(
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                 "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--proof-thumbprint", cert2.Thumbprint.ToLowerInvariant(), "--dry-run"], out var parsedDry) &&
                parsedDry is not null && !parsedDry.Apply && parsedDry.ProofThumbprint == cert2.Thumbprint,
                "graph-register explicit --proof-thumbprint and --dry-run parsed");
            check(GraphKeyRegistration.TryParseArgs(
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                 "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"], out var parsedApply) &&
                parsedApply is not null && parsedApply.Apply,
                "graph-register explicit --apply parsed");
            check(GraphKeyRegistration.TryParseArgs(
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                 "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint.ToLowerInvariant(),
                 "--proof-thumbprint", cert2.Thumbprint.ToLowerInvariant(),
                 "--confirm-login-validated", "--apply"], out var parsedRetire) &&
                parsedRetire is not null && parsedRetire.Apply &&
                parsedRetire.RetireThumbprint == cert1.Thumbprint &&
                parsedRetire.ProofThumbprint == cert2.Thumbprint,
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
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--proof-thumbprint"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--proof-thumbprint", "BAD"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--proof-thumbprint", cert1.Thumbprint, "--proof-thumbprint", cert2.Thumbprint],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--token", "never-allow"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--confirm-login-validated"],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint],
                ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D")],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint, "--proof-thumbprint", cert2.Thumbprint],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint, "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint, "--proof-thumbprint", cert1.Thumbprint, "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint, "--retire-thumbprint", cert2.Thumbprint, "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint, "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated", "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--retire-thumbprint", "BAD", "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated"],
                ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"), "--object-id", objectId.ToString("D"), "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated"],
                ["graph-retire", "--tenant-id"]
            ];
            foreach (var badArgs in invalidArgSets)
                check(!GraphKeyRegistration.TryParseArgs(badArgs, out _), $"invalid graph args rejected: {string.Join(' ', badArgs)}");

            // Invalid args via RunGraphAsync returns exit 2
            {
                using var handler = new MockGraphHandler(_ => throw new InvalidOperationException("should not send"));
                var (code, _, err) = await RunGraph(["graph-register", "--bad"], handler, _ => null, ProofSigner, now);
                check(code == 2 && err.Contains("graph-register", StringComparison.Ordinal), "RunGraphAsync returns 2 on invalid args");
            }

            // 3. Offline dry-run (default, no token, zero HTTP calls, ZERO tenant GUID leakage!)
            {
                var calls = 0;
                using var handler = new MockGraphHandler(_ => { calls++; return JsonResponse("{}"); });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path],
                    handler, _ => null, ProofSigner, now);
                check(code == 0 && calls == 0 &&
                      outText.Contains("DRY RUN (offline)", StringComparison.Ordinal) &&
                      outText.Contains("[redacted;", StringComparison.Ordinal) &&
                      outText.Contains(GraphKeyRegistration.RequiredDelegatedScopes, StringComparison.Ordinal) &&
                      outText.Contains("Manual fallback", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(outText, errText, tenantId),
                    "offline dry-run makes zero HTTP calls, omits tenant GUID, and prints delegated scope plan + fallback");

                var rotDry = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer2Path, "--proof-thumbprint", cert1.Thumbprint],
                    handler, _ => null, ProofSigner, now);
                check(rotDry.Code == 0 && calls == 0 &&
                      rotDry.Out.Contains("/addKey", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(rotDry.Out, rotDry.Err, tenantId),
                    "offline rotation dry-run plans atomic addKey without tenant GUID leakage");

                var retDry = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated"],
                    handler, _ => null, ProofSigner, now);
                check(retDry.Code == 0 && calls == 0 &&
                      retDry.Out.Contains("/removeKey", StringComparison.Ordinal) &&
                      retDry.Out.Contains("delete only thumbprint", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(retDry.Out, retDry.Err, tenantId),
                    "offline retire dry-run plans atomic removeKey without tenant GUID leakage");
            }

            // 4. Online dry-run (first registration + rotation dry-run + expiry warnings)
            {
                var methods = new List<HttpMethod>();
                using var handler = new MockGraphHandler(req =>
                {
                    methods.Add(req.Method);
                    check(req.Headers.Authorization?.Parameter == CanaryToken, "bearer token sent in header");
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    return JsonResponse(AppJson(objectId, appId, [
                        ExistingKeyJson(expiredCert, "22222222-2222-2222-2222-222222222222", now.AddDays(-60), now.AddDays(-1)),
                        $"{{\"keyId\":\"33333333-3333-3333-3333-333333333333\",\"type\":\"Symmetric\",\"usage\":\"Sign\",\"endDateTime\":\"{now.AddDays(5):O}\"}}",
                        $"{{\"endDateTime\":\"{now.AddDays(-2):O}\"}}",
                        "{\"keyId\":\"44444444-4444-4444-4444-444444444444\",\"customKeyIdentifier\":\"AQIDBA==\"}"
                    ]));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", expiringCerPath, "--dry-run"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 0 &&
                      methods.SequenceEqual([HttpMethod.Get, HttpMethod.Get]) &&
                      outText.Contains("DRY RUN: No Microsoft Graph changes were applied.", StringComparison.Ordinal) &&
                      outText.Contains("Warning: target certificate expires within 30 days.", StringComparison.Ordinal) &&
                      outText.Contains("expires within 30 days", StringComparison.Ordinal) &&
                      outText.Contains("expired at", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(outText, errText, tenantId),
                    "online first-registration dry-run warns on expiring/expired keys, accepts custom non-20-byte customKeyIdentifier, sends zero writes");
            }

            // 5. First registration (--apply) + PEM with appended private key uploads ONLY canonical DER public cert!
            {
                string? capturedPatch = null;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    if (req.Method == HttpMethod.Get)
                        return JsonResponse(AppJson(objectId, appId, [
                            $"{{\"keyId\":\"99999999-9999-9999-9999-999999999999\",\"type\":\"Symmetric\",\"usage\":\"Sign\",\"customKeyIdentifier\":\"AQIDBA==\",\"key\":\"c3ltbWV0cmljLWtleS1ieXRlcw==\",\"endDateTime\":\"{now.AddDays(90):O}\"}}"
                        ]));
                    if (req.Method == HttpMethod.Patch)
                    {
                        capturedPatch = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                        return new HttpResponseMessage(HttpStatusCode.NoContent);
                    }
                    throw new InvalidOperationException("Unexpected request");
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", pemWithAppendedPrivateKeyPath, "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 0 && capturedPatch is not null &&
                      !capturedPatch.Contains("PRIVATE KEY", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(outText, errText, tenantId),
                    "PEM file with appended private key never uploads private-key material");
                using var patchDoc = JsonDocument.Parse(capturedPatch!);
                var creds = patchDoc.RootElement.GetProperty("keyCredentials");
                var canonicalDerB64 = Convert.ToBase64String(cert1.Export(X509ContentType.Cert));
                check(creds.GetArrayLength() == 2 &&
                      creds[0].GetProperty("keyId").GetString() == "99999999-9999-9999-9999-999999999999" &&
                      creds[0].GetProperty("key").GetString() == "c3ltbWV0cmljLWtleS1ieXRlcw==" &&
                      creds[1].GetProperty("type").GetString() == "AsymmetricX509Cert" &&
                      creds[1].GetProperty("usage").GetString() == "Verify" &&
                      creds[1].GetProperty("key").GetString() == canonicalDerB64 &&
                      creds[1].GetProperty("customKeyIdentifier").GetString() == Convert.ToBase64String(cert1.GetCertHash(HashAlgorithmName.SHA1)),
                    "first registration PATCH preserves existing Symmetric key bytes and uploads canonical DER public cert");
            }

            // 6. Thumbprint derived from returned public certificate key (ignoring spoofed customKeyIdentifier!)
            {
                var writeCount = 0;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method != HttpMethod.Get) { writeCount++; return new HttpResponseMessage(HttpStatusCode.NoContent); }
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    // Return cert1's real DER `key` paired with a DIFFERENT customKeyIdentifier (cert2's SHA-1)!
                    var spoofedCustomId = Convert.ToBase64String(cert2.GetCertHash(HashAlgorithmName.SHA1));
                    var cert1KeyB64 = Convert.ToBase64String(cert1.Export(X509ContentType.Cert));
                    return JsonResponse(AppJson(objectId, appId, [
                        $"{{\"keyId\":\"11111111-1111-1111-1111-111111111111\",\"type\":\"AsymmetricX509Cert\",\"usage\":\"Verify\",\"customKeyIdentifier\":\"{spoofedCustomId}\",\"key\":\"{cert1KeyB64}\",\"startDateTime\":\"{now.AddMinutes(-5):O}\",\"endDateTime\":\"{now.AddDays(180):O}\"}}"
                    ]));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 0 && writeCount == 0 &&
                      outText.Contains("already registered", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(outText, errText, tenantId),
                    "idempotency derives thumbprint from returned key DER bytes even when customKeyIdentifier differs");
            }

            // 7. Atomic addKey rotation alongside active cert (online dry-run, missing proof refusal, live apply + RS256 proof verification)
            {
                string? capturedPostBody = null;
                Uri? capturedPostUri = null;
                var writeCount = 0;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    if (req.Method == HttpMethod.Get)
                        return JsonResponse(AppJson(objectId, appId, [
                            ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddMinutes(-5), now.AddDays(180))
                        ]));
                    writeCount++;
                    capturedPostUri = req.RequestUri;
                    capturedPostBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    return JsonResponse("{}");
                });

                // Rotating without --proof-thumbprint fails closed (never falls back to racy PATCH!)
                var noProof = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer2Path, "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(noProof.Code == 1 && writeCount == 0 &&
                      noProof.Err.Contains("--proof-thumbprint", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(noProof.Out, noProof.Err, tenantId),
                    "rotation refuses racy PATCH when --proof-thumbprint is omitted");

                // Rotating with online dry-run sends zero writes
                var dryRot = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer2Path,
                     "--proof-thumbprint", cert1.Thumbprint, "--dry-run"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(dryRot.Code == 0 && writeCount == 0 &&
                      dryRot.Out.Contains("/addKey", StringComparison.Ordinal),
                    "online addKey rotation dry-run sends zero writes");

                // Null proof signer fails closed
                var nullSignerRes = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer2Path,
                     "--proof-thumbprint", cert1.Thumbprint, "--apply"],
                    handler, _ => CanaryToken, null, now);
                check(nullSignerRes.Code == 1 && writeCount == 0, "null proof signer fails closed on addKey");

                // Live atomic addKey rotation with clock advancing 10 minutes during token prompt
                var advancingClock = new MutableTimeProvider(now);
                var expectedPostPromptTime = now.AddMinutes(10);
                var applyRot = await RunGraphWithClock(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer2Path,
                     "--proof-thumbprint", cert1.Thumbprint, "--apply"],
                    handler,
                    _ =>
                    {
                        advancingClock.UtcNow = expectedPostPromptTime;
                        return CanaryToken;
                    },
                    ProofSigner,
                    advancingClock);
                check(applyRot.Code == 0 && writeCount == 1 &&
                      capturedPostUri!.AbsolutePath.EndsWith($"/applications/{objectId:D}/addKey", StringComparison.Ordinal) &&
                      applyRot.Out.Contains("atomically via addKey", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(applyRot.Out, applyRot.Err, tenantId),
                    "atomic addKey rotation posts to /addKey with zero token/tenant leakage");

                using var addKeyDoc = JsonDocument.Parse(capturedPostBody!);
                var keyCred = addKeyDoc.RootElement.GetProperty("keyCredential");
                var proofJwt = addKeyDoc.RootElement.GetProperty("proof").GetString()!;
                check(keyCred.GetProperty("key").GetString() == Convert.ToBase64String(cert2.Export(X509ContentType.Cert)) &&
                      VerifyProofJwt(proofJwt, cert1, objectId, expectedPostPromptTime),
                    "addKey payload has canonical DER cert2 and fresh post-prompt RS256 proof JWT with iss=objectId");
            }

            // 8. Atomic removeKey retirement (dry-run, apply + proof verification, idempotent absent, non-matching proof, missing keyId)
            {
                var writeCount = 0;
                string? capturedPostBody = null;
                Uri? capturedPostUri = null;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    if (req.Method == HttpMethod.Get)
                        return JsonResponse(AppJson(objectId, appId, [
                            ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddMinutes(-5), now.AddDays(180)),
                            ExistingKeyJson(cert2, "22222222-2222-2222-2222-222222222222", now.AddMinutes(-5), now.AddDays(180))
                        ]));
                    writeCount++;
                    capturedPostUri = req.RequestUri;
                    capturedPostBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                });

                var dryRet = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated", "--dry-run"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(dryRet.Code == 0 && writeCount == 0 &&
                      dryRet.Out.Contains("/removeKey", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(dryRet.Out, dryRet.Err, tenantId),
                    "online removeKey dry-run sends zero writes");

                var badProofRet = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--proof-thumbprint", new string('E', 40), "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(badProofRet.Code == 1 && writeCount == 0, "retire with non-active proof thumbprint rejected");

                var nullSignerRet = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, null, now);
                check(nullSignerRet.Code == 1 && writeCount == 0, "retire with null proof signer fails closed");

                var applyRet = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(applyRet.Code == 0 && writeCount == 1 &&
                      capturedPostUri!.AbsolutePath.EndsWith($"/applications/{objectId:D}/removeKey", StringComparison.Ordinal) &&
                      applyRet.Out.Contains("atomically via removeKey", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(applyRet.Out, applyRet.Err, tenantId),
                    "live removeKey retires cert1 atomically");
                using var remDoc = JsonDocument.Parse(capturedPostBody!);
                check(remDoc.RootElement.GetProperty("keyId").GetString() == "11111111-1111-1111-1111-111111111111" &&
                      VerifyProofJwt(remDoc.RootElement.GetProperty("proof").GetString()!, cert2, objectId, now),
                    "removeKey payload targets exact keyId with valid RS256 proof signed by active cert2");

                var absentRet = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", new string('F', 40),
                     "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(absentRet.Code == 0 && writeCount == 1 &&
                      absentRet.Out.Contains("Nothing to retire", StringComparison.Ordinal),
                    "idempotent retire skips removeKey when thumbprint already absent");
            }

            // Refuse retiring last active AsymmetricX509Cert/Verify cert even when a date-valid Symmetric/Sign key exists!
            {
                var writeCount = 0;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method != HttpMethod.Get) { writeCount++; return new HttpResponseMessage(HttpStatusCode.NoContent); }
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    return JsonResponse(AppJson(objectId, appId, [
                        ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddMinutes(-5), now.AddDays(180)),
                        $"{{\"keyId\":\"99999999-9999-9999-9999-999999999999\",\"type\":\"Symmetric\",\"usage\":\"Sign\",\"startDateTime\":\"{now.AddMinutes(-5):O}\",\"endDateTime\":\"{now.AddDays(180):O}\"}}",
                        ExistingKeyJson(expiredCert, "22222222-2222-2222-2222-222222222222", now.AddDays(-60), now.AddDays(-1)),
                        ExistingKeyJson(cert2, "33333333-3333-3333-3333-333333333333", now.AddDays(5), now.AddDays(180))
                    ]));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 1 && writeCount == 0 &&
                      errText.Contains("AsymmetricX509Cert/Verify", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(outText, errText, tenantId),
                    "safe rollback guard ignores Symmetric/Sign, expired, and future-dated keys");
            }

            // Refuse retire when matching credential has missing keyId
            {
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    var cki = Convert.ToBase64String(cert1.GetCertHash(HashAlgorithmName.SHA1));
                    return JsonResponse(AppJson(objectId, appId, [
                        $"{{\"type\":\"AsymmetricX509Cert\",\"usage\":\"Verify\",\"customKeyIdentifier\":\"{cki}\",\"startDateTime\":\"{now.AddMinutes(-5):O}\",\"endDateTime\":\"{now.AddDays(180):O}\"}}",
                        ExistingKeyJson(cert2, "22222222-2222-2222-2222-222222222222", now.AddMinutes(-5), now.AddDays(180))
                    ]));
                });
                var (code, _, errText) = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated", "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 1 && errText.Contains("ambiguous or missing keyId", StringComparison.Ordinal),
                    "retire fails closed when target credential lacks valid keyId");
            }

            // 9. Apply without token & control chars in token rejected
            {
                using var handler = new MockGraphHandler(_ => throw new InvalidOperationException("should not call"));
                var noTok = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => null, ProofSigner, now);
                check(noTok.Code == 1 && noTok.Err.Contains("Manual fallback", StringComparison.Ordinal),
                    "--apply without token fails closed with manual fallback");

                var badTok = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken + "\r\nEvil: header", ProofSigner, now);
                check(badTok.Code == 1 && !ContainsSecretOrTenant(badTok.Out, badTok.Err, tenantId),
                    "token with control characters rejected without leaking token");
            }

            // 10. Tenant mismatch & App/Object mismatch fail closed without writes
            {
                var writeCount = 0;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method != HttpMethod.Get) writeCount++;
                    return JsonResponse(OrgJson(otherTenantId));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 1 && writeCount == 0 &&
                      errText.Contains("tenant check failed", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(outText, errText, tenantId),
                    "tenant mismatch fails closed without writes");
            }
            {
                var writeCount = 0;
                using var handler = new MockGraphHandler(req =>
                {
                    if (req.Method != HttpMethod.Get) writeCount++;
                    if (req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    return JsonResponse(AppJson(objectId, Guid.NewGuid(), []));
                });
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 1 && writeCount == 0 &&
                      errText.Contains("application check failed", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(outText, errText, tenantId),
                    "appId mismatch fails closed without writes");
            }

            // 11. HTTP 401/403 consent/policy block fallback (org, PATCH, addKey, removeKey) + HTTP 500
            foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
            {
                using var orgDenied = new MockGraphHandler(_ => new HttpResponseMessage(status)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"secret-echo-" + CanaryToken + "\"}}")
                });
                var res1 = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    orgDenied, _ => CanaryToken, ProofSigner, now);
                check(res1.Code == 1 &&
                      res1.Err.Contains($"HTTP {(int)status}", StringComparison.Ordinal) &&
                      res1.Err.Contains("Manual fallback", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(res1.Out, res1.Err, tenantId),
                    $"HTTP {(int)status} on organization prints manual fallback and never leaks response/token/tenant");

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
                    patchDenied, _ => CanaryToken, ProofSigner, now);
                check(res2.Code == 1 &&
                      res2.Err.Contains("Manual fallback", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(res2.Out, res2.Err, tenantId),
                    $"HTTP {(int)status} on first-registration PATCH prints manual fallback");
            }

            // HTTP 403 on addKey and removeKey, HTTP 500 on app lookup
            {
                using var addKeyDenied = new MockGraphHandler(req =>
                {
                    if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/organization", StringComparison.Ordinal))
                        return JsonResponse(OrgJson(tenantId));
                    if (req.Method == HttpMethod.Get)
                        return JsonResponse(AppJson(objectId, appId, [
                            ExistingKeyJson(cert1, "11111111-1111-1111-1111-111111111111", now.AddMinutes(-5), now.AddDays(180))
                        ]));
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                });
                var res = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer2Path,
                     "--proof-thumbprint", cert1.Thumbprint, "--apply"],
                    addKeyDenied, _ => CanaryToken, ProofSigner, now);
                check(res.Code == 1 && res.Err.Contains("Manual fallback", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(res.Out, res.Err, tenantId),
                    "HTTP 403 on addKey prints manual fallback");
            }
            {
                using var removeKeyDenied = new MockGraphHandler(req =>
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
                var res = await RunGraph(
                    ["graph-retire", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--retire-thumbprint", cert1.Thumbprint,
                     "--proof-thumbprint", cert2.Thumbprint, "--confirm-login-validated", "--apply"],
                    removeKeyDenied, _ => CanaryToken, ProofSigner, now);
                check(res.Code == 1 && res.Err.Contains("Manual fallback", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(res.Out, res.Err, tenantId),
                    "HTTP 403 on removeKey prints manual fallback");
            }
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
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 1 && errText.Contains("HTTP 500", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(outText, errText, tenantId),
                    "HTTP 500 fails closed without leaking token/tenant");
            }

            // 12. Malformed Graph JSON responses fail closed (including corrupt returned `key` DER!)
            string[] badOrgPayloads = ["not-json{", "[]", "{\"value\":[]}", "{\"value\":[{\"id\":\"bad\"}]}"];
            foreach (var badPayload in badOrgPayloads)
            {
                using var handler = new MockGraphHandler(_ => JsonResponse(badPayload));
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 1 && !ContainsSecretOrTenant(outText, errText, tenantId),
                    $"malformed org JSON rejected: {badPayload}");
            }

            string[] badAppPayloads =
            [
                "not-json",
                "[]",
                $"{{\"id\":\"{objectId:D}\",\"appId\":\"{appId:D}\"}}",
                $"{{\"id\":\"{objectId:D}\",\"appId\":\"{appId:D}\",\"keyCredentials\":[123]}}",
                $"{{\"id\":\"{objectId:D}\",\"appId\":\"{appId:D}\",\"keyCredentials\":[{{\"type\":\"AsymmetricX509Cert\",\"customKeyIdentifier\":\"!!!bad-base64\"}}]}}",
                $"{{\"id\":\"{objectId:D}\",\"appId\":\"{appId:D}\",\"keyCredentials\":[{{\"type\":\"AsymmetricX509Cert\",\"key\":\"AQIDBA==\"}}]}}"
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
                    handler, _ => CanaryToken, ProofSigner, now);
                check(code == 1 && !ContainsSecretOrTenant(outText, errText, tenantId),
                    $"malformed app JSON rejected: {badPayload}");
            }

            // 13. Timeout / cancellation and HttpRequestException fail closed
            {
                using var timeoutHandler = new MockGraphHandler(_ => throw new TaskCanceledException("simulated timeout " + CanaryToken));
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    timeoutHandler, _ => CanaryToken, ProofSigner, now);
                check(code == 1 &&
                      errText.Contains("timed out or was cancelled", StringComparison.Ordinal) &&
                      !ContainsSecretOrTenant(outText, errText, tenantId),
                    "timeout/cancellation fails closed without leaking token");
            }
            {
                using var netHandler = new MockGraphHandler(_ => throw new HttpRequestException("network fail " + CanaryToken));
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", cer1Path, "--apply"],
                    netHandler, _ => CanaryToken, ProofSigner, now);
                check(code == 1 && !ContainsSecretOrTenant(outText, errText, tenantId),
                    "HttpRequestException fails closed without leaking token");
            }

            // 14. Invalid .cer files rejected fail-closed
            foreach (var badCer in new[] { expiredCerPath, wrongSubjectCerPath, weakCerPath, pfxDisguisedAsCer, Path.Join(tempDir, "missing.cer") })
            {
                using var handler = new MockGraphHandler(_ => throw new InvalidOperationException("should not call"));
                var (code, outText, errText) = await RunGraph(
                    ["graph-register", "--tenant-id", tenantId.ToString("D"), "--app-id", appId.ToString("D"),
                     "--object-id", objectId.ToString("D"), "--cer", badCer],
                    handler, _ => null, ProofSigner, now);
                check(code == 1 && !ContainsSecretOrTenant(outText, errText, tenantId),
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

    private static bool VerifyProofJwt(
        string jwt,
        X509Certificate2 proofCert,
        Guid objectId,
        DateTimeOffset now)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) return false;
        using var headerDoc = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        using var payloadDoc = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        var expectedX5t = Base64Url.EncodeToString(proofCert.GetCertHash(HashAlgorithmName.SHA1));
        if (headerDoc.RootElement.GetProperty("alg").GetString() != "RS256" ||
            headerDoc.RootElement.GetProperty("typ").GetString() != "JWT" ||
            headerDoc.RootElement.GetProperty("x5t").GetString() != expectedX5t)
            return false;
        if (payloadDoc.RootElement.GetProperty("aud").GetString() != GraphKeyRegistration.ProofOfPossessionAudience ||
            payloadDoc.RootElement.GetProperty("iss").GetString() != objectId.ToString("D") ||
            payloadDoc.RootElement.GetProperty("sub").GetString() != objectId.ToString("D") ||
            payloadDoc.RootElement.GetProperty("nbf").GetInt64() != now.ToUnixTimeSeconds() ||
            payloadDoc.RootElement.GetProperty("exp").GetInt64() != now.AddMinutes(5).ToUnixTimeSeconds())
            return false;
        using var pubRsa = proofCert.GetRSAPublicKey()!;
        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var sig = Base64Url.DecodeFromChars(parts[2]);
        return pubRsa.VerifyData(signingInput, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static Task<(int Code, string Out, string Err)> RunGraph(
        string[] args,
        HttpMessageHandler handler,
        Func<bool, string?> tokenProvider,
        Func<string, Guid, DateTimeOffset, string>? proofSigner,
        DateTimeOffset now) =>
        RunGraphWithClock(args, handler, tokenProvider, proofSigner, new MutableTimeProvider(now));

    private static async Task<(int Code, string Out, string Err)> RunGraphWithClock(
        string[] args,
        HttpMessageHandler handler,
        Func<bool, string?> tokenProvider,
        Func<string, Guid, DateTimeOffset, string>? proofSigner,
        TimeProvider timeProvider)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await DevCertProgram.RunGraphAsync(
            args,
            handler,
            (apply, _) => Task.FromResult(tokenProvider(apply)),
            proofSigner,
            stdout,
            stderr,
            timeProvider);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = initialUtcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static bool ContainsSecretOrTenant(string stdout, string stderr, Guid tenantId) =>
        stdout.Contains(CanaryToken, StringComparison.Ordinal) ||
        stderr.Contains(CanaryToken, StringComparison.Ordinal) ||
        stdout.Contains(tenantId.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains(tenantId.ToString("D"), StringComparison.OrdinalIgnoreCase);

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
        var keyB64 = Convert.ToBase64String(cert.Export(X509ContentType.Cert));
        return $"{{\"keyId\":\"{keyId}\",\"type\":\"AsymmetricX509Cert\",\"usage\":\"Verify\",\"displayName\":\"FamilyTree Developer Signing\",\"customKeyIdentifier\":\"{customKeyId}\",\"key\":\"{keyB64}\",\"startDateTime\":\"{start:O}\",\"endDateTime\":\"{end:O}\"}}";
    }

    private sealed class MockGraphHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
