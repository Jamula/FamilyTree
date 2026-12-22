using FamilyTree.Mcp;

internal static class McpHttpTransportGuardAssertions
{
    internal static void Run()
    {
        var now = new DateTimeOffset(2026, 12, 5, 19, 0, 0, TimeSpan.Zero);
        var validRequest = new McpHttpRequestContext(
            IsTls: true,
            Host: "mcp.fictional-example.test",
            Origin: "https://chat.fictional-example.test",
            HasVerifiedAuthenticatedIdentity: true,
            AuthenticatedUserId: "user-alice",
            AuthenticatedAgentId: "agent-copilot",
            TimestampUtc: now);

        // 1. Default policy is strictly fail-closed
        var defaultGuard = new McpHttpTransportGuard();
        var defaultDecision = defaultGuard.Evaluate(validRequest);
        Check(!defaultGuard.IsEnabledAndApproved &&
              !defaultDecision.Allowed &&
              defaultDecision.StatusCode == 503 &&
              defaultDecision.ReasonCode == "remote_transport_disabled" &&
              defaultDecision.PublicError == McpToolErrors.Redact(),
            "HTTP MCP transport is strictly disabled by default");

        // Enabled without M02 gates or without owner approval stays disabled
        var noM02 = new McpHttpTransportGuard(McpHttpTransportPolicy.DisabledDefault with
        {
            Enabled = true,
            M02SecurityGatesVerified = false,
            OwnerApprovalRecorded = true,
            AllowedHosts = new HashSet<string> { "mcp.fictional-example.test" },
            AllowedOrigins = new HashSet<string> { "https://chat.fictional-example.test" }
        });
        Check(!noM02.IsEnabledAndApproved && !noM02.Evaluate(validRequest).Allowed,
            "missing M02 gate verification fails closed");

        var noOwner = new McpHttpTransportGuard(McpHttpTransportPolicy.DisabledDefault with
        {
            Enabled = true,
            M02SecurityGatesVerified = true,
            OwnerApprovalRecorded = false,
            AllowedHosts = new HashSet<string> { "mcp.fictional-example.test" },
            AllowedOrigins = new HashSet<string> { "https://chat.fictional-example.test" }
        });
        Check(!noOwner.IsEnabledAndApproved && !noOwner.Evaluate(validRequest).Allowed,
            "missing owner approval fails closed");

        // 2. Misconfigured policies fail closed (no TLS, wildcards, loopback, http origin, bad rate bounds)
        var badPolicies = new[]
        {
            BuildPolicy(requireTls: false),
            BuildPolicy(hosts: new HashSet<string> { "*.fictional-example.test" }),
            BuildPolicy(hosts: new HashSet<string> { "localhost" }),
            BuildPolicy(hosts: new HashSet<string> { "localhost." }),
            BuildPolicy(hosts: new HashSet<string> { "api.localhost" }),
            BuildPolicy(hosts: new HashSet<string> { "api.localhost." }),
            BuildPolicy(hosts: new HashSet<string> { "127.0.0.1" }),
            BuildPolicy(hosts: new HashSet<string> { "127.1" }),
            BuildPolicy(hosts: new HashSet<string> { "2130706433" }),
            BuildPolicy(hosts: new HashSet<string> { "0x7f000001" }),
            BuildPolicy(hosts: new HashSet<string> { "0177.0.0.1" }),
            BuildPolicy(hosts: new HashSet<string> { "169.254.169.254" }),
            BuildPolicy(hosts: new HashSet<string> { "[64:ff9b::7f00:1]" }),
            BuildPolicy(hosts: new HashSet<string> { "[64:ff9b:1::7f00:1]" }),
            BuildPolicy(hosts: new HashSet<string> { "[64:ff9b:1:0:7f:0:100:0]" }),
            BuildPolicy(hosts: new HashSet<string> { "[64:ff9b:1:cb00:71:a00::]" }),
            BuildPolicy(hosts: new HashSet<string> { "[64:ff9b::]" }),
            BuildPolicy(hosts: new HashSet<string> { "[2002:7f00:1::]" }),
            BuildPolicy(hosts: new HashSet<string> { "[2002:a9fe:a9fe::]" }),
            BuildPolicy(hosts: new HashSet<string> { "[2002::]" }),
            BuildPolicy(hosts: new HashSet<string> { "[2001::80ff:fffe]" }),
            BuildPolicy(hosts: new HashSet<string> { "[2001:0:1234:5678::80ff:fffe]" }),
            BuildPolicy(hosts: new HashSet<string> { "[2001:0:7f00:1::34ff:8ef5]" }),
            BuildPolicy(hosts: new HashSet<string> { "[::5efe:127.0.0.1]" }),
            BuildPolicy(hosts: new HashSet<string> { "[::200:5efe:7f00:1]" }),
            BuildPolicy(hosts: new HashSet<string> { "[::1]" }),
            BuildPolicy(hosts: new HashSet<string> { "[::]" }),
            BuildPolicy(hosts: new HashSet<string> { "[fe80::1]" }),
            BuildPolicy(hosts: new HashSet<string> { "[::127.0.0.1]" }),
            BuildPolicy(hosts: new HashSet<string> { "[::ffff:127.0.0.1]" }),
            BuildPolicy(hosts: new HashSet<string> { "[::ffff:0:127.0.0.1]" }),
            BuildPolicy(hosts: new HashSet<string> { "[::ffff:0.0.0.0]" }),
            BuildPolicy(hosts: new HashSet<string> { "0.0.0.0" }),
            BuildPolicy(hosts: new HashSet<string> { "mcp.fictional-example.test:0" }),
            BuildPolicy(hosts: new HashSet<string> { "mcp.fictional-example.test." }),
            BuildPolicy(hosts: new HashSet<string> { "https://mcp.fictional-example.test" }),
            BuildPolicy(hosts: new HashSet<string>()),
            BuildPolicy(origins: new HashSet<string> { "http://chat.fictional-example.test" }),
            BuildPolicy(origins: new HashSet<string> { "https://chat.fictional-example.test/" }),
            BuildPolicy(origins: new HashSet<string> { "https://chat.fictional-example.test/path" }),
            BuildPolicy(origins: new HashSet<string> { "https://chat.fictional-example.test:0" }),
            BuildPolicy(origins: new HashSet<string> { "https://chat.fictional-example.test." }),
            BuildPolicy(origins: new HashSet<string> { "https://*.fictional-example.test" }),
            BuildPolicy(origins: new HashSet<string> { "https://localhost" }),
            BuildPolicy(origins: new HashSet<string> { "https://localhost." }),
            BuildPolicy(origins: new HashSet<string> { "https://[::127.0.0.1]" }),
            BuildPolicy(origins: new HashSet<string> { "https://[64:ff9b::7f00:1]" }),
            BuildPolicy(origins: new HashSet<string> { "https://[64:ff9b:1:0:7f:0:100:0]" }),
            BuildPolicy(origins: new HashSet<string> { "https://[2001:0:7f00:1::34ff:8ef5]" }),
            BuildPolicy(origins: new HashSet<string> { "null" }),
            BuildPolicy(origins: new HashSet<string>()),
            BuildPolicy(maxRequests: 0),
            BuildPolicy(window: TimeSpan.FromMilliseconds(500)),
            BuildPolicy(maxTrackedPrincipals: 0)
        };
        foreach (var g in badPolicies.Select(p => new McpHttpTransportGuard(p)))
        {
            var d = g.Evaluate(validRequest);
            Check(!g.IsEnabledAndApproved && !d.Allowed && d.StatusCode == 503 &&
                  d.ReasonCode == "policy_invalid" && d.PublicError == McpToolErrors.Redact(),
                "invalid remote transport policy fails closed");
        }

        // 3. Approved policy enforces TLS, exact Host, strict Origin, authenticated identity, and rate limits
        var activePolicy = BuildPolicy(
            hosts: new HashSet<string> { "mcp.fictional-example.test", "mcp.fictional-example.test:8443" },
            origins: new HashSet<string> { "https://chat.fictional-example.test", "https://chat.fictional-example.test:8443" },
            maxRequests: 2,
            window: TimeSpan.FromMinutes(1),
            maxTrackedPrincipals: 2);
        var guard = new McpHttpTransportGuard(activePolicy);
        Check(guard.IsEnabledAndApproved, "valid approved policy activates");

        Check(guard.Evaluate(null).StatusCode == 400, "null request rejected");
        Check(guard.Evaluate(validRequest with { IsTls = false }).StatusCode == 426,
            "non-TLS request rejected");

        // Host checks (spoofed, subdomain, wildcard, default-port normalization, explicit port)
        Check(guard.Evaluate(validRequest with { Host = "evil.example.test" }).StatusCode == 403,
            "non-allowlisted host rejected");
        Check(guard.Evaluate(validRequest with { Host = "sub.mcp.fictional-example.test" }).StatusCode == 403,
            "subdomain host rejected");
        Check(guard.Evaluate(validRequest with { Host = "mcp.fictional-example.test, evil.test" }).StatusCode == 403,
            "comma-separated host header rejected");
        Check(guard.Evaluate(validRequest with { Host = "localhost" }).StatusCode == 403,
            "loopback host rejected");
        Check(guard.Evaluate(validRequest with { Host = "[64:ff9b::7f00:1]" }).StatusCode == 403,
            "NAT64-embedded loopback host rejected on an otherwise valid policy");

        // Origin checks
        Check(guard.Evaluate(validRequest with { Origin = null }).StatusCode == 403,
            "missing origin rejected");
        Check(guard.Evaluate(validRequest with { Origin = "null" }).StatusCode == 403,
            "null origin rejected");
        Check(guard.Evaluate(validRequest with { Origin = "http://chat.fictional-example.test" }).StatusCode == 403,
            "plain HTTP origin rejected");
        Check(guard.Evaluate(validRequest with { Origin = "https://chat.fictional-example.test/" }).StatusCode == 403,
            "origin with trailing slash rejected");
        Check(guard.Evaluate(validRequest with { Origin = "https://evil.fictional-example.test" }).StatusCode == 403,
            "unlisted origin rejected");

        // Auth checks
        Check(guard.Evaluate(validRequest with { HasVerifiedAuthenticatedIdentity = false }).StatusCode == 401,
            "unauthenticated request rejected");
        Check(guard.Evaluate(validRequest with { AuthenticatedUserId = " " }).StatusCode == 401,
            "missing user id rejected");
        Check(guard.Evaluate(validRequest with { AuthenticatedAgentId = "user-alice" }).StatusCode == 401,
            "agent impersonating user rejected");

        // Valid requests + port normalization + rate limiting + window reset + principal cap eviction
        var first = guard.Evaluate(validRequest with { Host = "MCP.FICTIONAL-EXAMPLE.TEST:443" });
        var second = guard.Evaluate(validRequest with
        {
            Host = "mcp.fictional-example.test:8443",
            Origin = "https://chat.fictional-example.test:8443"
        });
        var third = guard.Evaluate(validRequest);
        Check(first.Allowed && first.StatusCode == 200 && first.PublicError is null &&
              second.Allowed &&
              !third.Allowed && third.StatusCode == 429 &&
              third.ReasonCode == "rate_limit_exceeded" &&
              third.PublicError == McpToolErrors.Redact(),
            "rate limit enforces max requests per principal per window");

        // Second principal fits within MaxTrackedPrincipals=2; third principal fails closed while active
        var bobReq = validRequest with { AuthenticatedUserId = "user-bob" };
        var carolReq = validRequest with { AuthenticatedUserId = "user-carol" };
        Check(guard.Evaluate(bobReq).Allowed, "second principal allowed");
        Check(guard.Evaluate(carolReq).StatusCode == 429,
            "bounded tracked principal table fails closed when saturated");

        // After window elapses, existing bucket resets in-place and expired buckets evict cleanly
        var later = now.AddMinutes(2);
        Check(guard.Evaluate(validRequest with { TimestampUtc = later }).Allowed &&
              guard.Evaluate(carolReq with { TimestampUtc = later }).Allowed,
            "rate-limit window resets in-place and evicts expired buckets");

        var publicEmbeddedHost = "[64:ff9b::cb00:710a]";
        var publicSixToFour = "[2002:cb00:710a::]";
        var publicTeredo = "[2001:0:cb00:710a::34ff:8ef4]";
        var publicGuard = new McpHttpTransportGuard(BuildPolicy(
            hosts: new HashSet<string> { publicEmbeddedHost, publicSixToFour, publicTeredo },
            origins: new HashSet<string> { "https://chat.fictional-example.test" }));
        Check(publicGuard.IsEnabledAndApproved &&
              publicGuard.Evaluate(validRequest with { Host = publicEmbeddedHost }).Allowed &&
              publicGuard.Evaluate(validRequest with { Host = publicSixToFour }).Allowed &&
              publicGuard.Evaluate(validRequest with { Host = publicTeredo }).Allowed,
            "public NAT64, 6to4, and Teredo embeddings remain allowlistable");

        Console.WriteLine("PASS MCP HTTP transport guard (default-off, TLS, exact Host/Origin, auth, bounded rate limits)");
    }

    private static McpHttpTransportPolicy BuildPolicy(
        bool requireTls = true,
        IReadOnlySet<string>? hosts = null,
        IReadOnlySet<string>? origins = null,
        int maxRequests = 60,
        TimeSpan? window = null,
        int maxTrackedPrincipals = 1024) =>
        new(
            Enabled: true,
            M02SecurityGatesVerified: true,
            OwnerApprovalRecorded: true,
            RequireTls: requireTls,
            AllowedHosts: hosts ?? new HashSet<string> { "mcp.fictional-example.test" },
            AllowedOrigins: origins ?? new HashSet<string> { "https://chat.fictional-example.test" },
            MaxRequestsPerWindow: maxRequests,
            RateLimitWindow: window ?? TimeSpan.FromMinutes(1),
            MaxTrackedPrincipals: maxTrackedPrincipals);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
