// PhoneBox interface translations for AMOLED blackout standby, hold-to-exit, and mDNS auto-discovery.
// Merged deeply into the other packs via pbNightMerge (check-release.py parses the JSON literal below).
window.PhoneBoxLocaleData = Object.assign(pbNightMerge(window.PhoneBoxLocaleData || {}, {
  "en": {
    "strings": {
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
      "panel.exitApp": "Exit"
    }
  }
}));
