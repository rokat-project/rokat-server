namespace Rokat.Domain.Files;

/// <summary>Protects catalog hierarchy cycles and the eight-ancestor limit, including moved descendants.</summary>
public static class FileFolderPlacement
{
    private const int MaximumAncestors = 8;

    public static void RequireValid(IReadOnlyDictionary<Guid, Guid?> parents, Guid? parentId,
        Guid? movingFolderId = null)
    {
        var ancestors = 0;
        var visited = new HashSet<Guid>();
        while (parentId is { } id)
        {
            if (id == movingFolderId || !visited.Add(id)) throw InvalidParent();
            if (!parents.TryGetValue(id, out parentId))
                throw new FileRuleException(FileRuleFailure.ParentNotFound, "The parent folder was not found.");
            if (++ancestors > MaximumAncestors) throw DepthExceeded();
        }

        if (movingFolderId is not { } folderId) return;
        var children = parents.Where(entry => entry.Value.HasValue)
            .ToLookup(entry => entry.Value!.Value, entry => entry.Key);
        var pending = new Queue<(Guid Id, int Depth)>();
        pending.Enqueue((folderId, 0));
        visited.Clear();
        while (pending.TryDequeue(out var folder))
        {
            if (!visited.Add(folder.Id)) throw InvalidParent();
            if (ancestors + folder.Depth > MaximumAncestors) throw DepthExceeded();
            foreach (var child in children[folder.Id]) pending.Enqueue((child, folder.Depth + 1));
        }
    }

    private static FileRuleException InvalidParent()
    {
        return new FileRuleException(FileRuleFailure.InvalidParent,
            "A folder cannot be moved into itself or a descendant.");
    }

    private static FileRuleException DepthExceeded()
    {
        return new FileRuleException(FileRuleFailure.DepthExceeded, "The folder depth limit was exceeded.");
    }
}
