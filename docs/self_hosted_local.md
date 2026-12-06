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
> `compose.local.yaml`) remain available for minimal empty-state checks.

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

On Linux/macOS (create a private key and grant read-only access strictly to
the recovery container's non-root `$APP_UID`, which defaults to `1654` in the
official .NET 11 runtime image — **never** make the key world-readable):

```sh
umask 077
mkdir -p "$HOME/.local/share/familytree-keys"
chmod 700 "$HOME/.local/share/familytree-keys"
openssl rand 32 > "$HOME/.local/share/familytree-keys/backup.key"
chmod 600 "$HOME/.local/share/familytree-keys/backup.key"

# On Linux with rootful Docker, the recovery container runs as $APP_UID (1654),
# which normally differs from your host UID. Grant narrowly scoped POSIX ACL
# read-only access to UID 1654 while keeping the file private (not world-readable):
setfacl -m u:1654:x "$HOME/.local/share/familytree-keys"
setfacl -m u:1654:r "$HOME/.local/share/familytree-keys/backup.key"

# If POSIX ACLs are unavailable on the filesystem, assign ownership of the key
# file directly to UID 1654 with read-only permissions instead:
#   sudo chown 1654:1654 "$HOME/.local/share/familytree-keys/backup.key"
#   sudo chmod 400 "$HOME/.local/share/familytree-keys/backup.key"

export FAMILYTREE_BACKUP_KEY_FILE="$HOME/.local/share/familytree-keys/backup.key"
```

> If you use a custom `$APP_UID` or rootless Docker user-namespace mapping,
> verify the container's runtime UID first with
> `docker compose --profile recovery run --rm --entrypoint id recovery` and
> grant ACL/ownership only to that mapped UID.

On Windows PowerShell (restricts the key directory ACL to the current user —
see [m1_recovery.md](m1_recovery.md) for the full ACL verification script):

```powershell
$keyDir = Join-Path $env:LOCALAPPDATA 'FamilyTree\keys'
New-Item -ItemType Directory -Force $keyDir | Out-Null
$keyPath = Join-Path $keyDir 'backup.key'
if (-not (Test-Path -LiteralPath $keyPath)) {
    $bytes = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
    [IO.File]::WriteAllBytes($keyPath, $bytes)
    [Array]::Clear($bytes, 0, $bytes.Length)
}
$env:FAMILYTREE_BACKUP_KEY_FILE = $keyPath
```

### 2. Create an encrypted backup using the `recovery` Compose profile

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

