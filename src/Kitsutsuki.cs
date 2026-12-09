// Kitsutsuki.cs - tiny auto clicker / key repeater. (kitsutsuki = woodpecker)
//
// How it works
//   Start button  : arms the tool (standby). It never sends input by itself.
//   Trigger key   : while armed, drives the repeating.
//                     hold mode   - repeats only while the trigger is physically down
//                     toggle mode - each press switches repeating on / off
//   Fire key      : the key or mouse button that gets repeated.
//   Stop button   : disarms (also stops any repeating).
//   BackSpace+Esc : emergency stop - disarms from anywhere, whatever has focus.
//
// Design
//   One engine thread owns everything that matters: it samples the real key state
//   (GetAsyncKeyState) about once per millisecond and derives what to do from the
//   current LEVEL of the keys, not from key-down / key-up notifications. A lost
//   notification therefore cannot leave it stuck: in hold mode "repeating" is simply
//   "armed AND trigger down", re-evaluated every pass.
//   The UI only arms / disarms and edits settings.
//
//   Mouse presses are not sent while the cursor is over this window or while a number is
//   being dragged, so repeating never fights the button the user is holding on the UI.
//
// RawInput switch: ON sends keys as hardware scan codes (seen by games that read
//   RawInput / DirectInput); OFF sends virtual-key events. Mouse buttons are the same.
// Jitter: given in milliseconds. Each interval is base + u * jitter, u uniform in [-1,1],
//   so the average rate stays at the set CPS. Jitter is capped just below the base interval.
//
// UI: WPF built in code. Labels, values and one-verb buttons only - no explanatory text.
//   Number cells: drag sideways to scrub, wheel to step, click to type.
// Settings: %APPDATA%\Kitsutsuki\settings.ini
//   /config <file> uses another settings file, /theme dark|light overrides the system theme (both for tests).
// Build: build.bat (.NET Framework 4.x csc, C# 5).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Shapes = System.Windows.Shapes;

[assembly: System.Reflection.AssemblyTitle("Kitsutsuki")]
[assembly: System.Reflection.AssemblyProduct("Kitsutsuki")]
[assembly: System.Reflection.AssemblyVersion("1.0.1.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.1.0")]

namespace Kitsutsuki
{
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint type; public InputUnion u; }

        [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint type);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetKeyNameText(int lParam, StringBuilder sb, int n);
        [DllImport("user32.dll")] public static extern IntPtr GetMessageExtraInfo();
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint p);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint p);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();
        static readonly uint ownPid = GetCurrentProcessId();

        public const int VK_BACK = 0x08, VK_ESCAPE = 0x1B;

        public static bool CursorOverOwnWindow()
        {
            POINT p;
            if (!GetCursorPos(out p)) return false;
            IntPtr h = WindowFromPoint(p);
            if (h == IntPtr.Zero) return false;
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            return pid == ownPid;
        }

        public static bool IsDown(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }
    }

    static class KeyInfo
    {
        public static bool IsMouse(int vk) { return vk == 1 || vk == 2 || vk == 4 || vk == 5 || vk == 6; }

        public static string Name(int vk)
        {
            switch (vk)
            {
                case 1: return "左クリック";
                case 2: return "右クリック";
                case 4: return "ホイールクリック";
                case 5: return "マウス4";
                case 6: return "マウス5";
                case 0xA0: return "左Shift";
                case 0xA1: return "右Shift";
                case 0xA2: return "左Ctrl";
                case 0xA3: return "右Ctrl";
                case 0xA4: return "左Alt";
                case 0xA5: return "右Alt";
                case 0x20: return "Space";
            }
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
            uint sc = Native.MapVirtualKey((uint)vk, 4);
            if ((sc & 0xFF) != 0)
            {
                int lp = (int)((sc & 0xFF) << 16);
                if ((sc & 0xFF00) == 0xE000) lp |= 1 << 24;
                var sb = new StringBuilder(64);
                if (Native.GetKeyNameText(lp, sb, 64) > 0) return sb.ToString();
            }
            return "VK 0x" + vk.ToString("X2");
        }
    }

    static class Sender
    {
        static readonly int Size = Marshal.SizeOf(typeof(Native.INPUT));
        // Tag on every input we inject, so our own window can drop it (see Program.DropOwnInput).
        public static readonly IntPtr Marker = (IntPtr)0x52415044;

        public static void Send(int vk, bool down, bool scan)
        {
            var a = new Native.INPUT[1];
            if (KeyInfo.IsMouse(vk))
            {
                uint f = 0, data = 0;
                switch (vk)
                {
                    case 1: f = down ? 0x0002u : 0x0004u; break;
                    case 2: f = down ? 0x0008u : 0x0010u; break;
                    case 4: f = down ? 0x0020u : 0x0040u; break;
                    case 5: f = down ? 0x0080u : 0x0100u; data = 1; break;
                    case 6: f = down ? 0x0080u : 0x0100u; data = 2; break;
                }
                a[0].type = 0;
                a[0].u.mi.dwFlags = f;
                a[0].u.mi.mouseData = data;
                a[0].u.mi.dwExtraInfo = Marker;
            }
            else
            {
                uint sc = Native.MapVirtualKey((uint)vk, 4); // MAPVK_VK_TO_VSC_EX
                bool ext = (sc & 0xFF00) == 0xE000 || (sc & 0xFF00) == 0xE100;
                uint f = (down ? 0u : 0x0002u) | (ext ? 0x0001u : 0u);
                a[0].type = 1;
                if (scan && (sc & 0xFF) != 0)
                {
                    a[0].u.ki.wVk = 0;
                    a[0].u.ki.wScan = (ushort)(sc & 0xFF);
                    f |= 0x0008; // KEYEVENTF_SCANCODE
                }
                else
                {
                    a[0].u.ki.wVk = (ushort)vk;
                    a[0].u.ki.wScan = (ushort)(sc & 0xFF);
                }
                a[0].u.ki.dwFlags = f;
                a[0].u.ki.dwExtraInfo = Marker;
            }
            Native.SendInput(1, a, Size);
        }
    }

    class Settings
    {
        public volatile int Cps = 10;
        public volatile int JitterMs = 0;        // +/- ms around the base interval
        public volatile int FireKey = 1;       // left click
        public volatile int TriggerKey = 0x75; // F6
        public volatile bool Hold = false;
        public volatile bool RawInput = true;
        public int X, Y;
        public bool HasPosition;

        public static string PathOverride;

        // Largest jitter that still leaves every interval at least 1 ms long.
        public static int MaxJitter(int cps) { return Math.Max(0, 1000 / Math.Max(1, cps) - 1); }

        static string FilePath
        {
            get
            {
                if (!string.IsNullOrEmpty(PathOverride)) return PathOverride;
                return AppDataFile("Kitsutsuki");
            }
        }

        static string AppDataFile(string app)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), app, "settings.ini");
        }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                string file = FilePath;
                if (!File.Exists(file)) return s;
                bool x = false, y = false;
                foreach (var line in File.ReadAllLines(file))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                    int n;
                    if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) continue;
                    switch (k)
                    {
                        case "cps": s.Cps = Math.Max(1, Math.Min(500, n)); break;
                        case "jitter_ms": s.JitterMs = Math.Max(0, n); break;
                        case "fire": if (n > 0 && n < 255) s.FireKey = n; break;
                        case "trigger": if (n > 0 && n < 255) s.TriggerKey = n; break;
                        case "hold": s.Hold = n != 0; break;
                        case "rawinput": s.RawInput = n != 0; break;
                        case "x": s.X = n; x = true; break;
                        case "y": s.Y = n; y = true; break;
                    }
                }
                s.HasPosition = x && y;
                if (s.FireKey == s.TriggerKey) { s.FireKey = 1; s.TriggerKey = 0x75; }
                s.JitterMs = Math.Min(s.JitterMs, MaxJitter(s.Cps));
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                string text = string.Format(CultureInfo.InvariantCulture,
                    "cps={0}\r\njitter_ms={1}\r\nfire={2}\r\ntrigger={3}\r\nhold={4}\r\nrawinput={5}\r\n",
                    Cps, JitterMs, FireKey, TriggerKey, Hold ? 1 : 0, RawInput ? 1 : 0);
                if (HasPosition) text += string.Format(CultureInfo.InvariantCulture, "x={0}\r\ny={1}\r\n", X, Y);
                File.WriteAllText(FilePath, text);
            }
            catch { }
        }
    }

    enum RunState { Off = 0, Armed = 1, Firing = 2 }

    // The whole run logic. Nothing here depends on the UI thread or on window messages.
    class Engine
    {
        readonly Settings cfg;
        readonly Random rng = new Random();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread thread;
        volatile bool alive = true;
        volatile bool armed;
        volatile int generation;
        volatile int state;
        volatile bool emergency;

        public Action Changed; // raised on the engine thread whenever State changes

        public Engine(Settings cfg)
        {
            this.cfg = cfg;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.AboveNormal;
            thread.Start();
        }

        // Set by the UI while a mouse drag that began in our window is in progress.
        public volatile bool UiBusy;

        public RunState State { get { return (RunState)state; } }
        public bool Armed { get { return armed; } }
        // True once after an emergency stop (reading it clears it).
        public bool TakeEmergency() { if (!emergency) return false; emergency = false; return true; }

        public void Arm()
        {
            emergency = false;
            generation++;
            armed = true;
            wake.Set();
        }

        public void Disarm() { armed = false; }

        public void Shutdown()
        {
            alive = false;
            armed = false;
            wake.Set();
            thread.Join(500);
        }

        void SetState(RunState s)
        {
            if (state == (int)s) return;
            state = (int)s;
            var c = Changed;
            if (c != null) c();
        }

        // Length of the next interval in ms: base +/- jitter, uniform, never below 1 ms.
        double NextInterval()
        {
            double baseMs = 1000.0 / Math.Max(1, cfg.Cps);
            double jitter = Math.Min(cfg.JitterMs, Math.Max(0.0, baseMs - 1.0));
            if (jitter <= 0) return baseMs;
            return Math.Max(1.0, baseMs + (rng.NextDouble() * 2.0 - 1.0) * jitter);
        }

        void Run()
        {
            while (alive)
            {
                wake.WaitOne();
                while (alive && armed) Session();
            }
        }

        // One armed period: from Arm() until Disarm(), emergency stop or shutdown.
        void Session()
        {
            int gen = generation;
            int trig = cfg.TriggerKey;
            bool hold = cfg.Hold;
            // A trigger that is already down when we arm does nothing until it is released once.
            bool ignoreUntilUp = Native.IsDown(trig);
            bool prev = false, latched = false, firing = false;
            double next = 0;
            var sw = Stopwatch.StartNew();

            Native.timeBeginPeriod(1);
            SetState(RunState.Armed);
            try
            {
                while (alive && armed && generation == gen)
                {
                    if (Native.IsDown(Native.VK_BACK) && Native.IsDown(Native.VK_ESCAPE))
                    {
                        emergency = true;
                        armed = false;
                        break;
                    }

                    if (cfg.TriggerKey != trig || cfg.Hold != hold)
                    {
                        trig = cfg.TriggerKey;
                        hold = cfg.Hold;
                        ignoreUntilUp = Native.IsDown(trig);
                        prev = false;
                        latched = false;
                    }

                    bool down = Native.IsDown(trig);
                    if (ignoreUntilUp)
                    {
                        if (!down) ignoreUntilUp = false;
                        down = false;
                    }
                    if (!hold && down && !prev) latched = !latched;
                    prev = down;

                    bool want = hold ? down : latched;
                    double now = sw.Elapsed.TotalMilliseconds;
                    if (want != firing)
                    {
                        firing = want;
                        if (firing) next = now;
                        SetState(firing ? RunState.Firing : RunState.Armed);
                    }
                    if (!firing) { Thread.Sleep(1); continue; }

                    if (now < next)
                    {
                        if (next - now > 2.0) Thread.Sleep(1); else Thread.SpinWait(40);
                        continue;
                    }

                    int vk = cfg.FireKey;
                    bool scan = cfg.RawInput;
                    double interval = NextInterval();
                    // No mouse presses into our own window or during a drag that began there. A press
                    // we inject ends with a button-up, and the system then treats the button the user is
                    // physically holding as released: the drag loses the mouse and the next click lands
                    // on whatever is under the cursor.
                    if (KeyInfo.IsMouse(vk) && (UiBusy || Native.CursorOverOwnWindow()))
                    {
                        next += interval;
                        if (next < now - interval) next = now;
                        continue;
                    }
                    double press = Math.Max(1.0, Math.Min(interval * 0.4, 25.0));
                    Sender.Send(vk, true, scan);
                    try
                    {
                        double until = now + press;
                        while (true)
                        {
                            double rem = until - sw.Elapsed.TotalMilliseconds;
                            if (rem <= 0) break;
                            if (rem > 2.0) Thread.Sleep(1); else Thread.SpinWait(40);
                        }
                    }
                    finally { Sender.Send(vk, false, scan); } // a press is always released
                    next += interval;
                    now = sw.Elapsed.TotalMilliseconds;
                    if (next < now - interval) next = now; // fell far behind: resync, no burst
                }
            }
            finally
            {
                Native.timeEndPeriod(1);
                if (!armed || !alive) SetState(RunState.Off);
            }
        }
    }

    // ---------- look ----------

    class Palette
    {
        public Color Bg, Hover, Line, Text, Sub, Muted, Outline, PrimaryBg, PrimaryHover, PrimaryFg;

        static Color C(uint rgb) { return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb); }

        public static Palette Light()
        {
            return new Palette
            {
                Bg = C(0xffffff), Hover = C(0xf5f5f5), Line = C(0xe5e5e5), Text = C(0x171717), Sub = C(0x737373),
                Muted = C(0xa3a3a3), Outline = C(0xdddddd), PrimaryBg = C(0x171717), PrimaryHover = C(0x333333), PrimaryFg = C(0xffffff)
            };
        }

        public static Palette Dark()
        {
            return new Palette
            {
                Bg = C(0x171717), Hover = C(0x262626), Line = C(0x2e2e2e), Text = C(0xfafafa), Sub = C(0xa3a3a3),
                Muted = C(0x737373), Outline = C(0x404040), PrimaryBg = C(0xfafafa), PrimaryHover = C(0xd4d4d4), PrimaryFg = C(0x171717)
            };
        }

        public static bool SystemIsDark()
        {
            try
            {
                object v = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                return v is int && (int)v == 0;
            }
            catch { return false; }
        }
    }

    static class Ui
    {
        public static Palette P = Palette.Light();
        public static readonly FontFamily Font = new FontFamily("Inter, Noto Sans JP, Yu Gothic UI, Segoe UI");

        public static TextBlock Text(string s, double size, FontWeight weight, Color color)
        {
            return new TextBlock { Text = s, FontSize = size, FontWeight = weight, Foreground = new SolidColorBrush(color) };
        }

        // State changes are colour transitions only (150 ms).
        public static void Fade(SolidColorBrush brush, Color to)
        {
            var a = new ColorAnimation(to, TimeSpan.FromMilliseconds(150));
            a.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
            brush.BeginAnimation(SolidColorBrush.ColorProperty, a);
        }

        public static Shapes.Rectangle Rule(bool vertical)
        {
            var r = new Shapes.Rectangle { Fill = new SolidColorBrush(P.Line), SnapsToDevicePixels = true };
            if (vertical) r.Width = 1; else r.Height = 1;
            return r;
        }

        public static Shapes.Path Stroke(string data, double size, Color color, double thickness)
        {
            return new Shapes.Path
            {
                Data = Geometry.Parse(data), Width = size, Height = size, Stretch = Stretch.None,
                Stroke = new SolidColorBrush(color), StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
        }
    }

    // A label over a big number. Drag sideways to scrub, wheel to step, click to type.
    class NumberCell : Border
    {
        public static NumberCell Editing;

        readonly TextBlock value;
        readonly Run number;
        readonly TextBox edit;
        readonly SolidColorBrush bg;
        readonly int min, wheel;
        readonly double pxPerUnit;
        readonly double prefixWidth;
        int max;
        int val, startVal;
        bool pressed, dragging;
        Point start;
        public event Action<int> Changed;

        public NumberCell(string label, int min, int max, int wheel, double pxPerUnit, int initial)
            : this(label, min, max, wheel, pxPerUnit, initial, null, null) { }

        // prefix / suffix are small unit marks around the number (e.g. "±" and "ms").
        public NumberCell(string label, int min, int max, int wheel, double pxPerUnit, int initial, string prefix, string suffix)
        {
            this.min = min; this.max = max; this.wheel = wheel; this.pxPerUnit = pxPerUnit;
            var p = Ui.P;
            bg = new SolidColorBrush(p.Bg);
            Background = bg;
            Padding = new Thickness(12, 9, 12, 8);
            Cursor = Cursors.SizeWE;

            number = new Run { FontSize = 24, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(p.Text) };
            value = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
            if (prefix != null)
            {
                value.Inlines.Add(Unit(prefix));
                var probe = new TextBlock { FontFamily = Ui.Font };
                probe.Inlines.Add(Unit(prefix));
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                prefixWidth = probe.DesiredSize.Width;
            }
            value.Inlines.Add(number);
            if (suffix != null) value.Inlines.Add(Unit(" " + suffix));

            edit = new TextBox
            {
                FontFamily = Ui.Font, FontSize = 24, FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(p.Text), CaretBrush = new SolidColorBrush(p.Text),
                SelectionBrush = new SolidColorBrush(p.Muted),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                Margin = new Thickness(prefixWidth - 2, 0, 0, 0), MaxLength = 3,
                VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, ContextMenu = null
            };
            Typography.SetNumeralAlignment(edit, FontNumeralAlignment.Tabular);
            edit.PreviewTextInput += (s, e) => { foreach (char c in e.Text) if (!char.IsDigit(c)) e.Handled = true; };
            edit.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
                else if (e.Key == Key.Escape) { EndEdit(); e.Handled = true; }
                else if (e.Key == Key.Space) e.Handled = true;
            };
            edit.LostKeyboardFocus += (s, e) => Commit();
            DataObject.AddPastingHandler(edit, (s, e) => e.CancelCommand());

            var host = new Grid { Height = 30 };
            host.Children.Add(value);
            host.Children.Add(edit);
            var stack = new StackPanel();
            stack.Children.Add(Ui.Text(label, 11, FontWeights.Normal, p.Sub));
            stack.Children.Add(host);
            Child = stack;

            val = Math.Max(min, Math.Min(max, initial));
            number.Text = val.ToString(CultureInfo.InvariantCulture);
        }

        static Run Unit(string s)
        {
            return new Run(s) { FontSize = 12, FontWeight = FontWeights.Normal, Foreground = new SolidColorBrush(Ui.P.Muted) };
        }

        public int Value { get { return val; } }

        // Raised with true when a drag starts on any cell and false when it ends.
        public static Action<bool> Interacting;

        // Lowers the ceiling (and the value with it, if needed).
        public void SetMax(int n)
        {
            max = Math.Max(min, n);
            Set(val);
        }

        void Set(int n)
        {
            n = Math.Max(min, Math.Min(max, n));
            if (n == val) return;
            val = n;
            number.Text = val.ToString(CultureInfo.InvariantCulture);
            if (Changed != null) Changed(val);
        }

        void BeginEdit()
        {
            Editing = this;
            edit.Text = number.Text;
            value.Visibility = Visibility.Hidden;
            edit.Visibility = Visibility.Visible;
            edit.Focus();
            edit.SelectAll();
        }

        void EndEdit()
        {
            if (Editing != this) return;
            Editing = null;
            edit.Visibility = Visibility.Collapsed;
            value.Visibility = Visibility.Visible;
            Keyboard.ClearFocus();
        }

        public void Commit()
        {
            if (Editing != this) return;
            int n;
            bool ok = int.TryParse(edit.Text, out n);
            EndEdit();
            if (ok) Set(n);
        }

        public bool OwnsEditor(object source)
        {
            var v = source as DependencyObject;
            return v != null && (v == edit || (v is Visual && edit.IsAncestorOf(v)));
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (Editing == this) return;
            pressed = true; dragging = false;
            start = e.GetPosition(this); startVal = val;
            if (Interacting != null) Interacting(true);
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!pressed) return;
            double dx = e.GetPosition(this).X - start.X;
            if (!dragging && Math.Abs(dx) < 4) return;
            dragging = true;
            Set(startVal + (int)Math.Round(dx / pxPerUnit));
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (!pressed) return;
            pressed = false;
            ReleaseMouseCapture();
            if (!dragging) BeginEdit();
        }

        // The drag also ends when the mouse is taken away (another window activated, Alt+Tab, ...).
        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            pressed = false;
            if (Interacting != null) Interacting(false);
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            Commit();
            Set(val + (e.Delta > 0 ? wheel : -wheel));
            e.Handled = true;
        }

        protected override void OnMouseEnter(MouseEventArgs e) { Ui.Fade(bg, Ui.P.Hover); }
        protected override void OnMouseLeave(MouseEventArgs e) { Ui.Fade(bg, Ui.P.Bg); }
    }

    // ---------- window ----------

    class MainWindow : Window
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        readonly Settings cfg;
        readonly Engine engine;
        readonly Palette p;

        TextBlock trigText, fireText, modeToggle, modeHold, startText;
        SolidColorBrush trigBg, fireBg, startBg, startBorder, startFg, rawFill, rawEdge;
        Shapes.Path rawCheck;
        Shapes.Ellipse startDot;
        bool startHover, startPressed;

        volatile int capturing; // 0 none, 1 fire key, 2 trigger key
        volatile bool alive = true;

        public MainWindow(Settings cfg)
        {
            this.cfg = cfg;
            p = Ui.P;
            engine = new Engine(cfg);
            NumberCell.Interacting = busy => engine.UiBusy = busy;

            Title = "Kitsutsuki";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanMinimize;
            SizeToContent = SizeToContent.WidthAndHeight;
            Background = new SolidColorBrush(p.Bg);
            FontFamily = Ui.Font;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            var area = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (cfg.HasPosition && area.Contains(new Rect(cfg.X, cfg.Y, 216, 120)))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = cfg.X; Top = cfg.Y;
            }
            else WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Content = Build();
            Refresh();

            engine.Changed = () =>
            {
                try { if (alive) Dispatcher.BeginInvoke(new Action(Refresh)); } catch { }
            };
            PreviewMouseDown += (s, e) =>
            {
                var c = NumberCell.Editing;
                if (c != null && !c.OwnsEditor(e.OriginalSource)) c.Commit();
            };
            Deactivated += (s, e) => { var c = NumberCell.Editing; if (c != null) c.Commit(); };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            // Windows 11: rounded corners + system shadow for the frameless window.
            try
            {
                int round = 2;
                DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, sizeof(int));
            }
            catch { }
        }

        UIElement Build()
        {
            var root = new StackPanel { Width = 216 };

            // title bar
            var title = new Grid { Height = 28, Background = Brushes.Transparent };
            title.MouseLeftButtonDown += (s, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
            var name = Ui.Text("Kitsutsuki", 12, FontWeights.Normal, p.Sub);
            name.Margin = new Thickness(12, 0, 0, 0);
            name.VerticalAlignment = VerticalAlignment.Center;
            title.Children.Add(name);
            var caption = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            caption.Children.Add(CaptionButton("M 0.5,5 H 9.5", () => WindowState = WindowState.Minimized));
            caption.Children.Add(CaptionButton("M 0.5,0.5 L 9.5,9.5 M 9.5,0.5 L 0.5,9.5", Close));
            title.Children.Add(caption);
            root.Children.Add(title);
            root.Children.Add(Ui.Rule(false));

            // 2 x 2 cells
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var cps = new NumberCell("CPS", 1, 500, 1, 3.0, cfg.Cps);
            var jitter = new NumberCell("ブレ", 0, Settings.MaxJitter(cfg.Cps), 5, 1.5, cfg.JitterMs, "±", "ms");
            jitter.Changed += v => { cfg.JitterMs = v; cfg.Save(); };
            cps.Changed += v =>
            {
                cfg.Cps = v;
                jitter.SetMax(Settings.MaxJitter(v)); // jitter can never exceed the interval
                cfg.Save();
            };
            Place(grid, cps, 0, 0);
            Place(grid, jitter, 0, 2);

            Place(grid, KeyCell("起動", 2, out trigText, out trigBg), 2, 0);
            Place(grid, KeyCell("連打", 1, out fireText, out fireBg), 2, 2);

            var h = Ui.Rule(false);
            Grid.SetRow(h, 1); Grid.SetColumnSpan(h, 3);
            grid.Children.Add(h);
            var v2 = Ui.Rule(true);
            Grid.SetColumn(v2, 1); Grid.SetRowSpan(v2, 3);
            grid.Children.Add(v2);
            root.Children.Add(grid);
            root.Children.Add(Ui.Rule(false));

            // mode + raw
            var row = new Grid { Margin = new Thickness(12, 0, 12, 0), Height = 36 };
            var modes = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            modeToggle = ModeText("トグル", false);
            modeHold = ModeText("ホールド", true);
            modes.Children.Add(modeToggle);
            modes.Children.Add(modeHold);
            row.Children.Add(modes);

            var raw = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent, Cursor = Cursors.Hand
            };
            var rawLabel = Ui.Text("Raw", 12, FontWeights.Normal, p.Sub);
            rawLabel.VerticalAlignment = VerticalAlignment.Center;
            rawLabel.Margin = new Thickness(0, 0, 7, 0);
            rawFill = new SolidColorBrush(p.Bg);
            rawEdge = new SolidColorBrush(p.Outline);
            rawCheck = Ui.Stroke("M 2.5,6.5 L 5.5,9.5 L 10.5,3.5", 13, p.PrimaryFg, 1.6);
            var box = new Border
            {
                Width = 14, Height = 14, CornerRadius = new CornerRadius(3.5), Background = rawFill,
                BorderBrush = rawEdge, BorderThickness = new Thickness(1), Child = rawCheck,
                VerticalAlignment = VerticalAlignment.Center, SnapsToDevicePixels = true
            };
            raw.Children.Add(rawLabel);
            raw.Children.Add(box);
            raw.MouseLeftButtonUp += (s, e) => { cfg.RawInput = !cfg.RawInput; cfg.Save(); Refresh(); };
            row.Children.Add(raw);
            root.Children.Add(row);
            root.Children.Add(Ui.Rule(false));

            // start / stop
            startBg = new SolidColorBrush(p.PrimaryBg);
            startBorder = new SolidColorBrush(p.PrimaryBg);
            startFg = new SolidColorBrush(p.PrimaryFg);
            startText = new TextBlock { FontSize = 13, FontWeight = FontWeights.Medium, Foreground = startFg, VerticalAlignment = VerticalAlignment.Center };
            startDot = new Shapes.Ellipse { Width = 6, Height = 6, Fill = startFg, Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            var label = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            label.Children.Add(startDot);
            label.Children.Add(startText);
            var start = new Border
            {
                Height = 32, Margin = new Thickness(10), CornerRadius = new CornerRadius(6), Background = startBg,
                BorderBrush = startBorder, BorderThickness = new Thickness(1), Child = label, Cursor = Cursors.Hand
            };
            start.MouseEnter += (s, e) => { startHover = true; PaintStart(true); };
            start.MouseLeave += (s, e) => { startHover = false; startPressed = false; PaintStart(true); };
            start.MouseLeftButtonDown += (s, e) => { startPressed = true; };
            start.MouseLeftButtonUp += (s, e) =>
            {
                if (!startPressed) return;
                startPressed = false;
                if (capturing != 0) return;
                if (engine.Armed) engine.Disarm(); else engine.Arm();
                Refresh();
            };
            root.Children.Add(start);

            // Windows 10 has no rounded frame: draw our own hairline border there.
            bool win11 = Environment.OSVersion.Version.Build >= 22000;
            return new Border
            {
                Child = root, BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(win11 ? 0 : 1)
            };
        }

        static void Place(Grid g, UIElement e, int row, int col)
        {
            Grid.SetRow(e, row); Grid.SetColumn(e, col);
            g.Children.Add(e);
        }

        Border CaptionButton(string data, Action act)
        {
            var bg = new SolidColorBrush(Color.FromArgb(0, p.Hover.R, p.Hover.G, p.Hover.B));
            var b = new Border { Width = 32, Height = 28, Background = bg, Child = Ui.Stroke(data, 10, p.Sub, 1) };
            b.MouseEnter += (s, e) => Ui.Fade(bg, p.Hover);
            b.MouseLeave += (s, e) => Ui.Fade(bg, Color.FromArgb(0, p.Hover.R, p.Hover.G, p.Hover.B));
            b.MouseLeftButtonDown += (s, e) => { e.Handled = true; }; // do not start a window drag
            b.MouseLeftButtonUp += (s, e) => act();
            return b;
        }

        Border KeyCell(string label, int which, out TextBlock text, out SolidColorBrush bg)
        {
            var brush = new SolidColorBrush(p.Bg);
            var t = Ui.Text("", 13, FontWeights.Medium, p.Text);
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            t.Margin = new Thickness(0, 3, 0, 0);
            var stack = new StackPanel();
            stack.Children.Add(Ui.Text(label, 11, FontWeights.Normal, p.Sub));
            stack.Children.Add(t);
            var cell = new Border { Background = brush, Padding = new Thickness(12, 9, 12, 11), Child = stack, Cursor = Cursors.Hand };
            cell.MouseEnter += (s, e) => { if (capturing != which) Ui.Fade(brush, p.Hover); };
            cell.MouseLeave += (s, e) => { if (capturing != which) Ui.Fade(brush, p.Bg); };
            cell.MouseLeftButtonUp += (s, e) => BeginCapture(which);
            text = t; bg = brush;
            return cell;
        }

        TextBlock ModeText(string s, bool hold)
        {
            var t = new TextBlock
            {
                Text = s, FontSize = 12, Padding = new Thickness(0, 9, 14, 9), Background = Brushes.Transparent,
                Foreground = new SolidColorBrush(p.Muted), Cursor = Cursors.Hand
            };
            t.MouseLeftButtonUp += (o, e) => { cfg.Hold = hold; cfg.Save(); Refresh(); };
            return t;
        }

        // ---------- state ----------

        RunState Shown()
        {
            if (!engine.Armed) return RunState.Off;
            return engine.State == RunState.Firing ? RunState.Firing : RunState.Armed;
        }

        void PaintStart(bool animate)
        {
            bool off = Shown() == RunState.Off;
            Color bg = off ? (startHover ? p.PrimaryHover : p.PrimaryBg) : (startHover ? p.Hover : p.Bg);
            Color edge = off ? bg : p.Outline;
            Color fg = off ? p.PrimaryFg : p.Text;
            if (animate) { Ui.Fade(startBg, bg); Ui.Fade(startBorder, edge); Ui.Fade(startFg, fg); }
            else
            {
                startBg.BeginAnimation(SolidColorBrush.ColorProperty, null); startBg.Color = bg;
                startBorder.BeginAnimation(SolidColorBrush.ColorProperty, null); startBorder.Color = edge;
                startFg.BeginAnimation(SolidColorBrush.ColorProperty, null); startFg.Color = fg;
            }
        }

        void Refresh()
        {
            RunState st = Shown();
            engine.TakeEmergency();

            startText.Text = st == RunState.Off ? "開始" : "停止";
            startDot.Visibility = st == RunState.Firing ? Visibility.Visible : Visibility.Collapsed;
            PaintStart(true);

            trigText.Text = capturing == 2 ? "…" : KeyInfo.Name(cfg.TriggerKey);
            fireText.Text = capturing == 1 ? "…" : KeyInfo.Name(cfg.FireKey);
            if (capturing == 2) Ui.Fade(trigBg, p.Hover);
            if (capturing == 1) Ui.Fade(fireBg, p.Hover);

            SetMode(modeToggle, !cfg.Hold);
            SetMode(modeHold, cfg.Hold);

            Ui.Fade(rawFill, cfg.RawInput ? p.PrimaryBg : p.Bg);
            Ui.Fade(rawEdge, cfg.RawInput ? p.PrimaryBg : p.Outline);
            rawCheck.Visibility = cfg.RawInput ? Visibility.Visible : Visibility.Hidden;
        }

        void SetMode(TextBlock t, bool on)
        {
            t.FontWeight = on ? FontWeights.Medium : FontWeights.Normal;
            Ui.Fade((SolidColorBrush)t.Foreground, on ? p.Text : p.Muted);
        }

        // ---------- key capture ----------

        void BeginCapture(int which)
        {
            if (capturing != 0) return;
            engine.Disarm();
            capturing = which;
            Refresh();
            var t = new Thread(() => CaptureLoop(which));
            t.IsBackground = true;
            t.Start();
        }

        // 3 = Ctrl+Break pseudo key; 0x10-0x12 = generic Shift/Ctrl/Alt (the left/right keys are used instead).
        static bool Skip(int v) { return v == 3 || (v >= 0x10 && v <= 0x12); }

        void CaptureLoop(int which)
        {
            var sw = Stopwatch.StartNew();
            // Let the click that opened the capture be released; keys still held after that are ignored.
            while (sw.ElapsedMilliseconds < 600)
            {
                bool any = false;
                for (int v = 1; v < 255; v++) if (!Skip(v) && Native.IsDown(v)) { any = true; break; }
                if (!any) break;
                Thread.Sleep(5);
            }
            var stuck = new HashSet<int>();
            for (int v = 1; v < 255; v++) if (Native.IsDown(v)) stuck.Add(v);

            int got = 0;
            while (got == 0 && sw.ElapsedMilliseconds < 15000 && alive)
            {
                for (int v = 1; v < 255; v++)
                {
                    if (Skip(v) || stuck.Contains(v)) continue;
                    if (Native.IsDown(v)) { got = v; break; }
                }
                if (got == 0) Thread.Sleep(5);
            }
            if (got != 0) while (Native.IsDown(got) && alive) Thread.Sleep(5);
            try { Dispatcher.BeginInvoke(new Action(() => EndCapture(which, got))); } catch { }
        }

        void EndCapture(int which, int vk)
        {
            capturing = 0;
            bool clash = (which == 1 && vk == cfg.TriggerKey) || (which == 2 && vk == cfg.FireKey);
            if (vk != 0 && vk != Native.VK_ESCAPE && !clash)
            {
                if (which == 1) cfg.FireKey = vk; else cfg.TriggerKey = vk;
            }
            var cell = which == 1 ? fireBg : trigBg;
            Ui.Fade(cell, p.Bg);
            SaveAll();
            Refresh();
        }

        void SaveAll()
        {
            if (WindowState == WindowState.Normal) { cfg.X = (int)Left; cfg.Y = (int)Top; cfg.HasPosition = true; }
            cfg.Save();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            alive = false;
            engine.Shutdown();
            SaveAll();
            base.OnClosing(e);
        }
    }

    static class Program
    {
        // Drops mouse / key messages that Kitsutsuki itself injected, so repeating the left click
        // with the cursor over this window never operates our own controls.
        static void DropOwnInput(ref MSG msg, ref bool handled)
        {
            int m = msg.message;
            bool mouse = m >= 0x0201 && m <= 0x020E; // button + wheel messages
            bool nc = m >= 0x00A1 && m <= 0x00AD;    // non-client button messages
            bool key = m >= 0x0100 && m <= 0x0109;
            if ((mouse || nc || key) && Native.GetMessageExtraInfo() == Sender.Marker) handled = true;
        }

        [STAThread]
        static void Main(string[] args)
        {
            string theme = null;
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] == "/config") Settings.PathOverride = args[i + 1];
                if (args[i] == "/theme") theme = args[i + 1];
            }

            // Two copies would both repeat on the same trigger.
            bool first;
            var mutex = new Mutex(true, "Kitsutsuki.SingleInstance" + (Settings.PathOverride == null ? "" : ".Test"), out first);
            if (!first) return;

            bool dark = theme == null ? Palette.SystemIsDark() : theme == "dark";
            Ui.P = dark ? Palette.Dark() : Palette.Light();

            ComponentDispatcher.ThreadFilterMessage += DropOwnInput;
            var app = new Application();
            app.Run(new MainWindow(Settings.Load()));
            GC.KeepAlive(mutex);
        }
    }
}
