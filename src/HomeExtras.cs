using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

// UI pieces for the Lumen-inspired additions. Kept out of Home.cs so the main file stays readable.
//  - DimShade: full-screen dark overlay after N minutes without a key press
//  - Wallpaper: time-of-day background (dark mode)
//  - AudioPicker: modal list of sound outputs
public static class TimeOfDay
{
    // Lumen's slots: morning 6-10, afternoon 11-16, evening 17-20, night otherwise
    public static string Slot(DateTime t)
    {
        int h = t.Hour;
        return h >= 6 && h < 11 ? "morning" : h >= 11 && h < 17 ? "afternoon" : h >= 17 && h < 21 ? "evening" : "night";
    }
}

public sealed class AudioPicker
{
    public View Overlay;
    readonly List<AudioChoice> choices;
    readonly TextLabel[] rows;
    readonly View[] rowViews;
    int sel;
    readonly Color ink, accent;
    readonly TextLabel status;
    public bool Busy;

    public AudioPicker(int screenW, int screenH, Func<int, int> sx, Func<int, int> sy, Func<float, float> sf,
                       bool dark, Color ink, Color muted, Color accent)
    {
        this.ink = ink; this.accent = accent;
        choices = AudioOutput.Choices();
        int current = AudioOutput.Current();
        sel = Math.Max(0, choices.FindIndex(c => c.Selection == current && c.Selection >= 0));
        if (current == 5) { int bt = choices.FindIndex(c => c.Selection < 0 && c.BtConnected); if (bt >= 0) sel = bt; }

        Overlay = new View { Position2D = new Position2D(0, 0), Size2D = new Size2D(screenW, screenH), BackgroundColor = new Color(0, 0, 0, 0.65f) };
        int h = sy(200) + choices.Count * sy(84);
        var box = new View
        {
            Position2D = new Position2D(sx(560), (screenH - h) / 2),
            Size2D = new Size2D(sx(800), h),
            BackgroundColor = dark ? new Color(0.12f, 0.15f, 0.22f, 0.98f) : new Color(0.96f, 0.96f, 0.98f, 0.98f),
            CornerRadius = new Vector4(sx(28), sx(28), sx(28), sx(28)),
            BorderlineWidth = sx(3), BorderlineColor = accent
        };
        Overlay.Add(box);
        box.Add(new TextLabel { Text = "Sound output", Position2D = new Position2D(sx(48), sy(36)), Size2D = new Size2D(sx(700), sy(52)), PixelSize = sf(38), FontFamily = "Quiet Inter Semibold", TextColor = ink });
        status = new TextLabel { Text = "Now: " + AudioOutput.NameOf(current) + "   ·   Up / Down, OK to switch, Back to close", Position2D = new Position2D(sx(48), sy(92)), Size2D = new Size2D(sx(720), sy(32)), PixelSize = sf(20), FontFamily = "Quiet Inter Medium", TextColor = muted };
        box.Add(status);
        rows = new TextLabel[choices.Count];
        rowViews = new View[choices.Count];
        for (int i = 0; i < choices.Count; i++)
        {
            var c = choices[i];
            var rv = new View { Position2D = new Position2D(sx(36), sy(144) + i * sy(84)), Size2D = new Size2D(sx(728), sy(72)), CornerRadius = new Vector4(sx(16), sx(16), sx(16), sx(16)), BorderlineColor = accent };
            string prefix = c.Selection < 0 ? "Bluetooth · " : "";
            string suffix = c.Selection < 0 && c.BtConnected ? "  (connected)" : "";
            var lbl = new TextLabel { Text = prefix + c.Label + suffix, Position2D = new Position2D(sx(24), 0), Size2D = new Size2D(sx(680), sy(72)), PixelSize = sf(26), FontFamily = "Quiet Inter Semibold", TextColor = ink, VerticalAlignment = VerticalAlignment.Center };
            rv.Add(lbl);
            box.Add(rv);
            rows[i] = lbl; rowViews[i] = rv;
        }
        Highlight();
    }

    void Highlight()
    {
        for (int i = 0; i < rowViews.Length; i++)
        {
            bool on = i == sel;
            rowViews[i].BackgroundColor = on ? new Color(accent.R, accent.G, accent.B, 0.22f) : new Color(0, 0, 0, 0);
            rowViews[i].BorderlineWidth = on ? 3 : 0;
        }
    }

    /// <summary>Returns true when the picker should close.</summary>
    public bool HandleKey(string k, Action onChanged)
    {
        if (k == "XF86Back" || k == "Back" || k == "Escape") return true;
        if (Busy) return false;
        if (choices.Count == 0) return true;
        if (k == "Up") { sel = (sel - 1 + choices.Count) % choices.Count; Highlight(); }
        else if (k == "Down") { sel = (sel + 1) % choices.Count; Highlight(); }
        else if (k == "Return" || k == "KP_Enter")
        {
            var c = choices[sel];
            if (c.Selection >= 0)
            {
                bool ok = AudioOutput.Select(c.Selection);
                status.Text = ok ? "Now: " + AudioOutput.NameOf(AudioOutput.Current()) : "Could not switch (" + AudioOutput.LastError + ")";
                onChanged?.Invoke();
                return ok;
            }
            Busy = true;
            status.Text = "Connecting " + c.Label + " …";
            string addr = c.BtAddress;
            Task.Run(() =>
            {
                bool ok = AudioOutput.SelectBluetooth(addr);
                pendingResult = ok ? "Now: Bluetooth · " + c.Label : "Bluetooth failed (" + AudioOutput.LastError + ")";
            });
        }
        return false;
    }

    volatile string pendingResult;
    /// <summary>Call from a UI-thread timer; applies the result of a Bluetooth switch.</summary>
    public bool Poll()
    {
        var r = pendingResult;
        if (r == null) return false;
        pendingResult = null;
        Busy = false;
        status.Text = r;
        return r.StartsWith("Now:");
    }
}
