# TinyTrim

A tiny Windows app that does one thing: trim videos.

**[Download TinyTrim.exe](https://github.com/naNowo312/TinyTrim/releases/latest)** (about 63 KB, needs FFmpeg)

1. Drop a video on the window (or on `TinyTrim.exe`).
2. Drag the yellow handles, or type the start and end times.
3. Click **Save**. The original is never changed.

| Key | Does |
|---|---|
| Space | Play / pause the selection |
| ← → | Step one frame (with Shift: one second) |
| I / O | Start / end at the frame you see |
| Home / End | Jump to the start / end of the selection |
| Ctrl+O / Ctrl+S | Open / save |

**Normal save** cuts at exactly the frames you chose. It re-encodes at high quality, so long videos take a while.
WebM, AVI, WMV, TS, MPG and FLV files are saved as MP4.

**Fast cut** copies the video as it is: near-instant, no quality loss, same format. It can only start at a keyframe,
so it may begin a few seconds early (the app tells you exactly where) and end a few frames late.

HDR videos keep their HDR when saved, but look paler in the preview.

## Right-click menu

Start TinyTrim without a video and tick **Show "Trim in TinyTrim" when I right-click a video**. Untick it to remove the entry;
do that before deleting the app. If you move `TinyTrim.exe`, start it once from its new place and the menu follows.
On Windows 11 the entry is under **Show more options**. `.ts` files are left out, because TypeScript code uses the same ending.

## Requirements

Windows 10 or 11, and [FFmpeg](https://ffmpeg.org): `winget install Gyan.FFmpeg`, or put `ffmpeg.exe` and `ffprobe.exe` next to `TinyTrim.exe`.

## Building

Run `build.cmd`. It uses the C# compiler that comes with Windows.

## License

[MIT](LICENSE). FFmpeg is a separate program with its own license and is not included.
