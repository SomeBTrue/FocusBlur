# FocusBlur

FocusBlur is a Windows screensaver. The current version, **v10**, places a dark frosted-glass (Acrylic-style) blur over the desktop and dims it to 20% by default. Thin continuous rainbow rain streaks fall softly behind the glass while their colors scroll from left to right.

![Dark frosted glass with rainbow rain streaks](docs/preview.png)

*The dark frosted glass and rainbow rain shared by v10 and the earlier v7. This image was rendered with v7 and does not show v10's black frame, inner shadow, or taskbar blackout.*

## Current default look (v10)

- **Dark glass and rainbow rain:** dark frosted glass with rainbow rain falling behind it.
- **Black frame:** a black frame with an inner shadow surrounds the screen.
- **Taskbar blackout:** the taskbar area turns black to reduce the risk of OLED burn-in.
- **Smooth rendering:** the drops move with sub-pixel precision at a target of 60 fps. Frames are drawn from a DIB using GDI `BitBlt`.
- **Transitions:** the screensaver fades in over 1.8 seconds. A key press, mouse click, or mouse movement fades it out over 0.7 seconds (shorter if it interrupts the fade-in).
- **Reduced OLED burn-in risk:** every column receives the same set of drops in each 10-minute window, with the order and timing shuffled per column. The hue and drift complete whole cycles in each window to spread wear evenly.

FocusBlur was made for a 5120x1440 QD-OLED. The code adapts to the size of the captured desktop and covers all connected monitors, so it can run at other resolutions. Drop size, spacing, and speed are defined in fixed pixels and are not scaled to the screen.

## Installer kit and settings

The recommended way to install FocusBlur is the [installer kit](kit/src/). It installs FocusBlur for the current user only, without administrator rights, in `%LOCALAPPDATA%\FocusBlur`. Build the kit, run `kit\FocusBlurSetup.exe`, and click **Install**.

- **Options:** grayscale, dimming, blur, border, taskbar blackout, rain intensity, rain density, rain color, and screensaver timeout.
- **Controls:** the setup window has **Install**, **Preview**, and **Uninstall** buttons.
- **Saved settings:** the screensaver reads its settings from `HKCU\Software\FocusBlur` and uses the v10 defaults when none are saved.

The kit code was written by Jarrod's local model (Mistral 5 Nano 95B via Magnitude) and reviewed and tested by ControlBot.

## Build

Windows includes the .NET Framework 4 compiler. Run these commands from the repository folder in PowerShell.

### Installer kit

```powershell
powershell -ExecutionPolicy Bypass -File .\kit\src\build.ps1
```

This creates `kit/FocusBlurSetup.exe`, which contains the screensaver built from `kit/src/FocusBlur.cs`. The root `FocusBlur.cs` is the same v10 source.

### Standalone screensaver

```powershell
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /unsafe /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:FocusBlur.scr FocusBlur.cs
```

This creates `FocusBlur.scr` in the repository folder.

### Manual installation

1. Copy `FocusBlur.scr` to `C:\Windows\System32` (requires administrator rights), or right-click `FocusBlur.scr` and choose **Install**.
2. Open Screen Saver Settings, then select **FocusBlur** and apply the change.

## Command-line modes

| Argument | Behavior |
| --- | --- |
| `/s` or no argument | Runs the fullscreen screensaver. |
| `/c` | Opens the setup and settings window. Windows uses this for the Settings button. Also accepts the `/c:<window>` form used by Windows. |
| `/p` | Exits immediately. The small preview in Screen Saver Settings is not implemented; use the **Preview** button in setup to see the current settings fullscreen. |
| `/render <outdir> [desktop.png]` | Hidden off-screen test. Saves intro, hold, exit, and sequence frames, plus timing information in `render-log.txt`. |
| `/simulate <outdir> [desktop.png]` | Hidden exposure simulation. Simulates 20 minutes (two 10-minute windows) and writes exposure statistics to `simulate-log.txt`. |
| `/presenttest <outdir> [desktop.png]` | Hidden test of the DIB presentation path in a hidden window. Writes `presenttest-log.txt`. |

`/c` launches `FocusBlurSetup.exe` from the same folder as the screensaver or, if it is not there, from `%LOCALAPPDATA%\FocusBlur\FocusBlurSetup.exe`. If setup cannot be launched, FocusBlur shows a message asking you to install `FocusBlurSetup.exe`.

`/c`, `/p`, and the test modes also accept a leading `-` instead of `/`. If no desktop image is given, or the specified image does not exist, the test modes capture the current desktop.

```powershell
Start-Process .\FocusBlur.scr -ArgumentList '/s'
Start-Process .\FocusBlur.scr -ArgumentList '/c'
Start-Process .\FocusBlur.scr -ArgumentList '/render', "$env:TEMP\FocusBlurRender" -Wait
Start-Process .\FocusBlur.scr -ArgumentList '/simulate', "$env:TEMP\FocusBlurSim", 'C:\path\to\desktop.png' -Wait
```

## Performance log

A fullscreen run writes performance information when it exits to `live-perf.log`, in the same folder as the running screensaver (`.scr`). For the installer kit, the default location is `%LOCALAPPDATA%\FocusBlur\live-perf.log`. Each run overwrites the previous log. If that folder is not writable, such as `C:\Windows\System32` without administrator rights, the log is silently skipped.

## Version history

The current version is v10, available as [FocusBlur.cs](FocusBlur.cs). The Git commits follow the development order. Past versions are listed below; most are saved in [history](history/). To compile one of those files, replace the final `FocusBlur.cs` argument of the standalone build command with the older file.

### Past versions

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
| [v7](https://github.com/SomeBTrue/FocusBlur/blob/8a9a1da/FocusBlur.cs) | Restored dark frosted glass and denser thin streak rain behind the glass. |

#### What changed in v7 (past version)

- **Dark frosted glass:** restored v3's dark frosted glass, using a single `BoxBlur(2, 3)` at 1/4 resolution (about 9.8 px blur) with the desktop dimmed to 20%.
- **Streak rain:** brought back the thin continuous streak drops of glass1, made denser with `RainStrength` 0.85 and rendered softly behind the glass.
- **Rendering and transitions:** kept smooth sub-pixel motion at a target of 60 fps, GDI BitBlt presentation from a DIB, the 1.8-second fade-in, and the 0.7-second fade-out.
- **Even wear:** in the exposure simulation, every color channel stayed within about 1.8% across columns per 10 minutes.
