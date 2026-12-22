# Local private API integration (#105)

The private API stays disabled unless `FAMILYTREE_PRIVATE_API_ENABLED=true`.
When enabled, it is accepted only in the ASP.NET Core `Development`
environment on Linux or Windows. Every enabled private request must use HTTPS,
arrive from a loopback address, and use a `localhost` or loopback host. Use a
localhost listener; never bind this mode to a public interface or proxy it
remotely.

Linux storage is restricted with owner-only Unix modes. Windows storage and the
Data Protection certificate are restricted to the current Windows user with
protected ACLs; startup verifies the resulting owner and access rules. The
private API assertions include Windows-specific checks when run on Windows;
the current CI job runs on Linux. Symlink rejection is also enforced for
Windows reparse points.

## Local configuration

Use the OIDC setup in [oidc_local_setup.md](oidc_local_setup.md), a dedicated
local provider registration, and runtime-only values. Keep the data directory
private to the current user. The application restricts storage to the current
user with OS-specific modes or ACLs and rejects symbolic-link/reparse-point
storage.

```sh
umask 077
export ASPNETCORE_ENVIRONMENT=Development
export FAMILYTREE_PRIVATE_API_ENABLED=true
export FAMILYTREE_PRIVATE_API_DATA_DIRECTORY="$HOME/.local/share/familytree-private"
mkdir -p "$FAMILYTREE_PRIVATE_API_DATA_DIRECTORY"
chmod 700 "$FAMILYTREE_PRIVATE_API_DATA_DIRECTORY"
export FAMILYTREE_PRIVATE_API_ENCRYPTION_KEY="$(openssl rand -base64 32)"
export FAMILYTREE_PRIVATE_API_IDENTITY_KEY="$(openssl rand -base64 32)"
export FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE="$HOME/.local/share/familytree-private/data-protection.pfx"
export FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE_PASSWORD="$(openssl rand -base64 32)"
openssl req -x509 -newkey rsa:3072 -nodes -days 365 \
  -keyout "$FAMILYTREE_PRIVATE_API_DATA_DIRECTORY/local.key" \
  -out "$FAMILYTREE_PRIVATE_API_DATA_DIRECTORY/local.crt" \
  -subj '/CN=localhost' \
  -addext 'subjectAltName=DNS:localhost,IP:127.0.0.1' \
  -addext 'extendedKeyUsage=serverAuth'
openssl pkcs12 -export \
  -inkey "$FAMILYTREE_PRIVATE_API_DATA_DIRECTORY/local.key" \
  -in "$FAMILYTREE_PRIVATE_API_DATA_DIRECTORY/local.crt" \
  -out "$FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE" \
  -passout env:FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE_PASSWORD
chmod 600 "$FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE"
rm "$FAMILYTREE_PRIVATE_API_DATA_DIRECTORY/local.key" \
  "$FAMILYTREE_PRIVATE_API_DATA_DIRECTORY/local.crt"
export FAMILYTREE_OIDC_GOOGLE_CLIENT_ID='local-registration-client-id'
export FAMILYTREE_OIDC_GOOGLE_CLIENT_SECRET='local-registration-client-secret'
dotnet run --project src/FamilyTree.Api/FamilyTree.Api.csproj -- \
  --urls https://localhost:5182
```

On Windows, use a dedicated directory below `%LOCALAPPDATA%`, export a
password-protected RSA PKCS#12 certificate into that directory, and provide
the same runtime variables through the process environment. Startup applies
and verifies current-user-only Windows ACLs before using the database or
certificate; do not copy private data into a shared directory.

Example from a PowerShell session (create the certificate and keys once, then
retain the same values in a local secret manager for subsequent runs):

```powershell
$data = Join-Path $env:LOCALAPPDATA 'FamilyTree\private'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
$acl.SetOwner($sid)
$rule = [Security.AccessControl.FileSystemAccessRule]::new(
  $sid, [Security.AccessControl.FileSystemRights]::FullControl,
  [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
    [Security.AccessControl.InheritanceFlags]::ObjectInherit,
  [Security.AccessControl.PropagationFlags]::None,
  [Security.AccessControl.AccessControlType]::Allow)
$acl.AddAccessRule($rule)
[IO.DirectoryInfo]::new($data).Create($acl)
$password = [Convert]::ToBase64String(
  [Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$securePassword = ConvertTo-SecureString $password -AsPlainText -Force
$cert = New-SelfSignedCertificate -Type SSLServerAuthentication `
  -DnsName localhost -CertStoreLocation Cert:\CurrentUser\My `
  -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy Exportable `
  -NotAfter (Get-Date).AddDays(365)
$certPath = Join-Path $data 'data-protection.pfx'
$export = @{ Cert = $cert; FilePath = $certPath; Password = $securePassword }
Export-PfxCertificate @export
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:FAMILYTREE_PRIVATE_API_ENABLED = 'true'
$env:FAMILYTREE_PRIVATE_API_DATA_DIRECTORY = $data
$env:FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE = $certPath
$env:FAMILYTREE_PRIVATE_API_DATA_PROTECTION_CERTIFICATE_PASSWORD = $password
$env:FAMILYTREE_PRIVATE_API_ENCRYPTION_KEY =
  [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$env:FAMILYTREE_PRIVATE_API_IDENTITY_KEY =
  [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
dotnet run --project src/FamilyTree.Api/FamilyTree.Api.csproj -- `
  --urls https://localhost:5182
```

The local Aspire AppHost exposes the API on its loopback HTTPS endpoint
(`https://localhost:5183`) and forwards only the allowlisted private API and
OIDC runtime settings when supplied to the AppHost process. Keep secrets in
that process environment or a local secret provider; never put values in
AppHost source or committed settings. Aspire's default configuration still
leaves private mode off, and HTTP remains fail-closed.

Create a local RSA certificate with a private key, export it as a password-
protected PKCS#12 (`.pfx`) file inside the data directory, and set its
permissions to `0600`. The configured certificate and password encrypt the
persisted Data Protection cookie keys. Do not copy secret values into
committed configuration, logs, screenshots, or issue comments. The two
256-bit keys and certificate must remain stable for the lifetime of the local
database and must be backed up separately from it. Removing or rotating these
keys invalidates existing cookies or makes encrypted records unreadable.

The composed routes support verified identity registration and transactional
invitation acceptance, approval, decline, pause, resume, leave, revocation,
and administrator promotion. Promotion is
`POST /api/v1/families/{familyId}/members/{memberId}/promote`: an active
administrator promotes a different active non-administrator in the same
family. It does not grant graph access. A local family can be
bootstrapped with `POST /api/v1/admin/bootstrap` only after all three
`FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_PROVIDER`,
`FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_ISSUER`, and
`FAMILYTREE_PRIVATE_API_BOOTSTRAP_OWNER_SUBJECT` settings explicitly identify
the exact verified OIDC identity authorized as owner. Configure these values
through the local process environment or secret provider, not committed
settings. Missing configuration leaves bootstrap unavailable; incomplete or
non-matching-provider configuration fails startup. A different verified
account cannot bootstrap, and repeating bootstrap for the configured owner
returns the same family. Cookie-authenticated writes require a same-origin
request and antiforgery token from `GET /api/v1/csrf`.

`GET /api/v1/me` returns the registered caller's stable opaque principal ID;
`POST /api/v1/me` registers only a verified OIDC identity after same-origin and
antiforgery validation. `GET /api/v1/families` lists only families with current
active membership. Branch listing returns only branches with at least one
currently granted person and display-name field. The
`GET /api/v1/families/{familyId}/members` endpoint is restricted to active
family administrators and returns opaque principal IDs and membership state,
not identity-provider profile data. Lists are bounded to 100 entries.

Granted person lookup, bounded display-name search, and center-scoped tree
reads use #100's persisted membership/branch/person/field checks inside the
read transaction. Tree results contain only explicitly granted people;
relationship edges remain absent from the tree projection endpoint. Membership
and visibility are rechecked from SQLite for each listing request; a verified
session alone grants no family or branch access.

## Scoped mutations and profile claims (#105, #110, #112, #117)

When private mode is explicitly enabled over loopback HTTPS, the composed API
also enables branch-scoped mutation routes backed by #117's transactional
SQLite stores and profile-claim routes backed by #112's `ProfileClaimService`:

- **Capabilities (`/api/v1/capabilities`)**: over HTTPS loopback in enabled
  private mode, advertises `privateApi: true`, `publicFamilyRecords: false`,
  `membershipActions` (`invite`, `accept`, `decline-invitation`, `approve`,
  `decline-member`, `pause`, `resume`, `leave`, `revoke`, `promote`),
  `mutationCapabilities` (`scoped-person-*`, `scoped-relationship-*`), and
  `profileClaimCapabilities` (`propose`, `list-pending`, `review`, `withdraw`,
  `audit`) with `Cache-Control: no-store`. Default-off mode and plain HTTP
  requests continue advertising `privateApi: false` with empty capability
  arrays.
- **Scoped person mutations (`/api/v1/families/{familyId}/branches/{branchId}/people/proposals...`
  and `.../permissions/people...`)**: explicit per-branch `CreatePerson`,
  `ReviewPerson`, and `UndoPerson` grants, proposal submission, pending review
  listing (excluding the reviewer's own proposals), independent approval or
  rejection, corrupted-payload quarantine, and durable independent undo.
- **Scoped relationship mutations and visibility
  (`/api/v1/families/{familyId}/branches/{branchId}/relationships...` and
  `.../permissions/relationships...`)**: explicit per-branch `Propose`,
  `Review`, and `Undo` grants combined with transactional `person_visibility`
  and `person_display_name_visibility` endpoint checks, independent approval,
  rejection, quarantine, durable undo, and explicit per-relationship visibility
  grants/revokes/reads.
- **Profile claims (`/api/v1/families/{familyId}/profile-claims...`)**:
  propose, list pending (admin only), independent admin approve/reject
  (blocking self-approval), claimant withdraw, and admin audit reads. Identity
  is bound strictly to the verified signed session cookie; 1:1 active
  person/principal uniqueness and `person_visibility` grants are enforced
  transactionally in SQLite.

Every mutation route enforces a verified OIDC session cookie, same-origin
validation, antiforgery (`X-CSRF-TOKEN` + `__Host-FamilyTreeAntiforgery`),
`Cache-Control: no-store`, `X-Content-Type-Options: nosniff`, bounded JSON
parsing after auth/CSRF checks, and identical empty `404` responses for
unknown, forbidden, cross-family, cross-branch, expired, or revoked requests.

## Deliberately unavailable

Legacy unscoped family-level relationship routes from #94
(`/api/v1/families/{familyId}/relationships/...`) remain closed `501` because
only the branch-scoped #117 handlers enforce branch/person/field grants.
Family bootstrap is available only for the exact owner identity explicitly
configured above; an ordinary verified OIDC login does not create a family or
grant membership. When private mode is enabled over loopback HTTPS,
branch-scoped GEDCOM preview, proposal, review, and export routes are composed
at `/api/v1/families/{familyId}/branches/{branchId}/gedcom/...` (merged #104;
`PrivateApiGedcomEndpoints`). Those routes stay fail-closed `501` while private
mode is off. [#13](https://github.com/Jamula/FamilyTree/issues/13) remains open
and is not owner acceptance. Media, stories, gratitude, AI, and remote MCP
routes remain closed `501`. #103's process-level baseline remains separately
scoped.

This is not a private-family deployment and must not be used with real family
records. The default configuration and all unsupported private paths continue
to return an empty, `no-store` `501`. The HTTP assertions use signed test
cookies through ASP.NET Core's cookie handler; they do not verify a live
external OIDC provider login. The current CI runner is Linux-only, so Windows ACL runtime checks are
verified separately on Windows hosts (not in CI), and enabled-private-mode
Aspire runtime acceptance remains unverified.
