# FamilyTree local MCP agent playground (#44, #45, #46)

The project includes a `.NET 11` local **stdio** server built with the official Model Context Protocol **C# SDK 2.5.0**, and a completely fictional 32-person, 5-generation extended family.

**This is only a synthetic demo. The repository never contains actual Jamula family records or private household details.** The agent tools cannot query the production API, filesystem, GitHub emails, chats or any real-person store. A tool proposal is kept only in process memory and is never approved or saved to genealogy data.

## Start locally

Install the .NET 11 SDK, clone this repository and from the repository root:

```sh
dotnet restore FamilyTree.slnx
dotnet build FamilyTree.slnx --configuration Release
dotnet run --project src/FamilyTree.Mcp/FamilyTree.Mcp.csproj --configuration Release
```

The terminal waits for MCP JSON-RPC messages on **stdin** and sends MCP responses on **stdout**. Normal output is not a CLI prompt. Stdio diagnostics use **stderr**, not stdout, to avoid corrupting the MCP channel. The process does not listen on an HTTP port or require Docker, Azure, Cloudflare, any account or model API key.

## GitHub Copilot / VS Code

The repository contains workspace-root `.mcp.json` in the new portable Copilot configuration format. Open the repository in VS Code, select **Chat: Open Customizations → MCP Servers**, and allow the `familytree-fictional` server. Ensure the Copilot session has access to the .NET 11 SDK and runs commands from the repository root. This config is for local code and fictional data, not a hosted MCP service. See [VS Code MCP config](https://code.visualstudio.com/docs/agents/reference/mcp-configuration).

## Tools

| Tool | Behavior |
|---|---|
| `FamilyOverview` | Report fictional dataset size, read-only scope and draft limits |
| `ListDemoPeople` | List fictional people with stable GUIDs |
| `SearchDemoPeople` | Case-insensitive fictional name search |
| `InspectDemoPerson` | Show a fictional person and their fictional relations |
| `ListDemoRelationships` | List typed and labeled fictional connections |
| `ProposeDemoPerson` | Stage fictional new-person draft in memory (not approved) |
| `ProposeDemoRelationship` | Stage link draft between existing fictional people |
| `ListDemoDrafts` | Read in-process drafts (lost when server exits) |

Try: **"Using familytree-fictional tools, list the fictional people, propose a new person named Fictional Proposal, and show that proposal in the draft list. Do not publish anything."** Relationship proposals must use two people already in the fictional catalog, not pending person drafts.

## CI and safety

- `scripts/smoke-mcp.py` exercises MCP initialization, tool discovery, the synthetic overview, and staging and listing a pending, unapproved, unpersisted person draft over stdio on the standard public GitHub Actions runner. It does not invoke `ListDemoPeople` or restart the process.
- `McpStdioRestartEvidenceAssertions` starts a fresh local stdio process, invokes `ListDemoPeople`, stages an unapproved in-memory person draft, then restarts the process and proves that draft is gone.
- `SyntheticDemoAssertions` validates stable fictional IDs, relationship endpoints, no self-links, a disconnected person, step relationships and the five-generation chain.
- Proposals are explicitly **pending**, unapproved and ephemeral. No tool can approve, persist, delete or export actual genealogy data.
- MCP startup fails closed unless the reviewed synthetic tool class and exact method set are the only registered MCP tools. Local capability and consent negotiation (`McpIdentityBinder`, `McpCapabilityPolicy`) grants only requested, explicitly consented synthetic capabilities and scopes; private data and publication remain denied.
- `McpProposalWorkflow` enforces scoped create/update/link proposal staging, unconditional direct-write rejection, mandatory independent human moderator review (rejecting self-approval and agent identities), and sanitized audit logging (verified same-tenant human moderator only; hashed actor IDs and fixed reason codes, zero raw prompt or note text).
- `EncryptedPerUserDraftStore` provides AES-256-GCM authenticated per-user local draft storage with separated per-user keys, atomic temp-file writes, clear reset/delete (cryptographic erasure), and redacted errors. The public synthetic demo stdio tools remain ephemeral and in-memory.
- `McpHttpTransportGuard` defines fail-closed production HTTP transport policy checks (disabled by default until M02 `#9`/`#10`/`#12`/`#90` and explicit owner approval, requiring TLS, exact non-loopback `Host`, strict `https://` `Origin`, verified identity, and bounded rate limits). No HTTP listener is registered in `FamilyTree.Mcp`.
- **Remote agent / cloud chat evaluation**: Stdio does not make this localhost service accessible from ChatGPT web/mobile, GitHub.com cloud Copilot, or other remote cloud agents—those environments cannot reach `localhost` without an authenticated, TLS-protected HTTPS MCP deployment, independent security review, and explicit owner hosting/cost approval. Never expose the stdio app as a public anonymous endpoint or tunnel. See [MCP security gates](mcp_security_gates.md) for the full threat matrix and capability evaluation.
- MCP tooling is not an identity/authorization solution on its own. Integrate with verified membership and approvals in `#9`, `#10`, `#12`, `#90`, and `#46` before attempting to use actual family records.
- Product version remains **0.1.0 until the MVP is approved**. Hosting stays at $0 incremental; zero paid cloud resources are provisioned.

## Scope tracking

Parent gateway work: [#44](https://github.com/Jamula/FamilyTree/issues/44); fictional dataset: [#45](https://github.com/Jamula/FamilyTree/issues/45); approved real-family write access, remote ChatGPT connections and privacy controls: [#46](https://github.com/Jamula/FamilyTree/issues/46).
