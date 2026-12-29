# Quiet Tizen Glasshouse

[![Support on Ko-fi](https://img.shields.io/badge/Support-Ko--fi-FF5E5B?logo=ko-fi&logoColor=white)](https://ko-fi.com/mb26dev)

The [Glasshouse](https://github.com/rorygallagher2024/glasshouse) home screen, ported from LG webOS to a **Samsung Tizen TV**, running inside the
[Quiet Tizen](https://github.com/jss8649/quiet-tizen) launcher, with Home Assistant built in.

Tested on a Samsung UA75BU8100 (BU8100, Tizen 6.5) with a Fire TV Stick 4K Max on HDMI 2.

![Home screen](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/home.jpg)

## What it does

- **Glasshouse UI on Tizen.** The original `home.html` runs in the TV's own WebView (Chromium 85). A small C# backend inside the Quiet Tizen launcher serves it on `127.0.0.1` and answers the API calls Glasshouse expects (apps, inputs, layout, weather).
- **Home Assistant row.** Lights, fans and switches as tiles. OK toggles, hold OK opens the card, CH up/down dims or changes speed.
- **Weather and sensor values from HA.** Weather entity plus up to four values (temperature, air quality, power, ...) at the top.
- **Notifications from HA, over everything.** A small popup bottom right, also on top of HDMI (Fire TV, console). Fired with one HA event.
- **Screensaver.** Clock, date, weather and the four values over a dimmed wallpaper that changes with the time of day.
- **Fire TV remote wakes the TV input.** Press any key on the Fire TV remote while the home screen is open and the TV switches to HDMI 2 at once (needs a rooted Fire TV, see below).
- **New app icons.** One glass tile style for all apps.

| Notification over the home screen | Screensaver |
|---|---|
| ![Notification](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/notify.jpg) | ![Screensaver](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/screensaver.jpg) |

![Wallpapers by time of day](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/wallpapers.jpg)

![App icons](https://raw.githubusercontent.com/mb26-dev/quiet-tizen-glasshouse/main/images/app-icons.png)

## Requirements

- A Samsung TV that already runs **Quiet Tizen**. Its tooling takes care of everything: it uses temporary root only while installing files, no permanent root is needed for daily use. This repo does not root anything, it only adds to the launcher.
- Home Assistant with a long-lived access token.
- Optional: a rooted Fire TV (Magisk) for the remote key relay.

## Layout

| Path | Content |
|---|---|
| `src/` | C# sources that go into the Quiet Tizen launcher (`launcher/src`) |
| `assets/` | Wallpapers, app icons, Glasshouse web UI (`res/quiet-home/`) |
| `config/quiet-home-ha.example.json` | Home Assistant config for the TV |
| `homeassistant/tv_popup_script.yaml` | HA script to send a popup to the TV |
| `firetv/qh-keyrelay.sh` | Fire TV key relay (Magisk `service.d`) |

## Install

1. Clone [Opt-quiet-tizen](https://github.com/minicmExtreme9/Opt-quiet-tizen) and build it once the normal way, so you know your toolchain works.
2. Copy `src/*.cs` and `src/Home.csproj` into `launcher/src/`, replacing the files with the same name.
3. Copy everything in `assets/` into the launcher's resource folder `res/quiet-home/`.
4. Build and deploy the launcher as described in Opt-quiet-tizen.
5. Copy `config/quiet-home-ha.example.json` to the TV as `/opt/usr/home/owner/data/quiet-home-ha.json`, fill in your HA URL, token, weather entity and the entities you want, then restart the launcher.

### Config

| Key | Meaning |
|---|---|
| `url`, `token` | Home Assistant address and long-lived token |
| `weather` | Weather entity, e.g. `weather.home` |
| `weather_city` | Name shown next to the weather |
| `values` | Up to four entities shown top right and in the screensaver (`entity`, `label`, `decimals`) |
| `cards` | Entities in the Home Assistant row (lights, fans, switches) |
| `web_home` | `true` uses the Glasshouse web UI, `false` the native one |
| `lan_key` | Shared key for the LAN API on port 8140. Leave empty to turn the LAN API off |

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

## Credits

- [Glasshouse](https://github.com/rorygallagher2024/glasshouse) by Rory Gallagher (MIT), the UI this is all about.
- [Quiet Tizen](https://github.com/jss8649/quiet-tizen) and [Opt-quiet-tizen](https://github.com/minicmExtreme9/Opt-quiet-tizen) (MIT), the launcher this plugs into.
- [Lumen](https://github.com/itsjustdeepred/lumen) (MIT), for the audio output switching.

See [NOTICE.md](NOTICE.md) for details. App logos belong to their owners.

## License

MIT, see [LICENSE](LICENSE).
