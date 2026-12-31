using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// Status line under the clock and the extra line of the screen saver. Both come from a
// Jinja template in quiet-home-ha.json that Home Assistant renders (POST /api/template),
// one item per line as "icon|text"; empty lines are dropped. Rendered at most every 20 s.
public static class QhExtras
{
    sealed class Cached { public List<object> Items = new List<object>(); public DateTime At = DateTime.MinValue; public bool Busy; }
    static readonly Cached status = new Cached(), saver = new Cached();

    public static object Status() => Get(status, HomeAssistant.Config?.StatusTemplate);
    public static object Saver() => Get(saver, HomeAssistant.Config?.SaverTemplate);

    static object Get(Cached c, string template)
    {
        if (!string.IsNullOrWhiteSpace(template) && !c.Busy && (DateTime.UtcNow - c.At).TotalSeconds > 20)
        {
            c.Busy = true;
            Task.Run(async () =>
            {
                try
                {
                    string text = await HomeAssistant.RenderTemplateAsync(template).ConfigureAwait(false);
                    if (text != null) { lock (c) c.Items = Parse(text); c.At = DateTime.UtcNow; }
                }
                catch (Exception ex) { DebugLog.Info("Extras", "template failed: " + ex.Message); }
                finally { c.Busy = false; }
            });
        }
        lock (c) return new Dictionary<string, object> { ["ok"] = true, ["items"] = new List<object>(c.Items) };
    }

    static List<object> Parse(string text)
    {
        var list = new List<object>();
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            string icon = "dot", t = line;
            int bar = line.IndexOf('|');
            if (bar > 0 && bar < 16) { icon = line.Substring(0, bar).Trim(); t = line.Substring(bar + 1).Trim(); }
            if (t.Length == 0) continue;
            list.Add(new Dictionary<string, object> { ["icon"] = icon, ["text"] = t });
            if (list.Count >= 6) break;
        }
        return list;
    }

    // ---- TV dashboard data: one JSON object rendered by HA from dash_template, kept 15 s
    static string dashJson = null; static DateTime dashAt = DateTime.MinValue; static volatile bool dashBusy;
    public static int DashAge => dashAt == DateTime.MinValue ? -1 : (int)(DateTime.UtcNow - dashAt).TotalSeconds;
    public static string DashJson()
    {
        string tpl = HomeAssistant.Config?.DashTemplate;
        if (string.IsNullOrWhiteSpace(tpl)) return "{\"ok\":false,\"error\":\"no dash_template\"}";
        bool stale = (DateTime.UtcNow - dashAt).TotalSeconds > 15;
        if (stale && !dashBusy)
        {
            dashBusy = true;
            var t = Task.Run(async () =>
            {
                try
                {
                    string text = await HomeAssistant.RenderTemplateAsync(tpl).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith("{"))
                    {
                        using (System.Text.Json.JsonDocument.Parse(text)) { }   // only keep valid JSON
                        dashJson = text; dashAt = DateTime.UtcNow;
                    }
                }
                catch (Exception ex) { DebugLog.Info("Dash", "template failed: " + ex.Message); }
                finally { dashBusy = false; }
            });
            if (dashJson == null) t.Wait(6000);   // first call: wait for the data
        }
        return dashJson == null ? "{\"ok\":false}" : "{\"ok\":true,\"age\":" + (int)(DateTime.UtcNow - dashAt).TotalSeconds + ",\"hist\":" + FuelHist() + ",\"data\":" + dashJson + "}";
    }

    // ---- fuel price: 30 daily means from HA's long-term statistics (WebSocket only), kept 1 h
    static string histJson = "[]"; static DateTime histAt = DateTime.MinValue; static volatile bool histBusy;
    static string FuelHist()
    {
        string id = HomeAssistant.Config?.FuelHistory;
        if (string.IsNullOrWhiteSpace(id) || !HomeAssistant.Enabled) return "[]";
        if ((DateTime.UtcNow - histAt).TotalMinutes > 60 && !histBusy)
        {
            histBusy = true;
            Task.Run(async () =>
            {
                try { var j = await FetchStats(id).ConfigureAwait(false); if (j != null) { histJson = j; histAt = DateTime.UtcNow; } }
                catch (Exception ex) { DebugLog.Info("Dash", "fuel history failed: " + ex.Message); histAt = DateTime.UtcNow.AddMinutes(-50); }
                finally { histBusy = false; }
            });
        }
        return histJson;
    }

    static async Task<string> FetchStats(string id)
    {
        using (var ws = new ClientWebSocket())
        {
            using (var cts = new CancellationTokenSource(8000))
                await ws.ConnectAsync(new Uri(HaCams.WsBase() + "/api/websocket"), cts.Token).ConfigureAwait(false);
            await HaCams.ReceiveText(ws).ConfigureAwait(false);
            await HaCams.SendText(ws, "{\"type\":\"auth\",\"access_token\":" + JsonSerializer.Serialize(HomeAssistant.Config.Token) + "}").ConfigureAwait(false);
            string auth = await HaCams.ReceiveText(ws).ConfigureAwait(false);
            if (auth == null || !auth.Contains("\"auth_ok\"")) throw new Exception("HA auth failed");
            string start = DateTime.UtcNow.AddDays(-30).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            await HaCams.SendText(ws, "{\"id\":1,\"type\":\"recorder/statistics_during_period\",\"start_time\":\"" + start +
                "\",\"statistic_ids\":[" + JsonSerializer.Serialize(id) + "],\"period\":\"day\",\"types\":[\"mean\"]}").ConfigureAwait(false);
            string r = await HaCams.ReceiveText(ws).ConfigureAwait(false);
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false); } catch { }
            var vals = new List<double>();
            using (var doc = JsonDocument.Parse(r))
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("success", out var ok) || !ok.GetBoolean()) return null;
                if (root.GetProperty("result").TryGetProperty(id, out var rows))
                    foreach (var row in rows.EnumerateArray())
                        if (row.TryGetProperty("mean", out var m) && m.ValueKind == JsonValueKind.Number) vals.Add(Math.Round(m.GetDouble(), 2));
            }
            if (vals.Count > 30) vals = vals.GetRange(vals.Count - 30, 30);
            DebugLog.Info("Dash", "fuel history: " + vals.Count + " days");
            return JsonSerializer.Serialize(vals);
        }
    }

    // ---- icons from HA's www folder, cached for the life of the app
    static readonly Dictionary<string, (byte[], string)> imgCache = new Dictionary<string, (byte[], string)>();
    public static (byte[] data, string type) HaImage(string p)
    {
        if (string.IsNullOrEmpty(p) || !p.StartsWith("/local/icons/") || p.Contains("..") || p.Length > 160) return (null, null);
        lock (imgCache) if (imgCache.TryGetValue(p, out var hit)) return hit;
        try
        {
            var r = HomeAssistant.GetLocalFileAsync(p).GetAwaiter().GetResult();
            if (r.data != null) lock (imgCache) imgCache[p] = r;
            return r;
        }
        catch (Exception ex) { DebugLog.Info("Dash", "image " + p + ": " + ex.Message); return (null, null); }
    }

    public static object Cameras()
    {
        var list = new List<object>();
        if (HomeAssistant.Enabled && HomeAssistant.Config != null)
            foreach (var c in HomeAssistant.Config.Cameras)
                list.Add(new Dictionary<string, object>
                {
                    ["label"] = c.Label ?? "", ["tile"] = c.Tile ?? c.Full ?? "", ["full"] = c.Full ?? c.Tile ?? "", ["full2"] = c.Full2 ?? ""
                });
        return new Dictionary<string, object> { ["ok"] = true, ["cameras"] = list };
    }
}

// ---- Web admin page (phone browser, LAN port 8140): state, log, apps, screenshot. ----
// Everything here runs on the LAN listener thread; actions that touch the UI go through Queue
// and are carried out by Home's LAN pump on the UI thread.
public static class WebAdmin
{
    public static readonly System.Collections.Concurrent.ConcurrentQueue<Dictionary<string, object>> Queue = new System.Collections.Concurrent.ConcurrentQueue<Dictionary<string, object>>();
    // filled by the UI thread every few seconds
    public static volatile int Volume = -1; public static volatile bool Paused, Saver;
    public static volatile int LastSource = 2; public static volatile string Brightness = ""; public static double BrMin = 0, BrMax = 50;
    public static volatile string LastNotify = "";
    public static volatile string LastAnswer = "";

    // ---- sleep timer: the TV goes off through Home Assistant's Samsung remote (the app may not send keys)
    public static DateTime? SleepAt; static bool sleepWarned;
    public static void SetSleep(int minutes)
    {
        if (minutes <= 0) { SleepAt = null; DebugLog.Info("Web", "sleep timer off"); return; }
        SleepAt = DateTime.UtcNow.AddMinutes(Math.Min(minutes, 600)); sleepWarned = false;
        DebugLog.Info("Web", "sleep timer " + minutes + " min");
        TvNotify.Pending = JsonSerializer.Serialize(new Dictionary<string, object> { ["title"] = "Sleep timer", ["message"] = "TV turns off in " + minutes + " min", ["timeout"] = 6, ["color"] = "indigo" });
    }
    public static int SleepLeft => SleepAt.HasValue ? Math.Max(0, (int)Math.Ceiling((SleepAt.Value - DateTime.UtcNow).TotalMinutes)) : 0;
    public static void SleepTick()
    {
        if (!SleepAt.HasValue) return;
        var left = SleepAt.Value - DateTime.UtcNow;
        if (!sleepWarned && left.TotalSeconds <= 60)
        {
            sleepWarned = true;
            TvNotify.Pending = "{\"title\":\"Sleep timer\",\"message\":\"TV turns off in 1 minute\",\"timeout\":10,\"color\":\"indigo\"}";
        }
        if (left.TotalSeconds <= 0) { SleepAt = null; DebugLog.Info("Web", "sleep timer: power off"); Key("XF86PowerOff"); }
    }

    // ---- photos for the screensaver, uploaded from the phone page
    public const string PhotoDir = "/opt/usr/home/owner/data/qh-photos";
    public static List<string> Photos()
    {
        try { if (System.IO.Directory.Exists(PhotoDir)) return System.IO.Directory.GetFiles(PhotoDir, "*.jpg").Select(System.IO.Path.GetFileName).OrderBy(x => x).ToList(); } catch { }
        return new List<string>();
    }
    static string SafeName(string n) => n != null && System.Text.RegularExpressions.Regex.IsMatch(n, "^p[0-9]{8,20}\\.jpg$") ? n : null;
    public static string PhotoSave(string body)
    {
        try
        {
            var o = GlasshouseBackend.ParseObject(body);
            string data = o != null && o.TryGetValue("data", out var d) ? Convert.ToString(d) : "";
            int comma = data.IndexOf(','); if (comma >= 0) data = data.Substring(comma + 1);
            var bytes = Convert.FromBase64String(data);
            if (bytes.Length < 1000 || bytes.Length > 4_000_000 || bytes[0] != 0xFF || bytes[1] != 0xD8) return "{\"ok\":false,\"error\":\"JPEG up to 4 MB only\"}";
            if (Photos().Count >= 200) return "{\"ok\":false,\"error\":\"200 photos at most\"}";
            System.IO.Directory.CreateDirectory(PhotoDir);
            string name = "p" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".jpg";
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(PhotoDir, name), bytes);
            DebugLog.Info("Web", "photo saved " + name + " (" + bytes.Length / 1024 + " KB)");
            return "{\"ok\":true,\"name\":\"" + name + "\"}";
        }
        catch (Exception ex) { DebugLog.Warn("Web", "photo upload failed", ex); return "{\"ok\":false,\"error\":\"upload failed\"}"; }
    }
    public static string PhotoDelete(string name)
    {
        var n = SafeName(name); if (n == null) return "{\"ok\":false,\"error\":\"bad name\"}";
        try { System.IO.File.Delete(System.IO.Path.Combine(PhotoDir, n)); } catch { }
        return "{\"ok\":true}";
    }
    // ---- dashboard background: auto (time of day), photo (one own photo), shuffle (own photos), black
    const string WallCfg = "/opt/usr/home/owner/data/qh-wall.json";
    public static string WallMode = "auto", WallPhoto = "";
    public static bool WallDim;
    public static bool OffAway, OffNight; public static int OffNightMin = 60;
    public static int SaverMin = 5;
    public static readonly HashSet<string> SaverHideVals = new HashSet<string>();
    public static readonly HashSet<int> SaverHideExtra = new HashSet<int>();
    static bool wallLoaded;
    public static void WallLoad()
    {
        if (wallLoaded) return; wallLoaded = true;
        try
        {
            if (!System.IO.File.Exists(WallCfg)) return;
            using (var d = JsonDocument.Parse(System.IO.File.ReadAllText(WallCfg)))
            {
                if (d.RootElement.TryGetProperty("mode", out var m)) WallMode = m.GetString() ?? "auto";
                if (d.RootElement.TryGetProperty("photo", out var f)) WallPhoto = f.GetString() ?? "";
                if (d.RootElement.TryGetProperty("dim", out var dm)) WallDim = dm.ValueKind == JsonValueKind.True;
                if (d.RootElement.TryGetProperty("saver", out var sv) && sv.ValueKind == JsonValueKind.Number) SaverMin = sv.GetInt32();
                if (d.RootElement.TryGetProperty("off_away", out var oa)) OffAway = oa.ValueKind == JsonValueKind.True;
                if (d.RootElement.TryGetProperty("off_night", out var on)) OffNight = on.ValueKind == JsonValueKind.True;
                if (d.RootElement.TryGetProperty("off_night_min", out var om) && om.ValueKind == JsonValueKind.Number) OffNightMin = Math.Max(15, Math.Min(240, om.GetInt32()));
                if (d.RootElement.TryGetProperty("saver_hide_vals", out var hv) && hv.ValueKind == JsonValueKind.Array) foreach (var x in hv.EnumerateArray()) SaverHideVals.Add(x.GetString() ?? "");
                if (d.RootElement.TryGetProperty("saver_hide_extra", out var he) && he.ValueKind == JsonValueKind.Array) foreach (var x in he.EnumerateArray()) if (x.ValueKind == JsonValueKind.Number) SaverHideExtra.Add(x.GetInt32());
            }
        }
        catch (Exception ex) { DebugLog.Warn("Web", "wallpaper setting unreadable", ex); }
    }
    // the photo to show in "photo" mode, or null when it is gone
    public static string WallPhotoFile()
    {
        WallLoad();
        var n = SafeName(WallPhoto); if (n == null) return null;
        var f = System.IO.Path.Combine(PhotoDir, n); return System.IO.File.Exists(f) ? f : null;
    }
    public static string WallSet(string mode, string photo)
    {
        WallLoad();
        if (mode == "dim_on" || mode == "dim_off") { WallDim = mode == "dim_on"; WallSave(); return "{\"ok\":true}"; }
        if (mode != "auto" && mode != "photo" && mode != "shuffle" && mode != "black") return "{\"ok\":false,\"error\":\"bad mode\"}";
        if (mode == "photo")
        {
            var n = SafeName(photo); if (n == null && SafeName(WallPhoto) == null) n = Photos().FirstOrDefault();
            if (n != null) WallPhoto = n;
            if (WallPhotoFile() == null) return "{\"ok\":false,\"error\":\"no photo\"}";
        }
        if (mode == "shuffle" && Photos().Count == 0) return "{\"ok\":false,\"error\":\"no photos\"}";
        WallMode = mode;
        WallSave();
        return "{\"ok\":true}";
    }
    // last 60 popups, questions, camera popups and answers, kept in a file so a restart keeps them
    const string HistCfg = "/opt/usr/home/owner/data/qh-history.json";
    static readonly List<Dictionary<string, object>> history = new List<Dictionary<string, object>>();
    static bool histLoaded;
    static void HistLoad()
    {
        if (histLoaded) return; histLoaded = true;
        try
        {
            if (!System.IO.File.Exists(HistCfg)) return;
            using (var d = JsonDocument.Parse(System.IO.File.ReadAllText(HistCfg)))
                foreach (var x in d.RootElement.EnumerateArray())
                {
                    string S(string k) => x.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
                    long t = x.TryGetProperty("t", out var tv) && tv.ValueKind == JsonValueKind.Number ? tv.GetInt64() : 0;
                    if (t > 0 && history.Count < 60) history.Add(new Dictionary<string, object> { ["t"] = t, ["kind"] = S("kind"), ["title"] = S("title"), ["text"] = S("text") });
                }
        }
        catch (Exception ex) { DebugLog.Warn("History", "load failed: " + ex.Message); }
    }
    public static void AddHistory(string kind, string title, string text)
    {
        string json;
        lock (history)
        {
            HistLoad();
            history.Insert(0, new Dictionary<string, object> { ["t"] = DateTimeOffset.Now.ToUnixTimeMilliseconds(), ["kind"] = kind, ["title"] = title ?? "", ["text"] = text ?? "" });
            while (history.Count > 60) history.RemoveAt(history.Count - 1);
            json = JsonSerializer.Serialize(history);
        }
        try { var tmp = HistCfg + ".tmp"; System.IO.File.WriteAllText(tmp, json); System.IO.File.Copy(tmp, HistCfg, true); System.IO.File.Delete(tmp); }
        catch (Exception ex) { DebugLog.Warn("History", "save failed: " + ex.Message); }
    }
    static List<object> History() { lock (history) { HistLoad(); return history.Select(h => (object)new Dictionary<string, object>(h)).ToList(); } }

    // which values and extra lines the screensaver shows (toggled on the phone page)
    public static void SaverPick(string kind, string what)
    {
        WallLoad();
        if (kind == "val" && !string.IsNullOrEmpty(what)) { if (!SaverHideVals.Remove(what)) SaverHideVals.Add(what); }
        else if (kind == "extra" && int.TryParse(what, out var i) && i >= 0 && i < 10) { if (!SaverHideExtra.Remove(i)) SaverHideExtra.Add(i); }
        else return;
        WallSave();
    }
    public static object SaverHidden() { WallLoad(); return new Dictionary<string, object> { ["vals"] = SaverHideVals.ToList(), ["extra"] = SaverHideExtra.ToList() }; }
    // screensaver delay in minutes, 0 = off
    public static void SetSaverMin(int m)
    {
        WallLoad();
        if (m != 0 && m != 2 && m != 5 && m != 10 && m != 15 && m != 30) return;
        SaverMin = m; WallSave();
    }
    // ---- the TV turns itself off: everyone away (Home Assistant person entities), or a long screensaver at night.
    // Both go through the sleep timer with one minute warning; a key on the remote or the phone page stops it.
    public static void AutoOffSet(string what, int minutes)
    {
        WallLoad();
        if (what == "away") OffAway = !OffAway;
        else if (what == "night") OffNight = !OffNight;
        else if (what == "night_min") OffNightMin = Math.Max(15, Math.Min(240, minutes));
        else return;
        if (!OffAway) awayFired = false;
        WallSave();
        DebugLog.Info("Web", "auto off: away " + OffAway + ", night " + OffNight + " after " + OffNightMin + " min");
    }
    static DateTime? saverSince, awaySince; static bool someoneWasHome, awayFired, autoSleep; static string autoReason = "";
    static DateTime lastAutoTick = DateTime.MinValue, personsAt = DateTime.MinValue, personListAt = DateTime.MinValue;
    static volatile bool personsBusy; static List<string> personIds = new List<string>();
    static Dictionary<string, (string name, string state)> personStates = new Dictionary<string, (string, string)>();
    static bool TvIsOn() => NativeCapabilities.GetVconfInt("memory/pm/state", out int pm) && pm == 1;
    static bool NightHours() { int h = DateTime.Now.Hour; return h >= 22 || h < 6; }
    /// <summary>Called by the UI pump. saverOn: Quiet Home shows its screensaver; idleMs: time since the last key Quiet Home saw.</summary>
    public static void AutoOffTick(bool saverOn, bool paused, long idleMs)
    {
        // a key after the warning keeps the TV on
        if (autoSleep && SleepAt.HasValue && idleMs < 50_000)
        {
            autoSleep = false; SleepAt = null; DebugLog.Info("Web", "auto off cancelled by a key");
            TvNotify.Pending = "{\"title\":\"Stays on\",\"message\":\"The TV does not turn off\",\"timeout\":5,\"color\":\"#43a047\"}";
        }
        if (autoSleep && !SleepAt.HasValue) autoSleep = false;   // cancelled on the phone page or done
        if ((DateTime.UtcNow - lastAutoTick).TotalSeconds < 10) return;
        lastAutoTick = DateTime.UtcNow;
        WallLoad();
        // night: Quiet Home's own screensaver has been on this long between 22:00 and 06:00
        if (OffNight && saverOn && !paused) { if (!saverSince.HasValue) saverSince = DateTime.UtcNow; }
        else saverSince = null;
        if (saverSince.HasValue && NightHours() && !SleepAt.HasValue && (DateTime.UtcNow - saverSince.Value).TotalMinutes >= OffNightMin)
        { saverSince = null; StartAutoOff("Screensaver for " + OffNightMin + " min"); }
        // away: every person in Home Assistant away for 10 minutes, after someone was home
        if (!OffAway) { awaySince = null; return; }
        PollPersons();
        List<string> st; lock (personStates) st = personStates.Values.Select(v => v.state).ToList();
        if (st.Count == 0 || st.Any(x => x == "unknown" || x == "unavailable")) { awaySince = null; return; }
        if (st.Any(x => x == "home")) { someoneWasHome = true; awayFired = false; awaySince = null; return; }
        if (!someoneWasHome || awayFired) return;
        if (!awaySince.HasValue) awaySince = DateTime.UtcNow;
        if ((DateTime.UtcNow - awaySince.Value).TotalMinutes >= 10 && idleMs > 600_000 && !SleepAt.HasValue && TvIsOn())
        { awayFired = true; StartAutoOff("Everyone is away"); }
    }
    static void StartAutoOff(string reason)
    {
        autoReason = reason; autoSleep = true; sleepWarned = true;
        SleepAt = DateTime.UtcNow.AddSeconds(60);
        DebugLog.Info("Web", "auto off in 60 s: " + reason);
        TvNotify.Pending = JsonSerializer.Serialize(new Dictionary<string, object> { ["title"] = "TV turns off in 1 minute", ["message"] = reason + ". Press any key to keep it on.", ["timeout"] = 30, ["color"] = "indigo" });
        AddHistory("notify", "TV turns off", reason);
    }
    static void PollPersons()
    {
        if (personsBusy || !HomeAssistant.Enabled || (DateTime.UtcNow - personsAt).TotalSeconds < 60) return;
        personsBusy = true; personsAt = DateTime.UtcNow;
        Task.Run(async () =>
        {
            try
            {
                // the list of persons once an hour, their states every minute
                if (personIds.Count == 0 || (DateTime.UtcNow - personListAt).TotalMinutes > 60)
                {
                    var ids = await HomeAssistant.PersonIdsAsync().ConfigureAwait(false);
                    if (ids != null) { personIds = ids; personListAt = DateTime.UtcNow; }
                }
                var fresh = new Dictionary<string, (string, string)>();
                foreach (var id in personIds)
                {
                    var s = await HomeAssistant.FetchStateAsync(id).ConfigureAwait(false);
                    if (s != null) fresh[id] = (s.Name ?? id, s.State ?? "unknown");
                }
                lock (personStates) { personStates.Clear(); foreach (var kv in fresh) personStates[kv.Key] = kv.Value; }
            }
            catch (Exception ex) { DebugLog.Info("Web", "persons failed: " + ex.Message); }
            finally { personsBusy = false; }
        });
    }
    static object AutoOffState()
    {
        WallLoad();
        List<object> ps; lock (personStates) ps = personStates.Select(kv => (object)new Dictionary<string, object> { ["entity"] = kv.Key, ["name"] = kv.Value.name, ["state"] = kv.Value.state }).ToList();
        return new Dictionary<string, object> { ["away"] = OffAway, ["night"] = OffNight, ["night_min"] = OffNightMin, ["persons"] = ps, ["pending"] = autoSleep && SleepAt.HasValue, ["reason"] = autoReason };
    }

    // ---- backup and restore of everything set on the phone page (a Samsung update can take root and the app away)
    const string InputsFileB = "/opt/usr/home/owner/data/qh-inputs.json";
    public static (int, string, byte[]) Backup()
    {
        try
        {
            string Raw(string f) { try { if (System.IO.File.Exists(f)) { var t = System.IO.File.ReadAllText(f); using (JsonDocument.Parse(t)) { } return t; } } catch { } return "null"; }
            var sb = new System.Text.StringBuilder();
            sb.Append("{\"format\":\"quiet-home-backup\",\"version\":1,\"created\":").Append(JsonSerializer.Serialize(DateTimeOffset.Now.ToString("o")));
            sb.Append(",\"wall\":").Append(Raw(WallCfg)).Append(",\"inputs\":").Append(Raw(InputsFileB)).Append(",\"history\":").Append(Raw(HistCfg));
            sb.Append(",\"photos\":[");
            bool first = true;
            foreach (var n in Photos())
            {
                byte[] b; try { b = System.IO.File.ReadAllBytes(System.IO.Path.Combine(PhotoDir, n)); } catch { continue; }
                if (!first) sb.Append(','); first = false;
                sb.Append("{\"name\":").Append(JsonSerializer.Serialize(n)).Append(",\"data\":\"").Append(Convert.ToBase64String(b)).Append("\"}");
            }
            sb.Append("]}");
            DebugLog.Info("Web", "backup made (" + sb.Length / 1024 + " KB)");
            return (200, "application/json; charset=utf-8", System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        }
        catch (Exception ex) { DebugLog.Warn("Web", "backup failed", ex); return (500, "application/json", System.Text.Encoding.UTF8.GetBytes("{\"ok\":false}")); }
    }
    /// <summary>Settings part of a backup; the photos come first through the normal photo upload, wall.photo is already renamed by the page.</summary>
    public static string Restore(string body)
    {
        try
        {
            using (var d = JsonDocument.Parse(body))
            {
                var r = d.RootElement;
                if (!r.TryGetProperty("format", out var f) || f.GetString() != "quiet-home-backup") return "{\"ok\":false,\"error\":\"not a Quiet Home backup\"}";
                int n = 0;
                if (r.TryGetProperty("wall", out var w) && w.ValueKind == JsonValueKind.Object)
                {
                    System.IO.File.WriteAllText(WallCfg, w.GetRawText());
                    wallLoaded = false; SaverHideVals.Clear(); SaverHideExtra.Clear(); WallLoad(); n++;
                }
                if (r.TryGetProperty("inputs", out var i) && i.ValueKind == JsonValueKind.Object) { System.IO.File.WriteAllText(InputsFileB, i.GetRawText()); inputOv = null; n++; }
                if (r.TryGetProperty("history", out var h) && h.ValueKind == JsonValueKind.Array)
                {
                    System.IO.File.WriteAllText(HistCfg, h.GetRawText());
                    lock (history) { history.Clear(); histLoaded = false; HistLoad(); }
                    n++;
                }
                DebugLog.Info("Web", "restore: " + n + " parts");
                return "{\"ok\":true,\"parts\":" + n + "}";
            }
        }
        catch (Exception ex) { DebugLog.Warn("Web", "restore failed", ex); return "{\"ok\":false,\"error\":\"restore failed\"}"; }
    }

    static void WallSave()
    {
        try { System.IO.File.WriteAllText(WallCfg, JsonSerializer.Serialize(new Dictionary<string, object> { ["mode"] = WallMode, ["photo"] = WallPhoto, ["dim"] = WallDim, ["saver"] = SaverMin, ["saver_hide_vals"] = SaverHideVals.ToList(), ["saver_hide_extra"] = SaverHideExtra.ToList(), ["off_away"] = OffAway, ["off_night"] = OffNight, ["off_night_min"] = OffNightMin })); }
        catch (Exception ex) { DebugLog.Warn("Web", "wallpaper setting not saved", ex); }
        DebugLog.Info("Web", "wallpaper " + WallMode + (WallMode == "photo" ? " " + WallPhoto : "") + (WallDim ? " dim" : ""));
    }

    public static (int, string, byte[]) Photo(string name)
    {
        var n = SafeName(name); string f = n == null ? null : System.IO.Path.Combine(PhotoDir, n);
        return f != null && System.IO.File.Exists(f) ? (200, "image/jpeg", System.IO.File.ReadAllBytes(f)) : (404, "text/plain", new byte[0]);
    }

    // ---- inputs: own names and hidden inputs, kept on the TV
    const string InputsFile = "/opt/usr/home/owner/data/qh-inputs.json";
    static Dictionary<string, Dictionary<string, object>> inputOv;
    static Dictionary<string, Dictionary<string, object>> InputOv()
    {
        if (inputOv != null) return inputOv;
        inputOv = new Dictionary<string, Dictionary<string, object>>();
        try
        {
            if (System.IO.File.Exists(InputsFile))
                using (var doc = JsonDocument.Parse(System.IO.File.ReadAllText(InputsFile)))
                    foreach (var p in doc.RootElement.EnumerateObject())
                        inputOv[p.Name] = new Dictionary<string, object> { ["name"] = p.Value.TryGetProperty("name", out var nm) ? nm.GetString() : "", ["hidden"] = p.Value.TryGetProperty("hidden", out var h) && h.ValueKind == JsonValueKind.True };
        }
        catch (Exception ex) { DebugLog.Warn("Web", "inputs file", ex); }
        return inputOv;
    }
    public static string InputSet(Dictionary<string, object> o)
    {
        string n = o.TryGetValue("n", out var nn) ? Convert.ToString(nn, CultureInfo.InvariantCulture) : "";
        if (!new[] { "1", "2", "3", "4" }.Contains(n)) return "{\"ok\":false,\"error\":\"bad input\"}";
        string name = o.TryGetValue("name", out var nm) && nm != null ? Convert.ToString(nm).Trim() : "";
        if (name.Length > 24) name = name.Substring(0, 24);
        bool hidden = o.TryGetValue("hidden", out var h) && h is bool hb && hb;
        var ov = InputOv();
        ov[n] = new Dictionary<string, object> { ["name"] = name, ["hidden"] = hidden };
        try { System.IO.File.WriteAllText(InputsFile, JsonSerializer.Serialize(ov)); } catch (Exception ex) { DebugLog.Warn("Web", "inputs save", ex); return "{\"ok\":false,\"error\":\"save failed\"}"; }
        return "{\"ok\":true}";
    }
    static List<object> ApplyInputs(List<object> raw)
    {
        var ov = InputOv(); var l = new List<object>();
        foreach (var x in raw)
            if (x is Dictionary<string, object> d)
            {
                var c = new Dictionary<string, object>(d);
                string n = Convert.ToString(d["n"], CultureInfo.InvariantCulture);
                c["orig"] = d["name"];
                if (ov.TryGetValue(n, out var o)) { if (o["name"] is string s && s.Length > 0) c["name"] = s; c["hidden"] = o["hidden"]; } else c["hidden"] = false;
                l.Add(c);
            }
        return l;
    }

    // ---- SoC temperature and apps that are in memory
    static double SocTemp()
    {
        double best = 0;
        // Samsung SoCs: the thermal sensor lives under /sys/devices/platform/*.tsensor/temperature
        try
        {
            foreach (var d in System.IO.Directory.GetDirectories("/sys/devices/platform", "*tsensor*"))
                { var m = System.Text.RegularExpressions.Regex.Match(Read(d + "/temperature"), "-?[0-9]+(\\.[0-9]+)?"); if (m.Success && double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t0) && t0 > 0) best = Math.Max(best, t0 > 1000 ? t0 / 1000 : t0); }
        }
        catch { }
        try
        {
            if (System.IO.Directory.Exists("/sys/class/thermal"))
            foreach (var z in System.IO.Directory.GetDirectories("/sys/class/thermal", "thermal_zone*"))
                if (double.TryParse(Read(z + "/temp"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) best = Math.Max(best, t > 1000 ? t / 1000 : t);
        }
        catch { }
        return Math.Round(best, 1);
    }
    static List<object> runCache; static DateTime runAt;
    // Running apps from the TV's app manager (amd): Smack hides other apps' /proc entries from us.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct AulAppInfo { public int pid; public IntPtr pkg_name; public IntPtr app_path; public IntPtr appid; public IntPtr pkgid; public int status; public int is_sub_app; public IntPtr instance_id; }
    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    delegate int AulIter(IntPtr info, IntPtr data);
    [System.Runtime.InteropServices.DllImport("libaul.so.0")]
    static extern int aul_app_get_all_running_app_info(AulIter cb, IntPtr data);
    static List<(int pid, string appid)> AulRunning()
    {
        var r = new List<(int, string)>();
        try
        {
            AulIter cb = (ip, d) =>
            {
                try
                {
                    var ai = System.Runtime.InteropServices.Marshal.PtrToStructure<AulAppInfo>(ip);
                    string id = ai.appid != IntPtr.Zero ? System.Runtime.InteropServices.Marshal.PtrToStringAnsi(ai.appid) : null;
                    if (!string.IsNullOrEmpty(id)) r.Add((ai.pid, id));
                }
                catch { }
                return 0;
            };
            int rc = aul_app_get_all_running_app_info(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            if (rc != 0) DebugLog.Info("Web", "aul running rc=" + rc);
        }
        catch (Exception ex) { DebugLog.Info("Web", "aul running: " + ex.Message); }
        return r;
    }
    static long RssKb(int pid)
    {
        try { foreach (var line in System.IO.File.ReadAllLines("/proc/" + pid + "/status")) if (line.StartsWith("VmRSS:")) return long.Parse(line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[1]); }
        catch { }
        return -1;
    }

    // What really runs on the TV: every process we can see, grouped by app package (Smack label) or
    // by program name, sorted by memory. Apps get their names from the app list.
    static List<object> Running()
    {
        if (runCache != null && (DateTime.UtcNow - runAt).TotalSeconds < 20) return runCache;
        var l = new List<object>();
        try
        {
            var names = new Dictionary<string, string>();
            try
            {
                using (var doc = JsonDocument.Parse(Apps()))
                    foreach (var a in doc.RootElement.GetProperty("apps").EnumerateArray()) names[a.GetProperty("id").GetString()] = a.GetProperty("name").GetString();
            }
            catch { }
            names["com.samsung.tv.weather-viewer"] = "Quiet Home";
            var groups = new Dictionary<string, (string name, string kind, long kb, int n)>();
            foreach (var d in System.IO.Directory.GetDirectories("/proc"))
            {
                string pid = System.IO.Path.GetFileName(d); if (!pid.All(char.IsDigit)) continue;
                long rss = 0; string pname = "";
                try
                {
                    foreach (var line in System.IO.File.ReadAllLines(d + "/status"))
                    {
                        if (line.StartsWith("Name:")) pname = line.Substring(5).Trim();
                        else if (line.StartsWith("VmRSS:")) long.TryParse(line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[1], out rss);
                    }
                }
                catch { continue; }
                if (rss <= 0) continue; // kernel threads
                string lbl = ""; try { lbl = System.IO.File.ReadAllText(d + "/attr/current").Trim('\0', ' ', '\n'); } catch { }
                string key, name, kind;
                if (lbl.StartsWith("User::Pkg::"))
                {
                    string pkg = lbl.Substring(11); key = "app:" + pkg; kind = "app";
                    name = names.TryGetValue(pkg, out var nm) ? nm : names.Where(kv => kv.Key.StartsWith(pkg + ".")).Select(kv => kv.Value).FirstOrDefault() ?? pkg;
                }
                else
                {
                    string cmd = ""; try { cmd = System.IO.File.ReadAllText(d + "/cmdline").Split('\0')[0]; } catch { }
                    string exe = cmd.Length > 0 ? System.IO.Path.GetFileName(cmd) : pname;
                    if (string.IsNullOrEmpty(exe)) exe = pname;
                    key = "proc:" + exe; name = exe; kind = "system";
                }
                groups[key] = groups.TryGetValue(key, out var g) ? (g.name, g.kind, g.kb + rss, g.n + 1) : (name, kind, rss, 1);
            }
            foreach (var (apid, appid) in AulRunning())
            {
                string pkgName = names.TryGetValue(appid, out var an) ? an : appid;
                string key = "app:" + appid;
                bool known = groups.ContainsKey(key) || groups.Values.Any(x => x.kind == "app" && x.name == pkgName);
                if (known) continue;
                long kb = RssKb(apid);
                groups[key] = (pkgName, "app", kb < 0 ? 0 : kb, 1);
            }
            foreach (var g in groups.Values.OrderByDescending(x => x.kind == "app").ThenByDescending(x => x.kb).Take(30))
                l.Add(new Dictionary<string, object> { ["name"] = g.name, ["kind"] = g.kind, ["mb"] = g.kb > 0 ? (object)(long)Math.Round(g.kb / 1024.0) : null, ["n"] = g.n });
            DebugLog.Info("Web", "running: " + groups.Count + " groups");
        }
        catch (Exception ex) { DebugLog.Info("Web", "running apps: " + ex.Message); }
        runCache = l; runAt = DateTime.UtcNow;
        return l;
    }
    public static string WallDir;
    static readonly DateTime started = DateTime.UtcNow;
    static readonly string build = BuildStamp();

    static string BuildStamp()
    {
        try { var f = typeof(WebAdmin).Assembly.Location; return "build " + System.IO.File.GetLastWriteTime(f).ToString("dd.MM. HH:mm", CultureInfo.InvariantCulture); } catch { return "build ?"; }
    }

    static Dictionary<string, long> MemInfo()
    {
        var d = new Dictionary<string, long>();
        try { foreach (var l in System.IO.File.ReadAllLines("/proc/meminfo")) { var p = l.Split(new[] { ':', ' ' }, StringSplitOptions.RemoveEmptyEntries); if (p.Length >= 2 && long.TryParse(p[1], out var v)) d[p[0]] = v; } } catch { }
        return d;
    }
    static string Read(string f) { try { return System.IO.File.ReadAllText(f).Trim(); } catch { return ""; } }
    // per-core use since the last call (first call measures 300 ms), from /proc/stat, plus each core's clock
    static Dictionary<int, long[]> corePrev;
    static Dictionary<int, long[]> CoreTicks()
    {
        var r = new Dictionary<int, long[]>();
        try
        {
            foreach (var line in System.IO.File.ReadAllLines("/proc/stat"))
            {
                if (!line.StartsWith("cpu") || line.StartsWith("cpu ")) continue;
                var p = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (!int.TryParse(p[0].Substring(3), out var n)) continue;
                long total = 0, idle = 0;
                for (int i = 1; i < p.Length && i <= 8; i++) { long.TryParse(p[i], out var v); total += v; if (i == 4 || i == 5) idle += v; }
                r[n] = new[] { total, idle };
            }
        }
        catch { }
        return r;
    }
    static List<object> CoreStats()
    {
        var l = new List<object>();
        try
        {
            if (corePrev == null) { corePrev = CoreTicks(); Thread.Sleep(300); }
            var now = CoreTicks();
            for (int n = 0; n < Environment.ProcessorCount; n++)
            {
                int mhzN = 0; int.TryParse(Read("/sys/devices/system/cpu/cpu" + n + "/cpufreq/scaling_cur_freq"), out mhzN); mhzN /= 1000;
                bool online = Read("/sys/devices/system/cpu/cpu" + n + "/online") != "0";
                object use = null;
                if (now.TryGetValue(n, out var c) && corePrev.TryGetValue(n, out var o) && c[0] > o[0])
                    use = (int)Math.Round(100.0 * (1 - (double)(c[1] - o[1]) / (c[0] - o[0])));
                l.Add(new Dictionary<string, object> { ["n"] = n, ["use"] = use, ["mhz"] = mhzN, ["online"] = online && now.ContainsKey(n) });
            }
            corePrev = now;
        }
        catch (Exception ex) { DebugLog.Info("Web", "core stats: " + ex.Message); }
        return l;
    }
    // ---- live system facts (no fixed texts on the phone page)
    [System.Runtime.InteropServices.DllImport("libcapi-system-info.so.0")]
    static extern int system_info_get_platform_string(string key, out IntPtr value);
    [System.Runtime.InteropServices.DllImport("libc.so.6")]
    static extern void free(IntPtr p);
    static readonly Dictionary<string, string> sysInfo = new Dictionary<string, string>();
    static string SysInfo(string key)
    {
        lock (sysInfo)
        {
            if (sysInfo.TryGetValue(key, out var c)) return c;
            string v = "";
            try { if (system_info_get_platform_string(key, out var p) == 0 && p != IntPtr.Zero) { v = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(p) ?? ""; free(p); } }
            catch (Exception ex) { DebugLog.Warn("Web", "system info " + key, ex); }
            sysInfo[key] = v; return v;
        }
    }
    // "UA75BU8100KXXT" -> Samsung 75" BU8100 (size and series from the model number)
    static string TvName(string model)
    {
        var m = System.Text.RegularExpressions.Regex.Match(model ?? "", "^[A-Z]{2}(\\d{2,3})([A-Z]{1,3}\\d{3,4})");
        return m.Success ? "Samsung " + m.Groups[1].Value + "\" " + m.Groups[2].Value : (string.IsNullOrEmpty(model) ? "Samsung TV" : "Samsung " + model);
    }
    static string ssid = ""; static DateTime ssidAt = DateTime.MinValue;
    static string Ssid()
    {
        if ((DateTime.UtcNow - ssidAt).TotalSeconds < 60) return ssid;
        ssidAt = DateTime.UtcNow;
        try
        {
            string o = Shell.Run("/usr/bin/vconftool get memory/wifi/connected_ap_name 2>/dev/null", out _);
            var m = System.Text.RegularExpressions.Regex.Match(o, "value = (.*) \\(String\\)");
            ssid = m.Success ? m.Groups[1].Value.Trim() : "";
        }
        catch { ssid = ""; }
        return ssid;
    }
    // a firmware update the TV has already downloaded lands here (empty = nothing waiting)
    static object UpdateWaiting()
    {
        try
        {
            const string d = "/opt/data/background-update";
            if (!System.IO.Directory.Exists(d)) return null;
            return System.IO.Directory.EnumerateFileSystemEntries(d).Any();
        }
        catch { return null; }
    }
    static long Rss()
    {
        try { foreach (var l in System.IO.File.ReadAllLines("/proc/self/status")) if (l.StartsWith("VmRSS:")) { var p = l.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries); return long.Parse(p[1]) / 1024; } } catch { }
        return 0;
    }
    static string Ip()
    {
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                foreach (var a in ni.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a.Address)) return a.Address.ToString();
        }
        catch { }
        return "";
    }

    static List<object> privCache; static DateTime privAt = DateTime.MinValue; static int privBusy;
    static readonly string[][] PrivProbes = {
        new[] { "ads", "Ad servers", "Ads in the Samsung menus and apps", "config.samsungads.com", "samsungadhub.com", "ads.samsung.com" },
        new[] { "acr", "Viewing data (ACR)", "Content recognition and usage reports", "log-config.samsungacr.com" },
        new[] { "adid", "Advertising ID", "Ad profile tied to the TV", "samsungtifa.com" } };

    static bool Blocked(string host)
    {
        try
        {
            var t = System.Net.Dns.GetHostAddressesAsync(host); // no extra pool thread per lookup
            if (!t.Wait(4000)) return false;
            foreach (var a in t.Result) { var s = a.ToString(); if (s != "0.0.0.0" && s != "::") return false; }
            return true;
        }
        catch { return true; }
    }

    static void ProbePrivacy()
    {
        if (Interlocked.Exchange(ref privBusy, 1) == 1) return;
        // own thread: the DNS probes block for seconds and must not starve the pool the web server runs on
        new Thread(() =>
        {
            try
            {
                if (Blocked("www.samsung.com")) return; // no DNS at all: keep the last result
                var l = new List<object>();
                foreach (var g in PrivProbes)
                {
                    int n = 0, b = 0;
                    for (int i = 3; i < g.Length; i++) { n++; if (Blocked(g[i])) b++; }
                    l.Add(new Dictionary<string, object> { ["id"] = g[0], ["name"] = g[1], ["sub"] = g[2], ["blocked"] = b == n, ["partial"] = b > 0 && b < n });
                }
                try
                {
                    {
                        var o = Shell.Run("/usr/bin/vconftool get db/homedatacontrol/disclaimeragrees 2>/dev/null", out _);
                        int i0 = o.IndexOf('{'), i1 = o.LastIndexOf('}');
                        if (i0 >= 0 && i1 > i0)
                            using (var doc = JsonDocument.Parse(o.Substring(i0, i1 - i0 + 1)))
                            {
                                string G(string k) => doc.RootElement.TryGetProperty(k, out var v) ? v.GetString() : null;
                                var vw = G("viewing"); var sp = G("syncplus");
                                if (vw != null) l.Insert(0, new Dictionary<string, object> { ["id"] = "viewing", ["name"] = "Viewing information (TV setting)", ["sub"] = "Samsung consent for ACR", ["blocked"] = vw == "false", ["partial"] = false, ["kind"] = "consent" });
                                if (sp != null) l.Insert(1, new Dictionary<string, object> { ["id"] = "ibads", ["name"] = "Interest-based ads (TV setting)", ["sub"] = "Samsung consent for ad profiling", ["blocked"] = sp == "false", ["partial"] = false, ["kind"] = "consent" });
                            }
                    }
                }
                catch { }
                privCache = l; privAt = DateTime.UtcNow;
            }
            catch { }
            finally { privBusy = 0; }
        }) { IsBackground = true, Name = "privacy-probe" }.Start();
    }

    public static string State()
    {
        if ((DateTime.UtcNow - privAt).TotalMinutes > 10) ProbePrivacy();
        var mi = MemInfo();
        var la = Read("/proc/loadavg").Split(' ');
        double L(int i) => la.Length > i && double.TryParse(la[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        double up = 0; double.TryParse(Read("/proc/uptime").Split(' ')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out up);
        int mhz = 0; int.TryParse(Read("/sys/devices/system/cpu/cpu0/cpufreq/scaling_cur_freq"), out mhz); mhz /= 1000;
        int dbm = 0, quality = 0;
        try { foreach (var l in System.IO.File.ReadAllLines("/proc/net/wireless")) if (l.Contains(":") && l.Trim().StartsWith("wlan")) { var p = l.Split(new[] { ' ', ':' }, StringSplitOptions.RemoveEmptyEntries); quality = (int)double.Parse(p[2].TrimEnd('.'), CultureInfo.InvariantCulture); int lv = (int)double.Parse(p[3].TrimEnd('.'), CultureInfo.InvariantCulture); dbm = lv > 127 ? lv - 256 : lv; quality = Math.Max(0, Math.Min(100, 2 * (dbm + 100))); } } catch { }
        double dsize = 0, dused = 0;
        try { var di = new System.IO.DriveInfo("/opt"); dsize = di.TotalSize / 1e9; dused = (di.TotalSize - di.AvailableFreeSpace) / 1e9; } catch { }
        var cfg = HomeAssistant.Config;
        string host = ""; try { host = new Uri(cfg?.Url ?? "").Host; } catch { }
        var cams = new List<object>(); if (cfg?.Cameras != null) foreach (var c in cfg.Cameras) cams.Add(new Dictionary<string, object> { ["label"] = c.Label ?? c.Tile });
        WallLoad(); var vals = new List<object>(); if (cfg?.Values != null) foreach (var v in cfg.Values) { var hs = HomeAssistant.Get(v.Entity); string lb = !string.IsNullOrEmpty(v.Label) ? v.Label : (hs != null && !string.IsNullOrEmpty(hs.Name) ? hs.Name : v.Entity); vals.Add(new Dictionary<string, object> { ["entity"] = v.Entity, ["label"] = lb, ["on"] = !SaverHideVals.Contains(v.Entity) }); }
        bool tvmode = false; string cond = ""; object temp = null; var now = new List<object>(); var dcards = new List<object>();
        try
        {
            var dj = QhExtras.DashJson();
            using (var doc = JsonDocument.Parse(dj))
                if (doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
                {
                    if (d.TryGetProperty("tvmode", out var t)) tvmode = t.ValueKind == JsonValueKind.True;
                    foreach (var (k, lbl) in new[] { ("energy", "Energy"), ("orders", "Orders"), ("fuel", "Diesel") })
                        if (d.TryGetProperty(k, out var cv) && cv.ValueKind == JsonValueKind.Object) dcards.Add(lbl);
                    if (d.TryGetProperty("cond", out var c) && c.ValueKind == JsonValueKind.String) cond = c.GetString();
                    if (d.TryGetProperty("temp", out var tp) && tp.ValueKind == JsonValueKind.Number) temp = Math.Round(tp.GetDouble());
                    if (d.TryGetProperty("now", out var n) && n.ValueKind == JsonValueKind.Array)
                        foreach (var x in n.EnumerateArray()) now.Add(new Dictionary<string, object> { ["icon"] = x.TryGetProperty("icon", out var i) ? i.GetString() : "dot", ["text"] = x.TryGetProperty("text", out var tx) ? tx.GetString() : "", ["warn"] = x.TryGetProperty("warn", out var w) && w.ValueKind == JsonValueKind.True });
                }
        }
        catch { }
        int hour = DateTime.Now.Hour; string slot = hour >= 5 && hour < 11 ? "morning" : hour >= 11 && hour < 17 ? "afternoon" : hour >= 17 && hour < 20 ? "evening" : "night";
        if (devCache == null) { try { Apps(); } catch { } }
        var inputsRaw = devCache ?? new List<object> { new Dictionary<string, object> { ["n"] = 1, ["name"] = "HDMI 1" }, new Dictionary<string, object> { ["n"] = 2, ["name"] = "HDMI 2" }, new Dictionary<string, object> { ["n"] = 3, ["name"] = "HDMI 3" }, new Dictionary<string, object> { ["n"] = 4, ["name"] = "HDMI 4" } };
        var inputs = ApplyInputs(inputsRaw);
        double.TryParse(Brightness, NumberStyles.Float, CultureInfo.InvariantCulture, out var br);
        var o = new Dictionary<string, object>
        {
            ["ok"] = true,
            ["source"] = Paused ? "hdmi" + (LastSource > 12 ? LastSource - 12 : LastSource) : "home",
            ["inputs"] = inputs,
            ["tv"] = new Dictionary<string, object>
            {
                ["model"] = SysInfo("http://tizen.org/system/model_name"), ["name"] = TvName(SysInfo("http://tizen.org/system/model_name")), ["fw"] = SysInfo("http://tizen.org/system/build.string") is var fv && fv.Length > 0 ? fv : Read("/etc/version"), ["tizen"] = SysInfo("http://tizen.org/feature/platform.version"),
                ["ip"] = Ip(), ["uptime"] = (long)up, ["load"] = new[] { L(0), L(1), L(2) }, ["cores"] = Environment.ProcessorCount, ["mhz"] = mhz, ["core"] = CoreStats(),
                ["mem"] = new Dictionary<string, object> { ["total"] = mi.TryGetValue("MemTotal", out var mt) ? mt : 0, ["avail"] = mi.TryGetValue("MemAvailable", out var ma) ? ma : 0 },
                ["swap"] = new Dictionary<string, object> { ["total"] = mi.TryGetValue("SwapTotal", out var st) ? st : 0, ["free"] = mi.TryGetValue("SwapFree", out var sf) ? sf : 0 },
                ["disk"] = new Dictionary<string, object> { ["size"] = Math.Round(dsize, 1), ["used"] = Math.Round(dused, 1) },
                ["wifi"] = new Dictionary<string, object> { ["dbm"] = dbm, ["quality"] = quality, ["ssid"] = Ssid() },
                ["update_waiting"] = UpdateWaiting(), ["temp"] = SocTemp(), ["running"] = Running()
            },
            ["qh"] = new Dictionary<string, object> { ["version"] = build, ["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id, ["paused"] = Paused, ["saver"] = Saver, ["uptime"] = (long)(DateTime.UtcNow - started).TotalSeconds, ["rss"] = Rss(), ["lan"] = LanApi.Port, ["local"] = WebHomeServer.Port },
            ["audio"] = new Dictionary<string, object> { ["volume"] = Volume < 0 ? 0 : Volume, ["output"] = OutputName() },
            ["picture"] = new Dictionary<string, object> { ["brightness"] = br, ["min"] = BrMin, ["max"] = BrMax },
            ["ha"] = new Dictionary<string, object> { ["connected"] = string.IsNullOrEmpty(HomeAssistant.LastError), ["host"] = host, ["notify"] = LastNotify, ["tvmode"] = tvmode, ["dash_age"] = QhExtras.DashAge, ["events"] = HaEvents.Live },
            ["dash"] = new Dictionary<string, object> { ["now"] = now, ["cond"] = cond, ["temp"] = temp, ["slot"] = slot, ["cards"] = dcards, ["dock"] = new[] { "Fire TV", "Cameras", "TV Mode", "Apps" } },
            ["saver"] = new Dictionary<string, object> { ["after"] = SaverMinNow(), ["values"] = vals, ["extra"] = SaverLines() },
            ["cams"] = cams,
            ["sleep"] = new Dictionary<string, object> { ["on"] = SleepAt.HasValue, ["left"] = SleepLeft },
            ["question"] = QuestionJsonObj(), ["last_answer"] = LastAnswer, ["panel"] = TvNotify.PanelOpen,
            ["photos"] = Photos(),
            ["wall"] = WallState(),
            ["autooff"] = AutoOffState(),
            ["history"] = History(),
            ["privacy"] = new Dictionary<string, object> { ["checks"] = privCache, ["age"] = privCache == null ? -1 : (long)(DateTime.UtcNow - privAt).TotalSeconds }
        };
        return JsonSerializer.Serialize(o);
    }

    public static int SaverMinCur() { WallLoad(); return SaverMin; }
    static int SaverMinNow() { WallLoad(); return SaverMin; }
    static string OutputName() { try { return AudioOutput.NameOf(AudioOutput.Current()); } catch { return "–"; } }
    static object WallState() { WallLoad(); return new Dictionary<string, object> { ["mode"] = WallMode, ["photo"] = WallPhoto, ["dim"] = WallDim }; }

    static object QuestionJsonObj()
    {
        var q = TvNotify.QuestionJson; if (q == null) return null;
        try { using (var d = JsonDocument.Parse(q)) return JsonSerializer.Deserialize<Dictionary<string, object>>(q); } catch { return null; }
    }

    static List<object> SaverLines()
    {
        var l = new List<object>();
        int i = 0;
        try { if (QhExtras.Saver() is Dictionary<string, object> s && s.TryGetValue("items", out var x) && x is System.Collections.IEnumerable e) foreach (var it in e) if (it is Dictionary<string, object> d && d.TryGetValue("text", out var t)) { l.Add(new Dictionary<string, object> { ["i"] = i, ["text"] = t, ["on"] = !SaverHideExtra.Contains(i) }); i++; } } catch { }
        return l;
    }

    public static string Log()
    {
        var all = DebugLog.GetAll(); int from = Math.Max(0, all.Count - 250);
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = true, ["lines"] = all.GetRange(from, all.Count - from) });
    }

    static string appsJson; static DateTime appsAt; static List<object> devCache;
    public static string Apps()
    {
        if (appsJson != null && (DateTime.UtcNow - appsAt).TotalMinutes < 5) return appsJson;
        var list = new List<object>(); var devs = new List<object>();
        try
        {
            using (var doc = JsonDocument.Parse(Local("/api/home/catalogue")))
            {
                var r = doc.RootElement;
                if (r.TryGetProperty("apps", out var a))
                    foreach (var x in a.EnumerateArray())
                        list.Add(new Dictionary<string, object> { ["id"] = x.GetProperty("id").GetString(), ["name"] = x.TryGetProperty("title", out var t) ? t.GetString() : "", ["icon"] = x.TryGetProperty("icon", out var ic) && ic.ValueKind == JsonValueKind.String });
                if (r.TryGetProperty("devices", out var d))
                    foreach (var x in d.EnumerateArray())
                    {
                        int port = x.TryGetProperty("port", out var pp) && pp.ValueKind == JsonValueKind.Number ? pp.GetInt32() : 0;
                        if (port > 0) devs.Add(new Dictionary<string, object> { ["n"] = port, ["name"] = x.TryGetProperty("name", out var nn) ? nn.GetString() : "HDMI " + port, ["hdmi"] = port });
                    }
            }
        }
        catch (Exception ex) { DebugLog.Warn("Web", "catalogue failed", ex); }
        if (devs.Count > 0) devCache = devs;
        appsJson = JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = true, ["apps"] = list }); appsAt = DateTime.UtcNow;
        return appsJson;
    }

    public static (int, string, byte[]) Shot()
    {
        try
        {
            string f = "/tmp/qh-web-shot.png";
            try { System.IO.File.Delete(f); } catch { }
            Shell.Run("enlightenment_info -dump_screen -p /tmp/ -n qh-web-shot.png 2>&1", out _);
            for (int i = 0; i < 20 && !System.IO.File.Exists(f); i++) Thread.Sleep(150);
            if (System.IO.File.Exists(f)) return (200, "image/png", System.IO.File.ReadAllBytes(f));
        }
        catch (Exception ex) { DebugLog.Warn("Web", "screenshot failed", ex); }
        return (500, "text/plain", System.Text.Encoding.UTF8.GetBytes("no screenshot"));
    }

    public static (int, string, byte[]) Wallpaper(string slot)
    {
        foreach (var s in new[] { "morning", "afternoon", "evening", "night" })
            if (s == slot)
            {
                string f = System.IO.Path.Combine(WallDir ?? "", "wall-" + s + ".jpg");
                if (System.IO.File.Exists(f)) return (200, "image/jpeg", System.IO.File.ReadAllBytes(f));
            }
        return (404, "text/plain", new byte[0]);
    }

    static readonly Dictionary<string, string> KeyMap = new Dictionary<string, string>
    {
        ["Up"] = "KEY_UP", ["Down"] = "KEY_DOWN", ["Left"] = "KEY_LEFT", ["Right"] = "KEY_RIGHT", ["Return"] = "KEY_ENTER",
        ["XF86Back"] = "KEY_RETURN", ["XF86Home"] = "KEY_HOME", ["XF86AudioMute"] = "KEY_MUTE", ["XF86AudioRaiseVolume"] = "KEY_VOLUP",
        ["XF86AudioLowerVolume"] = "KEY_VOLDOWN", ["XF86PowerOff"] = "KEY_POWER", ["XF86Source"] = "KEY_SOURCE", ["XF86SysMenu"] = "KEY_MENU",
        ["XF86PlayBack"] = "KEY_PLAY", ["XF86Pause"] = "KEY_PAUSE", ["XF86PictureMode"] = "KEY_PMODE", ["XF86Exit"] = "KEY_EXIT", ["XF86Info"] = "KEY_INFO"
    };
    // Remote keys go through Home Assistant's Samsung TV integration: the app itself may not inject keys.
    public static string Key(string k)
    {
        string remote = HomeAssistant.Config?.TvRemote;
        if (string.IsNullOrEmpty(remote)) return "no tv_remote in the config";
        if (k == null || !KeyMap.TryGetValue(k, out var code)) return "unknown key";
        Task.Run(async () =>
        {
            try { await HomeAssistant.CallServiceAsync("remote", "send_command", new Dictionary<string, object> { ["entity_id"] = remote, ["command"] = code }).ConfigureAwait(false); }
            catch (Exception ex) { DebugLog.Warn("Web", "key " + code + " failed", ex); }
        });
        return null;
    }

    /// <summary>The same remote key n times (volume steps), in one call to HA.</summary>
    public static string KeySteps(string k, int n)
    {
        string remote = HomeAssistant.Config?.TvRemote;
        if (string.IsNullOrEmpty(remote) || k == null || !KeyMap.TryGetValue(k, out var code) || n <= 0) return "no remote";
        n = Math.Min(n, 50);
        Task.Run(async () =>
        {
            try { await HomeAssistant.CallServiceAsync("remote", "send_command", new Dictionary<string, object> { ["entity_id"] = remote, ["command"] = code, ["num_repeats"] = n, ["delay_secs"] = 0.15 }).ConfigureAwait(false); }
            catch (Exception ex) { DebugLog.Warn("Web", "key steps failed", ex); }
        });
        DebugLog.Info("Web", "volume by keys: " + code + " x" + n);
        return null;
    }

    static string Local(string path, string post = null)
    {
        using (var c = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) })
        {
            string url = "http://127.0.0.1:" + WebHomeServer.Port + path;
            if (post == null) return c.GetStringAsync(url).GetAwaiter().GetResult();
            var r = c.PostAsync(url, new System.Net.Http.StringContent(post, System.Text.Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
            return r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }
    }
    public static string Launch(string id)
    {
        try { return Local("/api/home/open", JsonSerializer.Serialize(new Dictionary<string, object> { ["kind"] = "app", ["id"] = id ?? "" })); }
        catch (Exception ex) { DebugLog.Warn("Web", "launch failed", ex); return "{\"ok\":false,\"error\":\"launch failed\"}"; }
    }
    public static (int, string, byte[]) Icon(string id)
    {
        try
        {
            using (var c = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) })
            {
                var r = c.GetAsync("http://127.0.0.1:" + WebHomeServer.Port + "/api/home/icon?id=" + Uri.EscapeDataString(id ?? "")).GetAwaiter().GetResult();
                var b = r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                return ((int)r.StatusCode, r.Content.Headers.ContentType?.ToString() ?? "image/png", b);
            }
        }
        catch { return (404, "text/plain", new byte[0]); }
    }

}

// Child processes through libc instead of System.Diagnostics.Process. .NET Core 3.1 ends the whole app with
// FailFast (SIGABRT, no exception) when other code in the process reaps one of its children first, and the
// TV's UI libraries do exactly that. pclose() only returns -1 in that case. Fixed commands only, never user input.
static class Shell
{
    [System.Runtime.InteropServices.DllImport("libc.so.6")] static extern IntPtr popen(string command, string type);
    [System.Runtime.InteropServices.DllImport("libc.so.6")] static extern int pclose(IntPtr f);
    [System.Runtime.InteropServices.DllImport("libc.so.6")] static extern UIntPtr fread(byte[] buf, UIntPtr size, UIntPtr n, IntPtr f);

    public static string Run(string cmd, out int rc)
    {
        rc = -1;
        var f = popen(cmd, "re"); // e: the pipe is not inherited by other children
        if (f == IntPtr.Zero) return "";
        var ms = new System.IO.MemoryStream(); var buf = new byte[4096];
        try { while (true) { int n = (int)fread(buf, (UIntPtr)1, (UIntPtr)buf.Length, f); if (n <= 0) break; ms.Write(buf, 0, n); } }
        finally { rc = pclose(f); }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    // start and forget: the shell returns at once, the command runs on by itself
    public static void Spawn(string cmd)
    {
        try { Run("(" + cmd + ") >/dev/null 2>&1 </dev/null &", out _); }
        catch (Exception ex) { DebugLog.Warn("Shell", "spawn failed", ex); }
    }
}
