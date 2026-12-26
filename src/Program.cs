using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.IO;

namespace CodexUsageOverlay
{
    internal static class UsageButton
    {
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, int flag);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

        internal static bool OverWindow(IntPtr window, Point point)
        {
            return GetAncestor(WindowFromPoint(point), 2) == window &&
                GetAsyncKeyState(1) >= 0 && GetAsyncKeyState(2) >= 0;
        }

        internal static bool InSidebar(Point point, Rectangle window, int dpi)
        {
            return window.Contains(point) && point.Y >= window.Bottom - CodexWindow.Scale(122, dpi)
                && point.X < window.Left + CodexWindow.Scale(800, dpi);
        }

        internal static bool IsName(string name)
        {
            return name == "用量" || name == "使用量" || name == "Usage" ||
                name == "使用情况" || name == "用量限制" || name == "Usage limits";
        }

        // UIA hit testing reads a point. It never moves the pointer or clicks an element.
        internal static Rectangle Hit(IntPtr owner, Point point)
        {
            var el = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
            for (int i = 0; i < 5 && el != null; ++i)
            {
                var current = el.Current;
                if (current.ProcessId != CodexWindow.ProcessId(owner)) break;
                if (current.ControlType == ControlType.Button)
                {
                    if (current.IsOffscreen || !IsName(current.Name)) break;
                    var r = current.BoundingRectangle;
                    if (r.IsEmpty || r.Width < 10 || r.Height < 10 ||
                        r.Width > r.Height * 1.7 || r.Height > r.Width * 1.7) break;
                    Rectangle result = Rectangle.FromLTRB((int)Math.Floor(r.Left), (int)Math.Floor(r.Top),
                        (int)Math.Ceiling(r.Right), (int)Math.Ceiling(r.Bottom));
                    if (result.Contains(point)) return result;
                    break;
                }
                el = TreeWalker.RawViewWalker.GetParent(el);
            }
            return Rectangle.Empty;
        }
    }

    internal static class Desktop
    {
        internal delegate Process Probe(out bool running);
        private static readonly int Session;

        static Desktop()
        {
            using (var self = Process.GetCurrentProcess()) Session = self.SessionId;
        }

        // The bundled CLI has the same package identity and can outlive the desktop.
        internal static bool IsDesktopPath(string path)
        {
            return !String.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "resources",
                StringComparison.OrdinalIgnoreCase);
        }

        // The app can start in the tray long before Windows exposes a main window.
        // A background process keeps the search alive, but only a window owner can host the card.
        internal static Process Running(out bool running)
        {
            return FindWindow(p => p.MainWindowHandle, out running);
        }

        internal static Process FindWindow(Func<Process, IntPtr> getWindow, out bool running)
        {
            running = false;
            foreach (string name in new [] { "ChatGPT", "Codex", "ChatGPT-Desktop" })
            {
                Process found = null;
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        if (found != null || p.SessionId != Session || !CodexWindow.IsPackage((uint)p.Id)) continue;
                        if (name == "Codex" && !IsDesktopPath(p.MainModule.FileName)) continue;
                        running = true;
                        if (CodexWindow.IsCodex(getWindow(p))) found = p;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    finally { if (p != found) p.Dispose(); }
                }
                if (found != null) return found;
            }
            return null;
        }

        internal static Process WaitForWindow(Probe probe, Action<int> pause)
        {
            while (true)
            {
                bool running;
                Process desktop = probe(out running);
                if (desktop != null || !running) return desktop;
                pause(1000);
            }
        }
    }

    internal sealed class Hover : ApplicationContext
    {
        // Supplying the pointer and the display bounds also permits an off-screen UI check.
        private readonly Func<Point> pointer;
        private readonly Func<Rectangle, Rectangle> workArea;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Process desktop;
        private readonly string dataDir;
        private SessionIndex index;
        private Task<Totals> scan;
        private Task<AccountUsage> sync;
        private AccountUsage account;
        private DateTime nextSync;
        private Totals local, numbers;
        private bool failed;
        private Task<Rectangle> search;
        private IntPtr window, queried;
        private Rectangle anchor, bounds;
        private Point at;
        private int dpi;
        private long entered, nextCheck, refreshAfter, lastAlive;
        private Popup card;

        internal bool Showing { get { return card != null && card.Shown; } }
        internal IntPtr PopupHandle { get { return card == null ? IntPtr.Zero : card.Handle; } }
        internal bool Loaded { get { return numbers != null && !failed; } }
        internal Totals Displayed { get { return numbers; } }
        internal Hover(Process process, Func<Point> getPointer, Func<Rectangle, Rectangle> getWorkArea,
            string cacheDirectory = null)
        {
            desktop = process;
            pointer = getPointer;
            workArea = getWorkArea;
            dataDir = cacheDirectory ?? SessionIndex.DataDir;
            account = AccountUsage.Load(dataDir);
            Refresh();
            timer.Interval = 150;
            timer.Tick += Tick;
            timer.Start();
        }

        private void Refresh()
        {
            if (sync == null && DateTime.UtcNow >= nextSync)
                sync = Task.Run(() => AccountReader.Read(desktop));
            if (scan != null) return;
            scan = Task.Run(delegate {
                if (index == null) index = new SessionIndex(SessionIndex.DefaultHome(), dataDir);
                return index.Refresh(DateTime.Now);
            });
        }

        private void UpdateTotals(long now)
        {
            bool changed = false;
            if (scan != null && scan.IsCompleted)
            {
                failed = scan.IsFaulted;
                if (failed) Program.Report(scan.Exception.GetBaseException());
                else { local = scan.Result; changed = true; }
                scan = null;
                refreshAfter = now + 2500;
            }
            if (sync != null && sync.IsCompleted && local != null && scan == null)
            {
                // A slow or unavailable account service must not block local increments.
                if (sync.IsFaulted) sync.Exception.Handle(delegate { return true; });
                var fresh = sync.Status == TaskStatus.RanToCompletion ? sync.Result : null;
                sync = null;
                nextSync = DateTime.UtcNow.AddMinutes(fresh == null ? 5 : 30);
                if (fresh != null)
                {
                    // Recover any unsynced dates before replacing the cached snapshot,
                    // including work recorded while this process was not running.
                    if (account != null) account.Combine(local, DateTime.UtcNow);
                    fresh.ContinueFrom(account);
                    account = fresh;
                }
                changed = true;
            }
            if (changed && (account != null || sync == null))
            {
                numbers = account != null ? account.Combine(local, DateTime.UtcNow) : local.WithTotal(local.All, true);
                if (account != null && account.Dirty) account.Save(dataDir);
            }
        }

        private void Clear()
        {
            if (card != null) card.Hide();
            entered = 0;
            anchor = Rectangle.Empty;
            nextCheck = 0;
            queried = IntPtr.Zero;
        }

        private void Tick(object sender, EventArgs args)
        {
            try { Update(); }
            catch (Exception e)
            {
                Clear();
                Program.Report(e);
                timer.Interval = 1000;
            }
        }

        private void Update()
        {
            long now = clock.ElapsedMilliseconds;
            if (now - lastAlive > 1200)
            {
                if (desktop.HasExited) { ExitThread(); return; }
                lastAlive = now;
            }
            UpdateTotals(now);
            var current = CodexWindow.Foreground();
            if (current != window)
            {
                Clear();
                if (card != null) { card.Dispose(); card = null; }
                window = current;
                if (CodexWindow.ProcessId(current) != desktop.Id || !CodexWindow.IsCodex(current))
                    window = IntPtr.Zero;
            }
            Rectangle area;
            int scale;
            if (window == IntPtr.Zero || !CodexWindow.TryBounds(window, out area, out scale))
            {
                Clear();
                timer.Interval = 375;
                return;
            }
            if (bounds != area || dpi != scale) { Clear(); bounds = area; dpi = scale; }
            Point point = pointer();
            if (!UsageButton.InSidebar(point, area, dpi) || !UsageButton.OverWindow(window, point))
            {
                Clear();
                timer.Interval = 130;
                return;
            }

            timer.Interval = 65;
            if (entered == 0) { entered = now; at = point; }
            if (!anchor.IsEmpty && !anchor.Contains(point)) { Clear(); return; }
            if (anchor.IsEmpty && (Math.Abs(at.X - point.X) > 6 || Math.Abs(at.Y - point.Y) > 6))
            {
                Clear(); return;
            }
            if (search != null && search.IsCompleted)
            {
                if (!search.IsFaulted && queried == window)
                {
                    Rectangle found = search.Result;
                    if (found.IsEmpty || !found.Contains(point))
                    {
                        if (card != null) card.Hide();
                        anchor = Rectangle.Empty;
                    }
                    else anchor = found;
                }
                else if (search.IsFaulted)
                {
                    // UIA may lose an element during a page switch or app update.
                    search.Exception.Handle(delegate { return true; });
                    Clear();
                }
                search = null;
                nextCheck = now + (anchor.IsEmpty ? 360 : 620);
            }
            if (now - entered >= 105 && search == null && now >= nextCheck)
            {
                IntPtr hwnd = window;
                queried = hwnd;
                search = Task.Run(() => UsageButton.Hit(hwnd, point));
            }
            if (anchor.IsEmpty || now - entered < 280) return;
            if (now >= refreshAfter || numbers != null && numbers.Date != DateTime.Today) Refresh();
            if (card == null || card.Handle == IntPtr.Zero) card = new Popup(window);
            int viewDpi = Card.ViewDpi(anchor, dpi);
            var display = numbers != null && numbers.Date == DateTime.Today ? numbers : null;
            var where = Card.Place(anchor, workArea(anchor), viewDpi, display);
            if (CodexWindow.Foreground() == window)
                card.Present(where, viewDpi, display, failed);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                if (card != null) card.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal static class Program
    {
        private static DateTime lastError = DateTime.MinValue;
        internal static void Report(Exception error)
        {
            if ((DateTime.UtcNow - lastError).TotalMinutes < 1) return;
            lastError = DateTime.UtcNow;
            try
            {
                Directory.CreateDirectory(SessionIndex.DataDir);
                File.WriteAllText(Path.Combine(SessionIndex.DataDir, "last-error.txt"),
                    lastError.ToString("u") + " " + error.GetType().Name + " " + error.HResult);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            bool first;
            using (var single = new Mutex(true, @"Local\CodexTokenHover.65E3006D", out first))
            {
                if (!first) return;
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    using (Process desktop = Desktop.WaitForWindow(Desktop.Running, Thread.Sleep))
                    {
                        if (desktop == null) return;
                        using (var monitor = new Hover(desktop, () => Cursor.Position,
                            rect => Screen.FromRectangle(rect).WorkingArea)) Application.Run(monitor);
                    }
                }
                catch (Exception e) { Report(e); }
                finally { single.ReleaseMutex(); }
            }
        }
    }
}
