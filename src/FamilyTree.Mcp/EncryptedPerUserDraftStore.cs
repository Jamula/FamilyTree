using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FamilyTree.Mcp;

/// <summary>
/// Provides separated per-user 256-bit encryption keys for local MCP draft
/// storage. Keys are kept separate from draft ciphertext files and zeroized
/// upon deletion or disposal.
/// </summary>
public interface IPerUserDraftKeyProvider
{
    byte[] GetOrCreateKey(string userId);
    bool TryGetKey(string userId, out byte[] key);
    bool DeleteKey(string userId);
}

public sealed class SeparatedPerUserDraftKeyProvider : IPerUserDraftKeyProvider, IDisposable
{
    private const int KeyBytes = 32;
    private readonly object _gate = new();
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private bool _disposed;

    public byte[] GetOrCreateKey(string userId)
    {
        var fingerprint = UserFingerprint(userId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_keys.TryGetValue(fingerprint, out var existing))
            {
                existing = RandomNumberGenerator.GetBytes(KeyBytes);
                _keys.Add(fingerprint, existing);
            }

            return (byte[])existing.Clone();
        }
    }

    public bool TryGetKey(string userId, out byte[] key)
    {
        var fingerprint = UserFingerprint(userId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_keys.TryGetValue(fingerprint, out var existing))
            {
                key = (byte[])existing.Clone();
                return true;
            }

            key = Array.Empty<byte>();
            return false;
        }
    }

    public bool DeleteKey(string userId)
    {
        var fingerprint = UserFingerprint(userId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_keys.Remove(fingerprint, out var existing))
                return false;
            CryptographicOperations.ZeroMemory(existing);
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var key in _keys.Values)
                CryptographicOperations.ZeroMemory(key);
            _keys.Clear();
        }
    }

    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static string UserFingerprint(string userId)
    {
        if (!McpIdentityBinder.IsValidIdentifier(userId))
            throw new ArgumentException(McpToolErrors.Redact());
        var hash = SHA256.HashData(StrictUtf8.GetBytes("familytree.mcp.user.v1:" + userId));
        return Convert.ToHexStringLower(hash);
    }
}

public sealed record EncryptedDraftRecord(
    Guid Id,
    string Kind,
    string Summary,
    string? Note,
    string Status,
    bool Approved,
    bool PublishedToApprovedRecords,
    DateTimeOffset CreatedAtUtc);

/// <summary>
/// AES-256-GCM authenticated per-user local draft store with separated keys,
/// per-user AAD binding, atomic temp-file replacement, clear reset/delete, and
/// redacted error boundaries. Stores only unapproved local drafts.
/// </summary>
public sealed class EncryptedPerUserDraftStore
{
    private static readonly byte[] Magic = "FTM1"u8.ToArray();
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int MaxDraftsPerUser = 100;
    private const int MaxEnvelopeBytes = 512_000;

    private static readonly object[] PathLocks =
        Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
    private readonly string _rootDirectory;
    private readonly IPerUserDraftKeyProvider _keyProvider;

    public EncryptedPerUserDraftStore(
        string rootDirectory,
        IPerUserDraftKeyProvider keyProvider)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) ||
            !Path.IsPathFullyQualified(rootDirectory))
            throw new ArgumentException(McpToolErrors.Redact(), nameof(rootDirectory));
        ArgumentNullException.ThrowIfNull(keyProvider);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _keyProvider = keyProvider;
    }

    public EncryptedDraftRecord Stage(
        string userId,
        string kind,
        string summary,
        string? note,
        DateTimeOffset nowUtc)
    {
        if (!IsValidDraftInput(kind, summary, note))
            throw new ArgumentException(McpToolErrors.Redact());

        var fingerprint = SeparatedPerUserDraftKeyProvider.UserFingerprint(userId);
        lock (PathLockFor(fingerprint))
        {
            var existing = LoadLocked(userId, fingerprint);
            if (existing.Count >= MaxDraftsPerUser)
                throw new InvalidOperationException(McpToolErrors.Redact());

            var draft = new EncryptedDraftRecord(
                Id: Guid.NewGuid(),
                Kind: kind,
                Summary: summary.Trim(),
                Note: note?.Trim(),
                Status: "pending",
                Approved: false,
                PublishedToApprovedRecords: false,
                CreatedAtUtc: nowUtc);
            existing.Add(draft);
            SaveLocked(userId, fingerprint, existing);
            return draft;
        }
    }

    public IReadOnlyList<EncryptedDraftRecord> List(string userId)
    {
        var fingerprint = SeparatedPerUserDraftKeyProvider.UserFingerprint(userId);
        lock (PathLockFor(fingerprint))
            return LoadLocked(userId, fingerprint).ToArray();
    }

    public bool ResetUserDrafts(string userId) => DeleteUserStorage(userId);

    public bool DeleteUserStorage(string userId)
    {
        var fingerprint = SeparatedPerUserDraftKeyProvider.UserFingerprint(userId);
        lock (PathLockFor(fingerprint))
        {
            // Cryptographically erase the user's separated key first so a
            // locked/ACL-restricted file or restored pre-reset backup cannot
            // decrypt erased drafts.
            var keyDeleted = _keyProvider.DeleteKey(userId);
            var fileDeleted = DeleteFileLocked(fingerprint);
            return keyDeleted || fileDeleted;
        }
    }

    private List<EncryptedDraftRecord> LoadLocked(string userId, string fingerprint)
    {
        var path = StoragePath(fingerprint);
        if (!File.Exists(path))
            return new List<EncryptedDraftRecord>();

        if (!_keyProvider.TryGetKey(userId, out var key))
            throw new InvalidOperationException(McpToolErrors.Redact());

        byte[]? plaintext = null;
        try
        {
            if (key.Length != KeyBytes)
                throw new InvalidOperationException(McpToolErrors.Redact());

            var fileInfo = new FileInfo(path);
            if (fileInfo.Length < Magic.Length + NonceBytes + TagBytes + 1 ||
                fileInfo.Length > MaxEnvelopeBytes)
                throw new InvalidOperationException(McpToolErrors.Redact());

            var content = File.ReadAllBytes(path);
            if (content.Length < Magic.Length + NonceBytes + TagBytes + 1 ||
                content.Length > MaxEnvelopeBytes ||
                !content.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                throw new InvalidOperationException(McpToolErrors.Redact());

            var nonce = content.AsSpan(Magic.Length, NonceBytes);
            var tag = content.AsSpan(Magic.Length + NonceBytes, TagBytes);
            var ciphertext = content.AsSpan(Magic.Length + NonceBytes + TagBytes);
            plaintext = new byte[ciphertext.Length];
            var aad = BuildAad(fingerprint);

            using (var aes = new AesGcm(key, TagBytes))
                aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);

            var drafts = JsonSerializer.Deserialize<List<EncryptedDraftRecord>>(plaintext);
            if (drafts is null || drafts.Count > MaxDraftsPerUser ||
                drafts.Any(d => d is null || d.Id == Guid.Empty ||
                                !IsValidDraftInput(d.Kind, d.Summary, d.Note) ||
                                d.Status != "pending" || d.Approved ||
                                d.PublishedToApprovedRecords))
                throw new InvalidOperationException(McpToolErrors.Redact());

            return drafts;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or
            IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(McpToolErrors.Redact());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (plaintext is not null)
                CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private void SaveLocked(
        string userId,
        string fingerprint,
        List<EncryptedDraftRecord> drafts)
    {
        var key = _keyProvider.GetOrCreateKey(userId);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(drafts);
        var targetPath = StoragePath(fingerprint);
        var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (key.Length != KeyBytes)
                throw new InvalidOperationException(McpToolErrors.Redact());

            var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagBytes];
            var aad = BuildAad(fingerprint);

            using (var aes = new AesGcm(key, TagBytes))
                aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);

            var envelope = new byte[Magic.Length + NonceBytes + TagBytes + ciphertext.Length];
            Magic.CopyTo(envelope, 0);
            nonce.CopyTo(envelope, Magic.Length);
            tag.CopyTo(envelope, Magic.Length + NonceBytes);
            ciphertext.CopyTo(envelope, Magic.Length + NonceBytes + TagBytes);

            Directory.CreateDirectory(_rootDirectory);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None))
            {
                stream.Write(envelope, 0, envelope.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or
            UnauthorizedAccessException)
        {
            throw new InvalidOperationException(McpToolErrors.Redact());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
            _ = TryDeleteTempFile(tempPath);
        }
    }

    private bool DeleteFileLocked(string fingerprint)
    {
        var path = StoragePath(fingerprint);
        if (!File.Exists(path))
            return false;
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(McpToolErrors.Redact());
        }
    }

    private static bool TryDeleteTempFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private object PathLockFor(string fingerprint)
    {
        var path = StoragePath(fingerprint);
        var hash = (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(path);
        return PathLocks[hash % (uint)PathLocks.Length];
    }

    private string StoragePath(string fingerprint) =>
        Path.Join(_rootDirectory, $"drafts-{fingerprint}.enc");

    private static byte[] BuildAad(string fingerprint) =>
        Encoding.UTF8.GetBytes("familytree.mcp.drafts.v1:" + fingerprint);

    private static bool IsValidDraftInput(string? kind, string? summary, string? note) =>
        (kind == "person" || kind == "update" || kind == "relationship") &&
        !string.IsNullOrWhiteSpace(summary) && summary.Length <= 256 &&
        !summary.Any(char.IsControl) && !McpToolErrors.HasUnpairedSurrogate(summary) &&
        (note is null || (note.Length <= 256 &&
                          !note.Any(char.IsControl) &&
                          !McpToolErrors.HasUnpairedSurrogate(note)));
}
