using System.Security.Cryptography;
using System.Text;
using FamilyTree.Mcp;

internal static class McpEncryptedDraftStoreAssertions
{
    internal static void Run()
    {
        var now = new DateTimeOffset(2026, 12, 5, 18, 30, 0, TimeSpan.Zero);
        var tempRoot = Path.Join(Path.GetTempPath(),
            "familytree-mcp-drafts-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var keys = new SeparatedPerUserDraftKeyProvider();
            var store = new EncryptedPerUserDraftStore(tempRoot, keys);

            // Constructor validation
            Expect<ArgumentException>(() => _ = new EncryptedPerUserDraftStore("relative/path", keys),
                "relative directory rejected");
            Expect<ArgumentException>(() => _ = new EncryptedPerUserDraftStore(" ", keys),
                "blank directory rejected");
            Expect<ArgumentNullException>(() => _ = new EncryptedPerUserDraftStore(tempRoot, null!),
                "null key provider rejected");

            // Empty user list returns empty without creating files
            Check(store.List("user-alice").Count == 0 && !Directory.Exists(tempRoot),
                "reading absent user drafts returns empty");

            // Stage drafts for two distinct users
            const string sensitiveSummary = "FictionalDraftSecretMarker-9911";
            const string sensitiveNote = "PrivateNoteMarker-4422";
            var aliceDraft = store.Stage("user-alice", "person", sensitiveSummary, sensitiveNote, now);
            var aliceUpdate = store.Stage("user-alice", "update", "Update fictional bio", null, now);
            var bobDraft = store.Stage("user-bob", "relationship", "Link fictional cousins", "Bob note", now);

            Check(aliceDraft.Status == "pending" && !aliceDraft.Approved &&
                  !aliceDraft.PublishedToApprovedRecords &&
                  aliceUpdate.Kind == "update" && bobDraft.Kind == "relationship",
                "encrypted drafts stay pending and never approved or published");

            // Verify zero plaintext & zero raw userId in filenames or file bytes, zero .tmp leftovers
            var files = Directory.GetFiles(tempRoot);
            Check(files.Length == 2 &&
                  files.All(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) &&
                  files.All(f => !Path.GetFileName(f).Contains("alice", StringComparison.OrdinalIgnoreCase) &&
                                 !Path.GetFileName(f).Contains("bob", StringComparison.OrdinalIgnoreCase)),
                "atomic writes leave no temp files and hash user identifiers in filenames");

            Check(keys.TryGetKey("user-alice", out var aliceKeyCopy), "alice key exists");
            foreach (var rawBytes in files.Select(File.ReadAllBytes))
            {
                var rawText = Encoding.UTF8.GetString(rawBytes);
                Check(!rawText.Contains(sensitiveSummary, StringComparison.Ordinal) &&
                      !rawText.Contains(sensitiveNote, StringComparison.Ordinal) &&
                      !rawText.Contains("user-alice", StringComparison.Ordinal) &&
                      !rawText.Contains("user-bob", StringComparison.Ordinal) &&
                      rawBytes.AsSpan().IndexOf(aliceKeyCopy) < 0,
                    "on-disk draft file contains zero plaintext summaries, notes, user IDs, or key bytes");
            }

            // Round-trip read + user isolation
            var aliceList = store.List("user-alice");
            var bobList = store.List("user-bob");
            Check(aliceList.Count == 2 && aliceList[0].Summary == sensitiveSummary &&
                  aliceList[0].Note == sensitiveNote &&
                  bobList.Count == 1 && bobList[0].Id == bobDraft.Id,
                "per-user encrypted drafts decrypt cleanly and stay isolated");

            // Path traversal attempt stays strictly inside rootDirectory with hashed filename
            var traversalUser = "../../etc/passwd";
            var traversalDraft = store.Stage(traversalUser, "person", "Fictional Traversal Test", null, now);
            Check(store.List(traversalUser).Single().Id == traversalDraft.Id &&
                  Directory.GetFiles(tempRoot).Length == 3 &&
                  Directory.GetFiles(tempRoot).All(f =>
                      !Path.GetFileName(f).Contains("passwd", StringComparison.OrdinalIgnoreCase)),
                "path traversal user IDs cannot escape storage directory");
            Check(store.DeleteUserStorage(traversalUser), "traversal user storage deleted cleanly");

            // Cross-user ciphertext swap fails AES-GCM AAD / key verification with redacted error
            var remainingFiles = Directory.GetFiles(tempRoot);
            var aliceFile = remainingFiles.Single(f => f.Contains(
                Convert.ToHexStringLower(SHA256.HashData(
                    Encoding.UTF8.GetBytes("familytree.mcp.user.v1:user-alice"))),
                StringComparison.Ordinal));
            var bobFile = remainingFiles.Single(f => f != aliceFile);
            var originalBobBytes = File.ReadAllBytes(bobFile);
            File.Copy(aliceFile, bobFile, overwrite: true);
            ExpectRedacted(() => _ = store.List("user-bob"), tempRoot,
                "cross-user ciphertext swap fails with redacted error");

            // Restore bob file and test bit-flip tampering
            File.WriteAllBytes(bobFile, originalBobBytes);
            Check(store.List("user-bob").Count == 1, "restored bob file decrypts");
            var tampered = (byte[])originalBobBytes.Clone();
            tampered[^1] ^= 0xFF;
            File.WriteAllBytes(bobFile, tampered);
            ExpectRedacted(() => _ = store.List("user-bob"), tempRoot,
                "tampered ciphertext fails authentication with redacted error");

            // Invalid magic & truncated envelope fail with redacted error
            var badMagic = (byte[])originalBobBytes.Clone();
            badMagic[0] = (byte)'X';
            File.WriteAllBytes(bobFile, badMagic);
            ExpectRedacted(() => _ = store.List("user-bob"), tempRoot,
                "bad envelope magic fails with redacted error");
            File.WriteAllBytes(bobFile, new byte[] { 1, 2, 3 });
            ExpectRedacted(() => _ = store.List("user-bob"), tempRoot,
                "truncated envelope fails with redacted error");

            // Validly encrypted non-JSON payload & forged approved draft both fail closed
            WriteCustomEnvelope(bobFile, keys.GetOrCreateKey("user-bob"), "user-bob",
                Encoding.UTF8.GetBytes("{not-json"));
            ExpectRedacted(() => _ = store.List("user-bob"), tempRoot,
                "encrypted malformed JSON fails with redacted error");
            WriteCustomEnvelope(bobFile, keys.GetOrCreateKey("user-bob"), "user-bob",
                Encoding.UTF8.GetBytes(
                    "[{\"Id\":\"11111111-1111-1111-1111-111111111111\",\"Kind\":\"person\"," +
                    "\"Summary\":\"forged\",\"Note\":null,\"Status\":\"approved\"," +
                    "\"Approved\":true,\"PublishedToApprovedRecords\":true," +
                    "\"CreatedAtUtc\":\"2026-12-05T18:00:00Z\"}]"));
            ExpectRedacted(() => _ = store.List("user-bob"), tempRoot,
                "forged approved/published record on disk fails closed");

            // Restore valid bob file, test IOException redaction via exclusive lock
            File.WriteAllBytes(bobFile, originalBobBytes);
            using (var lockStream = new FileStream(bobFile, FileMode.Open, FileAccess.ReadWrite,
                FileShare.None))
            {
                ExpectRedacted(() => _ = store.List("user-bob"), tempRoot,
                    "locked file IOException is redacted without leaking path");
            }

            // Reset while key is still active cryptographically erases the key so restored pre-reset ciphertext cannot decrypt
            var resetBackup = File.ReadAllBytes(aliceFile);
            Check(keys.TryGetKey("user-alice", out var preResetKey) &&
                  store.ResetUserDrafts("user-alice") &&
                  !store.ResetUserDrafts("user-alice") &&
                  !keys.TryGetKey("user-alice", out _) &&
                  store.List("user-alice").Count == 0,
                "reset cryptographically erases active user key and removes encrypted file");
            File.WriteAllBytes(aliceFile, resetBackup);
            ExpectRedacted(() => _ = store.List("user-alice"), tempRoot,
                "restoring pre-reset encrypted file fails closed after cryptographic reset");
            File.Delete(aliceFile);
            store.Stage("user-alice", "person", "Fresh post-reset draft", null, now);
            Check(keys.TryGetKey("user-alice", out var postResetKey) &&
                  !preResetKey.SequenceEqual(postResetKey) &&
                  store.DeleteUserStorage("user-alice") &&
                  !store.DeleteUserStorage("user-alice") &&
                  !keys.TryGetKey("user-alice", out _),
                "post-reset staging rotates to a fresh key and delete clears storage");

            // Missing key after key deletion fails closed on existing ciphertext
            Check(keys.DeleteKey("user-bob") && !keys.DeleteKey("user-bob"),
                "key deletion succeeds once and zeroizes");
            ExpectRedacted(() => _ = store.List("user-bob"), tempRoot,
                "missing separated key fails decryption with redacted error");
            Check(store.ResetUserDrafts("user-bob") && !store.ResetUserDrafts("user-bob") &&
                  store.List("user-bob").Count == 0,
                "reset clears remaining orphaned encrypted file cleanly");

            // Input validation (including unpaired UTF-16 surrogates) & capacity cap
            Expect<ArgumentException>(() => store.Stage("user-\uD800", "person", "ok", null, now),
                "unpaired high surrogate in userId rejected");
            Expect<ArgumentException>(() => store.Stage("user-\uD801", "person", "ok", null, now),
                "unpaired surrogate collision candidate in userId rejected");
            Expect<ArgumentException>(() => store.Stage("user-cap", "invalid", "ok", null, now),
                "invalid kind rejected");
            Expect<ArgumentException>(() => store.Stage("user-cap", "person", " ", null, now),
                "blank summary rejected");
            Expect<ArgumentException>(() => store.Stage("user-cap", "person", "ok", "bad\nnote", now),
                "control char in note rejected");
            var paired = store.Stage("user-pair", "person", "ok\uD842\uDFB7", "note\uD842\uDFB7", now);
            var pairedRead = store.List("user-pair").Single();
            Check(pairedRead.Id == paired.Id && pairedRead.Summary == "ok\uD842\uDFB7" &&
                  pairedRead.Note == "note\uD842\uDFB7" && store.DeleteUserStorage("user-pair"),
                "a valid surrogate pair round-trips in encrypted draft text");
            Expect<ArgumentException>(() => store.Stage("user-cap", "person", "bad\uD800summary", null, now),
                "unpaired surrogate in summary rejected");
            Expect<ArgumentException>(() => store.Stage("user-cap", "person", "ok", "bad\uD800note", now),
                "unpaired surrogate in note rejected");
            Expect<ArgumentException>(() => store.Stage(" ", "person", "ok", null, now),
                "blank userId rejected");

            // Capacity cap test (100 drafts max per user)
            for (var i = 0; i < 100; i++)
                store.Stage("user-cap", "person", $"Draft {i}", null, now);
            ExpectRedacted(() => store.Stage("user-cap", "person", "Overflow", null, now),
                tempRoot, "per-user encrypted draft cap enforced");
            Check(store.DeleteUserStorage("user-cap"), "cap user cleaned up");

            // Bad key length from custom key provider fails closed
            var badKeyStore = new EncryptedPerUserDraftStore(tempRoot, new ShortKeyProvider());
            ExpectRedacted(() => badKeyStore.Stage("user-short", "person", "test", null, now),
                tempRoot, "short key fails save with redacted error");
            var probePath = Path.Join(tempRoot,
                "drafts-" + Convert.ToHexStringLower(SHA256.HashData(
                    Encoding.UTF8.GetBytes("familytree.mcp.user.v1:user-short"))) + ".enc");
            File.WriteAllBytes(probePath, originalBobBytes);
            ExpectRedacted(() => _ = badKeyStore.List("user-short"),
                tempRoot, "short key fails load with redacted error");
            File.Delete(probePath);

            // Verify key erasure executes before file deletion so a file failure cannot leave key active
            var observedFileExistedDuringKeyDelete = false;
            using var orderingInnerKeys = new SeparatedPerUserDraftKeyProvider();
            var orderingKeys = new ObservingKeyProvider(orderingInnerKeys, userId =>
            {
                var fp = Convert.ToHexStringLower(SHA256.HashData(
                    Encoding.UTF8.GetBytes("familytree.mcp.user.v1:" + userId)));
                observedFileExistedDuringKeyDelete = File.Exists(
                    Path.Join(tempRoot, $"drafts-{fp}.enc"));
            });
            var orderingStore = new EncryptedPerUserDraftStore(tempRoot, orderingKeys);
            orderingStore.Stage("user-erase-order", "person", "Order Test", null, now);
            Check(orderingStore.DeleteUserStorage("user-erase-order") &&
                  observedFileExistedDuringKeyDelete &&
                  !orderingInnerKeys.TryGetKey("user-erase-order", out _) &&
                  orderingStore.List("user-erase-order").Count == 0,
                "DeleteUserStorage cryptographically erases user key before file deletion");

            // Concurrent writes across two separate store instances sharing the same directory/user lose zero drafts
            var secondStore = new EncryptedPerUserDraftStore(tempRoot, keys);
            Parallel.For(0, 20, idx =>
            {
                var target = idx % 2 == 0 ? store : secondStore;
                target.Stage("user-concurrent", "person", $"Concurrent draft {idx}", null, now);
            });
            Check(store.List("user-concurrent").Count == 20 &&
                  secondStore.List("user-concurrent").Count == 20 &&
                  store.DeleteUserStorage("user-concurrent"),
                "concurrent multi-instance writes to the same user storage path lose zero drafts");

            // Disposed key provider throws ObjectDisposedException
            keys.Dispose();
            keys.Dispose(); // idempotent
            Expect<ObjectDisposedException>(() => _ = keys.GetOrCreateKey("user-after"),
                "disposed key provider rejects GetOrCreateKey");
            Expect<ObjectDisposedException>(() => _ = keys.TryGetKey("user-after", out _),
                "disposed key provider rejects TryGetKey");
            Expect<ObjectDisposedException>(() => _ = keys.DeleteKey("user-after"),
                "disposed key provider rejects DeleteKey");

            Console.WriteLine("PASS MCP encrypted per-user draft storage (AES-256-GCM, atomic write, reset/delete, redaction)");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static void WriteCustomEnvelope(
        string filePath, byte[] key, string userId, byte[] plaintext)
    {
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes("familytree.mcp.user.v1:" + userId)));
        var aad = Encoding.UTF8.GetBytes("familytree.mcp.drafts.v1:" + fingerprint);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        var envelope = new byte[4 + 12 + 16 + ciphertext.Length];
        "FTM1"u8.CopyTo(envelope);
        nonce.CopyTo(envelope, 4);
        tag.CopyTo(envelope, 16);
        ciphertext.CopyTo(envelope, 32);
        File.WriteAllBytes(filePath, envelope);
    }

    private static void ExpectRedacted(Action action, string secretPath, string message)
    {
        try { action(); }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message == McpToolErrors.Redact() &&
                  !ex.Message.Contains(secretPath, StringComparison.OrdinalIgnoreCase) &&
                  !ex.Message.Contains("drafts-", StringComparison.OrdinalIgnoreCase),
                message + " (error must be redacted)");
            return;
        }
        throw new InvalidOperationException(message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Expect<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(message);
    }

    private sealed class ShortKeyProvider : IPerUserDraftKeyProvider
    {
        public byte[] GetOrCreateKey(string userId) => new byte[8];
        public bool TryGetKey(string userId, out byte[] key) { key = new byte[8]; return true; }
        public bool DeleteKey(string userId) => false;
    }

    private sealed class ObservingKeyProvider(
        IPerUserDraftKeyProvider inner,
        Action<string> onDeleteKey) : IPerUserDraftKeyProvider
    {
        public byte[] GetOrCreateKey(string userId) => inner.GetOrCreateKey(userId);
        public bool TryGetKey(string userId, out byte[] key) => inner.TryGetKey(userId, out key);
        public bool DeleteKey(string userId)
        {
            onDeleteKey(userId);
            return inner.DeleteKey(userId);
        }
    }
}
