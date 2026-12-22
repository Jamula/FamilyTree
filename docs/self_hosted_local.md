# Local self-hosted container deployment and encrypted backup/restore (#16)

This repository provides a **reproducible, local self-hosted Docker Compose
stack** built from the single shared .NET 11 codebase (`Dockerfile` and
`compose.yaml`). Product version remains **`0.1.0`** and incremental hosting
cost remains **`$0`**.

> **Release boundary:** This stack is an engineering and synthetic-data
> foundation, **not** an authorized public or real-family production deployment.
> Private API endpoints stay fail-closed (`FAMILYTREE_PRIVATE_API_ENABLED=false`,
> returning `501`) by default until M02 MVP acceptance (#90), independent
> security/privacy review, and explicit owner approval are complete. Do not
> load real genealogy records or expose these containers on a public interface.

## Shared codebase and security defaults

`Dockerfile` uses multi-stage .NET 11 builds from the same source tree to
produce three hardened images:

| Target | Entry point | Purpose |
|---|---|---|
| `api` (default) | `FamilyTree.Api.dll` | Loopback-bound HTTP API with `/health` check and persistent `/var/lib/familytree` volume |
| `web` | `FamilyTree.Web.dll` | Loopback-bound Blazor/Razor UI with `/health` check |
| `recovery` | `FamilyTree.RecoveryTool.dll` | On-demand AES-256-GCM SQLite backup and isolated restore CLI ([m1_recovery.md](m1_recovery.md)) |

Every container in `compose.yaml` enforces:

- **Loopback-only port bindings:** `127.0.0.1:5181` (API) and `127.0.0.1:5182` (Web).
- **Non-root execution:** runs as `$APP_UID` with `cap_drop: [ALL]` and `no-new-privileges:true`.
- **Read-only root filesystem:** `read_only: true` with bounded `noexec,nosuid` `/tmp` `tmpfs` and dedicated named volumes for persistence/backups.
- **Health checks:** built-in `/health` HTTP probes (`web` waits for `api` `service_healthy`).
- **Zero paid services:** no cloud database, remote object storage, managed OTLP exporter (`FAMILYTREE_OTLP_ENABLED=false`), or external inference provider.

> The earlier stateless smoke files (`Dockerfile.api`, `Dockerfile.web`,
> `compose.local.yaml`) remain available for minimal empty-state checks. They
> restore from the same public `dotnet-public` NuGet feed as `Dockerfile`, stay
> fail-closed (`FAMILYTREE_PRIVATE_API_ENABLED=false`,
> `FAMILYTREE_OTLP_ENABLED=false`, diagnostics disabled, capabilities
> dropped, loopback-only ports), and do not prove backup/restore or hosted
> deployment.

## What local verification does and does not prove

- `docker compose config --quiet` validates Compose structure; it does not
  establish that images build, services start, or backups restore.
- `docker compose build` restores the default `api` and `web` targets, while
  `docker compose --profile recovery build recovery` restores the profile-gated
  `recovery` target, from Microsoft's public `dotnet-public` NuGet feed. These
  commands verify local image builds only when Docker, the .NET image registry,
  and that feed are reachable. The feed supplied all three targets'
  dependencies in a clean-cache restore.
  It does not contain every package used by the full solution: at the time of
  verification it lacked `ModelContextProtocol` 2.5.0, so non-container
  solution restores and CI continue using their existing NuGet sources.
  `docker compose up -d` and the health probes below are separate runtime
  checks.
- The encrypted backup commands require an actual synthetic database in the
  named data volume and an external key. The separate local private API setup
  is not enabled by this Compose configuration; do not change it to serve
  real family records. Restores must target the isolated restore volume.
- The Web image does not currently wire static-file middleware in
  `src/FamilyTree.Web/Program.cs`. The PWA manifest and service-worker assets
  exist but are not production-served or browser-registered by this stack;
  see [pwa_mobile_sponsorship_readiness.md](pwa_mobile_sponsorship_readiness.md)
  for static asset delivery and manual HTTPS/browser gates. Do not claim
  installability from a passing container health check.

## Start and verify locally

```sh
docker compose config
docker compose build
docker compose up -d
# Verify loopback health endpoints:
#   http://127.0.0.1:5181/health
#   http://127.0.0.1:5182/health
#   http://127.0.0.1:5182/
docker compose ps
docker compose down
```

To verify that private routes fail closed by default:

```sh
curl -fsS http://127.0.0.1:5181/health
curl -i http://127.0.0.1:5181/api/v1/people   # expects 501 Not Implemented
```

## Encrypted persistent volume and backup/restore workflow

`compose.yaml` separates three named volumes and keeps the 32-byte backup key
**outside** all Docker volumes:

- `familytree-data` (`/var/lib/familytree`): application data directory (`0700`, owned by `$APP_UID`) where `familytree.sqlite` resides when local persistence is exercised with synthetic data.
- `familytree-backups` (`/var/backups/familytree`): destination for AES-256-GCM encrypted `.ftbackup` archives created via the SQLite online backup API.
- `familytree-restore` (`/var/lib/familytree-restore`): isolated staging volume used exclusively for restore verification so a restore never overwrites a live database.
- External read-only key file (`FAMILYTREE_BACKUP_KEY_FILE` mounted read-only at `/run/secrets/backup.key`): a 32-byte key stored separately from both the database and backups. **Losing the key makes backups unrecoverable; never commit or store the key next to backups.**

### 1. Provision an external 32-byte backup key (once, outside the repo)

On Linux/macOS (create a private key once without overwriting an existing key,
and grant read-only access strictly to the recovery container's non-root
`$APP_UID`, which defaults to `1654` in the official .NET 11 runtime image —
**never** make the key world-readable):

```sh
umask 077
key_dir="$HOME/.local/share/familytree-keys"
key_file="$key_dir/backup.key"
mkdir -p "$key_dir"
chmod 700 "$key_dir"
if [ -e "$key_file" ]; then
  echo "Key already exists at $key_file; preserve and reuse it." >&2
  exit 1
fi
( set -C; openssl rand 32 > "$key_file" )
chmod 600 "$key_file"

# On Linux with rootful Docker, the recovery container runs as $APP_UID (1654),
# which normally differs from your host UID. Grant narrowly scoped POSIX ACL
# read-only access to UID 1654 while keeping the file private (not world-readable):
setfacl -m u:1654:x "$key_dir"
setfacl -m u:1654:r "$key_file"

# If POSIX ACLs are unavailable on the filesystem, assign ownership of the key
# file directly to UID 1654 with read-only permissions instead:
#   sudo chown 1654:1654 "$key_file"
#   sudo chmod 400 "$key_file"

export FAMILYTREE_BACKUP_KEY_FILE="$key_file"
```

> If you use a custom `$APP_UID` or rootless Docker user-namespace mapping,
> verify the container's runtime UID first with
> `docker compose --profile recovery run --rm --entrypoint id recovery` and
> grant ACL/ownership only to that mapped UID.

On Windows PowerShell, use the full ACL-protected provisioning and verification
recipe from [m1_recovery.md](m1_recovery.md) so the key directory's ACL is
locked to the current user and `FileMode.CreateNew` refuses to overwrite an
existing key:

```powershell
$keyDir = Join-Path $env:LOCALAPPDATA 'FamilyTree\keys'
New-Item -ItemType Directory -Force $keyDir | Out-Null
$keyPath = Join-Path $keyDir 'backup.key'
if (Test-Path -LiteralPath $keyPath) { throw 'Key already exists; preserve and reuse it.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$acl = Get-Acl -LiteralPath $keyDir
$acl.SetAccessRuleProtection($true, $false)
foreach ($rule in @($acl.Access)) { $acl.RemoveAccessRuleAll($rule) }
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
    $identity.User, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
Set-Acl -LiteralPath $keyDir -AclObject $acl
$verified = Get-Acl -LiteralPath $keyDir
$allowed = @($verified.Access | Where-Object { $_.AccessControlType -eq 'Allow' })
if (-not $verified.AreAccessRulesProtected -or $allowed.Count -ne 1 -or
    $allowed[0].IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -ne $identity.User.Value -or
    ($allowed[0].FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -ne
        [Security.AccessControl.FileSystemRights]::FullControl) {
    throw 'Key directory ACL is not restricted to the current user.'
}
$bytes = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
try {
    $stream = [IO.File]::Open($keyPath, [IO.FileMode]::CreateNew,
        [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) }
    finally { $stream.Dispose() }
}
finally { [Array]::Clear($bytes, 0, $bytes.Length) }
$env:FAMILYTREE_BACKUP_KEY_FILE = $keyPath
```

### 2. Create an encrypted backup using the `recovery` Compose profile

> **Prerequisite:** Because `compose.yaml` keeps `FAMILYTREE_PRIVATE_API_ENABLED=false`
> by default, a fresh `familytree-data` volume does not yet contain
> `familytree.sqlite`. Populate `familytree-data` with a synthetic SQLite
> database first (for example from a local synthetic recovery/persistence test
> run or an opt-in local `Development` private API setup per
> [private_api_local_setup.md](private_api_local_setup.md)); keep the default
> Compose `api` service fail-closed.

The `recovery` service runs `FamilyTree.RecoveryTool` (`SqliteRecovery.CreateBackup`),
which uses the SQLite online backup API (capturing committed WAL state without
copying live `-wal`/`-shm` sidecars) and encrypts the snapshot with AES-256-GCM:

```sh
docker compose --profile recovery build recovery
docker compose --profile recovery run --rm recovery \
  backup \
  --database /var/lib/familytree/familytree.sqlite \
  --output /var/backups/familytree/synthetic-2026-12-05.ftbackup \
  --key-file /run/secrets/backup.key
```

### 3. Verify restore into an isolated target

`FamilyTree.RecoveryTool` validates format metadata, AES-256-GCM authentication,
expected schema definitions, `integrity_check`, and `foreign_key_check`, and
refuses to overwrite an existing database or SQLite sidecar:

```sh
docker compose --profile recovery run --rm recovery \
  restore \
  --backup /var/backups/familytree/synthetic-2026-12-05.ftbackup \
  --database /var/lib/familytree-restore/restored-2026-12-05.sqlite \
  --key-file /run/secrets/backup.key
```

To perform a full cutover after verifying the restored database in isolation,
stop the `api` container (`docker compose stop api`), verify no writer holds
the database, move the verified database into place under an owner-only
directory, and restart `api`. Remember that the separate persistence encryption
key (`FAMILYTREE_PRIVATE_API_ENCRYPTION_KEY`), identity HMAC key
(`FAMILYTREE_PRIVATE_API_IDENTITY_KEY`), and Data Protection certificate
([private_api_local_setup.md](private_api_local_setup.md)) must also be backed
up separately to reopen encrypted field payloads and sessions.

## Observed synthetic evidence

On 2026-12-22, at source revision
`49e24e95089bff2442b750154834e0e5b20e9ffb`, the local recovery image was built
with `docker compose --profile recovery build recovery`. The restore stage used
the public `dotnet-public` feed. A synthetic database was created outside the
repository with `SqliteFamilyStore.CreateFictionalFamily` (an empty fictional
family, no people, and no real records) and a disposable 32-byte key. The
non-root recovery container then:

- created an encrypted backup (`Encrypted backup created.`, exit 0);
- restored it into the isolated restore volume (`Database restored.`, exit 0);
- rejected a wrong key (`Recovery failed; verify the paths, key and snapshot.`,
  exit 2) without leaving a restored file;
- rejected a second restore onto the existing isolated database (exit 2).

The backup began with the `FTSQLBK1` header. The restored file began with the
SQLite format header and matched the source size (86,016 bytes). Temporary
volumes and the disposable key were deleted afterward. The same revision's
in-process `FamilyTree.RecoveryTests` run printed `PASS SQLite recovery, WAL,
authentication, rollback, path safety and restart tests`. Windows symbolic-link
assertions were skipped because this host does not hold that privilege.

This evidence does not start the private API, authorize real family data, or
finish #16. Windows symbolic-link assertions were skipped on this host because
it does not hold that privilege. #109 is already closed and is not an open gate.

## Limitations and remaining release gates

- The isolated `EncryptedLocalSnapshotStore` prototype
  ([encrypted_local_snapshot.md](encrypted_local_snapshot.md)) is **not** used
  by this Compose stack; `recovery` uses `SqliteRecovery` ([m1_recovery.md](m1_recovery.md)).
- Enabling `FAMILYTREE_PRIVATE_API_ENABLED=true` remains restricted to local
  `Development` loopback HTTPS setup as documented in
  [private_api_local_setup.md](private_api_local_setup.md); do not enable it
  with real family data or expose it beyond loopback.
- See [hosted_deployment_preflight.md](hosted_deployment_preflight.md#local-backup-and-restore-plan)
  for hosted multi-tenant isolation, `$0`-incremental unit economics, GDPR
  legal basis, DSAR workflows, retention, DPA checklist, and pre-launch gates
  that must pass before any hosted release under #16.

