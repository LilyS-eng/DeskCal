using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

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
        private const string Keys = "89RTB";
        private readonly Window window;
        private readonly HwndSource source;
        private readonly StreamWriter log;
        private readonly bool[] registered = new bool[Keys.Length];
        private readonly Action<bool> show;
        private Rect? original;
        private int trial;
        public TrayRecoveryProbe(Window window, string dir, Action<bool> show)
        {
            this.window = window;
            this.show = show;
            source = (HwndSource)PresentationSource.FromVisual(window);
            Directory.CreateDirectory(dir);
            log = new StreamWriter(Path.Combine(dir, $"tray-recovery-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Process.GetCurrentProcess().Id}.log")) { AutoFlush = true };
            source.AddHook(Hook);
            for(int i=0;i<Keys.Length;i++) {
                registered[i]=RegisterHotKey(source.Handle, FirstId+i, i<2 ? 0x4003u : 0x4007u, Keys[i]);
                int error=registered[i]?0:Marshal.GetLastWin32Error();
                Record($"hotkey {Keys[i]}={registered[i]} error={error}");
            }
        }
        public void Begin(string mode) { trial++; Record("before Show mode="+mode); }
        public bool IsForeground => GetForegroundWindow()==source.Handle && window.IsActive;
        public void Record(string stage)
        {
            IntPtr fg=GetForegroundWindow();
            var gui=new GuiInfo { Size=Marshal.SizeOf(typeof(GuiInfo)) };
            bool got=GetGUIThreadInfo(0,ref gui);
            GetWindowRect(source.Handle,out var r);
            GetClientRect(source.Handle,out var c);
            log.WriteLine($"{DateTimeOffset.Now:O} trial={trial} {stage} hwnd={source.Handle.ToInt64():X} fg={fg.ToInt64():X} focus={(got?gui.Focus:IntPtr.Zero).ToInt64():X} matches={fg==source.Handle} active={window.IsActive} xy={r.Left},{r.Top} outer={r.Right-r.Left}x{r.Bottom-r.Top} client={c.Right}x{c.Bottom}");
        }
        private IntPtr Hook(IntPtr h,int msg,IntPtr w,IntPtr l,ref bool handled)
        {
            if(msg==5 || msg==6 || msg==0x1c) Record($"msg=0x{msg:X} w={w.ToInt64():X}");
            if(msg==0x312 && w.ToInt64()>=FirstId && w.ToInt64()<FirstId+Keys.Length) {
                char key=Keys[w.ToInt32()-FirstId];
                if(key=='R') Restore();
                else if(key=='T' || key=='B') show(key=='B');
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
        public void Step(bool passive)
        {
            if(original.HasValue || !window.IsVisible || (passive ? window.IsActive || GetForegroundWindow()==source.Handle : !IsForeground) ||
               !GetWindowRect(source.Handle,out var rect)) { Record("+1 skipped"); return; }
            int w=rect.Right-rect.Left, h=rect.Bottom-rect.Top;
            if(Size(w,h+1,"+1") && GetWindowRect(source.Handle,out var now) &&
               now.Bottom-now.Top==h+1 && now.Right-now.Left==w) original=rect;
        }
        public void Restore()
        {
            if(!original.HasValue) { Record("restore skipped: no held step"); return; }
            var r=original.Value;
            int w=r.Right-r.Left, h=r.Bottom-r.Top;
            if(!GetWindowRect(source.Handle,out var now) || now.Right-now.Left!=w || now.Bottom-now.Top!=h+1) {
                original=null; Record("restore skipped: geometry changed"); return;
            }
            if(Size(w,h,"restore original")) original=null;
        }
        public void BeforeHide() { if(original.HasValue) Restore(); }
        public void Dispose()
        {
            source.RemoveHook(Hook);
            for(int i=0;i<Keys.Length;i++) if(registered[i]) UnregisterHotKey(source.Handle,FirstId+i);
            log.Dispose();
        }
    }
}
