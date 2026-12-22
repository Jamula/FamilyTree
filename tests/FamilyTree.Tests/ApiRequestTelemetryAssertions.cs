using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using FamilyTree.Api;
using FamilyTree.ServiceDefaults;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

internal static class ApiRequestTelemetryAssertions
{
    internal static async Task RunAsync()
    {
        var measurements = new List<string>();
        var spans = new List<Activity>();
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == FamilyTelemetry.SourceName &&
                instrument.Name == "familytree.http.requests")
                listener.EnableMeasurementEvents(instrument);
        };
        metrics.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            measurements.Add(string.Join("|", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))));
        metrics.Start();
        using var traces = new ActivityListener
        {
            ShouldListenTo = source => source.Name == FamilyTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => spans.Add(activity)
        };
        ActivitySource.AddActivityListener(traces);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.UseBoundedRequestTelemetry();
        app.MapGet("/health", () => Results.Ok());
        app.MapGet("/denied", () => Results.StatusCode(StatusCodes.Status403Forbidden));
        app.MapGet("/failure", () => Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
        app.MapGet("/exception", (Func<IResult>)(() =>
            throw new InvalidOperationException("synthetic-secret-message")));
        await app.StartAsync();
        using var client = app.GetTestClient();

        Check((await client.GetAsync("/health?name=synthetic-secret")).StatusCode == HttpStatusCode.OK,
            "api success");
        var healthSpan = spans[^1];
        Check((await client.GetAsync("/denied")).StatusCode == HttpStatusCode.Forbidden, "api denial");
        var deniedSpan = spans[^1];
        Check((await client.GetAsync("/failure")).StatusCode == HttpStatusCode.ServiceUnavailable,
            "api failure");
        var failureSpan = spans[^1];
        var exceptionObserved = false;
        try
        {
            await client.GetAsync("/exception");
            throw new InvalidOperationException("exception did not propagate");
        }
        catch (InvalidOperationException ex) when (ex.Message == "synthetic-secret-message")
        {
            exceptionObserved = true;
        }
        Check(exceptionObserved, "api exception propagated");
        var exceptionSpan = spans[^1];

        Check(healthSpan.Status != ActivityStatusCode.Error &&
            string.IsNullOrEmpty(healthSpan.StatusDescription), "api health span");
        Check(deniedSpan.Status != ActivityStatusCode.Error &&
            string.IsNullOrEmpty(deniedSpan.StatusDescription), "api denial span");
        Check(failureSpan.Status == ActivityStatusCode.Error &&
            string.IsNullOrEmpty(failureSpan.StatusDescription), "api failure span");
        Check(exceptionSpan.Status == ActivityStatusCode.Error &&
            string.IsNullOrEmpty(exceptionSpan.StatusDescription), "api exception span");
        Check(measurements.All(value => !ContainsSensitiveText(value)) &&
            spans.All(span => !ContainsSensitiveText(span.DisplayName) &&
                !ContainsSensitiveText(span.StatusDescription) &&
                span.TagObjects.All(tag => !ContainsSensitiveText(tag.Value?.ToString()))),
            "api request data excluded");

        var workflows = new List<string>();
        using var workflowMetrics = new MeterListener();
        workflowMetrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == FamilyTelemetry.SourceName &&
                instrument.Name == "familytree.workflow.operations")
                listener.EnableMeasurementEvents(instrument);
        };
        workflowMetrics.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            workflows.Add(string.Join("|", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))));
        workflowMetrics.Start();
        Activity.Current = null;
        using var failed = FamilyTelemetry.StartWorkflow(FamilyWorkload.GraphTraversal);
        PrivateApiEndpoints.RecordBoundedWorkflow(
            FamilyWorkload.GraphTraversal, FamilyOutcome.Failed, TimeSpan.FromMilliseconds(1), failed);
        Check(workflows.Any(value =>
                value.Contains("workload=graph", StringComparison.Ordinal) &&
                value.Contains("outcome=failed", StringComparison.Ordinal)) &&
            workflows.All(value => !ContainsSensitiveText(value)) &&
            failed is not null && failed.Status == ActivityStatusCode.Error &&
            string.IsNullOrEmpty(failed.StatusDescription),
            "graph failure recorded without exception text");

        var decisions = new List<string>();
        using var decisionMetrics = new MeterListener();
        decisionMetrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == FamilyTelemetry.SourceName &&
                instrument.Name == "familytree.authorization.decisions")
                listener.EnableMeasurementEvents(instrument);
        };
        decisionMetrics.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            decisions.Add(string.Join("|", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))));
        decisionMetrics.Start();
        var unexpected = false;
        try
        {
            await PrivateApiMutationEndpoints.ExecuteAuthorizationAsync(() =>
                Task.FromException<IResult>(new InvalidOperationException("synthetic-secret-message")));
        }
        catch (InvalidOperationException)
        {
            unexpected = true;
        }
        Check(unexpected && decisions.Any(value => value.Contains("denied", StringComparison.Ordinal)) &&
            decisions.All(value => !ContainsSensitiveText(value)),
            "unexpected authorization failure counted without exception text");
        Console.WriteLine("PASS API request telemetry failure status and privacy");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static bool ContainsSensitiveText(string? value) =>
        value?.Contains("synthetic-secret-message", StringComparison.Ordinal) == true ||
        value?.Contains("synthetic-secret", StringComparison.Ordinal) == true;
}
