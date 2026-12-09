using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CS2Sync.App;

/// <summary>
/// 同步进行中请求 Windows 暂缓关机/注销:登记原因后,关机界面会显示"天际存档箱正在同步…",
/// 避免退出游戏后顺手关机把刚开始的同步打断(数据不会坏,但这一轮白做,下次开机才补上)。
/// </summary>
static class ShutdownGuard
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string pwszReason);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);

    public static void Block(Window window, string reason)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        ShutdownBlockReasonCreate(hwnd, reason);
    }

    public static void Release(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero) ShutdownBlockReasonDestroy(hwnd);
    }
}
