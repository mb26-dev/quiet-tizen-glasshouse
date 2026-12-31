<p align="center"><img src="https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/logo.png" width="128" alt="Quiet Home logo"></p>

<h1 align="center">Quiet Tizen Glasshouse</h1>

<p align="center">
<a href="https://github.com/mb26-dev/ha-quiet-home"><img src="https://img.shields.io/badge/Home%20Assistant-integration-41BDF5?logo=homeassistant&logoColor=white" alt="Home Assistant integration"></a>
<img src="https://img.shields.io/badge/Samsung-Tizen%206.5-1428A0?logo=samsung&logoColor=white" alt="Samsung Tizen 6.5">
<a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green" alt="License MIT"></a>
<a href="https://ko-fi.com/mb26dev"><img src="https://img.shields.io/badge/Ko--fi-support-FF5E5B?logo=ko-fi&logoColor=white" alt="Ko-fi"></a>
</p>

The [Glasshouse](https://github.com/rorygallagher2024/glasshouse) home screen, ported from LG webOS to a **Samsung Tizen TV**, running inside the
[Quiet Tizen](https://github.com/jss8649/quiet-tizen) launcher, with Home Assistant built in.

Tested on a Samsung UA75BU8100 (BU8100, Tizen 6.5) with a Fire TV Stick 4K Max on HDMI 2.

![TV dashboard](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/dashboard-2026-12.jpg)

## What it does

- **TV dashboard.** A full screen Home Assistant home page: clock and weather, a "now" line that only shows what is going on (doors open, washer progress and minutes left, mail waiting, what the speaker plays, kettle temperature while heating), three cards for energy and bill, parcels and fuel price with a 30 day trend, and four buttons: Fire TV, Cameras, TV Mode and Apps. All data comes from one Jinja template that HA renders, so you decide what goes in. Without a `dash_template` the Glasshouse home below is shown as before.
- **TV Mode.** One button dims the living room down to the TV lights, a second press brings the lights back the way they were (an HA script, example included).
- **Cameras.** A camera page with live MJPEG tiles and a full screen view, through HA's WebRTC Camera integration or go2rtc.
- **Phone web page.** Open `http://<tv-ip>:8140` on your phone: control (inputs, volume, TV Mode, screensaver, cameras), a full remote, metrics (load, memory, swap, storage, Wi-Fi), apps, picture, Home Assistant status, the log, and a Privacy page that reads Samsung's own consent settings (Viewing Information, Interest-Based Ads) and checks whether Samsung ad servers, ACR viewing data and the advertising ID are blocked by your DNS (AdGuard, Pi-hole, router). Protected with the LAN key, add it to your Home Screen for an app-like remote.
- **Doorbell camera.** A live camera picture pops up over whatever is on screen, also over HDMI and apps (a go2rtc stream or a Home Assistant camera).
- **Questions with answers.** Home Assistant asks on the TV ("Laundry done, light in the bathroom?"), you answer with OK on the remote or on the phone page, and Home Assistant gets the event `quiet_home_answer`.
- **Quick controls.** Lights and air conditioning from `quick_controls` as an overlay over any picture, toggled with the remote.
- **Sleep timer.** 30 to 120 minutes from the phone page or Home Assistant; a minute before, the TV warns you.
- **Your own background.** On the phone page under Appearance: time-of-day pictures, one of your photos, your photos in rotation (a new one every 10 minutes) or black. The same photos run in the screensaver, a new one every minute.
- **Evening dimming and screensaver delay.** A darker dashboard and screensaver from 19:00 to 06:00, and a screensaver delay of 2 to 30 minutes or off, both set on the phone page.
- **Screensaver content.** Switch each screensaver value and each extra line on or off on the phone page.
- **Message history.** The phone page lists the last 60 popups, questions, camera popups and answers, kept on the TV across restarts.
- **Inputs.** Rename or hide HDMI inputs on the phone page.
- **Backup and restore.** One button on the phone page saves everything set there (settings, photos, input names, screensaver choices, messages) as a file; restore brings it back after a reinstall, for example when a Samsung update took root away.
- **Turns itself off.** Optional: when every person in Home Assistant (with a tracker) has been away for 10 minutes, or at night (22:00 to 06:00) after the screensaver has run for 30 to 120 minutes. The TV warns for one minute first; any key keeps it on.
- **What the TV really reports.** Model, firmware, Wi-Fi network, chip temperature, use and clock of each CPU core, whether a firmware update has been downloaded, and every running app and service (from the TV's app manager) under Metrics. Nothing on the phone page is a placeholder.
- **Fast Home key.** When the TV wakes from standby or you press Home, the running launcher is brought back to the front instead of starting a second copy, so there is no flash of the old screen.
- **Glasshouse UI on Tizen.** The original `home.html` runs in the TV's own WebView (Chromium 85). A small C# backend inside the Quiet Tizen launcher serves it on `127.0.0.1` and answers the API calls Glasshouse expects (apps, inputs, layout, weather).
- **Home Assistant row.** Lights, fans and switches as tiles. OK toggles, hold OK opens the card, CH up/down dims or changes speed.
- **Weather and sensor values from HA.** Weather entity plus up to four values (temperature, air quality, power, ...) at the top.
- **Notifications from HA, over everything.** A small popup bottom right, also on top of HDMI (Fire TV, console). Fired with one HA event.
- **Screensaver.** Clock, date, what is playing right now (from the dashboard data), weather and up to five values (temperature, PM2.5, CO2, power, ...) over a dimmed wallpaper that changes with the time of day.
- **Fire TV remote wakes the TV input.** Press any key on the Fire TV remote while the home screen is open and the TV switches to HDMI 2 at once (needs a rooted Fire TV, see below).
- **New app icons.** One glass tile style for all apps.

| Phone web page | Metrics on a computer |
|---|---|
| ![Phone](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/web-phone-2026-12b.jpg) | ![Metrics](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/web-metrics-2026-12.jpg) |

| Screensaver | Glasshouse home with HA row and notification |
|---|---|
| ![Screensaver](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/screensaver.jpg) | ![Notification](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/notify.jpg) |

![Wallpapers by time of day](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/wallpapers.jpg)

![App icons](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/app-icons.png)

## Requirements

- A Samsung TV that already runs **Quiet Tizen** (newer TVs directly, Tizen 6.x with the adapted branch, see below). Its tooling takes care of everything: it uses temporary root only while installing files, no permanent root is needed for daily use. This repo does not root anything, it only adds to the launcher.
- Home Assistant with a long-lived access token.
- Optional: a rooted Fire TV (Magisk) for the remote key relay.

## Layout

| Path | Content |
|---|---|
| `src/` | C# sources that go into the Quiet Tizen launcher (`launcher/src`) |
| `assets/` | Wallpapers, app icons, Glasshouse web UI (`res/quiet-home/`) |
| `config/quiet-home-ha.example.json` | Home Assistant config for the TV |
| `homeassistant/tv_popup_script.yaml` | HA script to send a popup to the TV |
| `homeassistant/dash_template.j2` | Example data template for the TV dashboard |
| `homeassistant/tv_mode_script.yaml` | HA script for the TV Mode button |
| `firetv/qh-keyrelay.sh` | Fire TV key relay (Magisk `service.d`) |

## Which Quiet Tizen to start from

| Your TV | Start from |
|---|---|
| Newer Samsung TVs (Tizen 7 and later, 2023 on) | [Opt-quiet-tizen](https://github.com/minicmExtreme9/Opt-quiet-tizen), `main`. Root and install are supported out of the box, the easy path. |
| Tizen 6.x (2021/2022 models such as the BU8100) | Not supported by Quiet Tizen itself. Use the adapted branch [`ua75bu8100-tizen6`](https://github.com/mb26-dev/Opt-quiet-tizen/tree/ua75bu8100-tizen6) of my fork (retargeted to .NET Core 3.1, Tizen 6 window API). |

Quiet Home was developed on the Tizen 6 branch. On newer TVs keep the launcher's own `Home.csproj` (step 2) and please report anything that does not build or run, see [Testers wanted](#testers-wanted).

## Install

1. Clone the Quiet Tizen version for your TV (table above) and build it once the normal way, so you know your toolchain works.
2. Copy `src/*.cs` into `launcher/src/`, replacing the files with the same name. On Tizen 6.x also copy `src/Home.csproj`; on newer TVs keep the launcher's own one.
3. Copy everything in `assets/` into the launcher's resource folder `res/quiet-home/`.
4. Build and deploy the launcher as described in Opt-quiet-tizen.
5. Copy `config/quiet-home-ha.example.json` to the TV as `/opt/usr/home/owner/data/quiet-home-ha.json`, fill in your HA URL, token, weather entity and the entities you want, then restart the launcher.

### Config

| Key | Meaning |
|---|---|
| `url`, `token` | Home Assistant address and long-lived token |
| `weather` | Weather entity, e.g. `weather.home` |
| `weather_city` | Name shown next to the weather |
| `values` | Up to five entities for the screensaver, the first four also on the Glasshouse home (`entity`, `label`, `decimals`) |
| `cards` | Entities in the Home Assistant row (lights, fans, switches) |
| `web_home` | `true` uses the Glasshouse web UI, `false` the native one |
| `lan_key` | Shared key for the LAN API on port 8140. Leave empty to turn the LAN API off |
| `dash_template` | Jinja template that renders the dashboard data as one JSON object. Empty = no dashboard, Glasshouse home only |
| `controls` | Extra entities the dashboard may switch, e.g. `script.tv_mode_toggle` |
| `tv_remote` | HA remote entity of the TV (Samsung Smart TV integration). The phone page sends remote keys through it |
| `quick_controls` | Entities for the quick controls overlay (up to 8). An own label goes after a vertical bar: light.living_room&#124;Ceiling |
| `doorbell_camera` | go2rtc stream or `camera.` entity the doorbell popup shows when the event brings none |
| `fuel_history` | Entity with long-term statistics for the 30 day fuel price line (optional) |
| `cameras` | Camera page: `label`, `tile` (small stream) and `full` (full screen stream), go2rtc stream names |
| `go2rtc_url` | Optional, go2rtc address if the TV may reach it directly. Empty = through HA's WebRTC Camera integration |
| `saver_template` | Optional extra line in the screensaver, one `icon\|text` item per line |

### TV dashboard

The dashboard asks the launcher for `/api/qh/dash` every 20 seconds, the launcher renders `dash_template` in HA (at most every 15 seconds) and passes the JSON on. Start with `homeassistant/dash_template.j2`, replace the entity ids with yours and put it into the config as one JSON string (the example config already has it). Every field is optional: leave out what you do not have and that part stays empty. Labels such as currency, billing cycle name, shops and fuel type come from the template too.

For the TV Mode button add the helper `input_boolean.tv_mode`, a scene `scene.tv_cinema` and the script from `homeassistant/tv_mode_script.yaml`, then list `script.tv_mode_toggle` under `controls`.

## Notifications from Home Assistant

The launcher keeps a WebSocket open to HA and listens for the event `quiet_home_notify`.
Add the script from `homeassistant/tv_popup_script.yaml` and call it:

```yaml
action: script.tv_popup
data:
  title: Washing machine
  message: The cycle is finished.
  color: teal
  duration: 15
```

Colours: red, amber, teal, green, cyan, indigo, pink, grey.

The popup is its own small window of type Notification, so it shows over HDMI as well.
That needs the `window.priority.set` privilege for the launcher app, set once as root (for example in the same session as the install):

```sh
cyad --set-policy --bucket="" --client=User::Pkg::com.samsung.tv.weather-viewer --user=5001 \
  --privilege=http://tizen.org/privilege/window.priority.set --type=ALLOW
```

## LAN API (optional)

With `lan_key` set, the launcher listens on port 8140. Every request needs the header `X-QH-Key`.

| Route | What it does |
|---|---|
| `POST /api/qh/notify` | Same popup as the HA event, JSON body `{title, message, color, duration}` |
| `POST /api/qh/firetv-key` | Switch to HDMI 2 now (used by the Fire TV relay) |
| `POST /api/qh/saver` | Start the screensaver |
| `GET /api/qh/ping` | Health check |

## Fire TV key relay

`firetv/qh-keyrelay.sh` watches the Fire TV remote with `getevent` and calls `/api/qh/firetv-key` on the TV, at most once every 3 seconds.

1. Set `TV=` to your TV's IP.
2. Put the LAN key into `/data/adb/qh-lan-key` (mode 600).
3. Copy the script to `/data/adb/service.d/` (mode 755) and reboot the stick.

## Testers wanted

Quiet Home is tested on a Samsung UA75BU8100 (2022, Tizen 6.5), which was the hard case: Quiet Tizen did not support it, the launcher had to be ported first. Newer Samsung TVs are supported by Quiet Tizen directly, so they should be the easier way in, but I can only test on what I have. If you try it on another model, please open an issue with your model, Tizen version and what worked or did not.

| Model | Year | Tizen | Status |
|---|---|---|---|
| UA75BU8100 | 2022 | 6.5 | works |

## Credits

A big thank you to the projects this stands on. None of this would exist without them:

- [Glasshouse](https://github.com/rorygallagher2024/glasshouse) by Rory Gallagher (MIT), the UI this is all about, and the idea for the phone web page and the TV as a Home Assistant device.
- [Quiet Tizen](https://github.com/jss8649/quiet-tizen) and [Opt-quiet-tizen](https://github.com/minicmExtreme9/Opt-quiet-tizen) (MIT), the launcher and root work this plugs into.
- [Lumen](https://github.com/itsjustdeepred/lumen) (MIT), for the audio output switching and the screensaver idea.

See [NOTICE.md](NOTICE.md) for details. App logos belong to their owners.

## License

MIT, see [LICENSE](LICENSE).
