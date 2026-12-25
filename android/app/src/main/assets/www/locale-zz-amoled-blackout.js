// PhoneBox interface translations for AMOLED blackout standby, hold-to-exit, and mDNS auto-discovery.
// Merged deeply into the other packs via pbNightMerge (check-release.py parses the JSON literal below).
window.PhoneBoxLocaleData = Object.assign(pbNightMerge(window.PhoneBoxLocaleData || {}, {
  "en": {
    "strings": {
      "s.display.aodWhenDisconnected": "Automatically switch to StandBy AOD mode when disconnected (returns to PC view automatically on Wi-Fi reconnect)",
      "s.display.blackoutWhenUnreachable": "AMOLED pure-black screen when disconnected (keeps app awake and auto-reconnecting until exited)",
      "s.display.blackoutDelay": "Seconds before AMOLED blackout",
      "s.display.blackoutWhenLocked": "Also black out when this computer is locked or its display sleeps (Wi-Fi and USB)",
      "s.wifi.discoverable": "Auto-discover on local Wi-Fi (mDNS / Bonjour): paired phones automatically reconnect if this computer's IP address changes",
      "panel.amoledWaiting": "Waiting for {name}…",
      "panel.amoledWaitingGeneric": "Waiting for computer…",
      "panel.amoledLocked": "Computer locked",
      "panel.amoledReconnect": "Reconnect",
      "panel.amoledReconnecting": "Reconnecting…",
      "panel.amoledHoldExit": "Hold to exit",
      "panel.amoledKeepHolding": "Keep holding…",
      "panel.exitApp": "Exit",
      "s.statusBar.title": "Menu bar stats & efficiency",
      "s.statusBar.hint": "Share one lightweight telemetry loop between the Android panel and the macOS menu bar (Network ↑/↓, SSD, MEM, CPU, Power W) with 15 quick macOS controls, uptime, and live Power Flow in a single app.",
      "s.statusBar.enabled": "Show live stats in the macOS menu bar",
      "s.statusBar.showNetwork": "Network speed (↑ / ↓)",
      "s.statusBar.showDisk": "SSD usage (%)",
      "s.statusBar.showMemory": "Memory usage (%)",
      "s.statusBar.showCpu": "CPU usage (%)",
      "s.statusBar.showPower": "Power usage (W)",
      "s.statusBar.intervalSec": "Stats refresh interval (seconds, higher uses less CPU)",
      "s.statusBar.lowResourceIdle": "Low-resource idle mode (pause GPU/SMC polling and slow background sampling when no phone is connected or the display is asleep)"
    }
  }
}));
