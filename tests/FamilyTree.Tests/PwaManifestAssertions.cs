using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using FamilyTree.SyntheticDemo;
using FamilyTree.Web;
using FamilyTree.Web.Components;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

internal static class PwaManifestAssertions
{
    public static void Run()
    {
        var root = Path.GetFullPath("wwwroot", AppContext.BaseDirectory);
        var path = AssetPath(root, "manifest.webmanifest");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var manifest = document.RootElement;

        AssertManifestFields(manifest);
        Check(File.Exists(AssetPath(root, "icons/familytree.svg")),
            "PWA icon asset is copied with the manifest");

        foreach (var invalid in new[] { "", "/icons/familytree.svg", @"C:\icons\familytree.svg",
                     @"\\server\share\icon.svg", "../icon.svg", "icons/../../icon.svg",
                     "../wwwroot-other/icon.svg", "icons/../familytree.svg" })
        {
            var rejected = false;
            try
            {
                AssetPath(root, invalid);
            }
            catch (ArgumentException)
            {
                rejected = true;
            }

            Check(rejected, "PWA asset path must reject rooted and traversal paths");
        }

        RunHttpDeliveryAsync().GetAwaiter().GetResult();
        RunServiceWorkerAssertionsAsync().GetAwaiter().GetResult();

        Console.WriteLine("PASS PWA manifest contract, HTTP asset delivery, and App.razor rendering");
    }

    private static void AssertManifestFields(JsonElement manifest)
    {
        Check(manifest.GetProperty("id").GetString() == "/", "PWA identity stays at the site root");
        Check(manifest.GetProperty("name").GetString() == "FamilyTree", "PWA declares application name");
        Check(manifest.GetProperty("short_name").GetString() == "FamilyTree", "PWA declares short name");
        Check(!string.IsNullOrWhiteSpace(manifest.GetProperty("description").GetString()),
            "PWA declares description");
        Check(manifest.GetProperty("lang").GetString() == "en"
            && manifest.GetProperty("dir").GetString() == "ltr",
            "PWA declares English LTR document direction");
        Check(manifest.GetProperty("start_url").GetString() == "/", "PWA opens the public landing page");
        Check(manifest.GetProperty("scope").GetString() == "/", "PWA scope stays at the site root");
        Check(manifest.GetProperty("display").GetString() == "standalone", "PWA requests standalone display");
        Check(manifest.GetProperty("orientation").GetString() == "any",
            "PWA orientation stays unlocked for portrait and landscape accessibility");
        Check(manifest.GetProperty("background_color").GetString() == "#ffffff",
            "PWA declares light high-contrast background color");
        Check(manifest.GetProperty("theme_color").GetString() == "#1f5d43",
            "PWA declares FamilyTree theme color");
        Check(manifest.TryGetProperty("prefer_related_applications", out var preferRelated)
            && preferRelated.ValueKind == JsonValueKind.False,
            "PWA sets prefer_related_applications false and does not prefer a native application");
        AssertManifestHasNoInstallBypass(manifest);

        var icons = manifest.GetProperty("icons").EnumerateArray().ToArray();
        var expectedIcons = new[]
        {
            ("/icons/familytree.svg", "any", "image/svg+xml"),
            ("/icons/familytree-192.png", "192x192", "image/png"),
            ("/icons/familytree-512.png", "512x512", "image/png")
        };
        Check(icons.Length == expectedIcons.Length, "PWA manifest declares SVG and standard raster install icons");
        for (var index = 0; index < expectedIcons.Length; index++)
        {
            var (src, sizes, type) = expectedIcons[index];
            Check(icons[index].GetProperty("src").GetString() == src
                && icons[index].GetProperty("sizes").GetString() == sizes
                && icons[index].GetProperty("type").GetString() == type
                && icons[index].GetProperty("purpose").GetString() == "any",
                $"PWA icon declares stable path, size, format and purpose: {src}");
            Check(!ContainsPrivateApiOrAuthPath(src),
                $"PWA icon src must not point at a private, API, or auth path: {src}");
        }
    }

    private static void AssertManifestHasNoInstallBypass(JsonElement manifest)
    {
        var raw = manifest.GetRawText();
        Check(raw.IndexOf("serviceworker", StringComparison.OrdinalIgnoreCase) < 0,
            "PWA manifest must not name a service worker");
        Check(raw.IndexOf("payment", StringComparison.OrdinalIgnoreCase) < 0,
            "PWA manifest must not declare payment handling");
        Check(raw.IndexOf("protocol_handlers", StringComparison.OrdinalIgnoreCase) < 0
            && raw.IndexOf("share_target", StringComparison.OrdinalIgnoreCase) < 0,
            "PWA manifest must not declare protocol handlers or a share target");
        var withoutPreferRelated = raw.Replace("prefer_related_applications", "", StringComparison.OrdinalIgnoreCase);
        Check(withoutPreferRelated.IndexOf("related_applications", StringComparison.OrdinalIgnoreCase) < 0
            && !manifest.TryGetProperty("related_applications", out _)
            && !manifest.TryGetProperty("protocol_handlers", out _)
            && !manifest.TryGetProperty("share_target", out _)
            && !manifest.TryGetProperty("serviceworker", out _),
            "PWA manifest must not declare related_applications, protocol handlers, share targets, or a service worker");

        foreach (var field in new[] { "id", "start_url", "scope" })
        {
            Check(!ContainsPrivateApiOrAuthPath(manifest.GetProperty(field).GetString()),
                $"PWA {field} must not point at a private, API, or auth path");
        }
    }

    private static bool ContainsPrivateApiOrAuthPath(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var segment in value.Replace('\\', '/').Split(new[] { '/', '?', '#', '&' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var head = segment.TrimEnd('.');
            if (head.Equals("private", StringComparison.OrdinalIgnoreCase)
                || head.Equals("api", StringComparison.OrdinalIgnoreCase)
                || head.Equals("auth", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task RunHttpDeliveryAsync()
    {
        var webWwwroot = FindWebWwwroot();

        await using var publicApp = await StartLandingAppAsync(webWwwroot, privateTreeModeEnabled: false);
        using var publicClient = publicApp.GetTestClient();

        using (var manifestResponse = await publicClient.GetAsync("/manifest.webmanifest"))
        {
            Check(manifestResponse.StatusCode == HttpStatusCode.OK,
                "manifest.webmanifest served with HTTP 200");
            Check(!manifestResponse.Headers.Contains("Set-Cookie"),
                "manifest.webmanifest static shell response is strictly cookie-free");
            AssertPublicShellCacheControl(manifestResponse, "/manifest.webmanifest");
            Check(string.Equals(manifestResponse.Content.Headers.ContentType?.MediaType,
                "application/manifest+json", StringComparison.OrdinalIgnoreCase),
                "manifest.webmanifest served with application/manifest+json media type");
            var manifestBody = await manifestResponse.Content.ReadAsStringAsync();
            using var parsed = JsonDocument.Parse(manifestBody);
            AssertManifestFields(parsed.RootElement);
        }

        using (var iconResponse = await publicClient.GetAsync("/icons/familytree.svg"))
        {
            Check(iconResponse.StatusCode == HttpStatusCode.OK, "SVG icon served with HTTP 200");
            Check(!iconResponse.Headers.Contains("Set-Cookie"),
                "SVG icon static shell response is strictly cookie-free");
            AssertPublicShellCacheControl(iconResponse, "/icons/familytree.svg");
            Check(string.Equals(iconResponse.Content.Headers.ContentType?.MediaType,
                "image/svg+xml", StringComparison.OrdinalIgnoreCase),
                "SVG icon served with image/svg+xml media type");
            var svg = await iconResponse.Content.ReadAsStringAsync();
            Check(svg.Contains("<svg", StringComparison.Ordinal) && svg.Contains("#1f5d43", StringComparison.Ordinal),
                "SVG icon contains expected brand artwork");
        }

        foreach (var (path, size) in new[]
        {
            ("/icons/apple-touch-icon.png", 180),
            ("/icons/familytree-192.png", 192),
            ("/icons/familytree-512.png", 512)
        })
        {
            using var appleTouchIconResponse = await publicClient.GetAsync(path);
            Check(appleTouchIconResponse.StatusCode == HttpStatusCode.OK, $"{path} served with HTTP 200");
            Check(!appleTouchIconResponse.Headers.Contains("Set-Cookie"),
                $"{path} static shell response is strictly cookie-free");
            AssertPublicShellCacheControl(appleTouchIconResponse, path);
            Check(string.Equals(appleTouchIconResponse.Content.Headers.ContentType?.MediaType,
                "image/png", StringComparison.OrdinalIgnoreCase),
                $"{path} served with image/png media type");
            var bytes = await appleTouchIconResponse.Content.ReadAsByteArrayAsync();
            Check(bytes.Length >= 24
                && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A,
                $"{path} is a valid PNG file");
            var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
            var height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
            Check(width == size && height == size, $"{path} is {size}x{size} pixels");
        }

        using (var swResponse = await publicClient.GetAsync("/sw.js"))
        {
            Check(swResponse.StatusCode == HttpStatusCode.OK, "sw.js served with HTTP 200");
            Check(!swResponse.Headers.Contains("Set-Cookie"),
                "sw.js static shell response is strictly cookie-free");
            AssertPublicShellCacheControl(swResponse, "/sw.js");
            var swMediaType = swResponse.Content.Headers.ContentType?.MediaType ?? "";
            Check(swMediaType is "text/javascript" or "application/javascript",
                "sw.js served with JavaScript media type");
            var swBody = await swResponse.Content.ReadAsStringAsync();
            Check(swBody.Contains("familytree-public-shell-v0.1.0-2", StringComparison.Ordinal)
                && swBody.Contains("isCacheableRequest", StringComparison.Ordinal)
                && swBody.Contains("response.redirected === true", StringComparison.Ordinal)
                && swBody.Contains("purgeAllCaches", StringComparison.Ordinal)
                && swBody.Contains("invalidateShellCache", StringComparison.Ordinal),
                "sw.js HTTP payload includes versioned zero-private-cache and redirect-rejection shell rules");
        }

        await AssertSyntheticOfflineDenials(publicClient);

        using (var landingResponse = await publicClient.GetAsync("/"))
        {
            Check(landingResponse.StatusCode == HttpStatusCode.OK, "landing page renders HTTP 200");
            var html = await landingResponse.Content.ReadAsStringAsync();
            Check(html.Contains("<html lang=\"en\">", StringComparison.Ordinal), "landing page declares English lang");
            Check(html.Contains("name=\"viewport\" content=\"width=device-width, initial-scale=1, viewport-fit=cover\"", StringComparison.Ordinal),
                "landing page renders mobile-ready zoomable viewport");
            Check(!html.Contains("user-scalable=no", StringComparison.OrdinalIgnoreCase)
                && !html.Contains("maximum-scale=1", StringComparison.OrdinalIgnoreCase),
                "landing page viewport never disables pinch-to-zoom");
            Check(html.Contains("name=\"theme-color\" content=\"#1f5d43\"", StringComparison.Ordinal),
                "landing page links theme-color matching manifest");
            Check(html.Contains("name=\"apple-mobile-web-app-capable\" content=\"yes\"", StringComparison.Ordinal)
                && html.Contains("name=\"apple-mobile-web-app-title\" content=\"FamilyTree\"", StringComparison.Ordinal),
                "landing page includes Apple mobile web app metadata");
            Check(html.Contains("rel=\"manifest\" href=\"/manifest.webmanifest\"", StringComparison.Ordinal),
                "landing page links /manifest.webmanifest");
            Check(html.Contains("rel=\"apple-touch-icon\" sizes=\"180x180\" href=\"/icons/apple-touch-icon.png\"", StringComparison.Ordinal),
                "landing page links 180x180 PNG iOS touch icon");
            Check(html.Contains("href=\"#main-content\"", StringComparison.Ordinal)
                && html.Contains("<main id=\"main-content\">", StringComparison.Ordinal)
                && html.Contains("min-height: 44px;", StringComparison.Ordinal)
                && html.Contains("prefers-reduced-motion: reduce", StringComparison.Ordinal)
                && html.Contains(":focus-visible", StringComparison.Ordinal),
                "landing page renders WCAG 2.1 AA skip link, landmarks, >=44px touch targets, focus ring, and reduced motion");
            Check(html.Contains("Optional open-source support", StringComparison.Ordinal)
                && html.Contains("<strong>Recipient:</strong> FamilyTree open-source maintainers (Jamula)", StringComparison.Ordinal)
                && html.Contains("never grant, expand, or unlock private family records", StringComparison.Ordinal)
                && html.Contains("disabled; requires explicit owner approval", StringComparison.Ordinal),
                "landing page renders recipient disclosure, non-gating guarantee, and disabled approval-gated channels by default");
            Check(!html.Contains("href=\"https://github.com/sponsors/", StringComparison.Ordinal),
                "default landing page does not activate live sponsorship links prior to explicit owner approval");
            Check(!html.Contains("href=\"/private\"", StringComparison.Ordinal),
                "default-off private mode omits /private link on landing page");
            Check(!html.Contains("<form", StringComparison.OrdinalIgnoreCase)
                && !html.Contains("<script", StringComparison.OrdinalIgnoreCase),
                "landing page embeds no payment form or inline service-worker registration script");
        }

        var approvedPolicy = new SponsorshipPolicy(
            SponsorshipBoundary.DefaultPolicy.Disclosure,
            [
                SponsorshipChannel.Create(
                    SponsorshipChannelKind.GitHubSponsors,
                    "GitHub Sponsors",
                    new Uri("https://github.com/sponsors/cyrusjamula"),
                    enabled: true,
                    requiresOwnerApproval: false,
                    "GitHub (hosted platform receipt)",
                    "Owner-approved external sponsorship channel"),
                SponsorshipBoundary.DefaultPolicy.Channels.Single(c => c.Kind == SponsorshipChannelKind.DirectDonation)
            ]);

        await using var approvedPrivateModeApp = await StartLandingAppAsync(
            webWwwroot,
            privateTreeModeEnabled: true,
            sponsorshipPolicy: approvedPolicy);
        using var approvedPrivateClient = approvedPrivateModeApp.GetTestClient();
        using (var privateLanding = await approvedPrivateClient.GetAsync("/"))
        {
            Check(privateLanding.StatusCode == HttpStatusCode.OK, "private-mode landing page renders HTTP 200");
            var html = await privateLanding.Content.ReadAsStringAsync();
            Check(html.Contains("href=\"/private\">Sign in to your private family space</a>", StringComparison.Ordinal),
                "opt-in private mode renders accessible /private link");
            Check(html.Contains("<strong>Recipient:</strong> FamilyTree open-source maintainers (Jamula)", StringComparison.Ordinal)
                && html.Contains("href=\"https://github.com/sponsors/cyrusjamula\" rel=\"noopener noreferrer\"", StringComparison.Ordinal)
                && html.Contains("disabled; requires explicit owner approval", StringComparison.Ordinal),
                "explicitly approved sponsorship policy renders recipient disclosure and external rel=noopener noreferrer link while keeping direct donations disabled");
        }

        await AssertSyntheticOfflineDenials(approvedPrivateClient);
    }

    private static void AssertPublicShellCacheControl(HttpResponseMessage response, string path)
    {
        AssertPublicShellCacheControl(response.Headers, path);
        AssertPublicShellCacheControl(response.Content.Headers, path);
    }

    private static void AssertPublicShellCacheControl(System.Net.Http.Headers.HttpHeaders headers, string path)
    {
        if (!headers.TryGetValues("Cache-Control", out var values))
        {
            return;
        }

        foreach (var token in string.Join(",", values).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var directive = token.Split('=', 2)[0].Trim();
            Check(!directive.Equals("private", StringComparison.OrdinalIgnoreCase)
                && !directive.Equals("no-store", StringComparison.OrdinalIgnoreCase)
                && !directive.Equals("no-cache", StringComparison.OrdinalIgnoreCase),
                $"{path} Cache-Control, when present, must not be private, no-store, or no-cache");
        }
    }

    private static async Task AssertSyntheticOfflineDenials(HttpClient client)
    {
        // Fragment is not transmitted; the path must still fail closed in this test host.
        foreach (var path in new[]
        {
            "/private",
            "/private/tree",
            "/api/people",
            "/auth/callback",
            "/private?token=synthetic",
            "/api/people#fragment"
        })
        {
            using var response = await client.GetAsync(path);
            Check(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized,
                $"{path} synthetic test host (not production Program.cs) fails closed");
            Check(!response.Headers.Contains("Set-Cookie") && !response.Content.Headers.Contains("Set-Cookie"),
                $"{path} synthetic offline denial sets no cookie");
            Check(response.Headers.TryGetValues("Cache-Control", out var cacheControl)
                && cacheControl.Any(value => value.Contains("no-store", StringComparison.OrdinalIgnoreCase)),
                $"{path} synthetic offline denial is Cache-Control: no-store");
            Check(response.Headers.TryGetValues("Pragma", out var pragma)
                && pragma.Any(value => value.Contains("no-cache", StringComparison.OrdinalIgnoreCase)),
                $"{path} synthetic offline denial is Pragma: no-cache");
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            Check(!mediaType.Equals("application/manifest+json", StringComparison.OrdinalIgnoreCase)
                && !mediaType.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase)
                && !mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase),
                $"{path} synthetic offline denial is not the manifest or an icon");
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var body = System.Text.Encoding.UTF8.GetString(bytes);
            var isPng = bytes.Length >= 8
                && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
            Check(body == "unavailable" && !isPng
                && !body.Contains("<svg", StringComparison.OrdinalIgnoreCase)
                && !body.Contains("start_url", StringComparison.Ordinal),
                $"{path} synthetic offline denial body is not a manifest, icon, or person record");
            foreach (var person in SyntheticFamilyCatalog.People)
            {
                Check(!body.Contains(person.DisplayName, StringComparison.OrdinalIgnoreCase),
                    $"{path} synthetic offline denial contains no fictional person name");
            }
        }
    }

    private static async Task RunServiceWorkerAssertionsAsync()
    {
        var webWwwroot = FindWebWwwroot();
        var repoRoot = Path.GetFullPath(Path.Join(webWwwroot, "..", "..", ".."));
        var testPath = Path.Join(repoRoot, "tests", "FamilyTree.Tests", "pwa-service-worker.test.cjs");
        Check(File.Exists(testPath), "PWA service-worker test file is missing");
        var coveragePath = Path.Join(Path.GetTempPath(), $"familytree-pwa-{Guid.NewGuid():N}.lcov");

        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("--test");
        start.ArgumentList.Add("--test-reporter=tap");
        start.ArgumentList.Add("--test-reporter-destination=stdout");
        start.ArgumentList.Add("--experimental-test-coverage");
        start.ArgumentList.Add("--test-coverage-include=src/FamilyTree.Web/wwwroot/sw.js");
        start.ArgumentList.Add("--test-coverage-lines=95");
        start.ArgumentList.Add("--test-coverage-branches=90");
        start.ArgumentList.Add("--test-reporter=lcov");
        start.ArgumentList.Add($"--test-reporter-destination={coveragePath}");
        start.ArgumentList.Add(testPath);

        try
        {
            using var process = StartNode(start);
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new TimeoutException($"PWA service-worker tests timed out after 30 seconds.{Environment.NewLine}{await outputTask}{await errorTask}");
            }

            var output = await outputTask;
            var error = await errorTask;
            Check(process.ExitCode == 0,
                $"PWA service-worker tests failed (exit code {process.ExitCode}).{Environment.NewLine}{output}{error}");

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var line in output.Split('\n'))
            {
                var trimmed = line.Trim();
                foreach (var field in new[] { "tests", "pass", "fail", "cancelled", "skipped", "todo" })
                {
                    var prefix = $"# {field} ";
                    if (trimmed.StartsWith(prefix, StringComparison.Ordinal)
                        && int.TryParse(trimmed.AsSpan(prefix.Length), out var count))
                    {
                        Check(counts.TryAdd(field, count), $"PWA service-worker TAP repeats {field}");
                    }
                }
            }

            Check(counts.TryGetValue("tests", out var tests) && tests > 0
                && counts.TryGetValue("pass", out var passed) && passed == tests
                && counts.TryGetValue("fail", out var failed) && failed == 0
                && counts.TryGetValue("cancelled", out var cancelled) && cancelled == 0
                && counts.TryGetValue("skipped", out var skipped) && skipped == 0
                && counts.TryGetValue("todo", out var todo) && todo == 0,
                $"PWA service-worker TAP did not report all tests passing.{Environment.NewLine}{output}{error}");
            var (lines, coveredLines, branches, coveredBranches) = ReadServiceWorkerCoverage(coveragePath, repoRoot);
            Console.WriteLine($"PASS PWA service-worker executable Node assertions ({tests} tests; {coveredLines}/{lines} lines, {coveredBranches}/{branches} branches)");
        }
        finally
        {
            if (File.Exists(coveragePath))
            {
                File.Delete(coveragePath);
            }
        }
    }

    private static (int Lines, int CoveredLines, int Branches, int CoveredBranches) ReadServiceWorkerCoverage(string coveragePath, string repoRoot)
    {
        Check(File.Exists(coveragePath), "PWA service-worker LCOV coverage report is missing");
        var records = File.ReadAllText(coveragePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var expected = Path.Join(repoRoot, "src", "FamilyTree.Web", "wwwroot", "sw.js");
        var summaries = new Dictionary<string, int>(StringComparer.Ordinal);
        var lines = new Dictionary<int, int>();
        var branches = new Dictionary<string, int>(StringComparer.Ordinal);
        var sources = 0;
        var ended = 0;
        foreach (var raw in records)
        {
            var line = raw.Trim();
            if (line.StartsWith("SF:", StringComparison.Ordinal))
            {
                var source = line[3..].Replace('\\', '/');
                var relative = source.StartsWith(repoRoot.Replace('\\', '/'), StringComparison.Ordinal)
                    ? Path.GetRelativePath(repoRoot, source).Replace('\\', '/') : source;
                Check(relative == Path.GetRelativePath(repoRoot, expected).Replace('\\', '/'),
                    "PWA service-worker LCOV contains an unexpected source");
                sources++;
            }
            else if (line.StartsWith("DA:", StringComparison.Ordinal))
            {
                var parts = line[3..].Split(',');
                Check(parts.Length >= 2 && int.TryParse(parts[0], out var number) && int.TryParse(parts[1], out var hits)
                    && number > 0 && hits >= 0 && lines.TryAdd(number, hits),
                    "PWA service-worker LCOV contains invalid or duplicate line coverage");
            }
            else if (line.StartsWith("BRDA:", StringComparison.Ordinal))
            {
                var parts = line[5..].Split(',');
                Check(parts.Length >= 4 && int.TryParse(parts[0], out var number) && int.TryParse(parts[1], out var block)
                    && int.TryParse(parts[2], out var branch) && number > 0 && block >= 0 && branch >= 0
                    && (parts[3] == "-" || int.TryParse(parts[3], out _) && int.Parse(parts[3]) >= 0)
                    && branches.TryAdd($"{number}:{block}:{branch}", parts[3] == "-" ? 0 : int.Parse(parts[3])),
                    "PWA service-worker LCOV contains invalid or duplicate branch coverage");
            }
            else if (line == "end_of_record")
            {
                ended++;
            }
            else
            {
                var parts = line.Split(':');
                if (parts.Length == 2 && parts[0] is "LF" or "LH" or "BRF" or "BRH")
                {
                    Check(int.TryParse(parts[1], out var count) && count >= 0 && summaries.TryAdd(parts[0], count),
                        "PWA service-worker LCOV contains invalid or duplicate coverage summaries");
                }
            }
        }
        Check(sources == 1 && ended == 1 && summaries.Count == 4 && lines.Count > 0 && branches.Count > 0
            && summaries["LF"] == lines.Count && summaries["LH"] == lines.Values.Count(hits => hits > 0)
            && summaries["BRF"] == branches.Count && summaries["BRH"] == branches.Values.Count(hits => hits > 0),
            "PWA service-worker LCOV is incomplete or contradicts its measured lines/branches");
        Check(summaries["LH"] * 100 >= summaries["LF"] * 95 && summaries["BRH"] * 100 >= summaries["BRF"] * 90,
            "PWA service-worker LCOV must meet >=95% lines and >=90% branches");
        return (summaries["LF"], summaries["LH"], summaries["BRF"], summaries["BRH"]);
    }

    private static Process StartNode(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start) ?? throw new InvalidOperationException("PWA service-worker Node process could not start.");
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException("PWA service-worker tests require Node.js 20+ on PATH.", exception);
        }
    }

    private static async Task<WebApplication> StartLandingAppAsync(
        string webWwwroot,
        bool privateTreeModeEnabled,
        SponsorshipPolicy? sponsorshipPolicy = null)
    {
        // EnvironmentName only suppresses the developer exception page.
        // This synthetic host is not production Program.cs delivery.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production"
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddRazorComponents();
        builder.Services.AddSingleton(new PrivateTreeModeOptions(
            Enabled: privateTreeModeEnabled,
            ApiBaseUri: privateTreeModeEnabled ? new Uri("https://localhost:5043") : null));

        var app = builder.Build();
        var contentTypes = new FileExtensionContentTypeProvider();
        contentTypes.Mappings[".webmanifest"] = "application/manifest+json";
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(webWwwroot),
            ContentTypeProvider = contentTypes
        });
        // Synthetic offline denials for this test host only. Not production Program.cs delivery.
        RequestDelegate denySyntheticOffline = DenySyntheticOffline;
        app.MapGet("/private", denySyntheticOffline);
        app.MapGet("/private/tree", denySyntheticOffline);
        app.MapGet("/api/people", denySyntheticOffline);
        app.MapGet("/auth/callback", denySyntheticOffline);
        app.MapGet("/", () => sponsorshipPolicy is null
            ? new RazorComponentResult<App>()
            : new RazorComponentResult<App>(new { Policy = sponsorshipPolicy }));
        await app.StartAsync();
        return app;
    }

    private static async Task DenySyntheticOffline(HttpContext http)
    {
        http.Response.StatusCode = (int)(http.Request.Path.StartsWithSegments("/auth")
            ? HttpStatusCode.Unauthorized
            : HttpStatusCode.NotFound);
        http.Response.Headers["Cache-Control"] = "no-store";
        http.Response.Headers["Pragma"] = "no-cache";
        http.Response.ContentType = "text/plain; charset=utf-8";
        await http.Response.WriteAsync("unavailable");
    }

    private static string FindWebWwwroot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Join(dir.FullName, "src", "FamilyTree.Web", "wwwroot");
            if (File.Exists(Path.Join(candidate, "sw.js")) &&
                File.Exists(Path.Join(candidate, "manifest.webmanifest")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("src/FamilyTree.Web/wwwroot not found.");
    }

    private static string AssetPath(string root, string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath) || Path.IsPathRooted(relativePath)
            || relativePath.Contains('\\') || relativePath.Contains(':')
            || relativePath.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            throw new ArgumentException("Asset path must be a relative path beneath the asset root.", nameof(relativePath));
        }

        var fullPath = Path.GetFullPath(relativePath, root);
        var rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(rootPrefix, comparison))
        {
            throw new ArgumentException("Asset path must stay beneath the asset root.", nameof(relativePath));
        }

        return fullPath;
    }

    private static void Check(bool accepted, string reason)
    {
        if (!accepted)
        {
            throw new Exception(reason);
        }
    }
}
