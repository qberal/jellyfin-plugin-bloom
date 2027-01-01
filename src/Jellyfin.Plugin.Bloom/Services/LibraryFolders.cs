using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// Tells whose items a library holds from its folders, rather than from the path of every item: each friend's items are
/// in folders of their own, and Jellyfin knows which folder of the library each item comes from.
/// </summary>
internal sealed class LibraryFolders
{
    private readonly ILibraryManager _libraryManager;
    private readonly BaseItemKind[] _types;
    private readonly List<Guid> _ours = [];
    private readonly Dictionary<string, List<Guid>> _friends = new(StringComparer.Ordinal);

    private LibraryFolders(ILibraryManager libraryManager, BaseItemKind[] types)
    {
        _libraryManager = libraryManager;
        _types = types;
    }

    /// <summary>
    /// Gets the friends with a folder in this library, whether or not it holds something.
    /// </summary>
    public IReadOnlyCollection<string> FriendIds => _friends.Keys;

    private IEnumerable<Guid> AllFriends => _friends.Values.SelectMany(f => f);

    /// <summary>
    /// Sorts the folders of a library by who their items come from.
    /// </summary>
    /// <param name="parentId">The library.</param>
    /// <param name="types">The kinds of items looked for.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="catalog">Catalog service.</param>
    /// <param name="store">Federation store.</param>
    /// <returns>The folders, or null when they can't tell and the items have to be read.</returns>
    public static LibraryFolders? Of(Guid? parentId, BaseItemKind[] types, ILibraryManager libraryManager, CatalogService catalog, FederationStore store)
    {
        var folders = new LibraryFolders(libraryManager, types);
        var peers = store.Snapshot().Peers;
        if (parentId is not Guid id || libraryManager.GetItemById(id) is not CollectionFolder { PhysicalFolderIds.Length: > 0 } library)
        {
            // The whole server, a show, a collection: only having no friend at all answers for them.
            return peers.Count == 0 ? folders : null;
        }

        var mediaRoot = WithSeparator(store.GetMediaRoot());
        foreach (var folderId in library.PhysicalFolderIds)
        {
            if (libraryManager.GetItemById(folderId) is not Folder { Path.Length: > 0 } folder)
            {
                return null;
            }

            var path = WithSeparator(folder.Path);
            if (catalog.PeerIdOf(path) is string peerId)
            {
                // A friend removed a moment ago is only known by the tags of its items.
                if (!peers.Any(p => p.Id == peerId))
                {
                    return null;
                }

                folders._friends.TryAdd(peerId, []);
                folders._friends[peerId].Add(folderId);
            }
            else if (mediaRoot.StartsWith(path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                // The friends' folders are inside this one.
                return null;
            }
            else
            {
                folders._ours.Add(folderId);
            }
        }

        // Jellyfin makes up the seasons that have no folder: without a path they count as ours, wherever they are.
        return folders._friends.Count > 0 && types.Contains(BaseItemKind.Season) ? null : folders;
    }

    /// <summary>
    /// Whether one of the items is ours.
    /// </summary>
    /// <param name="user">The user it must be visible to, or null.</param>
    /// <returns>Whether there is one.</returns>
    public bool HoldOurs(User? user)
    {
        // Jellyfin also makes up the episodes missing from a show: no path either, so ours too.
        return Any(user, _ours) || Any(user, AllFriends, isVirtualItem: true);
    }

    /// <summary>
    /// Whether one of the items comes from a friend.
    /// </summary>
    /// <param name="user">The user it must be visible to, or null.</param>
    /// <param name="peerId">The friend, or null for any of them.</param>
    /// <returns>Whether there is one.</returns>
    public bool HoldFriends(User? user, string? peerId = null)
        => Any(user, peerId is null ? AllFriends : _friends[peerId], isVirtualItem: false);

    /// <summary>
    /// The tags of the items, each once.
    /// </summary>
    /// <param name="user">The user the items must be visible to, or null.</param>
    /// <returns>The tags.</returns>
    public IReadOnlyList<string> Tags(User? user) => _libraryManager.GetTagNames(Query(user, _ours.Concat(AllFriends)));

    private static string WithSeparator(string path) => path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

    // Counting only reads an index of the database, not the items.
    private bool Any(User? user, IEnumerable<Guid> folders, bool? isVirtualItem = null)
    {
        var query = Query(user, folders);
        query.IsVirtualItem = isVirtualItem;
        return query.TopParentIds.Length > 0 && _libraryManager.GetCount(query) > 0;
    }

    private InternalItemsQuery Query(User? user, IEnumerable<Guid> folders) => new(user)
    {
        IncludeItemTypes = _types,
        IncludeOwnedItems = true,
        IncludeAlternateVersions = true,
        GroupByPresentationUniqueKey = false,
        Recursive = true,
        TopParentIds = [.. folders]
    };
}
