using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace CS2Sync.App;

/// <summary>
/// 窗口藏进托盘、或后台同步结束后调用:整理托管堆把空闲内存还给系统,再让系统换出不再使用的工作集。
/// 程序大部分时间只在托盘里等游戏退出,没必要一直占着界面渲染和上次同步留下的内存。
/// </summary>
static class MemoryTrim
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);

    public static void Trim()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        using var self = Process.GetCurrentProcess();
        SetProcessWorkingSetSize(self.Handle, -1, -1);
    }

    public static string Report()
    {
        using var p = Process.GetCurrentProcess();
        return $"workingSet={p.WorkingSet64 >> 20}MB private={p.PrivateMemorySize64 >> 20}MB managedHeap={GC.GetTotalMemory(false) >> 20}MB";
    }
}
