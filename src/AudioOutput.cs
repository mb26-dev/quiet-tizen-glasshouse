using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Sound output selection for Quiet Home (TV speakers, HDMI ARC, optical, paired Bluetooth).
// The native calls and the bt_device_info_s layout are taken from Lumen's audio helper
// (github.com/itsjustdeepred/lumen, helper/Program.cs, MIT License, (c) its author),
// which mirrors what Vetro's launcher does. Selection values per Lumen:
// 0 TV speakers, 1/11 optical, 2/12 HDMI ARC, 8/17 TV + ARC, 9/18 TV + optical, 5 Bluetooth.

public sealed class AudioChoice
{
    public string Label;
    public int Selection;          // speaker selection value; -1 = bluetooth device
    public string BtAddress;       // for bluetooth
    public bool BtConnected;
}

public static class AudioOutput
{
    const string SoundLib = "libcapi-media-sound-manager-tv.so.0";
    const string BtLib = "libcapi-network-bluetooth.so.0";

    [DllImport(SoundLib, EntryPoint = "sound_manager_get_speaker_selection")] static extern int GetSpeaker(out int type);
    [DllImport(SoundLib, EntryPoint = "sound_manager_set_speaker_selection")] static extern int SetSpeaker(int type);
    [DllImport("libcapi-system-info.so.0", EntryPoint = "system_info_get_custom_bool")]
    static extern int GetCustomBool(string key, [MarshalAs(UnmanagedType.I1)] out bool value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    delegate bool BondedCb(IntPtr info, IntPtr user);
    [DllImport(BtLib, EntryPoint = "bt_initialize")] static extern int BtInitialize();
    [DllImport(BtLib, EntryPoint = "bt_audio_initialize")] static extern int AudioInitialize();
    [DllImport(BtLib, EntryPoint = "bt_adapter_foreach_bonded_device")] static extern int ForeachBonded(BondedCb cb, IntPtr user);
    [DllImport(BtLib, EntryPoint = "bt_audio_connect")] static extern int AudioConnect(string address, int profile);

    static BondedCb keep;
    static bool btReady, btAudioReady;
    public static string LastError = "";

    public static int Current()
    {
        try { return GetSpeaker(out int t) == 0 ? t : -1; }
        catch (Exception ex) { LastError = ex.GetType().Name; return -1; }
    }

    public static bool HasOptical()
    {
        try { return GetCustomBool("com.samsung/featureconf/spdif_support", out bool v) == 0 && v; }
        catch { return false; }
    }

    public static string NameOf(int sel)
    {
        switch (sel)
        {
            case 0: return "TV speakers";
            case 1: case 11: return "Optical";
            case 2: case 12: return "Soundbar (HDMI ARC)";
            case 8: case 17: return "TV + Soundbar";
            case 9: case 18: return "TV + Optical";
            case 5: return "Bluetooth";
            case -1: return "Unavailable";
            default: return "Output " + sel;
        }
    }

    public static List<AudioChoice> Choices()
    {
        var list = new List<AudioChoice>
        {
            new AudioChoice { Label = NameOf(0), Selection = 0 },
            new AudioChoice { Label = NameOf(2), Selection = 2 },
            new AudioChoice { Label = NameOf(8), Selection = 8 },
        };
        if (HasOptical())
        {
            list.Add(new AudioChoice { Label = NameOf(1), Selection = 1 });
            list.Add(new AudioChoice { Label = NameOf(9), Selection = 9 });
        }
        foreach (var d in BondedAudioDevices())
            list.Add(d);
        return list;
    }

    public static bool Select(int sel)
    {
        try
        {
            int r = SetSpeaker(sel);
            if (r != 0) { LastError = "set_speaker_selection " + r; DebugLog.Warn("Audio", LastError); }
            return r == 0;
        }
        catch (Exception ex) { LastError = ex.GetType().Name; DebugLog.Warn("Audio", "Select failed", ex); return false; }
    }

    /// <summary>Connect (A2DP) if needed, then route sound to Bluetooth. Blocking: call from a worker thread.</summary>
    public static bool SelectBluetooth(string address)
    {
        try
        {
            var dev = BondedAudioDevices().Find(x => x.BtAddress == address);
            if (dev == null) { LastError = "not paired"; return false; }
            if (!dev.BtConnected)
            {
                if (!btAudioReady) { btAudioReady = AudioInitialize() == 0; }
                int rc = AudioConnect(address, 2);
                if (rc != 0) { LastError = "bt_audio_connect " + rc; DebugLog.Warn("Audio", LastError); return false; }
                for (int i = 0; i < 16; i++)
                {
                    Thread.Sleep(500);
                    var d = BondedAudioDevices().Find(x => x.BtAddress == address);
                    if (d != null && d.BtConnected) break;
                }
            }
            int r = SetSpeaker(5);
            if (r != 0) { Thread.Sleep(2500); r = SetSpeaker(5); }
            if (r != 0) LastError = "set_speaker_selection(5) " + r;
            return r == 0;
        }
        catch (Exception ex) { LastError = ex.GetType().Name; DebugLog.Warn("Audio", "SelectBluetooth failed", ex); return false; }
    }

    public static List<AudioChoice> BondedAudioDevices()
    {
        var found = new List<AudioChoice>();
        try
        {
            if (!btReady)
            {
                int rc = BtInitialize();
                btReady = rc == 0;
                if (!btReady) { LastError = "bt_initialize " + rc; return found; }
            }
            keep = (info, user) =>
            {
                try
                {
                    int p = IntPtr.Size;
                    string addr = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(info, 0));
                    IntPtr namePtr = Marshal.ReadIntPtr(info, p);
                    string name = namePtr == IntPtr.Zero ? addr : Utf8(namePtr);
                    int major = Marshal.ReadInt32(info, 2 * p);
                    int off = 2 * p + 12;
                    off = (off + p - 1) / p * p;
                    off += p + 4;
                    bool connected = Marshal.ReadByte(info, off + 1) != 0;
                    // Bluetooth major device class 0x0400 = audio/video
                    // (0x0500 peripheral = remotes/keyboards, 0x0200 phones are left out)
                    if (major == 0x0400 || major == 4 || major == 0x1F00)
                        found.Add(new AudioChoice { Label = name, Selection = -1, BtAddress = addr, BtConnected = connected });
                }
                catch { }
                return true;
            };
            int r = ForeachBonded(keep, IntPtr.Zero);
            if (r != 0 && r != -61 /* no data */) LastError = "bonded " + r;
        }
        catch (Exception ex) { LastError = ex.GetType().Name; }
        return found;
    }

    static string Utf8(IntPtr s)
    {
        int n = 0; while (n < 256 && Marshal.ReadByte(s, n) != 0) n++;
        byte[] b = new byte[n]; Marshal.Copy(s, b, 0, n);
        return Encoding.UTF8.GetString(b);
    }
}
