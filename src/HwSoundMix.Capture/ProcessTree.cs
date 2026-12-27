namespace HwSoundMix.Capture;

internal readonly record struct ProcessNode(
    int ProcessId,
    int ParentProcessId,
    long StartTime,
    string? ExecutablePath,
    bool IsAlive);

internal static class ProcessTree
{
    public static HashSet<ProcessKey> GetSelfAndAncestorKeys(
        int selfPid,
        IReadOnlyDictionary<int, ProcessNode> processes)
    {
        var result = new HashSet<ProcessKey>();
        if (!processes.TryGetValue(selfPid, out ProcessNode current))
            return result;

        result.Add(new ProcessKey(current.ProcessId, current.StartTime));

        while (true)
        {
            int parentPid = current.ParentProcessId;
            if (parentPid <= 0 || !processes.TryGetValue(parentPid, out ProcessNode parent))
                break;
            if (!parent.IsAlive || parent.StartTime > current.StartTime)
                break;

            var parentKey = new ProcessKey(parent.ProcessId, parent.StartTime);
            if (!result.Add(parentKey))
                break;

            current = parent;
        }

        return result;
    }

    public static bool IsSelfOrAncestor(
        ProcessKey target,
        int selfPid,
        IReadOnlyDictionary<int, ProcessNode> processes)
    {
        if (target.ProcessId == selfPid)
        {
            if (!processes.TryGetValue(selfPid, out ProcessNode selfNode))
                return true;
            return target.StartTime == selfNode.StartTime;
        }

        HashSet<ProcessKey> selfAndAncestors = GetSelfAndAncestorKeys(selfPid, processes);
        return selfAndAncestors.Contains(target);
    }

    public static ProcessKey? ResolveAppRoot(
        int pid,
        int selfPid,
        IReadOnlyDictionary<int, ProcessNode> processes,
        IReadOnlySet<ProcessKey> selfAndAncestors)
    {
        if (pid <= 0 || pid == selfPid)
            return null;
        if (!processes.TryGetValue(pid, out ProcessNode current))
            return null;
        if (!current.IsAlive || string.IsNullOrEmpty(current.ExecutablePath))
            return null;

        var currentKey = new ProcessKey(current.ProcessId, current.StartTime);
        if (selfAndAncestors.Contains(currentKey))
            return null;

        var visited = new HashSet<ProcessKey> { currentKey };

        while (true)
        {
            int parentPid = current.ParentProcessId;
            if (parentPid <= 0 || parentPid == selfPid)
                break;
            if (!processes.TryGetValue(parentPid, out ProcessNode parent))
                break;
            if (!parent.IsAlive || string.IsNullOrEmpty(parent.ExecutablePath))
                break;
            if (!string.Equals(parent.ExecutablePath, current.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                break;
            if (parent.StartTime > current.StartTime)
                break;

            var parentKey = new ProcessKey(parent.ProcessId, parent.StartTime);
            if (selfAndAncestors.Contains(parentKey))
                break;
            if (!visited.Add(parentKey))
                break;

            current = parent;
            currentKey = parentKey;
        }

        return currentKey;
    }

    public static IReadOnlyList<PlayingApp> CollectApps(
        IEnumerable<int> sessionPids,
        int selfPid,
        IReadOnlyDictionary<int, ProcessNode> processes)
    {
        HashSet<ProcessKey> selfAndAncestors = GetSelfAndAncestorKeys(selfPid, processes);
        var seen = new HashSet<ProcessKey>();
        var apps = new List<PlayingApp>();

        foreach (int pid in sessionPids)
        {
            ProcessKey? root = ResolveAppRoot(pid, selfPid, processes, selfAndAncestors);
            if (root is null || !seen.Add(root.Value))
                continue;

            string? path = processes[root.Value.ProcessId].ExecutablePath;
            string name = ExtractFileName(path);
            if (string.IsNullOrEmpty(name))
                continue;

            apps.Add(new PlayingApp(root.Value, name));
        }

        return apps;
    }

    public static ProcessRelation GetRelation(
        ProcessKey first,
        ProcessKey second,
        IReadOnlyDictionary<int, ProcessNode> processes)
    {
        if (first == second)
            return ProcessRelation.Unrelated;

        bool? firstDescendsFromSecond = TryIsDescendant(first, second, processes);
        if (firstDescendsFromSecond == true)
            return ProcessRelation.Related;

        bool? secondDescendsFromFirst = TryIsDescendant(second, first, processes);
        if (secondDescendsFromFirst == true)
            return ProcessRelation.Related;

        if (firstDescendsFromSecond is null || secondDescendsFromFirst is null)
            return ProcessRelation.Unknown;

        return ProcessRelation.Unrelated;
    }

    private static bool? TryIsDescendant(
        ProcessKey child,
        ProcessKey ancestor,
        IReadOnlyDictionary<int, ProcessNode> processes)
    {
        if (ancestor.StartTime > child.StartTime)
            return false;

        if (!processes.TryGetValue(child.ProcessId, out ProcessNode current))
            return null;
        if (!current.IsAlive || current.StartTime != child.StartTime)
            return null;

        var visited = new HashSet<ProcessKey> { child };

        while (true)
        {
            if (current.StartTime < ancestor.StartTime)
                return false;

            int parentPid = current.ParentProcessId;
            if (parentPid < 0)
                return null;
            if (parentPid == 0)
                return false;
            if (!processes.TryGetValue(parentPid, out ProcessNode parent))
                return null;
            if (!parent.IsAlive || parent.StartTime > current.StartTime)
                return null;

            var parentKey = new ProcessKey(parent.ProcessId, parent.StartTime);
            if (parentKey == ancestor)
                return true;
            if (!visited.Add(parentKey))
                return null;

            current = parent;
        }
    }

    internal static string ExtractFileName(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;

        int sep = path.LastIndexOfAny(['\\', '/']);
        return sep >= 0 ? path[(sep + 1)..] : path;
    }
}
