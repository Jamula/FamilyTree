using FamilyTree.Domain;
using FamilyTree.Persistence;
using FamilyTree.ServiceDefaults;
using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;

namespace FamilyTree.Api;

/// <summary>
/// One authentic API composition root shared by production and loopback
/// integration tests. All private family endpoints remain fail-closed.
/// </summary>
public static class ApiApplication
{
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddFamilyTreeObservability(builder.Configuration);
        var identityProviders = InteractiveOidc.Configure(builder);
        var privateApiEnabled = PrivateApiComposition.Configure(builder, identityProviders);
        var app = builder.Build();
        if (privateApiEnabled)
        {
            // Resolve registered disposable instances so the host owns their
            // lifetime even when no private request reaches the endpoint layer.
            _ = app.Services.GetRequiredService<SqliteFamilyStore>();
            _ = app.Services.GetRequiredService<SqlitePrincipalRegistry>();
            _ = app.Services.GetRequiredService<SqliteTreeReadSource>();
            _ = app.Services.GetRequiredService<SqliteReviewedGedcomImportProvider>();
            _ = app.Services.GetRequiredService<X509Certificate2>();
        }
        
        // Local, privacy-filtered diagnostics only. No exporter is configured.
        app.UseBoundedRequestTelemetry();
        
        
        // Only explicitly marked routes may pass in opt-in loopback development.
        app.UsePrivateApiBoundary(privateApiEnabled);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapInteractiveOidc(identityProviders);
        app.MapPrivateApiEndpoints(identityProviders);
        
        app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "FamilyTree.Api" }))
           .WithName("Health");
        app.MapGet("/api/v1/capabilities", (HttpContext context) =>
        {
            if (privateApiEnabled && context.Request.IsHttps &&
                PrivateApiBoundary.IsLoopbackRequest(context))
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(new
                {
                    genealogyExchange = "GEDCOM 7 (authorized local loopback)",
                    treeDefaults = new TreeOptions(),
                    authorization = "local-loopback-oidc-cookie",
                    publicFamilyRecords = false,
                    privateApi = true,
                    membershipActions = new[]
                    {
                        "invite", "accept", "decline-invitation", "approve", "decline-member",
                        "pause", "resume", "leave", "revoke", "promote"
                    },
                    mutationCapabilities = new[]
                    {
                        "scoped-person-propose",
                        "scoped-person-review",
                        "scoped-person-quarantine",
                        "scoped-person-undo",
                        "scoped-relationship-propose",
                        "scoped-relationship-review",
                        "scoped-relationship-quarantine",
                        "scoped-relationship-undo",
                        "scoped-relationship-visibility"
                    },
                    profileClaimCapabilities = new[]
                    {
                        "propose",
                        "list-pending",
                        "review",
                        "withdraw",
                        "audit"
                    },
                    gedcomCapabilities = new[]
                    {
                        "authority-grant",
                        "authority-revoke",
                        "import-preview",
                        "import-stage",
                        "import-review",
                        "import-approve",
                        "import-reject",
                        "export"
                    }
                });
            }

            return Results.Ok(new
            {
                genealogyExchange = "GEDCOM 7 (planned adapter)",
                treeDefaults = new TreeOptions(),
                authorization = "not yet configured",
                publicFamilyRecords = false,
                privateApi = false,
                membershipActions = Array.Empty<string>(),
                mutationCapabilities = Array.Empty<string>(),
                profileClaimCapabilities = Array.Empty<string>(),
                gedcomCapabilities = Array.Empty<string>()
            });
        }).WithName("Capabilities");
        return app;
    }

    internal static FamilyOutcome ClassifyHttpWorkflowOutcome(int statusCode) =>
        statusCode == StatusCodes.Status501NotImplemented ? FamilyOutcome.Denied :
        statusCode >= 500 ? FamilyOutcome.Failed :
        statusCode >= 400 ? FamilyOutcome.Denied :
        FamilyOutcome.Allowed;

    internal static void UseBoundedRequestTelemetry(this IApplicationBuilder app)
    {
        app.Use(async (context, next) =>
        {
            var operation = FamilyTelemetry.ClassifyPath(context.Request.Path.Value);
            var stopwatch = Stopwatch.StartNew();
            using var activity = FamilyTelemetry.Start(operation);
            // Default to failure if downstream middleware throws before writing a status.
            // We must not record a false success for an unhandled exception.
            var statusCode = StatusCodes.Status500InternalServerError;
            try
            {
                await next(context);
                statusCode = context.Response.StatusCode;
            }
            finally
            {
                if (activity is not null && statusCode >= StatusCodes.Status500InternalServerError)
                    activity.SetStatus(ActivityStatusCode.Error, description: null);
                FamilyTelemetry.Record(operation, statusCode, stopwatch.Elapsed);
                if (statusCode >= 500)
                {
                    var outcome = ClassifyHttpWorkflowOutcome(statusCode);
                    using var workflow = FamilyTelemetry.StartWorkflow(FamilyWorkload.Authorization);
                    FamilyTelemetry.CompleteWorkflowSpan(workflow, outcome);
                    FamilyTelemetry.RecordWorkflow(FamilyWorkload.Authorization, outcome,
                        stopwatch.Elapsed);
                }
            }
        });
    }
}
