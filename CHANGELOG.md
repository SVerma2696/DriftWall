# Changelog

All notable changes to DriftWall are listed here, newest first.

## 1.1.0

### Added
- Select several wallpapers at once (Ctrl/Shift-click) and remove them together.
- Right-click menu on wallpapers: Set as wallpaper, Remove from library, Show in File Explorer, Locate file….
- Undo after removing wallpapers. Removing never touches your files, only DriftWall's list.
- A bar that tells you when wallpapers can't be found, with **Remove them** and **Look for missing files…**.
- Moved files are found again automatically when you add them back (same name, size and content).
- Optional: remove wallpapers that have been missing for a chosen number of days (off by default).
- Delete the copies DriftWall made when you remove a wallpaper, and **Clean up unused copies** on the App tab.
- Missing wallpapers look dimmed with a "file not found" picture.
- **GIF memory** setting on the Playback tab. The limit is shared by all screens.
- **Put back my old Windows wallpaper** on the Power tab, for after DriftWall showed a still picture.
- An error log, `driftwall.log`, in DriftWall's data folder.
- Tests that run on GitHub for every push and pull request.

### Fixed
- The wallpaper was invisible on the new Windows 11 desktop (24H2 and later).
- FFmpeg tools now write to a temporary file first. If they fail or you cancel, your old copy is kept and nothing half-made is left behind.
- Importing a pack checks its size and your free disk space, and only unpacks the files it should.
- The status line says "Can't play …" when a wallpaper fails, instead of "Playing".
- **Measure how heavy it is** can be cancelled at any time, and it stops if the wallpaper stops.
- mpv is closed more safely when switching wallpapers.
- Watched folders are rescanned if Windows misses some file changes.
- If `settings.json` gets damaged, DriftWall loads the backup copy instead of starting empty.
- Big GIFs use less memory while loading, stop loading when you switch wallpapers, and reload when the file changes.
