using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;

// Glasshouse Home's Home Assistant row (/api/ha/bar/*) for Quiet Home.
// The page (home.html + ha-card.js, Glasshouse, MIT (c) Rory Gallagher) asks the
// tiles every 10 s and posts actions; the tile shape follows Glasshouse's
// server/lib/habar.js tileFor(). Entities are the "cards" of quiet-home-ha.json.
public static class GlasshouseHa
{
    public static bool Available =>
        HomeAssistant.Enabled && HomeAssistant.Config != null && HomeAssistant.Config.Cards.Count > 0;

    public static int Count => Available ? HomeAssistant.Config.Cards.Count : 0;

    static string Domain(string id) { int i = id.IndexOf('.'); return i > 0 ? id.Substring(0, i) : "sensor"; }

    static string Label(HaCardConfig c, HaEntityState s) =>
        !string.IsNullOrEmpty(c.Label) ? c.Label : (s != null && !string.IsNullOrEmpty(s.Name) && s.Name != c.Entity ? s.Name : c.Entity);

    public static Dictionary<string, object> Tile(HaCardConfig c, HaEntityState s)
    {
        string id = c.Entity, domain = Domain(id);
        string raw = s?.State ?? "";
        bool missing = s == null || !s.Available;
        var t = new Dictionary<string, object>
        {
            ["id"] = id, ["domain"] = domain, ["label"] = Label(c, s), ["state"] = raw,
            ["error"] = missing ? "Unavailable" : "", ["active"] = false, ["adjustable"] = false,
            ["valueText"] = missing ? "Unavailable" : HomeAssistant.Pretty(raw), ["subText"] = "",
            ["pct"] = null, ["deviceClass"] = s?.DeviceClass ?? "", ["readOnly"] = false,
            ["hasMeans"] = false, ["changed"] = s?.Changed ?? "",
            ["tempUnit"] = s?.Unit ?? "°", ["minTemp"] = 15, ["maxTemp"] = 30, ["step"] = 0.5,
            ["hvacModes"] = new object[0], ["currentTemp"] = null, ["targetTemp"] = null
        };
        if (missing) { t["readOnly"] = true; return t; }

        switch (domain)
        {
            case "light":
            {
                bool on = raw == "on";
                t["active"] = on;
                t["adjustable"] = s.Dimmable;
                t["hasTemp"] = false; t["hasColor"] = false;   // colour card not offered on the TV
                if (s.Dimmable)
                {
                    int pct = on ? (s.Brightness.HasValue ? Clamp((int)Math.Round(s.Brightness.Value * 100.0 / 255)) : 100) : 0;
                    t["pct"] = pct;
                    t["valueText"] = on ? "On · " + pct + "%" : "Off";
                }
                else t["valueText"] = on ? "On" : "Off";
                if (s.Kelvin.HasValue) t["kelvin"] = s.Kelvin.Value;
                return t;
            }
            case "fan":
            {
                bool on = raw == "on";
                t["active"] = on;
                t["adjustable"] = true;
                int pct = on ? Clamp(s.Percentage ?? 100) : 0;
                t["pct"] = pct;
                t["valueText"] = on ? "On · " + pct + "%" : "Off";
                return t;
            }
            case "switch":
            case "input_boolean":
                t["active"] = raw == "on";
                t["valueText"] = raw == "on" ? "On" : "Off";
                return t;
            case "cover":
                t["active"] = raw == "open" || raw == "opening";
                t["adjustable"] = true;
                return t;
            case "alarm_control_panel":
            {
                bool armed = raw.StartsWith("armed") || raw == "triggered" || raw == "arming" || raw == "pending";
                t["active"] = armed;
                bool waiting = !armed && armPendingId == id && (DateTime.UtcNow - armPendingAt).TotalSeconds < ArmConfirmSeconds;
                t["valueText"] = waiting ? "Press OK again to arm" : AlarmText(raw);
                t["readOnly"] = armed;   // disarming stays in Alarmo (code), not on the TV
                return t;
            }
            case "scene":
                t["valueText"] = "Activate";
                return t;
            case "script":
            case "button":
            case "input_button":
                t["valueText"] = "Run";
                return t;
            default:
            {
                t["readOnly"] = true;
                if (domain == "binary_sensor") t["active"] = raw == "on";
                string unit = string.IsNullOrEmpty(s.Unit) ? "" : " " + s.Unit;
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    t["valueText"] = Math.Round(d, 1).ToString("0.#", CultureInfo.InvariantCulture) + unit;
                else t["valueText"] = HomeAssistant.Pretty(raw) + unit;
                return t;
            }
        }
    }

    static int Clamp(int v) => Math.Max(0, Math.Min(100, v));

    const string CamerasId = "qh.cameras";
    const int ArmConfirmSeconds = 6;
    static string armPendingId; static DateTime armPendingAt;
    /// <summary>Set when the Cameras tile was pressed; Quiet Home opens the camera page.</summary>
    public static volatile bool OpenCamerasRequested;

    static bool CamerasConfigured => HomeAssistant.Enabled && HomeAssistant.Config != null && HomeAssistant.Config.Cameras.Count > 0;

    static Dictionary<string, object> CamerasTile() => new Dictionary<string, object>
    {
        ["id"] = CamerasId, ["domain"] = "button", ["label"] = "Cameras", ["state"] = "", ["error"] = "",
        ["active"] = false, ["adjustable"] = false, ["valueText"] = HomeAssistant.Config.Cameras.Count + " live", ["subText"] = "",
        ["pct"] = null, ["deviceClass"] = "", ["readOnly"] = false, ["hasMeans"] = false, ["changed"] = "",
        ["tempUnit"] = "°", ["minTemp"] = 15, ["maxTemp"] = 30, ["step"] = 0.5,
        ["hvacModes"] = new object[0], ["currentTemp"] = null, ["targetTemp"] = null
    };

    static string AlarmText(string st)
    {
        switch (st)
        {
            case "disarmed": return "Disarmed";
            case "armed_away": return "Armed away";
            case "armed_home": return "Armed home";
            case "armed_night": return "Armed night";
            case "armed_vacation": return "Armed vacation";
            case "arming": return "Arming…";
            case "pending": return "Entry delay";
            case "triggered": return "TRIGGERED";
            default: return HomeAssistant.Pretty(st);
        }
    }

    public static object State()
    {
        var tiles = new List<object>();
        if (CamerasConfigured) tiles.Add(CamerasTile());
        if (Available)
            foreach (var c in HomeAssistant.Config.Cards)
                if (!string.IsNullOrEmpty(c.Entity)) tiles.Add(Tile(c, HomeAssistant.Get(c.Entity)));
        return new Dictionary<string, object>
        {
            ["ok"] = true, ["configured"] = HomeAssistant.Enabled, ["hour12"] = false, ["showClock"] = true,
            ["showHints"] = true, ["cached"] = false, ["refreshMs"] = 10000, ["page"] = "", ["tiles"] = tiles
        };
    }

    static HaCardConfig Find(string id)
    {
        if (!Available || string.IsNullOrEmpty(id)) return null;
        foreach (var c in HomeAssistant.Config.Cards) if (c.Entity == id) return c;
        // the TV dashboard may also toggle the lights/switches/scenes/scripts listed under "controls"
        if ((id.StartsWith("light.") || id.StartsWith("switch.") || id.StartsWith("fan.") || id.StartsWith("scene.") || id.StartsWith("script.")) && HomeAssistant.Config.Controls.Contains(id))
            return new HaCardConfig { Entity = id };
        return null;
    }

    static Dictionary<string, object> Fail(string msg) => new Dictionary<string, object> { ["ok"] = false, ["error"] = msg };

    /// <summary>POST /api/ha/bar/act {id, action, value, prevState} - only entities listed as cards.</summary>
    public static object Act(Dictionary<string, object> b)
    {
        if (!HomeAssistant.Enabled) return Fail("Home Assistant is not configured");
        string id = b != null && b.TryGetValue("id", out var i) ? i as string : null;
        if (id == CamerasId && CamerasConfigured)
        {
            OpenCamerasRequested = true;
            return new Dictionary<string, object> { ["ok"] = true, ["tile"] = CamerasTile() };
        }
        var card = Find(id);
        if (card == null) return Fail("entity is not on the Home Assistant row");
        string action = b.TryGetValue("action", out var a) && a is string sa ? sa : "toggle";
        b.TryGetValue("value", out var value);
        string domain = Domain(id);
        var cur = HomeAssistant.Get(id);
        bool on = cur != null && cur.State == "on";
        var data = new Dictionary<string, object> { ["entity_id"] = id };
        string svcDomain = domain, service = null;

        if (domain == "alarm_control_panel")
        {
            // Arming only, and only with a second OK within a few seconds. Disarming stays in Alarmo.
            if (action != "toggle") return Fail("alarm: press OK to arm");
            if (cur == null || cur.State != "disarmed") return Fail("Disarm in the Alarmo app");
            if (armPendingId != id || (DateTime.UtcNow - armPendingAt).TotalSeconds >= ArmConfirmSeconds)
            {
                armPendingId = id; armPendingAt = DateTime.UtcNow;
                DebugLog.Info("HA", "alarm arm requested, waiting for confirmation");
                return new Dictionary<string, object> { ["ok"] = true, ["pending"] = true, ["tile"] = Tile(card, cur) };
            }
            if ((DateTime.UtcNow - armPendingAt).TotalMilliseconds < 400)   // held OK / key repeat is not a confirmation
                return new Dictionary<string, object> { ["ok"] = true, ["pending"] = true, ["tile"] = Tile(card, cur) };
            armPendingId = null;
            DebugLog.Info("HA", "alarm arm confirmed on the TV");
            service = "alarm_arm_away";
        }
        else if (action == "toggle")
        {
            if (domain == "light" || domain == "switch" || domain == "input_boolean" || domain == "fan") service = "toggle";
            else if (domain == "scene" || domain == "script") service = "turn_on";
            else if (domain == "button" || domain == "input_button") service = "press";
            else if (domain == "cover") service = cur != null && (cur.State == "open" || cur.State == "opening") ? "close_cover" : "open_cover";
        }
        else if (action == "step")
        {
            int delta = ToDouble(value) < 0 ? -1 : 1;
            if (domain == "light")
            {
                int pct = on ? (cur.Brightness.HasValue ? (int)Math.Round(cur.Brightness.Value * 100.0 / 255) : 100) : 0;
                int next = Clamp((int)Math.Round(pct / 10.0) * 10 + delta * 10);
                if (next <= 0) service = "turn_off"; else { service = "turn_on"; data["brightness_pct"] = next; }
            }
            else if (domain == "fan")
            {
                int pct = on ? (cur.Percentage ?? 100) : 0;
                int next = Clamp(pct + delta * 25);
                if (next <= 0) service = "turn_off"; else { service = "set_percentage"; data["percentage"] = next; }
            }
            else if (domain == "cover") service = delta > 0 ? "open_cover" : "close_cover";
        }
        else if (action == "brightness" && domain == "light")
        {
            int pct = Clamp((int)Math.Round(ToDouble(value)));
            if (pct <= 0) service = "turn_off"; else { service = "turn_on"; data["brightness_pct"] = pct; }
        }
        else if (action == "power")
        {
            if (domain == "light" || domain == "switch" || domain == "input_boolean" || domain == "fan")
                service = (value as string) == "on" ? "turn_on" : "turn_off";
        }
        else if (action == "color_temp" && domain == "light")
        {
            service = "turn_on"; data["color_temp_kelvin"] = Math.Max(1000, Math.Min(12000, (int)Math.Round(ToDouble(value))));
        }
        if (service == null) return Fail(domain + " cannot do that here");

        try
        {
            bool ok = HomeAssistant.CallServiceAsync(svcDomain, service, data).GetAwaiter().GetResult();
            if (!ok) return Fail("Home Assistant refused the action");
            // Wait briefly for the new state, as Glasshouse does, then answer with the fresh tile.
            string before = cur?.State;
            HaEntityState fresh = null;
            for (int n = 0; n < 6; n++)
            {
                Task.Delay(n == 0 ? 350 : 400).GetAwaiter().GetResult();
                fresh = HomeAssistant.RefreshOneAsync(id).GetAwaiter().GetResult();
                if (fresh == null || action != "toggle" || fresh.State != before) break;
            }
            return new Dictionary<string, object> { ["ok"] = true, ["tile"] = Tile(card, fresh ?? HomeAssistant.Get(id)) };
        }
        catch (Exception ex)
        {
            DebugLog.Warn("HA", "row action failed: " + ex.Message);
            return Fail("Home Assistant did not answer");
        }
    }

    static double ToDouble(object v)
    {
        if (v is long l) return l;
        if (v is double d) return d;
        if (v is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)) return x;
        return 0;
    }
}
