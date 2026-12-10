using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace LocaleSwitcher;

// Blocks the first Enter on text that reads better in another layout ("ghbdsn" → "привіт")
// or, if enabled, on text with typos.
// Remembers physical keys (not chars) so the same keystrokes can be re-rendered in every layout.
// The keystroke buffer lives only in memory and is never logged.
static partial class Program
{
    static readonly List<(uint vk, bool shift)> typed = new();
    static IntPtr typedIn; // foreground window the buffer belongs to
    static bool armed;     // already warned: the next Enter goes through
    static IntPtr hook;
    static readonly HookProc hookProc = OnKey; // must stay referenced while the native hook is installed
    static bool layoutGuard, typoGuard, convertOnSwitch;
    static int switchMod;   // VK paired with Shift in Windows' language hotkey: Alt (0x12) or Ctrl (0x11); 0 = none
    static bool comboClean; // both keys of that combo are down and nothing else was pressed since
    static Action<string, string, int>? onWarn; // (title, suggestion, index of the Actions entry that fixes it)
    static readonly Dictionary<int, ISpellChecker?> checkers = new();
    static SynchronizationContext? ui;

    static void SetGuards(bool layout, bool typos, bool onSwitch)
    {
        (layoutGuard, typoGuard, convertOnSwitch) = (layout, typos, onSwitch);
        bool on = layout || typos || onSwitch;
        if (on && checkers.Count == 0) LoadSpellCheckers();
        ui ??= new WindowsFormsSynchronizationContext();
        if (on && hook == 0) hook = SetWindowsHookEx(13, hookProc, GetModuleHandle(null), 0); // WH_KEYBOARD_LL
        else if (!on && hook != 0) { UnhookWindowsHookEx(hook); hook = 0; }
    }

    static void ResetTyped() { typed.Clear(); armed = false; }

    static IntPtr OnKey(int code, IntPtr msg, IntPtr data)
    {
        bool keyDown = msg == 0x100 || msg == 0x104;                // WM_KEYDOWN, WM_SYSKEYDOWN
        bool keyUp = msg == 0x101 || msg == 0x105;
        bool injected = (Marshal.ReadInt32(data, 8) & 0x10) != 0;   // ours (Ctrl+C/V) or other tools
        if (code >= 0 && (keyDown || keyUp) && !injected)
        {
            try
            {
                uint vk = (uint)Marshal.ReadInt32(data);
                if (convertOnSwitch && SwitchGestureStep(vk, keyDown, GetAsyncKeyState(0x10) < 0, switchMod != 0 && GetAsyncKeyState(switchMod) < 0))
                    ui?.Post(_ => RunAction(ConvertOnLanguageSwitch), null);
                if (keyDown && (layoutGuard || typoGuard) && HandleKeyDown(vk)) return 1; // 1 = swallow the key
            }
            catch (Exception ex) { Log("EX " + ex); }
        }
        return CallNextHookEx(0, code, msg, data);
    }

    // Windows' language hotkey (HKCU\Keyboard Layout\Toggle): "1" or unset = Alt+Shift, "2" = Ctrl+Shift.
    static int ReadSwitchModifier()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Toggle");
        return ((key?.GetValue("Language Hotkey") ?? key?.GetValue("Hotkey")) as string) switch { null or "1" => 0x12, "2" => 0x11, _ => 0 };
    }

    static string SwitchComboName => switchMod switch { 0x12 => "Alt+Shift", 0x11 => "Ctrl+Shift", _ => "language switch" };

    // Fed every real key event. True when the language combo is released with nothing else pressed in
    // between, which is exactly when Windows switches the language.
    static bool SwitchGestureStep(uint vk, bool down, bool shiftHeld, bool modHeld)
    {
        if (switchMod == 0) return false;
        bool isShift = vk is 0x10 or 0xA0 or 0xA1;
        bool isMod = switchMod == 0x12 ? vk is 0x12 or 0xA4 or 0xA5 : vk is 0x11 or 0xA2 or 0xA3;
        if (down)
        {
            if (isShift && modHeld || isMod && shiftHeld) comboClean = true;
            else if (!isShift && !isMod) comboClean = false;
            return false;
        }
        if (!(isShift || isMod) || !comboClean) return false;
        comboClean = false;
        return true;
    }

    static bool HandleKeyDown(uint vk)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg != typedIn) { ResetTyped(); typedIn = fg; }
        if (vk is 0x10 or 0x11 or 0x12 or 0x14 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5) return false; // lone modifiers

        static bool Down(int k) => GetAsyncKeyState(k) < 0;
        if (Down(0x11) || Down(0x12) || Down(0x5B) || Down(0x5C)) { ResetTyped(); return false; } // shortcuts edit text unseen
        bool shift = Down(0x10);
        if (vk == 0x0D && !shift) return CheckEnter(fg);

        armed = false;
        switch (vk)
        {
            case 0x08: if (typed.Count > 0) typed.RemoveAt(typed.Count - 1); break; // Backspace
            case 0x0D: typed.Add((0x20, false)); break;                             // Shift+Enter: line break, acts as space
            case 0x09 or 0x1B or (>= 0x21 and <= 0x28) or 0x2E: typed.Clear(); break; // caret moved: buffer no longer matches
            default: typed.Add((vk, shift)); if (typed.Count > 300) typed.RemoveAt(0); break;
        }
        return false;
    }

    // The spell checker is out-of-process COM, which Windows forbids inside a low-level hook
    // (RPC_E_CANTCALLOUT_ININPUTSYNCCALL). So: swallow Enter, check after the hook returns,
    // then either warn or replay Enter (injected, so this hook ignores it).
    static bool CheckEnter(IntPtr fg)
    {
        if (armed || typed.Count == 0 || ui == null) { ResetTyped(); return false; }
        var keys = typed.ToList();
        IntPtr current = FocusedInput().layout;
        ui.Post(_ =>
        {
            (string, string, int)? issue = null;
            try { issue = Diagnose(keys, current); }
            catch (Exception ex) { Log("EX " + ex); }
            if (issue is var (title, suggestion, action)) { armed = true; onWarn?.Invoke(title, suggestion, action); }
            else { ResetTyped(); keybd_event(0x0D, 0, 0, 0); keybd_event(0x0D, 0, 2, 0); }
        }, null);
        return true;
    }

    static (string title, string suggestion, int action)? Diagnose(List<(uint vk, bool shift)> keys, IntPtr current)
    {
        if (layoutGuard && FindBetterLayout(keys, current) is { } alt) return ("Wrong keyboard layout?", alt, 0);
        if (!typoGuard) return null;
        string text = Render(keys, current);
        string fixedText = SpellFix(text, current);
        return fixedText != text ? ("Typos?", fixedText, 1) : null;
    }

    // The text these keys produce in a layout that reads better than the active one, or null.
    static string? FindBetterLayout(List<(uint vk, bool shift)> keys, IntPtr current)
    {
        string text = Render(keys, current);
        return GetLayouts().Where(l => l != current).Select(l => (l, alt: Render(keys, l)))
            .FirstOrDefault(x => LooksWrong(text, current, x.alt, x.l)).alt;
    }

    static string Render(List<(uint vk, bool shift)> keys, IntPtr hkl)
    {
        var sb = new StringBuilder();
        var state = new byte[256];
        var buf = new StringBuilder(8);
        foreach (var (vk, shift) in keys)
        {
            state[0x10] = shift ? (byte)0x80 : (byte)0;
            buf.Clear();
            int n = ToUnicodeEx(vk, MapVirtualKeyEx(vk, 0, hkl), state, buf, buf.Capacity, 4, hkl);
            if (n > 0 && !char.IsControl(buf[0])) sb.Append(buf.ToString(0, n));
        }
        return sb.ToString();
    }

    // Wrong when the typed text is mostly non-words and the other layout's version has more real words.
    static bool LooksWrong(string text, IntPtr layout, string alt, IntPtr altLayout) =>
        SpellScore(text, layout) is (int words, int ok) && SpellScore(alt, altLayout) is (_, int altOk)
        && words > 0 && altOk > ok && ok * 2 < words;

    // Must run outside the hook: COM activation fails inside a low-level hook callback (E_UNEXPECTED).
    // ponytail: layouts added while running get no checker until restart
    static void LoadSpellCheckers()
    {
        var factory = (ISpellCheckerFactory)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC"))!)!;
        foreach (int lang in GetLayouts().Select(l => (int)(l & 0xFFFF)).Distinct())
        {
            string tag = new CultureInfo(lang).Name;
            checkers[lang] = factory.IsSupported(tag) ? factory.CreateSpellChecker(tag) : null;
        }
    }

    // (words, correctly spelled words) via the Windows spell checker; null if the language has no dictionary.
    static (int words, int correct)? SpellScore(string s, IntPtr hkl)
    {
        if (checkers.GetValueOrDefault((int)(hkl & 0xFFFF)) is not { } checker) return null;
        int words = Regex.Count(s, @"\p{L}[\p{L}'’]*\p{L}");
        int errors = 0;
        for (var e = checker.Check(s); e.Next(out _) == 0;) errors++;
        return (words, Math.Max(0, words - errors));
    }

    // Replaces each misspelling with Windows' own fix: its autocorrection, or the top suggestion.
    static string SpellFix(string text, IntPtr hkl)
    {
        if (checkers.GetValueOrDefault((int)(hkl & 0xFFFF)) is not { } checker) return text;
        var errors = new List<ISpellingError>();
        for (var e = checker.Check(text); e.Next(out var err) == 0;) errors.Add(err!);
        var sb = new StringBuilder(text);
        foreach (var err in errors.OrderByDescending(x => x.StartIndex)) // from the end so earlier indices stay valid
        {
            int start = (int)err.StartIndex, len = (int)err.Length;
            string? fix = err.CorrectiveAction switch
            {
                1 => FirstSuggestion(checker, text.Substring(start, len)),
                2 => err.Replacement,
                3 => "", // repeated word
                _ => null,
            };
            if (fix == null) continue;
            if (fix == "" && start > 0 && text[start - 1] == ' ') { start--; len++; } // don't leave a double space
            sb.Remove(start, len).Insert(start, fix);
        }
        return sb.ToString();
    }

    static string? FirstSuggestion(ISpellChecker checker, string word)
    {
        var first = new string[1];
        return checker.Suggest(word).Next(1, first, IntPtr.Zero) == 0 ? first[0] : null;
    }

    [ComImport, Guid("8E018A9D-2415-4677-BF08-794EA61F94BB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISpellCheckerFactory
    {
        void _SupportedLanguages(); // vtable slot, unused
        [return: MarshalAs(UnmanagedType.Bool)] bool IsSupported([MarshalAs(UnmanagedType.LPWStr)] string tag);
        ISpellChecker CreateSpellChecker([MarshalAs(UnmanagedType.LPWStr)] string tag);
    }

    [ComImport, Guid("B6FD0B71-E2BC-4653-8D05-F197E412770B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISpellChecker
    {
        void _LanguageTag(); // vtable slot, unused
        IEnumSpellingError Check([MarshalAs(UnmanagedType.LPWStr)] string text);
        System.Runtime.InteropServices.ComTypes.IEnumString Suggest([MarshalAs(UnmanagedType.LPWStr)] string word);
    }

    [ComImport, Guid("B7C82D61-FBE8-4B47-9B27-6C0D2E0DE0A3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISpellingError
    {
        uint StartIndex { get; }
        uint Length { get; }
        int CorrectiveAction { get; } // 1 = get suggestions, 2 = replace, 3 = delete
        string Replacement { [return: MarshalAs(UnmanagedType.LPWStr)] get; }
    }

    [ComImport, Guid("803E3BD4-2828-4410-8290-418D1D73C762"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumSpellingError
    {
        [PreserveSig] int Next(out ISpellingError? error); // S_OK = 0, S_FALSE = done
    }

    delegate IntPtr HookProc(int code, IntPtr msg, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr msg, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);
}
