using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

// Samsung back end for Glasshouse Home (github.com/rorygallagher2024/glasshouse, MIT,
// (c) Rory Gallagher). The page (server/assets/home.html) runs unchanged apart from the
// remote's key codes in a NUI WebView; this class answers the /api/home/* calls that
// Glasshouse's Node server (server/lib/home.js, routes-home.js) answers on an LG TV.
// Shapes follow home.js: catalogueReply(), beat(), now(), weather(), currentInfo().
public sealed class GhApp { public string Id, Title, IconFile, Color; }
public sealed class GhDevice { public string Id, Name; public int Port; public bool Unused; }

public sealed class GlasshouseBackend
{
    public Func<List<GhApp>> Apps;
    public Func<List<GhDevice>> Devices;
    public Func<int> LastPort;                // HDMI port last on screen, 0 = none
    public Func<string, bool> LaunchApp;     // app id -> ok
    public Func<int, bool> OpenPort;         // HDMI port -> ok
    public Action OpenNative;                 // the escape tile: Quiet Home's own pages
    public Action Raise;                      // another Quiet Home copy handed its launch to us
    public Func<bool> IsPaused;               // for /api/qh/whoami: a newer copy resumes us instead of a cold start
    public Func<bool> Handover;               // a newer copy (the one amd launched) asks to take over; true = we leave
    public Action<string> Note;               // debug log
    public string WallDir;                    // folder with wall-<slot>.(jpg|png|svg)
    public string DefaultLayoutFile;          // layout from Glasshouse's defaults (layout-default.json)
    public string LayoutFile = "/opt/usr/home/owner/data/quiet-home-gh-layout.json";

    readonly object gate = new object();
    Dictionary<string, object> layoutCache;
    int layoutVersion = 1;
    readonly long startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    static byte[] J(object o) => JsonSerializer.SerializeToUtf8Bytes(o);
    static (int, string, byte[]) Ok(object o) => (200, "application/json; charset=utf-8", J(o));

    public (int, string, byte[]) Handle(string method, string pathQuery, string body)
    {
        string path = pathQuery.Split('?')[0];
        var q = Query(pathQuery);
        try
        {
            switch (path)
            {
                case "/api/home/catalogue": return Ok(Catalogue());
                case "/api/home/now": return Ok(Now());
                case "/api/home/beat": return Ok(Beat());
                case "/api/home/weather": return Ok(Weather());
                case "/api/home/info": return Ok(new Dictionary<string, object> { ["ok"] = true, ["lines"] = InfoLines(), ["board"] = null, ["news"] = null });
                case "/api/home/guide": return Ok(new Dictionary<string, object> { ["ok"] = true, ["guide"] = null });
                case "/api/home/recents":
                    return Ok(new Dictionary<string, object> { ["ok"] = true, ["apps"] = new object[0] });
                case "/api/home/layout":
                    if (method == "POST") return Ok(SetLayout(body));
                    return Ok(new Dictionary<string, object> { ["ok"] = true, ["layout"] = Layout() });
                case "/api/home/open": return Ok(Open(body));
                case "/api/home/switcher": return Ok(Switcher());
                case "/api/home/icon": return Icon(q.TryGetValue("id", out var id) ? id : "");
                case "/api/home/photos": return Ok(new Dictionary<string, object> { ["ok"] = true, ["photos"] = WebAdmin.Photos() });
                case "/api/home/photo": { var ph = WebAdmin.Photo(q.TryGetValue("f", out var pf) ? pf : ""); return ph; }
                case "/api/home/wallpaper": return Wallpaper(q.TryGetValue("slot", out var slot) ? slot : "night", q.TryGetValue("id", out var wid) ? wid : "");
                case "/api/qh/notify": TvNotify.Pending = string.IsNullOrWhiteSpace(body) ? "{}" : body; return Ok(new Dictionary<string, object> { ["ok"] = true });
                case "/api/qh/raise": Raise?.Invoke(); return Ok(new Dictionary<string, object> { ["ok"] = true });
                case "/api/qh/dash": return (200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(QhExtras.DashJson()));
                case "/api/qh/haimg":
                {
                    var img = QhExtras.HaImage(q.TryGetValue("p", out var ip) ? ip : "");
                    return img.data == null ? (404, "text/plain", new byte[0]) : (200, img.type, img.data);
                }
                case "/api/qh/status": return Ok(QhExtras.Status());
                case "/api/qh/saverextra": return Ok(QhExtras.Saver());
                case "/api/qh/saverhide": return Ok(WebAdmin.SaverHidden());
                case "/api/qh/cams": return Ok(QhExtras.Cameras());
                case "/api/qh/camstats": return Ok(HaCams.Stats());
                case "/api/qh/whoami": return Ok(new Dictionary<string, object> { ["ok"] = true, ["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id, ["paused"] = IsPaused != null && IsPaused() });
                case "/api/qh/handover": return Ok(new Dictionary<string, object> { ["ok"] = true, ["accept"] = Handover != null && Handover() });
                case "/api/ha/bar/state": return Ok(GlasshouseHa.State());
                case "/api/ha/bar/act": return Ok(GlasshouseHa.Act(ParseObject(body) ?? new Dictionary<string, object>()));
                case "/api/ha/bar/page": return Ok(new Dictionary<string, object> { ["ok"] = true, ["page"] = "" });
                case "/api/ha/bar/history":
                case "/api/hacamera/warm":
                case "/api/hacamera/current":
                    return Ok(new Dictionary<string, object> { ["ok"] = false });
                case "/api/home/picture":
                case "/api/home/signal":
                case "/api/home/ha-keys":
                case "/api/home/wheel":
                    return Ok(new Dictionary<string, object> { ["ok"] = false });
            }
            if (path.StartsWith("/api/iptv/")) return Ok(new Dictionary<string, object> { ["ok"] = false, ["error"] = "IPTV is not part of Quiet Home" });
            Note?.Invoke("gh: not implemented " + method + " " + path);
            return (404, "application/json", J(new Dictionary<string, object> { ["ok"] = false, ["error"] = "not implemented" }));
        }
        catch (Exception ex)
        {
            Note?.Invoke("gh: " + path + " failed: " + ex.Message);
            return (500, "application/json", J(new Dictionary<string, object> { ["ok"] = false, ["error"] = ex.Message }));
        }
    }

    static Dictionary<string, string> Query(string pq)
    {
        var d = new Dictionary<string, string>();
        int i = pq.IndexOf('?');
        if (i < 0) return d;
        foreach (var part in pq.Substring(i + 1).Split('&'))
        {
            if (part.Length == 0) continue;
            int e = part.IndexOf('=');
            string k = Uri.UnescapeDataString(e < 0 ? part : part.Substring(0, e));
            string v = e < 0 ? "" : Uri.UnescapeDataString(part.Substring(e + 1).Replace('+', ' '));
            d[k] = v;
        }
        return d;
    }

    // ------------------------------------------------------------------ layout

    Dictionary<string, object> Layout()
    {
        lock (gate)
        {
            if (layoutCache != null) return layoutCache;
            var lay = ReadJsonObject(DefaultLayoutFile) ?? new Dictionary<string, object>();
            // Quiet Home's choices over Glasshouse's defaults
            lay["weather"] = "ha";
            lay["info"] = "entities";
            lay["showPointer"] = false;
            lay["navSound"] = "off";
            lay["search"] = false;
            lay["recommended"] = false;
            lay["picture"] = false;
            lay["livePreview"] = false;
            lay["remoteBattery"] = "off";
            lay["backAction"] = "last";
            lay["backAsk"] = false;
            lay["hiddenRows"] = new object[] { "rec", "ch", "sport", "iptv", "radio" };
            lay["haRow"] = true;
            lay["hintSeen"] = true;
            lay["searchHintSeen"] = true;
            var saved = ReadJsonObject(LayoutFile);
            if (saved != null) foreach (var kv in saved) lay[kv.Key] = kv.Value;
            layoutCache = lay;
            return lay;
        }
    }

    object SetLayout(string body)
    {
        var patch = ParseObject(body);
        lock (gate)
        {
            var saved = ReadJsonObject(LayoutFile) ?? new Dictionary<string, object>();
            if (patch != null) foreach (var kv in patch) saved[kv.Key] = kv.Value;
            try { File.WriteAllText(LayoutFile, JsonSerializer.Serialize(saved)); } catch (Exception ex) { Note?.Invoke("gh: layout save failed " + ex.Message); }
            layoutCache = null;
            layoutVersion++;
        }
        return new Dictionary<string, object> { ["ok"] = true, ["layout"] = Layout() };
    }

    static Dictionary<string, object> ReadJsonObject(string file)
    {
        try { return File.Exists(file) ? ParseObject(File.ReadAllText(file)) : null; } catch { return null; }
    }

    internal static Dictionary<string, object> ParseObject(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using (var doc = JsonDocument.Parse(json))
            return doc.RootElement.ValueKind == JsonValueKind.Object ? (Dictionary<string, object>)ToPlain(doc.RootElement) : null;
    }

    static object ToPlain(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var d = new Dictionary<string, object>();
                foreach (var p in e.EnumerateObject()) d[p.Name] = ToPlain(p.Value);
                return d;
            case JsonValueKind.Array:
                var l = new List<object>();
                foreach (var x in e.EnumerateArray()) l.Add(ToPlain(x));
                return l;
            case JsonValueKind.String: return e.GetString();
            case JsonValueKind.Number: return e.TryGetInt64(out long n) ? (object)n : e.GetDouble();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            default: return null;
        }
    }

    // ------------------------------------------------------------------ catalogue

    object Supported() => new Dictionary<string, object> { ["ok"] = true, ["webos"] = "6.5.3", ["standalone"] = true, ["lgHomeOnClose"] = false, ["experimental"] = false };

    object Wallpapers()
    {
        var slots = new Dictionary<string, object>();
        foreach (var s in new[] { "morning", "afternoon", "evening", "night" }) slots[s] = WallFile(s) != null;
        long rev = 0;
        foreach (var s in new[] { "morning", "afternoon", "evening", "night" }) { var f = WallFile(s); if (f != null) rev += File.GetLastWriteTimeUtc(f).Ticks / 10000000 % 100000; }
        string choice = "own", revision = "own." + rev;
        object pictures = new object[0];
        // the dashboard background chosen on the phone page (WebAdmin.WallSet)
        WebAdmin.WallLoad();
        string mode = WebAdmin.WallMode;
        var photos = WebAdmin.Photos();
        if (mode == "black")
        {
            foreach (var s in new[] { "morning", "afternoon", "evening", "night" }) slots[s] = false;
            revision = "black";
        }
        else if (mode == "photo" && WebAdmin.WallPhotoFile() != null)
        {
            foreach (var s in new[] { "morning", "afternoon", "evening", "night" }) slots[s] = true;
            revision = "ph." + WebAdmin.WallPhoto;
        }
        else if (mode == "shuffle" && photos.Count > 0)
        {
            choice = "shuffle"; pictures = photos; revision = "sh." + photos.Count;
        }
        return new Dictionary<string, object>
        {
            ["available"] = true, ["choice"] = choice, ["choices"] = new[] { "black", "own", "shuffle" }, ["fetching"] = null, ["uploading"] = false,
            ["slots"] = slots, ["pictures"] = pictures, ["maxPictures"] = 200, ["videoUrls"] = new object[0], ["videoItems"] = new object[0],
            ["videoInputs"] = new object[0], ["videoShuffle"] = false,
            ["videoStyle"] = new Dictionary<string, object> { ["showClock"] = true, ["showDate"] = true, ["showWeather"] = true, ["showCaptions"] = false,
                ["infoPosition"] = "top-right", ["captionPosition"] = "top-left", ["clockFont"] = "Outfit", ["textFont"] = "Manrope", ["captionFont"] = "Manrope",
                ["textColor"] = "#ece7df", ["infoSize"] = 100, ["captionSize"] = 32 },
            ["maxVideoSources"] = 0, ["videoRevision"] = "[[],false]", ["revision"] = revision, ["qhDim"] = WebAdmin.WallDim
        };
    }

    object Catalogue()
    {
        var apps = Apps != null ? Apps() : new List<GhApp>();
        var devs = Devices != null ? Devices() : new List<GhDevice>();
        var appOut = new List<object>(); var appIds = new List<string>();
        foreach (var a in apps)
        {
            var o = new Dictionary<string, object> { ["id"] = a.Id, ["title"] = a.Title, ["icon"] = a.IconFile != null ? "/api/home/icon?id=" + Uri.EscapeDataString(a.Id) : null };
            if (a.IconFile != null && !string.IsNullOrEmpty(a.Color)) o["color"] = a.Color;
            appOut.Add(o); appIds.Add(a.Id);
        }
        appIds.Add("lg-home"); // the escape tile: opens Quiet Home's own pages
        var devOut = new List<object>(); var devIds = new List<string>();
        foreach (var d in devs)
        {
            var o = new Dictionary<string, object> { ["id"] = d.Id, ["name"] = d.Name, ["input"] = "hdmi" + d.Port, ["port"] = d.Port, ["via"] = null, ["address"] = null };
            if (d.Unused) o["unused"] = true;
            devOut.Add(o); devIds.Add(d.Id);
        }
        var lay = Layout();
        // the owner's arrangement wins where it names the same tiles
        var order = new Dictionary<string, object>
        {
            ["app"] = Ordered(lay, "app", appIds), ["dev"] = Ordered(lay, "dev", devIds),
            ["ch"] = new object[0], ["rec"] = new object[0], ["iptv"] = new object[0], ["radio"] = new object[0], ["ha"] = new object[0], ["sport"] = new object[0]
        };
        var c = new Dictionary<string, object>
        {
            ["apps"] = appOut, ["devices"] = devOut, ["guideTile"] = null, ["channels"] = new object[0], ["recommended"] = new object[0],
            ["iptv"] = new object[0], ["iptvStatus"] = null, ["radio60"] = false, ["haBarAvailable"] = GlasshouseHa.Available, ["haBarCount"] = GlasshouseHa.Count, ["haBar"] = false,
            ["barHome"] = "", ["order"] = order,
            ["sources"] = new Dictionary<string, object> { ["apps"] = true, ["devices"] = true, ["channels"] = null, ["recommended"] = false, ["iptv"] = false },
            ["ok"] = true, ["layout"] = lay, ["enabled"] = true, ["supported"] = Supported(), ["wallpapers"] = Wallpapers(), ["text"] = new Dictionary<string, object>()
        };
        string rev = Convert.ToBase64String(System.Security.Cryptography.SHA1.Create().ComputeHash(J(c))).Substring(0, 16);
        c["rev"] = rev;
        c["layoutVersion"] = layoutVersion.ToString(CultureInfo.InvariantCulture);
        c["onTv"] = null;
        c["clockHour12"] = false;
        return c;
    }

    static List<string> Ordered(Dictionary<string, object> lay, string row, List<string> ids)
    {
        var outList = new List<string>();
        if (lay.TryGetValue("order", out var o) && o is Dictionary<string, object> od && od.TryGetValue(row, out var r) && r is List<object> saved)
            foreach (var x in saved) if (x is string s && ids.Contains(s) && !outList.Contains(s)) outList.Add(s);
        foreach (var s in ids) if (!outList.Contains(s)) outList.Add(s);
        return outList;
    }

    // ------------------------------------------------------------------ now / beat / weather / info

    object Now()
    {
        int port = LastPort != null ? LastPort() : 0;
        if (port <= 0) return new Dictionary<string, object> { ["kind"] = null };
        string title = null; string id = "hdmi" + port;
        foreach (var d in Devices != null ? Devices() : new List<GhDevice>()) if (d.Port == port && !d.Unused) { title = d.Name; id = d.Id; }
        return new Dictionary<string, object>
        {
            ["kind"] = "input", ["appId"] = "hdmi" + port, ["since"] = startedAt, ["port"] = port, ["behindHome"] = true,
            ["title"] = title, ["via"] = null, ["devices"] = new[] { id }, ["homeInFront"] = true
        };
    }

    object WeatherObj()
    {
        var cfg = HomeAssistant.Config;
        if (!HomeAssistant.Enabled || cfg == null) return null;
        var w = HomeAssistant.Get(cfg.Weather);
        if (w == null || !w.Available) return null;
        return new Dictionary<string, object>
        {
            ["condition"] = w.State, ["temp"] = w.Temperature.HasValue ? (object)Math.Round(w.Temperature.Value) : null,
            ["city"] = HomeAssistant.City, ["source"] = "ha", ["unit"] = "C", ["high"] = null, ["low"] = null, ["rain"] = null
        };
    }

    object Weather()
    {
        var w = WeatherObj() as Dictionary<string, object>;
        if (w == null) return new Dictionary<string, object> { ["ok"] = false };
        w["ok"] = true;
        return w;
    }

    List<object> InfoLines()
    {
        var lines = new List<object>();
        var cfg = HomeAssistant.Config;
        if (!HomeAssistant.Enabled || cfg == null) return lines;
        foreach (var v in cfg.Values)
        {
            var s = HomeAssistant.Get(v.Entity);
            string val = "", unit = "";
            if (s != null && s.Available)
            {
                if (double.TryParse(s.State, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    val = Math.Round(d, Math.Max(0, Math.Min(3, v.Decimals))).ToString("F" + Math.Max(0, Math.Min(3, v.Decimals)), CultureInfo.InvariantCulture);
                else val = HomeAssistant.Pretty(s.State);
                unit = s.Unit ?? "";
            }
            string icon = s == null ? "" : s.DeviceClass == "temperature" ? "thermometer" : s.DeviceClass == "power" || s.DeviceClass == "energy" ? "flash"
                : s.DeviceClass == "battery" ? "battery" : (s.DeviceClass ?? "").StartsWith("pm") ? "home" : s.DeviceClass == "carbon_dioxide" ? "cloud" : "";
            string label = !string.IsNullOrEmpty(v.Label) ? v.Label : (s != null && !string.IsNullOrEmpty(s.Name) ? s.Name : v.Entity);
            lines.Add(new Dictionary<string, object> { ["icon"] = icon, ["label"] = label, ["entity"] = v.Entity, ["before"] = null, ["v"] = val, ["unit"] = unit });
        }
        return lines;
    }

    object Beat()
    {
        return new Dictionary<string, object>
        {
            ["ok"] = true, ["wallVideoOnScreen"] = null, ["saverIdleMs"] = null, ["enabled"] = true, ["standalone"] = true,
            ["haBarAvailable"] = GlasshouseHa.Available, ["covered"] = false, ["saver"] = false, ["build"] = "", ["wheelDirection"] = "horizontal", ["wallpapers"] = Wallpapers(),
            ["layoutVersion"] = layoutVersion.ToString(CultureInfo.InvariantCulture), ["sleeps"] = 0, ["screenOff"] = false, ["trace"] = false,
            ["weather"] = WeatherObj(), ["remoteBattery"] = null, ["info"] = InfoLines(), ["board"] = null, ["news"] = null,
            ["clockHour12"] = false, ["launcher"] = ""
        };
    }

    // ------------------------------------------------------------------ open / icons / wallpaper

    object Open(string body)
    {
        var b = ParseObject(body) ?? new Dictionary<string, object>();
        string kind = b.TryGetValue("kind", out var k) ? k as string : null;
        string id = b.TryGetValue("id", out var i) ? i as string ?? "" : "";
        bool recovery = b.TryGetValue("recovery", out var r) && r is bool rb && rb;
        Note?.Invoke("gh: open " + kind + " " + id + (recovery ? " (recovery)" : ""));
        if (recovery) return new Dictionary<string, object> { ["ok"] = true, ["done"] = false };
        if (kind == "lg" || (kind == "app" && id == "lg-home")) { OpenNative?.Invoke(); return new Dictionary<string, object> { ["ok"] = true }; }
        if (kind == "app") { bool ok = LaunchApp != null && LaunchApp(id); return new Dictionary<string, object> { ["ok"] = ok, ["error"] = ok ? null : "That app could not be opened" }; }
        if (kind == "dev")
        {
            foreach (var d in Devices != null ? Devices() : new List<GhDevice>())
                if (d.Id == id) { bool ok = OpenPort != null && OpenPort(d.Port); return new Dictionary<string, object> { ["ok"] = ok }; }
        }
        return new Dictionary<string, object> { ["ok"] = false, ["error"] = "that is not on Glasshouse Home" };
    }

    // Back on Home: straight back to the input that was on screen (backAction "last").
    object Switcher()
    {
        int port = LastPort != null ? LastPort() : 0;
        GhDevice hit = null;
        foreach (var d in Devices != null ? Devices() : new List<GhDevice>()) if (d.Port == port && !d.Unused) hit = d;
        if (hit == null) return new Dictionary<string, object> { ["ok"] = true, ["cards"] = new object[0] };
        var card = new Dictionary<string, object> { ["id"] = hit.Id, ["deviceId"] = hit.Id, ["input"] = true, ["title"] = hit.Name, ["canClose"] = false };
        return new Dictionary<string, object> { ["ok"] = true, ["target"] = card, ["backTo"] = hit.Name, ["cards"] = new object[] { card } };
    }

    (int, string, byte[]) Icon(string id)
    {
        foreach (var a in Apps != null ? Apps() : new List<GhApp>())
            if (a.Id == id && a.IconFile != null && File.Exists(a.IconFile)) return (200, MimeOf(a.IconFile), File.ReadAllBytes(a.IconFile));
        return (404, "text/plain", new byte[0]);
    }

    string WallFile(string slot)
    {
        if (string.IsNullOrEmpty(WallDir)) return null;
        foreach (var ext in new[] { ".jpg", ".png", ".svg" })
        {
            string f = System.IO.Path.Combine(WallDir, "wall-" + slot + ext);
            if (File.Exists(f)) return f;
        }
        return null;
    }

    (int, string, byte[]) Wallpaper(string slot, string id)
    {
        if (slot == "shuffle") return WebAdmin.Photo(id);
        WebAdmin.WallLoad();
        if (WebAdmin.WallMode == "black") return (404, "text/plain", new byte[0]);
        if (WebAdmin.WallMode == "shuffle")
        {
            // same rotation for every caller: a new photo every 10 minutes
            var ph = WebAdmin.Photos();
            if (ph.Count > 0) return WebAdmin.Photo(ph[(int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 600 % ph.Count)]);
        }
        var own = WebAdmin.WallMode == "photo" ? WebAdmin.WallPhotoFile() : null;
        if (own != null) return (200, "image/jpeg", File.ReadAllBytes(own));
        var f = WallFile(slot);
        return f == null ? (404, "text/plain", new byte[0]) : (200, MimeOf(f), File.ReadAllBytes(f));
    }

    static string MimeOf(string f)
    {
        string e = System.IO.Path.GetExtension(f).ToLowerInvariant();
        return e == ".png" ? "image/png" : e == ".svg" ? "image/svg+xml" : e == ".webp" ? "image/webp" : "image/jpeg";
    }
}
