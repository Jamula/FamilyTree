# Local OIDC developer setup (#9)

The API provides ASP.NET Core OIDC code+PKCE challenge and validation
middleware, with both Google and Microsoft **disabled by default**. No
identity provider is configured in source and no live account is required
for public demo or CI. A successful login does **not** grant membership,
genealogy access, an approved profile claim or a family grant. All private
`/api/v1` routes return 501 in the default configuration. The separately
documented opt-in [local private API mode](private_api_local_setup.md) enables
verified membership lifecycle routes and grant-filtered private reads. Family
bootstrap is available only to an explicitly configured verified owner;
legacy unscoped relationship writes and other unsupported routes stay
fail-closed.

## Local HTTPS prerequisite
Install the .NET SDK specified by `global.json` (11.0.101, with its configured
roll-forward) and the ASP.NET Core runtime. Use a dedicated local provider
registration and test identities; all family records used here must be
fictional. Never expose the local listener or use real family data.

The session cookie is deliberately Secure, HttpOnly, SameSite=Lax, 8-hour
absolute expiry. Use HTTPS for interactive login, not the HTTP 5181 smoke
endpoint. For local testing, trust the standard .NET developer certificate
with `dotnet dev-certs https --trust` and run the API on
`https://localhost:5182`. Register the **exact** HTTPS redirect callback URL
with the identity provider:
- Google: `https://localhost:5182/auth/callback/google`
- Microsoft: `https://localhost:5182/auth/callback/microsoft`

Do not expose this development server publicly or share auth cookies. Keep
the local HTTPS TLS certificate separate from the Microsoft OIDC signing
certificate and all SQLite/data-protection keys.

## Required runtime variables (never commit actual values)

| Provider | Runtime setting | Expected |
|---|---|---|
| Google | `FAMILYTREE_OIDC_GOOGLE_CLIENT_ID` | Registered application ID |
| Google | `FAMILYTREE_OIDC_GOOGLE_CLIENT_SECRET` | Secret, secure runtime store (Windows Credential Manager via `FamilyTree.DevGoogle`) |
| Google | Callback | `https://localhost:5182/auth/callback/google` |
| Microsoft | `FAMILYTREE_OIDC_MICROSOFT_TENANT_ID` | Exact tenant GUID (no `common`, `organizations`, or `consumers`) |
| Microsoft | `FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID` | Registered application ID |
| Microsoft (recommended) | `FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT` | Exact 40-hex SHA-1 thumbprint in `CurrentUser\My` (non-exportable RSA >=2048-bit key; **no secret fallback**) |
| Microsoft (optional) | `FAMILYTREE_OIDC_MICROSOFT_CERT_SIGNING_ALGORITHM` | `PS256` (default) or `RS256`; valid only with `CERT_THUMBPRINT` |
| Microsoft (legacy only) | `FAMILYTREE_OIDC_MICROSOFT_CLIENT_SECRET` | Mutually exclusive with `CERT_THUMBPRINT`; setting both fails startup |
| Microsoft (opt-in MSA) | `FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT` | `false` (default). Set `true` **only** when `TENANT_ID` is `9188040d-6c67-4c5b-b112-36a304b66dad` |
| Microsoft | Callback | `https://localhost:5182/auth/callback/microsoft` |

Never use plain credentials, a user's family names, real tenant/client IDs,
private keys, or Graph admin tokens in GitHub issues, screenshots, CLI
arguments, or the public repo. Configuring only part of one provider—or
combining Microsoft certificate and client-secret variables—fails application
startup by design.

## Single-command local Microsoft certificate setup (#126)

1. Generate a dedicated non-exportable 3072-bit RSA signing certificate in
   Windows `CurrentUser\My` and export only its public `.cer` file:
   ```powershell
   $devRoot = Join-Path $env:LOCALAPPDATA 'FamilyTreeDev'
   New-Item -ItemType Directory -Force -Path $devRoot | Out-Null
   dotnet run --project src/FamilyTree.DevCert/FamilyTree.DevCert.csproj -c Release -- setup (Join-Path $devRoot 'ms-oidc-signing.cer')
   ```
2. Upload ONLY the public `.cer` to your Entra app registration—either
   manually in Microsoft Entra admin center -> App registrations ->
   Certificates & secrets -> Certificates, or via the optional dry-run-default
   `FamilyTree.DevCert graph-register` helper (add `--apply` with an
   interactive, unpersisted short-lived delegated Graph token holding
   `Application.ReadWrite.All` and `User.Read`; if tenant policy
   or admin consent restricts delegated Graph updates, use the manual `.cer`
   upload fallback).
3. Set `FAMILYTREE_OIDC_MICROSOFT_TENANT_ID`, `FAMILYTREE_OIDC_MICROSOFT_CLIENT_ID`,
   and `FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT` in your private local shell
   (never committed). With private mode off, start the API:
   ```powershell
   dotnet run --project src/FamilyTree.Api/FamilyTree.Api.csproj -- --urls https://localhost:5182
   ```

For Google on Windows, see the source-build and Credential Manager launcher
steps in [Google-only local development](oidc_security_gate.md#google-only-local-development-126).
Register the exact Google callback above. The launcher is a local foundation,
not evidence that the live Google callback or private workflow has passed.

## Consumer Microsoft account security boundary

- By default, `OidcConfigurationGuard` and `InteractiveOidc` accept **only**
  an explicit organizational tenant GUID and reject the consumer Microsoft
  tenant (`9188040d-6c67-4c5b-b112-36a304b66dad`) as well as `/common`,
  `/organizations`, and `/consumers`.
- Consumer Microsoft accounts require **both**
  `FAMILYTREE_OIDC_MICROSOFT_TENANT_ID=9188040d-6c67-4c5b-b112-36a304b66dad`
  and `FAMILYTREE_OIDC_MICROSOFT_ALLOW_CONSUMER_TENANT=true`.
- Every validated Microsoft token is verified against the exact configured
  issuer, single exact audience (`ClientId`), and matching `tid` claim.
  Sessions are bound to `(provider, issuer, subject)` so identical subjects
  across organizational and consumer tenants can never collide.

## Credential lifetime, rotation, and troubleshooting

- **Lifetime & warnings**: Generated developer signing certificates expire
  after 1 year. `FamilyTree.DevCert status <thumbprint>` and `graph-register`
  warn whenever a certificate expires within 30 days.
- **Zero-downtime rotation**:
  1. Run `FamilyTree.DevCert renew <old-thumbprint> <new-public.cer>` (keeps
     the old key active in `CurrentUser\My`).
  2. Upload `<new-public.cer>` alongside the active key
     (`graph-register --proof-thumbprint <old-thumbprint> --apply` performs
     an atomic Graph `addKey` rotation without risking concurrent overwrites,
     or upload manually in Entra).
  3. Update `FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT` to the new thumbprint
     and verify interactive sign-in over `https://localhost:5182`.
  4. Only after sign-in succeeds, retire the old key with
     `graph-retire --retire-thumbprint <old-thumbprint> --proof-thumbprint <new-thumbprint> --confirm-login-validated --apply`
     (atomic Graph `removeKey`, or delete only the old cert in Entra).
     `graph-retire` refuses to remove the last active `AsymmetricX509Cert`/`Verify`
     signing certificate so rollback remains available.
- **Troubleshooting**:
  - *Startup fails on Microsoft config*: Ensure no client secret is set
    alongside `FAMILYTREE_OIDC_MICROSOFT_CERT_THUMBPRINT`, verify the
    thumbprint is exactly 40 hex characters, and check `ALLOW_CONSUMER_TENANT`
    matches the tenant GUID.
  - *Token redemption fails closed*: Run `FamilyTree.DevCert status <thumbprint>`
    to verify the certificate exists uniquely in `CurrentUser\My`, is within
    `NotBefore..NotAfter`, and has an accessible RSA >=2048-bit private key.
    There is intentionally no fallback to client secrets.
  - *Graph HTTP 401/403*: Tenant policy or missing consent blocked Graph;
    follow the printed manual public `.cer` upload instructions in Entra
    without granting broader permissions.
  - *Redirect or TLS errors*: Verify `dotnet dev-certs https --trust`,
    port `5182` availability, and exact callback
    `https://localhost:5182/auth/callback/microsoft`.

## Owner preflight and acceptance boundaries

1. With private mode off, open `https://localhost:5182/auth/providers` and
   confirm only the intended configured provider names appear. The
   `membershipAuthorization` field is `false`; it is not a private-mode
   readiness check. An unconfigured `/auth/login/{provider}` returns 404.
2. Before login, `/auth/session` returns 401. In a browser, visit
   `/auth/login/google` or `/auth/login/microsoft` for a configured provider.
   After a successful callback, `/auth/session` returns
   `{"authenticated":true,"familyAccess":false}` without names or token
   contents. A separate cookie-less request still returns 401. OIDC failures
   return a generic error. Do not copy cookies, tokens, subject identifiers,
   credentials, or screenshots containing them into issue evidence.
3. For an explicitly opted-in, loopback-only **synthetic** membership test,
   follow [local private API setup](private_api_local_setup.md). Its private
   storage, stable encryption and identity keys, Data Protection certificate,
   `Development` environment, HTTPS, and exact bootstrap owner
   provider/issuer/subject are separate prerequisites. The subject must be
   obtained securely and verified for that registered provider by the owner;
   `/auth/session` does not display it. Do not guess it, log it publicly, or
   bypass the bootstrap identity check. Use separate browser sessions for the
   owner and invitee; authenticated writes require the same-origin and
   antiforgery requirements in that guide.
4. As the configured owner, bootstrap the fictional family. Register the
   separately signed-in invitee with `POST /api/v1/me`; the owner issues an
   invitation for that opaque principal, the invitee accepts it, and the
   owner approves it. Bootstrap creates one administrator, and approval
   creates an ordinary member. After that member is active, promote them
   with `POST /api/v1/families/{familyId}/members/{memberId}/promote`.
   The caller must be a different active administrator. Self-promotion and
   pending, paused, revoked, or cross-family targets return the same empty
   denial as other membership writes. A later invitation issued by one
   administrator can then be approved by the other. Do not modify the
   database or mint test sessions to simulate promotion.
5. Check the invite cannot be replayed and that revocation removes the
   invitee's family access immediately and after restart with the same
   protected storage and keys. These checks do not establish the complete
   privacy matrix or profile-claim acceptance. Promotion does not grant
   graph access and is not acceptance of #9.

The [recorded Microsoft callback](https://github.com/Jamula/FamilyTree/issues/9#issuecomment-7690817342)
used an owner-controlled registration with private mode off. It is historical
evidence, not current-revision workflow acceptance. Live Google callback,
the full authenticated membership, profile-claim and revocation walkthrough,
independent security review, and owner acceptance in #90 remain outstanding.
Do not treat synthetic tests or a successful login as those gates. Keep private
family deployment disabled until the applicable #9, #10, #46 and #90 gates
are met.
