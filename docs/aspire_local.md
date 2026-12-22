# Aspire 17 local development, no cloud charges (#23)

Aspire 17 provides a local developer dashboard and project orchestration. This project uses **free .NET 11**, **Aspire.Hosting.AppHost 17.0.2** and **Aspire.Hosting.Dotnet 17.0.2**. In 17.0 the modern supported API is `AddDotnetProject`; legacy `AddProject` is obsolete.

## Single command (Windows, macOS or Linux)
```sh
dotnet run --project src/FamilyTree.AppHost/FamilyTree.AppHost.csproj
```
The AppHost resolves the matching free Aspire CLI with DNX. If the CLI is already installed, `aspire run` is also supported; see [Aspire setup](https://aspire.dev/get-started/aspire-sdk/).

AppHost coordinates:
- API on localhost port 5181, `/health` and `/api/v1/capabilities`.
- Web on localhost port 5182, public landing page and `/health`.
- Aspire local Dashboard for resource status, traces and metrics.

The AppHost probes `/health` explicitly through each resource's named `http` endpoint; the API's separate `https` endpoint remains available but is not used for readiness. This keeps the default orchestration probes on loopback HTTP without requiring an HTTPS certificate for service health.

Only **synthetic** requests are permitted; no production family data or secrets. Private genealogy API endpoints deliberately respond HTTP 501 until membership and branch privacy are fully implemented.

## Observability
API and Web use native `FamilyTelemetry` tracing and metrics plus the opt-in OTLP exporter (see [otel_local.md](otel_local.md) and [observability.md](observability.md)). This AppHost opts both resources in via:
- `FAMILYTREE_OTLP_ENABLED=true`
- `FAMILYTREE_OTLP_SCRUBBER_ENABLED=true`
- `FAMILYTREE_REMOTE_OTLP_APPROVED=false` (explicitly locks AppHost to loopback OTLP even if a parent shell sets remote flags)

If the dashboard does not show telemetry, verify its localhost OTLP endpoint is present; never substitute a remote vendor endpoint without explicit `$0` owner approval, HTTPS (TLS), active scrubbing, bounded sampling (`<= 0.25`), and collector retention/quota caps. The opt-in local tracer defaults to `AlwaysOnSampler` (`FAMILYTREE_OTLP_SAMPLING_RATIO=1.0`), sampling allowed custom spans even under an unrecorded parent, while `FamilyTelemetryScrubberProcessor` strips any non-allowlisted tags/status descriptions and drops spans with events or baggage. Framework request traces and application logs are not exported over OTLP. Aspire can separately display process stdout/stderr, which is not guaranteed to be scrubbed; use synthetic data only.

## Containerless mode
No Docker, Postgres, Redis, Azure, Cloudflare, managed storage, external AI or payment method is required for this AppHost. No self-hosted or production runtime needs Aspire.

## Alternative without Aspire
```sh
dotnet run --project src/FamilyTree.Api/FamilyTree.Api.csproj --urls http://127.0.0.1:5181
dotnet run --project src/FamilyTree.Web/FamilyTree.Web.csproj --urls http://127.0.0.1:5182
```
Run those two commands in separate terminal sessions. OTLP stays off in ordinary `dotnet run` unless explicitly enabled.

## Verification: CI process smoke vs local Windows dashboard inspection

### 1. CI process smoke (automated, headless)
```sh
dotnet restore FamilyTree.slnx
dotnet build FamilyTree.slnx -c Release
dotnet run --project tests/FamilyTree.Tests/FamilyTree.Tests.csproj --no-build --configuration Release
bash scripts/smoke-http.sh
bash scripts/smoke-aspire.sh
```
`scripts/smoke-aspire.sh` starts the real Debug AppHost, verifies API (`http://127.0.0.1:5181/health`) and Web (`http://127.0.0.1:5182/health`) respond healthy, verifies `/api/v1/capabilities` reports `"publicFamilyRecords":false`, and verifies `/api/v1/people` fails closed with HTTP `501`. Windows Git Bash needs `python3` on `PATH`; the script retries temporary-log cleanup if Windows still holds Aspire process handles.

**Distinction:** `scripts/smoke-aspire.sh` is a **CI process smoke only**. It does **not** open or inspect the interactive Aspire Dashboard UI, verify dashboard metric graphs, or prove cross-service trace correlation. A passing CI process smoke is not local dashboard inspection evidence.

### 2. Reproducible Windows local Aspire AppHost + OTel dashboard steps (interactive)
1. Open an **interactive** PowerShell terminal at the repository root and put the local .NET 11 SDK on `PATH`:
   ```powershell
   $env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
   $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
   dotnet --version
   ```
2. Complete one-time local HTTPS development certificate trust (required on Windows because Aspire CLI invokes `dotnet dev-certs https --trust` and displays an interactive Windows certificate dialog; headless/non-interactive shells cannot dismiss this prompt):
   ```powershell
   dotnet dev-certs https --trust
   ```
3. Build and launch the AppHost (ensure localhost ports `5181` and `5182` are free first):
   ```powershell
   dotnet build FamilyTree.slnx --configuration Release
   dotnet run --project src\FamilyTree.AppHost\FamilyTree.AppHost.csproj
   ```
4. Open the local Aspire Dashboard URL printed in the terminal (never paste or share its `?t=...` authentication token in issues, PRs, or logs). Confirm both `api` and `web` resources reach `Running` / `Healthy`.
5. In a **second** PowerShell window, send synthetic success, capabilities, fail-closed denial, and unknown-path requests:
   ```powershell
   Invoke-WebRequest http://127.0.0.1:5181/health | Select-Object StatusCode, Content
   Invoke-WebRequest http://127.0.0.1:5181/api/v1/capabilities | Select-Object StatusCode, Content
   try { Invoke-WebRequest http://127.0.0.1:5181/api/v1/people } catch { $_.Exception.Response.StatusCode.value__ } # expects 501
   try { Invoke-WebRequest "http://127.0.0.1:5181/api/v1/people/synthetic-id-999?name=SyntheticMarker" } catch { $_.Exception.Response.StatusCode.value__ } # expects 404
   Invoke-WebRequest http://127.0.0.1:5182/health | Select-Object StatusCode, Content
   ```
6. In the Aspire Dashboard:
   - **Traces:** Filter by `api` and `web`, confirm `familytree.http` spans exist (and `familytree.workflow` spans when workflow handlers run), and verify only allowlisted `familytree.*` attributes appear — zero query markers (`SyntheticMarker`), zero IDs (`synthetic-id-999`), zero headers, tokens, or exception strings.
   - **Metrics:** Inspect `familytree.http.requests` and `familytree.http.duration` for both resources (and `familytree.workflow.*`, `familytree.authorization.decisions`, `familytree.gedcom.validations`, `familytree.moderation.*`, `familytree.ai.tokens` when those workflows are exercised).
   - **Structured Logs:** Verify no FamilyTree OTLP SDK logs are exported.
   - Do not copy dashboard URLs, auth tokens, console logs, or raw telemetry dumps into public issues or PRs; report only tested configuration and pass/fail summaries.
   - Note: `web` references `api` in AppHost for service discovery, while public `/` and `/health` routes currently make no API call unless private tree mode is explicitly configured.

Issue [#41](https://github.com/Jamula/FamilyTree/issues/41) remains open until interactive dashboard inspection and live wiring across all M02/M03 feature routes are accepted. Managed remote telemetry remains disabled and subject to reviewed sampling, retention, quotas, TLS, scrubbers, and explicit `$0` owner approval (see [observability.md](observability.md)).

### Verification evidence log
- **2026-12-22 (Windows, .NET SDK 11.0.101, AppHost-only restore/build; issue #41 remains open):**
  - This document's Aspire package pins match `src/FamilyTree.AppHost/FamilyTree.AppHost.csproj`: **Aspire.Hosting.AppHost 17.0.2** and **Aspire.Hosting.Dotnet 17.0.2**. `docs/otel_local.md` and `docs/observability.md` had no stale 17.0.0 package pin.
  - No `FamilyTree.slnx` or `FamilyTree.Tests` restore was run. Repository feeds and global NuGet config were not changed. NuGet audit and TLS were not disabled. No remote exporter or cloud resource was added.
  - `dotnet restore src\FamilyTree.AppHost\FamilyTree.AppHost.csproj --source https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json` exited 0 (restored in 1.26 sec).
  - `dotnet build src\FamilyTree.AppHost\FamilyTree.AppHost.csproj --configuration Release --no-restore --source https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json` exited 0 (`0 Warning(s)`, `0 Error(s)`, 1.80 sec).
  - This entry is AppHost restore/build evidence only. It is not `scripts/smoke-aspire.sh` CI process smoke and not interactive Aspire Dashboard inspection. Traces and metrics were not visually inspected. Issue #41 stays open.
  - Follow-up the same day: a Debug AppHost launch with `--no-restore` reached `Starting dashboard...` without blocking on certificate trust. Loopback probes then returned API `http://127.0.0.1:5181/health` 200, Web `http://127.0.0.1:5182/health` 200, `/api/v1/capabilities` 200 with `publicFamilyRecords=false` and `privateApi=false`, and `/api/v1/people` 501. The Aspire CLI looks for the Debug AppHost executable, so a Release-only `--no-restore` launch cannot start the host. The process was stopped afterward. The dashboard UI was not opened, and traces/metrics were not visually inspected. No dashboard URL or login token was recorded. No private mode, remote exporter, or cloud resource was enabled. `FamilyTree.Tests` was not restored or run: the configured feed stops at ModelContextProtocol 2.4.1 while the repo requires 2.5.0, and that package was not downgraded.
- **2026-12-05 (Windows `.NET 11.0.100`, Release build & `FamilyTree.Tests`):**
  - Added bounded workflow instrumentation and privacy helpers in `FamilyTree.ServiceDefaults` covering all five workflow domains (`InstrumentedTreeProjection`, `InstrumentedFamilyAuthorization`, `InstrumentedGedcomWorkflow`, `InstrumentedModerationWorkflow`, `InstrumentedAiWorkflow`) plus `FamilyTelemetryScrubberProcessor` and strict remote OTLP guard (owner approval + HTTPS TLS + active scrubber + `<= 0.25` remote sampling ratio).
  - Automated `TelemetryWorkflowEvidenceAssertions` + `OtlpDeliveryAssertions` + `ServiceDefaultsAdversarialAssertions` + `WebRequestTelemetryAssertions` verified zero leakage across normal, denial, cancellation, and exception paths, logger isolation, disabled/misconfigured/unreachable OTLP collectors (`http/protobuf` and `grpc`), and remote opt-in guard enforcement.
  - Local `dotnet-coverage` Cobertura measurement on `FamilyTree.ServiceDefaults`: **100.0% source lines (446/446)** and **98.65% source branches (293/297)** (exceeding the >=95% line / >=90% branch target).
  - Headless Windows AppHost launch check confirmed Debug AppHost builds cleanly (`0 warnings, 0 errors`) and verified that Windows Aspire CLI requires one-time interactive `dotnet dev-certs https --trust` (non-interactive shells block on the certificate trust prompt); interactive Windows dashboard inspection remains a manual developer step.
- **2026-11-24 (Linux, PR #116, commit `49476d0`):**
  - Actual Debug AppHost reported API and Web healthy through `aspire wait`, both HTTP health requests succeeded, and the dashboard telemetry API returned six API and four Web `familytree.http` spans with only `familytree.operation` and no synthetic query marker.
  - Loopback OTLP/HTTP test receiver verified unrecorded parent sampling, signal-specific paths (`/v1/traces`, `/v1/metrics`), bounded outcomes, marker redaction, and resilience to rejected (503) and stopped collectors.

## Zero-cost and privacy gates
Use only localhost, with only synthetic people. Aspire does not authorize provisioning cloud services. Never `aspire publish` or deploy without a separately reviewed `$0` plan and owner approval. No family data may be inserted into public logs, console output or telemetry.
