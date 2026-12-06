namespace BabilDoc.Core.Native;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Provides Win32 and COM interop for window style management, taskbar hiding, and EcoQoS control.
/// </summary>
public static class WindowInterop
{
    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_APPWINDOW = 0x00040000L;

    public const uint NORMAL_PRIORITY_CLASS = 0x00000020;
    public const int ProcessPowerThrottling = 4;
    public const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    public const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;

    /// <summary>
    /// Process power throttling state structure for SetProcessInformation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    /// <summary>
    /// Windows Shell taskbar list interface for managing taskbar buttons.
    /// </summary>
    [ComImport]
    [Guid("56FDF342-FD6D-11D0-958A-006097C9A090")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ITaskbarList
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hWnd);
        [PreserveSig] int DeleteTab(IntPtr hWnd);
        [PreserveSig] int ActivateTab(IntPtr hWnd);
        [PreserveSig] int SetActiveAlt(IntPtr hWnd);
    }

    /// <summary>
    /// TaskbarList COM coclass implementation.
    /// </summary>
    [ComImport]
    [Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    public class TaskbarList { }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessInformation(
        IntPtr hProcess,
        int ProcessInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE ProcessInformation,
        uint ProcessInformationSize);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    /// <summary>
    /// Architecture-aware GetWindowLongPtr wrapper supporting 32-bit and 64-bit runtimes.
    /// </summary>
    public static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
    {
        return IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : (IntPtr)GetWindowLong32(hWnd, nIndex);
    }

    /// <summary>
    /// Architecture-aware SetWindowLongPtr wrapper supporting 32-bit and 64-bit runtimes.
    /// </summary>
    public static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
    {
        return IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : (IntPtr)SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32());
    }

    /// <summary>
    /// Disables EcoQoS efficiency throttling on background daemon processes to prevent CPU clock depression.
    /// </summary>
    public static bool DisableProcessEcoQoS(IntPtr processHandle)
    {
        if (!OperatingSystem.IsWindows() || processHandle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            SetPriorityClass(processHandle, NORMAL_PRIORITY_CLASS);
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = 0
            };
            return SetProcessInformation(processHandle, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch (Win32Exception ex)
        {
            Debug.WriteLine($"Failed to set EcoQoS: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Unexpected error in DisableProcessEcoQoS: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Applies WS_EX_TOOLWINDOW style and deletes taskbar tab for offscreen browser windows.
    /// </summary>
    public static bool HideWindowFromTaskbar(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            return false;
        }

        try
        {
            long currentStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            long newStyle = (currentStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
            if (newStyle != currentStyle)
            {
                SetWindowLongPtr(hwnd, GWL_EXSTYLE, (IntPtr)newStyle);
            }

            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

            try
            {
                var taskbarList = (ITaskbarList)new TaskbarList();
                taskbarList.HrInit();
                taskbarList.DeleteTab(hwnd);
                Marshal.ReleaseComObject(taskbarList);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to invoke ITaskbarList::DeleteTab: {ex.Message}");
            }

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to hide window from taskbar: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Finds all top-level window handles associated with a given process ID.
    /// </summary>
    public static IReadOnlyList<IntPtr> FindProcessWindows(int targetPid)
    {
        var result = new List<IntPtr>();
        if (!OperatingSystem.IsWindows() || targetPid <= 0)
        {
            return result;
        }

        var pids = new HashSet<uint> { (uint)targetPid };

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindow(hwnd) || GetParent(hwnd) != IntPtr.Zero)
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pids.Contains(pid))
            {
                result.Add(hwnd);
            }
            return true;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>
    /// Asynchronous daemon watcher that continuously hides windows as Chrome creates them.
    /// </summary>
    public static async Task ApplyDaemonWatcherAsync(int targetPid, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || targetPid <= 0)
        {
            return;
        }

        int lastCount = 0;
        int stableTicks = 0;

        for (int i = 0; i < 30; i++)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var hwnds = FindProcessWindows(targetPid);
            if (hwnds.Count > 0)
            {
                foreach (var hwnd in hwnds)
                {
                    HideWindowFromTaskbar(hwnd);
                }

                if (hwnds.Count == lastCount)
                {
                    stableTicks++;
                    if (stableTicks >= 4)
                    {
                        break;
                    }
                }
                else
                {
                    lastCount = hwnds.Count;
                    stableTicks = 0;
                }
            }

            try
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
