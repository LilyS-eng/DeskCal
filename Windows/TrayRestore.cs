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
        private readonly StreamWriter log;
        public string LogPath { get; }
        private bool reportedWriteFailure;

        public TrayRestore()
        {
            sampler.Tick += (_, __) => Sample();
            string name = $"tray-validation-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{ownPid}.log";
            var failures = new StringBuilder();
            foreach (string folder in new[] {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskCal"),
                Path.Combine(Path.GetTempPath(), "DeskCal")
            }) {
                StreamWriter candidate = null;
                try {
                    Directory.CreateDirectory(folder);
                    string path = Path.Combine(folder, name);
                    candidate = new StreamWriter(path) { AutoFlush = true };
                    candidate.WriteLine($"{DateTimeOffset.Now:O} startup build=cold-start-reveal path={path}");
                    candidate.Write(failures.ToString());
                    log = candidate;
                    LogPath = path;
                    return;
                } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
                    try { candidate?.Dispose(); } catch (IOException) { }
                    failures.AppendLine(folder + "  " + e.Message);
                }
            }
            System.Windows.MessageBox.Show("无法创建验证日志：" + Environment.NewLine + failures);
        }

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
            Write($"click raw={raw.ToInt64():X} sampled={sampled.ToInt64():X} target={target.ToInt64():X}");
        }

        public void BeginColdStart(string cloak)
        {
            var foreground = GetForegroundWindow();
            target = ExternalApp(foreground, out targetPid) ? foreground : IntPtr.Zero;
            Write($"cold begin {cloak} foreground={foreground.ToInt64():X} handoffTarget={target.ToInt64():X}");
        }

        public void Complete(Window window, Action present, bool coldStart = false)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            bool activated = window.Activate();
            if (coldStart)
                Write($"cold Activate accepted={activated} foregroundMatches={GetForegroundWindow()==hwnd}");
            if (!activated || GetForegroundWindow() != hwnd) {
                if (coldStart) {
                    Write("cold probe skipped: activation unavailable before reveal");
                    present();
                    target = IntPtr.Zero;
                    return;
                }
                Write("cloaked activation unavailable; using validated post-reveal path");
                present();
                present = null;
                if (!window.Activate() || GetForegroundWindow() != hwnd) { Write("activation failed"); return; }
            }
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
                if (coldStart)
                    Write($"cold before reveal baseline={width}x{height} stepped={stepped} restored={restored} foregroundMatches={GetForegroundWindow()==hwnd}");
                // Keep foreground ownership through presentation, then hand it back.
                present?.Invoke();
                if (GetForegroundWindow() == hwnd && ExternalApp(target, out var pid) && pid == targetPid)
                    handed = SetForegroundWindow(target);
                Write($"baseline={width}x{height} stepped={stepped} restored={restored} handoff={handed} foreground={GetForegroundWindow().ToInt64():X}");
                target = IntPtr.Zero;
            }
        }

        private static bool HasSize(IntPtr hwnd, int width, int height) =>
            GetWindowRect(hwnd, out var r) && r.Right-r.Left == width && r.Bottom-r.Top == height;

        public void Write(string message)
        {
            try { log?.WriteLine($"{DateTimeOffset.Now:O} {message}"); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
                if (reportedWriteFailure) return;
                reportedWriteFailure = true;
                System.Windows.MessageBox.Show("验证日志写入失败：" + LogPath + Environment.NewLine + e.Message);
            }
        }

        public void Dispose() { sampler.Dispose(); log?.Dispose(); }
    }
}
