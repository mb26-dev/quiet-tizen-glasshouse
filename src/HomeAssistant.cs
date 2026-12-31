using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

// Home Assistant link for Quiet Home: weather + up to four values at the top of Home,
// and a row of cards that switch lights/fans/switches. Ideas taken from Lumen
// (github.com/itsjustdeepred/lumen, MIT): service mapping per domain, 10 % steps.
// Talks only to the HA URL in the config file. The token never leaves this file/process.

public sealed class HaValueConfig
{
    [JsonPropertyName("entity")] public string Entity { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; }
    [JsonPropertyName("decimals")] public int Decimals { get; set; } = 1;
}

public sealed class HaCameraConfig
{
    [JsonPropertyName("label")] public string Label { get; set; }
    [JsonPropertyName("tile")] public string Tile { get; set; }    // go2rtc stream for the 2x2 grid
    [JsonPropertyName("full")] public string Full { get; set; }    // go2rtc stream for full screen
    [JsonPropertyName("full2")] public string Full2 { get; set; }  // second lens (optional)
}

public sealed class HaCardConfig
{
    [JsonPropertyName("entity")] public string Entity { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; }
}

public sealed class HaConfig
{
    [JsonPropertyName("url")] public string Url { get; set; } = "http://homeassistant.local:8123";
    [JsonPropertyName("token")] public string Token { get; set; } = "";
    [JsonPropertyName("weather")] public string Weather { get; set; } = "weather.pirateweather";
    [JsonPropertyName("values")] public List<HaValueConfig> Values { get; set; } = new List<HaValueConfig>();
    [JsonPropertyName("cards")] public List<HaCardConfig> Cards { get; set; } = new List<HaCardConfig>();
    [JsonPropertyName("poll_seconds")] public int PollSeconds { get; set; } = 30;
    [JsonPropertyName("glass_home")] public bool GlassHome { get; set; } = true;
    [JsonPropertyName("web_home")] public bool WebHome { get; set; } = false;
    [JsonPropertyName("lan_key")] public string LanKey { get; set; } = "";
    [JsonPropertyName("weather_city")] public string WeatherCity { get; set; } = "Home";
    [JsonPropertyName("cameras")] public List<HaCameraConfig> Cameras { get; set; } = new List<HaCameraConfig>();
    [JsonPropertyName("tvcam_url")] public string TvcamUrl { get; set; } = "";     // optional MJPEG relay serving /mjpeg?s=<stream>&m=tile|full
    [JsonPropertyName("go2rtc_url")] public string Go2rtcUrl { get; set; } = "";   // e.g. http://go2rtc.local:1984, the TV must reach this port
    // Jinja templates rendered by HA (POST /api/template). One line per item, "icon|text".
    [JsonPropertyName("status_template")] public string StatusTemplate { get; set; } = "";
    [JsonPropertyName("saver_template")] public string SaverTemplate { get; set; } = "";
    [JsonPropertyName("dash_template")] public string DashTemplate { get; set; } = "";   // must render one JSON object
    [JsonPropertyName("tv_remote")] public string TvRemote { get; set; } = "";       // HA remote entity of this TV (Samsung Smart TV integration), used by the phone page
    [JsonPropertyName("fuel_history")] public string FuelHistory { get; set; } = "";  // statistic id, 30 daily means for the fuel card sparkline
    [JsonPropertyName("controls")] public List<string> Controls { get; set; } = new List<string>(); // extra entities the dashboard may toggle
    [JsonPropertyName("quick_controls")] public List<string> QuickControls { get; set; } = new List<string>(); // entities for the quick controls overlay
    [JsonPropertyName("doorbell_camera")] public string DoorbellCamera { get; set; } = "";  // HA camera entity shown by a "doorbell" popup without its own camera
}

public sealed class HaEntityState
{
    public string EntityId, State, Name, Unit;
    public double? Temperature;
    public int? Brightness; // 0-255 for lights
    public int? Percentage; // fans
    public bool Dimmable;   // light with a brightness level
    public string DeviceClass;
    public int? Kelvin;
    public string Changed;
    public bool Available => State != null && State != "unavailable" && State != "unknown";
    public bool IsOn => State == "on" || State == "open" || State == "playing";
}

public static class HomeAssistant
{
    public const string ConfigPath = "/opt/usr/home/owner/data/quiet-home-ha.json";

    static readonly object Gate = new object();
    static HttpClient client;
    static HaConfig config;
    static readonly Dictionary<string, HaEntityState> states = new Dictionary<string, HaEntityState>();
    static volatile bool busy;

    /// <summary>Set by the background thread when new data arrived; the UI thread clears it.</summary>
    public static volatile bool Dirty;
    public static volatile string LastError = "";
    public static DateTime LastSuccess = DateTime.MinValue;

    public static HaConfig Config => config;
    public static string City => string.IsNullOrWhiteSpace(config?.WeatherCity) ? "Home" : config.WeatherCity;
    public static bool WebHome => config != null && config.WebHome;
    public static bool GlassHome => config == null || config.GlassHome;
    public static bool Enabled => config != null && !string.IsNullOrEmpty(config.Token) && !string.IsNullOrEmpty(config.Url);

    public static void Load()
    {
        try
        {
            if (!File.Exists(ConfigPath)) { config = null; DebugLog.Info("HA", "no config at " + ConfigPath); return; }
            config = JsonSerializer.Deserialize<HaConfig>(File.ReadAllText(ConfigPath));
            if (config.Values == null) config.Values = new List<HaValueConfig>();
            if (config.Cards == null) config.Cards = new List<HaCardConfig>();
            if (config.Values.Count > 5) config.Values = config.Values.GetRange(0, 5);   // native home shows 4, screensaver 5
            if (config.Cards.Count > 5) config.Cards = config.Cards.GetRange(0, 5);
            if (config.PollSeconds < 10) config.PollSeconds = 10;
            client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            client.DefaultRequestHeaders.Add("Authorization", "Bearer " + config.Token);
            DebugLog.Info("HA", "config loaded: " + config.Values.Count + " values, " + config.Cards.Count + " cards");
        }
        catch (Exception ex) { config = null; DebugLog.Warn("HA", "config load failed", ex); }
    }

    public static HaEntityState Get(string entityId)
    {
        if (string.IsNullOrEmpty(entityId)) return null;
        lock (Gate) { return states.TryGetValue(entityId, out var s) ? s : null; }
    }

    static IEnumerable<string> WantedEntities()
    {
        if (!string.IsNullOrEmpty(config.Weather)) yield return config.Weather;
        foreach (var v in config.Values) if (!string.IsNullOrEmpty(v.Entity)) yield return v.Entity;
        foreach (var c in config.Cards) if (!string.IsNullOrEmpty(c.Entity)) yield return c.Entity;
        foreach (var q in config.QuickControls) if (!string.IsNullOrEmpty(q)) yield return q.Split('|')[0].Trim();
    }

    /// <summary>Fetch all configured entities in the background (never blocks the UI thread).</summary>
    public static void RefreshAsync()
    {
        if (!Enabled || busy) return;
        busy = true;
        Task.Run(async () =>
        {
            try
            {
                var fresh = new Dictionary<string, HaEntityState>();
                foreach (var id in WantedEntities())
                {
                    if (fresh.ContainsKey(id)) continue;
                    var s = await FetchState(id).ConfigureAwait(false);
                    if (s != null) fresh[id] = s;
                }
                lock (Gate) { foreach (var kv in fresh) states[kv.Key] = kv.Value; }
                LastSuccess = DateTime.Now;
                LastError = "";
                Dirty = true;
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name;
                DebugLog.Warn("HA", "refresh failed: " + ex.Message);
                Dirty = true;
            }
            finally { busy = false; }
        });
    }

    public static Task<HaEntityState> FetchStateAsync(string id) => Enabled ? FetchState(id) : Task.FromResult<HaEntityState>(null);
    /// <summary>All person entities with a tracker (for "everyone is away"); one full state list, so call it rarely.</summary>
    public static async Task<List<string>> PersonIdsAsync()
    {
        if (!Enabled) return null;
        using (var resp = await client.GetAsync(config.Url.TrimEnd('/') + "/api/states").ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            using (var st = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var doc = await JsonDocument.ParseAsync(st).ConfigureAwait(false))
            {
                var l = new List<string>();
                foreach (var e in doc.RootElement.EnumerateArray())
                    // only people with at least one tracker (service accounts such as Alexa have none and stay "unknown")
                    if (e.TryGetProperty("entity_id", out var id) && id.GetString() is string s && s.StartsWith("person.")
                        && e.TryGetProperty("attributes", out var at) && at.TryGetProperty("device_trackers", out var dt)
                        && dt.ValueKind == JsonValueKind.Array && dt.GetArrayLength() > 0) l.Add(s);
                return l;
            }
        }
    }

    static async Task<HaEntityState> FetchState(string id)
    {
        using (var resp = await client.GetAsync(config.Url.TrimEnd('/') + "/api/states/" + id).ConfigureAwait(false))
        {
            if ((int)resp.StatusCode == 404) return new HaEntityState { EntityId = id, State = "unavailable", Name = id };
            resp.EnsureSuccessStatusCode();
            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using (var doc = JsonDocument.Parse(body))
            {
                var root = doc.RootElement;
                var s = new HaEntityState { EntityId = id, State = root.GetProperty("state").GetString(), Name = id };
                if (root.TryGetProperty("last_changed", out var lc) && lc.ValueKind == JsonValueKind.String) s.Changed = lc.GetString();
                if (root.TryGetProperty("attributes", out var a))
                {
                    if (a.TryGetProperty("friendly_name", out var fn) && fn.ValueKind == JsonValueKind.String) s.Name = fn.GetString();
                    if (a.TryGetProperty("unit_of_measurement", out var u) && u.ValueKind == JsonValueKind.String) s.Unit = u.GetString();
                    if (a.TryGetProperty("temperature", out var t) && t.ValueKind == JsonValueKind.Number) s.Temperature = t.GetDouble();
                    if (a.TryGetProperty("temperature_unit", out var tu) && tu.ValueKind == JsonValueKind.String) s.Unit = tu.GetString();
                    if (a.TryGetProperty("brightness", out var b) && b.ValueKind == JsonValueKind.Number) s.Brightness = b.GetInt32();
                    if (a.TryGetProperty("percentage", out var p) && p.ValueKind == JsonValueKind.Number) s.Percentage = p.GetInt32();
                    if (a.TryGetProperty("device_class", out var dc) && dc.ValueKind == JsonValueKind.String) s.DeviceClass = dc.GetString();
                    if (a.TryGetProperty("color_temp_kelvin", out var ck) && ck.ValueKind == JsonValueKind.Number) s.Kelvin = (int)Math.Round(ck.GetDouble());
                    if (a.TryGetProperty("supported_color_modes", out var cm) && cm.ValueKind == JsonValueKind.Array)
                        foreach (var m in cm.EnumerateArray()) if (m.ValueKind == JsonValueKind.String && m.GetString() != "onoff") s.Dimmable = true;
                }
                return s;
            }
        }
    }

    /// <summary>op = toggle | up | down. Runs in the background, refreshes afterwards.</summary>
    public static void Act(string entityId, string op)
    {
        if (!Enabled || string.IsNullOrEmpty(entityId)) return;
        string domain = entityId.Split('.')[0];
        string service = null;
        var data = new Dictionary<string, object> { ["entity_id"] = entityId };
        bool up = op == "up";
        if (op == "toggle")
        {
            if (domain == "scene" || domain == "script") service = "turn_on";
            else if (domain == "light" || domain == "switch" || domain == "fan" || domain == "input_boolean" || domain == "cover") service = "toggle";
        }
        else if (domain == "light") { service = "turn_on"; data["brightness_step_pct"] = up ? 10 : -10; }
        else if (domain == "fan") { service = up ? "increase_speed" : "decrease_speed"; data["percentage_step"] = 10; }
        if (service == null) return;

        // optimistic UI for toggles
        if (op == "toggle" && domain != "scene" && domain != "script")
        {
            lock (Gate)
            {
                if (states.TryGetValue(entityId, out var s) && s.Available) s.State = s.IsOn ? "off" : "on";
            }
            Dirty = true;
        }

        string url = config.Url.TrimEnd('/') + "/api/services/" + domain + "/" + service;
        string json = JsonSerializer.Serialize(data);
        Task.Run(async () =>
        {
            try
            {
                using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
                using (var resp = await client.PostAsync(url, content).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) DebugLog.Warn("HA", "service " + domain + "." + service + " -> " + (int)resp.StatusCode);
                }
                await Task.Delay(700).ConfigureAwait(false);
                var fresh = await FetchState(entityId).ConfigureAwait(false);
                if (fresh != null) { lock (Gate) states[entityId] = fresh; }
                Dirty = true;
            }
            catch (Exception ex) { DebugLog.Warn("HA", "service call failed: " + ex.Message); Dirty = true; }
        });
    }

    /// <summary>Calls one service and waits for Home Assistant's answer (for Glasshouse's HA row).</summary>
    public static async Task<bool> CallServiceAsync(string domain, string service, Dictionary<string, object> data)
    {
        if (!Enabled) return false;
        string url = config.Url.TrimEnd('/') + "/api/services/" + domain + "/" + service;
        using (var content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json"))
        using (var resp = await client.PostAsync(url, content).ConfigureAwait(false))
        {
            if (!resp.IsSuccessStatusCode) DebugLog.Warn("HA", "service " + domain + "." + service + " -> " + (int)resp.StatusCode);
            return resp.IsSuccessStatusCode;
        }
    }

/// <summary>Fires an event on Home Assistant's bus (POST /api/events/&lt;type&gt;).</summary>
    public static async Task<bool> FireEventAsync(string type, Dictionary<string, object> data)
    {
        if (!Enabled) return false;
        using (var content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json"))
        using (var resp = await client.PostAsync(config.Url.TrimEnd('/') + "/api/events/" + type, content).ConfigureAwait(false))
            return resp.IsSuccessStatusCode;
    }

    /// <summary>Current still image of a camera entity (camera_proxy), or null.</summary>
    public static async Task<byte[]> CameraImageAsync(string entityId)
    {
        if (!Enabled || string.IsNullOrEmpty(entityId) || !entityId.StartsWith("camera.")) return null;
        using (var resp = await client.GetAsync(config.Url.TrimEnd('/') + "/api/camera_proxy/" + entityId).ConfigureAwait(false))
            return resp.IsSuccessStatusCode ? await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false) : null;
    }

        /// <summary>Renders a Jinja template in Home Assistant (POST /api/template).</summary>
    public static async Task<string> RenderTemplateAsync(string template)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(template)) return "";
        string url = config.Url.TrimEnd('/') + "/api/template";
        var body = JsonSerializer.Serialize(new Dictionary<string, object> { ["template"] = template });
        using (var content = new StringContent(body, Encoding.UTF8, "application/json"))
        using (var resp = await client.PostAsync(url, content).ConfigureAwait(false))
        {
            if (!resp.IsSuccessStatusCode) { DebugLog.Warn("HA", "template -> " + (int)resp.StatusCode); return null; }
            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Fetches a public file from HA's www folder (/local/...), e.g. the dashboard icons.</summary>
    public static async Task<(byte[] data, string type)> GetLocalFileAsync(string path)
    {
        if (!Enabled) return (null, null);
        using (var resp = await client.GetAsync(config.Url.TrimEnd('/') + path).ConfigureAwait(false))
        {
            if (!resp.IsSuccessStatusCode) return (null, null);
            var data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return (data, resp.Content.Headers.ContentType?.MediaType ?? "application/octet-stream");
        }
    }

    /// <summary>Reads one entity now and keeps it in the cache.</summary>
    public static async Task<HaEntityState> RefreshOneAsync(string id)
    {
        if (!Enabled || string.IsNullOrEmpty(id)) return null;
        var fresh = await FetchState(id).ConfigureAwait(false);
        if (fresh != null) { lock (Gate) states[id] = fresh; Dirty = true; }
        return fresh;
    }

    public static string FormatValue(HaValueConfig v)
    {
        var s = Get(v.Entity);
        if (s == null) return "–";
        if (!s.Available) return "n/a";
        if (double.TryParse(s.State, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            string num = Math.Round(d, Math.Max(0, Math.Min(3, v.Decimals))).ToString("F" + Math.Max(0, Math.Min(3, v.Decimals)), CultureInfo.InvariantCulture);
            return string.IsNullOrEmpty(s.Unit) ? num : num + (s.Unit.StartsWith("°") || s.Unit == "%" ? "" : " ") + s.Unit;
        }
        return Pretty(s.State);
    }

    public static string Pretty(string state)
    {
        if (string.IsNullOrEmpty(state)) return "";
        state = state.Replace('_', ' ').Replace('-', ' ');
        return char.ToUpperInvariant(state[0]) + state.Substring(1);
    }

    /// <summary>HA weather condition -> short English text + simple glyph.</summary>
    public static string WeatherText(string condition)
    {
        switch (condition)
        {
            case "clear-night": return "Clear night";
            case "cloudy": return "Cloudy";
            case "fog": return "Fog";
            case "hail": return "Hail";
            case "lightning": return "Thunder";
            case "lightning-rainy": return "Thunderstorm";
            case "partlycloudy": return "Partly cloudy";
            case "pouring": return "Heavy rain";
            case "rainy": return "Rain";
            case "snowy": return "Snow";
            case "snowy-rainy": return "Sleet";
            case "sunny": return "Sunny";
            case "windy": case "windy-variant": return "Windy";
            case "exceptional": return "Warning";
            default: return Pretty(condition);
        }
    }

    public static string WeatherGlyph(string condition)
    {
        switch (condition)
        {
            case "sunny": return "☀";
            case "clear-night": return "☾";
            case "partlycloudy": return "⛅";
            case "cloudy": case "fog": return "☁";
            case "rainy": case "pouring": return "☂";
            case "lightning": case "lightning-rainy": return "⚡";
            case "snowy": case "snowy-rainy": case "hail": return "❄";
            case "windy": case "windy-variant": return "≋";
            default: return "•";
        }
    }
}
