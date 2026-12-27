---
title: Media player
description: The Windows PC as a media player in Home Assistant with HASS.Agent .NET10, with cover art, volume, TTS and announcements that are heard on a muted PC, and turning the PC on and off from the player.
---

# Media player

The active Windows media session in Home Assistant as a `media_player` entity:

- current title, artist, album and the cover art
- play / pause / stop
- next / previous track
- seek
- volume and mute control
- TTS playback (Home Assistant's TTS engine makes the audio, the PC plays it)
- announcements, which are heard even on a muted PC

The media player uses the Windows global media transport sessions for playback control and a Windows audio endpoint for volume and mute (the default output, unless you [choose another one](#the-volume-device)), so it follows whatever plays: Spotify, a browser, the Movies & TV app, a game. It is handled by the tray app, since the session belongs to the logged-in user.

When Windows reports a new track, play, pause or a volume change, the tray app groups events that arrive together and sends the new state to Home Assistant right away. Updates for playback progress alone go out at most once every two seconds. Home Assistant advances the position in between. If a player sends no notifications, the tray app still checks every two seconds.

<figure class="shot" markdown>
![The Media player page of the app](../images/ui-media-player.png){ width="700" }
<figcaption>The Media player page: the volume device, and the devices that get a volume and a mute of their own</figcaption>
</figure>

## The Media player page

Its settings are on the **Media player** page of the app (10.10.0+):

- **Media player (tray app)**: the switch for the whole entity.
- **Send the cover art to Home Assistant**: off, the entity keeps the title and the controls but shows no picture. Over the HA API the picture travels as base64 and is a third larger than over MQTT, which is one reason to switch it off.
- **Volume device** (10.15.0+): the output whose volume the media player sets, see [below](#the-volume-device).
- **Announcements**: see below.
- **Turning the PC on and off from Home Assistant**: nothing to set on the PC. The media player's *turn on* and *turn off* live in the integration's options in Home Assistant (**Settings → Devices & services → HASS.Agent → Configure**) and are off until you turn them on there; the page tells which of sleep, hibernate and shutdown this PC allows, as ticked under **Capabilities → System commands**. The integration's [Entities](../integration/entities.md#turning-the-pc-on-and-off-with-the-media-player) page explains the options.

## The volume device

> From 10.15.0.

The media player's volume and mute work on the Windows default output device. On a PC with several outputs in use, where the default is not the one you turn up and down, **Volume device** on the **Media player** page chooses another one:

- **Windows default**: as before, and the device is followed when the default changes.
- **An output device of the PC**: the media player's volume slider, mute, volume up and volume down in Home Assistant work on this device, and the volume and the mute it shows are this device's. Volume up and down also unmute it, as the volume keys of Windows do. Nothing is re-routed: the default output of Windows stays what it was.

The **Volume** and **Muted** sensors and the `volume_up`, `volume_down` and `toggle_mute` [system commands](../commands/index.md) follow the same device, so they keep saying the same as the media player. The `volume_up` and `volume_down` commands move the volume by 5 % and leave the mute as it is, on any device; it is the media player's volume up and down that unmute.

While the chosen device is not there (a headset unplugged, a TV switched off), the volume reads 0 and setting it does nothing: the app does not turn to another output in its place, as long as Windows still knows the chosen one. The log has a line when that starts and when the device is back, and the device stays chosen; the list on the page shows it as *not connected*.

The app knows the device by its Windows id, so two devices of one name (two monitors of one model) are told apart, also while one of them is off. A device that Windows gave a new id (a headset paired again, a driver installed again) is a new device for the app too while Windows still lists the old one: choose it again on the page.

The name decides only when Windows does not have the saved id at all: in settings brought over from another PC, or once Windows has dropped the old entry. The app then takes the first active output of the saved name by itself, with no new choice, and the volume and the mute go to that output; with two outputs of one name it may not be the one you meant, so choose the device on the page to settle it.

An [announcement](#announcements) plays on the Windows default output, so its volume is set there, whatever is chosen here.

## Volume and mute of other devices

> From 10.15.0, with the integration 10.15.0 or newer.

The media player sets the volume of one device. For any other output, and for a microphone, tick the device under **Volume and mute in Home Assistant** on the Media player page. Each ticked device gets two entities of its own in Home Assistant:

- a **volume** (`number`, 0 to 100 percent),
- a **mute** (`switch`; on means muted).

They follow the device whichever way it is changed, at the PC or from Home Assistant, and they work whether the device is the Windows default or not. Setting one does not change where the sound plays.

- A device is kept by its Windows id, so another device of the same name is never taken for it. Its entities carry the name the device had when it was ticked. Settings copied from another PC list that PC's devices as not connected: untick them and tick the devices of this PC.
- While a ticked device is not connected, its entities are *unavailable*; they are back with the device. Unticking a device removes its entities.
- No device is ticked by default: a PC can have a dozen of them.
- The values go with the tray app's system sensors, so **System sensors — tray app** has to be ticked on the Capabilities page.

## Announcements

> From 10.10.0, with the integration 10.10.0 or newer.

A `media_player.play_media` action sent with `announce: true` (a TTS message, `tts.speak` with the PC as its target, a doorbell sound) is meant to be heard. With **Announcements** on:

1. **Unmute and set the volume for an announcement, then put it back**: the PC is unmuted and set to the **announcement volume** (70 % unless you change it).
2. **Pause what is playing and go on with it afterwards**: what was playing is paused.
3. The sound plays.
4. The volume, the mute and the playback go back to what they were.

Without the flag, `play_media` plays at the current volume, as before. A pause or a stop from Home Assistant while the sound plays cuts it and puts everything back (the card shows pause; `media_player.media_stop` works from an automation). With both boxes off, a muted PC stays silent. An older integration plays the sound at the current volume.

Home Assistant's own TTS sends the flag by itself, so a `tts.speak` aimed at the PC is an announcement:

```yaml
action: tts.speak
target:
  entity_id: tts.google_translate_en_com
data:
  media_player_entity_id: media_player.my_pc
  message: "The washing machine is done."
```

A sound file the same way, with `media_player.play_media` and `announce: true`:

```yaml
action: media_player.play_media
target:
  entity_id: media_player.my_pc
data:
  media_content_id: https://homeassistant.local:8123/local/doorbell.mp3
  media_content_type: music
  announce: true
```

The idea comes from a fork by @VorlonCD.

## Sendspin player (Music Assistant)

> From 10.13.0. Needs Music Assistant 2.10.7 or newer.

The PC can be a player of [Music Assistant](https://music-assistant.io/) over [Sendspin](https://www.sendspin-audio.com/), its protocol for synchronized audio: it plays what Music Assistant sends it, in sync with the other players of its group, in another room, on a speaker, on another PC. This is apart from the media player above, which shows and controls what plays on the PC. In Music Assistant the PC is a player like the others, and Home Assistant gets it from Music Assistant's integration as Music Assistant's own media player, not from this one.

It is off until you turn it on, in the **Sendspin player (Music Assistant)** card on the **Media player** page:

1. Tick **Use this PC as a Sendspin player**, and press **Save**.
2. **Player name**: the name in Music Assistant, the device name when left empty.
3. **Output**: **Windows default**, which follows the default when it changes, or a device of its own by name.
4. Pair it. The player shows up in Music Assistant on its own, and Music Assistant asks for its pairing token. **Copy pairing token** puts it on the clipboard; paste it there.

<figure class="shot" markdown>
![The Sendspin player card on the Media player page](../images/ui-media-player-sendspin.png){ width="700" }
<figcaption>The Sendspin player card, further down on the Media player page</figcaption>
</figure>

The status line under the settings says what the player is doing: waiting for Music Assistant, connected, not paired yet, playing (what, and on which output), or what is in the way.

### Connecting

- **Music Assistant finds this PC on the network** (the default): the PC announces itself on the local network (mDNS) and Music Assistant connects to it on port 8928. Setup lets the app through the Windows firewall for this, on private networks only, the same way as the [Local API](../connection/local-api.md). A network set to *Public* in Windows keeps it out.
- **Connect to this Music Assistant**: the PC connects to the address you give: the host or IP address of Music Assistant (`192.168.1.10`), with a port when it is not 8927 (`192.168.1.10:8927`), or a whole `ws://` address. For a network where the PC is not found (another subnet, a VPN, mDNS filtered out).

### Pairing

The connection is encrypted, and Music Assistant only plays to a player it is paired with. The pairing token carries the player's key and a secret of its own; once paired, it is not needed again. **New token** makes another one; the old one no longer pairs, and a Music Assistant already paired stays paired.

The PC is the player, not a Windows user: its keys and pairings are the PC's, next to the settings in `ProgramData\HASS.Agent.NET10\sendspin`, protected for the machine and open to whoever may use the settings ([Who may use it](users.md)). They are not in the settings file, so an export or a backup restored on another PC does not make a second PC with the same player; a factory reset makes a new one.

The token can also be had from the command line, for a PC set up by a script or by Intune, or a kiosk PC whose app has no window. It goes to standard output, and without `--quiet` to the clipboard as well; `--new` makes a new one. It is run by an account that may use the settings, and exits with 1, the reason on standard error, when there is no token:

```powershell
$token = & "C:\Program Files\HASS.Agent .NET10\HASS.Agent.NET10.exe" --sendspin-token --quiet | Out-String
```

When Music Assistant unpairs the player, the app writes it in its log and the status turns to *Connected, but not paired yet*; pair it again with the token and it comes back by itself, without a restart.

Only the app in the session at the PC's own screen plays: another user's session, or one over Remote Desktop, says so and stays quiet, and when the screen goes to another user, so does the player. On a [kiosk](kiosk.md) PC, turn the player on and pair it from an account that may change the settings; the kiosk user's app then plays with that pairing.

### Sound

- **The volume** Music Assistant sets is the player's own, not the volume of Windows: what else plays on the PC stays as it is.
- **An output that goes away** (a headset unplugged, a device disabled, a TV that drops its HDMI audio) is no error: the player moves to the default, or waits for its own device and goes on when it is back, and stays in its group meanwhile. With no output at all, the status says so. A TV that is only switched off usually keeps its HDMI audio, and the player plays on into it.
- **An announcement** of the app (see above) silences the player while it plays, when *Pause what is playing* is on, and turns it down otherwise; the group plays on.
- **A user switch** at the PC's screen hands the player over to the new session within a few seconds, and the group plays on. An update of the app does the same. Closing the app, or turning the player off, takes the PC out of its group in Music Assistant, and a group it led stops; add it to the group again when it is back.

### When it does not work

| Status | What to do |
|---|---|
| Waiting for Music Assistant to connect | Music Assistant has not found the PC: check that the network is *Private* in Windows, or use **Connect to this Music Assistant**. |
| Connected, but not paired yet | Paste the pairing token in Music Assistant. |
| This Music Assistant is too old | Update Music Assistant to 2.10.7 or newer. |
| Port 8928 is in use | Another Sendspin player on the PC (such as Sendspin for Windows) has it. The player tries again every half minute, and on **Save**. |
| No output device | Windows has no output to play on, or the output chosen under **Output** is not there (a TV switched off); the player goes on when it is back. Or choose another output and press **Save**. |
| Not playing here | This app is not in the session at the PC's screen; the one that is plays. |
| This Windows account may not change the settings | A kiosk user's app, with no player set up yet: turn it on and pair it from an account that may change the settings. |

Short gaps with a radio station come from the stream itself: the player fills a gap in what the server sends with silence, so that it stays in time with the others. With the verbose log on ([Danger Zone](danger-zone.md) → **Debug log**), the log of the app shows each one.

## In Home Assistant

The player is one entity of the PC's device, with the cover art on its card, and `media_player.play_media` takes a URL of any audio file the PC can fetch, besides the TTS. [Entities](../integration/entities.md) lists what the integration creates.
