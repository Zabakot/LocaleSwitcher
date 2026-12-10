# LocaleSwitcher

A small Windows tray app for people who type in more than one keyboard layout.

- **Convert layout** (default `Pause`): select text typed in the wrong layout (`ghbdsn`) and press the hotkey — it becomes `привіт`, and the input language switches to the next layout.
- **Fix typos** (default `Alt+End`): select text and press the hotkey — misspellings are replaced using the Windows spell checker.
- **Convert on Alt+Shift**: select text and press Windows' own language-switch combo (Alt+Shift or Ctrl+Shift) — the selection is converted while Windows switches the language. With nothing selected it's just a normal language switch.
- **Warn on Enter**: if the text you are about to send looks like the wrong layout (or has typos), the first Enter is blocked and a notification shows what you probably meant. Press Enter again to send as is.

Everything is configured from the tray icon: both hotkeys, Alt+Shift conversion, the two Enter warnings, and *Start with Windows*.

### Command line

With the app running, `LocaleSwitcher.exe --convert` or `LocaleSwitcher.exe --fix-typos` runs that action on the current selection and exits immediately. Use it to bind actions to keys other tools manage, e.g. the Copilot key via AntiPilot or PowerToys.

## Requirements

- Windows 10 (2004) or newer
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- At least two keyboard layouts; Enter warnings and typo fixing need the Windows spell checker for those languages (installed with the language's typing features)

## Install

Download the zip from [Releases](../../releases), extract anywhere and run `LocaleSwitcher.exe`. It enables *Start with Windows* on first run (toggle it in the tray menu).

## Build

```
dotnet build -c Release
bin\Release\net10.0-windows10.0.19041.0\LocaleSwitcher.exe --selftest   # exit code 0 = pass
```

The self-test needs the en-US and uk-UA layouts installed; it passes trivially otherwise.

## Privacy

The Enter warnings use a low-level keyboard hook. Keystrokes are kept in memory for the current input only, are never written to disk or sent anywhere. The log at `%TEMP%\LocaleSwitcher.log` contains errors and timings only, never typed text.
