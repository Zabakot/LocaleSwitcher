using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;
using WinClipboard = Windows.ApplicationModel.DataTransfer.Clipboard;

namespace LocaleSwitcher;

static partial class Program
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string AppKey = @"Software\LocaleSwitcher";
    const string AppName = "LocaleSwitcher";

    // Hotkey id = index + 1. The arg runs the action from the command line, e.g. bound to the Copilot key.
    static readonly (string setting, Keys fallback, string title, string arg, Func<Task> run)[] Actions =
    {
        ("Hotkey", Keys.Pause, "Convert layout", "--convert", ConvertSelection),
        ("TypoHotkey", Keys.Alt | Keys.End, "Fix typos", "--fix-typos", FixTypos),
    };

    static Keys HotkeyOf(int i) => (Keys)GetSetting(Actions[i].setting, (int)Actions[i].fallback);

    [STAThread]
    static void Main(string[] args)
    {
        if (args is ["--selftest"]) Environment.Exit(SelfTest());

        using var mutex = new Mutex(true, "LocaleSwitcher.SingleInstance", out bool first);
        if (!first)
        {
            // Already running: ask that instance to run the action (no window here, so focus stays put).
            int requested = Array.FindIndex(Actions, a => args is [var arg] && arg == a.arg);
            if (requested >= 0 && EventWaitHandle.TryOpenExisting(ActionEventName(requested), out var signal)) signal.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        InitAutostart();
        Application.AddMessageFilter(new HotkeyFilter());

        using var tray = new NotifyIcon { Icon = LoadIcon(), Text = AppName, Visible = true };
        var menu = new ContextMenuStrip();
        for (int i = 0; i < Actions.Length; i++)
        {
            int id = i + 1, index = i;
            if (!Register(id, HotkeyOf(i)))
                MessageBox.Show($"Could not register {Actions[i].title} hotkey {KeyName(HotkeyOf(i))} (used by another app?).", AppName);
            var item = new ToolStripMenuItem();
            void Refresh() => item.Text = $"{Actions[index].title}: {KeyName(HotkeyOf(index))} (click to change)";
            Refresh();
            item.Click += (_, _) =>
            {
                UnregisterHotKey(IntPtr.Zero, id); // so the current hotkey can be captured too
                Keys? picked = PickHotkey();
                if (picked is Keys k && Register(id, k)) SetSetting(Actions[index].setting, (int)k);
                else
                {
                    if (picked is Keys bad) MessageBox.Show($"Could not register {KeyName(bad)} (used by another app?). Keeping {KeyName(HotkeyOf(index))}.", AppName);
                    Register(id, HotkeyOf(index));
                }
                Refresh();
            };
            menu.Items.Add(item);
        }

        var guard = new ToolStripMenuItem("Warn on Enter if layout looks wrong") { Checked = GetSetting("EnterGuard", 1) == 1, CheckOnClick = true };
        var typoGuardItem = new ToolStripMenuItem("Warn on Enter if text has typos") { Checked = GetSetting("TypoGuard", 1) == 1, CheckOnClick = true };
        switchMod = ReadSwitchModifier();
        var onSwitchItem = new ToolStripMenuItem($"Convert selection on {SwitchComboName} (Windows language switch)")
            { Checked = switchMod != 0 && GetSetting("ConvertOnSwitch", 1) == 1, CheckOnClick = true, Enabled = switchMod != 0 };
        void ApplyGuards()
        {
            SetSetting("EnterGuard", guard.Checked ? 1 : 0);
            SetSetting("TypoGuard", typoGuardItem.Checked ? 1 : 0);
            if (switchMod != 0) SetSetting("ConvertOnSwitch", onSwitchItem.Checked ? 1 : 0);
            SetGuards(guard.Checked, typoGuardItem.Checked, onSwitchItem.Checked);
        }
        guard.CheckedChanged += (_, _) => ApplyGuards();
        typoGuardItem.CheckedChanged += (_, _) => ApplyGuards();
        onSwitchItem.CheckedChanged += (_, _) => ApplyGuards();
        ApplyGuards();
        onWarn = (title, text, i) => tray.ShowBalloonTip(5000, title,
            $"Did you mean: {(text.Length > 120 ? "…" + text[^120..] : text)}\nEnter again: send as is. Select + {KeyName(HotkeyOf(i))}: {Actions[i].title.ToLower()}.", ToolTipIcon.Warning);
        var autostart = new ToolStripMenuItem("Start with Windows") { Checked = IsAutostart(), CheckOnClick = true };
        autostart.CheckedChanged += (_, _) => SetAutostart(autostart.Checked);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(guard);
        menu.Items.Add(typoGuardItem);
        menu.Items.Add(onSwitchItem);
        menu.Items.Add(autostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Application.Exit());

        tray.ContextMenuStrip = menu;
        ListenForActionRequests();
        Application.Run();
        tray.Visible = false;
    }

    class HotkeyFilter : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != 0x0312) return false; // WM_HOTKEY
            int i = (int)m.WParam - 1;
            if (i >= 0 && i < Actions.Length) RunAction(Actions[i].run);
            return true;
        }
    }

    static bool busy; // a trigger can arrive again while an action awaits

    static async void RunAction(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        try { await action(); } catch (Exception ex) { Log("EX " + ex); }
        finally { busy = false; }
    }

    static string ActionEventName(int i) => $"LocaleSwitcher.Action.{Actions[i].arg}";

    // `LocaleSwitcher.exe --convert` from a second process sets a named event; run it on the UI thread.
    static void ListenForActionRequests()
    {
        var events = Actions.Select((_, i) => new EventWaitHandle(false, EventResetMode.AutoReset, ActionEventName(i))).ToArray();
        var ui = SynchronizationContext.Current!;
        new Thread(() =>
        {
            while (true) { int i = WaitHandle.WaitAny(events); ui.Post(_ => RunAction(Actions[i].run), null); }
        }) { IsBackground = true }.Start();
    }

    static Task ConvertSelection() => ReplaceSelection((text, focus) => ConvertToNext(text, focus, switchLayout: true));

    // Triggered by Windows' own language hotkey (Alt+Shift), which also fires with nothing selected:
    // Windows switches the language itself, and the copy must be harmless without a selection.
    static Task ConvertOnLanguageSwitch() => ReplaceSelection((text, focus) => ConvertToNext(text, focus, switchLayout: false), onLanguageSwitch: true);

    static string? ConvertToNext(string text, (IntPtr top, IntPtr hwnd, IntPtr layout) focus, bool switchLayout)
    {
        IntPtr[] layouts = GetLayouts();
        if (layouts.Length < 2) return null;
        IntPtr src = DetectSource(text, layouts, focus.layout);
        IntPtr dst = layouts[(Array.IndexOf(layouts, src) + 1) % layouts.Length];
        if (switchLayout)
        {
            // WM_INPUTLANGCHANGEREQUEST to the focused control's thread and its window's (they can differ)
            PostMessage(focus.hwnd, 0x0050, IntPtr.Zero, dst);
            if (focus.top != focus.hwnd) PostMessage(focus.top, 0x0050, IntPtr.Zero, dst);
        }
        return Convert(text, src, dst);
    }

    static Task FixTypos() => ReplaceSelection((text, focus) => SpellFix(text, DetectSource(text, GetLayouts(), focus.layout)));

    static int restoreVersion;  // bumped to cancel a pending clipboard restore
    static bool restorePending;
    static string? pendingSaved;

    // Copies the selection, pastes transform(selection) over it (null = leave as is), then restores the
    // clipboard text in the background. Waits are awaits, so this thread keeps pumping messages: we may own
    // the clipboard, and apps copying to it (Rider, Slack) block until our thread answers.
    static async Task ReplaceSelection(Func<string, (IntPtr top, IntPtr hwnd, IntPtr layout), string?> transform, bool onLanguageSwitch = false)
    {
        long t0 = Environment.TickCount64;
        ResetTyped(); // the text is about to change under the Enter guard's buffer
        var focus = FocusedInput();
        ReleaseModifiers();

        // ponytail: only text clipboard content is restored afterwards (anything else ends up cleared)
        // A previous action's restore may still be pending: the clipboard then holds our text, not the user's.
        string? saved = restorePending ? pendingSaved : Clipboard.ContainsText() ? Clipboard.GetText() : null;
        restorePending = false;
        restoreVersion++;
        var since = DateTimeOffset.Now;

        uint seq = GetClipboardSequenceNumber();
        // On a language switch there's usually no selection: Ctrl+C would interrupt a terminal, Ctrl+Insert doesn't.
        SendCtrl(onLanguageSwitch ? (byte)0x2D : (byte)0x43); // Ctrl+Insert / Ctrl+C
        for (int i = 0; i < 25 && GetClipboardSequenceNumber() == seq; i++) await Task.Delay(20);
        // Nothing copied (no selection) → clipboard still holds old content; don't paste that.
        string text = GetClipboardSequenceNumber() != seq && Clipboard.ContainsText() ? Clipboard.GetText() : "";
        // ponytail: "no selection" heuristic: editors (Rider, VS Code) then copy the whole line, ending in a line
        // break. Upgrade path: ask UI Automation for the selection where the app supports it.
        bool lineCopy = onLanguageSwitch && text.EndsWith('\n');
        long copied = Environment.TickCount64 - t0;
        if (text.Length == 0 && !onLanguageSwitch) Log("nothing copied (no selection, or the app ignored Ctrl+C)");
        if (text.Length > 0) ForgetFromHistory(text, since);

        string? result = text.Length > 0 && !lineCopy ? transform(text, focus) : null;
        if (result == null || result == text)
        {
            if (text.Length > 0 && !lineCopy) Log($"copied {text.Length} chars, nothing to change");
            Restore(saved, text.Length > 0);
            return;
        }

        // Served on demand, so we see who reads it and when. Let clipboard watchers (history etc.) finish
        // their burst of reads first: Rider fails to paste if anyone holds the clipboard at that moment.
        var data = new ClipWatch(Private(result));
        Clipboard.SetDataObject(data, false, 10, 50);
        await ClipboardQuiet(data, 50, 300);
        data.Reads = 0;
        SendCtrl(0x56); // Ctrl+V
        Log($"copied {text.Length} chars, pasted {result.Length} (copy {copied} ms, paste at {Environment.TickCount64 - t0} ms)");
        RestoreLater(data, saved);
    }

    // Restoring too early makes Rider (Java) report "system clipboard is unavailable": wait for the paste
    // to read our data (Java apps read on change instead, hence the cap), then for the clipboard to go quiet.
    static async void RestoreLater(ClipWatch data, string? saved)
    {
        int version = restoreVersion;
        (restorePending, pendingSaved) = (true, saved);
        for (int i = 0; i < 50 && data.Reads == 0; i++) await Task.Delay(20);
        await ClipboardQuiet(data, 100, 1000);
        if (version != restoreVersion) return; // a newer action took over, along with our saved text
        restorePending = false;
        try { Restore(saved, true); } catch (Exception ex) { Log("EX " + ex); }
    }

    // Puts the user's text back as a plain copy (replacing our on-demand data, so it outlives this app).
    static void Restore(string? saved, bool copied)
    {
        if (saved != null) Clipboard.SetDataObject(Private(saved), true, 10, 50);
        else if (copied) Clipboard.Clear(); // had no text before: don't leave the selection in it
    }

    // The hotkey's modifiers are likely still held, and Ctrl+C would arrive as e.g. Ctrl+Alt+C: release them
    // rather than wait for the user. Tap an unassigned key first so a released Alt/Win isn't a "lone" press,
    // which would open the app's menu (Rider) or Start and swallow our Ctrl+C.
    static void ReleaseModifiers()
    {
        byte[] held = new byte[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C }.Where(k => GetAsyncKeyState(k) < 0).ToArray();
        if (held.Length == 0) return;
        keybd_event(0xE8, 0, 0, 0); keybd_event(0xE8, 0, 2, 0);
        foreach (byte k in held) keybd_event(k, 0, k is 0xA3 or 0xA5 or 0x5B or 0x5C ? 3u : 2u, 0); // KEYUP (+ EXTENDEDKEY for right-side keys)
    }

    // Our own clipboard writes stay out of clipboard history (Win+V) and cloud sync.
    static DataObject Private(string text)
    {
        var data = new DataObject(DataFormats.UnicodeText, text);
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        return data;
    }

    // The target app's Ctrl+C copy does land in clipboard history; delete that one entry.
    // History is filled asynchronously, so look for it for a couple of seconds.
    static void ForgetFromHistory(string text, DateTimeOffset since) => Task.Run(async () =>
    {
        for (int i = 0; i < 8; i++)
        {
            foreach (var item in (await WinClipboard.GetHistoryItemsAsync()).Items.Where(x => x.Timestamp >= since))
                if (item.Content.Contains("Text") && await item.Content.GetTextAsync() == text)
                {
                    WinClipboard.DeleteItemFromHistory(item);
                    return;
                }
            await Task.Delay(250);
        }
    }).ContinueWith(t => Log("EX " + t.Exception), TaskContinuationOptions.OnlyOnFaulted);

    // Until nobody has read our data for quietMs and the clipboard is closed (or timeout).
    static async Task ClipboardQuiet(ClipWatch data, int quietMs, int timeoutMs)
    {
        long end = Environment.TickCount64 + timeoutMs;
        int reads = -1; long quietSince = 0;
        while (Environment.TickCount64 < end)
        {
            if (data.Reads != reads || GetOpenClipboardWindow() != 0) { reads = data.Reads; quietSince = Environment.TickCount64; }
            else if (Environment.TickCount64 - quietSince >= quietMs) return;
            await Task.Delay(10);
        }
    }

    // Forwards to a WinForms DataObject and counts reads. (Overriding DataObject.GetData doesn't see
    // reads from other processes; they come through this COM interface.)
    class ClipWatch(System.Runtime.InteropServices.ComTypes.IDataObject inner) : System.Runtime.InteropServices.ComTypes.IDataObject
    {
        public volatile int Reads;
        public void GetData(ref FORMATETC f, out STGMEDIUM m) { Reads++; inner.GetData(ref f, out m); }
        public void GetDataHere(ref FORMATETC f, ref STGMEDIUM m) { Reads++; inner.GetDataHere(ref f, ref m); }
        public int QueryGetData(ref FORMATETC f) => inner.QueryGetData(ref f);
        public int GetCanonicalFormatEtc(ref FORMATETC i, out FORMATETC o) => inner.GetCanonicalFormatEtc(ref i, out o);
        public void SetData(ref FORMATETC f, ref STGMEDIUM m, bool release) => inner.SetData(ref f, ref m, release);
        public IEnumFORMATETC EnumFormatEtc(DATADIR d) => inner.EnumFormatEtc(d);
        public int DAdvise(ref FORMATETC f, ADVF a, IAdviseSink s, out int c) => inner.DAdvise(ref f, a, s, out c);
        public void DUnadvise(int c) => inner.DUnadvise(c);
        public int EnumDAdvise(out IEnumSTATDATA e) { int r = inner.EnumDAdvise(out var x); e = x!; return r; }
    }

    // The control with keyboard focus can run on another thread than its top-level window
    // (Rider's chat is an embedded browser), and each thread has its own keyboard layout.
    static (IntPtr top, IntPtr hwnd, IntPtr layout) FocusedInput()
    {
        IntPtr top = GetForegroundWindow();
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        IntPtr hwnd = GetGUIThreadInfo(GetWindowThreadProcessId(top, IntPtr.Zero), ref info) && info.hwndFocus != 0 ? info.hwndFocus : top;
        return (top, hwnd, GetKeyboardLayout(GetWindowThreadProcessId(hwnd, IntPtr.Zero)));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize, flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public Rectangle rcCaret; // same layout as RECT: four ints
    }

    // The layout that can type the most letters of the text; ties go to the active layout.
    static IntPtr DetectSource(string text, IntPtr[] layouts, IntPtr current) =>
        layouts.OrderByDescending(l => text.Count(c => char.IsLetter(c) && VkKeyScanEx(c, l) != -1))
               .ThenByDescending(l => l == current)
               .First();

    // Re-types each character's physical key (with modifiers) on the destination layout.
    static string Convert(string text, IntPtr src, IntPtr dst)
    {
        var sb = new StringBuilder(text.Length);
        var state = new byte[256];
        var buf = new StringBuilder(8);
        foreach (char c in text)
        {
            short r = char.IsControl(c) ? (short)-1 : VkKeyScanEx(c, src);
            if (r == -1) { sb.Append(c); continue; }
            uint vk = (uint)(r & 0xFF);
            int mods = r >> 8;
            Array.Clear(state);
            if ((mods & 1) != 0) state[0x10] = 0x80; // Shift
            if ((mods & 2) != 0) state[0x11] = 0x80; // Ctrl
            if ((mods & 4) != 0) state[0x12] = 0x80; // Alt
            buf.Clear();
            // flag 4: don't touch kernel keyboard state (dead keys)
            int n = ToUnicodeEx(vk, MapVirtualKeyEx(vk, 0, dst), state, buf, buf.Capacity, 4, dst);
            sb.Append(n > 0 ? buf.ToString(0, n) : c.ToString());
        }
        return sb.ToString();
    }

    static IntPtr[] GetLayouts()
    {
        var list = new IntPtr[GetKeyboardLayoutList(0, null)];
        GetKeyboardLayoutList(list.Length, list);
        return list;
    }

    static void SendCtrl(byte key)
    {
        uint ext = key == 0x2D ? 1u : 0u; // Insert is an extended key; without the flag it's Numpad 0
        keybd_event(0x11, 0, 0, 0);
        keybd_event(key, 0, ext, 0);
        keybd_event(key, 0, ext | 2, 0);
        keybd_event(0x11, 0, 2, 0);
    }

    // Errors only: a silent catch here once hid a clipboard deadlock.
    static void Log(string m) => File.AppendAllText(Path.Combine(Path.GetTempPath(), "LocaleSwitcher.log"), $"{DateTime.Now:HH:mm:ss.fff} {m}\n");

    static int GetSetting(string name, int fallback)
    {
        using var app = Registry.CurrentUser.OpenSubKey(AppKey);
        return app?.GetValue(name) is int v ? v : fallback;
    }

    static void SetSetting(string name, int value)
    {
        using var app = Registry.CurrentUser.CreateSubKey(AppKey);
        app.SetValue(name, value);
    }

    static string KeyName(Keys k) => new KeysConverter().ConvertToString(k) ?? k.ToString();

    static bool Register(int id, Keys k)
    {
        uint mods = 0x4000; // MOD_NOREPEAT
        if (k.HasFlag(Keys.Alt)) mods |= 1;
        if (k.HasFlag(Keys.Control)) mods |= 2;
        if (k.HasFlag(Keys.Shift)) mods |= 4;
        return RegisterHotKey(IntPtr.Zero, id, mods, (uint)(k & Keys.KeyCode));
    }

    // ponytail: Win-key combos not supported (WinForms Keys has no Win modifier)
    static Keys? PickHotkey()
    {
        Keys? result = null;
        using var form = new Form
        {
            Text = $"{AppName} - change hotkey", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(340, 70), MaximizeBox = false, MinimizeBox = false, TopMost = true, KeyPreview = true,
        };
        form.Controls.Add(new Label { Text = "Press the new key or combination.\nEsc to cancel.", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter });
        form.KeyDown += (_, e) =>
        {
            e.SuppressKeyPress = true;
            if (e.KeyCode is Keys.ShiftKey or Keys.ControlKey or Keys.Menu or Keys.LWin or Keys.RWin) return; // wait for the real key
            if (e.KeyData != Keys.Escape) result = e.KeyData;
            form.Close();
        };
        form.ShowDialog();
        return result;
    }

    static void InitAutostart()
    {
        // First run: enable autostart by default. Later runs: keep the path fresh if enabled.
        using var app = Registry.CurrentUser.OpenSubKey(AppKey);
        if (app == null) { Registry.CurrentUser.CreateSubKey(AppKey).Dispose(); SetAutostart(true); }
        else if (IsAutostart()) SetAutostart(true);
    }

    static bool IsAutostart()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        return run?.GetValue(AppName) != null;
    }

    static void SetAutostart(bool on)
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) run.SetValue(AppName, $"\"{Environment.ProcessPath}\"");
        else run.DeleteValue(AppName, false);
    }

    static Icon LoadIcon()
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("app.ico")!;
        return new Icon(stream, SystemInformation.SmallIconSize); // pick the tray-sized frame, not a downscaled 32px
    }

    // Exit code 0 = pass. Needs en-US and uk-UA layouts installed; skips (0) otherwise.
    static int SelfTest()
    {
        IntPtr[] layouts = GetLayouts();
        IntPtr en = layouts.FirstOrDefault(l => (l & 0xFFFF) == 0x0409);
        IntPtr uk = layouts.FirstOrDefault(l => (l & 0xFFFF) == 0x0422);
        if (en == 0 || uk == 0) return 0;
        var keys = "ghbdsn cdsn".Select(c => ((uint)(VkKeyScanEx(c, en) & 0xFF), false)).ToList();
        LoadSpellCheckers();
        bool ok = DetectSource("ghbdsn", layouts, uk) == en
               && DetectSource("руддщ", layouts, en) == uk
               && Convert("Ghbdsn cdsn!", en, uk) == "Привіт світ!"
               && Convert("Руддщ", uk, en) == "Hello";
        ok = ok && Render(keys, uk) == "привіт світ"
                && LooksWrong(Render(keys, en), en, Render(keys, uk), uk)    // "ghbdsn cdsn" is really "привіт світ"
                && FindBetterLayout(keys, en) == "привіт світ"
                && FindBetterLayout(keys, uk) == null                       // typed in uk it's real Ukrainian
                && !LooksWrong("hello world", en, "руддщ цщкдв", uk)        // correct English stays
                && !LooksWrong("привіт світ", uk, "ghbdsn cdsn", en);       // correct Ukrainian stays
        ok = ok && SpellFix("I hav a pen", en) == "I have a pen"
                && SpellFix("Привт, як справи? Все добрре", uk) == "Привіт, як справи? Все добре"
                && SpellFix("the the book", en) == "the book";
        var typo = "i hav a pen".Select(c => ((uint)(VkKeyScanEx(c, en) & 0xFF), false)).ToList();
        (layoutGuard, typoGuard) = (true, false);
        ok = ok && Diagnose(keys, en) == ("Wrong keyboard layout?", "привіт світ", 0)
                && Diagnose(typo, en) == null;                               // typo guard off
        typoGuard = true;
        ok = ok && Diagnose(keys, en)?.action == 0                          // wrong layout wins over typos
                && Diagnose(typo, en) == ("Typos?", "i have a pen", 1);
        // Alt+Shift gesture: fires on release only if nothing else was pressed in between.
        switchMod = 0x12;
        bool Feed(params (uint vk, bool down, bool shift, bool alt)[] events) => events.Select(e => SwitchGestureStep(e.vk, e.down, e.shift, e.alt)).ToList().Contains(true);
        ok = ok && Feed((0xA4, true, false, false), (0xA0, true, false, true), (0xA0, false, true, true))             // Alt, Shift, release
                && Feed((0xA0, true, false, false), (0xA4, true, true, false), (0xA4, false, true, true))             // Shift, Alt, release
                && !Feed((0xA4, true, false, false), (0xA0, true, false, true), (0x41, true, true, true), (0xA0, false, true, true)) // Alt+Shift+A
                && !Feed((0xA0, true, false, false), (0x41, true, true, false), (0xA0, false, true, false));          // plain Shift+A
        return ok ? 0 : 1;
    }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr pid);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] static extern int GetKeyboardLayoutList(int n, IntPtr[]? list);
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern IntPtr GetOpenClipboardWindow();
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern short VkKeyScanEx(char c, IntPtr hkl);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyEx(uint code, uint type, IntPtr hkl);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, StringBuilder buf, int len, uint flags, IntPtr hkl);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, int extra);
}
