# OIDC provider hardening workstream (#9, #10, #46)

## Status
An exact, default-deny **configuration guard** is implemented, but this
does **not** authenticate anyone. It cannot validate JWT signatures or
mint memberships. All private family API routes must remain closed.

## Required server implementation
1. Choose explicitly trusted Google and/or Microsoft identity providers and
   registered client/audience IDs, supplied from encrypted runtime secrets or
   OS-protected per-user certificate stores. Don't commit tenant IDs, client
   secrets, refresh tokens, Graph admin tokens or keys.
2. Configure a maintained .NET bearer-token/OIDC authentication handler
   with provider metadata from the exact HTTPS issuer, TLS, JWKS signature
   verification, issuer/audience match, expiration/not-before, signature
   algorithm constraints, clock-skew limit and replay defenses as required.
3. For Microsoft, use an explicit tenant GUID; never enable `/common`,
   `/organizations`, or `/consumers` wildcards. Organizational tenants are
   enforced by default. Consumer Microsoft accounts
   (`9188040d-6c67-4c5b-b112-36a304b66dad`) are **rejected by default** and
   permitted only with explicit opt-in
   (`FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT=true`), exact canonical
   issuer `https://login.microsoftonline.com/9188040d-6c67-4c5b-b112-36a304b66dad/v2.0`,
   verified token audience + `tid` claim matching, and strict
   `(provider, issuer, subject)` separation in `VerifiedOidcSession`.
   Google issuer (`https://accounts.google.com`) and protocol are unchanged.
4. For Entra tenants that block client secrets, authenticate confidential-client
   authorization-code + PKCE token redemption using a short-lived RFC 7523
   `client_assertion` JWT (`PS256` default or `RS256`, with `x5t` and
   `x5t#S256` headers) signed by an explicit `CurrentUser\My` 40-hex
   certificate thumbprint. Certificate mode fails closed on missing,
   ambiguous, expired, not-yet-valid, non-RSA, weak (<2048-bit), or
   private-key-less certificates, and rejects combining certificate and
   client-secret settings with **zero client-secret fallback**.
5. Every authenticated principal must still have an active, server-stored
   family membership with explicit person, relationship and field grants.
   A valid token alone grants **zero** genealogy rights.
6. Keep person claims separately verified and admin-approved, with no
   self-approval. Pause/revoke must invalidate server-side grants immediately.
7. Integration tests must cover forged header, unsigned/expired/wrong-aud
   bearer token, public-key rotation, cross-tenant replay, consumer/org
   issuer confusion, revoked member, unknown person ID and field/media
   denial equivalence.
8. Remote MCP endpoints must additionally validate host/Origin/TLS,
   permissions, rates and publication approvals. No production connector
   until these gates pass.

## Boundary
`OidcConfigurationGuard` checks static provider configuration and may only
compare **already verified** token claims (`IsTrustedVerifiedIssuerAndAudience`
and `IsTrustedVerifiedMicrosoftToken`) as an additional assertion. Passing
unverified claims or arbitrary headers to the guard is a security bug.

## Microsoft certificate provisioning and optional Graph rotation (#126)

`FamilyTree.DevCert` provisions dedicated non-exportable 3072-bit RSA signing
keys in Windows `CurrentUser\My` (Microsoft Software Key Storage Provider,
`CngExportPolicies.None`) and exports **only** the public `.cer` file:

- **Single-command local certificate setup**:
  ```powershell
  dotnet run --project src/FamilyTree.DevCert/FamilyTree.DevCert.csproj -c Release -- setup "$env:LOCALAPPDATA\FamilyTreeDev\ms-oidc-signing.cer"
  ```
- **Check certificate status & expiry warning (<=30 days)**:
  ```powershell
  dotnet run --project src/FamilyTree.DevCert/FamilyTree.DevCert.csproj -c Release -- status <40-hex-thumbprint>
  ```
- **Rotate locally (retains old certificate during overlap)**:
  ```powershell
  dotnet run --project src/FamilyTree.DevCert/FamilyTree.DevCert.csproj -c Release -- renew <old-40-hex-thumbprint> "$env:LOCALAPPDATA\FamilyTreeDev\ms-oidc-signing-next.cer"
  ```
- **Optional owner-authorized Microsoft Graph registration & retirement**
  (dry-run by default; `--apply` prompts interactively without echo for a
  short-lived delegated token holding `Application.ReadWrite.All` and
  `Organization.Read.All`—which requires owner/admin consent—and **never
  persists** the token):
  ```powershell
  # Preview (dry-run by default; zero writes)
  dotnet run --project src/FamilyTree.DevCert/FamilyTree.DevCert.csproj -c Release -- graph-register --tenant-id <tenant-guid> --app-id <app-guid> --object-id <object-guid> --cer "$env:LOCALAPPDATA\FamilyTreeDev\ms-oidc-signing.cer"

  # First registration (serialized PATCH preserving existing non-signing credentials; idempotent if already present)
  dotnet run --project src/FamilyTree.DevCert/FamilyTree.DevCert.csproj -c Release -- graph-register --tenant-id <tenant-guid> --app-id <app-guid> --object-id <object-guid> --cer "$env:LOCALAPPDATA\FamilyTreeDev\ms-oidc-signing.cer" --apply

  # Atomic rotation alongside active key via Graph addKey (requires proof-of-possession from an existing active cert)
  dotnet run --project src/FamilyTree.DevCert/FamilyTree.DevCert.csproj -c Release -- graph-register --tenant-id <tenant-guid> --app-id <app-guid> --object-id <object-guid> --cer "$env:LOCALAPPDATA\FamilyTreeDev\ms-oidc-signing-next.cer" --proof-thumbprint <old-40-hex-thumbprint> --apply

  # Retire previous key atomically via Graph removeKey ONLY after validating actual login with the new thumbprint
  dotnet run --project src/FamilyTree.DevCert/FamilyTree.DevCert.csproj -c Release -- graph-retire --tenant-id <tenant-guid> --app-id <app-guid> --object-id <object-guid> --retire-thumbprint <old-40-hex-thumbprint> --proof-thumbprint <new-40-hex-thumbprint> --confirm-login-validated --apply
  ```
- **Safe rollback & manual fallback**: `graph-retire` uses atomic `removeKey`
  and refuses to remove the last active `AsymmetricX509Cert`/`Verify` signing
  certificate. Public `.cer` files are re-exported as canonical DER before
  upload so private-key blocks can never leave the machine, and tenant GUIDs
  are never echoed to stdout/stderr. If tenant policy or consent returns HTTP
  401/403 from Graph, `FamilyTree.DevCert` never escalates permissions or
  bypasses policy; upload ONLY the public `.cer` manually in Microsoft Entra
  admin center -> App registrations -> Certificates & secrets -> Certificates.
- **Key separation**: Keep the Microsoft OIDC signing certificate separate
  from the ASP.NET Core HTTPS development certificate, database encryption
  keys, and data-protection keys.

## Google-only local development (#126)

The Windows developer launcher is a partial, synthetic-data-only foundation.
It does not configure Microsoft or grant family access. A CI-built package
and Windows/live-provider verification are still outstanding. Until those
gates pass, the following is a source-build procedure, not a release:

```powershell
$devRoot = Join-Path $env:LOCALAPPDATA 'FamilyTreeDev'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
& $dotnet publish src/FamilyTree.Api/FamilyTree.Api.csproj -c Release -o (Join-Path $devRoot 'FamilyTree.Api')
& $dotnet publish src/FamilyTree.DevGoogle/FamilyTree.DevGoogle.csproj -c Release -o (Join-Path $devRoot 'FamilyTree.DevGoogle')
& $dotnet dev-certs https --trust
& $dotnet (Join-Path $devRoot 'FamilyTree.DevGoogle/FamilyTree.DevGoogle.dll') setup
& $dotnet (Join-Path $devRoot 'FamilyTree.DevGoogle/FamilyTree.DevGoogle.dll') start
```

Install the .NET 11 SDK and ASP.NET Core runtime for the current Windows user
first. For a machine-wide install, set `$dotnet` to
`$env:ProgramFiles\dotnet\dotnet.exe` instead. The launcher
looks for `dotnet.exe` in `%LOCALAPPDATA%\Microsoft\dotnet` and
`%ProgramFiles%\dotnet`, choosing the newest compatible .NET 11 and ASP.NET
Core 11 shared runtimes; other installation locations are not discovered.
`setup` prompts without echo and stores both Google values in Windows Credential
Manager; never paste them into arguments, source files, screenshots or logs.
Use `status`, `update`, or `remove` in place of `setup` as needed. Do not
record the screen or use a terminal that records keystrokes during intake.
Register the exact callback `https://localhost:5182/auth/callback/google`;
port 5182 must be free. `start` runs only the local API; stop it with Ctrl+C.
The standard HTTPS development certificate is separate from the Microsoft
signing certificate and any database or data-protection keys.

If startup fails, check the installed runtime, trusted development certificate
and port availability without sharing credentials. A successful provider
login alone is not evidence of membership, private API access or revocation.
