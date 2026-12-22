using System.Collections.Frozen;
using System.Net;

namespace FamilyTree.Mcp;

/// <summary>
/// Security policy for a future production HTTP MCP transport. Strictly
/// disabled by default (fail-closed) until M02 #9/#10/#12/#90 and explicit
/// owner approval are verified.
/// </summary>
public sealed record McpHttpTransportPolicy(
    bool Enabled,
    bool M02SecurityGatesVerified,
    bool OwnerApprovalRecorded,
    bool RequireTls,
    IReadOnlySet<string> AllowedHosts,
    IReadOnlySet<string> AllowedOrigins,
    int MaxRequestsPerWindow,
    TimeSpan RateLimitWindow,
    int MaxTrackedPrincipals = 1024)
{
    public static readonly McpHttpTransportPolicy DisabledDefault = new(
        Enabled: false,
        M02SecurityGatesVerified: false,
        OwnerApprovalRecorded: false,
        RequireTls: true,
        AllowedHosts: Array.Empty<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        AllowedOrigins: Array.Empty<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        MaxRequestsPerWindow: 60,
        RateLimitWindow: TimeSpan.FromMinutes(1),
        MaxTrackedPrincipals: 1024);
}

public sealed record McpHttpRequestContext(
    bool IsTls,
    string? Host,
    string? Origin,
    bool HasVerifiedAuthenticatedIdentity,
    string? AuthenticatedUserId,
    string? AuthenticatedAgentId,
    DateTimeOffset TimestampUtc);

public sealed record McpHttpTransportDecision(
    bool Allowed,
    int StatusCode,
    string ReasonCode,
    string? PublicError);

/// <summary>
/// Enforces fail-closed production HTTP MCP transport gates: default-off
/// activation, M02 + owner approval preconditions, TLS, exact Host allowlist,
/// strict HTTPS Origin validation, verified authenticated identity, and
/// bounded per-principal rate limiting. Never binds a socket or exposes the
/// local stdio server externally.
/// </summary>
public sealed class McpHttpTransportGuard
{
    private sealed class RateWindow
    {
        public DateTimeOffset WindowStartUtc;
        public int Count;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, RateWindow> _windows = new(StringComparer.Ordinal);
    private readonly McpHttpTransportPolicy _policy;
    private readonly FrozenSet<string> _allowedHosts;
    private readonly FrozenSet<string> _allowedOrigins;
    private readonly bool _policyValid;

    public McpHttpTransportGuard(McpHttpTransportPolicy? policy = null)
    {
        _policy = policy ?? McpHttpTransportPolicy.DisabledDefault;
        _policyValid = TryValidatePolicy(_policy, out _allowedHosts, out _allowedOrigins);
    }

    public bool IsEnabledAndApproved =>
        _policy.Enabled &&
        _policy.M02SecurityGatesVerified &&
        _policy.OwnerApprovalRecorded &&
        _policyValid;

    public McpHttpTransportDecision Evaluate(McpHttpRequestContext? request)
    {
        if (!_policy.Enabled ||
            !_policy.M02SecurityGatesVerified ||
            !_policy.OwnerApprovalRecorded)
            return Deny(503, "remote_transport_disabled");

        if (!_policyValid)
            return Deny(503, "policy_invalid");

        if (request is null)
            return Deny(400, "invalid_request");

        if (!request.IsTls)
            return Deny(426, "tls_required");

        if (!TryNormalizeHost(request.Host, out var normalizedHost) ||
            !_allowedHosts.Contains(normalizedHost))
            return Deny(403, "host_not_allowed");

        if (!TryNormalizeOrigin(request.Origin, out var normalizedOrigin) ||
            !_allowedOrigins.Contains(normalizedOrigin))
            return Deny(403, "origin_not_allowed");

        if (!request.HasVerifiedAuthenticatedIdentity ||
            !McpIdentityBinder.IsValidIdentifier(request.AuthenticatedUserId) ||
            !McpIdentityBinder.IsValidIdentifier(request.AuthenticatedAgentId) ||
            string.Equals(request.AuthenticatedUserId, request.AuthenticatedAgentId,
                StringComparison.OrdinalIgnoreCase))
            return Deny(401, "authentication_required");

        if (!TryConsumeRateLimit(request.AuthenticatedUserId!,
                request.AuthenticatedAgentId!, request.TimestampUtc))
            return Deny(429, "rate_limit_exceeded");

        return new McpHttpTransportDecision(true, 200, "allowed", null);
    }

    private bool TryConsumeRateLimit(
        string userId,
        string agentId,
        DateTimeOffset nowUtc)
    {
        var key = userId + "\u001f" + agentId;
        lock (_gate)
        {
            if (_windows.TryGetValue(key, out var bucket))
            {
                if (nowUtc - bucket.WindowStartUtc >= _policy.RateLimitWindow)
                {
                    bucket.WindowStartUtc = nowUtc;
                    bucket.Count = 1;
                    return true;
                }

                if (bucket.Count >= _policy.MaxRequestsPerWindow)
                    return false;

                bucket.Count++;
                return true;
            }

            if (_windows.Count >= _policy.MaxTrackedPrincipals)
            {
                var expiredKeys = _windows
                    .Where(entry => nowUtc - entry.Value.WindowStartUtc >= _policy.RateLimitWindow)
                    .Select(entry => entry.Key)
                    .ToArray();
                foreach (var expired in expiredKeys)
                    _windows.Remove(expired);

                if (_windows.Count >= _policy.MaxTrackedPrincipals)
                    return false;
            }

            _windows.Add(key, new RateWindow { WindowStartUtc = nowUtc, Count = 1 });
            return true;
        }
    }

    private static bool TryValidatePolicy(
        McpHttpTransportPolicy policy,
        out FrozenSet<string> normalizedHosts,
        out FrozenSet<string> normalizedOrigins)
    {
        normalizedHosts = Array.Empty<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        normalizedOrigins = Array.Empty<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        if (!policy.RequireTls ||
            policy.AllowedHosts is null || policy.AllowedHosts.Count == 0 ||
            policy.AllowedOrigins is null || policy.AllowedOrigins.Count == 0 ||
            policy.MaxRequestsPerWindow < 1 || policy.MaxRequestsPerWindow > 1000 ||
            policy.RateLimitWindow < TimeSpan.FromSeconds(1) ||
            policy.RateLimitWindow > TimeSpan.FromHours(1) ||
            policy.MaxTrackedPrincipals < 1 || policy.MaxTrackedPrincipals > 100_000)
            return false;

        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawHost in policy.AllowedHosts)
        {
            if (!TryNormalizeHost(rawHost, out var host))
                return false;
            hosts.Add(host);
        }

        var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawOrigin in policy.AllowedOrigins)
        {
            if (!TryNormalizeOrigin(rawOrigin, out var origin))
                return false;
            origins.Add(origin);
        }

        normalizedHosts = hosts.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        normalizedOrigins = origins.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        return true;
    }

    private static bool TryNormalizeHost(string? rawHost, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawHost) ||
            rawHost.Length > 255 ||
            rawHost.Trim().Length != rawHost.Length ||
            rawHost.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            rawHost.Contains('*') || rawHost.Contains('/') || rawHost.Contains('@') ||
            rawHost.Contains(',') || rawHost.Contains('?') || rawHost.Contains('#'))
            return false;

        if (!Uri.TryCreate("https://" + rawHost, UriKind.Absolute, out var uri) ||
            uri.Port < 1 || uri.Host.EndsWith('.') ||
            (!string.Equals(uri.Authority, rawHost, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals($"{uri.Host}:{uri.Port}", rawHost, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (IsForbiddenLocalHost(uri.Host))
            return false;

        normalized = uri.IsDefaultPort
            ? uri.Host.ToLowerInvariant()
            : $"{uri.Host.ToLowerInvariant()}:{uri.Port}";
        return true;
    }

    private static bool TryNormalizeOrigin(string? rawOrigin, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawOrigin) ||
            rawOrigin.Length > 255 ||
            rawOrigin.Trim().Length != rawOrigin.Length ||
            rawOrigin.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            rawOrigin.Contains('*') || rawOrigin.Contains('@') ||
            rawOrigin.Contains('?') || rawOrigin.Contains('#'))
            return false;

        if (!Uri.TryCreate(rawOrigin, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            uri.Port < 1 || uri.Host.EndsWith('.') ||
            uri.AbsolutePath != "/")
            return false;

        var canonical = uri.IsDefaultPort
            ? $"https://{uri.Host.ToLowerInvariant()}"
            : $"https://{uri.Host.ToLowerInvariant()}:{uri.Port}";

        if (!string.Equals(rawOrigin, canonical, StringComparison.OrdinalIgnoreCase))
            return false;

        if (IsForbiddenLocalHost(uri.Host))
            return false;

        normalized = canonical;
        return true;
    }

    private static bool IsForbiddenLocalHost(string host)
    {
        var clean = host.TrimEnd('.');
        if (string.Equals(clean, "localhost", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (IPAddress.TryParse(clean.Trim('[', ']'), out var address))
            return IsForbiddenAddress(address);

        return false;
    }

    private static bool IsForbiddenAddress(IPAddress address)
    {
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return IsForbiddenIpv4(address.GetAddressBytes());

        if (IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.IPv6Any) ||
            address.IsIPv6LinkLocal)
            return true;

        var bytes = address.GetAddressBytes();
        var prefixZero = bytes.AsSpan(0, 8).IndexOfAnyExcept((byte)0) < 0;
        var isIpv4Compatible = prefixZero && bytes[8] == 0 && bytes[9] == 0 &&
            bytes[10] == 0 && bytes[11] == 0;
        var isIpv4Mapped = prefixZero && bytes[8] == 0 && bytes[9] == 0 &&
            bytes[10] == 0xFF && bytes[11] == 0xFF;
        var isIpv4Translated = prefixZero && bytes[8] == 0xFF && bytes[9] == 0xFF &&
            bytes[10] == 0 && bytes[11] == 0;
        if ((isIpv4Compatible || isIpv4Mapped || isIpv4Translated) &&
            IsForbiddenIpv4(bytes.AsSpan(12, 4)))
            return true;

        return IsForbiddenTransitionEmbedding(bytes);
    }

    /// <summary>
    /// Rejects NAT64, 6to4, Teredo, and ISATAP forms that embed an already
    /// forbidden IPv4 address. The ambiguous 64:ff9b:1::/48 prefix is rejected
    /// entirely. Public embeddings of other addresses stay allowed.
    /// </summary>
    private static bool IsForbiddenTransitionEmbedding(byte[] bytes)
    {
        if (bytes.Length != 16)
            return false;

        var nat64WellKnown = bytes[0] == 0x00 && bytes[1] == 0x64 &&
            bytes[2] == 0xFF && bytes[3] == 0x9B &&
            bytes.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0;
        if (nat64WellKnown && IsForbiddenIpv4(bytes.AsSpan(12, 4)))
            return true;

        // 64:ff9b:1::/48 can hide the IPv4 address at several prefix lengths.
        // Reject the whole prefix instead of guessing.
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF &&
            bytes[3] == 0x9B && bytes[4] == 0x00 && bytes[5] == 0x01)
            return true;

        if (bytes[0] == 0x20 && bytes[1] == 0x02 &&
            IsForbiddenIpv4(bytes.AsSpan(2, 4)))
            return true;

        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0 && bytes[3] == 0)
        {
            if (IsForbiddenIpv4(bytes.AsSpan(4, 4)))
                return true;
            Span<byte> client = stackalloc byte[4];
            for (var i = 0; i < 4; i++)
                client[i] = (byte)(bytes[12 + i] ^ 0xFF);
            if (IsForbiddenIpv4(client))
                return true;
        }

        return (bytes[8] == 0x00 || bytes[8] == 0x02) &&
               bytes[9] == 0x00 && bytes[10] == 0x5E && bytes[11] == 0xFE &&
               IsForbiddenIpv4(bytes.AsSpan(12, 4));
    }

    private static bool IsForbiddenIpv4(ReadOnlySpan<byte> v4) =>
        v4[0] == 127 || v4[0] == 0 || (v4[0] == 169 && v4[1] == 254);

    private static McpHttpTransportDecision Deny(int statusCode, string reasonCode) =>
        new(false, statusCode, reasonCode, McpToolErrors.Redact());
}
