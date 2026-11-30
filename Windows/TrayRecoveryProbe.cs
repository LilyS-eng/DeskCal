using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

namespace DeskCal
{
    internal sealed class TrayRecoveryProbe : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct GuiInfo {
            public int Size, Flags;
            public IntPtr Active, Focus, Capture, Menu, Move, Caret;
            public Rect CaretRect;
        }
        [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
        [DllImport("user32")] private static extern bool GetWindowRect(IntPtr h, out Rect rect);
        [DllImport("user32")] private static extern bool GetClientRect(IntPtr h, out Rect rect);
        [DllImport("user32", SetLastError=true)] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int height, uint flags);
        [DllImport("user32", SetLastError=true)] private static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint key);
        [DllImport("user32")] private static extern bool UnregisterHotKey(IntPtr h, int id);
        private const int FirstId = 0x5340;
        private const string Keys = "89RTBAQX";
        private readonly Window window;
        private readonly HwndSource source;
        private readonly StreamWriter log;
        private readonly bool[] registered = new bool[Keys.Length];
        private readonly Action<char> show;
        private readonly Func<IntPtr> webHandle;
        private IntPtr previousForeground;
        private uint previousPid;
        [DllImport("user32")] private static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        private Rect? original;
        private Rect? startupRect;
        private static string Dimensions(Rect r) => $"{r.Right-r.Left}x{r.Bottom-r.Top}";
        private static string LogPath(StreamWriter writer) => ((FileStream)writer.BaseStream).Name;
        public static StreamWriter OpenLog()
        {
            string name = $"tray-recovery-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Process.GetCurrentProcess().Id}.log";
            var errors = new System.Collections.Generic.List<string>();
            foreach (string dir in new[] {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"logs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DeskCal-TrayPrototype","logs"),
                Path.Combine(Path.GetTempPath(),"DeskCal-TrayPrototype","logs") }) {
                try {
                    Directory.CreateDirectory(dir);
                    var writer = new StreamWriter(Path.Combine(dir,name)) { AutoFlush = true };
                    writer.WriteLine($"{DateTimeOffset.Now:O} startup prototype=tray-left-click path={LogPath(writer)}");
                    foreach (var error in errors) writer.WriteLine(error);
                    return writer;
                } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
                    errors.Add(dir+"  "+e.Message);
                }
            }
            throw new IOException("无法创建诊断日志：" + Environment.NewLine + string.Join(Environment.NewLine,errors));
        }
        public void ShowLog()
        {
            Process.Start("explorer.exe", "/select,\"" + LogPath(log) + "\"");
        }
        public void CaptureStartup()
        {
            if (!startupRect.HasValue && GetWindowRect(source.Handle,out var rect)) {
                startupRect=rect;
                Record("startup size saved="+Dimensions(rect));
            }
        }
        public void RestoreStartup()
        {
            if (chainRunning) return;
            if (!startupRect.HasValue || !window.IsVisible) return;
            var r=startupRect.Value;
            if (RestoreTarget(r,"startup size")) original=null;
        }
        private int trial;
        public TrayRecoveryProbe(Window window, StreamWriter writer, Func<IntPtr> webHandle, Action<char> show)
        {
            this.window = window;
            this.show = show;
            this.webHandle = webHandle;
            source = (HwndSource)PresentationSource.FromVisual(window);
            log = writer;
            foregroundSampler.Tick += (_, __) => SampleForeground();
            source.AddHook(Hook);
            for(int i=0;i<Keys.Length;i++) {
                registered[i]=RegisterHotKey(source.Handle, FirstId+i, i<2 ? 0x4003u : 0x4007u, Keys[i]);
                int error=registered[i]?0:Marshal.GetLastWin32Error();
                Record($"hotkey {Keys[i]}={registered[i]} chord=Ctrl+Alt+{(i<2 ? "" : "Shift+")}{Keys[i]} error={error}");
            }
        }
        [DllImport("user32", CharSet=CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder buffer, int count);
        [DllImport("user32")] private static extern IntPtr GetShellWindow();
        private readonly Forms.Timer foregroundSampler = new Forms.Timer { Interval = 50 };
        private IntPtr sampledWindow, sampledFocus;
        private uint sampledPid;

        private static string WindowClass(IntPtr hwnd)
        {
            var buffer = new System.Text.StringBuilder(256);
            GetClassName(hwnd,buffer,buffer.Capacity);
            return buffer.ToString();
        }

        private static bool IsTrayWindow(IntPtr hwnd, string name)
        {
            return hwnd == GetShellWindow() || name == "Shell_TrayWnd" || name == "Shell_SecondaryTrayWnd" ||
                name == "NotifyIconOverflowWindow" || name == "TopLevelWindowForOverflowXamlIsland" ||
                name == "Progman" || name == "WorkerW";
        }

        public void WatchHiddenForeground()
        {
            sampledWindow = sampledFocus = IntPtr.Zero;
            sampledPid = 0;
            SampleForeground();
            foregroundSampler.Start();
        }

        private void SampleForeground()
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || hwnd == source.Handle) return;
            uint thread = GetWindowThreadProcessId(hwnd,out uint pid);
            if (thread == 0 || pid == selfPid) return;
            string name = WindowClass(hwnd);
            if (IsTrayWindow(hwnd,name)) return;
            var gui = new GuiInfo { Size=Marshal.SizeOf(typeof(GuiInfo)) };
            if (!GetGUIThreadInfo(thread,ref gui) || gui.Active != hwnd || GetForegroundWindow()!=hwnd) return;
            if (hwnd == sampledWindow && gui.Focus == sampledFocus && pid == sampledPid) return;
            sampledWindow = hwnd;
            sampledFocus = gui.Focus;
            sampledPid = pid;
            Record($"preclick sample app={hwnd.ToInt64():X} child={gui.Focus.ToInt64():X} pid={pid} class={name}");
        }
        private readonly uint selfPid = (uint)Process.GetCurrentProcess().Id;

        public void Begin(char mode)
        {
            foregroundSampler.Stop();
            trial++;
            previousForeground = GetForegroundWindow();
            GetWindowThreadProcessId(previousForeground,out previousPid);
            if (mode == 'C') {
                var raw = previousForeground;
                string name = WindowClass(raw);
                string selection = "callback";
                if (raw == IntPtr.Zero || IsTrayWindow(raw,name) || previousPid == selfPid) {
                    bool valid = sampledWindow != IntPtr.Zero &&
                        GetWindowThreadProcessId(sampledWindow,out uint pid)!=0 && pid == sampledPid;
                    previousForeground = valid ? sampledWindow : IntPtr.Zero;
                    previousPid = valid ? sampledPid : 0;
                    selection = valid ? "sample" : "unavailable";
                }
                Record($"tray left click raw={raw.ToInt64():X} class={name} preClick={sampledWindow.ToInt64():X} preFocus={sampledFocus.ToInt64():X} selected={previousForeground.ToInt64():X} via={selection}");
            }
            Record("before Show mode="+mode);
        }
        public void ReturnForeground()
        {
            if (previousForeground==IntPtr.Zero || previousForeground==source.Handle || !IsForeground ||
                GetWindowThreadProcessId(previousForeground,out uint pid)==0 || pid!=previousPid) {
                Record("handoff skipped"); return;
            }
            bool accepted=SetForegroundWindow(previousForeground);
            Record($"handoff accepted={accepted} target={previousForeground.ToInt64():X}");
        }
        public bool IsForeground => GetForegroundWindow()==source.Handle && window.IsActive;
        public void Record(string stage)
        {
            IntPtr fg=GetForegroundWindow();
            var gui=new GuiInfo { Size=Marshal.SizeOf(typeof(GuiInfo)) };
            bool got=GetGUIThreadInfo(0,ref gui);
            GetWindowRect(source.Handle,out var r);
            GetClientRect(source.Handle,out var c);
            var browser = webHandle();
            bool webFocus = got && browser != IntPtr.Zero && (gui.Focus == browser || IsChild(browser,gui.Focus));
            log.WriteLine($"{DateTimeOffset.Now:O} trial={trial} {stage} hwnd={source.Handle.ToInt64():X} fg={fg.ToInt64():X} focus={(got?gui.Focus:IntPtr.Zero).ToInt64():X} webHost={browser.ToInt64():X} webFocus={webFocus} guiValid={got} matches={fg==source.Handle} active={window.IsActive} xy={r.Left},{r.Top} outer={r.Right-r.Left}x{r.Bottom-r.Top} client={c.Right}x{c.Bottom}");
        }
        private IntPtr Hook(IntPtr h,int msg,IntPtr w,IntPtr l,ref bool handled)
        {
            if(msg==5 || msg==6 || msg==0x1c) Record($"msg=0x{msg:X} w={w.ToInt64():X}");
            if(msg==0x312 && w.ToInt64()>=FirstId && w.ToInt64()<FirstId+Keys.Length) {
                char key=Keys[w.ToInt32()-FirstId];
                Record("hotkey received="+key);
                if (chainRunning && key != '8' && key != '9') Record("command ignored during chain");
                else if(key=='R') Restore();
                else if("TBAQX".IndexOf(key)>=0) show(key);
                else Record(key=='8'?"OBSERVED_GRAY":"OBSERVED_ACRYLIC_OK");
                handled=true;
            }
            return IntPtr.Zero;
        }
        private bool Size(int w,int h,string label)
        {
            bool ok=SetWindowPos(source.Handle,IntPtr.Zero,0,0,w,h,0x16);
            int error=ok?0:Marshal.GetLastWin32Error();
            Record($"{label} accepted={ok} error={error}");
            return ok;
        }
        public bool Step(bool passive)
        {
            if(original.HasValue || !window.IsVisible || (passive ? window.IsActive || GetForegroundWindow()==source.Handle : !IsForeground) ||
               !GetWindowRect(source.Handle,out var rect)) { Record("+1 skipped"); return false; }
            int w=rect.Right-rect.Left, h=rect.Bottom-rect.Top;
            original=rect;
            Record("trial baseline saved="+Dimensions(rect));
            if (!Size(w,h+1,"+1")) { original=null; return false; }
            bool held = GetWindowRect(source.Handle,out var now) && now.Right-now.Left==w && now.Bottom-now.Top==h+1;
            Record("+1 verified="+held+" actual="+Dimensions(now));
            return held;
        }
        private bool RestoreTarget(Rect target,string reason)
        {
            Record(reason+" target="+Dimensions(target));
            if (!Size(target.Right-target.Left,target.Bottom-target.Top,reason)) return false;
            bool ok=GetWindowRect(source.Handle,out var actual) && Dimensions(actual)==Dimensions(target);
            Record(reason+" verified="+ok+" actual="+Dimensions(actual));
            return ok;
        }
        public void Restore()
        {
            if (chainRunning) return;
            if(!original.HasValue) { Record("restore skipped: no held step"); return; }
            if(RestoreTarget(original.Value,"restore original")) original=null;
        }
        private int restoreDelay, handoffDelay, generation;
        private bool chainRunning;

        public void AddTimingMenus(Forms.ContextMenuStrip menu)
        {
            AddDelayMenu(menu, "X · +1 后多久还原", value => restoreDelay = value);
            AddDelayMenu(menu, "X · 还原后多久交还前台", value => handoffDelay = value);
        }

        private static void AddDelayMenu(Forms.ContextMenuStrip menu, string name, Action<int> select)
        {
            var group = new Forms.ToolStripMenuItem(name);
            foreach (int delay in new[] { 0, 16, 50, 100, 250 }) {
                var item = new Forms.ToolStripMenuItem(delay + " ms") { Checked = delay == 0 };
                item.Click += (_, __) => {
                    foreach (Forms.ToolStripMenuItem option in group.DropDownItems) option.Checked = option == item;
                    select(delay);
                };
                group.DropDownItems.Add(item);
            }
            menu.Items.Add(group);
        }

        public async void RunChain(bool trayClick = false)
        {
            int id = ++generation;
            int first = trayClick ? 0 : restoreDelay, second = trayClick ? 0 : handoffDelay;
            chainRunning = true;
            var clock = Stopwatch.StartNew();
            try {
                Record($"chain start restoreMs={first} handoffMs={second} target={previousForeground.ToInt64():X}");
                if (previousForeground == IntPtr.Zero || previousForeground == source.Handle || !IsForeground) {
                    Record("chain invalid: activation or external target missing");
                    return;
                }
                if (!Step(false)) { Record("chain invalid: step failed"); return; }
                double stepped = clock.Elapsed.TotalMilliseconds;
                if (first > 0) await Task.Delay(first);
                if (id != generation) return;
                if (!IsForeground || !original.HasValue || !GetWindowRect(source.Handle,out var now) ||
                    now.Right-now.Left != original.Value.Right-original.Value.Left ||
                    now.Bottom-now.Top != original.Value.Bottom-original.Value.Top+1) {
                    Record("chain invalid: focus or held size changed"); return;
                }
                double restoreStart = clock.Elapsed.TotalMilliseconds;
                if (!RestoreTarget(original.Value,"restore original")) { Record("chain invalid: restore failed"); return; }
                original = null;
                double restored = clock.Elapsed.TotalMilliseconds;
                if (second > 0) await Task.Delay(second);
                if (id != generation) return;
                double handoffStart = clock.Elapsed.TotalMilliseconds;
                ReturnForeground();
                Record($"chain end restoreWaitMs={restoreStart-stepped:F3} handoffWaitMs={handoffStart-restored:F3} totalMs={clock.Elapsed.TotalMilliseconds:F3} targetMatches={GetForegroundWindow()==previousForeground}");
            } finally {
                if (id == generation) chainRunning = false;
            }
        }

        private void CancelChain()
        {
            if (chainRunning) Record("chain cancelled");
            generation++;
            chainRunning = false;
        }

        public void BeforeHide()
        {
            CancelChain();
            if(!original.HasValue) return;
            var r=original.Value;
            if(GetWindowRect(source.Handle,out var now) && now.Right-now.Left==r.Right-r.Left &&
                now.Bottom-now.Top==r.Bottom-r.Top+1) Restore();
            else { original=null; Record("before Hide: keeping user size"); }
        }
        public void Dispose()
        {
            CancelChain();
            foregroundSampler.Dispose();
            source.RemoveHook(Hook);
            for(int i=0;i<Keys.Length;i++) if(registered[i]) UnregisterHotKey(source.Handle,FirstId+i);
            Record("closed");
        }
    }
}
