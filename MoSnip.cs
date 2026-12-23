// MoSnip: a resident, zero-dependency screen snipper.
// PrtScn (or the extra shortcut, F8 by default) = drag-select a region (can span monitors).
// Shift+PrtScn = the whole monitor under the cursor. The floating button snips a region after the chosen delay.
// Every snip goes to the clipboard and to Pictures\Snips as a PNG.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    // Opening Snip while it is already running (desktop, Start or taskbar icon) starts a snip in that copy.
    static void AskRunningCopyToSnip()
    {
        IntPtr running = FindWindowEx(new IntPtr(-3), IntPtr.Zero, null, HotkeyWindow.Title); // -3 = HWND_MESSAGE
        if (running != IntPtr.Zero)
            PostMessage(running, HotkeyWindow.WmHotkey, new IntPtr(TrayApp.LaunchSnip), IntPtr.Zero);
    }

    [STAThread]
    static void Main()
    {
        // Physical-pixel coordinates everywhere, so captures are sharp and aligned on scaled displays.
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } // per-monitor v2
        catch (EntryPointNotFoundException) { SetProcessDPIAware(); }

        bool firstInstance;
        using (new Mutex(true, @"Local\Snip-SingleInstance", out firstInstance))
        {
            if (!firstInstance) { AskRunningCopyToSnip(); return; }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayApp());
        }
    }
}

sealed class TrayApp : ApplicationContext
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out RECT rect, int size);
    struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    public const int RegionHotkey = 1, RepeatHotkey = 5, WindowHotkey = 6;
    public const int LaunchSnip = 4; // sent by a second launch of Snip.exe
    const int FullHotkey = 2, ExtraHotkey = 3, ExtraFull = 7, ExtraRepeat = 8, ExtraWindow = 9, EscHotkey = 10;
    const uint VkEscape = 0x1B;
    const uint ModAlt = 0x1, ModCtrl = 0x2, ModShift = 0x4, ModNoRepeat = 0x4000, VkSnapshot = 0x2C;
    const int DefaultExtraKey = 0x77; // F8
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    static readonly TimeSpan EditWatchTime = TimeSpan.FromMinutes(30);

    readonly NotifyIcon tray;
    readonly HotkeyWindow hotkeys;
    readonly SnipKeyHook snipKey;
    readonly FloatButton floater;
    RegionOverlay activeOverlay;
    System.Windows.Forms.Timer ticker, editWatch;
    int remaining;
    bool busy;
    string title = "", lastFile;
    AutoCapture auto;
    bool autoOwnsSession;
    string lastAutoName = "";
    DateTime lastStamp, editWatchEnd;

    public TrayApp()
    {
        hotkeys = new HotkeyWindow(OnHotkey);
        bool regionKey = hotkeys.Register(RegionHotkey, ModNoRepeat, VkSnapshot);
        bool fullKey = hotkeys.Register(FullHotkey, ModShift | ModNoRepeat, VkSnapshot);
        hotkeys.Register(RepeatHotkey, ModCtrl | ModNoRepeat, VkSnapshot);
        hotkeys.Register(WindowHotkey, ModAlt | ModNoRepeat, VkSnapshot);
        bool extraKey = RegisterExtraKey(Settings.Get("ExtraKey", DefaultExtraKey));
        snipKey = new SnipKeyHook(hotkeys.Handle);

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Snip region", null, delegate { SnipAfterDelay(SnipRegion, true); })
            { ShortcutKeyDisplayString = "PrtScn" });
        menu.Items.Add(new ToolStripMenuItem("Snip full screen", null, delegate { SnipAfterDelay(SnipFullScreen, true); })
            { ShortcutKeyDisplayString = "Shift+PrtScn" });
        menu.Items.Add(new ToolStripMenuItem("Repeat last area", null, delegate { SnipAfterDelay(SnipLastArea, true); })
            { ShortcutKeyDisplayString = "Ctrl+PrtScn" });
        menu.Items.Add(new ToolStripMenuItem("Snip active window") { ShortcutKeyDisplayString = "Alt+PrtScn", Enabled = false });
        menu.Items.Add("Annotate last snip", null, delegate { QuickAnnotate(); });
        menu.Items.Add("Annotate last snip in Paint", null, delegate { AnnotateLastSnip(); });
        var sessionItem = new ToolStripMenuItem("Start session...");
        sessionItem.Click += delegate { ToggleSession(); };
        menu.Opening += delegate
        {
            sessionItem.Text = SnipFiles.Session == null ? "Start session..." : "End session: " + SnipFiles.Session;
        };
        menu.Items.Add(sessionItem);
        var autoItem = new ToolStripMenuItem("Start auto-capture...");
        autoItem.Click += delegate { if (auto == null) AfterMenuCloses(StartAuto); else StopAuto(); };
        menu.Opening += delegate
        {
            autoItem.Text = auto == null ? "Start auto-capture..." : "Stop auto-capture (" + auto.Count + " saved)";
        };
        menu.Items.Add(autoItem);
        var tidyMenu = new ToolStripMenuItem("Tidy a session");
        tidyMenu.DropDownItems.Add("(no snips yet)");
        tidyMenu.DropDownOpening += delegate
        {
            tidyMenu.DropDownItems.Clear();
            foreach (string folder in SnipFiles.RecentFolders(8))
            {
                string path = folder;
                tidyMenu.DropDownItems.Add(Path.GetFileName(path), null, delegate { TidyFolder(path); });
            }
            if (tidyMenu.DropDownItems.Count == 0) tidyMenu.DropDownItems.Add("(no snips yet)");
        };
        menu.Items.Add(tidyMenu);
        menu.Items.Add("Open snips folder", null, delegate
        {
            Directory.CreateDirectory(SnipFiles.Root);
            Process.Start(SnipFiles.Root);
        });
        menu.Items.Add(new ToolStripSeparator());

        var delayMenu = new ToolStripMenuItem("Delay (button and menu snips)");
        foreach (int seconds in new[] { 0, 2, 3, 5 })
        {
            var item = new ToolStripMenuItem(seconds == 0 ? "No delay" : seconds + " seconds") { Tag = seconds };
            item.Click += (s, e) => Settings.Set("Delay", (int)((ToolStripMenuItem)s).Tag);
            delayMenu.DropDownItems.Add(item);
        }
        delayMenu.DropDownOpening += delegate { CheckCurrent(delayMenu, Settings.Get("Delay", 0)); };
        menu.Items.Add(delayMenu);

        var autoMenu = new ToolStripMenuItem("Auto-capture sensitivity");
        string[] levels = { "Low: whole new slides", "Medium", "High: single new bullets" };
        for (int i = 0; i < levels.Length; i++)
        {
            var item = new ToolStripMenuItem(levels[i]) { Tag = i };
            item.Click += (s, e) => Settings.Set("AutoLevel", (int)((ToolStripMenuItem)s).Tag);
            autoMenu.DropDownItems.Add(item);
        }
        autoMenu.DropDownOpening += delegate { CheckCurrent(autoMenu, Settings.Get("AutoLevel", 1)); };
        menu.Items.Add(autoMenu);

        var keyMenu = new ToolStripMenuItem("Extra shortcut (snip region)");
        string[] keyNames = { "None", "F8", "F9", "F10", "Pause" };
        int[] keyCodes = { 0, 0x77, 0x78, 0x79, 0x13 };
        for (int i = 0; i < keyCodes.Length; i++)
        {
            var item = new ToolStripMenuItem(keyNames[i]) { Tag = keyCodes[i] };
            item.Click += (s, e) => SetExtraKey((int)((ToolStripMenuItem)s).Tag);
            keyMenu.DropDownItems.Add(item);
        }
        keyMenu.DropDownOpening += delegate { CheckCurrent(keyMenu, Settings.Get("ExtraKey", DefaultExtraKey)); };
        menu.Items.Add(keyMenu);

        var showFloat = new ToolStripMenuItem("Show floating button") { Checked = Settings.Get("ShowFloat", 1) == 1 };
        showFloat.Click += delegate
        {
            showFloat.Checked = !showFloat.Checked;
            Settings.Set("ShowFloat", showFloat.Checked ? 1 : 0);
            floater.Visible = showFloat.Checked;
        };
        menu.Items.Add(showFloat);

        var startup = new ToolStripMenuItem("Start with Windows") { Checked = StartsWithWindows() };
        startup.Click += delegate
        {
            SetStartWithWindows(!startup.Checked);
            startup.Checked = StartsWithWindows();
        };
        menu.Items.Add(startup);
        menu.Items.Add("Exit", null, delegate { ExitThread(); });

        tray = new NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "MoSnip - PrtScn: region, Shift+PrtScn: full screen",
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) SnipAfterDelay(SnipRegion, false); };

        floater = new FloatButton(delegate { SnipAfterDelay(SnipRegion, false); }, QuickAnnotate, menu);
        floater.Visible = showFloat.Checked;

        if (!regionKey || !fullKey)
            tray.ShowBalloonTip(10000, "MoSnip: Print Screen is taken",
                "Another app is holding the Print Screen key. Turn off Settings > Accessibility > Keyboard > " +
                "\"Use the Print screen key to open screen capture\" (and OneDrive/Dropbox screenshot saving, " +
                "if on), then restart MoSnip. " +
                "Until then, use the extra shortcut or the floating button.", ToolTipIcon.Warning);
        else if (!extraKey)
            tray.ShowBalloonTip(10000, "MoSnip: extra shortcut is taken",
                "Another app is holding that key. Right-click MoSnip and pick a different extra shortcut.",
                ToolTipIcon.Warning);
    }

    void OnHotkey(int id)
    {
        switch (id)
        {
            case FullHotkey: case ExtraFull: SnipFullScreen(); break;
            case RepeatHotkey: case ExtraRepeat: SnipLastArea(); break;
            case WindowHotkey: case ExtraWindow: SnipActiveWindow(); break;
            case LaunchSnip: SnipAfterDelay(SnipRegion, false); break;
            case EscHotkey: if (activeOverlay != null) activeOverlay.Close(); break;
            default: SnipRegion(); break;
        }
    }

    // The extra key mirrors Print Screen: alone = region, Shift = full screen, Ctrl = repeat, Alt = window.
    bool RegisterExtraKey(int vk)
    {
        foreach (int id in new[] { ExtraHotkey, ExtraFull, ExtraRepeat, ExtraWindow }) hotkeys.Unregister(id);
        if (vk == 0) return true;
        if (!hotkeys.Register(ExtraHotkey, ModNoRepeat, (uint)vk)) return false;
        hotkeys.Register(ExtraFull, ModShift | ModNoRepeat, (uint)vk);
        hotkeys.Register(ExtraRepeat, ModCtrl | ModNoRepeat, (uint)vk);
        hotkeys.Register(ExtraWindow, ModAlt | ModNoRepeat, (uint)vk);
        return true;
    }

    static void CheckCurrent(ToolStripMenuItem menu, int value)
    {
        foreach (ToolStripMenuItem item in menu.DropDownItems) item.Checked = (int)item.Tag == value;
    }

    void SetExtraKey(int vk)
    {
        if (!RegisterExtraKey(vk))
        {
            tray.ShowBalloonTip(5000, "MoSnip", "Another app is holding that key. Pick a different one.", ToolTipIcon.Warning);
            vk = 0;
        }
        Settings.Set("ExtraKey", vk);
    }

    // Click-started snips wait out the chosen delay; hotkeys never wait. Clicking again cancels a countdown.
    void SnipAfterDelay(Action snip, bool fromMenu)
    {
        if (ticker != null) { CancelCountdown(); return; }
        remaining = Settings.Get("Delay", 0);
        if (remaining == 0)
        {
            if (fromMenu) AfterMenuCloses(snip); else snip();
            return;
        }
        floater.Countdown = remaining;
        ticker = new System.Windows.Forms.Timer { Interval = 1000 };
        ticker.Tick += delegate
        {
            if (--remaining > 0) { floater.Countdown = remaining; return; }
            CancelCountdown();
            snip();
        };
        ticker.Start();
    }

    void CancelCountdown()
    {
        ticker.Dispose();
        ticker = null;
        floater.Countdown = 0;
    }

    void SnipRegion()
    {
        PickRegion(delegate(Bitmap shot, Rectangle area)
        {
            Deliver(shot);
            RememberArea(area);
        });
    }

    // Shows the selection screen and hands over what was selected, in screen coordinates.
    void PickRegion(Action<Bitmap, Rectangle> picked)
    {
        Run(delegate
        {
            Rectangle desktop = SystemInformation.VirtualScreen;
            using (Bitmap frozen = Capture(desktop, PixelFormat.Format32bppRgb)) // no alpha: screen blits don't set it reliably
            using (var overlay = new RegionOverlay(frozen, desktop))
            {
                // Esc as a hotkey cancels even when Windows won't give the overlay keyboard focus.
                hotkeys.Register(EscHotkey, 0, VkEscape);
                activeOverlay = overlay;
                // No owner: left to itself, ShowDialog adopts whichever MoSnip window is active (an open
                // annotate window), and an owned overlay can end up stuck behind other apps.
                try { overlay.ShowDialog(NoOwner.Instance); }
                finally
                {
                    activeOverlay = null;
                    hotkeys.Unregister(EscHotkey);
                }
                if (overlay.Result == null) return;
                var area = new Rectangle(overlay.Area.X + desktop.X, overlay.Area.Y + desktop.Y,
                                         overlay.Area.Width, overlay.Area.Height);
                using (overlay.Result) picked(overlay.Result, area);
            }
        });
    }

    void SnipFullScreen()
    {
        SnipArea(Screen.FromPoint(Cursor.Position).Bounds);
    }

    // Same rectangle as the last region snip, with no dragging: frame a slide once, then tap for each new one.
    void SnipLastArea()
    {
        var last = new Rectangle(Settings.Get("LastX", 0), Settings.Get("LastY", 0),
                                 Settings.Get("LastW", 0), Settings.Get("LastH", 0));
        if (last.IsEmpty)
        {
            tray.ShowBalloonTip(4000, "MoSnip", "Snip an area once first; this key then repeats it.", ToolTipIcon.Info);
            return;
        }
        SnipArea(last);
    }

    void SnipActiveWindow()
    {
        IntPtr window = GetForegroundWindow();
        RECT r;
        // The DWM bounds leave out the invisible resize border that GetWindowRect includes.
        if (window == IntPtr.Zero || (DwmGetWindowAttribute(window, 9, out r, 16) != 0 && !GetWindowRect(window, out r)))
            return;
        SnipArea(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
    }

    void SnipArea(Rectangle area)
    {
        area.Intersect(SystemInformation.VirtualScreen);
        if (area.Width < 1 || area.Height < 1) return;
        Run(delegate
        {
            using (Bitmap shot = Capture(area, PixelFormat.Format24bppRgb)) Deliver(shot);
        });
    }

    // Drag over the slide: that area is watched, and each time it changes the whole window is saved.
    void StartAuto()
    {
        Rectangle slide = Rectangle.Empty;
        PickRegion(delegate(Bitmap shot, Rectangle area) { slide = area; });
        if (slide.Width < 50 || slide.Height < 50) return;

        IntPtr window = TargetWindow.At(new Point(slide.X + slide.Width / 2, slide.Y + slide.Height / 2));
        if (window == IntPtr.Zero) return;
        if (SnipFiles.Session == null)
        {
            string name = TargetWindow.MeetingName(window);
            if (name.Length == 0) name = SessionPrompt.Ask(lastAutoName);
            if (name == null) return;
            lastAutoName = name;
            SnipFiles.StartSession(name);
            autoOwnsSession = true;
        }
        auto = new AutoCapture(window, slide, delegate { return Settings.Get("AutoLevel", 1); },
                               SaveAuto, delegate(string why)
        {
            int saved = auto.Count;
            StopAuto();
            tray.ShowBalloonTip(8000, "MoSnip: auto-capture stopped", why + " " + saved + " saved.", ToolTipIcon.Info);
        });
        floater.Recording = true;
        floater.Show();
    }

    void StopAuto()
    {
        if (auto == null) return;
        auto.Dispose();
        auto = null;
        if (autoOwnsSession) SnipFiles.EndSession();
        autoOwnsSession = false;
        floater.Recording = false;
        floater.Visible = Settings.Get("ShowFloat", 1) == 1;
    }

    // Runs in the background: a long session is hundreds of images.
    void TidyFolder(string folder)
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            string result;
            try
            {
                int before = Directory.GetFiles(folder, "*.png").Length, moved = Tidy.Run(folder);
                result = moved == 0 ? "Nothing to tidy: no slide was a fuller version of the one before it."
                    : "Moved " + moved + " of " + before + " into \"" + Tidy.AsideName + "\". Nothing was deleted.";
            }
            catch (Exception ex) { result = "Stopped: " + ex.Message; }
            floater.BeginInvoke((Action)delegate
            {
                tray.ShowBalloonTip(8000, "MoSnip: " + Path.GetFileName(folder), result, ToolTipIcon.Info);
            });
        });
    }

    // Never touches the clipboard. The file is written in the background so nothing on screen hitches.
    void SaveAuto(Bitmap shot, Rectangle slide, TimeSpan elapsed)
    {
        string path = SnipFiles.NextPath("", "+" + ((int)elapsed.TotalHours).ToString("00") + elapsed.ToString("'h'mm'm'ss's'"));
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                using (shot) shot.Save(path, ImageFormat.Png);
                Tidy.RememberSlide(path, slide);
            }
            catch (Exception ex)
            {
                floater.BeginInvoke((Action)delegate
                {
                    tray.ShowBalloonTip(5000, "MoSnip: a shot was not saved", ex.Message, ToolTipIcon.Error);
                });
            }
        });
    }

    static void RememberArea(Rectangle area)
    {
        Settings.Set("LastX", area.X);
        Settings.Set("LastY", area.Y);
        Settings.Set("LastW", area.Width);
        Settings.Set("LastH", area.Height);
    }

    // One snip at a time; a failed snip reports itself instead of taking the app down.
    void Run(Action snip)
    {
        if (busy)
        {
            // A snip key pressed while a selection is already open cancels it, so a selection screen that
            // can't be seen or reached never leaves MoSnip deaf. The next press starts fresh.
            if (activeOverlay != null) activeOverlay.Close();
            return;
        }
        busy = true;
        if (ticker != null) CancelCountdown();
        title = ActiveWindow.Title(); // read now: the region overlay becomes the active window next
        bool floating = floater.Visible;
        floater.Hide(); // it is also excluded from capture, so it can't ghost into the shot
        try { snip(); }
        catch (Exception ex) { tray.ShowBalloonTip(5000, "MoSnip failed", ex.Message, ToolTipIcon.Error); }
        finally
        {
            floater.Visible = floating;
            busy = false;
            ReleaseMemory();
        }
    }

    // Hands the screen-sized bitmaps back to Windows now instead of whenever it next trims idle apps.
    static void ReleaseMemory()
    {
        GC.Collect();
        SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1));
    }

    void ToggleSession()
    {
        if (SnipFiles.Session != null) { SnipFiles.EndSession(); return; }
        string name = SessionPrompt.Ask("");
        if (name != null) SnipFiles.StartSession(name);
    }

    // Opens the last snip in MoSnip's own mark-up window. The window saves itself after every change, and
    // several can be open at once, one per snip.
    void QuickAnnotate()
    {
        if (lastFile == null || !File.Exists(lastFile))
        {
            tray.ShowBalloonTip(4000, "MoSnip", "Take a snip first; this marks up the latest one.", ToolTipIcon.Info);
            return;
        }
        string path = lastFile;
        foreach (Form open in Application.OpenForms)
        {
            var existing = open as AnnotateWindow;
            if (existing == null || existing.SnipPath != path) continue;
            existing.Activate(); // this snip is already being marked up
            return;
        }
        try
        {
            new AnnotateWindow(LoadUnlocked(path), path, delegate
            {
                if (path == lastFile) lastStamp = File.GetLastWriteTimeUtc(path);
                floater.Flash();
                ReleaseMemory();
            }).Show();
        }
        catch (Exception ex) { tray.ShowBalloonTip(5000, "Annotate failed", ex.Message, ToolTipIcon.Error); }
    }

    // Reads an image without keeping the file open, so it can be saved over afterwards.
    static Bitmap LoadUnlocked(string path)
    {
        using (FileStream file = File.OpenRead(path))
        using (Image saved = Image.FromStream(file))
            return new Bitmap(saved);
    }

    // Opens the last saved snip in Paint. Each time Paint saves it, the marked-up version goes to the clipboard.
    void AnnotateLastSnip()
    {
        if (lastFile == null || !File.Exists(lastFile))
        {
            tray.ShowBalloonTip(4000, "MoSnip", "Take a snip first; this opens the latest one in Paint.", ToolTipIcon.Info);
            return;
        }
        Process.Start("mspaint.exe", "\"" + lastFile + "\"");
        editWatchEnd = DateTime.Now + EditWatchTime;
        if (editWatch != null) return;
        editWatch = new System.Windows.Forms.Timer { Interval = 1000 };
        editWatch.Tick += delegate { CopyIfEdited(); };
        editWatch.Start();
    }

    void CopyIfEdited()
    {
        if (DateTime.Now > editWatchEnd || !File.Exists(lastFile))
        {
            editWatch.Dispose();
            editWatch = null;
            return;
        }
        DateTime stamp = File.GetLastWriteTimeUtc(lastFile);
        if (stamp == lastStamp) return;
        try
        {
            using (FileStream file = File.OpenRead(lastFile))
            using (Image saved = Image.FromStream(file))
            using (var copy = new Bitmap(saved))
                Clipboard.SetImage(copy);
            lastStamp = stamp;
            floater.Flash();
        }
        catch (IOException) { }        // Paint is still writing: try again on the next tick
        catch (ArgumentException) { }  // half-written image
        catch (ExternalException) { }  // clipboard busy
    }

    // Let the context menu finish fading out so it isn't in the shot.
    void AfterMenuCloses(Action snip)
    {
        var timer = new System.Windows.Forms.Timer { Interval = 250 };
        timer.Tick += delegate { timer.Dispose(); snip(); };
        timer.Start();
    }

    static Bitmap Capture(Rectangle area, PixelFormat format)
    {
        var bmp = new Bitmap(area.Width, area.Height, format);
        try
        {
            using (Graphics g = Graphics.FromImage(bmp))
                g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    // Clipboard first so a paste works immediately; the file is the durable copy.
    void Deliver(Bitmap shot)
    {
        try { Clipboard.SetImage(shot); }
        catch (ExternalException)
        {
            tray.ShowBalloonTip(3000, "MoSnip", "Clipboard was busy, so the snip was saved to file only.", ToolTipIcon.Warning);
        }
        lastFile = SnipFiles.NextPath(title);
        shot.Save(lastFile, ImageFormat.Png);
        lastStamp = File.GetLastWriteTimeUtc(lastFile);
        floater.Flash();
    }

    static bool StartsWithWindows()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key != null && key.GetValue("MoSnip") != null;
    }

    static void SetStartWithWindows(bool on)
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) key.SetValue("MoSnip", "\"" + Application.ExecutablePath + "\"");
            else key.DeleteValue("MoSnip", false);
        }
    }

    // Tray icon drawn at runtime, so there's no icon file to ship.
    static Icon MakeIcon()
    {
        using (var bmp = new Bitmap(32, 32))
        {
            using (Graphics g = Graphics.FromImage(bmp)) Glyph.Draw(g, 32);
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    protected override void ExitThreadCore()
    {
        StopAuto();
        tray.Visible = false;
        tray.Dispose();
        floater.Dispose();
        hotkeys.Dispose();
        base.ExitThreadCore();
    }
}

// Turns Win+Shift+S (what a laptop's snip key sends, and what opens Snipping Tool) into a Snip shortcut.
// Runs on its own thread so a slow snip can never make Windows drop the hook.
// Windows still drops it silently when the thread is frozen through sleep or standby, and gives no way to
// ask whether a hook is alive, so the hook is simply installed afresh every few seconds.
sealed class SnipKeyHook
{
    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);

    const int KeyS = 0x53, LeftWin = 0x5B, RightWin = 0x5C, Shift = 0x10, Ctrl = 0x11, Alt = 0x12;
    const int WmKeyUp = 0x101, WmSysKeyUp = 0x105;

    readonly HookProc proc; // kept in a field so the hook's callback is never garbage collected
    const int RearmEveryMs = 15000;

    readonly IntPtr target;
    IntPtr hook;
    bool held;

    public SnipKeyHook(IntPtr hotkeyWindow)
    {
        target = hotkeyWindow;
        proc = OnKey;
        var thread = new Thread(delegate()
        {
            Arm();
            var rearm = new System.Windows.Forms.Timer { Interval = RearmEveryMs };
            rearm.Tick += delegate { Arm(); };
            rearm.Start();
            Application.Run();
        });
        thread.IsBackground = true;
        thread.Start();
    }

    // The new hook goes in before the old one comes out, so there is never a moment with none.
    void Arm()
    {
        IntPtr old = hook;
        hook = SetWindowsHookEx(13, proc, GetModuleHandle(null), 0); // WH_KEYBOARD_LL
        if (old != IntPtr.Zero) UnhookWindowsHookEx(old);
    }

    static bool Down(int vk) { return GetAsyncKeyState(vk) < 0; }

    // Looks only at the S key; every other keystroke passes straight through untouched.
    IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code == 0 && Marshal.ReadInt32(lParam) == KeyS)
        {
            int message = wParam.ToInt32();
            if (message == WmKeyUp || message == WmSysKeyUp) held = false;
            else if ((Down(LeftWin) || Down(RightWin)) && Down(Shift))
            {
                if (!held)
                {
                    held = true;
                    int snip = Down(Ctrl) ? TrayApp.RepeatHotkey : Down(Alt) ? TrayApp.WindowHotkey : TrayApp.RegionHotkey;
                    PostMessage(target, HotkeyWindow.WmHotkey, new IntPtr(snip), IntPtr.Zero);
                }
                return new IntPtr(1); // swallow it so Snipping Tool never sees the shortcut
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }
}

// Decides where each snip is saved: dated folders by default, one named folder while a session is on.
static class SnipFiles
{
    public static readonly string Root =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Snips");
    static readonly TimeSpan SessionIdleLimit = TimeSpan.FromHours(3);

    static string sessionName, sessionFolder;
    static DateTime lastSnip;

    // Null when no session is on. An idle session is dropped so a forgotten one can't misfile later snips.
    public static string Session
    {
        get
        {
            if (sessionName != null && DateTime.Now - lastSnip > SessionIdleLimit) sessionName = null;
            return sessionName;
        }
    }

    public static void StartSession(string name)
    {
        DateTime now = DateTime.Now;
        sessionName = Clean(name);
        if (sessionName.Length == 0) sessionName = "Session";
        sessionFolder = Path.Combine(Root, now.ToString("yyyy-MM"), now.ToString("yyyy-MM-dd") + " " + sessionName);
        lastSnip = now;
    }

    public static void EndSession() { sessionName = null; }

    // The stamp replaces the clock time in a session file's name (auto-capture uses time since it started).
    public static string NextPath(string windowTitle, string stamp = null)
    {
        DateTime now = DateTime.Now;
        string folder, name;
        if (Session != null)
        {
            folder = sessionFolder;
            Directory.CreateDirectory(folder);
            name = (Directory.GetFiles(folder, "*.png", SearchOption.AllDirectories).Length + 1).ToString("000") + " " + (stamp ?? now.ToString("HH-mm-ss"));
        }
        else
        {
            folder = Path.Combine(Root, now.ToString("yyyy-MM"), now.ToString("yyyy-MM-dd"));
            Directory.CreateDirectory(folder);
            name = (now.ToString("HH-mm-ss") + " " + Clean(windowTitle)).Trim();
        }
        lastSnip = now;
        string path = Path.Combine(folder, name + ".png");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(folder, name + " (" + n + ").png");
        return path;
    }

    // The day and session folders used most recently, newest first.
    public static List<string> RecentFolders(int count)
    {
        var folders = new List<string>();
        if (!Directory.Exists(Root)) return folders;
        foreach (string month in Directory.GetDirectories(Root)) folders.AddRange(Directory.GetDirectories(month));
        folders.Sort(delegate(string a, string b)
        {
            return Directory.GetLastWriteTimeUtc(b).CompareTo(Directory.GetLastWriteTimeUtc(a));
        });
        return folders.GetRange(0, Math.Min(count, folders.Count));
    }

    // Makes text safe to use as a file or folder name.
    static string Clean(string text)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) text = text.Replace(c, ' ');
        if (text.Length > 60) text = text.Substring(0, 60);
        return text.Trim(' ', '.');
    }
}

// Reads the title of the window the user is working in, for naming snips.
static class ActiveWindow
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);

    public static string Title()
    {
        IntPtr window = GetForegroundWindow();
        uint owner;
        GetWindowThreadProcessId(window, out owner);
        if (window == IntPtr.Zero || owner == (uint)Process.GetCurrentProcess().Id) return ""; // Snip's own menu
        var text = new StringBuilder(256);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }
}

// One-field dialog asking what to call a session.
static class SessionPrompt
{
    // Returns the typed name, or null if cancelled or left blank.
    public static string Ask(string suggestion)
    {
        using (var form = new Form())
        {
            float k = form.DeviceDpi / 96f;
            form.Text = "MoSnip session";
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.AutoScaleMode = AutoScaleMode.None;
            form.MinimizeBox = form.MaximizeBox = form.ShowInTaskbar = false;
            form.TopMost = true;
            form.Font = new Font("Segoe UI", 9f);
            form.ClientSize = new Size((int)(380 * k), (int)(112 * k));

            var label = new Label
            {
                Text = "Name this session. Snips go into a folder with this name until you end it.",
                Bounds = new Rectangle((int)(12 * k), (int)(10 * k), (int)(356 * k), (int)(34 * k))
            };
            var box = new TextBox { Text = suggestion, Bounds = new Rectangle((int)(12 * k), (int)(46 * k), (int)(356 * k), (int)(24 * k)) };
            var ok = new Button
            {
                Text = "Start", DialogResult = DialogResult.OK,
                Bounds = new Rectangle((int)(196 * k), (int)(78 * k), (int)(82 * k), (int)(26 * k))
            };
            var cancel = new Button
            {
                Text = "Cancel", DialogResult = DialogResult.Cancel,
                Bounds = new Rectangle((int)(286 * k), (int)(78 * k), (int)(82 * k), (int)(26 * k))
            };
            form.Controls.AddRange(new Control[] { label, box, ok, cancel });
            form.AcceptButton = ok;
            form.CancelButton = cancel;

            string name = form.ShowDialog() == DialogResult.OK ? box.Text.Trim() : "";
            return name.Length == 0 ? null : name;
        }
    }
}

// Finds and describes the window auto-capture is pointed at.
static class TargetWindow
{
    struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out RECT rect, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);

    public static IntPtr At(Point p) { return GetAncestor(WindowFromPoint(p), 2); } // GA_ROOT

    public static bool Exists(IntPtr window) { return IsWindow(window); }

    public static Rectangle Bounds(IntPtr window)
    {
        RECT r;
        if (DwmGetWindowAttribute(window, 9, out r, 16) != 0) return Rectangle.Empty;
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    public static bool Minimized(IntPtr window) { return IsIconic(window); }

    // The window or tab title as a session name. Empty when it says only "Zoom Meeting" or similar.
    public static string MeetingName(IntPtr window)
    {
        var text = new StringBuilder(256);
        GetWindowText(window, text, text.Capacity);
        string name = Regex.Replace(text.ToString(), @"\s[-\u2013\u2014]\s[^-\u2013\u2014]*(Chrome|Edge|Firefox|Brave|Opera)\W*$", "");
        name = Regex.Replace(name, @"^\(\d+\)\s*", "").Trim();
        bool generic = Regex.IsMatch(name, @"^(zoom|microsoft teams|teams|google meet|meet|new tab|untitled)?[\s|-]*" +
            @"(meeting|webinar|workplace|launch meeting)?[\s|-]*(zoom|microsoft teams)?$", RegexOptions.IgnoreCase);
        return generic ? "" : name;
    }
}

// Decides when a slide has changed, by arithmetic alone. Each look is a tiny greyscale copy of the slide, split
// into 8 x 8 cells. A new slide is one that differs enough from the last one kept and has stopped moving.
// Cells that move almost constantly (a webcam tile, a video) are left out of the count.
sealed class SlideWatcher
{
    const int Cell = 8;
    const double CellChanged = 8, StillBelow = 0.03;
    static readonly double[] ShareNeeded = { 0.20, 0.08, 0.03 }; // low, medium, high sensitivity

    readonly int columns, rows, width;
    readonly double[] activity;
    byte[] previous, kept;

    public SlideWatcher(int width, int height)
    {
        this.width = width;
        columns = width / Cell;
        rows = height / Cell;
        activity = new double[columns * rows];
    }

    // True when this look is a new, settled slide. The caller then calls Keep.
    public bool Look(byte[] now, int level)
    {
        if (kept == null) { previous = now; return true; }
        int moving = 0, different = 0, counted = 0;
        for (int c = 0; c < activity.Length; c++)
        {
            bool moved = Differs(now, previous, c);
            activity[c] = activity[c] * 0.9 + (moved ? 0.1 : 0);
            if (activity[c] > 0.45) continue;
            counted++;
            if (moved) moving++;
            if (Differs(now, kept, c)) different++;
        }
        previous = now;
        if (counted < activity.Length / 4) return false; // nearly all of it is video
        return moving < counted * StillBelow && different >= Math.Max(1, counted * ShareNeeded[level]);
    }

    public void Keep(byte[] now) { kept = now; }

    bool Differs(byte[] a, byte[] b, int cell)
    {
        int left = cell % columns * Cell, top = cell / columns * Cell, sum = 0;
        for (int y = top; y < top + Cell; y++)
            for (int x = left; x < left + Cell; x++) sum += Math.Abs(a[y * width + x] - b[y * width + x]);
        return sum > CellChanged * Cell * Cell;
    }
}

// Looks at the slide once a second and saves the whole window each time the slide changes. It reads the window
// itself, never the screen, so whatever is on top of the window (or previewed from the taskbar) can't get in a shot.
sealed class AutoCapture : IDisposable
{
    struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hWnd, IntPtr dc, uint flags);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr to, int x, int y, int w, int h,
                                                           IntPtr from, int fx, int fy, int fw, int fh, uint op);

    const int ThumbWidth = 160, MaxShots = 300, BlankLimit = 5;
    static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(5), QuietLimit = TimeSpan.FromMinutes(30);

    readonly IntPtr window;
    readonly Rectangle slide; // relative to the window, so moving the window doesn't lose it
    readonly Func<int> level;
    readonly Action<Bitmap, Rectangle, TimeSpan> save;
    readonly Action<string> stopped;
    readonly DateTime started = DateTime.Now;
    readonly Bitmap thumb;
    readonly SlideWatcher watcher;
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
    Bitmap frame; // the window as last read, reused from one look to the next
    int blank;
    DateTime lastShot = DateTime.Now - MinimumGap;

    public int Count { get; private set; }

    public AutoCapture(IntPtr window, Rectangle slide, Func<int> level, Action<Bitmap, Rectangle, TimeSpan> save,
                       Action<string> stopped)
    {
        this.window = window;
        this.level = level;
        this.save = save;
        this.stopped = stopped;
        Rectangle bounds = TargetWindow.Bounds(window);
        this.slide = new Rectangle(slide.X - bounds.X, slide.Y - bounds.Y, slide.Width, slide.Height);
        int height = Math.Max(16, Math.Min(320, ThumbWidth * slide.Height / slide.Width));
        thumb = new Bitmap(ThumbWidth, height, PixelFormat.Format32bppRgb);
        watcher = new SlideWatcher(ThumbWidth, height);
        timer.Tick += delegate { Tick(); };
        timer.Start();
    }

    void Tick()
    {
        if (!TargetWindow.Exists(window)) { stopped("The window was closed."); return; }
        DateTime now = DateTime.Now;
        if (now - lastShot > QuietLimit) { stopped("Nothing changed for 30 minutes."); return; }
        if (TargetWindow.Minimized(window)) return;

        RECT r;
        GetWindowRect(window, out r);
        // The window's own picture includes an invisible border that its visible bounds leave out.
        Rectangle visible = TargetWindow.Bounds(window);
        visible.Offset(-r.Left, -r.Top);
        byte[] look = Read(r.Right - r.Left, r.Bottom - r.Top, visible);
        if (look == null) return;
        if (Array.TrueForAll(look, delegate(byte b) { return b < 6; }))
        {
            if (Count == 0 && ++blank == BlankLimit) stopped("That window shows up as black to other apps, so it can't be captured.");
            return;
        }
        if (!watcher.Look(look, level()) || now - lastShot < MinimumGap) return;

        watcher.Keep(look);
        lastShot = now;
        Count++;
        visible.Intersect(new Rectangle(Point.Empty, frame.Size));
        save(frame.Clone(visible, PixelFormat.Format24bppRgb), slide, now - started);
        if (Count == MaxShots) stopped("It reached its limit of " + MaxShots + " shots.");
    }

    // Reads the window into frame and returns a tiny greyscale copy of the slide, or null if it can't be read.
    byte[] Read(int width, int height, Rectangle visible)
    {
        if (width < 1 || height < 1) return null;
        if (frame == null || frame.Width != width || frame.Height != height)
        {
            if (frame != null) frame.Dispose();
            frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        }
        bool read;
        using (Graphics from = Graphics.FromImage(frame))
        using (Graphics to = Graphics.FromImage(thumb))
        {
            IntPtr source = from.GetHdc(), target = to.GetHdc();
            read = PrintWindow(window, source, 2); // PW_RENDERFULLCONTENT: includes video and browser content
            SetStretchBltMode(target, 4); // HALFTONE averages the pixels it drops
            read = read && StretchBlt(target, 0, 0, thumb.Width, thumb.Height, source, visible.X + slide.X,
                                      visible.Y + slide.Y, slide.Width, slide.Height, 0x00CC0020);
            to.ReleaseHdc(target);
            from.ReleaseHdc(source);
        }
        if (!read) return null;

        return Pixels.Grey(thumb);
    }

    public void Dispose()
    {
        timer.Dispose();
        thumb.Dispose();
        if (frame != null) frame.Dispose();
    }
}

// Thins out a folder where one slide was captured several times as it filled up. A shot is set aside when the next
// one shows everything it showed, with or without more added. Nothing is deleted.
static class Tidy
{
    public const string AsideName = "Set aside";
    const string SlidesFile = "slide areas.txt"; // one line per auto-capture shot: file name, then its slide area
    const int Width = 480, Block = 16, Ink = 30, Changed = 40;

    static readonly object slidesLock = new object();

    // Notes which part of a whole-window shot was the slide, so chat and transcripts are ignored when comparing.
    public static void RememberSlide(string path, Rectangle slide)
    {
        string list = Path.Combine(Path.GetDirectoryName(path), SlidesFile);
        lock (slidesLock)
        {
            File.AppendAllText(list, Path.GetFileName(path) + "|" + slide.X + "," + slide.Y + "," + slide.Width + "," +
                               slide.Height + Environment.NewLine);
            File.SetAttributes(list, FileAttributes.Hidden);
        }
    }

    // Returns how many shots were set aside.
    public static int Run(string folder)
    {
        Dictionary<string, Rectangle> slides = Slides(folder);
        string[] files = Directory.GetFiles(folder, "*.png");
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        string aside = Path.Combine(folder, AsideName);
        int moved = 0;
        Look previous = null;
        foreach (string file in files)
        {
            Look current = Load(file, slides);
            if (previous != null && current != null && ShowsAllOf(current, previous))
            {
                Directory.CreateDirectory(aside);
                string to = Path.Combine(aside, Path.GetFileName(previous.File));
                if (!File.Exists(to))
                {
                    File.Move(previous.File, to);
                    moved++;
                }
            }
            previous = current;
        }
        return moved;
    }

    sealed class Look
    {
        public string File;
        public Rectangle Area;
        public byte[] Grey;
        public int Height;
    }

    static Dictionary<string, Rectangle> Slides(string folder)
    {
        var slides = new Dictionary<string, Rectangle>(StringComparer.OrdinalIgnoreCase);
        string list = Path.Combine(folder, SlidesFile);
        if (!File.Exists(list)) return slides;
        foreach (string line in File.ReadAllLines(list))
        {
            string[] parts = line.Split('|');
            string[] n = parts.Length == 2 ? parts[1].Split(',') : new string[0];
            int x, y, w, h;
            if (n.Length == 4 && int.TryParse(n[0], out x) && int.TryParse(n[1], out y) &&
                int.TryParse(n[2], out w) && int.TryParse(n[3], out h)) slides[parts[0]] = new Rectangle(x, y, w, h);
        }
        return slides;
    }

    // A small greyscale copy of the shot's slide, or null when the file can't be read as an image.
    static Look Load(string file, Dictionary<string, Rectangle> slides)
    {
        try
        {
            using (FileStream stream = File.OpenRead(file))
            using (Image image = Image.FromStream(stream))
            {
                var whole = new Rectangle(Point.Empty, image.Size);
                Rectangle area;
                if (!slides.TryGetValue(Path.GetFileName(file), out area)) area = whole;
                area.Intersect(whole);
                if (area.Width < Block || area.Height < Block) return null;
                int height = Math.Max(Block, Math.Min(Width * 2, Width * area.Height / area.Width));
                using (var small = new Bitmap(Width, height, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.DrawImage(image, new Rectangle(0, 0, Width, height), area, GraphicsUnit.Pixel);
                    }
                    return new Look { File = file, Area = area, Grey = Pixels.Grey(small), Height = height };
                }
            }
        }
        catch (ArgumentException) { return null; }
        catch (IOException) { return null; }
    }

    // True when everything drawn on the earlier slide is still there, unchanged, on the later one.
    static bool ShowsAllOf(Look later, Look earlier)
    {
        if (later.Area.Size != earlier.Area.Size) return false;
        int ink = 0, lost = 0, blankChanged = 0, total = Width * earlier.Height;
        var count = new int[256];
        for (int top = 0; top < earlier.Height; top += Block)
            for (int left = 0; left < Width; left += Block)
            {
                int bottom = Math.Min(top + Block, earlier.Height);
                // The commonest shade in a small block is its background; anything far from it is something drawn.
                Array.Clear(count, 0, 256);
                int background = 0;
                for (int y = top; y < bottom; y++)
                    for (int x = left; x < left + Block; x++)
                    {
                        int shade = earlier.Grey[y * Width + x] & 0xF8;
                        if (++count[shade] > count[background]) background = shade;
                    }
                for (int y = top; y < bottom; y++)
                    for (int x = left; x < left + Block; x++)
                    {
                        int was = earlier.Grey[y * Width + x];
                        bool drawn = Math.Abs(was - background) > Ink, changed = Math.Abs(was - later.Grey[y * Width + x]) > Changed;
                        if (drawn) ink++;
                        if (drawn && changed) lost++;
                        if (!drawn && changed) blankChanged++;
                    }
            }
        if (ink < total / 1000) return false; // nothing much on it to recognise
        return lost <= ink * 0.003 && blankChanged < total * 0.5;
    }
}

// Turns a 32-bit bitmap into one grey byte per pixel.
static class Pixels
{
    public static byte[] Grey(Bitmap bmp)
    {
        BitmapData data = bmp.LockBits(new Rectangle(Point.Empty, bmp.Size), ImageLockMode.ReadOnly, bmp.PixelFormat);
        var pixels = new byte[data.Stride * bmp.Height];
        Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
        bmp.UnlockBits(data);
        var grey = new byte[bmp.Width * bmp.Height];
        for (int i = 0; i < grey.Length; i++)
            grey[i] = (byte)((pixels[i * 4] + 2 * pixels[i * 4 + 1] + pixels[i * 4 + 2]) / 4);
        return grey;
    }
}

// Passed to ShowDialog to say "this dialog belongs to no other window".
sealed class NoOwner : IWin32Window
{
    public static readonly NoOwner Instance = new NoOwner();
    public IntPtr Handle { get { return IntPtr.Zero; } }
}

// Remembers the user's choices between runs.
static class Settings
{
    const string Key = @"Software\Snip";

    public static int Get(string name, int fallback)
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(Key))
        {
            object value = key == null ? null : key.GetValue(name);
            return value is int ? (int)value : fallback;
        }
    }

    public static void Set(string name, int value)
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(Key)) key.SetValue(name, value);
    }
}

// Small always-on-top button, see-through until hovered: click to snip, drag to move, right-click for the menu.
sealed class FloatButton : Form
{
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

    const double IdleOpacity = 0.35;
    static readonly Color Accent = Color.FromArgb(0, 120, 215);

    const int Normal = 0, Tick = 1, Pencil = 2; // what the button shows after a capture

    readonly Action onClick, onAnnotate;
    readonly ContextMenuStrip menu;
    readonly System.Windows.Forms.Timer phaseTimer = new System.Windows.Forms.Timer();
    Point grab;
    bool moved;
    int countdown, phase;
    bool recording;

    public FloatButton(Action onClick, Action onAnnotate, ContextMenuStrip menu)
    {
        this.onClick = onClick;
        this.onAnnotate = onAnnotate;
        this.menu = menu;
        phaseTimer.Tick += delegate { NextPhase(); };

        int size = (int)(40 * DeviceDpi / 96f);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        TopMost = true;
        MinimumSize = Size = new Size(size, size);
        Location = StartLocation(size);
        Opacity = IdleOpacity;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    // Seconds left before a delayed snip; 0 shows the normal glyph.
    public int Countdown
    {
        set
        {
            countdown = value;
            Restyle();
        }
    }

    // While auto-capture runs the button carries a red dot and stays clearly visible.
    public bool Recording
    {
        set
        {
            recording = value;
            Restyle();
        }
    }

    double RestingOpacity { get { return recording ? 0.9 : IdleOpacity; } }

    // Green tick confirming a capture, then a pencil for a few seconds: clicking it opens the annotator.
    public void Flash()
    {
        phaseTimer.Stop();
        phase = Tick;
        phaseTimer.Interval = 700;
        phaseTimer.Start();
        Restyle();
    }

    void NextPhase()
    {
        phaseTimer.Stop();
        if (phase == Tick)
        {
            phase = Pencil;
            phaseTimer.Interval = 9000;
            phaseTimer.Start();
        }
        else phase = Normal;
        Restyle();
    }

    void Restyle()
    {
        bool solid = countdown > 0 || phase != Normal || ClientRectangle.Contains(PointToClient(Cursor.Position));
        Opacity = solid ? 1 : RestingOpacity;
        Invalidate();
    }

    // Never steals focus from the app being snipped.
    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowDisplayAffinity(Handle, 0x11); // WDA_EXCLUDEFROMCAPTURE
    }

    static Point StartLocation(int size)
    {
        var saved = new Point(Settings.Get("FloatX", int.MinValue), Settings.Get("FloatY", int.MinValue));
        if (SystemInformation.VirtualScreen.Contains(new Rectangle(saved, new Size(size, size)))) return saved;
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        return new Point(area.Right - size * 2, area.Bottom - size * 4);
    }

    protected override void OnMouseEnter(EventArgs e) { Opacity = 1; }

    protected override void OnMouseLeave(EventArgs e) { if (countdown == 0 && phase == Normal) Opacity = RestingOpacity; }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        grab = e.Location;
        moved = false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        Size slack = SystemInformation.DragSize;
        if (!moved && Math.Abs(e.X - grab.X) < slack.Width && Math.Abs(e.Y - grab.Y) < slack.Height) return;
        moved = true;
        Point cursor = Cursor.Position;
        Location = new Point(cursor.X - grab.X, cursor.Y - grab.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            SetForegroundWindow(Handle); // so the menu closes when clicking elsewhere
            menu.Show(Cursor.Position);
        }
        else if (e.Button == MouseButtons.Left && moved)
        {
            Settings.Set("FloatX", Left);
            Settings.Set("FloatY", Top);
        }
        else if (e.Button == MouseButtons.Left && phase != Normal)
        {
            phaseTimer.Stop();
            phase = Normal;
            Restyle();
            onAnnotate();
        }
        else if (e.Button == MouseButtons.Left) onClick();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        float s = Width / 32f;
        if (phase == Tick)
        {
            g.Clear(Color.FromArgb(16, 150, 72));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Color.White, 4 * s))
                g.DrawLines(pen, new[] { new PointF(8 * s, 17 * s), new PointF(14 * s, 23 * s), new PointF(25 * s, 10 * s) });
            return;
        }
        if (phase == Pencil)
        {
            g.Clear(Color.FromArgb(214, 108, 0));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Color.White, 5 * s))
                g.DrawLine(pen, 13 * s, 19 * s, 23 * s, 9 * s);
            g.FillPolygon(Brushes.White, new[] { new PointF(7 * s, 25 * s), new PointF(9 * s, 18 * s), new PointF(14 * s, 23 * s) });
            return;
        }
        g.Clear(Accent);
        if (countdown > 0)
        {
            using (var font = new Font("Segoe UI", Height * 0.42f, FontStyle.Bold, GraphicsUnit.Pixel))
                TextRenderer.DrawText(g, countdown.ToString(), font, ClientRectangle, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            return;
        }
        Glyph.Draw(g, Width);
        if (!recording) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillEllipse(Brushes.White, 16 * s, 0, 16 * s, 16 * s);
        using (var red = new SolidBrush(Color.FromArgb(224, 16, 32))) g.FillEllipse(red, 18 * s, 2 * s, 12 * s, 12 * s);
    }
}

// MoSnip's mark: a Miami sunset over water, framed by crop corners. make-icon.ps1 draws the same thing for the exe.
static class Glyph
{
    public static void Draw(Graphics g, float size)
    {
        float k = size / 64f;
        using (var sky = new SolidBrush(Color.FromArgb(255, 95, 143)))
        using (var glow = new SolidBrush(Color.FromArgb(255, 138, 91)))
        using (var sea = new SolidBrush(Color.FromArgb(25, 181, 176)))
        using (var sun = new SolidBrush(Color.FromArgb(255, 209, 102)))
        using (var frame = new Pen(Color.White, 5 * k))
        {
            g.FillRectangle(sky, 0, 0, size, size);
            g.FillRectangle(glow, 0, 24 * k, size, 14 * k);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillPie(sun, 20 * k, 26 * k, 24 * k, 24 * k, 180, 180);
            g.SmoothingMode = SmoothingMode.None;
            g.FillRectangle(sea, 0, 38 * k, size, size - 38 * k);
            g.DrawLines(frame, new[] { new PointF(12 * k, 24 * k), new PointF(12 * k, 12 * k), new PointF(24 * k, 12 * k) });
            g.DrawLines(frame, new[] { new PointF(52 * k, 40 * k), new PointF(52 * k, 52 * k), new PointF(40 * k, 52 * k) });
        }
    }
}

// Minimal mark-up window: pen, highlighter, box, circle, arrow, text, undo.
// Every finished change is saved to the snip's file and copied to the clipboard straight away, so a paste
// always gets the latest version. Enter or Done closes; Esc removes every mark and closes.
sealed class AnnotateWindow : Form
{
    enum Tool { Pen, Highlight, Box, Circle, Arrow, Text }

    sealed class Mark
    {
        public Tool Tool;
        public Color Color;
        public float Width;
        public string Text;
        public readonly List<Point> Points = new List<Point>();
    }

    static readonly Color Highlighter = Color.FromArgb(110, 255, 235, 0);

    readonly Bitmap image;
    readonly List<Mark> marks = new List<Mark>();
    readonly ToolStrip strip = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
    readonly float zoom, stroke, textSize;
    Tool tool = Tool.Pen;
    float size = 1f; // stroke multiplier chosen in the toolbar
    Color color = Color.FromArgb(232, 17, 35);
    Mark drawing;
    TextBox entry; // the box being typed into, if any
    Point entryAt;
    bool changed;
    string copyPath; // where "Save as" put a second copy, if it was used
    readonly Action onChangedAndClosed;

    const string Title = "MoSnip: annotate   (saves as you draw · Enter = close · Esc = remove all marks · Ctrl+Z = undo)";

    public string SnipPath { get; private set; }

    // Takes ownership of the image and disposes it when the window closes.
    public AnnotateWindow(Bitmap image, string snipPath, Action onChangedAndClosed)
    {
        this.image = image;
        this.onChangedAndClosed = onChangedAndClosed;
        SnipPath = snipPath;
        Text = Title;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        Cursor = Cursors.Cross;

        AddGroup(new[] { "Red", "Black", "Blue" },
                 new[] { color, Color.Black, Color.FromArgb(0, 90, 220) }, delegate(Color c) { color = c; });
        AddGroup(new[] { "Pen", "Highlighter", "Box", "Circle", "Arrow", "Text" },
                 new[] { Tool.Pen, Tool.Highlight, Tool.Box, Tool.Circle, Tool.Arrow, Tool.Text },
                 delegate(Tool t) { tool = t; });
        AddGroup(new[] { "Thin", "Medium", "Thick" }, new[] { 1f, 2.5f, 5f }, delegate(float s) { size = s; });
        strip.Items.Add("Undo", null, delegate { Undo(); });
        strip.Items.Add("Save as...", null, delegate { SaveAs(); });
        strip.Items.Add("Done", null, delegate { Close(); });
        Controls.Add(strip);

        // Shrink large snips to fit the screen; marks are stored in the image's own pixels either way.
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        int bar = strip.PreferredSize.Height;
        zoom = Math.Min(1f, Math.Min(area.Width * 0.9f / image.Width, (area.Height * 0.85f - bar) / image.Height));
        stroke = Math.Max(3f, 3f / zoom);
        textSize = Math.Max(20f, 20f / zoom);
        ClientSize = new Size(Math.Max((int)(image.Width * zoom), strip.PreferredSize.Width + 8),
                              (int)(image.Height * zoom) + bar);
    }

    // A row of buttons where exactly one is checked.
    void AddGroup<T>(string[] names, T[] values, Action<T> choose)
    {
        var buttons = new List<ToolStripButton>();
        for (int i = 0; i < names.Length; i++)
        {
            T value = values[i];
            var button = new ToolStripButton(names[i]) { DisplayStyle = ToolStripItemDisplayStyle.Text, Checked = i == 0 };
            button.Click += delegate
            {
                EndText(true);
                foreach (ToolStripButton other in buttons) other.Checked = other == button;
                choose(value);
            };
            buttons.Add(button);
            strip.Items.Add(button);
        }
        strip.Items.Add(new ToolStripSeparator());
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // Come to the front once, then behave like any other window so it can sit behind what you click next.
        TopMost = true;
        TopMost = false;
        Activate();
    }

    // Saves a second copy wherever the user picks. The one in the Snips folder stays, and later changes made
    // in this window are saved to both.
    void SaveAs()
    {
        EndText(true);
        using (var dialog = new SaveFileDialog())
        {
            dialog.Filter = "PNG image|*.png";
            dialog.DefaultExt = "png";
            dialog.FileName = Path.GetFileName(SnipPath);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                using (var result = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(result)) Render(g);
                    result.Save(dialog.FileName, ImageFormat.Png);
                }
                copyPath = dialog.FileName;
                Text = "MoSnip: annotate   (copy saved to " + Path.GetDirectoryName(copyPath) + ")";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "That copy could not be saved there.\n\n" + ex.Message, "MoSnip");
            }
        }
    }

    // Writes the current picture to the file and the clipboard. Called after each finished change.
    void Commit()
    {
        try
        {
            using (var result = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(result)) Render(g);
                Clipboard.SetImage(result);
                result.Save(SnipPath, ImageFormat.Png);
                if (copyPath != null) result.Save(copyPath, ImageFormat.Png);
            }
            changed = true;
            Text = Title;
        }
        catch (ExternalException)
        {
            Text = "MoSnip: annotate   (could not save just now; your next change will retry)";
        }
    }

    // Click with the Text tool: a box to type in appears there. Enter places the text, Esc drops it.
    void BeginText(Point at)
    {
        EndText(true);
        entryAt = ToImage(at);
        entry = new TextBox
        {
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", textSize * zoom, FontStyle.Bold, GraphicsUnit.Pixel),
            ForeColor = color,
            Location = at,
            Width = Math.Max(80, Math.Min(360, ClientSize.Width - at.X - 4))
        };
        Controls.Add(entry);
        entry.Focus();
    }

    void EndText(bool keep)
    {
        if (entry == null) return;
        bool placed = keep && entry.Text.Trim().Length > 0;
        if (placed)
        {
            var mark = new Mark { Tool = Tool.Text, Color = entry.ForeColor, Text = entry.Text };
            mark.Points.Add(entryAt);
            marks.Add(mark);
        }
        Controls.Remove(entry);
        entry.Dispose();
        entry = null;
        Invalidate();
        if (placed) Commit();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keys)
    {
        if (entry != null)
        {
            // While typing, Enter and Esc belong to the text box; everything else is ordinary typing.
            if (keys == Keys.Enter) EndText(true);
            else if (keys == Keys.Escape) EndText(false);
            else return base.ProcessCmdKey(ref msg, keys);
            return true;
        }
        if (keys == Keys.Enter) Close();
        else if (keys == Keys.Escape) { RemoveAllMarks(); Close(); }
        else if (keys == (Keys.Control | Keys.Z)) Undo();
        else return base.ProcessCmdKey(ref msg, keys);
        return true;
    }

    void Undo()
    {
        if (marks.Count == 0) return;
        marks.RemoveAt(marks.Count - 1);
        Invalidate();
        Commit();
    }

    // Puts the untouched snip back in the file and on the clipboard.
    void RemoveAllMarks()
    {
        if (marks.Count == 0) return;
        marks.Clear();
        Commit();
    }

    Point ToImage(Point p) { return new Point((int)(p.X / zoom), (int)((p.Y - strip.Height) / zoom)); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (tool == Tool.Text) { BeginText(e.Location); return; }
        drawing = new Mark { Tool = tool, Color = tool == Tool.Highlight ? Highlighter : color, Width = stroke * size };
        drawing.Points.Add(ToImage(e.Location));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (drawing == null) return;
        bool freehand = drawing.Tool == Tool.Pen || drawing.Tool == Tool.Highlight;
        if (freehand || drawing.Points.Count == 1) drawing.Points.Add(ToImage(e.Location));
        else drawing.Points[1] = ToImage(e.Location); // shapes only need start and end
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (drawing == null) return;
        bool finished = drawing.Points.Count > 1;
        if (finished) marks.Add(drawing);
        drawing = null;
        Invalidate();
        if (finished) Commit();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.TranslateTransform(0, strip.Height);
        e.Graphics.ScaleTransform(zoom, zoom);
        Render(e.Graphics);
        if (drawing != null) Draw(e.Graphics, drawing);
    }

    void Render(Graphics g)
    {
        g.DrawImage(image, 0, 0, image.Width, image.Height);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        foreach (Mark mark in marks) Draw(g, mark);
    }

    void Draw(Graphics g, Mark mark)
    {
        if (mark.Tool == Tool.Text)
        {
            using (var font = new Font("Segoe UI", textSize, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var ink = new SolidBrush(mark.Color))
                g.DrawString(mark.Text, font, ink, mark.Points[0]);
            return;
        }
        if (mark.Points.Count < 2) return;
        Point a = mark.Points[0], b = mark.Points[mark.Points.Count - 1];
        var box = new Rectangle(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        using (var pen = new Pen(mark.Color, mark.Tool == Tool.Highlight ? mark.Width * 6 : mark.Width))
        {
            pen.LineJoin = LineJoin.Round;
            switch (mark.Tool)
            {
                case Tool.Box: g.DrawRectangle(pen, box); break;
                case Tool.Circle: g.DrawEllipse(pen, box); break;
                case Tool.Arrow:
                    using (var head = new AdjustableArrowCap(4, 4))
                    {
                        pen.CustomEndCap = head;
                        g.DrawLine(pen, a, b);
                    }
                    break;
                default:
                    if (mark.Tool == Tool.Pen) pen.StartCap = pen.EndCap = LineCap.Round;
                    g.DrawLines(pen, mark.Points.ToArray());
                    break;
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        EndText(true); // text still being typed counts as a change
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        image.Dispose();
        if (changed) onChangedAndClosed();
    }
}

// Message-only window that receives global hotkey presses.
sealed class HotkeyWindow : NativeWindow, IDisposable
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public const int WmHotkey = 0x0312;
    public const string Title = "Snip-Hotkeys"; // how a second launch finds this window
    readonly Action<int> onHotkey;
    readonly List<int> registered = new List<int>();

    public HotkeyWindow(Action<int> onHotkey)
    {
        this.onHotkey = onHotkey;
        CreateHandle(new CreateParams { Caption = Title, Parent = new IntPtr(-3) }); // HWND_MESSAGE
    }

    public bool Register(int id, uint modifiers, uint vk)
    {
        if (!RegisterHotKey(Handle, id, modifiers, vk)) return false;
        registered.Add(id);
        return true;
    }

    public void Unregister(int id)
    {
        if (registered.Remove(id)) UnregisterHotKey(Handle, id);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey) onHotkey(m.WParam.ToInt32());
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        foreach (int id in registered) UnregisterHotKey(Handle, id);
        registered.Clear();
        DestroyHandle();
    }
}

// Freeze-frame of the whole desktop shown dimmed; dragging reveals the selected pixels at full brightness.
sealed class RegionOverlay : Form
{
    static readonly Color Accent = Color.FromArgb(0, 120, 215);
    static readonly Color Guide = Color.FromArgb(0, 170, 255);
    static readonly Cursor Finder = MakeCursor();

    readonly Bitmap frozen, dimmed;
    readonly Rectangle desktop;
    readonly Font labelFont = new Font("Segoe UI", 9f);
    readonly Size labelSize;
    Point anchor, guide;
    Rectangle selection;
    bool dragging;

    public Bitmap Result { get; private set; }
    public Rectangle Area { get { return selection; } }

    public RegionOverlay(Bitmap frozen, Rectangle desktop)
    {
        this.frozen = frozen;
        this.desktop = desktop;
        dimmed = Dim(frozen);

        float scale = DeviceDpi / 96f;
        labelSize = new Size((int)(110 * scale), (int)(22 * scale));

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Bounds = desktop;
        BackColor = Color.Black;
        TopMost = true;
        ShowInTaskbar = false;
        KeyPreview = true;
        Cursor = Finder;
        // Every pixel is painted exactly once per frame, so no double buffer is needed and redraws stay
        // limited to the strip that actually changed.
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Bounds = desktop; // re-assert in case the window landed on a monitor with a different scale
        Activate();
        guide = PointToClient(Cursor.Position);
        Invalidate();
    }

    // Full-width guide lines through the pointer, so it can be found at a glance across several monitors.
    // Each line is repainted on its own: invalidating both at once would make Windows hand back one
    // bounding box covering the whole desktop, which is slow and shows as flicker.
    void MoveGuide(Point to)
    {
        Point old = guide;
        guide = to;
        Invalidate(Vertical(old));
        Invalidate(Vertical(to));
        Update();
        Invalidate(Horizontal(old));
        Invalidate(Horizontal(to));
        Update();
    }

    void InvalidateGuide()
    {
        Invalidate(Vertical(guide));
        Update();
        Invalidate(Horizontal(guide));
        Update();
    }

    Rectangle Vertical(Point p) { return new Rectangle(p.X - 1, 0, 2, Height); }

    Rectangle Horizontal(Point p) { return new Rectangle(0, p.Y - 1, Width, 2); }

    // Large ringed crosshair with a white halo; the open centre keeps the exact pixel visible.
    static Cursor MakeCursor()
    {
        using (var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            using (var halo = new Pen(Color.White, 7))
            using (var ink = new Pen(Guide, 3))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                foreach (Pen pen in new[] { halo, ink })
                {
                    g.DrawEllipse(pen, 14, 14, 36, 36);
                    g.DrawLine(pen, 32, 3, 32, 24);
                    g.DrawLine(pen, 32, 40, 32, 61);
                    g.DrawLine(pen, 3, 32, 24, 32);
                    g.DrawLine(pen, 40, 32, 61, 32);
                }
            }
            return new Cursor(bmp.GetHicon()); // a cursor made from an icon points with its centre
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
        base.OnKeyDown(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right) { Close(); return; }
        if (e.Button != MouseButtons.Left) return;
        dragging = true;
        anchor = e.Location;
        InvalidateGuide();
        SetSelection(Rectangle.Empty);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging) SetSelection(Span(anchor, e.Location));
        else MoveGuide(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || !dragging) return;
        dragging = false;
        if (selection.Width < 2 || selection.Height < 2) { SetSelection(Rectangle.Empty); return; }
        Result = frozen.Clone(selection, PixelFormat.Format24bppRgb);
        Close();
    }

    Rectangle Span(Point a, Point b)
    {
        Rectangle r = Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
                                         Math.Max(a.X, b.X) + 1, Math.Max(a.Y, b.Y) + 1);
        return Rectangle.Intersect(r, new Rectangle(Point.Empty, frozen.Size));
    }

    // Repaint only what changed: both selection outlines and labels, minus the interior they share.
    void SetSelection(Rectangle next)
    {
        if (next == selection) return;
        using (var damage = new Region(Rectangle.Empty))
        {
            damage.Union(Rectangle.Inflate(selection, 2, 2));
            damage.Union(Rectangle.Inflate(next, 2, 2));
            damage.Exclude(Rectangle.Intersect(Rectangle.Inflate(selection, -2, -2), Rectangle.Inflate(next, -2, -2)));
            if (!selection.IsEmpty) damage.Union(LabelBounds(selection));
            if (!next.IsEmpty) damage.Union(LabelBounds(next));
            selection = next;
            Invalidate(damage);
        }
    }

    Rectangle LabelBounds(Rectangle s)
    {
        int y = s.Y - labelSize.Height - 4;
        if (y < 0) y = s.Y + 4;
        return new Rectangle(s.X, y, labelSize.Width, labelSize.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Rectangle clip = e.ClipRectangle;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        GraphicsState state = g.Save();
        if (!selection.IsEmpty) g.ExcludeClip(selection);
        if (!dragging)
        {
            // Keep the picture off the guide lines so each pixel is painted once: no flicker, no buffer.
            g.ExcludeClip(Vertical(guide));
            g.ExcludeClip(Horizontal(guide));
        }
        g.DrawImage(dimmed, clip, clip, GraphicsUnit.Pixel);
        g.Restore(state);
        if (!dragging)
            using (var line = new SolidBrush(Guide))
            {
                g.FillRectangle(line, Vertical(guide));
                g.FillRectangle(line, Horizontal(guide));
            }
        if (selection.IsEmpty) return;

        Rectangle bright = Rectangle.Intersect(selection, clip);
        if (!bright.IsEmpty) g.DrawImage(frozen, bright, bright, GraphicsUnit.Pixel);

        g.CompositingMode = CompositingMode.SourceOver;
        g.PixelOffsetMode = PixelOffsetMode.Default;
        using (var pen = new Pen(Accent))
            g.DrawRectangle(pen, selection.X, selection.Y, selection.Width - 1, selection.Height - 1);

        Rectangle label = LabelBounds(selection);
        using (var bg = new SolidBrush(Accent)) g.FillRectangle(bg, label);
        TextRenderer.DrawText(g, selection.Width + " × " + selection.Height, labelFont, label, Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    static Bitmap Dim(Bitmap source)
    {
        var dim = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppPArgb);
        var all = new Rectangle(0, 0, source.Width, source.Height);
        using (Graphics g = Graphics.FromImage(dim))
        using (var shade = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
        {
            g.DrawImage(source, all, all, GraphicsUnit.Pixel);
            g.FillRectangle(shade, all);
        }
        return dim;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            dimmed.Dispose();
            labelFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
