using System.IdentityModel.Tokens.Jwt;
using System.Runtime.CompilerServices;
using System.Security;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FamilyTree.Api;
using FamilyTree.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

internal static class MicrosoftCertificateOidcAssertions
{
    private const string MicrosoftTenantIdClaim =
        "http://schemas.microsoft.com/identity/claims/tenantid";

    [ModuleInitializer]
    internal static void Run()
    {
        RunConsumerGuardAssertions();
        RunReadConfigurationAssertions();
        RunProviderOptionsAssertions();
        RunClientAssertionAndCodeRedemptionAssertions();
        RunMicrosoftTokenValidatedAndSeparationAssertions();
        Console.WriteLine("PASS Microsoft certificate client_assertion, consumer opt-in guard, and tenant separation tests");
    }

    private static void RunConsumerGuardAssertions()
    {
        var orgTenant = Guid.NewGuid();
        var orgIssuer = $"https://login.microsoftonline.com/{orgTenant:D}/v2.0";
        var consumerIssuer = OidcConfigurationGuard.ConsumerMicrosoftIssuer;

        // Default guard rejects consumer tenant issuer and all wildcard segments.
        Expect<ArgumentException>(() => new OidcConfigurationGuard(
            [new TrustedOidcIssuer(consumerIssuer, "synthetic-client")]),
            "default guard must reject consumer Microsoft issuer");
        Expect<ArgumentException>(() => new OidcConfigurationGuard(
            [new TrustedOidcIssuer("https://login.microsoftonline.com/consumers/v2.0", "synthetic-client")],
            allowConsumerMicrosoftTenant: true),
            "consumer opt-in must still reject /consumers wildcard");
        Expect<ArgumentException>(() => new OidcConfigurationGuard(
            [new TrustedOidcIssuer("https://login.microsoftonline.com/common/v2.0", "synthetic-client")],
            allowConsumerMicrosoftTenant: true),
            "consumer opt-in must still reject /common wildcard");
        Expect<ArgumentException>(() => new OidcConfigurationGuard(
            [new TrustedOidcIssuer("https://login.microsoftonline.com/organizations/v2.0", "synthetic-client")],
            allowConsumerMicrosoftTenant: true),
            "consumer opt-in must still reject /organizations wildcard");
        Expect<ArgumentException>(() => new OidcConfigurationGuard(
            [new TrustedOidcIssuer(consumerIssuer.ToUpperInvariant(), "synthetic-client")],
            allowConsumerMicrosoftTenant: true),
            "consumer opt-in requires exact canonical lowercase issuer");

        // Explicit opt-in accepts exact consumer tenant issuer alongside strict validation.
        var consumerGuard = new OidcConfigurationGuard(
            [new TrustedOidcIssuer(consumerIssuer, "consumer-app")],
            allowConsumerMicrosoftTenant: true);
        Check(consumerGuard.IsTrustedVerifiedIssuerAndAudience(consumerIssuer, "consumer-app"),
            "explicit consumer opt-in accepts exact consumer issuer and audience");
        Check(consumerGuard.IsTrustedVerifiedMicrosoftToken(
            consumerIssuer, "consumer-app", OidcConfigurationGuard.ConsumerMicrosoftTenantId.ToString("D")),
            "explicit consumer opt-in accepts matching consumer tid");
        Check(!consumerGuard.IsTrustedVerifiedMicrosoftToken(
            consumerIssuer, "consumer-app", orgTenant.ToString("D")),
            "consumer issuer with org tid rejected");
        Check(!consumerGuard.IsTrustedVerifiedMicrosoftToken(
            consumerIssuer, "other-app", OidcConfigurationGuard.ConsumerMicrosoftTenantId.ToString("D")),
            "consumer issuer with wrong audience rejected");
        Check(!consumerGuard.IsTrustedVerifiedMicrosoftToken(
            orgIssuer, "consumer-app", orgTenant.ToString("D")),
            "org issuer rejected by consumer-only guard");

        var orgGuard = new OidcConfigurationGuard(
            [new TrustedOidcIssuer(orgIssuer, "org-app")]);
        Check(orgGuard.IsTrustedVerifiedMicrosoftToken(orgIssuer, "org-app", orgTenant.ToString("D")),
            "org guard accepts exact org issuer, audience, and tid");
        Check(!orgGuard.IsTrustedVerifiedMicrosoftToken(
            orgIssuer, "org-app", OidcConfigurationGuard.ConsumerMicrosoftTenantId.ToString("D")),
            "org issuer with consumer tid rejected");
        Check(!orgGuard.IsTrustedVerifiedMicrosoftToken(
            orgIssuer, "org-app", Guid.NewGuid().ToString("D")),
            "org issuer with mismatched org tid rejected");
        Check(!orgGuard.IsTrustedVerifiedMicrosoftToken(
            orgIssuer, "org-app", orgTenant.ToString("N")),
            "non-D formatted tid rejected");
        Check(!orgGuard.IsTrustedVerifiedMicrosoftToken(
            orgIssuer, "org-app", null),
            "missing tid rejected");

        var googleGuard = new OidcConfigurationGuard(
            [new TrustedOidcIssuer("https://accounts.google.com", "google-app")]);
        Check(!googleGuard.IsTrustedVerifiedMicrosoftToken(
            "https://accounts.google.com", "google-app", orgTenant.ToString("D")),
            "Google issuer is not a Microsoft token");

        Check(OidcConfigurationGuard.TryGetMicrosoftTenantId(orgIssuer, out var parsedOrg) && parsedOrg == orgTenant,
            "TryGetMicrosoftTenantId parses org issuer");
        Check(OidcConfigurationGuard.TryGetMicrosoftTenantId(consumerIssuer, out var parsedConsumer) &&
              parsedConsumer == OidcConfigurationGuard.ConsumerMicrosoftTenantId,
            "TryGetMicrosoftTenantId parses consumer issuer");
        Check(!OidcConfigurationGuard.TryGetMicrosoftTenantId("https://accounts.google.com", out _),
            "TryGetMicrosoftTenantId rejects Google");
        Check(!OidcConfigurationGuard.TryGetMicrosoftTenantId("https://login.microsoftonline.com/only-one", out _),
            "TryGetMicrosoftTenantId rejects single path segment");
        Check(!OidcConfigurationGuard.TryGetMicrosoftTenantId("https://login.microsoftonline.com/" + orgTenant.ToString("D") + "/v1.0", out _),
            "TryGetMicrosoftTenantId rejects v1.0");
        Check(!OidcConfigurationGuard.TryGetMicrosoftTenantId("https://login.microsoftonline.com:8443/" + orgTenant.ToString("D") + "/v2.0", out _),
            "TryGetMicrosoftTenantId rejects non-default port");
        Check(!OidcConfigurationGuard.TryGetMicrosoftTenantId("https://user@login.microsoftonline.com/" + orgTenant.ToString("D") + "/v2.0", out _),
            "TryGetMicrosoftTenantId rejects userinfo");
        Check(!OidcConfigurationGuard.TryGetMicrosoftTenantId("https://login.microsoftonline.com/" + orgTenant.ToString("D") + "/v2.0#frag", out _),
            "TryGetMicrosoftTenantId rejects fragment");
        Check(!OidcConfigurationGuard.TryGetMicrosoftTenantId(null, out _),
            "TryGetMicrosoftTenantId rejects null");
        Check(OidcConfigurationGuard.IsConsumerMicrosoftIssuer(consumerIssuer),
            "IsConsumerMicrosoftIssuer identifies canonical consumer issuer");
        Check(!OidcConfigurationGuard.IsConsumerMicrosoftIssuer(orgIssuer),
            "IsConsumerMicrosoftIssuer rejects org issuer");
    }

    private static void RunReadConfigurationAssertions()
    {
        static IConfiguration Config(Dictionary<string, string?> values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var orgTenant = Guid.NewGuid().ToString("D");
        var consumerTenant = OidcConfigurationGuard.ConsumerMicrosoftTenantId.ToString("D");
        var thumbprint = new string('a', 40);

        // Certificate-backed org tenant (default PS256)
        var certDefault = InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = orgTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint
        }));
        Check(certDefault.Count == 1 &&
              certDefault[0].CertificateThumbprint == thumbprint.ToUpperInvariant() &&
              certDefault[0].SigningAlgorithm == "PS256" &&
              certDefault[0].ClientSecret == "" &&
              !certDefault[0].AllowConsumerTenant,
            "certificate-backed org Microsoft config defaults to PS256 with empty ClientSecret");

        // Certificate-backed org tenant with explicit RS256 and explicit false consumer flag
        var certRs256 = InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = orgTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint,
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_SIGNING_ALGORITHM"] = "RS256",
            ["FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT"] = "false"
        }));
        Check(certRs256.Count == 1 && certRs256[0].SigningAlgorithm == "RS256",
            "RS256 signing algorithm accepted");

        // Explicit consumer opt-in with certificate
        var consumerCert = InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = consumerTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-consumer-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint,
            ["FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT"] = "true"
        }));
        Check(consumerCert.Count == 1 &&
              consumerCert[0].Authority == OidcConfigurationGuard.ConsumerMicrosoftIssuer &&
              consumerCert[0].AllowConsumerTenant,
            "explicit consumer opt-in config accepted");

        // Zero fallback: combining cert thumbprint and client secret fails closed!
        Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = orgTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_SECRET"] = "synthetic-secret"
        })), "combining certificate and client secret must fail closed");

        // Consumer tenant rejected without explicit opt-in
        Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = consumerTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-consumer-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint
        })), "consumer tenant without opt-in must fail closed");

        // Consumer opt-in flag rejected on org tenant
        Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = orgTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint,
            ["FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT"] = "true"
        })), "consumer opt-in on org tenant must fail closed");

        // Invalid boolean flag rejected
        Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = consumerTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-consumer-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint,
            ["FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT"] = "yes"
        })), "non-boolean allow-consumer setting rejected");

        // Missing both cert and secret fails closed
        Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = orgTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client"
        })), "missing Microsoft credential fails closed");

        // Invalid thumbprints rejected
        foreach (var badThumbprint in new[] { "", "   ", "ABCD", new string('Z', 40) })
        {
            Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
            {
                ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = orgTenant,
                ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client",
                ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = badThumbprint
            })), $"invalid thumbprint rejected: '{badThumbprint}'");
        }

        // Unsupported signing algorithm rejected
        Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = orgTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint,
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_SIGNING_ALGORITHM"] = "HS256"
        })), "HS256 algorithm rejected");

        // Signing algorithm rejected in secret mode
        Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = orgTenant,
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_SECRET"] = "synthetic-secret",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_SIGNING_ALGORITHM"] = "PS256"
        })), "signing algorithm without certificate rejected");

        // Wildcard / empty tenant rejected
        Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = "consumers",
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint,
            ["FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT"] = "true"
        })), "consumers literal tenant rejected");

        Expect<InvalidOperationException>(() => InteractiveOidc.ReadConfiguration(Config(new()
        {
            ["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"] = Guid.Empty.ToString("D"),
            ["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"] = "synthetic-ms-client",
            ["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"] = thumbprint
        })), "empty GUID tenant rejected");
    }

    private static void RunProviderOptionsAssertions()
    {
        var orgTenant = Guid.NewGuid();
        var orgAuthority = $"https://login.microsoftonline.com/{orgTenant:D}/v2.0";
        var thumbprint = new string('B', 40);

        var certProvider = new InteractiveOidc.Provider(
            "microsoft", "MicrosoftOidc", orgAuthority, "synthetic-ms-client", "",
            "/auth/callback/microsoft", thumbprint, "PS256", AllowConsumerTenant: false);

        var options = new OpenIdConnectOptions();
        InteractiveOidc.ConfigureProviderOptions(options, certProvider);
        Check(options.ClientSecret is null &&
              options.UsePkce &&
              options.RequireHttpsMetadata &&
              options.ResponseType == "code" &&
              !options.SaveTokens &&
              options.ProtocolValidator.RequireNonce &&
              options.ProtocolValidator.RequireState &&
              !options.ProtocolValidator.RequireStateValidation &&
              options.CorrelationCookie.HttpOnly &&
              options.CorrelationCookie.SecurePolicy == CookieSecurePolicy.Always &&
              options.NonceCookie.HttpOnly &&
              options.NonceCookie.SecurePolicy == CookieSecurePolicy.Always &&
              options.TokenValidationParameters.ValidateIssuer &&
              options.TokenValidationParameters.ValidIssuer == orgAuthority &&
              options.TokenValidationParameters.ValidateAudience &&
              options.TokenValidationParameters.ValidAudience == "synthetic-ms-client" &&
              options.TokenValidationParameters.ValidateLifetime &&
              options.TokenValidationParameters.RequireSignedTokens &&
              options.TokenValidationParameters.RequireExpirationTime &&
              options.SignInScheme == CookieAuthenticationDefaults.AuthenticationScheme,
            "certificate-backed Microsoft OpenIdConnectOptions enforces PKCE, HTTPS, nonce/state/correlation, exact issuer/audience, and null ClientSecret");

        // Verify ASP.NET Core OpenIdConnectHandler's protocol-validation contract:
        // the handler unprotects state and verifies the correlation cookie before calling
        // ValidateAuthenticationResponse with ProtocolValidationContext.State unset, while
        // ValidateTokenResponse still enforces nonce matching on ID tokens.
        options.ProtocolValidator.ValidateAuthenticationResponse(new OpenIdConnectProtocolValidationContext
        {
            ProtocolMessage = new OpenIdConnectMessage { Code = "synthetic-code", State = "unprotected-state" }
        });
        var nowUtc = DateTime.UtcNow;
        var baseClaims = new[]
        {
            new Claim("sub", "synthetic-sub"),
            new Claim("iat", EpochTime.GetIntDate(nowUtc).ToString())
        };
        var tokenMessage = new OpenIdConnectMessage
        {
            IdToken = "synthetic-id-token",
            AccessToken = "synthetic-access-token"
        };
        var nonce = options.ProtocolValidator.GenerateNonce();
        var validIdToken = new JwtSecurityToken(
            issuer: orgAuthority,
            audience: "synthetic-ms-client",
            claims: [.. baseClaims, new Claim("nonce", nonce)],
            expires: nowUtc.AddMinutes(5));
        options.ProtocolValidator.ValidateTokenResponse(new OpenIdConnectProtocolValidationContext
        {
            ProtocolMessage = tokenMessage,
            ValidatedIdToken = validIdToken,
            Nonce = nonce
        });
        var missingNonceIdToken = new JwtSecurityToken(
            issuer: orgAuthority,
            audience: "synthetic-ms-client",
            claims: baseClaims,
            expires: nowUtc.AddMinutes(5));
        Expect<OpenIdConnectProtocolInvalidNonceException>(() =>
            options.ProtocolValidator.ValidateTokenResponse(new OpenIdConnectProtocolValidationContext
            {
                ProtocolMessage = tokenMessage,
                ValidatedIdToken = missingNonceIdToken,
                Nonce = nonce
            }),
            "missing nonce on ID token must fail protocol validation");

        // Hostile provider combinations fail closed at ConfigureProviderOptions
        var google = new InteractiveOidc.Provider("google", "GoogleOidc",
            "https://accounts.google.com", "google-client", "google-secret", "/auth/callback/google");
        var hostile = new[]
        {
            google with { CertificateThumbprint = thumbprint },
            google with { SigningAlgorithm = "PS256" },
            google with { AllowConsumerTenant = true },
            certProvider with { ClientSecret = "fallback-secret" },
            certProvider with { ClientSecret = "   " },
            certProvider with { CertificateThumbprint = null, ClientSecret = "" },
            certProvider with { CertificateThumbprint = "short" },
            certProvider with { SigningAlgorithm = "none" },
            certProvider with { CertificateThumbprint = null, ClientSecret = "secret", SigningAlgorithm = "PS256" },
            certProvider with { AllowConsumerTenant = true },
            certProvider with { Authority = OidcConfigurationGuard.ConsumerMicrosoftIssuer, AllowConsumerTenant = false }
        };
        foreach (var bad in hostile)
        {
            Expect<ArgumentException>(() =>
                InteractiveOidc.ConfigureProviderOptions(new OpenIdConnectOptions(), bad),
                "hostile provider option combination must be rejected");
        }
    }

    private static void RunClientAssertionAndCodeRedemptionAssertions()
    {
        var orgTenant = Guid.NewGuid();
        var orgAuthority = $"https://login.microsoftonline.com/{orgTenant:D}/v2.0";
        var expectedTokenEndpoint = MicrosoftClientAssertion.ExpectedTokenEndpoint(orgAuthority);
        var utcNow = DateTimeOffset.UtcNow;
        var now = new DateTimeOffset(
            utcNow.Year, utcNow.Month, utcNow.Day, utcNow.Hour, utcNow.Minute, utcNow.Second, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);

        using var rsa = RSA.Create(2048);
        using var validCert = CreateRsaCert(rsa, now.AddMinutes(-5), now.AddDays(90));
        var publicOnlyBytes = validCert.Export(X509ContentType.Cert);
        using var publicOnlyCert = X509CertificateLoader.LoadCertificate(publicOnlyBytes);
        using var expiredCert = CreateRsaCert(rsa, now.AddDays(-60), now.AddMinutes(-1));
        using var notYetValidCert = CreateRsaCert(rsa, now.AddMinutes(10), now.AddDays(30));
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ecdsaCert = CreateEcdsaCert(ecdsa, now.AddMinutes(-5), now.AddDays(30));
        using var weakRsa = RSA.Create(1024);
        using var weakRsaCert = CreateRsaCert(weakRsa, now.AddMinutes(-5), now.AddDays(30));

        // Valid PS256 and RS256 code redemption with cryptographic public-key verification
        foreach (var alg in new[] { "PS256", "RS256" })
        {
            var provider = new InteractiveOidc.Provider(
                "microsoft", "MicrosoftOidc", orgAuthority, "synthetic-ms-client", "",
                "/auth/callback/microsoft", validCert.Thumbprint.ToLowerInvariant(), alg, false);
            var store = new InMemoryCertificateStore([validCert]);
            var options = new OpenIdConnectOptions
            {
                Configuration = new OpenIdConnectConfiguration { TokenEndpoint = expectedTokenEndpoint }
            };
            InteractiveOidc.ConfigureProviderOptions(options, provider, store, clock);

            var context = CreateAuthCodeContext(options, provider, code: "synthetic-code", codeVerifier: "synthetic-pkce-verifier");
            context.TokenEndpointRequest!.ClientSecret = "attempted-injected-secret";
            options.Events.OnAuthorizationCodeReceived(context).GetAwaiter().GetResult();

            Check(context.Result?.Failure is null, $"valid {alg} cert assertion succeeds");
            Check(context.TokenEndpointRequest.ClientSecret is null, $"valid {alg} clears ClientSecret");
            Check(context.TokenEndpointRequest.ClientAssertionType == MicrosoftClientAssertion.JwtBearerAssertionType,
                $"valid {alg} sets jwt-bearer assertion type");
            var jwt = context.TokenEndpointRequest.ClientAssertion;
            Check(!string.IsNullOrWhiteSpace(jwt), $"valid {alg} emits signed client_assertion");

            // Verify JWT header, claims, and cryptographic signature with public certificate only!
            var handler = new JsonWebTokenHandler();
            var parsed = handler.ReadJsonWebToken(jwt);
            var expectedX5t = Base64UrlEncoder.Encode(validCert.GetCertHash(HashAlgorithmName.SHA1));
            var expectedX5tS256 = Base64UrlEncoder.Encode(validCert.GetCertHash(HashAlgorithmName.SHA256));
            Check(parsed.Alg == alg, $"JWT header alg is {alg}");
            Check(parsed.Typ == "JWT", "JWT header typ is JWT");
            Check(parsed.TryGetHeaderValue<string>("x5t", out var x5t) && x5t == expectedX5t,
                $"JWT header x5t matches SHA-1 thumbprint ({alg})");
            Check(parsed.TryGetHeaderValue<string>("x5t#S256", out var x5tS256) && x5tS256 == expectedX5tS256,
                $"JWT header x5t#S256 matches SHA-256 thumbprint ({alg})");
            Check(parsed.Issuer == "synthetic-ms-client" &&
                  parsed.Subject == "synthetic-ms-client" &&
                  parsed.Audiences.SequenceEqual([expectedTokenEndpoint]) &&
                  Guid.TryParse(parsed.Id, out var jti) && jti != Guid.Empty &&
                  parsed.ValidFrom == now.UtcDateTime &&
                  parsed.ValidTo == now.AddMinutes(5).UtcDateTime,
                $"JWT payload claims match RFC 7523 / Entra spec ({alg})");

            var syncValidator = new JwtSecurityTokenHandler();
            var validatedPrincipal = syncValidator.ValidateToken(jwt, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = "synthetic-ms-client",
                ValidateAudience = true,
                ValidAudience = expectedTokenEndpoint,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new X509SecurityKey(publicOnlyCert),
                ValidateLifetime = true,
                ValidAlgorithms = [alg]
            }, out var validatedToken);
            Check(validatedPrincipal.Identity?.IsAuthenticated == true && validatedToken is JwtSecurityToken,
                $"public .cer verifies {alg} client_assertion signature");
        }

        // Verify ConfigurationManager path when options.Configuration is null
        {
            var provider = new InteractiveOidc.Provider(
                "microsoft", "MicrosoftOidc", orgAuthority, "synthetic-ms-client", "",
                "/auth/callback/microsoft", validCert.Thumbprint, null, false);
            var store = new InMemoryCertificateStore([validCert]);
            var options = new OpenIdConnectOptions
            {
                ConfigurationManager = new StaticConfigurationManager(
                    new OpenIdConnectConfiguration { TokenEndpoint = expectedTokenEndpoint })
            };
            InteractiveOidc.ConfigureProviderOptions(options, provider, store, clock);
            var context = CreateAuthCodeContext(options, provider, code: "synthetic-code", codeVerifier: "synthetic-pkce-verifier");
            options.Events.OnAuthorizationCodeReceived(context).GetAwaiter().GetResult();
            Check(context.Result?.Failure is null && !string.IsNullOrWhiteSpace(context.TokenEndpointRequest!.ClientAssertion),
                "ConfigurationManager token endpoint resolution succeeds");
        }

        // Fail-closed scenarios: ZERO fallback to client secret!
        void AssertCodeRedemptionFailsClosed(
            string thumbprint,
            IMicrosoftClientCertificateStore store,
            OpenIdConnectConfiguration? oidcConfig,
            string? code,
            string? verifier,
            bool nullRequest,
            string scenario)
        {
            var provider = new InteractiveOidc.Provider(
                "microsoft", "MicrosoftOidc", orgAuthority, "synthetic-ms-client", "",
                "/auth/callback/microsoft", thumbprint, "PS256", false);
            var options = new OpenIdConnectOptions { Configuration = oidcConfig };
            InteractiveOidc.ConfigureProviderOptions(options, provider, store, clock);
            var context = CreateAuthCodeContext(options, provider, code, verifier, nullRequest);
            if (context.TokenEndpointRequest is not null)
                context.TokenEndpointRequest.ClientSecret = "must-be-cleared";
            options.Events.OnAuthorizationCodeReceived(context).GetAwaiter().GetResult();
            Check(context.Result?.Failure is not null, $"fail-closed: {scenario}");
            if (context.TokenEndpointRequest is not null)
            {
                Check(context.TokenEndpointRequest.ClientSecret is null &&
                      context.TokenEndpointRequest.ClientAssertion is null &&
                      context.TokenEndpointRequest.ClientAssertionType is null,
                    $"zero client_secret fallback and cleared assertion: {scenario}");
            }
        }

        var validConfig = new OpenIdConnectConfiguration { TokenEndpoint = expectedTokenEndpoint };
        AssertCodeRedemptionFailsClosed(validCert.Thumbprint, new InMemoryCertificateStore([]),
            validConfig, "code", "verifier", false, "missing certificate");
        AssertCodeRedemptionFailsClosed(validCert.Thumbprint, new InMemoryCertificateStore([validCert, validCert]),
            validConfig, "code", "verifier", false, "ambiguous duplicate certificate");
        AssertCodeRedemptionFailsClosed(expiredCert.Thumbprint, new InMemoryCertificateStore([expiredCert]),
            validConfig, "code", "verifier", false, "expired certificate");
        AssertCodeRedemptionFailsClosed(notYetValidCert.Thumbprint, new InMemoryCertificateStore([notYetValidCert]),
            validConfig, "code", "verifier", false, "not-yet-valid certificate");
        AssertCodeRedemptionFailsClosed(publicOnlyCert.Thumbprint, new InMemoryCertificateStore([publicOnlyCert]),
            validConfig, "code", "verifier", false, "missing private key");
        AssertCodeRedemptionFailsClosed(ecdsaCert.Thumbprint, new InMemoryCertificateStore([ecdsaCert]),
            validConfig, "code", "verifier", false, "non-RSA ECDSA certificate");
        AssertCodeRedemptionFailsClosed(weakRsaCert.Thumbprint, new InMemoryCertificateStore([weakRsaCert]),
            validConfig, "code", "verifier", false, "weak 1024-bit RSA key");
        AssertCodeRedemptionFailsClosed(validCert.Thumbprint, new InMemoryCertificateStore([validCert]),
            new OpenIdConnectConfiguration { TokenEndpoint = "https://attacker.invalid/oauth2/v2.0/token" },
            "code", "verifier", false, "attacker token endpoint from discovery");
        AssertCodeRedemptionFailsClosed(validCert.Thumbprint, new InMemoryCertificateStore([validCert]),
            new OpenIdConnectConfiguration { TokenEndpoint = $"https://login.microsoftonline.com/{Guid.NewGuid():D}/oauth2/v2.0/token" },
            "code", "verifier", false, "wrong-tenant token endpoint from discovery");
        AssertCodeRedemptionFailsClosed(validCert.Thumbprint, new InMemoryCertificateStore([validCert]),
            null, "code", "verifier", false, "missing discovery configuration");
        AssertCodeRedemptionFailsClosed(validCert.Thumbprint, new InMemoryCertificateStore([validCert]),
            validConfig, "", "verifier", false, "missing authorization code");
        AssertCodeRedemptionFailsClosed(validCert.Thumbprint, new InMemoryCertificateStore([validCert]),
            validConfig, "code", "", false, "missing PKCE code_verifier");
        AssertCodeRedemptionFailsClosed(validCert.Thumbprint, new InMemoryCertificateStore([validCert]),
            validConfig, "code", "verifier", true, "null TokenEndpointRequest");

        // Direct MicrosoftClientAssertion guard checks
        var validProvider = new InteractiveOidc.Provider(
            "microsoft", "MicrosoftOidc", orgAuthority, "synthetic-ms-client", "",
            "/auth/callback/microsoft", validCert.Thumbprint, "PS256", false);
        var validStore = new InMemoryCertificateStore([validCert]);
        Expect<ArgumentNullException>(() =>
            MicrosoftClientAssertion.CreateJwtAssertion(null!, expectedTokenEndpoint, validStore, clock),
            "null provider rejected");
        Expect<ArgumentNullException>(() =>
            MicrosoftClientAssertion.CreateJwtAssertion(validProvider, expectedTokenEndpoint, null!, clock),
            "null store rejected");
        Expect<ArgumentException>(() =>
            MicrosoftClientAssertion.CreateJwtAssertion(validProvider with { Name = "google" }, expectedTokenEndpoint, validStore, clock),
            "non-Microsoft provider rejected");
        Expect<ArgumentException>(() =>
            MicrosoftClientAssertion.CreateJwtAssertion(validProvider with { ClientSecret = "secret" }, expectedTokenEndpoint, validStore, clock),
            "provider with ClientSecret rejected");
        Expect<ArgumentException>(() =>
            MicrosoftClientAssertion.CreateJwtAssertion(validProvider with { SigningAlgorithm = "HS256" }, expectedTokenEndpoint, validStore, clock),
            "unsupported signing algorithm rejected");
        Expect<ArgumentException>(() =>
            MicrosoftClientAssertion.ExpectedTokenEndpoint("https://login.microsoftonline.com/common/v2.0"),
            "wildcard authority rejected by ExpectedTokenEndpoint");
        Expect<SecurityException>(() =>
            MicrosoftClientAssertion.CreateJwtAssertion(validProvider, "https://attacker.invalid/token", validStore, clock),
            "mismatched token endpoint throws SecurityException");

        // Exercise default CurrentUser\My store path (fails closed on missing synthetic thumbprint on any OS)
        var missingThumbprint = new string('0', 40);
        var defaultStoreFailedClosed = false;
        try
        {
            _ = MicrosoftClientAssertion.CreateJwtAssertion(
                validProvider with { CertificateThumbprint = missingThumbprint },
                expectedTokenEndpoint,
                CurrentUserMyCertificateStore.Instance,
                timeProvider: null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or CryptographicException)
        {
            defaultStoreFailedClosed = true;
        }
        Check(defaultStoreFailedClosed, "default CurrentUser/My store fails closed for nonexistent thumbprint");
    }

    private static void RunMicrosoftTokenValidatedAndSeparationAssertions()
    {
        var orgTenant = Guid.NewGuid();
        var orgAuthority = $"https://login.microsoftonline.com/{orgTenant:D}/v2.0";
        var consumerTenant = OidcConfigurationGuard.ConsumerMicrosoftTenantId;
        var consumerAuthority = OidcConfigurationGuard.ConsumerMicrosoftIssuer;
        var thumbprint = new string('C', 40);

        var orgProvider = new InteractiveOidc.Provider(
            "microsoft", "MicrosoftOidc", orgAuthority, "org-client-id", "",
            "/auth/callback/microsoft", thumbprint, "PS256", AllowConsumerTenant: false);
        var consumerProvider = new InteractiveOidc.Provider(
            "microsoft", "MicrosoftOidc", consumerAuthority, "consumer-client-id", "",
            "/auth/callback/microsoft", thumbprint, "PS256", AllowConsumerTenant: true);

        var orgOptions = new OpenIdConnectOptions();
        InteractiveOidc.ConfigureProviderOptions(orgOptions, orgProvider);
        var consumerOptions = new OpenIdConnectOptions();
        InteractiveOidc.ConfigureProviderOptions(consumerOptions, consumerProvider);

        // Valid org token (raw sub + raw tid)
        var orgPrincipal = ValidateTokenCallback(orgOptions, orgProvider,
            [new Claim("sub", "shared-synthetic-subject"), new Claim("tid", orgTenant.ToString("D"))],
            orgAuthority, ["org-client-id"], expectSuccess: true, "valid org raw tid");

        // Valid org token (mapped NameIdentifier + mapped tenantid)
        _ = ValidateTokenCallback(orgOptions, orgProvider,
            [new Claim(ClaimTypes.NameIdentifier, "mapped-subject"), new Claim(MicrosoftTenantIdClaim, orgTenant.ToString("D"))],
            orgAuthority, ["org-client-id"], expectSuccess: true, "valid org mapped tenantid");

        // Valid consumer opt-in token
        var consumerPrincipal = ValidateTokenCallback(consumerOptions, consumerProvider,
            [new Claim("sub", "shared-synthetic-subject"), new Claim("tid", consumerTenant.ToString("D"))],
            consumerAuthority, ["consumer-client-id"], expectSuccess: true, "valid consumer opt-in token");

        // Tenant + subject separation: identical subject across org vs consumer stays strictly isolated!
        Check(VerifiedOidcSession.IsVerifiedOidcCookiePrincipal(orgPrincipal, [orgProvider]),
            "org principal valid for org provider");
        Check(!VerifiedOidcSession.IsVerifiedOidcCookiePrincipal(orgPrincipal, [consumerProvider]),
            "org principal rejected by consumer provider");
        Check(VerifiedOidcSession.IsVerifiedOidcCookiePrincipal(consumerPrincipal, [consumerProvider]),
            "consumer principal valid for consumer provider");
        Check(!VerifiedOidcSession.IsVerifiedOidcCookiePrincipal(consumerPrincipal, [orgProvider]),
            "consumer principal rejected by org provider");

        // Adversarial cross-tenant, consumer-confusion, and audience failures
        _ = ValidateTokenCallback(orgOptions, orgProvider,
            [new Claim("sub", "s"), new Claim("tid", consumerTenant.ToString("D"))],
            orgAuthority, ["org-client-id"], expectSuccess: false, "org issuer with consumer tid");
        _ = ValidateTokenCallback(orgOptions, orgProvider,
            [new Claim("sub", "s"), new Claim("tid", consumerTenant.ToString("D"))],
            consumerAuthority, ["org-client-id"], expectSuccess: false, "consumer token replayed against org provider");
        _ = ValidateTokenCallback(consumerOptions, consumerProvider,
            [new Claim("sub", "s"), new Claim("tid", orgTenant.ToString("D"))],
            orgAuthority, ["consumer-client-id"], expectSuccess: false, "org token replayed against consumer provider");
        _ = ValidateTokenCallback(consumerOptions, consumerProvider,
            [new Claim("sub", "s"), new Claim("tid", orgTenant.ToString("D"))],
            consumerAuthority, ["consumer-client-id"], expectSuccess: false, "consumer issuer with org tid");
        _ = ValidateTokenCallback(orgOptions, orgProvider,
            [new Claim("sub", "s"), new Claim("tid", orgTenant.ToString("D"))],
            orgAuthority, ["wrong-audience"], expectSuccess: false, "wrong audience");
        _ = ValidateTokenCallback(orgOptions, orgProvider,
            [new Claim("sub", "s"), new Claim("tid", orgTenant.ToString("D"))],
            orgAuthority, ["org-client-id", "extra-audience"], expectSuccess: false, "multiple audiences");
        _ = ValidateTokenCallback(orgOptions, orgProvider,
            [new Claim("sub", "s"), new Claim("tid", orgTenant.ToString("D"))],
            orgAuthority, [], expectSuccess: false, "missing audience");
        _ = ValidateTokenCallback(orgOptions, orgProvider,
            [new Claim("sub", "s")],
            orgAuthority, ["org-client-id"], expectSuccess: false, "missing tid claim");
        _ = ValidateTokenCallback(orgOptions, orgProvider,
            [new Claim("sub", "s"), new Claim("tid", orgTenant.ToString("D")), new Claim(MicrosoftTenantIdClaim, consumerTenant.ToString("D"))],
            orgAuthority, ["org-client-id"], expectSuccess: false, "conflicting raw and mapped tid claims");
    }

    private static ClaimsPrincipal ValidateTokenCallback(
        OpenIdConnectOptions options,
        InteractiveOidc.Provider provider,
        Claim[] claims,
        string issuer,
        string[] audiences,
        bool expectSuccess,
        string scenario)
    {
        var scheme = new AuthenticationScheme(provider.Scheme, provider.Scheme, typeof(OpenIdConnectHandler));
        var identity = new ClaimsIdentity(claims, "OIDC");
        var principal = new ClaimsPrincipal(identity);
        var tokenClaims = audiences.Select(a => new Claim("aud", a)).ToList();
        var context = new TokenValidatedContext(new DefaultHttpContext(),
            scheme, options, principal, new AuthenticationProperties())
        {
            SecurityToken = new JwtSecurityToken(issuer: issuer, claims: tokenClaims)
        };
        options.Events.OnTokenValidated(context).GetAwaiter().GetResult();
        Check((context.Result?.Failure is null) == expectSuccess, $"OnTokenValidated: {scenario}");
        return principal;
    }

    private static AuthorizationCodeReceivedContext CreateAuthCodeContext(
        OpenIdConnectOptions options,
        InteractiveOidc.Provider provider,
        string? code,
        string? codeVerifier,
        bool nullRequest = false)
    {
        var scheme = new AuthenticationScheme(provider.Scheme, provider.Scheme, typeof(OpenIdConnectHandler));
        var context = new AuthorizationCodeReceivedContext(
            new DefaultHttpContext(), scheme, options, new AuthenticationProperties());
        if (!nullRequest)
        {
            context.TokenEndpointRequest = new OpenIdConnectMessage
            {
                Code = code,
                Parameters = { ["code_verifier"] = codeVerifier ?? "" }
            };
            if (!string.IsNullOrEmpty(codeVerifier))
                context.TokenEndpointRequest.SetParameter("code_verifier", codeVerifier);
        }
        return context;
    }

    private static X509Certificate2 CreateRsaCert(RSA rsa, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var req = new CertificateRequest("CN=FamilyTree Synthetic OIDC Test", rsa,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(notBefore, notAfter);
    }

    private static X509Certificate2 CreateEcdsaCert(ECDsa ecdsa, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var req = new CertificateRequest("CN=FamilyTree Synthetic ECDSA Test", ecdsa, HashAlgorithmName.SHA256);
        return req.CreateSelfSigned(notBefore, notAfter);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Expect<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(message);
    }

    private sealed class InMemoryCertificateStore(X509Certificate2[] templates) : IMicrosoftClientCertificateStore
    {
        public X509Certificate2Collection LoadCurrentUserMyCertificates()
        {
            var collection = new X509Certificate2Collection();
            foreach (var cert in templates)
            {
                if (cert.HasPrivateKey)
                {
                    var pfx = cert.Export(X509ContentType.Pfx);
                    collection.Add(X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable));
                }
                else
                {
                    collection.Add(X509CertificateLoader.LoadCertificate(cert.Export(X509ContentType.Cert)));
                }
            }
            return collection;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StaticConfigurationManager(OpenIdConnectConfiguration config)
        : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel) =>
            Task.FromResult(config);
        public void RequestRefresh() { }
    }
}
