namespace CS2Sync.Core.Sync;

/// <summary>
/// 跨进程同步锁:托盘常驻实例与 Steam 启动项实例可能同时触发同步,
/// 用一个独占打开的锁文件串行化,避免同时改写同步基线和游戏目录。
/// </summary>
public static class SyncLock
{
    public static async Task<IDisposable> AcquireAsync(string file, Action? onWaiting, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var warned = false;
        while (true)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException)
            {
                if (!warned)
                {
                    onWaiting?.Invoke();
                    warned = true;
                }
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }
}
