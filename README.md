# FocusBlur

FocusBlur is a Windows screensaver that places a dark frosted-glass (Acrylic-style) blur over the desktop and dims it to 20%. Behind the glass, thin continuous rainbow rain streaks fall softly while their colors scroll from left to right.

![FocusBlur preview](docs/preview.png)

- **Smooth rendering:** the drops move with sub-pixel precision at a target of 60 fps. Frames are drawn from a DIB using GDI `BitBlt`.
- **Transitions:** the screensaver fades in over 1.8 seconds. A key press, mouse click, or mouse movement fades it out over 0.7 seconds (shorter if it interrupts the fade-in).
- **Reduced OLED burn-in risk:** every column receives the same set of drops in each 10-minute window, with the order and timing shuffled per column. The hue and drift complete whole cycles in each window to spread wear evenly.

FocusBlur was made for a 5120x1440 QD-OLED. The code adapts to the size of the captured desktop and covers all connected monitors, so it can run at other resolutions. Drop size, spacing, and speed are defined in fixed pixels and are not scaled to the screen.

## What's new in v7

- **Dark frosted glass:** restores v3's dark frosted glass, using a single `BoxBlur(2, 3)` at 1/4 resolution (about 9.8 px blur) with the desktop dimmed to 20%.
- **Streak rain:** brings back the thin continuous streak drops of glass1, made denser with `RainStrength` 0.85 and rendered softly behind the glass.
- **Rendering and transitions:** keeps smooth sub-pixel motion at a target of 60 fps, GDI BitBlt presentation from a DIB, the 1.8-second fade-in, and the 0.7-second fade-out.
- **Even wear:** in the exposure simulation, every color channel stays within about 1.8% across columns per 10 minutes.
- **Build:** the build command is unchanged.

## What's new in v10

- **Dark glass and rainbow rain:** the default look is dark frosted glass with rainbow rain falling behind it.
- **Black frame:** a black frame with an inner shadow surrounds the screen.
- **Taskbar blackout:** the taskbar area turns black to reduce the risk of OLED burn-in.
- **Settings:** the screensaver reads its settings from `HKCU\Software\FocusBlur` and uses the v10 defaults when none are saved.

## Installer kit

The [installer kit](kit/src/) installs FocusBlur for the current user only, without administrator rights.

- **Options:** grayscale, dimming, blur, border, taskbar blackout, rain intensity, rain density, rain color, and screensaver timeout.
- **Controls:** the setup window has **Install**, **Preview**, and **Uninstall** buttons.
- **Current behavior:** `/c` opens the setup window. The performance log is now written to `live-perf.log` next to the running screensaver.

Build the kit from the repository folder in PowerShell with `kit/src/build.ps1`. This creates `kit/FocusBlurSetup.exe`, which contains the screensaver:

```powershell
powershell -ExecutionPolicy Bypass -File .\kit\src\build.ps1
```

The kit code was written by Jarrod's local model (Mistral 5 Nano 95B via Magnitude) and reviewed and tested by ControlBot.

## Build

Windows includes the .NET Framework 4 compiler. Run this from the repository folder in PowerShell:

```powershell
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /unsafe /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:FocusBlur.scr FocusBlur.cs
```

## Install

1. Copy `FocusBlur.scr` to `C:\Windows\System32` (requires administrator rights), or right-click `FocusBlur.scr` and choose **Install**.
2. Open Screen Saver Settings, then select **FocusBlur** and apply the change.

To run it directly without installing, use:

```powershell
Start-Process .\FocusBlur.scr -ArgumentList '/s'
```

## Command-line modes

| Argument | Behavior |
| --- | --- |
| `/s` or no argument | Runs the fullscreen screensaver. |
| `/c` | Opens a dialog saying there are no settings. Windows uses this for the Settings button. |
| `/p` | Exits immediately. The small preview in Screen Saver Settings is not implemented. |
| `/render <outdir> [desktop.png]` | Hidden off-screen test. Saves intro, hold, exit, and sequence frames, plus timing information in `render-log.txt`. |
| `/simulate <outdir> [desktop.png]` | Hidden exposure simulation. Simulates 20 minutes (two 10-minute windows) and writes exposure statistics to `simulate-log.txt`. |
| `/presenttest <outdir> [desktop.png]` | Hidden test of the DIB presentation path in a hidden window. Writes `presenttest-log.txt`. |

The test modes also accept a leading `-` instead of `/`, and `/c` and `/p` do as well. If no desktop image is given, or the specified image does not exist, the test modes capture the current desktop.

```powershell
Start-Process .\FocusBlur.scr -ArgumentList '/render', "$env:TEMP\FocusBlurRender" -Wait
Start-Process .\FocusBlur.scr -ArgumentList '/simulate', "$env:TEMP\FocusBlurSim", 'C:\path\to\desktop.png' -Wait
```

A fullscreen run writes performance information when it exits to a fixed path: `C:\Users\true\Documents\FocusBlur\live-perf.log`. Each run overwrites the previous log. If that directory does not exist or is not writable, the log is silently skipped. To change the location, edit `PerfLogPath` in `FocusBlur.cs` and rebuild.

## Version history

The Git commits follow the development order. Older versions are also saved in [history](history/); replace the final `FocusBlur.cs` argument of the build command with an older file to compile that version.

| Version | Description |
| --- | --- |
| [v1](history/FocusBlur_v1.cs) | Blurred and dimmed desktop only. |
| [hex](history/FocusBlur_hex.cs) | Added Matrix-style falling hexadecimal characters. |
| [rain](history/FocusBlur_rain.cs) | Replaced the characters with soft rainbow rain. |
| [glass1](history/FocusBlur_glass1.cs) | Added frosted glass, exposure-balanced rain, and off-screen render and simulation modes. |
| [glass2](history/FocusBlur_glass2.cs) | Improved rendering performance and used precomputed frames for fades. |
| [glass3](history/FocusBlur_glass3.cs) | Switched to larger square raindrops and cyclic drift across the screen. |
| [glass4](history/FocusBlur_glass4.cs) | Added smooth sub-pixel motion and tapered raindrop trails. |
| [glass5](history/FocusBlur_glass5.cs) | Added direct GDI presentation from a DIB and live performance logging. |
| [v6](history/FocusBlur_glass6.cs) | Added continuous teardrop-shaped rain and an adjusted hue cycle. |
| v7 (current) | Current [FocusBlur.cs](FocusBlur.cs), with v3 dark frosted glass and denser thin streak rain behind the glass. |
