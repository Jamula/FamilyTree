# Local development (.NET 11)

The repository targets the **.NET 11 GA SDK** and `net11.0` in every app and test project.

## Prerequisites
- Install the free [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).
- Git, a terminal, and optionally VS Code or Visual Studio supporting .NET 11.
- No Azure subscription, Cloudflare account, Docker, or paid AI service is needed to build or test this foundation.

## Build and run
```bash
dotnet --version
dotnet restore FamilyTree.slnx
dotnet build FamilyTree.slnx -c Release
dotnet run --project tests/FamilyTree.Tests/FamilyTree.Tests.csproj -c Release
dotnet run --project src/FamilyTree.Web/FamilyTree.Web.csproj
```
For the development API, use `dotnet run --project src/FamilyTree.Api/FamilyTree.Api.csproj` in a second terminal.

**Important:** The web page is only a landing page, not an authenticated genealogy app. The API deliberately returns 501 for people/tree endpoints until access control is implemented. Do not run the prototype with private family data.

## Synthetic browser tests

The local Playwright suite runs the web app on loopback port 5187 and exercises
the public fictional explorer and in-memory review workbench at desktop and
mobile viewport sizes. Install Node.js 20 or later, then run:

```powershell
npm ci --prefix tests\browser
npx --prefix tests\browser playwright install chromium
npm test --prefix tests\browser
```

The suite starts its own web process, disables OTLP and private API mode, and
fails if the port is occupied. It is not currently a CI check and does not
replace authenticated browser, real screen-reader, or owner acceptance testing
tracked in #11 and #90. Use synthetic data only.

To reproduce the CI coverage measurement and hard gates locally:
```bash
dotnet tool restore
dotnet dotnet-coverage collect "dotnet tests/FamilyTree.Tests/bin/Release/net11.0/FamilyTree.Tests.dll" --output coverage-main.cobertura.xml --output-format cobertura
dotnet dotnet-coverage collect "dotnet tests/FamilyTree.DevCert.Tests/bin/Release/net11.0/FamilyTree.DevCert.Tests.dll" --output coverage-devcert.cobertura.xml --output-format cobertura
dotnet dotnet-coverage collect "dotnet tests/FamilyTree.DevGoogle.Tests/bin/Release/net11.0/FamilyTree.DevGoogle.Tests.dll" --output coverage-devgoogle.cobertura.xml --output-format cobertura
dotnet dotnet-coverage merge coverage-main.cobertura.xml coverage-devcert.cobertura.xml coverage-devgoogle.cobertura.xml --output coverage.cobertura.xml --output-format cobertura --remove-input-files
python3 scripts/report-coverage.py coverage.cobertura.xml --min-overall 95 --min-domain 95
python3 scripts/report-component-coverage.py coverage.cobertura.xml \
  --min-overall-line 95 --min-overall-branch 90 \
  --min-component Domain=95 --min-component-branch Domain=90 \
  --min-component Persistence=95 --min-component-branch Persistence=90 \
  --min-component Api=95 --min-component-branch Api=90 \
  --min-component Web=95 --min-component-branch Web=90 \
  --min-component Mcp=95 --min-component-branch Mcp=90 \
  --min-component ServiceDefaults=95 --min-component-branch ServiceDefaults=90 \
  --min-component SyntheticDemo=95 --min-component-branch SyntheticDemo=90
```
CI enforces **>=95% measured source lines and >=90% measured source branches** overall and for every listed executable component as required hard gates (alongside `>=95%` instrumented overall and Domain line coverage). `scripts/report-component-coverage.py` also requires `FamilyTree.Recovery` at those thresholds without a repeated workflow flag. AppHost source coverage is not in this collect. The reports use only measured source observations; missing, malformed, partial, or unmeasured Cobertura data fails closed.

## CI and cost
PR checks use GitHub's standard hosted runners for this public repository; GitHub documents those runners as free for public repositories. The workflow generates coverage without uploading artifact storage or enabling usage-billed AI Code Quality. Do not enable paid services or deployments without explicit owner approval. See [cost_policy.md](cost_policy.md) and [engineering_velocity.md](engineering_velocity.md).

## Local orchestration
Aspire/AppHost and OpenTelemetry service defaults are tracked separately in #23 and #22 and must preserve optional, no-cost local operation.
