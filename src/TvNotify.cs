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
            if (p != null) { Pending = null; try { Show(p); } catch (Exception ex) { DebugLog.Warn("Notify", "show failed", ex); } }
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
