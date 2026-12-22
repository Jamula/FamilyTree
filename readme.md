# FamilyTree

> Privacy-first family genealogy. **Version 0.1.0, pre-MVP.** This public repository uses fictional demonstration data only.

FamilyTree is an open-source, standards-oriented family heritage project, independent of Family Hub. Its aim is to help families preserve relationships and stories with explicit control over who can see or change each detail.

## Project status

Rechecked **2026-12-22 10:31 Pacific / 18:31 UTC** against native GitHub milestones on `main` `5c5b23aaa17206ed41cf964d7ff3e2120d464d2d`. If this snapshot and GitHub disagree, trust the [milestones](https://github.com/Jamula/FamilyTree/milestones) and [open issues](https://github.com/Jamula/FamilyTree/issues?q=is%3Aissue+is%3Aopen). Product version remains **0.1.0**. A green CI run is not MVP acceptance. No open issue lacked a milestone at this recheck.

| Milestone | Open | Closed | Meaning |
| --- | ---: | ---: | --- |
| [M01 · Foundation](https://github.com/Jamula/FamilyTree/milestone/1) | 0 | 9 | Complete. Not a release. |
| [M02 · Private Family MVP](https://github.com/Jamula/FamilyTree/milestone/2) | 8 | 14 | Current. Not owner-accepted. One of the eight is this documentation refresh, not a product gate. |
| [M03 · Collaboration and AI](https://github.com/Jamula/FamilyTree/milestone/3) | 5 | 0 | Planned. Live activation is blocked on M02. |
| [M04 · Expansion](https://github.com/Jamula/FamilyTree/milestone/4) | 1 | 0 | Planned. |

### Still open

These are the acceptance issues. Closing a foundation or tooling issue does not close them.

| Milestone | Issue | What is still required |
| --- | --- | --- |
| M02.01 | [#9](https://github.com/Jamula/FamilyTree/issues/9) | Real Google and Microsoft OIDC, plus durable invite, approve, and revoke membership. Not accepted. |
| M02.01 | [#10](https://github.com/Jamula/FamilyTree/issues/10) | Persist and enforce family, branch, person, field, and media authorization on real APIs. |
| M02.02 | [#11](https://github.com/Jamula/FamilyTree/issues/11) | Authorized person-centered tree across UI, API, and persistence, including keyboard, touch, and screen-reader acceptance. |
| M02.02 | [#12](https://github.com/Jamula/FamilyTree/issues/12) | Durable multi-link editing with independent review and undo across restart. |
| M02.03 | [#13](https://github.com/Jamula/FamilyTree/issues/13) | Authorized GEDCOM 7 import, reconcile, and export round-trip. Default-off routes stay fail-closed. |
| M02.04 | [#67](https://github.com/Jamula/FamilyTree/issues/67) | Verified end-to-end behavior and the measured 95% line / 90% branch acceptance issue. A recorded coverage snapshot does not close it. |
| M02.05 | [#90](https://github.com/Jamula/FamilyTree/issues/90) | Owner acceptance of the local private-family vertical slice. Required before any version above 0.1.0. |
| M03 | [#14](https://github.com/Jamula/FamilyTree/issues/14) | Consented stories, sourced media, gratitude, and feedback. Synthetic groundwork is not live activation. |
| M03 | [#15](https://github.com/Jamula/FamilyTree/issues/15) | Opt-in, provider-neutral AI copilot. Disabled until privacy tests pass. No silent publishes. |
| M03 | [#16](https://github.com/Jamula/FamilyTree/issues/16) | Self-hosted deployment and any hosted alpha. No paid hosting without explicit approval. |
| M03 | [#41](https://github.com/Jamula/FamilyTree/issues/41) | Local Aspire and OpenTelemetry workflow evidence. No remote telemetry exporter. |
| M03 | [#46](https://github.com/Jamula/FamilyTree/issues/46) | MCP proposal review, permissions, and remote-agent security gates, including ChatGPT. |
| M04 | [#17](https://github.com/Jamula/FamilyTree/issues/17) | PWA, mobile readiness, and optional sponsorship that never buys private access. |

Dates, sub-milestone notes, and the longer gate list are in the [roadmap](docs/roadmap.md).

### Not done

**Software Factory (ASF) is not onboarded.** Checked-in consumer wiring is intact and intentionally disabled. `node tools/engineering-factory/cli.mjs readiness` returns `ok: true`, `ready: false`, and `mutationsExecuted: 0`. Enablement still needs explicit owner approval, exact-head independent security approval, [Jamula/SoftwareFactory#36](https://github.com/Jamula/SoftwareFactory/issues/36) (open), Spellbook sequencing, organization-admin verification of Copilot settings, and verified FamilyTree-scoped provider authorization. `$0` organization budgets are not that approval. See [engineering factory](docs/engineering_factory.md).

**ChatGPT is not connected.** The only supported agent path is a local stdio server over fictional data ([MCP demo](docs/mcp_demo.md)). ChatGPT web or mobile cannot reach that process. A remote connector needs [#46](https://github.com/Jamula/FamilyTree/issues/46), accepted M02 membership and edit gates ([#9](https://github.com/Jamula/FamilyTree/issues/9), [#10](https://github.com/Jamula/FamilyTree/issues/10), [#12](https://github.com/Jamula/FamilyTree/issues/12), [#90](https://github.com/Jamula/FamilyTree/issues/90)), authenticated TLS, independent security review, and explicit owner hosting approval. Do not tunnel the stdio server.

**True OIDC is not accepted.** Providers are disabled by default. A login does not create membership or genealogy access. [#9](https://github.com/Jamula/FamilyTree/issues/9) is open: Google live login and the invite, independent approval, and revocation path have not passed acceptance. A recorded Microsoft loopback callback with private access disabled is not that path. Closing [#126](https://github.com/Jamula/FamilyTree/issues/126) delivered certificate tooling only. See [OIDC local setup](docs/oidc_local_setup.md).

### What maturation takes

1. Finish the seven open M02 product issues in dependency order: [#9](https://github.com/Jamula/FamilyTree/issues/9) and [#10](https://github.com/Jamula/FamilyTree/issues/10), then [#11](https://github.com/Jamula/FamilyTree/issues/11), [#12](https://github.com/Jamula/FamilyTree/issues/12), and [#13](https://github.com/Jamula/FamilyTree/issues/13), then [#67](https://github.com/Jamula/FamilyTree/issues/67), then explicit owner sign-off on [#90](https://github.com/Jamula/FamilyTree/issues/90). Do not raise the version and do not load real family records.
2. Leave ASF disabled until SoftwareFactory#36, Spellbook order, organization-settings evidence, and a separate owner enablement decision all exist.
3. Do not connect ChatGPT until the [#46](https://github.com/Jamula/FamilyTree/issues/46) remote gates and [#90](https://github.com/Jamula/FamilyTree/issues/90) are accepted.
4. Keep M03 and M04 planned. Merged synthetic groundwork is not a usable family feature.

## What the app could look like

![Grayscale UI wireframes for FamilyTree: a person-centered family tree and a separate proposal review queue, populated with invented example people. Concept artwork, not a screenshot of a completed feature.](docs/assets/familytree-ui-wireframes.svg)

*Design wireframe, not a screenshot or production feature promise.* The tree navigator and fictional editing workbench already exist locally in simpler forms. The integrated private tree, real users, persistent review queue and full genealogy editing remain M02 work.

### Main interaction flows

| Area | Intended experience | Current availability |
| --- | --- | --- |
| Tree | Center a person, adjust ancestor/descendant depth, follow relationships | Fictional explorer and local SVG prototype; real family graph still blocked |
| People | Add people and create independent parent, partner or social links | Synthetic local workbench only |
| Review | Propose a change, approve/reject independently, undo approved edits | Fictional local workbench only |
| Privacy | Family, branch, person, field and media access policies | Domain rules; private-family API remains fail-closed |
| Import/export | GEDCOM 7 migration, previews, controlled export | Bounded subset implementation; full interoperability still in progress |

## Run the fictional demo locally

Requirements: [free .NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and Git. On Windows PowerShell:

```powershell
git clone https://github.com/Jamula/FamilyTree.git
cd FamilyTree
dotnet restore FamilyTree.slnx
dotnet run --project src/FamilyTree.Web/FamilyTree.Web.csproj --urls http://127.0.0.1:5182
```

Open **http://127.0.0.1:5182/demo** for the 32-person fictional explorer, or **http://127.0.0.1:5182/demo/workbench** for the local-only fictional create/review/link/undo workflow. The workbench resets at restart and must not be used for private or actual family records.

## Core design commitments

- Privacy defaults to **deny**. A login is not a genealogy Person or an automatic family membership.
- Preserve multiple typed independent relationships, including social associations and their provenance.
- Use GEDCOM 7 for interoperability and a versioned sidecar for concepts GEDCOM cannot preserve.
- Human approval controls updates; AI and remote agent tools cannot silently publish family data.
- Support an eventual self-hosted and hosted codebase without proprietary data lock-in.

## Architecture and delivery

- [Architecture and trust boundaries](docs/architecture.md), including a Mermaid diagram.
- [Roadmap and canonical milestone numbering](docs/roadmap.md), including provisional dates and issue groupings.
- [Local development](docs/development.md), [test strategy](docs/test_strategy.md), and [release readiness](docs/release_readiness.md).
- [Cost policy](docs/cost_policy.md) and [security boundary](docs/private_api_security_boundary.md).
- [GitHub issues](https://github.com/Jamula/FamilyTree/issues) and [pull requests](https://github.com/Jamula/FamilyTree/pulls) are the live source of work status.

**Current status:** See [Project status](#project-status). CI can build the .NET 11 web app, API, fictional demo, and security tests. The private-family MVP is not accepted. Private-family data endpoints stay fail-closed by default, and no production identity provider or real genealogy data is exposed.

**Cost and version controls:** Product version stays at **0.1.0** until explicit MVP acceptance. No incremental paid hosting or cloud services without approval.

## Privacy notice

**Never commit real relatives' identities, photos, birth/death dates, contacts, chat exports, GEDCOM files, authentication credentials, or secrets to this public repository.** Use only wholly fictional fixtures. Server authorization, not a hidden UI element, must enforce visibility.
