<p align="center">
  <img src="https://imakecoolshit.github.io/NotClip/img/logo.png" width="96" alt="NotClip logo">
</p>

<h1 align="center">NotClip</h1>

<p align="center">
  <b>Not another clipboard.</b><br>
  Ctrl+V paste modes, clipboard history and bookmark folders in one small tray app.
</p>

<p align="center">
  <a href="https://github.com/IMakeCoolShit/NotClip/releases/latest"><b>Download</b></a> ·
  <a href="https://imakecoolshit.github.io/NotClip/"><b>Website</b></a> ·
  Windows and Linux · Free and open source (GPL-3.0)
</p>

<p align="center">
  <img src="https://imakecoolshit.github.io/NotClip/img/picker.png" alt="Holding Ctrl+V opens the picker with recent copies">
</p>

NotClip sits in the tray and changes how **Ctrl+V** works. It keeps a history of everything you copy, and
bookmark folders for the things you paste often. History stays in memory only: no account, no cloud.

## Features

- **Queue mode.** Copy several things, and each Ctrl+V pastes the next one in the order you copied them
  (username, then password). After the last one the clipboard is cleared, so it isn't pasted again by mistake.
- **Picker.** Tap Ctrl+V to paste as usual, or **hold** it and your recent copies pop up above the caret.
  Click one or press 1-9. Esc cancels.
- **Anything you copy.** Text, formatted text, images, files and app-specific data are captured and restored
  exactly. History holds up to 500 items, and copied items can expire after a set time.
- **Bookmark folders.** Save anything from history with the ★, or press Ctrl+V while the Bookmarks page is
  open. Clicking a card pastes it into the app you were last in. Cards can be renamed, edited, moved, and
  files or pictures paired into one card.
- **Colour palettes.** A folder of colour swatches: pick a colour from anywhere on screen with the eyedropper,
  or paste a code like `#FF8A3D` or `rgb(255, 138, 61)`. A card pastes its hex code.
- **Time zones.** A folder of clocks: each card shows a city's time now, or at a date and time you set in any
  zone, and pastes it, e.g. `3:30 PM Tue 9 Dec in New York (UTC−05:00)`.
- **Color picker.** Grab the exact colour of any pixel on screen, as hex, RGB or HSL.
- **Copy text from the screen** (Windows). Hold Ctrl and drag over text in any app, even text that can't
  normally be selected, and it's copied. Arabic and other right-to-left text comes out in the right order.
- **Ignore list.** Apps NotClip never touches: while one is in front, NotClip stops watching the keyboard and
  mouse completely, and picks up again when you switch away. Games are added by themselves.

Ctrl+Shift+V and other modifier combinations are never intercepted. On Windows, Ctrl+V in admin (elevated)
windows is left alone unless NotClip itself runs as admin.

## Install

Download the latest release from the [Releases page](https://github.com/IMakeCoolShit/NotClip/releases/latest).

| System | File |
|---|---|
| Windows 10/11 | `NotClip-<version>-setup.exe` |
| Debian, Ubuntu | `notclip_<version>_amd64.deb` |
| Other Linux (x64) | `notclip-<version>-linux-x64.tar.gz`: extract it, then run `./install.sh` in the `notclip-<version>` folder |

NotClip starts when you sign in (you can untick that in the Windows installer). The installer is not
code-signed yet, so Windows SmartScreen may warn the first time: choose **More info > Run anyway**.

On Linux, NotClip needs an X11 session, or XWayland apps under Wayland: Wayland doesn't allow the global key
grab Ctrl+V interception needs, and the colour picker can't read the screen there either. The tray icon needs a
StatusNotifier host; on GNOME, install the AppIndicator extension.

## Your data

Clipboard history is kept in memory only and never written to disk. Settings, bookmarks and the log file live in
one folder, and uninstalling leaves it in place:

| System | Folder |
|---|---|
| Windows | `%APPDATA%\NotClip\` |
| Linux | `~/.config/NotClip/` |

Bookmarks are stored unencrypted. Don't bookmark a password you wouldn't keep in a text file.

## Build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
git clone https://github.com/IMakeCoolShit/NotClip
cd NotClip
dotnet run --project src/NotClip
```

Run the tests with `dotnet test tests/NotClip.Tests`. The installers are built by
`build/build-windows.ps1` and `build/build-linux.sh`, and by GitHub Actions for every release.

## License

[GPL-3.0](LICENSE).
