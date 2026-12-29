# ClipboardSync

![Stars](https://img.shields.io/github/stars/Liu-Bot24/ClipboardSync?style=flat&label=Stars&cache=20260704) ![Forks](https://img.shields.io/github/forks/Liu-Bot24/ClipboardSync?style=flat&label=Forks&cache=20260704) ![Views 14d](https://github-stats.liu-qi.cn/api/badge/Liu-Bot24/ClipboardSync/views14d.svg?v=4) ![Clones 14d](https://github-stats.liu-qi.cn/api/badge/Liu-Bot24/ClipboardSync/clones14d.svg?v=4) ![Downloads](https://img.shields.io/github/downloads/Liu-Bot24/ClipboardSync/total?style=flat&label=Downloads&cache=20260704) ![Release](https://img.shields.io/github/v/release/Liu-Bot24/ClipboardSync?style=flat&label=Release&cache=20260704)

[简体中文](README.md) | English

![ClipboardSync Shared Clipboard](assets/readme-hero-en.webp)

ClipboardSync is a self-hosted LAN clipboard sharing tool. Run the Hub on a NAS, server, or always-on computer, then sync text, links, code snippets, images, and screenshots between macOS and Windows clients.

**[Download 0.4.1](https://github.com/Liu-Bot24/ClipboardSync/releases/tag/v0.4.1)** · Windows, macOS and the Hub support phone pairing. Install the Android APK or build and sign the iOS app from source. Send text and images from your phone or fetch the latest item from a computer.

## Features

- Connect multiple macOS / Windows devices to the same Hub.
- Copy text, links, code snippets, images, or screenshots on one device, then paste directly on another connected device.
- Show devices by IP, with `Send` / `Receive` enabled by default and configurable per device.
- Keep the latest 150 history items by default and show the latest 30 in clients by default. Both values are configured on the Hub.
- Selecting a history item pastes into the current target when possible, or writes it to the local clipboard when no input target is available.
- Support `Pause Sending`, `Pause Receiving`, `Launch at Login`, and `Always on Top`.
- Clear removes items from this device’s list. To delete shared history on all devices, open the desktop history window, select the … menu and confirm deletion of shared history.
- On Windows, ignore local copy sources by app name, process name, or window title, including unknown sources. Source detection and filtering are currently unavailable on macOS.

### Synchronization and retention limits

New clients retry with a stable operation ID. Independent copies with identical content remain distinct. Upgrade the Hub and clients together: an older Hub may still deduplicate by content. `CLIPBOARD_HUB_DUPLICATE_CONTENT_WINDOW_MS` remains accepted for configuration compatibility but is no longer used by the new Hub to discard independent copies.

Pause, stop, connection changes and newer history selections invalidate obsolete writes. Automatic paste waits for the corresponding write confirmation. On Windows, failed activation or a final foreground-window mismatch cancels automatic paste while retaining the clipboard content.

Images are limited to 32 MiB encoded, 64 × 1024 × 1024 pixels and 32768 pixels per edge. This bounds one RGBA image to approximately 256 MiB, not total process memory. Images exceeding the budget are rejected before client native decoding or thumbnail generation.

The history byte budget counts complete JSONL records, including Base64 and metadata. A record exceeding `CLIPBOARD_HUB_MAX_HISTORY_BYTES` is rejected explicitly. Count and age limits apply immediately to queries; file compaction runs at thresholds or on the approximately 60-second maintenance interval. `/health` exposes `historyMaintenance` failures. Committed events can still synchronize, while subsequent new events receive an error until storage recovers. Retained history remains available after reconnecting.

In legacy desktop mode, device IDs and a shared token provide routing among trusted devices, not individual device authentication. HTTP transport and JSONL history do not encrypt clipboard content. Use HTTPS or a trusted tunnel across untrusted networks and restrict access to the history directory.

## Demo Screenshots

<p align="center">
  <img src="assets/readme-screenshot-macos-settings.webp" alt="macOS send and receive settings" width="360">
  <img src="assets/readme-screenshot-macos-history.webp" alt="macOS history menu" width="560">
</p>

<p align="center">
  <img src="assets/readme-screenshot-windows-history.webp" alt="Windows history window" width="720">
</p>

## Deploy the Hub

Phone pairing requires a Hub running 0.4.0 or later in paired mode. This uses HTTPS and device signatures on ports 8787 for desktops and 8788 for phones by default. The base Compose file below starts only the legacy desktop mode. Keep existing data, certificates and pairing settings when updating a paired Hub.

The Hub is the relay service used by all clients. Prepare the project source on a device that can run Docker, then enter the project directory.

### Docker Compose

Copy the environment example:

```bash
cp .env.example .env
```

Existing desktop installations can keep their `CLIPBOARD_HUB_TOKEN` setting. Only use legacy mode on a trusted LAN.

```env
CLIPBOARD_HUB_TOKEN=
CLIPBOARD_HUB_BIND_IP=0.0.0.0
CLIPBOARD_HUB_HOST=0.0.0.0
CLIPBOARD_HUB_PORT=8787
CLIPBOARD_HUB_HISTORY_PATH=/data/history.jsonl
CLIPBOARD_HUB_MAX_HISTORY_ENTRIES=150
CLIPBOARD_HUB_HISTORY_DISPLAY_LIMIT=30
CLIPBOARD_HUB_DUPLICATE_CONTENT_WINDOW_MS=30000
```

`docker-compose.yml`:

```yaml
services:
  clipboard-hub:
    build: .
    container_name: clipboard-hub
    restart: unless-stopped
    environment:
      CLIPBOARD_HUB_TOKEN: "${CLIPBOARD_HUB_TOKEN:-}"
      CLIPBOARD_HUB_HOST: "${CLIPBOARD_HUB_HOST:-0.0.0.0}"
      CLIPBOARD_HUB_PORT: "${CLIPBOARD_HUB_PORT:-8787}"
      CLIPBOARD_HUB_HISTORY_PATH: "${CLIPBOARD_HUB_HISTORY_PATH:-/data/history.jsonl}"
      CLIPBOARD_HUB_MAX_HISTORY_ENTRIES: "${CLIPBOARD_HUB_MAX_HISTORY_ENTRIES:-150}"
      CLIPBOARD_HUB_HISTORY_DISPLAY_LIMIT: "${CLIPBOARD_HUB_HISTORY_DISPLAY_LIMIT:-30}"
      CLIPBOARD_HUB_DUPLICATE_CONTENT_WINDOW_MS: "${CLIPBOARD_HUB_DUPLICATE_CONTENT_WINDOW_MS:-30000}"
    ports:
      - "${CLIPBOARD_HUB_BIND_IP:-0.0.0.0}:${CLIPBOARD_HUB_PORT:-8787}:${CLIPBOARD_HUB_PORT:-8787}"
    volumes:
      - ./data:/data
```

Start the Hub:

```bash
docker compose up -d --build
```

### Docker Run

Without Compose, build and run the container directly:

```bash
docker build -t clipboard-hub:local .
docker run -d \
  --name clipboard-hub \
  --restart unless-stopped \
  -p 8787:8787 \
  -e CLIPBOARD_HUB_HOST=0.0.0.0 \
  -e CLIPBOARD_HUB_PORT=8787 \
  -e CLIPBOARD_HUB_HISTORY_PATH=/data/history.jsonl \
  -e CLIPBOARD_HUB_MAX_HISTORY_ENTRIES=150 \
  -e CLIPBOARD_HUB_HISTORY_DISPLAY_LIMIT=30 \
  -e CLIPBOARD_HUB_DUPLICATE_CONTENT_WINDOW_MS=30000 \
  -v "$PWD/data:/data" \
  clipboard-hub:local
```

Existing desktop installations can pass their original token with this option.

```bash
-e CLIPBOARD_HUB_TOKEN="<your-token>"
```

### NAS Container UI

If you use a NAS container UI, create the container with the same settings:

- Build source: this project directory or this project's `Dockerfile`
- Port: `8787` -> `8787`
- Storage: mount a NAS directory to container `/data`
- Environment: use the fields and values from `.env.example`

## Install the Clients

Download clients from GitHub Releases:

- macOS: [ClipboardSync-mac-arm64.dmg](https://github.com/Liu-Bot24/ClipboardSync/releases/latest/download/ClipboardSync-mac-arm64.dmg)
- Windows installer: [ClipboardSync-windows-x64-setup.exe](https://github.com/Liu-Bot24/ClipboardSync/releases/latest/download/ClipboardSync-windows-x64-setup.exe)
- Windows portable: [ClipboardSync-windows-x64.zip](https://github.com/Liu-Bot24/ClipboardSync/releases/latest/download/ClipboardSync-windows-x64.zip)
- [Android APK](https://github.com/Liu-Bot24/ClipboardSync/releases/download/v0.4.1/ClipboardSync-Android-0.4.1.apk) · Android 8.0 or later. Read the [signing notes](https://github.com/Liu-Bot24/ClipboardSync/releases/tag/v0.4.1) before replacing a debug build.
- [iOS source](ios-native/) · Sign the app with your own Apple developer account.
- [Hub 0.4.1](https://github.com/Liu-Bot24/ClipboardSync/releases/download/v0.4.1/ClipboardSync-hub-0.4.1.zip) · For Linux, NAS and other Docker hosts.

Both desktop clients are native apps, written in Swift on macOS and C# on Windows. They use far less memory and disk space than the Electron clients of 0.2.0 and earlier.

### Upgrading from 0.2.0 or Earlier

On first launch, the new client imports the old client's Hub address, token, device name, language, pause state and send/receive rules. It uses a new device ID; rules that other devices set by IP address apply to it automatically.

Before upgrading, choose `Quit` from the old client's tray or menu bar menu so the two clients never run at the same time. On Windows, the new client replaces the old client's startup entry. On macOS, remove the old client in `System Settings` › `General` › `Login Items`. Once the new client works, you can delete the old one.

### macOS

Requires macOS 13 or later. The package supports Apple Silicon (M-series) Macs only; to run on an Intel Mac, build from source as described in [mac-native/README.md](mac-native/README.md).

1. Open `ClipboardSync-mac-arm64.dmg`.
2. Drag `ClipboardSync.app` to `Applications`.
3. Open ClipboardSync from Applications.

If the build is not notarized, macOS may say that it cannot verify the developer or check the app for malware. After confirming that the package came from a trusted source, allow it manually:

1. Confirm that `ClipboardSync.app` is already in `Applications`.
2. Try to open ClipboardSync.
3. When the warning appears, close the warning window. Do not choose `Move to Trash`.
4. Open `System Settings`.
5. Go to `Privacy & Security`.
6. Choose `Open Anyway` next to the security warning.
7. When macOS asks again, choose `Open Anyway`.

After this one-time approval, ClipboardSync can be opened normally.

After dragging the app into `Applications`, use `/Applications/ClipboardSync.app` in Finder as the source of truth. Launchpad or the Apps view may refresh later; if it is not visible there yet, open it directly from Finder.

The first time it connects to a LAN Hub, macOS asks for Local Network access; choose Allow. Pasting automatically after you click a history item needs the `Accessibility` permission; without it, clicking a history item only writes the clipboard.

### Windows

Requires 64-bit Windows 10 (version 1903 or later) or Windows 11.

Installer:

1. Download `ClipboardSync-windows-x64-setup.exe`.
2. Run it and follow the prompts. It does not need administrator rights; afterwards, open ClipboardSync from the Start menu.

Portable:

1. Download `ClipboardSync-windows-x64.zip`.
2. Unzip it into a folder you will keep. Launch at startup registers this location, so do not move it afterwards.
3. Double-click `ClipboardSync.exe`.

The packages are not code-signed, so Windows SmartScreen may say it protected your PC. After confirming the source is trusted, choose `More info` › `Run anyway`.

## Connect the Clients

On a paired computer, open Send / Receive Settings → Connection → Pair devices. Choose Add phone and scan the single-use QR code on your phone. To add another computer, export a pairing file, open it on the new computer and approve the request on the trusted one. Paired devices reconnect automatically.

### Legacy desktop mode

In each client, open `Connection` and enter the Hub address:

```text
http://<Hub IP>:8787
```

The `Token (optional)` field in the legacy Electron client accepts a shared Hub token. Existing devices can keep their settings. The 0.4.1 native apps use device pairing without manual token entry.

After saving, the client status should show `Connected`, and the shared clipboard is ready to use between connected devices.
