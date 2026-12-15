# DriftWall

[![Build and test](https://github.com/SVerma2696/DriftWall/actions/workflows/ci.yml/badge.svg)](https://github.com/SVerma2696/DriftWall/actions/workflows/ci.yml) [![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

DriftWall is a small, free, open-source Windows app that plays a GIF or video as your desktop wallpaper, behind your desktop icons. It is an independent project and is not affiliated with Wallpaper Engine.

There is no store or marketplace. You bring your own clips. See [Where to find wallpapers](#where-to-find-wallpapers) and [Tools to make your own](#tools-to-make-your-own) below.

<!--
Screenshots: take two pictures and save them as docs/screenshots/library.png and docs/screenshots/desktop.png,
then delete this comment and the two lines below it will show up.
![DriftWall library](docs/screenshots/library.png)
![A moving wallpaper behind the desktop icons](docs/screenshots/desktop.png)
-->

## Features

**Playing**
- GIFs and videos behind your desktop icons, on Windows 10 and Windows 11 (including the new desktop layout in Windows 11 24H2 and later). If DriftWall can't find a safe spot behind the icons, it shows a message instead of covering them.
- One wallpaper across all screens, the same one on every screen, or a different one on each screen.
- Fit modes: Fill, Fit, Stretch, Center.
- Optional smooth loops (off by default, because it runs two players at once): the players take turns, so there is no hiccup when a video jumps back to the start. Fixing the loop in the file itself with **Fix the loop** uses less memory.
- Optional [mpv](#optional-mpv-video-player) player for perfect loops, more formats, and light GIF playback.
- Correct playback of "optimized" GIFs (the kind that only store the part of each frame that changed), at full speed (up to 50 frames a second). Big GIFs are shrunk to fit a memory limit you pick on the **Playback** tab (512 MB by default, shared by all screens).

**Resting (saves power)**
- Rests when a window is maximized or an app or game is full-screen, per screen.
- Closes the player completely while the PC is locked or the screen is off, so it uses no memory.
- Battery: rest whenever unplugged, rest below a battery level you choose, rest when Energy Saver is on, or play a lighter 720p / 15 fps copy on battery.
- Respects Windows' **Animation effects** setting (Settings → Accessibility → Visual effects).
- Can leave the last frame behind as your normal Windows wallpaper when it stops, so the desktop never jumps back to the old picture.
- Reacts to Windows events right away, instead of checking every few seconds.

**Library**
- Thumbnails, drag and drop (files or whole folders), double-click to apply, right-click menu.
- **Remove from library** (button, right-click, or the Delete key) works on several wallpapers at once, and has an **Undo** button. It only takes them off DriftWall's list: your files are never deleted, moved, or renamed. DriftWall can also delete the copies it made itself (optimized copies and loops), but only inside its own "made" folder.
- Watched folders: new clips you drop into a folder appear automatically, once they have finished copying.
- Files on a USB drive or in OneDrive that are not available stay in the library, marked **Missing**.
- Moved a file? **Locate file…** points the wallpaper at its new spot and keeps its credit, license, and screens. Files you add, drop, or put in a watched folder with the same name and size as a missing wallpaper are re-linked automatically, and **Look for missing files…** searches a folder for them.
- Optional: remove wallpapers that have been missing for more than a number of days you choose (off by default).
- Shuffle every N minutes, or a day wallpaper and a night wallpaper that switch at sunrise and sunset (worked out offline from your latitude and longitude) or at fixed times.
- Credit, license, and source fields for each clip.

**Tools** (need the free [FFmpeg](https://ffmpeg.org), see below)
- **Optimize for my PC**: makes a copy sized for your screen, at the clip's own frame rate (30 fps at most), with no sound, plus a light copy for battery time. GIFs become MP4s, which use far less memory. Phone videos stay the right way up.
- **Fix the loop**: crossfade the end into the start, or play forward then backward, so any clip loops with no jump. Forward-then-backward needs the whole clip in memory, so long clips are shrunk, and very long ones (over about 20 seconds) are refused.
- **Measure how heavy it is**: plays the wallpaper for 10 seconds and labels it Light, Medium, or Heavy.
- **Packs**: export a clip with its credit and license as a .zip to share on GitHub, Reddit, or Discord, and import packs from others.

**App**
- Lives in the system tray. Closing the window keeps the wallpaper playing.
- Optional start with Windows (quietly, in the tray). If the desktop isn't ready at sign-in, DriftWall keeps trying quietly.
- Only one copy runs at a time.
- No account, no internet, no telemetry. Portable mode for USB sticks.
- Dark Windows 11 look, including the title bar.

## Requirements

- Windows 10 or 11 (64-bit; an ARM64 build is also possible).
- To build from source: the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). .NET 10 is supported until November 2028.
- For videos: MP4 with H.264 video works on every Windows PC. WebM, MOV, MKV, and AVI only play if Windows has the right codec, or if you use mpv.

## Build and run

You don't need Rust or Node.

1. Install the .NET 10 SDK, for example by typing `winget install Microsoft.DotNet.SDK.10` in a terminal.
2. Open this folder in Visual Studio, or in a terminal such as VS Code's.
3. Run it:

   ```powershell
   dotnet run
   ```

### Make the .exe

**One big file that works on any PC** (about 60 MB, includes .NET):

```powershell
dotnet publish .\DriftWall.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

**A small file** (under 1 MB) that needs the free [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) installed:

```powershell
dotnet publish .\DriftWall.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

The .exe ends up in `bin\Release\net10.0-windows\win-x64\publish\`. `publish.ps1` does the same thing (`.\publish.ps1` or `.\publish.ps1 -Small`), but PowerShell may block scripts, so typing the command is often easier.

Because the .exe isn't signed, Windows SmartScreen may warn you the first time you run it: choose **More info → Run anyway**.

## Use

1. Start DriftWall and choose **Add files…**, or drag GIFs and videos into the window.
2. Pick a clip, choose where to show it under **Show on**, and press **Set as wallpaper** (or just double-click it).
3. Look through the **Playback**, **Power & pausing**, and **App** tabs to set it up the way you like.

Closing the window keeps the wallpaper playing in the tray. Right-click the tray icon (or press **Exit**) to quit completely. **Stop wallpaper** brings back your normal desktop.

DriftWall does not copy your clips. It remembers where they are, so keep the files in place. Copies it makes (optimized clips, loops, imported packs) are kept in `%LOCALAPPDATA%\DriftWall`.

If something goes wrong, DriftWall writes what happened to `driftwall.log` in that same folder. Attach it when you report a bug. It never leaves your PC on its own.

DriftWall keeps a backup of its settings (`settings.json.bak`). If the settings file gets damaged, it loads the backup and tells you.

When DriftWall shows a still picture instead of a moving one (for example on battery), it remembers your old Windows wallpaper first. **Put back my old Windows wallpaper** on the **Power & pausing** tab brings it back.

### Portable mode

Put an empty file called `portable.txt` next to `DriftWall.exe`. DriftWall then keeps everything in a `DriftWall-data` folder next to the .exe, so you can carry it on a USB stick.

### Optional: FFmpeg (for the tools)

Install it once with:

```powershell
winget install Gyan.FFmpeg
```

Then restart DriftWall. You can also put `ffmpeg.exe` next to `DriftWall.exe`.

### Optional: mpv video player

mpv loops with no hiccup, plays more formats (WebM, MKV, MOV...), plays GIFs without keeping every frame in memory, and uses your graphics chip to decode video.

1. Download a `mpv-dev-x86_64-…7z` file from the [mpv-winbuild-cmake releases](https://github.com/shinchiro/mpv-winbuild-cmake/releases) (use the `aarch64` one on ARM PCs).
2. Open it with 7-Zip and copy `libmpv-2.dll` next to `DriftWall.exe`.
3. Restart DriftWall. The **Playback** tab shows "mpv found".

DriftWall doesn't include mpv. Builds of libmpv can be under the LGPL or the GPL depending on how they were made, so check the license of the build you download, especially if you share it along with DriftWall.

## Where to find wallpapers

DriftWall doesn't host any content. **Check each clip's license before you share it**, for example in a pack.

**Free stock footage**
- [Pexels Videos](https://www.pexels.com/videos/): free for personal and commercial use, no credit needed.
- [Pixabay Videos](https://pixabay.com/videos/): free, no credit needed. Its license does **not** allow redistributing clips as wallpapers, so link to them instead of putting them in packs.
- [Mixkit](https://mixkit.co/free-stock-video/): check each clip. "Free License" clips allow commercial use; "Restricted License" clips are for personal projects only.
- [Coverr](https://coverr.co/): no credit needed, and you may trim, crop, and remix.
- [Videezy](https://www.videezy.com/): free clips ask you to credit Videezy.com.
- [NASA Scientific Visualization Studio](https://svs.gsfc.nasa.gov/): beautiful space and Earth loops, mostly public domain (check each one).
- [Wikimedia Commons](https://commons.wikimedia.org/), [Internet Archive](https://archive.org/), and [Blender Studio's open movies](https://studio.blender.org/films/): check each item's license.

**Communities** (personal use only, the creators keep their rights)
- Reddit: r/LivingBackgrounds, r/Cinemagraphs, r/perfectloops
- [GIPHY](https://giphy.com/) and [Tenor](https://tenor.com/)

**Your own clips**
- Phone videos, iPhone Live Photos, and Android Motion Photos.
- Game captures with Xbox Game Bar (**Win + Alt + R**) or [OBS Studio](https://obsproject.com/).

## Tools to make your own

**Convert, trim, or shrink**
- [HandBrake](https://handbrake.fr/): easy video converter.
- [FFmpeg](https://ffmpeg.org/): the command-line tool DriftWall's tools use (recipes below).
- [Shutter Encoder](https://www.shutterencoder.com/): FFmpeg with buttons.
- [LosslessCut](https://github.com/mifi/lossless-cut): trim without losing quality.

**Edit or create**
- Clipchamp (built into Windows 11)
- [DaVinci Resolve](https://www.blackmagicdesign.com/products/davinciresolve) (free version)
- [Shotcut](https://shotcut.org/) and [Kdenlive](https://kdenlive.org/), both free and open source
- [Blender](https://www.blender.org/), for original loops
- [OBS Studio](https://obsproject.com/), for screen recording

**GIFs**
- [ScreenToGif](https://www.screentogif.com/): record and edit GIFs (Windows, portable).
- [Gifski](https://gif.ski/): high-quality GIFs from video.
- [Ezgif](https://ezgif.com/): GIF editing in the browser, no install.

**Make clips better**
- [Video2X](https://github.com/k4yt3x/video2x): upscaling and smoother motion (Real-ESRGAN, Real-CUGAN, RIFE) for small or choppy clips.

**AI-made clips**
- Coverr's AI tools can make a clip from a text description. Check the terms of any AI tool before you share what it makes.

### FFmpeg recipes

Size a video for a 2560×1600 screen at 30 fps with no sound (change the numbers for your screen):

```powershell
ffmpeg -i input.mp4 -an -vf "scale=2560:1600:force_original_aspect_ratio=increase,crop=2560:1600,fps=30" -c:v libx264 -preset slow -crf 20 -pix_fmt yuv420p -movflags +faststart wallpaper.mp4
```

Turn a GIF into an MP4, which uses far less memory than the GIF:

```powershell
ffmpeg -i input.gif -an -vf "scale=trunc(iw/2)*2:trunc(ih/2)*2" -c:v libx264 -crf 18 -pix_fmt yuv420p -movflags +faststart wallpaper.mp4
```

## Releases

`.github/workflows/ci.yml` builds DriftWall and runs the tests every time you push to `main` or open a pull request.

`.github/workflows/release.yml` builds DriftWall on GitHub. When you push a tag that starts with `v` (like `v1.1.0`), it builds the .exe files and attaches them to a GitHub Release. You can also run it by hand from the **Actions** tab.

See [CHANGELOG.md](CHANGELOG.md) for what changed in each version.

## Known limitations

- The spot behind the desktop icons relies on how Windows Explorer works inside, which Microsoft doesn't document. Future Windows updates could change it. If Explorer restarts, DriftWall puts the wallpaper back by itself.
- With the Windows player, a video may hitch slightly where it loops. Use **Fix the loop**, turn on **Smooth loops** (uses more memory), or use mpv.
- "Measure how heavy it is" counts processor and memory use, not work done by the graphics chip.
- The dark theme uses WPF's new Fluent style, which Microsoft still marks as experimental.

## License

MIT. See [LICENSE](LICENSE).
