# HASS.Agent .NET10

![Windows](https://img.shields.io/badge/Windows-10%202004%2B%20%7C%2011-0078D4?logo=windows&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Version](https://img.shields.io/badge/version-10.15.0--beta.1-orange)
![Home Assistant](https://img.shields.io/badge/Home%20Assistant-MQTT%20%7C%20WebSocket%20API-41BDF5?logo=homeassistant&logoColor=white)
![License](https://img.shields.io/badge/license-MIT-blue)
[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/15316/badge)](https://www.bestpractices.dev/projects/15316)
[![OpenSSF Scorecard](https://img.shields.io/ossf-scorecard/github.com/v1k70rk4/HASS.Agent.NET10?label=openssf%20scorecard&style=flat)](https://scorecard.dev/viewer/?uri=github.com/v1k70rk4/HASS.Agent.NET10)
[![Website](https://img.shields.io/badge/website-hass--agent.com-41bdf5)](https://hass-agent.com/)
[![Ko-fi](https://img.shields.io/badge/Ko--fi-support%20the%20project-FF5E5B?logo=kofi&logoColor=white)](https://ko-fi.com/v1k70rk4)

<img src="docs/images/hass_agent_companion_modern_icon.png" align="right" width="128" alt="HASS.Agent .NET10 icon">

A modern Windows companion app for Home Assistant.

🌐 **[Website & screenshots](https://hass-agent.com/)**

> ⭐ **Enjoying HASS.Agent?** Please star this repo — and the [Home Assistant integration](https://github.com/v1k70rk4/HASS.Agent.NET10-Integration) too. It helps others find the project and keeps it going!
>
> ☕ If HASS.Agent saved you an evening of tinkering, you can [buy me a coffee on Ko-fi](https://ko-fi.com/v1k70rk4). Everything stays free — it just helps cover things like the code signing certificate.

**HASS.Agent .NET10** began as a fork of the classic [HASS.Agent](https://github.com/LAB02-Research/HASS.Agent) and has grown into a project of its own: a lightweight .NET 10 client built for current Windows desktops. The original client was a .NET 6-era application; this one focuses on a smaller, cleaner runtime, Home Assistant integration via MQTT or WebSocket API, Windows 11-friendly UX, and a split tray app/system service model.

It is designed for Windows PCs you want to observe and control from Home Assistant: media playback, notifications, sensors, shutdown/restart, command buttons, and rich machine state.

The .NET10 line starts at **version 10.0.0**. The classic client is a separate program: if you want to stay with it, it is still available from its own project, and the integration keeps a [`legacy` branch](https://github.com/v1k70rk4/HASS.Agent.NET10-Integration/tree/legacy) for it. Thinking about switching? See [Coming from HASS.Agent](docs/getting-started/migrating.md).

> **Stable:** [10.14.1](https://github.com/v1k70rk4/HASS.Agent.NET10/releases/latest) &nbsp;·&nbsp; **Beta:** [10.15.0-beta.1](https://github.com/v1k70rk4/HASS.Agent.NET10/releases/tag/v10.15.0-beta.1) &nbsp;·&nbsp; [What changed](#what-changed) &nbsp;·&nbsp; [Full changelog](CHANGELOG.md)

---

## Install

### Requirements

- Windows 10 version 2004 / build 19041 or newer
- Windows 11 recommended
- x64 Windows
- Home Assistant with an **MQTT broker** (e.g. Mosquitto) **or the HA API** (WebSocket, no broker, also via Nabu Casa); both carry every feature
- The companion Home Assistant integration:
  [v1k70rk4/HASS.Agent.NET10-Integration](https://github.com/v1k70rk4/HASS.Agent.NET10-Integration) —
  **version 10.6.7 or newer**; the sensors added in 10.7.1 need integration **10.7.0** to appear in
  Home Assistant (the agent and the integration are released with matching version numbers, so keep
  them in step)

Windows versions older than Windows 10 2004 are intentionally blocked. The app targets `net10.0-windows10.0.19041.0` and uses modern Windows APIs for notifications, media sessions, services, sensors, and desktop state.

If you download a published self-contained build, you do **not** need to install the .NET runtime separately. If you want to build from source, install the **.NET 10 SDK**.

### Quick Start

1. Install the Home Assistant integration, [v1k70rk4/HASS.Agent.NET10-Integration](https://github.com/v1k70rk4/HASS.Agent.NET10-Integration). It is in the **Marketplace** (HACS in Home Assistant before 2026.11), so no custom repository is needed: open **Settings → Marketplace**, search for **HASS.Agent** (or use the button), download it and restart Home Assistant.

   [![Open your Home Assistant instance and open a repository in the Marketplace.](https://my.home-assistant.io/badges/hacs_repository.svg)](https://my.home-assistant.io/redirect/hacs_repository/?owner=v1k70rk4&repository=HASS.Agent.NET10-Integration&category=integration)
2. Install the Windows app with winget:

   ```powershell
   winget install v1k70rk4.HASSAgentNET10
   ```

   Or download the signed installer from [Releases](https://github.com/v1k70rk4/HASS.Agent.NET10/releases) (see [Code Signing](#code-signing)), or [build from source](docs/development.md#build-from-source).
3. Run the installer or start `HASS.Agent.NET10.exe` directly.
4. Open the tray icon and go to settings.
5. On the **MQTT** page, enable MQTT and enter your broker address and credentials. Whoever can log in to the broker can send this PC commands, so keep that login to yourself ([more](docs/connection/mqtt.md)).
   Alternatively, on the **HA API** page, enable the WebSocket connection to Home Assistant (useful for remote access via Nabu Casa or when no MQTT broker is available).
6. On the **Capabilities** page, choose which features are handled by the tray app vs. the service.
7. On the **Sensors** page, enable built-in sensors and add custom sensors.
8. Optionally install the Windows service from the **Service** page.
9. On MQTT the PC turns up on its own under **Discovered** in **Settings → Devices & services** of Home Assistant; click **Add** there. Over the HA API the first PC is added by hand, with the button below and then **HA API (WebSocket)**; once the integration has a device, further PCs on the HA API are discovered as well.

   [![Open your Home Assistant instance and start setting up a new integration.](https://my.home-assistant.io/badges/config_flow_start.svg)](https://my.home-assistant.io/redirect/config_flow_start/?domain=hass_agent)

The integration creates the Home Assistant entities from what the agent advertises, so what you switch on or off in the settings appears and disappears there on its own.

### Installer

The setup package is built with [Inno Setup](https://jrsoftware.org/isinfo.php). It is also what winget installs and upgrades (`winget install v1k70rk4.HASSAgentNET10`, `winget upgrade v1k70rk4.HASSAgentNET10`). winget runs it without its wizard pages, showing only the progress, so the options below keep their defaults on a first install (start on login on, the rest off) and their earlier choices on an upgrade; add `--interactive` to go through the wizard. Options during install:

- **Desktop icon** (optional)
- **Start automatically on login** (default: enabled, sets a registry Run key)
- **Install system service** (optional)
- **Clean install** (removes existing settings, API key, and log files — useful for a fresh start)
- **Who may use it** (first install only): *Only me* or *Every user of this PC*, see [Who May Use It on This PC](docs/features/users.md)

The installer automatically configures a **Windows Firewall** rule (Private profile, TCP port 5115) for the Local HTTP API, so manual firewall setup is not needed if you turn that on (it is off by default).

During upgrades the installer stops the running tray app, stops the system service if installed, replaces the files, reinstalls/starts the service, and restarts the tray app. On uninstall the firewall rule is removed automatically, and you are asked whether the settings (with the tokens and passwords in them) should go too.

---

## Features

| | What it does | Details |
|---|---|---|
| <a id="notifications"></a>**Notifications** | Home Assistant notifications as Windows notifications or in the app's own always-visible window, with pictures, buttons and text fields; what is pressed and typed comes back to Home Assistant as an event. | [Notifications](docs/features/notifications.md) |
| <a id="media-player"></a>**Media player** | The active Windows media session as a `media_player`, with its own page in the app. Windows notifications keep it up to date. Title, play / pause, skip, seek, volume, cover art, TTS and announcements. | [Media Player](docs/features/media-player.md) |
| <a id="sendspin"></a>**Sendspin player** | The PC as a player of Music Assistant, in sync with the other players of its group; off until turned on, on the Media player page. | [Sendspin player](docs/features/media-player.md#sendspin-player-music-assistant) |
| <a id="sensors"></a><a id="built-in-sensors"></a>**Sensors** | Built-in system sensors (CPU, memory, drives, network, battery, session, GPU, camera and microphone in use, and more), each with its own polling profile. | [Sensors](docs/sensors/index.md) |
| <a id="custom-sensors"></a>**Custom sensors** | Your own: a process, a service, a drive, an attribute of a built-in sensor, the output of a command or script, a LibreHardwareMonitor value. | [Custom Sensors](docs/sensors/custom.md) |
| <a id="system-commands"></a>**System commands** | Lock, sleep, monitor off, volume, shutdown, restart as buttons and a service call; Hibernate and Log off (off by default). | [System Commands](docs/commands/index.md) |
| <a id="custom-commands"></a>**Custom commands** | Your own buttons: programs, PowerShell scripts, key presses, links, popup windows. | [Custom Commands](docs/commands/custom.md) |
| **Screenshot** | A picture of the screen when Home Assistant asks for one, as an image entity. Off until you turn it on at the PC. | [Screenshot](docs/commands/screenshot.md) |
| **Dashboard popup** | A Home Assistant dashboard, or any web page, in a small window above the tray. | [Dashboard Popup](docs/features/dashboard-popup.md) |
| **Display and audio** | The screen as a light in Home Assistant, the default audio device as a select, the volume of a single app. | [Display and Audio](docs/features/display-and-audio.md) |
| **Hotkeys** | A named key combination becomes an event in Home Assistant, to start automations from the keyboard. | [Hotkeys](docs/features/hotkeys.md) |
| <a id="windows-service"></a>**Windows service** | The same program as a system service, for what should work with nobody logged in. | [Windows Service](docs/features/windows-service.md) |
| <a id="updating-from-home-assistant"></a>**Updates from Home Assistant** | An update entity with a working Install button; silent when the service is installed; only installers signed by the publisher are run; a proxy of its own when GitHub needs one. | [Updating](docs/features/updates.md) |
| **Who may use it** | The settings, with the Home Assistant token and the commands, for every user of the PC or only for the ones you tick. | [Who May Use It](docs/features/users.md) |
| **Kiosk mode** | The tray app runs for the users of a kiosk PC, who cannot open, change or close it; it comes back when it is closed. | [Kiosk Mode](docs/features/kiosk.md) |
| <a id="danger-zone"></a>**Danger Zone** | Opt-in toolbox: MQTT cleanup, live monitor, debug log, factory reset, fast sensors. | [Danger Zone](docs/features/danger-zone.md) |
| <a id="connection-modes"></a><a id="home-assistant-integration"></a>**Connection** | MQTT, the Home Assistant WebSocket API, or both with automatic failover; a notification-only local HTTP API as a fallback. | [Connection Modes](docs/connection/index.md) |

<p align="center"><img src="docs/images/ha-device.png" width="800" alt="A Windows PC as a device in Home Assistant: media player, audio output select and command buttons"></p>

<p align="center"><img src="docs/images/ui-general.png" width="700" alt="General settings page"></p>

## Documentation

The full documentation is the website, **[hass-agent.com](https://hass-agent.com/)**, built from the pages under [`docs/`](docs/):

- [Get started](docs/getting-started/index.md): install, the installer and winget, security and privacy, [coming from HASS.Agent](docs/getting-started/migrating.md)
- [Features](docs/features/index.md): notifications, media player, dashboard popup, display and audio, hotkeys, Windows service, updates, who may use it, kiosk mode, Danger Zone
- [Commands](docs/commands/index.md): system commands and [custom commands](docs/commands/custom.md), with the key names
- [Sensors](docs/sensors/index.md): the built-in sensors, their [attributes](docs/sensors/attributes.md) and [polling profiles](docs/sensors/profiles.md), [custom sensors](docs/sensors/custom.md)
- <a id="mqtt-topics"></a><a id="ha-api-websocket-events"></a><a id="local-http-api"></a><a id="windows-firewall"></a>[Connection](docs/connection/index.md): connection modes, [MQTT](docs/connection/mqtt.md), [HA API](docs/connection/ha-api.md), the [local HTTP API](docs/connection/local-api.md) and the firewall rule
- <a id="build-from-source"></a><a id="minimal-development-setup"></a>[Building and development](docs/development.md): build from source, tests, GitHub Actions, the website
- [Contributing](CONTRIBUTING.md): reporting bugs, sending pull requests
- [Changelog](CHANGELOG.md): every release
- [Home Assistant integration](https://github.com/v1k70rk4/HASS.Agent.NET10-Integration): entities, services, events

---

## Code Signing

Starting with 10.6.8, the release assets (`HASS.Agent.NET10-Setup-<version>.exe`, its uninstaller, and `HASS.Agent.NET10.exe` in the zip) are signed with a Certum *Open Source* code signing certificate:

| | |
|---|---|
| Issued to | `Open Source Developer Viktor Révész` |
| Issued by | `Certum Code Signing 2021 CA` |
| SHA-1 thumbprint | `0C09522639318AF1069507568599DFC5B7F86EE4` |
| Timestamp | `time.certum.pl` (the signature stays valid after the certificate expires) |

To check a download, open its **Properties → Digital Signatures** tab, or from the Windows SDK:

```powershell
signtool verify /pa /v HASS.Agent.NET10-Setup-10.6.8.exe
```

Signing happens on the maintainer's machine through SimplySign, unlocked with a one-time code from the SimplySign app; the private key lives in Certum's cloud HSM and is never exported. The GitHub Actions build itself is unsigned — the signed files replace its assets on the release. A certificate this new has no SmartScreen reputation yet, so Windows may still show a *"Windows protected your PC"* prompt for a while; the publisher name on that prompt is what confirms the file is genuine.

From 10.9.0 on, every release also carries a [Sigstore](https://www.sigstore.dev/) signature per asset (`<asset>.sigstore.json`). A workflow of this repository makes it once the release is out: it checks that the file carries the Certum signature above, then signs it with the workflow's GitHub identity, without any key to keep. It shows that the file is the one this repository published, and it can be checked on any system with [cosign](https://docs.sigstore.dev/cosign/system_config/installation/):

```bash
cosign verify-blob HASS.Agent.NET10-Setup-<version>.exe \
  --bundle HASS.Agent.NET10-Setup-<version>.exe.sigstore.json \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-identity-regexp '^https://github\.com/v1k70rk4/HASS\.Agent\.NET10/\.github/workflows/sign-release\.yml@refs/(tags/v<version>|heads/main)$'
```

The last line names the workflow and where it ran: on the release's own tag, or on `main` when it was started by hand for that tag. It runs nowhere else.

## Privacy Policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

HASS.Agent .NET10 communicates only with:

- the **Home Assistant instance and/or MQTT broker configured by the user**, to provide its core functionality,
- the **GitHub API** (`api.github.com` / `github.com`), to check for application updates and download release assets.

No telemetry, analytics, or usage data is collected or transmitted.

---

## What Changed

### 10.15.0-beta.1

> **Beta.** Out on the beta channel: tick **Beta updates** under **About → Update settings** to be offered the beta, or take it from the [releases page](https://github.com/v1k70rk4/HASS.Agent.NET10/releases). The current stable release is **10.14.1**, below.

The first beta of 10.15.0: each audio device you choose gets a volume and a mute of its own in Home Assistant, the app's own notification window stands where you want it and in the size you want, and the media player in Home Assistant follows the PC at once. It carries on from the 10.14.2 betas: with these it is more than a patch release, so it goes on under a new number, and everything from those three betas is in it. Built on .NET 10.0.16, as 10.14.1. Works with the Home Assistant integration **10.6.7** or newer; the volume and mute entities, and the notification fields of their own, need the integration **10.15.0-beta.1**. Signed release.

**New in this beta**

- **New: a volume and a mute in Home Assistant for the audio devices you choose.** The media player sets the volume of one output. For any other output, and for a microphone, tick the device under **Volume and mute in Home Assistant** on the **Media player** page: it gets a volume (`number`) and a mute (`switch`) entity of its own in Home Assistant, whether it is the Windows default or not. The entities follow the device whichever way it is changed, at the PC or from Home Assistant, and they are unavailable while the device is not connected. No device is ticked by default. Needs the tray app's system sensors and the integration 10.15.0-beta.1. More in [Media player](docs/features/media-player.md#volume-and-mute-of-other-devices). Asked for in [#253](https://github.com/v1k70rk4/HASS.Agent.NET10/issues/253) by @Science4583, thank you!
- **New: the position and the size of the notification window.** The app's own notification window opened at the bottom right, in one size. **Window position** on the **Capabilities** page puts it at the bottom right, the bottom left, the top right, the top left or the center of its monitor, and **Window size** makes it normal, large (one and a half times) or extra large (twice), with its text, picture, fields and buttons. A single notification can choose too, with `position` and `size`. Several open windows make a pile. While the monitor has room, the pile of one position does not cover the pile of another, and a window that has no room in its size opens in the next smaller one. A Windows notification follows none of this. With the integration 10.15.0-beta.1 `monitor`, `position` and `size` have inputs of their own in the action's editor; inside `data` they work with any integration. More in [Notifications](docs/features/notifications.md#the-position-and-the-size-of-the-own-window). Asked for in [#261](https://github.com/v1k70rk4/HASS.Agent.NET10/issues/261) by @BuddySplash, thank you!
- **The media player in Home Assistant follows the PC at once.** A new track, play, pause and a volume change reach Home Assistant right away, where they took half a second to a second and a half before. The tray app acts on what Windows reports instead of waiting for its next round; the progress of a track alone still goes out at most once every two seconds. By @Tsuring in [#265](https://github.com/v1k70rk4/HASS.Agent.NET10/pull/265), thank you!
- **Fixed: the tray app's system sensors, switched on while connected over MQTT, sent no values.** Home Assistant was told of the sensors, but values came only after the next reconnect or a restart of the app. A save that switches them on or off now makes the connection again.
- **Sendspin: the log says the format of the stream.** The line about the output being opened names what comes from Music Assistant (the codec, the sample rate, the bits), and a new line says when that changes while the output stays open.
- **Simplified Chinese**: the texts of the volume device and of the notification monitor, by @natsu-tsuki in [#266](https://github.com/v1k70rk4/HASS.Agent.NET10/pull/266), thank you!
- **Libraries**: NAudio 3.4.0.

**From 10.14.2-beta.3**

- **New: the monitor of the notification window.** The app's own notification window always opened on the primary monitor, where it is easily missed by somebody working on another one. **Own window opens on** on the **Capabilities** page chooses the primary monitor, as before, the monitor with the mouse pointer, or one of the PC's monitors. A single notification can choose too, with `monitor` in the `data` object of the action. The window takes the scale of its monitor, and when a monitor is unplugged its windows move to the primary one. Where a Windows notification appears is still up to Windows. More in [Notifications](docs/features/notifications.md#the-monitor-of-the-own-window). Asked for in [#257](https://github.com/v1k70rk4/HASS.Agent.NET10/issues/257) by @BuddySplash, thank you!
- **Fixed: many notification windows at once ran over the top of the screen.** They go on in a new column now.
- **Fixed: closing the tray app ended in a crash.** Since 10.9.2, each time the tray app was closed, Windows recorded a crash of HASS.Agent. Nothing was lost by it, and nothing showed it but the Windows event log: the connections were closed by then.

**From 10.14.2-beta.2**

- **New: a volume device for the media player.** On a PC with several outputs in use, the Windows default is not always the one to turn up and down. **Volume device** on the **Media player** page chooses the output whose volume and mute the media player in Home Assistant works with: the Windows default, as before, or one of the PC's output devices. Nothing is re-routed: the default output of Windows stays what it was. The **Volume** and **Muted** sensors and the volume commands follow the same device. While the chosen device is not there (a headset unplugged, a TV switched off), the volume reads 0 and setting it does nothing: the app does not turn to another output in its place. The one exception is a device whose id Windows does not have at all, as in settings brought over from another PC: that one is looked up by its name, and the first active output of that name is used. An announcement still plays on the Windows default output. More in [Media player](docs/features/media-player.md#the-volume-device). Asked for in [#253](https://github.com/v1k70rk4/HASS.Agent.NET10/issues/253) by @Science4583, thank you!

**From 10.14.2-beta.1**

- **Fixed: over the HA API the tray app could stay off Home Assistant after a sleep, until it was started again.** Its entities went unavailable, and the log said nothing. Two ways into that are closed: a connection that was still open on the PC with nobody at the other end, and a part of the app that was stuck in a call into Windows while the old connection was being closed. The app now checks that Home Assistant answers, and connects again when it does not, as a rule within two minutes. A part that does not stop no longer holds up the next connection, over MQTT too, and connecting itself has a limit of one minute. Reported in [#246](https://github.com/v1k70rk4/HASS.Agent.NET10/issues/246) by @Z-weapon, thank you!
- **The log says why a HA API connection was lost**, and which part of the app did not stop in time.
- **A media player that cannot start no longer takes the HA API connection down.** The sensors and the commands keep working without it, as they already did over MQTT.
- **Fixed: the clipboard sensor left something open each time it was read.** "Clipboard text available" started a thread every five seconds, and the handles of those threads stayed open: thousands in a day. It asks Windows directly now, without a thread.
- **A program that does not end no longer holds up the sensors.** The Wi-Fi, "Sleep blocked" and command sensors read what another program writes, and wait for it only as long as they should, also when that program leaves another one running behind it.
- **Libraries**: WebView2 1.0.4402.50.

### 10.14.1

Fixes for the media player and for the speeds read from LibreHardwareMonitor: the progress bar in Home Assistant follows the playback, over the HA API the cover of what plays stays off Home Assistant's event bus, and a network or drive speed is reported in its own unit. Built on .NET 10.0.16, the .NET security update of December. Works with the Home Assistant integration **10.6.7** or newer; the integration **10.14.1** is out at the same time. Signed release.

**Media player**

- **Fixed: the media player's progress bar in Home Assistant kept jumping back.** Windows gives the position of a track as it was when the app that plays it last reported it, and many apps, browsers among them, report only on play, pause and seek. HASS.Agent sent that old position every two seconds, so the bar in Home Assistant moved on for a moment and then jumped back to the last pause or seek point. What is sent now is where the playback is at that moment, at the speed the app plays at. Reported in [#236](https://github.com/v1k70rk4/HASS.Agent.NET10/issues/236).
- **Over the HA API the cover of what plays stays off Home Assistant's event bus.** The cover went out as an event, and Home Assistant's recorder takes every event for one to store: for each cover over 32 KB it wrote `Event data for hass_agent_media_thumbnail exceed maximum size of 32768 bytes` in Home Assistant's log, and it kept the smaller ones in its database. The app hands the cover to the integration with a command now, as it does a screenshot. This takes the integration 10.14.1; with an older one the cover goes as before. Nothing changes over MQTT.
- **A media player that is just closing no longer leaves a warning that ends in nothing.** When an app that plays something closes, Windows can fail a call with a code and no text, and the log had `Unable to publish media state: COMException in MediaSessionService.BuildStateMessageAsync:` with nothing after it. The line names the code now, and a failure that is gone two seconds later is not a warning any more.

**Sensors**

- **Fixed: a network or drive speed read from LibreHardwareMonitor.** LibreHardwareMonitor shows a speed in KB/s below 1 MB/s and in MB/s above it, and the custom sensor passed on the number without the unit: a sensor made while the adapter was idle reported a download of 43 MB/s as 43, less than a slow one. The sensor now reports the speed in its own unit. A sensor made before keeps its unit and reports the right number; a new one gets `MB/s`, which Home Assistant knows as a data rate, so the unit can be changed on the entity. The number is counted as Home Assistant counts it (1 MB/s is 1 000 000 B/s), about 5% above what LibreHardwareMonitor shows, which counts in 1024s. More in [Custom sensors](docs/sensors/custom.md#lhm-librehardwaremonitor).

**Translations and libraries**

- **Italian**: a feature that is off is *disattivata*, like its *Attiva* and *Disattiva* buttons, by @lollox80 in [#239](https://github.com/v1k70rk4/HASS.Agent.NET10/pull/239), thank you!
- **Built on .NET 10.0.16** (SDK 10.0.405), the .NET security update of December. Windows Update does not patch the runtime inside the app, so this release is how its fixes reach it. Two of them are in how .NET reads JSON, and the app reads JSON in every message from Home Assistant and from the MQTT broker (CVE-2026-136570, CVE-2026-128145): a crafted message could have used up memory or processor time. The rest are in parts the app is not known to reach.
- **Libraries**: WebView2 1.0.4370.26, and the 10.0.16 builds of the two System packages.

<details>
<summary><b>10.14.0</b></summary>

The everyday settings out of the Danger Zone, a proxy for the updates, an About page with the update settings in dialogs of their own, and settings saves that keep what another user's app changed. With them update errors that say why, media covers over MQTT with a broker that sets no packet limit, the app in Italian, and a log that says which part of the app wrote each line. Built on .NET 10.0.15, as 10.13.1. Works with the Home Assistant integration **10.6.7** or newer; the integration **10.14.0** is out at the same time. Signed release.

**Settings and the About page**

- **The everyday settings are out of the Danger Zone.** They are where you would look for them, and no longer need the Danger Zone switched on: backup and restore (export, import, import from HASS.Agent) on the General page; Users of this PC and Kiosk mode on the Service page; the beta channel and *Updates only at this PC* on the About page. The Danger Zone keeps its tools: MQTT maintenance, republishing the discovery, the debug log, the live MQTT monitor, factory reset and fast sensors. See [Danger Zone](docs/features/danger-zone.md).
- **The About page, tidied up.** A **Website** button opens [hass-agent.com](https://hass-agent.com/). Below it an **Updates** box laid out like the Service page: **Check updates**, **Update settings...** (the beta channel, updates only at this PC) and **Proxy settings...**, the last with the proxy in use next to it. Each dialog saves with its own Save button. While a check or a download runs, the two settings buttons wait.
- **Two users' apps no longer undo each other's settings.** Every user's app of a PC, and the service, share one settings file, and each wrote it whole: a save put back the old value of whatever another one had changed meanwhile. A save now writes only what was changed in it, over the file as it is, and the apps take turns saving. A save that cannot replace the settings file keeps what was in it, so a write cut short loses nothing.

**Updates**

- **A proxy for the updates.** The update checks and downloads (GitHub, the only place on the internet the app talks to) go through the proxy Windows is set to, as before, or through one set under **About → Proxy settings**: `http://`, `https://` or `socks5://`, for a proxy app such as Clash or v2rayN that is not set as Windows' proxy. A proxy that asks for a login gets the user name and password typed in there, kept like the MQTT password and left out of a settings export. **Test** tries what is filled in before it is saved. Home Assistant and everything else on the home network never go through it, and an installer still runs only with the publisher's signature. Asked for in [#205](https://github.com/v1k70rk4/HASS.Agent.NET10/issues/205). See [A proxy for the updates](docs/features/updates.md#a-proxy-for-the-updates).
- **Update errors say why.** A failed update check, download or install said only "The SSL connection could not be established" or "An error occurred while establishing a connection to the proxy tunnel". The reason under it comes too now, such as a certificate the proxy showed that is not trusted, or a SOCKS proxy that refused the login: on the About page, in the proxy dialog's Test, in the log and in Home Assistant.
- **Home Assistant follows a change of channel or proxy at once.** Saved in the dialogs, the update entity is checked anew and sent. An answer checked with the old channel or proxy never goes out for the new one, and an earlier check's answer never replaces a later one's.

**Fixed**

- **Fixed: media covers and screenshots were dropped over MQTT when the broker sets no packet limit.** A broker that sends no Maximum Packet Size came through as a limit of 0, so every cover was "over the 0 KB limit" and the media player in Home Assistant had no picture; a screenshot asked for over MQTT was dropped too. No limit now means the app's own 512 KB. When the broker does set a limit, the log says so at connect, and a cover too large for it says so too. Reported in [#221](https://github.com/v1k70rk4/HASS.Agent.NET10/issues/221) by @RockJesus, thank you!

**The log**

- **The log says which part of the app wrote each line.** The tray app, the service and the setup steps write one file, so the same warning from the tray app and the service looked like one line written twice. Each line now has `[tray]`, `[service]` or `[setup]` after its level. A system command says how it came from Home Assistant, as `Executing system command: shutdown (from Home Assistant over MQTT)`. A connection from Music Assistant that a sleep dropped is no longer an error with its whole stack trace: like the other connections that closed, it is one warning line, and only when Music Assistant does not connect again.

**Translations and documentation**

- **Italian**, by @lollox80 in [#225](https://github.com/v1k70rk4/HASS.Agent.NET10/pull/225), thank you! It is on the General page, for the app and for the names of the entities in Home Assistant.
- **Simplified Chinese**: the texts of 10.13.1 in [#214](https://github.com/v1k70rk4/HASS.Agent.NET10/pull/214), then the whole translation gone over again in [#224](https://github.com/v1k70rk4/HASS.Agent.NET10/pull/224) and [#227](https://github.com/v1k70rk4/HASS.Agent.NET10/pull/227), with the Chinese page of the website, all by @natsu-tsuki, thank you!
- **The documentation has a website of its own**, [hass-agent.com](https://hass-agent.com/), with a short page in Hungarian, German, Russian and Simplified Chinese. Thank you to @natsu-tsuki for going over the Chinese one in [#213](https://github.com/v1k70rk4/HASS.Agent.NET10/pull/213).
- **The documentation says a double click on the tray icon opens the settings.** It said a click; a single click opens the dashboard popup, and only with **A click on the tray icon opens it** ticked on the Capabilities page.

</details>

Older versions are in the [changelog](CHANGELOG.md).

---

## Status

This is a project of its own, not the original LAB02 release line, and it is not affiliated with it. It began as a fork of HASS.Agent and has been developed independently since.

The goal is a focused Windows/Home Assistant companion that keeps the useful HASS.Agent ideas, drops legacy weight, and is built around .NET 10, MQTT or the HA API, and a tray app/service split. The classic client stays with its own project; the integration keeps a [`legacy` branch](https://github.com/v1k70rk4/HASS.Agent.NET10-Integration/tree/legacy) for it.

## License

MIT
