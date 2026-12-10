using OdradekSharp.Rtti;

namespace OdradekSharp.Ds2;

/// <summary>
/// Generic reverse-reference scanner over one or more streaming groups.
/// Walks all fields/containers of every object in the selected groups to find incoming
/// <see cref="ObjectRef"/> links targeting any <see cref="ObjectId"/> in a target set.
/// </summary>
public static class ReferenceScanner
{
    public sealed record ReferenceHit(
        ObjectId SourceId,
        string SourceType,
        string FieldPath,
        string PointerKind,
        ObjectId TargetId);

    /// <summary>Returns all group IDs whose SubGroups list contains <paramref name="groupId"/>.</summary>
    public static List<int> FindParentGroups(StreamingGraph graph, int groupId)
    {
        var result = new List<int>();
        foreach (var g in graph.Groups)
        {
            foreach (var sg in g.SubGroups)
            {
                if (sg.Id == groupId)
                {
                    result.Add(g.Id);
                    break;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Scans the specified groups (defaulting to the target's own group, plus optional parent groups)
    /// for all incoming references to <paramref name="targets"/>.
    /// </summary>
    public static List<ReferenceHit> FindReferences(
        DecimaGame game,
        IReadOnlySet<ObjectId> targets,
        IEnumerable<int> groupIds)
    {
        var hits = new List<ReferenceHit>();
        var visitedGroups = new HashSet<int>();
        foreach (var gid in groupIds)
        {
            if (!visitedGroups.Add(gid)) continue;
            if (!game.Graph.TryGroup(gid, out _)) continue;
            var objects = game.ReadGroup(gid, readSubgroups: false);
            for (var i = 0; i < objects.Count; i++)
            {
                var obj = objects[i];
                var sourceId = new ObjectId(gid, i);
                Walk(obj, sourceId, obj.Type.Name, "", targets, hits);
            }
        }
        return hits;
    }

    /// <summary>Convenience overload for a single target ObjectId.</summary>
    public static List<ReferenceHit> FindReferences(
        DecimaGame game,
        ObjectId target,
        bool includeParentGroups = false,
        IEnumerable<int>? extraGroups = null)
    {
        var groups = new List<int> { target.GroupId };
        if (includeParentGroups)
            groups.AddRange(FindParentGroups(game.Graph, target.GroupId));
        if (extraGroups is not null)
            groups.AddRange(extraGroups);
        return FindReferences(game, new HashSet<ObjectId> { target }, groups);
    }

    private static void Walk(
        object? value,
        ObjectId sourceId,
        string sourceType,
        string path,
        IReadOnlySet<ObjectId> targets,
        List<ReferenceHit> hits)
    {
        if (value is null) return;

        if (value is ObjectRef r)
        {
            if (targets.Contains(r.Id))
                hits.Add(new ReferenceHit(sourceId, sourceType, path, r.PointerKind, r.Id));
            return;
        }

        if (value is TypedObject to)
        {
            foreach (var kv in to.Fields)
            {
                var nextPath = string.IsNullOrEmpty(path) ? kv.Key : $"{path}.{kv.Key}";
                Walk(kv.Value, sourceId, sourceType, nextPath, targets, hits);
            }
            return;
        }

        if (value is IReadOnlyList<object?> list)
        {
            for (var i = 0; i < list.Count; i++)
                Walk(list[i], sourceId, sourceType, $"{path}[{i}]", targets, hits);
        }
    }
}
