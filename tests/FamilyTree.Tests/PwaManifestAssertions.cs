using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using FamilyTree.Web;
using FamilyTree.Web.Components;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
        }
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
    }

    private static async Task RunServiceWorkerAssertionsAsync()
    {
        var webWwwroot = FindWebWwwroot();
        var repoRoot = Path.GetFullPath(Path.Join(webWwwroot, "..", "..", ".."));
        var testPath = Path.Join(repoRoot, "tests", "FamilyTree.Tests", "pwa-service-worker.test.cjs");
        Check(File.Exists(testPath), "PWA service-worker test file is missing");

        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("--test");
        start.ArgumentList.Add("--test-reporter=tap");
        start.ArgumentList.Add(testPath);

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
        Console.WriteLine($"PASS PWA service-worker executable Node assertions ({tests} tests)");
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
        app.MapGet("/", () => sponsorshipPolicy is null
            ? new RazorComponentResult<App>()
            : new RazorComponentResult<App>(new { Policy = sponsorshipPolicy }));
        await app.StartAsync();
        return app;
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
