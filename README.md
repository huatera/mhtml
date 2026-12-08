# MHTML Viewer & Shell Extension

Open `.mht` / `.mhtml` web archives in a fast, dark-mode-friendly viewer — and get previews + thumbnails right inside Windows Explorer. Built on Microsoft Edge WebView2.

## Download

Grab an installer from the [latest release](https://github.com/huatera/mhtml/releases/latest):

| Variant | Size | When to use it |
|---|---|---|
| `MhtmlShellExt-Setup-<version>.exe` | ~50 MB | Default. Bundles the small official WebView2 bootstrapper and only downloads the runtime if the machine lacks it. |
| `MhtmlShellExt-Setup-<version>-offline.exe` | ~251 MB | Target machine has no internet access. |
| `MhtmlShellExt-Setup-<version>-selfcontained.exe` | ~267 MB | No system WebView2 at all - bundles the official Fixed Version runtime. |

All installers target Windows 10 1809+ / Windows 11 (x64) and place the MIT `LICENSE.txt` in the install directory. Verify downloads against `SHA256SUMS.txt`.

## Explorer preview

The same `.mht` archive in Explorer — before / after:

**Before** — garbled text, images blocked, no thumbnails:

![Before: garbled text, images blocked, no thumbnails](assets/explorer-preview-before.jpg)

**After** — correct text, images rendered, working thumbnails:

![After: correct text, images rendered, working thumbnails](assets/explorer-preview-after.jpg)

## Components

| Folder | What it is |
|---|---|
| `MhtmlShellHelper/` | Main viewer — C# WinForms (`net8.0-windows`) on WebView2: tabs, dark mode, element inspector, share credentials, single-instance handling. |
| `MhtmlPreviewShim/` | Native C++ COM shim: Explorer preview-pane handler + thumbnail provider. Spawns the viewer for rendering; keeps .NET out of Explorer. |
| `MhtmlPreviewHandler/` | Early pure-.NET preview handler prototype (historical; superseded by the native shim). |
| `installer/` | Inno Setup script. Default build bundles the small Microsoft WebView2 bootstrapper; `/DOFFLINE=1` bundles the full runtime installer; `/DSELF_CONTAINED=1` bundles the Fixed Version runtime (no system runtime needed). |

## Features

**Viewer**
- Tabbed viewing; drag & drop; single-instance (later files open as tabs).
- **Dark mode** across menus, tabs, inspector, and (where the page allows) the archived content; dark title bar on Windows 10 1903+.
- **Block external navigation** (on by default): `http(s)` links inside archives won't jump the viewer; local resources still load.
- Lightweight **edit mode**: bold / italic / underline, element inspector with apply / hide / delete.
- **SMB share support**: store per-host credentials (DPAPI-encrypted, per Windows user) and auto-connect when an archive lives on a NAS / share — works even from the low-integrity preview host.

**Explorer integration**
- Preview pane for `.mht` / `.mhtml`.
- Thumbnails for `.mht` / `.mhtml` (rendered by a helper-side WebView2 host process).

## Build

Requirements: Windows 10 (1903+) / 11 (x64), .NET SDK 8, Visual Studio 2022 with C++ tools for the shim, Inno Setup 6 (optional, for the installer).

```bat
:: Viewer (debug)
dotnet build MhtmlShellHelper\MhtmlShellHelper.csproj -c Debug

:: Viewer (self-contained release)
dotnet publish MhtmlShellHelper\MhtmlShellHelper.csproj -c Release -r win-x64 --self-contained true -o publish\MhtmlShellHelper

:: Native shim (rebuild MhtmlPreviewShim.dll)
cd MhtmlPreviewShim
build.bat

:: Installer — default (online bootstrapper, ~50 MB; downloads WebView2 only if missing)
cd ..\installer
iscc MhtmlShellExt.iss

:: Installer — offline (bundles the full WebView2 runtime installer, ~250 MB)
iscc /DOFFLINE=1 MhtmlShellExt.iss

:: Installer — self-contained (bundles the WebView2 Fixed Version runtime; no system runtime needed)
iscc /DSELF_CONTAINED=1 MhtmlShellExt.iss
```

`build.bat` expects Visual Studio 2022 Community at the default path — adjust the `set VS=` line if yours differs.

For the **self-contained** build, populate `installer\wv2fixed\runtime` with the extracted WebView2 Fixed Version runtime folder (name must match `Wv2FixedDir` in the script): download the runtime cab from [Microsoft's WebView2 page](https://developer.microsoft.com/microsoft-edge/webview2/) and expand it with `expand.exe -F:* <cab> <dest>`. These files are not tracked in this repository.

## Usage

- Open a file: `MhtmlShellHelper.exe <file>` (or drag onto the window / double-click an associated file).
- Explorer preview: enable the Preview Pane, then select an `.mht` file.
- Store credentials for a share: `MhtmlShellHelper.exe --set-cred HOST USER PASSWORD`
- List stored credentials: `MhtmlShellHelper.exe --list-cred`
- Settings live in `%LocalAppData%\MhtmlViewer\settings.json` (dark mode, block-external-navigation).

## How it works (short version)

- The viewer renders archives in WebView2 and patches WebView2's keys / drag-drop / navigation behavior so it feels like a document viewer rather than a browser.
- The Explorer preview handler is a native shim that starts `MhtmlShellHelper.exe --preview <hwnd> <file>`; the helper renders into the preview pane. The shim also implements `IThumbnailProvider`; a helper-side `--thumb-server` keeps one WebView2 warm for fast thumbnails.
- Network-share credentials are encrypted with DPAPI (current user) and used via `WNetAddConnection2`, so they also work from `prevhost.exe` (low integrity).

## Known limitations

- Dark title bar requires Windows 10 1903+.
- Previewing archives on SMB shares without stored credentials fails (the low-integrity host cannot prompt); use `--set-cred`.
- WinForms tab headers use a simplified dark style (native control limitation).
- Very fast successive launches can occasionally open a second window instead of adding a tab (single-instance race).

## License

MIT — see [LICENSE](LICENSE). The bundled WebView2 components are Microsoft software and remain subject to Microsoft terms; see `installer/WebView2Notice.txt`.
