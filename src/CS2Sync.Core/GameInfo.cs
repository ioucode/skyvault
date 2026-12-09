using System.Diagnostics;

namespace CS2Sync.Core;

public static class GameInfo
{
    public const string SteamAppId = "949230";
    public static readonly string[] ProcessNames = ["Cities2"];

    public static string DefaultUserDataPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "AppData", "LocalLow", "Colossal Order", "Cities Skylines II");

    /// <summary>正在运行的游戏进程:进程号与启动时间(读不到启动时间时为 null,例如游戏以管理员身份运行)。</summary>
    public sealed record RunningGame(int Pid, DateTime? StartUtc);

    public static RunningGame? Find()
    {
        foreach (var name in ProcessNames)
        {
            var procs = Process.GetProcessesByName(name);
            try
            {
                var p = procs.OrderBy(x => x.Id).FirstOrDefault();
                if (p == null) continue;
                DateTime? start = null;
                try { start = p.StartTime.ToUniversalTime(); }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
                return new RunningGame(p.Id, start);
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        return null;
    }

    public static bool IsRunning()
    {
        foreach (var name in ProcessNames)
        {
            var procs = Process.GetProcessesByName(name);
            var any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            if (any) return true;
        }
        return false;
    }
}

public static class AppPaths
{
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2CloudSync");
    public static string ConfigFile => Path.Combine(Root, "config.json");
    public static string LogFile => Path.Combine(Root, "sync.log");
}
