using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Anchor.Core;

/// <summary>
/// Automatic launcher inheritance: a foreground app with no rule of its own inherits the nearest
/// enabled app rule on its parent chain, but only from a whitelisted game launcher. A direct enabled
/// rule always wins, and a direct disabled rule explicitly opts out. Usage, limits, categories and
/// unlock targets are attributed to the inherited launcher process.
/// </summary>
public static class AppProcessInheritance
{
    // Only game launchers may pass their rule down. An enabled rule on an editor, terminal,
    // installer, browser, or arbitrary process must not silently cover everything it starts.
    private static readonly HashSet<string> InheritanceLaunchers = new(StringComparer.OrdinalIgnoreCase)
    {
        // Steam
        "steam.exe", "steamwebhelper.exe",
        // Epic Games
        "epicgameslauncher.exe", "epicwebhelper.exe",
        // WeGame / Tencent
        "wegame.exe", "wegameextension.exe",
        // Battle.net / Blizzard
        "battle.net.exe", "battle.net launcher.exe", "agent.exe",
        // GOG Galaxy
        "galaxyclient.exe", "goggalaxy.exe",
        // EA app / Origin
        "origin.exe", "eaapp.exe", "eadesktop.exe",
        // Ubisoft Connect / Uplay
        "uplay.exe", "upc.exe", "ubisoftconnect.exe",
        // Rockstar Games Launcher
        "rockstarlauncher.exe", "socialclubhelper.exe",
        // Riot Client
        "riotclient.exe", "riotclientux.exe", "riotclientservices.exe",
        // Other common game launchers
        "bethesdanetlauncher.exe", "itch.exe", "heroic.exe", "playnite.desktopapp.exe",
        "amazon games.exe", "amazongames.exe", "xboxpcapp.exe",
    };

    public static bool IsInheritanceLauncher(string? processName)
        => InheritanceLaunchers.Contains(RuleEvaluator.NormalizeProcessName(processName));

    public static string ResolveEffectiveProcess(AnchorConfig config, string? directProcessName,
        Func<IReadOnlyList<string>>? ancestorProvider = null)
    {
        var direct = RuleEvaluator.NormalizeProcessName(directProcessName);
        if (direct.Length == 0) return "";
        var directRule = RuleEvaluator.FindAppRule(config, direct);
        if (directRule is { Enabled: true }) return direct;
        if (directRule is { Enabled: false }) return direct;
        // Browsers are handled per-site by the extension. Letting a browser launched by a launcher
        // inherit that launcher's app rule would minimize the browser and double-count website time.
        if (UsageDisplay.IsBrowserProcess("app:" + direct)) return direct;
        if (!config.AppRules.Any(r => r.Enabled)) return direct;

        var ancestors = ancestorProvider?.Invoke() ?? Array.Empty<string>();
        foreach (var raw in ancestors)
        {
            var ancestor = RuleEvaluator.NormalizeProcessName(raw);
            if (ancestor.Length == 0 || ancestor == direct) continue;
            if (!IsInheritanceLauncher(ancestor)) continue;
            var rule = RuleEvaluator.FindAppRule(config, ancestor);
            if (rule is { Enabled: true }) return ancestor;
        }
        return direct;
    }
}

/// <summary>
/// Windows Toolhelp process-parent lookup with a creation-time check that rejects stale parent PIDs
/// left behind after a process exited and its PID was reused.
/// </summary>
public static class ProcessTreeInspector
{
    private const uint Th32CsSnapProcess = 0x00000002;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private static readonly IntPtr InvalidHandleValue = new(-1);
    private static readonly object CacheSync = new();
    private static readonly Dictionary<(int Pid, long CreationTicks), CachedChain> Cache = new();
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(5);

    public static IReadOnlyList<string> GetAncestorProcessNames(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0) return Array.Empty<string>();
        try
        {
            var processCreation = GetCreationTimeUtc(processId);
            var cacheKey = (processId, processCreation?.Ticks ?? 0);
            if (processCreation is not null)
            {
                lock (CacheSync)
                {
                    if (Cache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.At < CacheLifetime)
                        return cached.Names;
                }
            }
            var processes = Snapshot();
            if (processes.Count == 0) return Array.Empty<string>();
            var result = new List<string>();
            var visited = new HashSet<int>();
            var childPid = processId;
            var childCreation = processCreation;
            for (var depth = 0; depth < 16; depth++)
            {
                if (!processes.TryGetValue(childPid, out var child)) break;
                var parentPid = child.ParentPid;
                if (parentPid <= 0 || parentPid == childPid) break;
                if (!processes.TryGetValue(parentPid, out var parent)) break;
                if (!visited.Add(parentPid)) break;
                var parentCreation = GetCreationTimeUtc(parentPid);
                // A newer "parent" means the PID was reused after the real parent exited.
                if (childCreation is not null && parentCreation is not null && parentCreation > childCreation) break;
                if (!string.IsNullOrWhiteSpace(parent.Name)) result.Add(parent.Name);
                childPid = parentPid;
                childCreation = parentCreation;
            }
            var names = result.ToArray();
            if (processCreation is not null && names.Length > 0)
            {
                lock (CacheSync)
                {
                    if (Cache.Count >= 256)
                    {
                        foreach (var stale in Cache.Where(p => DateTime.UtcNow - p.Value.At >= CacheLifetime).Select(p => p.Key).ToList())
                            Cache.Remove(stale);
                        if (Cache.Count >= 256) Cache.Clear();
                    }
                    Cache[cacheKey] = new CachedChain(DateTime.UtcNow, names);
                }
            }
            return names;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static Dictionary<int, ProcessEntry> Snapshot()
    {
        var map = new Dictionary<int, ProcessEntry>();
        var snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snapshot == InvalidHandleValue || snapshot == IntPtr.Zero) return map;
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (!Process32First(snapshot, ref entry)) return map;
            do
            {
                map[(int)entry.th32ProcessID] = new ProcessEntry(
                    (int)entry.th32ParentProcessID, entry.szExeFile ?? "");
            } while (Process32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return map;
    }

    private static DateTime? GetCreationTimeUtc(int processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            if (!GetProcessTimes(handle, out var creation, out _, out _, out _)) return null;
            return DateTime.FromFileTimeUtc(creation);
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private sealed record ProcessEntry(int ParentPid, string Name);
    private sealed record CachedChain(DateTime At, string[] Names);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime,
        out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
