using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Forms;

namespace DeskCal
{
    // Used only while tray-hidden and during a left-click reveal.
    internal sealed class TrayRestore : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }
        [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] private static extern IntPtr GetShellWindow();
        [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
        [DllImport("user32")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr hwnd);

        private readonly Timer sampler = new Timer { Interval = 50 };
        private readonly uint ownPid = (uint)Process.GetCurrentProcess().Id;
        private IntPtr sampled, target;
        private uint sampledPid, targetPid;
        private readonly string log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskCal", $"tray-validation-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");

        public TrayRestore() { sampler.Tick += (_, __) => Sample(); }

        private bool ExternalApp(IntPtr hwnd, out uint pid)
        {
            if (GetWindowThreadProcessId(hwnd, out pid) == 0 || pid == ownPid || hwnd == GetShellWindow()) return false;
            var name = new StringBuilder(256);
            if (GetClassName(hwnd, name, name.Capacity) == 0) return false;
            switch (name.ToString()) {
                case "Shell_TrayWnd": case "Shell_SecondaryTrayWnd": case "NotifyIconOverflowWindow":
                case "TopLevelWindowForOverflowXamlIsland": case "Progman": case "WorkerW": return false;
                default: return true;
            }
        }

        private void Sample()
        {
            var hwnd = GetForegroundWindow();
            if (ExternalApp(hwnd, out var pid)) { sampled = hwnd; sampledPid = pid; }
        }

        public void Watch()
        {
            sampled = IntPtr.Zero;
            Sample();
            sampler.Start();
        }

        public void Prepare(bool leftClick)
        {
            sampler.Stop();
            target = IntPtr.Zero;
            if (!leftClick) return;
            var raw = GetForegroundWindow();
            if (ExternalApp(raw, out targetPid)) target = raw;
            else if (ExternalApp(sampled, out targetPid) && sampledPid == targetPid) target = sampled;
            Write($"click raw={raw:X} sampled={sampled:X} target={target:X}");
        }

        public void Complete(Window window)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            bool activated = window.Activate();
            if (!activated || GetForegroundWindow() != hwnd) { Write("activation failed"); return; }
            bool stepped = false, restored = false, handed = false;
            int width = 0, height = 0;
            try {
                if (GetWindowRect(hwnd, out var rect)) {
                    width = rect.Right - rect.Left;
                    height = rect.Bottom - rect.Top;
                    const uint keepPositionOrderAndActivation = 0x16;
                    if (SetWindowPos(hwnd, IntPtr.Zero, 0, 0, width, height+1, keepPositionOrderAndActivation)) {
                        stepped = HasSize(hwnd, width, height+1);
                        restored = SetWindowPos(hwnd, IntPtr.Zero, 0, 0, width, height, keepPositionOrderAndActivation)
                            && HasSize(hwnd, width, height);
                    }
                }
            } finally {
                if (GetForegroundWindow() == hwnd && ExternalApp(target, out var pid) && pid == targetPid)
                    handed = SetForegroundWindow(target);
                Write($"baseline={width}x{height} stepped={stepped} restored={restored} handoff={handed} foreground={GetForegroundWindow():X}");
                target = IntPtr.Zero;
            }
        }

        private static bool HasSize(IntPtr hwnd, int width, int height) =>
            GetWindowRect(hwnd, out var r) && r.Right-r.Left == width && r.Bottom-r.Top == height;

        private void Write(string message)
        {
            try { File.AppendAllText(log, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose() { sampler.Dispose(); }
    }
}
