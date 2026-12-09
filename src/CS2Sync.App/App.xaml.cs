using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

using static CS2Sync.App.Loc;

namespace CS2Sync.App;

public partial class App : Application
{
    const string InstanceMutex = @"Local\CS2CloudSync.Instance";
    const string ShowEvent = @"Local\CS2CloudSync.Show";
    const string QuitEvent = @"Local\CS2CloudSync.Quit";

    /// <summary>每次构建都不同(模块 MVID),用来判断正在运行的实例是不是同一个版本。</summary>
    public static string BuildId { get; } = typeof(App).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];

    /// <summary>如 "0.1.0 · bb66f9c":版本号加提交号,便于确认跑的是哪个构建。</summary>
    public static string DisplayVersion
    {
        get
        {
            var info = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            var parts = info.Split('+');
            return parts.Length > 1 && parts[1].Length >= 7 ? $"{parts[0]} · {parts[1][..7]}" : parts[0];
        }
    }

    static string InstanceFile => Path.Combine(CS2Sync.Core.AppPaths.Root, "instance.json");

    sealed record InstanceInfo(int Pid, string Build, string Path);

    /// <summary>`--screenshot &lt;dir&gt;`:CI 用来渲染界面截图后自动退出。</summary>
    public static string? ScreenshotDir { get; private set; }
    /// <summary>`--minimized`:开机自启时直接缩在托盘。</summary>
    public static bool StartMinimized { get; private set; }
    /// <summary>`--steam-launch %command%`:作为 Steam 启动项接管游戏启动,前后各同步一次。</summary>
    public static string[]? SteamLaunch { get; private set; }

    /// <summary>`--update-from &lt;pid&gt;`:由旧版本自动更新启动;启动成功后通知旧进程,否则旧进程会回滚。</summary>
    public static int? UpdateFromPid { get; private set; }

    static Mutex? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        var args = e.Args;
        var i = Array.IndexOf(args, "--screenshot");
        if (i >= 0 && i + 1 < args.Length) ScreenshotDir = Path.GetFullPath(args[i + 1]);
        StartMinimized = args.Contains("--minimized");
        var s = Array.IndexOf(args, "--steam-launch");
        if (s >= 0 && s + 1 < args.Length) SteamLaunch = args[(s + 1)..];
        var u = Array.IndexOf(args, Updater.UpdateFromArg);
        if (u >= 0 && u + 1 < args.Length && int.TryParse(args[u + 1], out var pid)) UpdateFromPid = pid;

        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => WriteCrash(ev.ExceptionObject?.ToString() ?? "unknown");
        base.OnStartup(e);
        // 旧版本还在等本进程报告启动成功,失败时要靠 .old 回滚,这时不能删
        if (UpdateFromPid == null) Updater.CleanupOldBinary();

        EventWaitHandle? showSignal = null;
        // Steam 启动项实例与 CI 截图实例不受单实例限制(二者与托盘实例通过同步锁串行)
        if (ScreenshotDir == null && SteamLaunch == null)
        {
            _instance = new Mutex(true, InstanceMutex, out var createdNew);
            if (!createdNew && !TakeOverOlderBuild())
            {
                // 同一个构建已在运行(多半缩在托盘里):把它的窗口叫出来即可
                try { EventWaitHandle.OpenExisting(ShowEvent).Set(); }
                catch (WaitHandleCannotBeOpenedException) { }
                Shutdown();
                return;
            }
            showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent);
            WriteInstanceInfo();
        }

        Loc.English = new CS2Sync.Core.Config.ConfigStore(CS2Sync.Core.AppPaths.ConfigFile, Dpapi.Protect, Dpapi.Unprotect).Load().Language == "en";
        var window = new MainWindow();
        MainWindow = window;
        if (showSignal != null)
        {
            new Thread(() =>
            {
                while (showSignal.WaitOne()) window.Dispatcher.BeginInvoke(window.ShowFromTray);
            }) { IsBackground = true, Name = "show-signal" }.Start();
            // 新版本启动时会发这个信号:本实例退出,让新版本接管
            var quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEvent);
            new Thread(() =>
            {
                if (quit.WaitOne()) window.Dispatcher.BeginInvoke(window.ExitForNewerBuild);
            }) { IsBackground = true, Name = "quit-signal" }.Start();
        }
        if (StartMinimized && ScreenshotDir == null) window.StartInTray();
        else window.Show();
    }

    /// <summary>
    /// 已有实例在运行、但它是另一个构建(用户换了新 exe):通知它退出,等它释放单实例锁后由本进程接管。
    /// 返回 false 表示应当让位给已运行的实例。
    /// </summary>
    static bool TakeOverOlderBuild()
    {
        InstanceInfo? running = null;
        try
        {
            if (File.Exists(InstanceFile)) running = JsonSerializer.Deserialize<InstanceInfo>(File.ReadAllText(InstanceFile));
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        if (running?.Build == BuildId) return false;
        try { EventWaitHandle.OpenExisting(QuitEvent).Set(); }
        catch (WaitHandleCannotBeOpenedException) { return false; } // 很旧的版本不认识退出信号
        try
        {
            return _instance!.WaitOne(TimeSpan.FromSeconds(20));
        }
        catch (AbandonedMutexException)
        {
            return true; // 旧进程没正常释放就退出了,锁已归本进程
        }
    }

    static void WriteInstanceInfo()
    {
        try
        {
            Directory.CreateDirectory(CS2Sync.Core.AppPaths.Root);
            File.WriteAllText(InstanceFile, JsonSerializer.Serialize(new InstanceInfo(Environment.ProcessId, BuildId, Environment.ProcessPath ?? "")));
        }
        catch (IOException) { }
    }

    /// <summary>自动更新重启前释放单实例锁,否则新进程会以为已有实例在运行而直接退出。</summary>
    public static void ReleaseInstance()
    {
        _instance?.ReleaseMutex();
        _instance?.Dispose();
        _instance = null;
    }

    /// <summary>自动更新回滚后:新版本已被结束,重新拿回单实例锁,本进程继续作为常驻实例。</summary>
    public static void ReacquireInstance()
    {
        if (_instance != null) return;
        var mutex = new Mutex(true, InstanceMutex, out var created);
        if (!created)
        {
            mutex.Dispose(); // 新版本没能结束掉,锁归它;本进程不持有,之后也就不去释放
            return;
        }
        _instance = mutex;
        WriteInstanceInfo();
    }

    void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (ScreenshotDir != null)
        {
            WriteCrash(e.Exception.ToString());
            Shutdown(1);
            return;
        }
        MessageBox.Show(e.Exception.ToString(), L("未处理的错误"), MessageBoxButton.OK, MessageBoxImage.Error);
    }

    static void WriteCrash(string text)
    {
        var dir = ScreenshotDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2CloudSync");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "crash.txt"), text);
    }
}
