# OpenTelemetry setup with the $0 privacy guard

`FamilyTree.ServiceDefaults` uses stable OpenTelemetry 1.21.0. Native `FamilyTelemetry` instruments use only allowlisted, bounded labels (see [observability.md](observability.md)). The OpenTelemetry SDK and OTLP exporter are **off by default**. No application or framework logs are exported.

## Configuration reference
| Variable | Default | Rules |
|---|---|---|
| `FAMILYTREE_OTLP_ENABLED` | `false` | Must be `true` to register any OpenTelemetry SDK provider or OTLP exporter. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | unset | Required when enabled. Absolute `http://` or `https://` URI with no userinfo/credentials, query string, or fragment. Non-loopback requires `https://`. |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | `grpc` | Accepted values: `grpc` or `http/protobuf`. Any other value fails startup closed. |
| `FAMILYTREE_REMOTE_OTLP_APPROVED` | `false` | Must be `true` for any non-loopback endpoint. Never set without written `$0` cost and privacy approval. Pinned to `false` in `FamilyTree.AppHost`. |
| `FAMILYTREE_OTLP_SCRUBBER_ENABLED` | `true` | `FamilyTelemetryScrubberProcessor` is always attached before export. Setting any value other than `true` fails startup closed. |
| `FAMILYTREE_OTLP_SAMPLING_RATIO` | `1.0` loopback / `0.1` remote | Finite number in `(0, 1.0]` for loopback, or `(0, 0.25]` for remote endpoints. Out-of-range or non-numeric values fail startup closed. |

## Opt-in local Aspire Dashboard
When the Aspire AppHost runs (see [aspire_local.md](aspire_local.md)), it orchestrates `api` and `web` on localhost and sets:
- `FAMILYTREE_OTLP_ENABLED=true`
- `FAMILYTREE_OTLP_SCRUBBER_ENABLED=true`
- `FAMILYTREE_REMOTE_OTLP_APPROVED=false`

Aspire supplies its **localhost** OTLP endpoint and protocol automatically. Dashboard inspection uses synthetic requests only; retention is ephemeral in-memory for the life of the AppHost process.

## Without Aspire
Run the API or Web without any OTLP configuration and zero OpenTelemetry SDK or exporter services are registered.

To opt in with a local collector on bash:
```bash
FAMILYTREE_OTLP_ENABLED=true \
OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317 \
OTEL_EXPORTER_OTLP_PROTOCOL=grpc \
dotnet run --project src/FamilyTree.Api/FamilyTree.Api.csproj
```

To opt in with a local collector on Windows PowerShell:
```powershell
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
$env:FAMILYTREE_OTLP_ENABLED = "true"
$env:OTEL_EXPORTER_OTLP_ENDPOINT = "http://127.0.0.1:4318"
$env:OTEL_EXPORTER_OTLP_PROTOCOL = "http/protobuf"
$env:FAMILYTREE_OTLP_SCRUBBER_ENABLED = "true"
$env:FAMILYTREE_REMOTE_OTLP_APPROVED = "false"
dotnet run --project src\FamilyTree.Api\FamilyTree.Api.csproj --urls http://127.0.0.1:5181
```

## Failure, redaction, and remote opt-in guarantees
- **Exporter disabled:** Absent or `false` `FAMILYTREE_OTLP_ENABLED` registers zero SDK services even if `OTEL_EXPORTER_OTLP_ENDPOINT` is present.
- **Misconfigured exporter:** Invalid endpoint URLs, embedded credentials (`user:pass@`), query strings, fragments, unsupported protocols, disabled scrubber settings, plaintext remote URLs, or out-of-range sampling ratios fail fast at startup with `InvalidOperationException` before any exporter opens a connection.
- **Unreachable or rejecting local collector:** Both `http/protobuf` and `grpc` OTLP exporters fail safely in the background when the loopback collector rejects exports (HTTP 503) or is unreachable/stopped; application requests and workflows continue without throwing or leaking sensitive strings.
- **Defense-in-depth scrubbing:** `FamilyTelemetryScrubberProcessor` strips any non-allowlisted tag key or value, clears `TraceStateString` and `StatusDescription`, sanitizes and drops non-allowlisted `DisplayName`s, and drops spans containing `ActivityEvent`s, `ActivityLink`s, or `Baggage`.
- **No SDK log export:** Framework and application `ILogger` messages and exception strings are never wired into OTLP export.
- **W3C context fail-closed:** Untrusted inbound `baggage` or `tracestate` prevents `familytree.http` and `familytree.workflow` spans from being started.
- **Remote OTLP `$0` gate:** Non-loopback export is refused unless **all four** conditions hold: explicit owner approval (`FAMILYTREE_REMOTE_OTLP_APPROVED=true`), HTTPS (`https://`) TLS transport, active scrubber (`FamilyTelemetryScrubberProcessor`), and bounded sampling (`<= 0.25`, default `0.1`). Before provisioning any remote collector, define collector-side retention (<= 14 days traces, <= 30 days aggregate metrics) and hard daily ingest quotas (<= 100 MB/day, <= 50k spans/day, <= 10k active series, drop-on-cap) under written `$0` / owner-approved budget review.

## Privacy and costs
- No HTTP URL, query string, token, person/branch/family/tenant ID, family relationship, GEDCOM content/pointer/filename, moderation edit description, AI prompt/answer/citation, or email is included in `FamilyTelemetry` span or metric tags.
- External OpenTelemetry auto-instrumentation or SDK logging is **not** enabled; any future addition requires a privacy regression test before use.
- Public genealogy routes remain fail-closed (`HTTP 501`) until real authorization and private mode approval are complete.
