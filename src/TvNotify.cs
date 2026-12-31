using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

// Notifications over whatever is on screen (Fire TV on HDMI etc.), like Samsung's own source banner:
// a separate small window of type "Notification", so tv-viewer stays the foreground app and its
// picture keeps running. Quiet Home may be in the background; the pump timer is never stopped.
// The HTTP thread only drops the JSON into Pending; everything else runs on the UI thread.
public sealed class TvNotify
{
    public static volatile string Pending;
    // phone page / Home Assistant side of the interactive popups
    public static volatile string QuestionJson;   // open question for the phone page, null when none
    public static volatile string WebAnswer;      // answer given on the phone page, picked up by the pump
    public static volatile bool PanelOpen;
    public static Action<bool> ModalChanged;           // Home blocks the page's keys while a popup has the remote
    static Tizen.NUI.Timer modalOff;
    void Modal(bool on)
    {
        try { modalOff?.Stop(); } catch { }
        if (on) { ModalChanged?.Invoke(true); return; }
        // release a moment later, so the key-up of OK/Back does not reach the page either
        modalOff = new Tizen.NUI.Timer(500);
        modalOff.Tick += (s, e) => { if (qwin == null && pwin == null) ModalChanged?.Invoke(false); return false; };
        modalOff.Start();
    }

    Window qwin, pwin, dwin;
    Tizen.NUI.Timer qTimer, pIdle, dTimer, dFrame;
    string qId = ""; List<(string id, string title)> qActions = new List<(string, string)>(); int qSel; List<View> qButtons = new List<View>();
    List<string> pIds = new List<string>(); List<(View row, TextLabel val)> pRows = new List<(View, TextLabel)>(); int pSel;
    volatile string dFile; volatile bool dRun; int dShown;

    Window win;
    Tizen.NUI.Timer pump, hideTimer;
    readonly int screenW, screenH;

    public TvNotify(int screenW, int screenH) { this.screenW = screenW; this.screenH = screenH; }

    public void Start()
    {
        pump = new Tizen.NUI.Timer(250);
        pump.Tick += (s, e) =>
        {
            var p = Pending;
            if (p != null) { Pending = null; try { Dispatch(p); } catch (Exception ex) { DebugLog.Warn("Notify", "show failed", ex); } }
            if (panelDirty && pwin != null) { panelDirty = false; PaintPanel(); }
            var wa = WebAnswer;
            if (wa != null) { WebAnswer = null; if (qwin != null) Answer(wa, "phone"); }
            return true;
        };
        pump.Start();
    }

    static string Str(JsonElement r, string k, string d = "") =>
        r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : d;

    void Show(string json)
    {
        string title = "", message = "", color = ""; int seconds = 15;
        using (var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json))
        {
            var r = doc.RootElement;
            title = Str(r, "title", "Home Assistant");
            message = Str(r, "message");
            color = Str(r, "color");
            foreach (var k in new[] { "timeout", "duration" })
                if (r.TryGetProperty(k, out var t))
                {
                    if (t.ValueKind == JsonValueKind.Number) seconds = (int)Math.Round(t.GetDouble());
                    else if (t.ValueKind == JsonValueKind.String && double.TryParse(t.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) seconds = (int)Math.Round(d);
                }
            seconds = Math.Max(3, Math.Min(120, seconds));
        }
        Hide();

        int w = 760, h = 200, margin = 60;
        var rect = new Rectangle(screenW - w - margin, screenH - h - margin, w, h);
        win = new Window("qh-notify", rect, true);
        string typeInfo = SetType(win);
        try { win.SetAcceptFocus(false); } catch { }
        win.BackgroundColor = Color.Transparent;

        var card = new View
        {
            Size2D = new Size2D(w, h), Position2D = new Position2D(0, 0),
            BackgroundColor = new Color(0.06f, 0.08f, 0.12f, 0.92f), CornerRadius = 34
        };
        var accent = Accent(color);
        if (accent != null)
            card.Add(new View { Size2D = new Size2D(10, h - 60), Position2D = new Position2D(18, 30), BackgroundColor = accent, CornerRadius = 5 });
        card.Add(new TextLabel
        {
            Text = title, TextColor = Color.White, PointSize = 28, Position2D = new Position2D(44, 38),
            Size2D = new Size2D(w - 88, 60), Ellipsis = true
        });
        if (!string.IsNullOrEmpty(message))
            card.Add(new TextLabel
            {
                Text = message, TextColor = new Color(1, 1, 1, 0.72f), PointSize = 20, Position2D = new Position2D(44, 108),
                Size2D = new Size2D(w - 88, 60), Ellipsis = true
            });
        win.Add(card);
        win.Show();
        try { win.Raise(); } catch { }
        DebugLog.Info("Notify", "shown '" + title + "' " + typeInfo);

        hideTimer = new Tizen.NUI.Timer((uint)(seconds * 1000));
        hideTimer.Tick += (s, e) => { Hide(); return false; };
        hideTimer.Start();
    }

    void Dispatch(string json)
    {
        string type = "", title = "", message = "", camera = "";
        bool hasActions = false;
        using (var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json))
        {
            type = Str(doc.RootElement, "type").ToLowerInvariant();
            hasActions = doc.RootElement.TryGetProperty("actions", out var ac) && ac.ValueKind == JsonValueKind.Array && ac.GetArrayLength() > 0;
            title = Str(doc.RootElement, "title"); message = Str(doc.RootElement, "message"); camera = Str(doc.RootElement, "camera");
        }
        // history for the phone page (the quick controls panel is not a message)
        if (type != "panel")
            WebAdmin.AddHistory(type == "doorbell" || type == "camera" ? "camera" : type == "question" || hasActions ? "question" : "notify",
                title, message != "" ? message : camera);
        if (type == "doorbell" || type == "camera") ShowDoorbell(json);
        else if (type == "question" || hasActions) ShowQuestion(json);
        else if (type == "panel") ShowPanel();
        else Show(json);
    }

    static int Secs(JsonElement r, int def, int min, int max)
    {
        foreach (var k in new[] { "timeout", "duration" })
            if (r.TryGetProperty(k, out var t))
            {
                if (t.ValueKind == JsonValueKind.Number) return Math.Max(min, Math.Min(max, (int)Math.Round(t.GetDouble())));
                if (t.ValueKind == JsonValueKind.String && double.TryParse(t.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) return Math.Max(min, Math.Min(max, (int)Math.Round(d)));
            }
        return def;
    }

    Window Popup(string name, Rectangle rect, bool focus)
    {
        var w = new Window(name, rect, true);
        string info = SetType(w);
        try { w.SetAcceptFocus(focus); } catch { }
        w.BackgroundColor = Color.Transparent;
        DebugLog.Info("Notify", name + " " + info);
        return w;
    }

    static readonly Color Gold = new Color(0.91f, 0.75f, 0.29f, 1);
    static readonly Color CardBg = new Color(0.06f, 0.07f, 0.09f, 0.94f);

    // ------------------------------------------------------------ doorbell / camera popup
    void ShowDoorbell(string json)
    {
        string title, message, camera; int seconds;
        using (var doc = JsonDocument.Parse(json))
        {
            var r = doc.RootElement;
            title = Str(r, "title", "Doorbell"); message = Str(r, "message", "Someone is at the door");
            camera = Str(r, "camera", HomeAssistant.Config?.DoorbellCamera ?? "");
            seconds = Secs(r, 30, 5, 180);
        }
        HideDoorbell();
        int w = 1024, h = 676, margin = 56;
        dwin = Popup("qh-doorbell", new Rectangle(screenW - w - margin, margin, w, h), false);
        var card = new View { Size2D = new Size2D(w, h), BackgroundColor = CardBg, CornerRadius = 30 };
        card.Add(new View { Size2D = new Size2D(10, 52), Position2D = new Position2D(26, 26), BackgroundColor = Gold, CornerRadius = 5 });
        card.Add(new TextLabel { Text = title, TextColor = Color.White, PointSize = 26, Position2D = new Position2D(52, 22), Size2D = new Size2D(520, 60), Ellipsis = true });
        card.Add(new TextLabel { Text = message, TextColor = new Color(1, 1, 1, 0.65f), PointSize = 18, Position2D = new Position2D(560, 32), Size2D = new Size2D(w - 600, 48), HorizontalAlignment = HorizontalAlignment.End, Ellipsis = true });
        var img = new ImageView { Position2D = new Position2D(26, 100), Size2D = new Size2D(w - 52, h - 126), CornerRadius = 18, BackgroundColor = new Color(0, 0, 0, 1) };
        var waiting = new TextLabel { Text = "Loading camera…", TextColor = new Color(1, 1, 1, 0.5f), PointSize = 18, Position2D = new Position2D(26, 100 + (h - 126) / 2 - 20), Size2D = new Size2D(w - 52, 40), HorizontalAlignment = HorizontalAlignment.Center };
        card.Add(img); card.Add(waiting);
        dwin.Add(card); dwin.Show(); try { dwin.Raise(); } catch { }
        DebugLog.Info("Notify", "doorbell popup, camera " + camera);

        // frames are fetched off the UI thread into alternating files (NUI caches by URL)
        dRun = true; dFile = null; dShown = 0;
        string cam = camera;
        if (!string.IsNullOrEmpty(cam))
            System.Threading.Tasks.Task.Run(async () =>
            {
                int n = 0;
                while (dRun)
                {
                    try
                    {
                        var b = cam.StartsWith("camera.") ? await HomeAssistant.CameraImageAsync(cam).ConfigureAwait(false) : await HaCams.FrameAsync(cam).ConfigureAwait(false);
                        if (b != null && b.Length > 0)
                        {
                            string f = "/tmp/qh-door-" + (n++) + ".jpg";
                            System.IO.File.WriteAllBytes(f, b); dFile = f;
                            try { System.IO.File.Delete("/tmp/qh-door-" + (n - 4) + ".jpg"); } catch { }
                        }
                    }
                    catch (Exception ex) { DebugLog.Info("Notify", "doorbell frame: " + ex.Message); }
                    await System.Threading.Tasks.Task.Delay(900).ConfigureAwait(false);
                }
            });
        else waiting.Text = "No camera configured";
        dFrame = new Tizen.NUI.Timer(300);
        dFrame.Tick += (s, e) =>
        {
            var f = dFile;
            if (f != null && dwin != null) { dFile = null; img.ResourceUrl = f; if (dShown++ == 0) waiting.Text = ""; }
            return dwin != null;
        };
        dFrame.Start();
        dTimer = new Tizen.NUI.Timer((uint)(seconds * 1000));
        dTimer.Tick += (s, e) => { HideDoorbell(); return false; };
        dTimer.Start();
    }

    public void HideDoorbell()
    {
        dRun = false;
        try { dTimer?.Stop(); dFrame?.Stop(); } catch { }
        if (dwin == null) return;
        try { dwin.Hide(); dwin.Dispose(); } catch { }
        dwin = null;
    }

    // ------------------------------------------------------------ question with answer buttons
    void ShowQuestion(string json)
    {
        string title, message, color; int seconds;
        var actions = new List<(string, string)>();
        using (var doc = JsonDocument.Parse(json))
        {
            var r = doc.RootElement;
            title = Str(r, "title", "Home Assistant"); message = Str(r, "message"); color = Str(r, "color");
            qId = Str(r, "id", "question");
            seconds = Secs(r, 60, 10, 600);
            if (r.TryGetProperty("actions", out var ac) && ac.ValueKind == JsonValueKind.Array)
                foreach (var x in ac.EnumerateArray())
                {
                    if (x.ValueKind == JsonValueKind.String) actions.Add((x.GetString(), x.GetString()));
                    else if (x.ValueKind == JsonValueKind.Object) actions.Add((Str(x, "id", Str(x, "action", Str(x, "title"))), Str(x, "title", Str(x, "id"))));
                    if (actions.Count == 3) break;
                }
        }
        if (actions.Count == 0) { actions.Add(("yes", "Yes")); actions.Add(("no", "No")); }
        HideQuestion();
        qActions = actions; qSel = 0;
        int w = 900, h = 330, margin = 60;
        qwin = Popup("qh-question", new Rectangle(screenW - w - margin, screenH - h - margin, w, h), true);
        var card = new View { Size2D = new Size2D(w, h), BackgroundColor = CardBg, CornerRadius = 34 };
        card.Add(new View { Size2D = new Size2D(10, 120), Position2D = new Position2D(18, 34), BackgroundColor = Accent(color) ?? Gold, CornerRadius = 5 });
        card.Add(new TextLabel { Text = title, TextColor = Color.White, PointSize = 28, Position2D = new Position2D(48, 32), Size2D = new Size2D(w - 96, 60), Ellipsis = true });
        if (!string.IsNullOrEmpty(message))
            card.Add(new TextLabel { Text = message, TextColor = new Color(1, 1, 1, 0.72f), PointSize = 20, Position2D = new Position2D(48, 100), Size2D = new Size2D(w - 96, 70), MultiLine = true, Ellipsis = true });
        qButtons.Clear();
        int bw = (w - 96 - (actions.Count - 1) * 20) / actions.Count;
        for (int i = 0; i < actions.Count; i++)
        {
            var b = new View { Size2D = new Size2D(bw, 84), Position2D = new Position2D(48 + i * (bw + 20), h - 124), CornerRadius = 42 };
            b.Add(new TextLabel { Text = actions[i].Item2, PointSize = 22, Size2D = new Size2D(bw, 84), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            card.Add(b); qButtons.Add(b);
        }
        PaintQuestion();
        qwin.Add(card);
        qwin.KeyEvent += (s, e) =>
        {
            if (e.Key.State != Key.StateType.Down) return;
            string k = e.Key.KeyPressedName;
            DebugLog.Info("Notify", "question key " + k);
            if (k == "Left") { qSel = Math.Max(0, qSel - 1); PaintQuestion(); }
            else if (k == "Right") { qSel = Math.Min(qActions.Count - 1, qSel + 1); PaintQuestion(); }
            else if (k == "Return" || k == "KP_Enter" || k == "Select") Answer(qActions[qSel].Item1, "remote");
            else if (k == "XF86Back" || k == "Escape") Answer("dismissed", "remote");
        };
        qwin.Show(); try { qwin.Raise(); } catch { }
        Modal(true);
        QuestionJson = JsonSerializer.Serialize(new Dictionary<string, object> { ["id"] = qId, ["title"] = title, ["message"] = message, ["actions"] = actions.Select(x => new Dictionary<string, object> { ["id"] = x.Item1, ["title"] = x.Item2 }).ToList() });
        DebugLog.Info("Notify", "question '" + qId + "' shown");
        qTimer = new Tizen.NUI.Timer((uint)(seconds * 1000));
        qTimer.Tick += (s, e) => { Answer("timeout", "timeout"); return false; };
        qTimer.Start();
    }

    void PaintQuestion()
    {
        for (int i = 0; i < qButtons.Count; i++)
        {
            bool on = i == qSel;
            qButtons[i].BackgroundColor = on ? Gold : new Color(1, 1, 1, 0.10f);
            if (qButtons[i].ChildCount > 0 && qButtons[i].GetChildAt(0) is TextLabel t) t.TextColor = on ? new Color(0.08f, 0.07f, 0.05f, 1) : Color.White;
        }
    }

    void Answer(string action, string via)
    {
        string id = qId, title = "";
        foreach (var a in qActions) if (a.Item1 == action) title = a.Item2;
        HideQuestion();
        DebugLog.Info("Notify", "question '" + id + "' -> " + action + " (" + via + ")");
        var data = new Dictionary<string, object> { ["id"] = id, ["action"] = action, ["title"] = title, ["via"] = via };
        System.Threading.Tasks.Task.Run(async () => { try { await HomeAssistant.FireEventAsync("quiet_home_answer", data).ConfigureAwait(false); } catch (Exception ex) { DebugLog.Warn("Notify", "answer event failed", ex); } });
        WebAdmin.LastAnswer = id + " → " + (title != "" ? title : action) + " · " + DateTime.Now.ToString("HH:mm");
        WebAdmin.AddHistory("answer", id, (title != "" ? title : action) + " · " + (via == "web" ? "phone" : via));
    }

    public void HideQuestion()
    {
        QuestionJson = null;
        try { qTimer?.Stop(); } catch { }
        if (qwin == null) return;
        try { qwin.Hide(); qwin.Dispose(); } catch { }
        qwin = null;
        Modal(false);
    }

    // ------------------------------------------------------------ quick controls overlay
    static string Domain(string id) => id.Contains(".") ? id.Substring(0, id.IndexOf('.')) : "";

    void ShowPanel()
    {
        var cfg = HomeAssistant.Config;
        // entries are "entity" or "entity|Label"
        var raw = (cfg?.QuickControls ?? new List<string>()).Where(x => !string.IsNullOrEmpty(x)).Take(8).ToList();
        var ids = raw.Select(x => x.Split('|')[0].Trim()).ToList();
        var labels = raw.Select(x => x.Contains("|") ? x.Substring(x.IndexOf('|') + 1).Trim() : null).ToList();
        HidePanel();
        if (ids.Count == 0) { Show("{\"title\":\"Quick controls\",\"message\":\"Add entities under quick_controls in the config\",\"timeout\":6}"); return; }
        pIds = ids; pSel = 0; pRows.Clear();
        int rowH = 84, w = 620, h = 110 + ids.Count * rowH + 30;
        pwin = Popup("qh-panel", new Rectangle(screenW - w - 60, Math.Max(40, (screenH - h) / 2), w, h), true);
        var card = new View { Size2D = new Size2D(w, h), BackgroundColor = CardBg, CornerRadius = 30 };
        card.Add(new TextLabel { Text = "Quick controls", TextColor = Gold, PointSize = 24, Position2D = new Position2D(40, 30), Size2D = new Size2D(w - 80, 56) });
        for (int i = 0; i < ids.Count; i++)
        {
            var st = HomeAssistant.Get(ids[i]);
            var row = new View { Size2D = new Size2D(w - 48, rowH - 10), Position2D = new Position2D(24, 104 + i * rowH), CornerRadius = 20 };
            row.Add(new TextLabel { Text = labels[i] ?? st?.Name ?? ids[i], PointSize = 20, TextColor = Color.White, Position2D = new Position2D(24, 0), Size2D = new Size2D(w - 260, rowH - 10), VerticalAlignment = VerticalAlignment.Center, Ellipsis = true });
            var val = new TextLabel { PointSize = 18, Position2D = new Position2D(w - 240, 0), Size2D = new Size2D(170, rowH - 10), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.End };
            row.Add(val); card.Add(row); pRows.Add((row, val));
        }
        PaintPanel();
        pwin.Add(card);
        pwin.KeyEvent += (s, e) =>
        {
            if (e.Key.State != Key.StateType.Down) return;
            RestartIdle();
            string k = e.Key.KeyPressedName;
            DebugLog.Info("Notify", "panel key " + k);
            if (k == "Up") { pSel = Math.Max(0, pSel - 1); PaintPanel(); }
            else if (k == "Down") { pSel = Math.Min(pIds.Count - 1, pSel + 1); PaintPanel(); }
            else if (k == "Return" || k == "KP_Enter" || k == "Select") ToggleRow(pSel);
            else if (k == "XF86Back" || k == "Escape") HidePanel();
        };
        pwin.Show(); try { pwin.Raise(); } catch { }
        Modal(true);
        PanelOpen = true;
        RestartIdle();
        DebugLog.Info("Notify", "quick controls shown (" + ids.Count + ")");
    }

    void RestartIdle()
    {
        try { pIdle?.Stop(); } catch { }
        pIdle = new Tizen.NUI.Timer(20000);
        pIdle.Tick += (s, e) => { HidePanel(); return false; };
        pIdle.Start();
    }

    void PaintPanel()
    {
        for (int i = 0; i < pRows.Count; i++)
        {
            var st = HomeAssistant.Get(pIds[i]);
            string d = Domain(pIds[i]);
            bool on = st != null && (st.IsOn || (d == "climate" && st.State != "off" && st.Available));
            string txt = st == null || !st.Available ? "Offline" : d == "climate" ? (st.State == "off" ? "Off" : HomeAssistant.Pretty(st.State) + (st.Temperature.HasValue ? " · " + st.Temperature.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "°" : ""))
                : d == "scene" || d == "script" ? "Run" : on ? (st.Brightness.HasValue ? "On · " + Math.Round(st.Brightness.Value / 2.55) + " %" : "On") : "Off";
            pRows[i].val.Text = txt;
            pRows[i].val.TextColor = on ? Gold : new Color(1, 1, 1, 0.55f);
            pRows[i].row.BackgroundColor = i == pSel ? new Color(1, 1, 1, 0.12f) : Color.Transparent;
        }
    }

    void ToggleRow(int i)
    {
        if (i < 0 || i >= pIds.Count) return;
        string id = pIds[i], d = Domain(id);
        string svcDomain = d, svc = "toggle";
        if (d == "scene" || d == "script") svc = "turn_on";
        else if (d == "lock") { pRows[i].val.Text = "Use the app"; return; }
        else if (d != "light" && d != "switch" && d != "fan" && d != "input_boolean" && d != "climate" && d != "cover" && d != "media_player") { svcDomain = "homeassistant"; }
        var cur = HomeAssistant.Get(id);
        if (cur == null || !cur.Available) { pRows[i].val.Text = "Offline"; DebugLog.Info("Notify", "quick " + id + " is offline"); return; }
        pRows[i].val.Text = "…";
        System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                bool ok = await HomeAssistant.CallServiceAsync(svcDomain, svc, new Dictionary<string, object> { ["entity_id"] = id }).ConfigureAwait(false);
                DebugLog.Info("Notify", "quick " + svcDomain + "." + svc + " " + id + " -> " + ok);
                await System.Threading.Tasks.Task.Delay(700).ConfigureAwait(false);
                await HomeAssistant.RefreshOneAsync(id).ConfigureAwait(false);
            }
            catch (Exception ex) { DebugLog.Warn("Notify", "quick toggle " + id + " failed", ex); }
            panelDirty = true;
        });
    }
    volatile bool panelDirty;

    public void HidePanel()
    {
        PanelOpen = false;
        try { pIdle?.Stop(); } catch { }
        if (pwin == null) return;
        try { pwin.Hide(); pwin.Dispose(); } catch { }
        pwin = null;
        Modal(false);
    }

    // The colour names script.tv_popup already uses (Fire TV popups), as an accent bar.
    static Color Accent(string name)
    {
        switch ((name ?? "").ToLowerInvariant())
        {
            case "red": return new Color(0.94f, 0.33f, 0.31f, 1);
            case "amber": return new Color(1.00f, 0.72f, 0.20f, 1);
            case "teal": return new Color(0.16f, 0.78f, 0.69f, 1);
            case "green": return new Color(0.30f, 0.80f, 0.45f, 1);
            case "cyan": return new Color(0.25f, 0.80f, 0.95f, 1);
            case "indigo": return new Color(0.47f, 0.53f, 0.98f, 1);
            case "pink": return new Color(0.96f, 0.45f, 0.70f, 1);
            case "grey": return new Color(0.62f, 0.65f, 0.70f, 1);
            default: return null;
        }
    }

    // Window.Type / SetNotificationLevel differ between NUI versions: set them by name, report what worked.
    static string SetType(Window w)
    {
        var info = new List<string>();
        try
        {
            var tp = typeof(Window).GetProperty("Type");
            if (tp != null && tp.CanWrite)
            {
                var et = tp.PropertyType;
                if (Enum.GetNames(et).Contains("Notification")) { tp.SetValue(w, Enum.Parse(et, "Notification")); info.Add("type=Notification"); }
                else info.Add("type names: " + string.Join("/", Enum.GetNames(et)));
            }
            else info.Add("no Type property");
        }
        catch (Exception ex) { info.Add("type failed: " + (ex.InnerException ?? ex).Message); }
        try
        {
            var m = typeof(Window).GetMethods().FirstOrDefault(x => x.Name == "SetNotificationLevel" && x.GetParameters().Length == 1);
            if (m != null)
            {
                var lt = m.GetParameters()[0].ParameterType;
                var names = Enum.GetNames(lt);
                string lvl = names.Contains("Top") ? "Top" : names.Contains("High") ? "High" : names.Last();
                var ok = m.Invoke(w, new[] { Enum.Parse(lt, lvl) });
                info.Add("level " + lvl + "=" + ok);
            }
            else info.Add("no SetNotificationLevel");
        }
        catch (Exception ex) { info.Add("level failed: " + (ex.InnerException ?? ex).Message); }
        return string.Join(", ", info);
    }

    public void Hide()
    {
        try { hideTimer?.Stop(); } catch { }
        if (win == null) return;
        try { win.Hide(); win.Dispose(); } catch (Exception ex) { DebugLog.Warn("Notify", "hide failed", ex); }
        win = null;
    }
}
