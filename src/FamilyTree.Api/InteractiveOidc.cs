using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using FamilyTree.Domain;
using System.Security;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FamilyTree.Api;

/// <summary>
/// Resolves X.509 certificates from <c>CurrentUser\My</c> for Microsoft
/// confidential-client JWT assertions. Tests inject an in-memory store.
/// </summary>
public interface IMicrosoftClientCertificateStore
{
    X509Certificate2Collection LoadCurrentUserMyCertificates();
}

internal sealed class CurrentUserMyCertificateStore : IMicrosoftClientCertificateStore
{
    public static CurrentUserMyCertificateStore Instance { get; } = new();

    public X509Certificate2Collection LoadCurrentUserMyCertificates()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        return store.Certificates;
    }
}

/// <summary>
/// Builds short-lived RFC 7523 / Microsoft Entra ID confidential-client JWT
/// assertions (<c>client_assertion</c>) signed by an explicit <c>CurrentUser\My</c>
/// RSA certificate with <c>x5t</c> and <c>x5t#S256</c> headers. Never falls back
/// to a client secret.
/// </summary>
public static class MicrosoftClientAssertion
{
    public const string JwtBearerAssertionType =
        "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";

    public const string DefaultSigningAlgorithm = SecurityAlgorithms.RsaSsaPssSha256;

    public static bool IsValidThumbprint(string? thumbprint) =>
        thumbprint is not null &&
        thumbprint.Length == 40 &&
        thumbprint.All(char.IsAsciiHexDigit);

    public static bool IsSupportedSigningAlgorithm(string? algorithm) =>
        algorithm is SecurityAlgorithms.RsaSha256 or SecurityAlgorithms.RsaSsaPssSha256;

    public static string ExpectedTokenEndpoint(string authority)
    {
        if (!OidcConfigurationGuard.TryGetMicrosoftTenantId(authority, out var tenantId))
            throw new ArgumentException("A canonical Microsoft tenant authority is required.", nameof(authority));
        return $"https://login.microsoftonline.com/{tenantId:D}/oauth2/v2.0/token";
    }

    public static string CreateJwtAssertion(
        InteractiveOidc.Provider provider,
        string tokenEndpoint,
        IMicrosoftClientCertificateStore certificateStore,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(certificateStore);
        if (provider.Name != "microsoft" ||
            string.IsNullOrWhiteSpace(provider.ClientId) ||
            !string.IsNullOrEmpty(provider.ClientSecret) ||
            !IsValidThumbprint(provider.CertificateThumbprint))
            throw new ArgumentException("Microsoft certificate provider configuration is invalid.", nameof(provider));

        var algorithm = provider.SigningAlgorithm ?? DefaultSigningAlgorithm;
        if (!IsSupportedSigningAlgorithm(algorithm))
            throw new ArgumentException("Unsupported Microsoft client assertion signing algorithm.", nameof(provider));

        var expectedEndpoint = ExpectedTokenEndpoint(provider.Authority);
        if (!string.Equals(tokenEndpoint, expectedEndpoint, StringComparison.Ordinal))
            throw new SecurityException("Microsoft token endpoint does not match the configured tenant.");

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        using var ownedCertificates = new DisposableCertificateCollection(
            certificateStore.LoadCurrentUserMyCertificates());
        var matches = ownedCertificates.Certificates.Cast<X509Certificate2>()
            .Where(c => string.Equals(c.Thumbprint, provider.CertificateThumbprint,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 0)
            throw new InvalidOperationException("Configured Microsoft client certificate was not found.");
        if (matches.Length > 1)
            throw new InvalidOperationException("Ambiguous Microsoft client certificate match.");

        var cert = matches[0];
        if (now < cert.NotBefore.ToUniversalTime() || now >= cert.NotAfter.ToUniversalTime())
            throw new InvalidOperationException("Configured Microsoft client certificate is expired or not yet valid.");
        if (!cert.HasPrivateKey)
            throw new InvalidOperationException("Configured Microsoft client certificate has no private key.");

        using var rsa = cert.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("Configured Microsoft client certificate requires an RSA private key.");
        if (rsa.KeySize < 2048)
            throw new InvalidOperationException("Configured Microsoft client certificate RSA key size is too small.");

        var x5tS256 = Base64UrlEncoder.Encode(cert.GetCertHash(HashAlgorithmName.SHA256));
        var signingKey = new X509SecurityKey(cert)
        {
            CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
        };
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = provider.ClientId,
            Audience = tokenEndpoint,
            TokenType = "JWT",
            NotBefore = now.UtcDateTime,
            IssuedAt = now.UtcDateTime,
            Expires = now.AddMinutes(5).UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = provider.ClientId,
                ["jti"] = Guid.NewGuid().ToString("D")
            },
            AdditionalHeaderClaims = new Dictionary<string, object>
            {
                ["x5t#S256"] = x5tS256
            },
            SigningCredentials = new SigningCredentials(signingKey, algorithm)
        };
        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        return handler.CreateToken(descriptor);
    }

    private sealed class DisposableCertificateCollection(X509Certificate2Collection certificates) : IDisposable
    {
        public X509Certificate2Collection Certificates { get; } = certificates;

        public void Dispose()
        {
            foreach (var cert in Certificates)
                cert.Dispose();
        }
    }
}

/// <summary>
/// Interactive OIDC login is NOT a family membership. Even successful
/// authentication must never bypass the pre-MVP private API boundary.
/// </summary>
public static class InteractiveOidc
{
    private const string MicrosoftTenantIdClaim =
        "http://schemas.microsoft.com/identity/claims/tenantid";

    public sealed record Provider(
        string Name,
        string Scheme,
        string Authority,
        string ClientId,
        string ClientSecret,
        string Callback,
        string? CertificateThumbprint = null,
        string? SigningAlgorithm = null,
        bool AllowConsumerTenant = false);

    public static IReadOnlyList<Provider> Configure(WebApplicationBuilder builder)
    {
        var providers = ReadConfiguration(builder.Configuration);
        var auth = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(ConfigureCookieOptions);
        builder.Services.AddAuthorization();
        foreach (var provider in providers)
        {
            // Maintained ASP.NET Core OIDC middleware performs actual token validation.
            auth.AddOpenIdConnect(provider.Scheme, options =>
                ConfigureProviderOptions(options, provider));
        }
        return providers;
    }

    /// <summary>Pure configuration seam for negative-case unit tests.</summary>
    public static void ConfigureCookieOptions(CookieAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Cookie.Name = "__Host-FamilyTreeSession";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.Path = "/";
        options.SlidingExpiration = false;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    }

    /// <summary>Provider config does not authenticate users on its own.</summary>
    public static void ConfigureProviderOptions(
        OpenIdConnectOptions options,
        Provider provider,
        IMicrosoftClientCertificateStore? certificateStore = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(provider.ClientId))
            throw new ArgumentException("OIDC provider configuration is incomplete.", nameof(provider));

        var isGoogle = provider.Name == "google" && provider.Scheme == "GoogleOidc" &&
            provider.Authority == "https://accounts.google.com" &&
            provider.Callback == "/auth/callback/google";
        var isMicrosoft = provider.Name == "microsoft" && provider.Scheme == "MicrosoftOidc" &&
            provider.Callback == "/auth/callback/microsoft" &&
            provider.Authority is not null && provider.Authority.StartsWith("https://login.microsoftonline.com/",
                StringComparison.Ordinal);
        if (!isGoogle && !isMicrosoft)
            throw new ArgumentException("OIDC provider is not recognized.", nameof(provider));

        var useCertificateAssertion = false;
        if (isGoogle)
        {
            if (string.IsNullOrWhiteSpace(provider.ClientSecret) ||
                provider.CertificateThumbprint is not null ||
                provider.SigningAlgorithm is not null ||
                provider.AllowConsumerTenant)
                throw new ArgumentException("OIDC provider configuration is incomplete.", nameof(provider));
        }
        else
        {
            var hasCert = provider.CertificateThumbprint is not null;
            var hasSecret = !string.IsNullOrWhiteSpace(provider.ClientSecret);
            if (hasCert && !string.IsNullOrEmpty(provider.ClientSecret))
                throw new ArgumentException("Microsoft OIDC cannot combine certificate and client-secret credentials.", nameof(provider));
            if (!hasCert && !hasSecret)
                throw new ArgumentException("OIDC provider configuration is incomplete.", nameof(provider));
            if (hasCert)
            {
                if (!MicrosoftClientAssertion.IsValidThumbprint(provider.CertificateThumbprint) ||
                    (provider.SigningAlgorithm is not null &&
                     !MicrosoftClientAssertion.IsSupportedSigningAlgorithm(provider.SigningAlgorithm)))
                    throw new ArgumentException("Microsoft certificate configuration is invalid.", nameof(provider));
                useCertificateAssertion = true;
            }
            else if (provider.SigningAlgorithm is not null)
            {
                throw new ArgumentException("Microsoft signing algorithm requires a client certificate.", nameof(provider));
            }

            if (provider.AllowConsumerTenant &&
                !OidcConfigurationGuard.IsConsumerMicrosoftIssuer(provider.Authority))
                throw new ArgumentException("Consumer Microsoft opt-in requires the consumer tenant issuer.", nameof(provider));
        }

        // Defense-in-depth: require provider-specific exact trusted issuer and
        // audience even when callers bypass ReadConfiguration in tests.
        var guard = new OidcConfigurationGuard(
            [new TrustedOidcIssuer(provider.Authority!, provider.ClientId)],
            provider.AllowConsumerTenant);
        options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.Authority = provider.Authority;
        options.ClientId = provider.ClientId;
        options.ClientSecret = useCertificateAssertion ? null : provider.ClientSecret;
        options.CallbackPath = provider.Callback;
        options.ResponseType = "code";
        options.UsePkce = true;
        options.RequireHttpsMetadata = true;
        options.SaveTokens = false;
        options.ProtocolValidator.RequireNonce = true;
        options.ProtocolValidator.RequireState = true;
        // Preserve ASP.NET Core OpenIdConnectHandler's state validation flow:
        // the handler unprotects state and verifies the correlation cookie itself
        // without populating OpenIdConnectProtocolValidationContext.State.
        options.ProtocolValidator.RequireStateValidation = false;
        options.CorrelationCookie.HttpOnly = true;
        options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
        options.NonceCookie.HttpOnly = true;
        options.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;
        options.TokenValidationParameters.ValidateIssuer = true;
        options.TokenValidationParameters.ValidIssuer = provider.Authority;
        options.TokenValidationParameters.ValidateAudience = true;
        options.TokenValidationParameters.ValidAudience = provider.ClientId;
        options.TokenValidationParameters.ValidateLifetime = true;
        options.TokenValidationParameters.RequireSignedTokens = true;
        options.TokenValidationParameters.RequireExpirationTime = true;

        if (useCertificateAssertion)
        {
            var store = certificateStore ?? CurrentUserMyCertificateStore.Instance;
            options.Events.OnAuthorizationCodeReceived = async context =>
            {
                if (context.TokenEndpointRequest is null ||
                    string.IsNullOrWhiteSpace(context.TokenEndpointRequest.Code) ||
                    string.IsNullOrWhiteSpace(context.TokenEndpointRequest.GetParameter("code_verifier")))
                {
                    ClearAssertionFields(context);
                    context.Fail("Microsoft PKCE authorization code redemption parameters are incomplete.");
                    return;
                }

                // Never fall back to a client secret under any condition.
                context.TokenEndpointRequest.ClientSecret = null;
                try
                {
                    var oidcConfig = context.Options.Configuration
                        ?? (context.Options.ConfigurationManager is not null
                            ? await context.Options.ConfigurationManager.GetConfigurationAsync(
                                context.HttpContext.RequestAborted)
                            : null);
                    var tokenEndpoint = oidcConfig?.TokenEndpoint ?? "";
                    var assertion = MicrosoftClientAssertion.CreateJwtAssertion(
                        provider, tokenEndpoint, store, timeProvider);
                    context.TokenEndpointRequest.ClientAssertionType =
                        MicrosoftClientAssertion.JwtBearerAssertionType;
                    context.TokenEndpointRequest.ClientAssertion = assertion;
                    context.TokenEndpointRequest.ClientSecret = null;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                    or CryptographicException or SecurityException)
                {
                    ClearAssertionFields(context);
                    context.Fail("Microsoft client certificate assertion failed.");
                }
            };
        }

        options.Events.OnTokenValidated = context =>
        {
            // Framework token verification precedes this callback. Do not
            // let caller-supplied headers/claims construct a trusted session.
            if (context.Principal?.Identity is not ClaimsIdentity identity)
            {
                context.Fail("Verified OIDC identity required.");
                return Task.CompletedTask;
            }
            // Some handlers map sub into NameIdentifier. Never silently prefer
            // one if both exist and disagree; that would bind another identity.
            if (!TryReadUniqueClaim(context.Principal, "sub", ClaimTypes.NameIdentifier, out var subject))
            {
                context.Fail("Unique OIDC subject required.");
                return Task.CompletedTask;
            }
            if (isMicrosoft)
            {
                var audiences = context.SecurityToken?.Audiences?.ToArray() ?? [];
                if (audiences.Length != 1 ||
                    !TryReadUniqueClaim(context.Principal, "tid", MicrosoftTenantIdClaim, out var tenantId) ||
                    !guard.IsTrustedVerifiedMicrosoftToken(
                        context.SecurityToken?.Issuer, audiences[0], tenantId))
                {
                    context.Fail("Verified Microsoft issuer, audience, and tenant required.");
                    return Task.CompletedTask;
                }
            }
            try
            {
                VerifiedOidcSession.Stamp(identity, provider,
                    context.SecurityToken?.Issuer, subject);
            }
            catch (SecurityException)
            {
                context.Fail("OIDC subject binding denied.");
            }
            return Task.CompletedTask;
        };
        options.Events.OnRemoteFailure = context =>
        {
            context.HandleResponse();
            context.Response.Redirect("/auth/error");
            return Task.CompletedTask;
        };
    }

    private static void ClearAssertionFields(AuthorizationCodeReceivedContext context)
    {
        if (context.TokenEndpointRequest is null) return;
        context.TokenEndpointRequest.ClientSecret = null;
        context.TokenEndpointRequest.ClientAssertion = null;
        context.TokenEndpointRequest.ClientAssertionType = null;
    }

    private static bool TryReadUniqueClaim(
        ClaimsPrincipal principal,
        string rawType,
        string mappedType,
        out string value)
    {
        value = "";
        var raw = principal.FindAll(rawType).ToArray();
        var mapped = principal.FindAll(mappedType).ToArray();
        if (raw.Length > 1 || mapped.Length > 1 ||
            (raw.Length == 0 && mapped.Length != 1) ||
            (raw.Length == 1 && mapped.Length == 1 &&
             !string.Equals(raw[0].Value, mapped[0].Value, StringComparison.Ordinal)))
            return false;
        value = raw.Length == 1 ? raw[0].Value : mapped[0].Value;
        return true;
    }

    public static IReadOnlyList<Provider> ReadConfiguration(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var providers = new List<Provider>();
        // Explicitly configured but blank settings are an error, not a
        // silent provider disablement that hides deployment mistakes.
        static bool Partial(params string?[] parts) => parts.Any(x => x is not null);
        static void RequireComplete(params string?[] parts)
        {
            if (parts.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException("An OIDC provider is partially configured.");
        }

        var gId = config["FAMILYTREE_OIDC_GOOGLE_CLIENT_ID"];
        var gSecret = config["FAMILYTREE_OIDC_GOOGLE_CLIENT_SECRET"];
        if (Partial(gId, gSecret))
        {
            RequireComplete(gId, gSecret);
            providers.Add(new("google", "GoogleOidc", "https://accounts.google.com",
                gId!, gSecret!, "/auth/callback/google"));
        }

        var tenant = config["FAMILYTREE_OIDC_MICROSOFT_TENANT_ID"];
        var mId = config["FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID"];
        var mSecret = config["FAMILYTREE_OIDC_MICROSOFT_CLIENT_SECRET"];
        var mThumbprint = config["FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT"];
        var mAlg = config["FAMILYTREE_OIDC_MICROSOFT_CERT_SIGNING_ALGORITHM"];
        var mAllowConsumerRaw = config["FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT"];
        if (Partial(tenant, mId, mSecret, mThumbprint, mAlg, mAllowConsumerRaw))
        {
            RequireComplete(tenant, mId);
            var allowConsumer = ParseOptionalBoolean(
                mAllowConsumerRaw, "FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT");
            if (!Guid.TryParseExact(tenant, "D", out var id) || id == Guid.Empty)
                throw new InvalidOperationException("An explicit Microsoft tenant GUID is required.");
            var isConsumerTenant = id == OidcConfigurationGuard.ConsumerMicrosoftTenantId;
            if (isConsumerTenant && !allowConsumer)
                throw new InvalidOperationException(
                    "Consumer Microsoft tenant requires explicit opt-in via FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT=true.");
            if (!isConsumerTenant && allowConsumer)
                throw new InvalidOperationException(
                    "FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT=true may only be used with the consumer Microsoft tenant GUID.");

            var hasSecret = mSecret is not null;
            var hasCert = mThumbprint is not null;
            if (hasSecret && hasCert)
                throw new InvalidOperationException(
                    "Microsoft OIDC cannot configure both a client certificate and a client secret.");
            if (!hasSecret && !hasCert)
                throw new InvalidOperationException("An OIDC provider is partially configured.");

            var authority = $"https://login.microsoftonline.com/{id:D}/v2.0";
            if (hasCert)
            {
                if (!MicrosoftClientAssertion.IsValidThumbprint(mThumbprint))
                    throw new InvalidOperationException(
                        "A 40-character hexadecimal Microsoft client certificate thumbprint is required.");
                var signingAlgorithm = mAlg ?? MicrosoftClientAssertion.DefaultSigningAlgorithm;
                if (!MicrosoftClientAssertion.IsSupportedSigningAlgorithm(signingAlgorithm))
                    throw new InvalidOperationException(
                        "Unsupported Microsoft certificate signing algorithm. Use PS256 or RS256.");
                providers.Add(new("microsoft", "MicrosoftOidc", authority, mId!, "",
                    "/auth/callback/microsoft", mThumbprint!.ToUpperInvariant(),
                    signingAlgorithm, allowConsumer));
            }
            else
            {
                if (mAlg is not null)
                    throw new InvalidOperationException(
                        "Microsoft certificate signing algorithm requires a client certificate thumbprint.");
                RequireComplete(mSecret);
                providers.Add(new("microsoft", "MicrosoftOidc", authority, mId!, mSecret!,
                    "/auth/callback/microsoft", null, null, allowConsumer));
            }
        }
        return providers;
    }

    private static bool ParseOptionalBoolean(string? raw, string settingName)
    {
        if (raw is null) return false;
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;
        throw new InvalidOperationException($"{settingName} must be 'true' or 'false'.");
    }

    public static void MapInteractiveOidc(this WebApplication app,
        IReadOnlyList<Provider> providers)
    {
        app.MapGet("/auth/providers", () =>
            Results.Ok(new { providers = providers.Select(x => x.Name).ToArray(),
                membershipAuthorization = false }));
        app.MapGet("/auth/login/{provider}", (string provider) =>
        {
            var item = providers.FirstOrDefault(p =>
                string.Equals(p.Name, provider, StringComparison.Ordinal));
            return item is null ? Results.NotFound() :
                Results.Challenge(new AuthenticationProperties
                {
                    RedirectUri = "/auth/session"
                }, [item.Scheme]);
        });
        app.MapGet("/auth/session", async (HttpContext context) =>
            await VerifiedOidcSession.ReadAsync(context, providers)
                ? Results.Ok(new { authenticated = true, familyAccess = false })
                : Results.Unauthorized());
        app.MapGet("/auth/error", () =>
            Results.Problem("Authentication could not be completed.",
                statusCode: StatusCodes.Status401Unauthorized));
    }
}
