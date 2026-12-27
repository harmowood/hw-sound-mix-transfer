using System.Runtime.InteropServices;

namespace HwSoundMix.Capture;

internal static unsafe class WindowsProcessSnapshot
{
    public static Dictionary<int, ProcessNode> BuildProcessMap(IEnumerable<int> seedPids)
    {
        Dictionary<int, int> parentByPid = ReadParentMap();
        var nodes = new Dictionary<int, ProcessNode>();
        var visited = new HashSet<int>();
        var queue = new Queue<int>();

        void Enqueue(int pid)
        {
            if (pid > 0 && visited.Add(pid))
                queue.Enqueue(pid);
        }

        Enqueue(Environment.ProcessId);
        foreach (int pid in seedPids)
            Enqueue(pid);

        while (queue.Count > 0)
        {
            int pid = queue.Dequeue();
            nint handle = Win32Native.OpenProcess(
                Win32Native.ProcessQueryLimitedInformation | Win32Native.Synchronize,
                0,
                (uint)pid);
            if (handle == 0)
                continue;

            try
            {
                bool alive = Win32Native.WaitForSingleObject(handle, 0) == Win32Native.WaitTimeout;
                if (!Win32Native.GetProcessTimes(handle, out long startTime, out _, out _, out _))
                    continue;

                string? exePath = QueryImagePath(handle);
                int parentPid = parentByPid.GetValueOrDefault(pid, 0);
                nodes[pid] = new ProcessNode(pid, parentPid, startTime, exePath, alive);

                if (parentPid > 0)
                    Enqueue(parentPid);
            }
            finally
            {
                Win32Native.CloseHandle(handle);
            }
        }

        return nodes;
    }

    private static Dictionary<int, int> ReadParentMap()
    {
        var map = new Dictionary<int, int>();
        nint snapshot = Win32Native.CreateToolhelp32Snapshot(Win32Native.Th32CsSnapProcess, 0);
        if (snapshot == 0 || snapshot == -1)
            return map;

        try
        {
            Win32Native.ProcessEntry32W entry = default;
            entry.Size = (uint)sizeof(Win32Native.ProcessEntry32W);

            if (Win32Native.Process32FirstW(snapshot, &entry))
            {
                do
                {
                    map[(int)entry.ProcessId] = (int)entry.ParentProcessId;
                    entry.Size = (uint)sizeof(Win32Native.ProcessEntry32W);
                }
                while (Win32Native.Process32NextW(snapshot, &entry));
            }
        }
        finally
        {
            Win32Native.CloseHandle(snapshot);
        }

        return map;
    }

    private static string? QueryImagePath(nint processHandle)
    {
        uint size = 512;
        while (size <= 32_768)
        {
            char[] buffer = new char[size];
            uint length = size;
            fixed (char* ptr = buffer)
            {
                if (Win32Native.QueryFullProcessImageNameW(processHandle, 0, ptr, ref length))
                    return new string(buffer, 0, (int)length);
            }

            const int ErrorInsufficientBuffer = 122;
            if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
                return null;

            size *= 2;
        }

        return null;
    }
}
