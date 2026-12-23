# MoSnip

A tiny Windows snipping tool that's there the moment you press the key.

![MoSnip: a Miami sunset with one part of it selected](manual/hero.png)

[**Download**](https://github.com/MohalesD/mosnip-app/archive/refs/heads/main.zip) · [Try the interactive manual](https://mohales-deis.vercel.app/playthings/mosnip/) · [MIT license](LICENSE)

## Why

I take screenshots all day: slides in webinars, bugs in things I'm building. The built-in tool kept opening late, or not at all, and it was worst in webinars. So I made the one I wanted, working with Claude Code. The rule was speed first, then a light footprint, then looks.

One reading each on my laptop: Windows Snipping Tool was using 208 MB of memory; MoSnip waits at about 37 MB. The whole program is one 62 KB file.

## What it does

| Keys | Snip |
|---|---|
| Print Screen, or F8 | Drag over any area |
| Ctrl + either key | The same area again |
| Shift + either key | The whole screen |
| Alt + either key | The active window |

- **Every snip** goes to the clipboard and to a dated folder in `Pictures\Snips`.
- **Mark up** with pen, highlighter, shapes, arrow and text. It saves as you draw.
- **Auto-capture** watches the slide in a webinar and saves the window each time the slide changes. No AI: it compares a tiny greyscale copy once a second. It reads the window itself, so nothing on top of it gets into a shot.
- **Tidy a session** finds slides captured several times as they filled up, keeps the fullest and moves the rest to a `Set aside` folder. It never deletes.
- **Sessions** keep a webinar's shots in one named folder.

## Install

Windows 10 or 11. There's no ready-made program to trust: your PC builds it from the code here, with the C# compiler that comes with Windows.

1. [Download the ZIP](https://github.com/MohalesD/mosnip-app/archive/refs/heads/main.zip), right-click it and choose **Extract All**.
2. Open the folder and double-click **install.cmd**. If Windows warns you, that's because the file came from the internet. You can open it in Notepad first to see what it does.

That builds it, installs it to `%LOCALAPPDATA%\MoSnip`, adds shortcuts and starts it with Windows. If Print Screen still opens Snipping Tool, turn off Settings > Accessibility > Keyboard > "Use the Print screen key to open screen capture".

## Files

| File | What it is |
|---|---|
| `MoSnip.cs` | The whole app: C#, Windows Forms, .NET Framework 4.8 |
| `build.cmd` | Compiles it |
| `install.cmd` | Builds, installs and starts it |
| `make-icon.ps1`, `make-shortcuts.ps1` | Draw the icon, create the shortcuts |
| `manual/` | The one-page manual, as a web page and a PDF |

## Privacy

No account and no network code. Snips stay on your PC. To catch Win + Shift + S, MoSnip listens for that key combination; the code is `SnipKeyHook` in `MoSnip.cs`.

## Remove it

Exit MoSnip from its menu, then delete `%LOCALAPPDATA%\MoSnip`, its two shortcuts, and the `MoSnip` entry under Settings > Apps > Startup. Your snips stay in `Pictures\Snips`.

## Credit

Created by **[Mohales Deis](https://www.linkedin.com/in/mohalesdeis)** in Miami, December 2026, working with Claude Code. It's named after me.

Copyright (c) 2026 Mohales Deis. [MIT license](LICENSE): use it, change it, share it, sell it. Just keep the copyright notice with it.
