using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DeskCal
{
    // All DWM calls affect drawing only. The WebView2 child owns its native input surface.
    internal sealed class WindowAppearance
    {
        private const int ExtendedStyle = -20, ToolWindow = 0x80;
        private const int DesktopAcrylic = 3, NoBackdrop = 1;
        private const int Cloak = 13, DarkMode = 20, CornerPreference = 33, SystemBackdrop = 38;
        private readonly Window window;
        private readonly HwndSource source;
        private bool? glass;
        private bool? darkInk;
        public bool AcrylicActive { get; private set; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Margins { public int Left, Right, Top, Bottom; }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

        private readonly AcrylicTrace trace;

        public WindowAppearance(Window window, AcrylicTrace trace)
        {
            this.trace = trace;
            this.window = window;
            source = (HwndSource)PresentationSource.FromVisual(window);
            IntPtr hwnd = source.Handle;
            // Limit the change to shell switcher visibility on the top-level HWND.
            MarkToolWindow(hwnd);
            int rounded = 2; // DWMWCP_ROUND
            Set(CornerPreference, ref rounded);
            Conceal();
            Apply(true, false);
        }

        private int Set(int attr, ref int value)
        {
            int hr = DwmSetWindowAttribute(source.Handle, attr, ref value, sizeof(int));
            trace.Record($"DwmSet attr={attr} requested={value} hr={hr:X8}");
            return hr;
        }

        private int Extend(ref Margins margins)
        {
            int hr = DwmExtendFrameIntoClientArea(source.Handle, ref margins);
            trace.Record($"DwmExtend requested={margins.Left},{margins.Right},{margins.Top},{margins.Bottom} hr={hr:X8}");
            return hr;
        }

        public static void MarkToolWindow(IntPtr hwnd)
        {
            SetWindowLong(hwnd, ExtendedStyle, GetWindowLong(hwnd, ExtendedStyle) | ToolWindow);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
        private int sizeSequence;

        private bool awaitingRender;

        public void ProbeSize(char key)
        {
            var hwnd = source.Handle;
            if (awaitingRender) { trace.Record($"pixel probe {key} skipped: N in progress"); return; }
            string label = $"pixel probe {++sizeSequence} {key}";
            if (!GetWindowRect(hwnd, out var rect)) {
                int error = Marshal.GetLastWin32Error();
                trace.Record($"{label} aborted GetWindowRect error={error}");
                return;
            }
            int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
            int firstHeight = height + (key == 'J' ? 0 : 1);
            // NOMOVE | NOZORDER | NOACTIVATE. Both calls carry an explicit size.
            const uint flags = 0x0002 | 0x0004 | 0x0010;
            trace.Record($"{label} begin outerPx={width}x{height} firstHeight={firstHeight}");
            bool first = SetWindowPos(hwnd, IntPtr.Zero, 0, 0, width, firstHeight, flags);
            int firstError = first ? 0 : Marshal.GetLastWin32Error();
            if (key == 'L' || key == 'N') {
                trace.Record($"{label} first={first}/{firstError}");
                if (!first || !GetWindowRect(hwnd, out var intermediate) ||
                    intermediate.Bottom - intermediate.Top != firstHeight ||
                    intermediate.Right - intermediate.Left != width) {
                    trace.Record($"{label} aborted: intermediate size not reached");
                    return;
                }
                if (key == 'L') {
                    trace.Record($"{label} end held");
                    return;
                }

                awaitingRender = true;
                int sequence = sizeSequence;
                void Cancel(object sender, DependencyPropertyChangedEventArgs args) {
                    if (!window.IsVisible && awaitingRender) {
                        awaitingRender = false;
                        CompositionTarget.Rendering -= Frame;
                        window.IsVisibleChanged -= Cancel;
                        trace.Record($"{label} aborted: visibility changed");
                    }
                }
                void Frame(object sender, EventArgs args) {
                    CompositionTarget.Rendering -= Frame;
                    trace.Record($"{label} WPF Rendering time={((RenderingEventArgs)args).RenderingTime}");
                    window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() => {
                            if (!awaitingRender || sequence != sizeSequence || window.Dispatcher.HasShutdownStarted) return;
                            window.IsVisibleChanged -= Cancel;
                            awaitingRender = false;
                            if (!window.IsVisible || source.Handle != hwnd || !GetWindowRect(hwnd, out var now) ||
                                !now.Equals(intermediate)) {
                                trace.Record($"{label} aborted: HWND or geometry changed");
                                return;
                            }
                            trace.Record($"{label} post-render dispatcher before restore");
                            bool ok = SetWindowPos(hwnd, IntPtr.Zero, 0, 0, width, height, flags);
                            int error = ok ? 0 : Marshal.GetLastWin32Error();
                            trace.Record($"{label} end restore={ok}/{error}");
                        }));
                }
                window.IsVisibleChanged += Cancel;
                CompositionTarget.Rendering += Frame;
                return;
            }
            // Deliberately no dispatch, layout, flush or frame wait between calls.
            bool restored = SetWindowPos(hwnd, IntPtr.Zero, 0, 0, width, height, flags);
            int restoreError = restored ? 0 : Marshal.GetLastWin32Error();
            trace.Record($"{label} returned first={first}/{firstError} restore={restored}/{restoreError}");
            window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle,
                new Action(() => trace.Record($"{label} end idle")));
        }

        public void Conceal()
        {
            int value = 1;
            Set(Cloak, ref value);
        }

        public void Flush() => trace.Record("DwmFlush hr=" + DwmFlush().ToString("X8"));

        public void Present(bool skipUncloak = false)
        {
            // WPF has submitted the staged layout. The HWND remains composed
            // while cloaked, so DWM can process it before making it visible.
            Flush();
            if (skipUncloak)
            {
                trace.Record("B skipped app uncloak");
                return;
            }
            Uncloak();
        }

        public void Uncloak()
        {
            int value = 0;
            Set(Cloak, ref value);
        }

        public void Apply(bool enableGlass, bool useDarkText)
        {
            trace.Record($"Apply glass={enableGlass} darkText={useDarkText} cached={glass == enableGlass && darkInk == useDarkText}");
            if (glass == enableGlass && darkInk == useDarkText) return;
            glass = enableGlass;
            darkInk = useDarkText;
            int dark = useDarkText ? 0 : 1;
            Set(DarkMode, ref dark);
            if (enableGlass)
            {
                source.CompositionTarget.BackgroundColor = Colors.Transparent;
                window.Background = Brushes.Transparent;
            }
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            int material = DesktopAcrylic;
            AcrylicActive = enableGlass && Extend(ref margins) == 0
                && Set(SystemBackdrop, ref material) == 0;
            if (!AcrylicActive)
            {
                material = NoBackdrop;
                Set(SystemBackdrop, ref material);
                margins = new Margins();
                Extend(ref margins);
            }

            var color = AcrylicActive ? Colors.Transparent :
                (useDarkText ? Color.FromRgb(200, 210, 217) : Color.FromRgb(56, 69, 86));
            if (source.CompositionTarget.BackgroundColor != color)
                source.CompositionTarget.BackgroundColor = color;
            if (!(window.Background is SolidColorBrush brush) || brush.Color != color)
                window.Background = new SolidColorBrush(color);
            trace.Record("Apply complete accepted=" + AcrylicActive);
        }
    }
}
