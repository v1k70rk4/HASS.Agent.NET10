---
title: Notifications
description: Home Assistant notifications on Windows with HASS.Agent .NET10, with pictures, buttons and text fields, as a Windows notification or in the app's own window; what is pressed and typed comes back to Home Assistant.
---

# Notifications

Receive Home Assistant notifications on Windows, as a Windows notification or in the app's own window.

<figure class="shot" markdown>
![A notification as a Windows notification, with a picture, a text field and two buttons](../images/notify-toast.png){ width="360" }
![The same notification in the app's own window](../images/notify-window.png){ width="400" }
<figcaption>The same notification as a Windows notification and in the app's own window</figcaption>
</figure>

Supports actionable notifications: buttons on the notification send an action event back to Home Assistant, so automations can react to user choices.

```yaml
action: hass_agent.send_notification
target:
  entity_id: notify.my_pc_notifications
data:
  title: Home Assistant
  message: "Would you like to turn on the lights?"
  actions:
    - action: lights_on
      title: "Turn on"
    - action: lights_off
      title: "Turn off"
```

Button presses arrive in Home Assistant on the device's *Notification actions* event entity, and as a `hass_agent_notifications` event on the event bus.

## Pictures, text fields and more

> From 10.9.0.

Besides `message` and `title`, the action takes these fields. In the Home Assistant editor each has an input of its own (integration 10.9.0 or newer; with an older one they go inside a `data` object of the action, which still works):

| Field | What it does |
|-------|--------------|
| `actions` | Buttons, each with an `action` (what comes back) and a `title` (what the button says). Up to five. |
| `image` | A picture to show: a web address. With the integration 10.9.0 or newer also a path on Home Assistant (`/local/doorbell.jpg`, `/api/camera_proxy/camera.front_door`) or simply a camera or image entity (`camera.front_door`); the integration makes it fetchable for a few minutes, and the PC keeps its own copy. |
| `inputs` | Text fields, each with an `id` and a `title` (the hint shown in the empty field). Up to five. What was typed comes back with the pressed button, in `input`, by id. With no button of your own, a *Send* button is added, and its action is `reply`. |
| `duration` | Seconds on screen, 1 to 60 (default 10). Windows knows two lengths for its own notifications: above 10 it uses the long one, about 25 seconds. |
| `style` | `toast` or `window`: the [notification style](#notification-style) for this one notification, whatever the setting says. |
| `monitor` | `primary`, `pointer` or a monitor of the PC: the [monitor](#the-monitor-of-the-own-window) the app's own window opens on, for this one notification (10.15.0+). |
| `position` | `bottom_right`, `bottom_left`, `top_right`, `top_left` or `center`: [where on its monitor](#the-position-and-the-size-of-the-own-window) the app's own window stands, for this one notification (10.15.0+). |
| `size` | `normal`, `large` or `extra_large`: [how big](#the-position-and-the-size-of-the-own-window) the app's own window is, for this one notification (10.15.0+). |

`monitor`, `position` and `size` are for the app's own window only: a Windows notification does not follow them. They have an input of their own with the integration 10.15.0 or newer. With an older one they go inside a `data` object of the action.

```yaml
action: hass_agent.send_notification
target:
  entity_id: notify.my_pc_notifications
data:
  title: Doorbell
  message: "Somebody is at the front door."
  image: camera.front_door
  style: window
  duration: 30
  inputs:
    - id: answer
      title: "Say something through the intercom"
  actions:
    - action: open_door
      title: "Open"
    - action: speak
      title: "Speak"
```

The event for the pressed button then carries what was typed:

```yaml
action: speak
input:
  answer: "Leave it at the door, please"
device_name: MY-PC
```

## Notification style

> From 10.9.0.

The **Notification style** on the Capabilities page decides how a notification is shown:

- **Windows notification** (the default). Windows shows it like any other notification: it follows Do not disturb and focus sessions, it is held back while a full-screen game or a presentation runs, and it stays in the notification centre afterwards, where its buttons still work. If notifications are turned off for HASS.Agent in the Windows settings, the app uses its own window instead.
- **Own window.** A small always-on-top window in the corner of the screen, visible whatever Windows is doing. It does not take the keyboard focus when it appears, and it closes on its own after the duration, unless somebody has started typing into it.

A single notification can choose with `style`, so the doorbell can use the window while everything else stays a Windows notification.

<figure class="shot" markdown>
![The notification settings on the Capabilities page](../images/ui-capabilities-notifications.png){ width="600" }
<figcaption>The notification settings on the Capabilities page: the style, and the monitor, the position and the size of the own window</figcaption>
</figure>

### The monitor of the own window

> From 10.15.0.

On a PC with several monitors, **Own window opens on**, below the style, decides where the app's own window appears:

- **Primary monitor** (the default): the primary monitor of Windows, as before.
- **Monitor with the mouse pointer**: the monitor the mouse pointer is on when the notification comes. The window stays there while it is open.
- **One of the PC's monitors**, by its name and its screen, such as *LG IPS FULLHD (DISPLAY2)*. While it is not connected, the window opens on the primary one; the monitor stays chosen, and the list shows it as *not connected*. A monitor that is connected to another socket is found again by its model, when it is the only one of that model.

A single notification can choose with `monitor`:

```yaml
action: hass_agent.send_notification
target:
  entity_id: notify.my_pc_notifications
data:
  title: Doorbell
  message: "Somebody is at the front door."
  style: window
  monitor: pointer
```

Besides `pointer` and `primary`, `monitor` takes a monitor's own name (`LG IPS FULLHD`), its screen (`DISPLAY2`, as the *Active displays* sensor has it) or just the number of that (`2`). Windows can give the screens other numbers when a monitor comes or goes, so the name is the safer one. When no monitor is called so, the setting decides.

Where a Windows notification appears is up to Windows; this setting does not change it.

### The position and the size of the own window

> From 10.15.0.

**Window position** and **Window size**, below the monitor, decide where on that monitor the app's own window stands and how big it is:

- **Position:** bottom right (the default, as before), bottom left, top right, top left, or the center of the monitor. Several open windows make a pile: upwards from the bottom, downwards from the top and from the center. The piles of two positions do not cover each other while the monitor has room: the later window stands beside the other pile.
- **Size:** normal (the default, as before), large (one and a half times) or extra large (twice). Everything grows with the window: the text, the picture, the fields and the buttons. A window that has no room on its monitor in the chosen size opens in the next smaller one, and an open window that comes to a monitor with less room (its own was unplugged) shrinks the same way.

A single notification can choose with `position` and `size`:

```yaml
action: hass_agent.send_notification
target:
  entity_id: notify.my_pc_notifications
data:
  title: Doorbell
  message: "Somebody is at the front door."
  style: window
  position: center
  size: large
```

With a value that is none of those in the table above, the setting decides.

Both are for the app's own window only. How big a Windows notification is and where it stands is up to Windows; these settings do not change it.

**Custom name** (10.10.0+), right below: the name above the Windows notifications and the title of the app's own window, *HASS.Agent .NET10* unless you tick it and write your own, for example to tell several PCs apart. Windows keeps that name in the app's registration, which the app writes again at every start, so the app puts your name back each time. It is one name for all notifications of the PC. Windows keeps the name it read for the app while the app has notifications in the notification centre, so saving a changed name clears the app's notifications from there; the next one shows the new name.

<figure class="shot" markdown>
![A notification in the Windows notification centre, with its text field and buttons](../images/notify-center.png){ width="360" }
<figcaption>It stays in the notification centre, buttons and all</figcaption>
</figure>

## Where the notifications go

Notifications are handled by the tray app, in the session of the logged-in user: the Windows service has no screen to show them on. On a PC with nobody logged in a notification is lost; an automation that must not lose one can check the PC's *Session state* or *Logged in user* sensor first.

The Home Assistant side is the integration's `notify` entity and its `hass_agent.send_notification` action: [Services](../integration/services.md).
