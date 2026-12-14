# MegaMusic

A tiny Windows desktop music player. Drop audio files onto the window and play them. No library, no saved playlists, no accounts.

## Why

Most players want you to build a library or manage playlists. MegaMusic is for when you just want to drop a few tracks in, hit play, and see what's playing.

## Features

- Drag and drop one or many audio files onto the window
- Play / pause, previous / next, and a seekable progress bar
- Volume slider (starts at 80%)
- Track info: title, artist, album, year, genre, bitrate and file type
- Simple queue of dropped tracks (not saved between runs); the next track plays automatically when one ends

Supported extensions: `.mp3 .wav .wma .m4a .aac .flac .mp4 .ogg`. OGG and FLAC are decoded by the bundled NAudio engine and work on all Windows editions including LTSC/IoT. All other formats use the Windows media stack.

## Controls

| Action | How |
|---|---|
| Add tracks | Drop files on the window |
| Play a specific track | Double-click it, or select it and press `Enter` |
| Play / pause | Play button or `Space` |
| Previous / next | ⏮ / ⏭ buttons (previous restarts the track if more than 3 s in) |
| Seek | Drag the progress bar |
| Remove tracks | Select one or more (`Ctrl`/`Shift`+click) and press `Delete` |
| Clear the queue (stops playback) | "Clear queue" button or `Ctrl+Delete` |
| Buffer toggle | Sliding switch next to the queue button — off by default (plays from disk, minimal RAM); turn on for glitch-free network share playback |

## Install

Download `MegaMusic-0.2.1-win-x64-setup.exe` from the [Releases page](https://github.com/sillkongen/megamusic/releases/latest) and run it. The installer:

- Installs to `%LOCALAPPDATA%\Programs\MegaMusic` — no admin rights needed
- Creates a Start Menu shortcut (optional Desktop shortcut)
- Registers in **Apps & Features** so you can uninstall cleanly

The exe is self-contained (no .NET runtime required) but unsigned, so Windows SmartScreen may show a warning on first run — click **More info → Run anyway**.

## Build and run

```powershell
dotnet run
```

Or build only:

```powershell
dotnet build
```

## How it works

- **UI:** WPF (`MainWindow.xaml`) with OS dark/light theme inheritance via DWM and `DynamicResource` brushes.
- **Playback:** `System.Windows.Media.MediaPlayer` for MP3/WAV/WMA/M4A/AAC/MP4; NAudio + NVorbis for `.ogg`; NAudio + BunLabs.NAudio.Flac for `.flac`. Routing OGG and FLAC through NAudio means they work on Windows editions that strip WMF codecs (LTSC, IoT).
- **Tag reading:** the `Shell.Application` COM object reads file properties by column name (`TrackInfo.Read` in `MainWindow.xaml.cs`). Missing tags are left blank, and the title falls back to the file name.
- **Queue:** an in-memory `ObservableCollection<Track>` bound to the list box.

## Project layout

| File | Purpose |
|---|---|
| `MegaMusic.csproj` | Project file (WPF, .NET 10, NAudio) |
| `MainWindow.xaml` | Layout |
| `MainWindow.xaml.cs` | Playback, queue, tag-reading, and theme logic |
| `App.xaml`, `App.xaml.cs` | WPF application entry point and theme resources |
| `AboutWindow.xaml/.cs` | About dialog (logo, version, license) |
| `installer/MegaMusic.iss` | Inno Setup installer script |
| `files/MegaMusic.ico` | App icon (waveform bars, transparent) |

## Possible next steps

Shuffle and repeat, drag-to-reorder, persisted volume, album art.
