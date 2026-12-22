using FamilyTree.Domain;

namespace FamilyTree.Persistence;

/// <summary>
/// Local-only read source. Viewer IDs must come from a verified server session,
/// not request data. This source is not registered with private HTTP routes.
/// The snapshot may include the maximum authorized reach. Callers apply their
/// own tree options. Forbidden people and edges are omitted.
/// </summary>
public sealed class SqliteTreeReadSource : ITrustedTreeReadSource, IDisposable
{
    private readonly SqliteFamilyStore _store;

    public SqliteTreeReadSource(string absolutePath, byte[] encryptionKey)
    {
        _store = new SqliteFamilyStore(absolutePath, encryptionKey);
        try { _ = new SqliteGraphGrantStore(absolutePath); }
        catch { _store.Dispose(); throw; }
    }

    public Task<TrustedTreeReadSnapshot?> LoadAsync(Guid viewer, Guid family,
        Guid branch, Guid center, CancellationToken cancellationToken) =>
        _store.LoadTreeSnapshotAsync(viewer, family, branch, center, cancellationToken);

    internal Task<AuthorizedPersonSummary?> GetPersonAsync(Guid viewer, Guid family,
        Guid branch, Guid person, CancellationToken cancellationToken) =>
        _store.GetAuthorizedPersonAsync(viewer, family, branch, person, cancellationToken);

    internal Task<IReadOnlyList<AuthorizedPersonSummary>> SearchPeopleAsync(Guid viewer,
        Guid family, Guid branch, string text, CancellationToken cancellationToken) =>
        _store.SearchAuthorizedPeopleAsync(viewer, family, branch, text, cancellationToken);

    public void Dispose() => _store.Dispose();
}

public sealed partial class SqliteFamilyStore
{
    internal Task<TrustedTreeReadSnapshot?> LoadTreeSnapshotAsync(Guid viewer,
        Guid family, Guid branch, Guid center, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (viewer == Guid.Empty || family == Guid.Empty || branch == Guid.Empty ||
            center == Guid.Empty)
            return Task.FromResult<TrustedTreeReadSnapshot?>(null);

        // LoadAsync has no caller options. Read the widest authorized neighborhood;
        // PrivateTreeReadService applies the caller's narrower projection.
        return Task.FromResult(LoadAuthorizedTreeSnapshot(
            viewer, family, branch, center, MaximumAuthorizedReach, cancellationToken));
    }

    private static readonly TreeOptions MaximumAuthorizedReach =
        new TreeOptions(8, 8, Spouses: true, SiblingBranches: true, SocialConnections: true).Validate();
}
