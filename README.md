# Desync Killer

A small Windows app for understanding and diagnosing **network desync and rubber-banding** in online games.

It does three things:

1. **Fixes the lag your own PC and Wi-Fi cause, and proves whether it helped.** Game mode stops Wi-Fi scanning and power saving, pauses Windows Update and Store downloads, and tests your real connection before and after.
2. **Shows how desync happens, and how netcode fixes it.** Simulated networks with adjustable latency, jitter, packet loss and clock drift, side by side with the techniques real games use (clock sync, prediction, reconciliation, input redundancy, smoothing).
3. **Checks your real connection.** It pings a server while you play and tells you whether your connection is the likely cause of rubber-banding.

> **Not a cheat.** Desync Killer does **not** change how your game works or how it talks to its server. It doesn't fake your position or add lag. Nothing can fix a game's netcode from outside the game. What it can do is fix some of the lag that starts on your own PC, and show you what's going wrong so you fix the right thing: Wi-Fi, uploads hogging your connection, your router, or your internet provider.

## The tabs

| Tab | What it shows |
|---|---|
| **Game mode** (real) | Sends 20 pings a second for 15 seconds, changes the settings, then tests again and tells you if it helped, made no real difference or got worse. A change only counts if it's bigger than your connection's normal ups and downs. It also shows if spikes start at home or past your router, and lists the apps with open internet connections so you can close them. **Steady Wi-Fi** uses Windows' own media streaming setting. The **Fair Wi-Fi test** switches it off and on over eight short turns, and turns it off for good if it makes your Wi-Fi worse. It also tells you which Wi-Fi band you're on. **Lag under load** checks for bufferbloat: it opens speedtest.net in your browser to fill your internet, and shows how much your real ping rises while downloading and uploading, where the lag builds up, and what to set in your router. **Pause downloads** stops the Delivery Optimization and BITS services through a small helper (needs admin permission); nothing is disabled, and everything is put back when you turn it off, close the app, or after 6 hours. |
| **Desync sim** (simulation only) | A host moves a marker around a track. A naive client and a fixed client follow it over a simulated network. Toggle five fixes and watch desync drop. Compare prediction methods (sine wave, velocity + acceleration, damped, jerk-aware, shape match, average speed, velocity + deceleration, velocity + deceleration V2 (a steadier version for player movement), V3 (V2 plus capped acceleration, so it follows speed-ups and turns), V4 (learns how quickly this player reacts from their own updates; best for running and dodging), V5 (learns the player live, and syncs the clock from every packet as well as pings), or an adaptive blend that weights each by its recent accuracy). Movement can follow a sine, damped sine, triangle, square, rectangular, sawtooth, pulse, step, complex or staircase wave, the **Saatuoi wave**, or be smooth or random dodging. The Saatuoi wave loops through six shapes (triangle, square, sawtooth, synth, complex, chainsaw), each lasting a random 0.1-0.5 ms, 1-10 ms or longer. It can also run upside down, or flip back and forth every 10 ms to 3 s. **Complex 2** (three sharp spikes) and **Chainsaw** (jagged teeth on a hump) are hand-drawn shapes from the Saatuoi wave, as waves of their own. **Momentum** (how heavy the player is: 100% takes about 0.4 s to reach a new speed) and **Bounce** (overshoot and wobble) change how the player follows any wave; saved waves remember their momentum. A **Live data** panel beside the ring shows send rate, CPU, fixed and naive desync (now, average, worst 5%), how often it shows 0 ms, and the current network and clock settings. Every network slider has a **value box**: type a number and press Enter ("120k" works for 120,000 Hz). **Latency** goes up to 250 ms, and its box takes decimals to three places, like 24.125. **Min. delay** sets the fastest a packet can arrive. Type any value from 0 to 10 ms or pick a preset: 0.5 ms (real-world) down to 0.1 / 0.05 / 0.01 ms or instant, for testing only. The **Real player** movements are two real people's strafing and jumping, measured from gameplay clips. **Quad sender** is a checklist of up to four packets sent at the same time: three small ones (copies of the latest update, each with its own delay and chance of getting lost) and one jumbo (many recent updates; over ~1500 bytes it's split, and losing any piece loses the packet). The first copy to arrive wins. **Compare 1 sender vs ticked** runs a batch of simulations across all CPU cores and reports which is better. **All waves mixed** layers every wave at once on its own rhythm, with optional distortion (soft overdrive, bitcrush, glitches). **Shape match** finds the repeating cycle in recent movement, names its wave shape, and predicts by replaying the last cycle. |
| **Me vs Server** (simulation only) | Your player ("Me") against where the server thinks you are. Play it with **WASD / arrow keys + Space** to dodge, or let the bot play. Every time the server pulls you back, a "PULLED BACK" arrow shows how far. |
| **Rubber-band check** (real) | Pings a real server 4 times a second for 1–10 minutes and graphs lag spikes and lost packets, then explains the likely cause in plain words. Run it *while you play*. |
| **Wave creator** (simulation only) | Draw your own wave: click to add up to 50 points, drag to move them, right-click to delete. Set the **Frequency** (0.1–20 cycles per second) and **Smoothness** (sharp corners to smooth curves), watch a 3-second preview, and **name and save** it. Saved waves (`Documents\Desync Killer\Waves\*.wave`) appear in the Desync sim's Movement list by name. |
| **DNS changer** (real) | Sets one DNS server for the whole PC (every app): Automatic (router/ISP), Cloudflare, Google, Quad9, OpenDNS or a custom address. **Test speed** times each one so you can pick the fastest. Asks for admin permission when applying; **Automatic** undoes it. DNS can speed up website and login lookups, but it doesn't change in-match ping or rubber-banding. |
| **Settings** | Start with Windows, run hidden in the system tray, watch your connection in the background with notifications for packet-loss bursts, and save logs. |
| **About** | Version, links to follow my work, and the source code. |

## Clock drift

The **Send rate** goes from 2 Hz up to 8000 Hz, or 32,000 Hz with **Overclock** ticked (shown in red). A live meter shows how much CPU the simulation uses, with a warning screen if it gets too high. With **Use multiple CPU cores** (Settings, on by default) the simulation runs on its own core, separate from the window, and Shape match's cycle search is split across every core. Under **Network**, **Drift changes** can give the client's clock a new random drift (up to 60 ms per second) every 100 ms, 1 s or 5 s, and **Direction** picks whether it runs fast (ahead), slow (behind) or both. Clock sync measures both the offset and how fast the clocks drift apart, so it keeps up.

## Build and run (Windows 10 / 11)

No downloads or installs are needed. It uses the C# compiler that ships with Windows (.NET Framework 4).

1. Download this repository (green **Code** button → **Download ZIP**) and unzip it.
2. Double-click **`build.bat`**.
3. The app is built to `dist\DesyncKiller.exe` and opens. After that you can just run the .exe, or pin it to your taskbar.

If Windows shows *"Windows protected your PC"*, click **More info → Run anyway**. That appears for any downloaded .bat file.

If the build says the compiler wasn't found, turn on **.NET Framework 4.8 Advanced Services** in *Turn Windows features on or off*, then run `build.bat` again.

Settings are saved in `%APPDATA%\DesyncKiller\settings.txt`.

## Background mode

In the **Settings** tab you can make Desync Killer start with Windows, wait in the system tray, and watch your connection (1 ping per second) while you play. It shows a Windows notification when packets are lost in bursts, which is when rubber-banding happens. Every check can be saved as a daily CSV log in `Documents\Desync Killer`, and **Save report** writes a summary you can share. Right-click the tray icon to open the app, start or stop a check, or exit.

Background mode only watches and records. It doesn't change your game or its network traffic.

## Web version

`web/index.html` is a browser version of the **Desync sim** tab. Open it in any browser. Browsers can't send real pings, so it doesn't include the connection check.

## What the numbers mean

Rough guide for online games:

| | Good | Rubber-banding likely |
|---|---|---|
| Packet loss | 0% (under 1% is OK) | 2% or more, or losses in bursts |
| Jitter | under 20 ms | over 30 ms |
| Ping | under 80 ms | over 150 ms, or big spikes |

Common fixes, roughly in order of impact: use an Ethernet cable instead of Wi-Fi; pause cloud backups, syncing and big uploads while playing; turn on SQM / Smart Queue (bufferbloat control) in your router; pick the closest server region and turn off VPNs; keep your frame rate steady.

## Files

| File | Purpose |
|---|---|
| `DesyncKiller.cs` | The whole app (C# 5, WinForms) |
| `build.bat` | Compiles the app and launches it |
| `DesyncKiller.ico` | App icon, built into the .exe |
| `web/index.html` | Browser version of the desync simulator |

## About

Made by **saatuoi**. Follow my work:

- X: [@sokeethh](https://x.com/sokeethh)
- YouTube: [@saatuoi](https://www.youtube.com/@saatuoi)

Found a bug or have an idea? Message me on X or [open an issue](https://github.com/saatuoi/desync-killer/issues).

## License

MIT. See [LICENSE](LICENSE).

## Android

The `android/` folder has the Android version (Android 6 and up): a live ping monitor that keeps running in a notification while you're in other apps, plus the Desync sim. Like the Windows app, it never touches your games or their traffic. `android/build.sh` builds the APK on Ubuntu or Debian; you need your own signing key.
