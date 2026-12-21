# PhoneBox — AMOLED Always-On Desk Fork (`ChamupathiD/phonebox`)

This fork of [ersinkoc/phonebox](https://github.com/ersinkoc/phonebox) keeps full upstream compatibility while adding features tailored for repurposing an old Android phone with an **AMOLED display** as an always-on desk stats panel—primarily for **macOS**, with full **Windows** and **Linux** parity.

---

## What This Fork Adds

### 1. AMOLED Pure-Black Disconnect & Lock Standby (`#000000`)
- **Stays alive & unlocked until you exit:** Unlike Android sleep/standby (which drops into Doze and hits the lock screen), the app keeps `FLAG_KEEP_SCREEN_ON` active and fades to a **100% pure `#000000` black screen** at minimum brightness (`0.01`) with zero text, icons, or animations when disconnected.
- On an AMOLED panel, pure `#000000` pixels are physically off (zero glow, zero burn-in, minimal power), while the live stream stays alive with a responsive **4-second** retry ceiling so your widgets fade back in within seconds when your Mac/PC returns.
- **Fast configurable grace period:** Set `Seconds before AMOLED blackout` from `3` to `300` seconds (default `10s`) under **Settings › Display**.
- **Tap-to-Peek:** Tap the black screen to reveal a dim status pill (`Waiting for <Computer>…`, **Reconnect**, **Wake the PC**, and **Hold to exit**) for 5 seconds; tap again to return straight to pure `#000000`.
- **Host lock & display-sleep blackout over Wi-Fi and USB:** Enable **Also black out when this computer is locked or its display sleeps** to black out the AMOLED phone automatically when your Mac/PC locks or puts its display to sleep—no ADB cable required.

### 2. Always-Running Kiosk with Explicit **Hold to Exit**
- Back button continues returning to your home page (never accidentally closing the panel).
- When you genuinely want to quit the app, **Hold to exit** (1.4-second hold with fill progress) is available both in the **AMOLED Tap-to-Peek pill** and in the **All pages overview** (`long-press a page → Hold to exit`).
- Confirming Hold-to-Exit cleanly unpins screen pinning if active, releases `FLAG_KEEP_SCREEN_ON`, stops discovery/streaming, and closes the task (`finishAndRemoveTask()`).

### 3. Zero-Config Local Auto-Connect (mDNS / Bonjour `_phonebox._tcp.local`)
- Whenever Wi-Fi is enabled (**Settings › Wi-Fi & Tailscale › Auto-discover on local Wi-Fi**), the desktop agent advertises `_phonebox._tcp.local`:
  - **macOS:** Native Apple Bonjour via `/usr/bin/dns-sd` (automatic Wi-Fi/DHCP and sleep/wake updates).
  - **Windows & Linux** (and macOS fallback): Built-in zero-dependency RFC 6762 mDNS multicast responder (`224.0.0.251:5353`).
- The Android app passively discovers the service using Android's built-in `NsdManager` (no extra permissions, no subnet port scanning).
- **Same strict security model:** Only private LAN/Tailscale IPv4 addresses are accepted, and `AgentLink` still performs a **full pinned SHA-256 TLS certificate handshake** before saving the discovered IP or sending any bearer token.

### 4. Cross-Platform Host Session Lock Sync
- **macOS (primary):** Monitors both screen lock (`CGSSessionScreenIsLocked`) and main display sleep (`CGDisplayIsAsleep`) and immediately pokes SSE streams (`StateSignal.Poke()`) over both Wi-Fi and USB. Fresh macOS installs default to the `amoled` theme with AMOLED blackout on disconnect & lock enabled (`10s` delay).
- **Windows:** Exposes Windows lock events to Wi-Fi/USB panels whenever either ADB follow-lock or AMOLED blackout-on-lock is enabled.
- **Linux:** Samples `systemd-logind` (`loginctl show-session -p LockedHint`) when AMOLED blackout-on-lock is enabled.
- **Fork-safe auto-update target:** `updates.repo` defaults to `ChamupathiD/phonebox` so upstream updates do not overwrite your fork customizations.

---

## Building From Source

### macOS / Linux Desktop Agent (.NET 10 SDK)
```bash
# Run locally on macOS or Linux
dotnet run --project agent/PhoneBox.Agent -f net10.0

# Package macOS .dmg (on macOS) or Linux .tar.gz
./scripts/build.sh            # native target (e.g. osx-arm64)
./scripts/build.sh all        # osx-arm64, osx-x64, linux-x64, linux-arm64
```

### Windows Desktop Agent (.NET 10 SDK on Windows)
```powershell
.\scripts\build.ps1
```

### Android APK (JDK 17 + Android SDK Platform 35)
```bash
cd android
./gradlew lintDebug testDebugUnitTest assembleDebug
# APK output: android/app/build/outputs/apk/debug/app-debug.apk
```

---

## Keeping This Fork Synced With Upstream
```bash
git fetch upstream
git rebase upstream/main
```
