using System;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Tizen.Applications;

public sealed class QuietHome : NUIApplication
{
 static readonly string Root=System.IO.Path.GetFullPath(System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory,"..","res","quiet-home"))+"/";
 const string StateFile="/tmp/quiet-home-state.txt";
 const string ConfigPath="/opt/usr/home/owner/data/quiet-home-config.json";
 const string AppsDataPath="/opt/usr/home/owner/data/quiet-home-apps.json";

 sealed class Slot { public View Card,Shadow,FocusRing; public TextLabel Label,Desc; public string Name,Action,Description; public int Row,X,Y,W,H; public float FocusScale; public string Entity; public View Glow,Bar,BarTrack; public bool GlassCard; }
 sealed class CachedArtwork { public ImageView Image; public View Parent; }

 readonly List<Slot> slots=new List<Slot>();
 readonly List<View> scene=new List<View>();
 readonly Dictionary<string,CachedArtwork> artworkCache=new Dictionary<string,CachedArtwork>();
 static readonly int ProcessId = Process.GetCurrentProcess().Id;
 readonly Dictionary<string,ImageView> featureCache=new Dictionary<string,ImageView>();
 readonly Dictionary<string,ImageView> quickCache=new Dictionary<string,ImageView>();
 readonly Dictionary<int,List<int>> rowCache=new Dictionary<int,List<int>>();
 readonly List<int> emptyRow=new List<int>();
 int lastFocusedSlot = -1;
 int artworkReadyCount = 0;
 View artworkPreloadRoot;
 int artworkViewsCreated,pageArtworkCold;
 List<LibraryApp> library=new List<LibraryApp>();
 bool reordering;
 bool waitingForLongPress;
 bool longPressTriggered;
 Tizen.NUI.Timer longPressTimer;
 readonly Color reorderColor = new Color(1.0f, 0.78f, 0.15f, 1.0f);
 int libraryPage;
 string libraryError="";
 TextLabel clock, notice, detail;
 TextLabel[] tabs;
 TextLabel toolbarHint;
 Animation focusAnimation;
 View pageContainer;
 Animation pageAnimation;
 bool fontLoaded;
 Tizen.NUI.Timer clockTimer;
 int page, selected, area=1, lastSource=14;
 string editing="";
 long buildMilliseconds;
 int currentVolume, currentMute;
 readonly Dictionary<string,string> settingValues=new Dictionary<string,string>();
 readonly Dictionary<string,string> settingNames=new Dictionary<string,string>();
 readonly Dictionary<string,bool> settingEnabled=new Dictionary<string,bool>();
 double brightnessMin,brightnessMax=50,brightnessStep=1;
 string lastKey="";
 long lastKeyAt;
 bool darkMode=true;
 bool soundEnabled=true;
 bool animationsEnabled=true;

 // --- Lumen-inspired additions (HA bar, HA cards, sound output, dimming, time-of-day wallpaper) ---
 const int AreaToolbar=9;
 ImageView wallpaper; string wallpaperSlot="";
 TextLabel haWeatherTemp, haWeatherText, haStatus;
 readonly List<(TextLabel value,HaValueConfig cfg)> haValueLabels=new List<(TextLabel,HaValueConfig)>();
 Tizen.NUI.Timer haPollTimer, uiTimer;
 View dimShade; bool dimmed; long lastActivityAt=Environment.TickCount64;
 int dimMinutes=5; float dimOpacity=0.6f;
 AudioPicker audioPicker;
 bool GlassActive => page==0&&HomeAssistant.GlassHome;
 TextLabel glassClock,glassDate;
 TvNotify tvNotify;
 // --- LAN API (port 8140): Fire TV key relay + Home Assistant notifications ---
 volatile bool fireTvKeySeen, saverRequested; bool appPaused; Tizen.NUI.Timer lanPump;
 long webCacheAt;
 void WebPump()
 {
  try{
   WebAdmin.Paused=appPaused;WebAdmin.Saver=dimmed;WebAdmin.LastSource=lastSource>0?lastSource:2;
   if(Environment.TickCount64-webCacheAt>2000){
    webCacheAt=Environment.TickCount64;
    try{if(NativeCapabilities.GetMasterVolume(out int v))WebAdmin.Volume=v;}catch{}
    try{if(NativeCapabilities.GetItemValue("brightness",out var bn,out var bv))WebAdmin.Brightness=bv;WebAdmin.BrMin=brightnessMin;WebAdmin.BrMax=brightnessMax;}catch{}
   }
   while(WebAdmin.Queue.TryDequeue(out var o))WebAct(o);
   WebAdmin.AutoOffTick(dimmed,appPaused,Environment.TickCount64-lastActivityAt);
   WebAdmin.SleepTick();
  }catch(Exception ex){DebugLog.Warn("Web","pump failed",ex);}
 }
 static int WebInt(Dictionary<string,object> o,string k,int d){try{return o.TryGetValue(k,out var v)&&v!=null?(int)Math.Round(Convert.ToDouble(v,CultureInfo.InvariantCulture)):d;}catch{return d;}}
 // end of a background start: show the dashboard again
 void Reveal(){ if(!startHidden)return; startHidden=false; DebugLog.Info("Lifecycle","reveal dashboard"); try{Window.Instance.GetDefaultLayer().Visibility=true;}catch{} if(HomeAssistant.WebHome)Window.Instance.BackgroundColor=Color.Black;else Window.Instance.BackgroundColor=bg; }
 void WebFront(){ Reveal(); if(appPaused){try{aul_resume_pid(System.Diagnostics.Process.GetCurrentProcess().Id);}catch{}} lastActivityAt=Environment.TickCount64; if(dimmed)Undim(); }
 void WebAct(Dictionary<string,object> o)
 {
  string a=Convert.ToString(o["a"]);
  DebugLog.Info("Web","action "+a);
  switch(a){
   case "volume": {
    int want=Math.Max(0,Math.Min(100,WebInt(o,"v",10))); bool ok=false; int cur=-1;
    try{NativeCapabilities.GetMasterVolume(out cur); ok=NativeCapabilities.SetMasterVolume(want);}catch(Exception ex){DebugLog.Warn("Web","volume failed",ex);}
    int now=-1; try{NativeCapabilities.GetMasterVolume(out now);}catch{}
    DebugLog.Info("Web","volume "+cur+" -> "+want+" set="+ok+" now="+now);
    // visible feedback on the TV: the native call shows no Samsung volume banner
    TvNotify.Pending="{\"title\":\"Volume "+(now>=0?now:want)+"\",\"timeout\":3,\"color\":\"amber\"}";
    webCacheAt=0; break; }
   case "brightness": try{NativeCapabilities.SetItemValue("brightness",WebInt(o,"v",30).ToString(CultureInfo.InvariantCulture));}catch(Exception ex){DebugLog.Warn("Web","brightness failed",ex);} webCacheAt=0; break;
   case "source": { int n=WebInt(o,"n",2); if(n>=1&&n<=4){StopAutoReturn();BringSourceForeground(12+n);} break; }  // HDMI n = source_type 12+n
   case "home": WebFront(); break;
   case "saver": if(!appPaused&&web!=null){dimmed=false;Dim();} break;
   case "cams": WebFront(); GlasshouseHa.OpenCamerasRequested=true; break;
   case "tvmode": GlasshouseHa.Act(new Dictionary<string,object>{["id"]="script.tv_mode_toggle",["action"]="toggle"}); break;
   case "notify": TvNotify.Pending="{\"title\":\"Quiet Home\",\"message\":\"Test from the phone page\",\"timeout\":8}"; WebAdmin.LastNotify="Test · "+DateTime.Now.ToString("HH:mm"); break;
   case "reload": web?.Eval("location.reload()"); break;
   case "sleep": WebAdmin.SetSleep(WebInt(o,"m",0)); break;
   case "answer": TvNotify.WebAnswer=o.TryGetValue("v",out var av)?Convert.ToString(av):"dismissed"; break;
   case "panel": if(TvNotify.PanelOpen)tvNotify?.HidePanel(); else TvNotify.Pending="{\"type\":\"panel\"}"; break;
   case "doorbell_test": TvNotify.Pending="{\"type\":\"doorbell\",\"title\":\"Doorbell\",\"message\":\"Test from the phone page\",\"duration\":20}"; break;
   case "question_test": TvNotify.Pending="{\"type\":\"question\",\"id\":\"test\",\"title\":\"Quiet Home\",\"message\":\"Test question - answer with the remote or on the phone\",\"actions\":[{\"id\":\"yes\",\"title\":\"Yes\"},{\"id\":\"no\",\"title\":\"No\"}],\"timeout\":60}"; break;
   case "wall": WebAdmin.WallSet(o.TryGetValue("v",out var wv)?Convert.ToString(wv):"auto",o.TryGetValue("f",out var wf)?Convert.ToString(wf):""); break;
   case "saverpick": WebAdmin.SaverPick(o.TryGetValue("v",out var spk)?Convert.ToString(spk):"",o.TryGetValue("f",out var spw)?Convert.ToString(spw):""); break;
   case "saverset": WebAdmin.SetSaverMin(WebInt(o,"m",5)); break;
   case "autooff": WebAdmin.AutoOffSet(o.TryGetValue("v",out var aov)?Convert.ToString(aov):"",WebInt(o,"m",60)); break;
   case "photo_delete": WebAdmin.PhotoDelete(o.TryGetValue("f",out var pf)?Convert.ToString(pf):""); break;
   case "poweroff": WebAdmin.Key("XF86PowerOff"); break;
   case "restart": {
    try{var p=new System.Diagnostics.Process();p.StartInfo.FileName="/bin/sh";p.StartInfo.Arguments="-c \"sleep 3; app_launcher -s com.samsung.tv.weather-viewer\"";p.StartInfo.UseShellExecute=false;p.StartInfo.CreateNoWindow=true;p.Start();}catch{}
    DebugLog.Info("Web","restart requested");Environment.Exit(0);break; }
  }
 }
 void StartLanApi()
 {
  try{
   LanApi.Key=HomeAssistant.Config?.LanKey??"";
   LanApi.Handler=(path,body)=>{
    switch(path){
     case "/api/qh/firetv-key": fireTvKeySeen=true; return "{\"ok\":true}";
     case "/api/qh/notify": TvNotify.Pending=string.IsNullOrWhiteSpace(body)?"{}":body; return "{\"ok\":true}";
     case "/api/qh/saver": saverRequested=true; return "{\"ok\":true}";
     case "/api/qh/ping": return "{\"ok\":true,\"paused\":"+(appPaused?"true":"false")+"}";
     case "/api/qh/web/state": return WebAdmin.State();
     case "/api/qh/web/log": return WebAdmin.Log();
     case "/api/qh/web/apps": return WebAdmin.Apps();
     case "/api/qh/web/photo": return WebAdmin.PhotoSave(body);
     case "/api/qh/web/restore": return WebAdmin.Restore(body);
     case "/api/qh/web/act": {
      var o=GlasshouseBackend.ParseObject(body);
      if(o==null||!o.ContainsKey("a"))return "{\"ok\":false,\"error\":\"no action\"}";
      string a=Convert.ToString(o["a"]);
      if(a=="key"){string err=WebAdmin.Key(o.TryGetValue("k",out var kk)?Convert.ToString(kk):"");return err==null?"{\"ok\":true}":"{\"ok\":false,\"error\":\""+err+"\"}";}
      if(a=="launch")return WebAdmin.Launch(o.TryGetValue("id",out var li)?Convert.ToString(li):"");
      if(a=="input")return WebAdmin.InputSet(o);
      WebAdmin.Queue.Enqueue(o);return "{\"ok\":true}";
     }
    }
    return "{\"ok\":false,\"error\":\"unknown\"}";
   };
   LanApi.WebRoot=Root+"web/admin/";
   WebAdmin.WallDir=Root.TrimEnd('/');
   LanApi.BinHandler=(path,query)=>{
    if(path=="/api/qh/web/icon"){string ic="";foreach(var part in (query??"").TrimStart('?').Split('&'))if(part.StartsWith("id="))ic=Uri.UnescapeDataString(part.Substring(3));return WebAdmin.Icon(ic);}
    if(path=="/api/qh/web/photo"&&(query??"").Contains("f=")){string pf="";foreach(var part in (query??"").TrimStart('?').Split('&'))if(part.StartsWith("f="))pf=Uri.UnescapeDataString(part.Substring(2));return WebAdmin.Photo(pf);}
    if(path=="/api/qh/web/backup")return WebAdmin.Backup();
    if(path=="/api/qh/web/wallpaper"){string sl="";foreach(var part in (query??"").TrimStart('?').Split('&'))if(part.StartsWith("slot="))sl=Uri.UnescapeDataString(part.Substring(5));return WebAdmin.Wallpaper(sl);}
    return null;
   };
   LanApi.Start();
   lanPump=new Tizen.NUI.Timer(150);
   lanPump.Tick+=(s,e)=>{
    WebPump();
    if(saverRequested){saverRequested=false;if(!appPaused&&web!=null){dimmed=false;Dim();}}
    if(fireTvKeySeen){
     fireTvKeySeen=false;
     // a key on the Fire TV remote while Quiet Home is on screen: the user wants the Fire TV, go there now
     if(!appPaused){DebugLog.Info("Lan","Fire TV key -> HDMI 2");if(dimmed)Undim();StopAutoReturn();BringSourceForeground(14);}
    }
    return true;
   };
   lanPump.Start();
  }catch(Exception ex){DebugLog.Warn("Lan","start failed",ex);}
 }
 // Start cover: with Glasshouse as Home, show the wallpaper (as Glasshouse dims it) instead of the native
 // page until the web page says it has drawn, so the old interface never flashes up.
 View startCover; Tizen.NUI.Timer startCoverTimer; volatile bool webReadySeen; long startCoverAt;
 void ShowStartCover()
 {
  try{
   startCover=new View{Position2D=new Position2D(0,0),Size2D=new Size2D(ScreenWidth,ScreenHeight),BackgroundColor=Color.Black};
   startCover.Add(new ImageView{ResourceUrl=WallpaperUrl(TimeOfDay.Slot(DateTime.Now)),Size2D=new Size2D(ScreenWidth,ScreenHeight),Opacity=0.62f});
   Window.Instance.Add(startCover);
   startCoverAt=Environment.TickCount64;
   startCoverTimer=new Tizen.NUI.Timer(100);
   startCoverTimer.Tick+=(s,e)=>{
    if(startCover==null)return false;
    if(webReadySeen||Environment.TickCount64-startCoverAt>30000){
     var c=startCover;startCover=null;
     var a=new Animation(450);a.AnimateTo(c,"Opacity",0f);a.Finished+=(s2,e2)=>{try{Window.Instance.Remove(c);c.Dispose();}catch{}};a.Play();
     WriteState(webReadySeen?"start_cover_ready":"start_cover_timeout");
     return false;
    }
    startCover.RaiseToTop();
    return true;
   };
   startCoverTimer.Start();
  }catch(Exception ex){DebugLog.Warn("Start","cover failed",ex);}
 }
 WebHomeView web; Tizen.NUI.Timer webCloseTimer; volatile bool webCloseRequested, webKeySeen, webNativeRequested, raiseRequested; bool webPermanent; GlasshouseBackend gh;

 static readonly string[] LanguageCodes = Localization.LanguageCodes;
 static readonly string[] LanguageNames = Localization.LanguageNames;
 string CurrentLangCode => (currentLang >= 0 && currentLang < LanguageCodes.Length) ? LanguageCodes[currentLang] : "en";
 int currentLang = 0;

 string[] hdmiNames = new[] { "PlayStation 4 / PC", "Amazon Fire TV", "HDMI 3" };
 string[] hdmiDescs = new[] { "Console or PC · HDMI 1", "Streaming device · HDMI 2", "External device · HDMI 3" };

 static readonly (string name, string presetKey, string heroAsset)[] HdmiPresets = new[] {
  ("PlayStation 4 / PC", "preset_streaming", "feature-ps4.png"),
  ("PlayStation 5", "preset_streaming", "feature-ps5.svg"),
  ("Amazon Fire TV", "preset_streaming", "feature-tvbox.svg"),
  ("Xbox Series X / S", "preset_streaming", "feature-xbox.svg"),
  ("Gaming PC", "preset_pc", "feature-pc.svg"),
  ("Chromecast / Fire TV", "preset_streaming", "feature-tvbox.svg"),
  ("Blu-ray / DVD", "preset_player", "feature-bluray.svg"),
  ("Cable TV / Box", "preset_tv_box", "feature-tvbox.svg"),
  ("HDMI Device", "preset_device", "feature-hdmi-hero.svg")
 };
 int[] hdmiPresetIndex = new[] { 0, 2, 8 };

 string GetHeroAsset(int index)
 {
  int pIdx = (index >= 0 && index < hdmiPresetIndex.Length) ? hdmiPresetIndex[index] : 0;
  if(pIdx >= 0 && pIdx < HdmiPresets.Length){
   return HdmiPresets[pIdx].heroAsset;
  }
  return "feature-ps4.png";
 }

 string GetHdmiDesc(int index)
 {
  int pIdx = (index >= 0 && index < hdmiPresetIndex.Length) ? hdmiPresetIndex[index] : 0;
  if(pIdx >= 0 && pIdx < HdmiPresets.Length){
   string key = HdmiPresets[pIdx].presetKey;
   return $"{T(key)} · HDMI {index + 1}";
  }
  return $"HDMI {index + 1}";
 }

 CultureInfo GetCurrentCulture() => Localization.GetCulture(CurrentLangCode);
 string GetFormattedDate() => Localization.FormatDate(DateTime.Now, CurrentLangCode);


 // Launcher Settings Modal state
 View modalOverlay;
 int modalRow = 0;
 TextLabel[] modalRowLabels;
 TextLabel[] modalRowValues;
 View[] modalRowViews;

 string T(string key) => Localization.T(key, CurrentLangCode);


 Color ink => darkMode ? new Color(0.98f,0.98f,1.0f,1) : new Color(0.114f,0.114f,0.122f,1);
 Color muted => darkMode ? new Color(0.65f,0.70f,0.80f,1) : new Color(0.431f,0.431f,0.451f,1);
 readonly Color white=new Color(1,1,1,1);
 Color accent => darkMode ? new Color(0.40f,0.60f,1.0f,1) : new Color(0.24f,0.29f,0.72f,1);
 Color bg => darkMode ? new Color(0.082f,0.110f,0.184f,1) : new Color(0.96f,0.96f,0.97f,1);
 Color captionMuted => darkMode ? new Color(0.78f,0.83f,0.92f,1) : new Color(0.28f,0.32f,0.40f,1);
 Color descMuted => darkMode ? new Color(0.62f,0.68f,0.80f,1) : new Color(0.42f,0.46f,0.54f,1);


 int bgStartSource; bool startHidden; int bgSource; long bgUntil;
 protected override void OnCreate()
 {
  base.OnCreate();
  NativeCapabilities.Initialize();
  DebugLog.OnErrorLogged += (msg) => ShowError(msg);
  try{
   fontLoaded=FontClient.Instance.AddCustomFontDirectory(Root+"fonts");
   FontClient.Instance.AddCustomFontDirectory("/usr/share/fonts");
  }catch(Exception ex){
   fontLoaded=false;
   DebugLog.Warn("Font", "FontClient failed loading fonts", ex);
  }
  LoadConfig();
  try{
   AtomicFileWriter.CleanOrphanTmp(AppsDataPath);
   if(File.Exists(AppsDataPath))
    library=AppLibrary.Load(AppsDataPath);
   else
    library=AppLibrary.Load(Root+"apps.json");
  }catch(Exception ex){
   DebugLog.Warn("Library", "Primary apps load failed, trying bundle fallback", ex);
   try{
    library=AppLibrary.Load(Root+"apps.json");
   }catch(Exception ex2){
    libraryError=ex2.Message;
    DebugLog.Error("Library", "Fallback apps load failed", ex2);
    ShowError("Apps error: " + ex2.Message);
   }
  }
  Window.Instance.BackgroundColor=bg;
  HomeAssistant.Load();
  // Restarted by an update while another input was in front: start hidden and go straight back there,
  // so the dashboard does not flash up. The deploy script leaves the source number in /tmp/qh-bg-start.
  try{
   const string bgFile="/tmp/qh-bg-start";
   if(File.Exists(bgFile)&&(DateTime.UtcNow-File.GetLastWriteTimeUtc(bgFile)).TotalSeconds<90){
    int.TryParse(File.ReadAllText(bgFile).Trim(),out bgStartSource);
    DebugLog.Info("Lifecycle","background start, back to source "+bgStartSource);
   }
   // keep the file: the launcher may start a second instance shortly after, it must go back too
  }catch{}
  // a hidden window gets the app killed by the launcher after ~30 s; keep the window but draw nothing
  if(bgStartSource>0){Window.Instance.BackgroundColor=Color.Transparent;try{Window.Instance.GetDefaultLayer().Visibility=false;}catch{}startHidden=true;}
  if(HomeAssistant.WebHome&&bgStartSource<=0){Window.Instance.BackgroundColor=Color.Black;ShowStartCover();}
  StartLanApi();
  Window.Instance.Title="Opt-quiet-tizen";Window.Instance.KeyEvent+=OnKey;
  PreloadArtwork();
  RefreshSource();selected=SourceIndex();BuildPage();
  if(bgStartSource>0){int src=bgStartSource<=4?12+bgStartSource:bgStartSource;bgSource=src;bgUntil=Environment.TickCount64+25000;var t=new Tizen.NUI.Timer(150);t.Tick+=(o,e)=>{BringSourceForeground(src);return false;};t.Start();}
  clockTimer=new Tizen.NUI.Timer(10000);
  clockTimer.Tick+=(s,e)=>{if(clock!=null)clock.Text=GetFormattedDate();UpdateGlassClock();UpdateWallpaper();return true;};clockTimer.Start();
  HomeAssistant.Load();
  try{tvNotify=new TvNotify(ScreenWidth,ScreenHeight);tvNotify.Start();}catch(Exception ex){DebugLog.Warn("Notify","start failed",ex);}
  TvNotify.ModalChanged=on=>{popupModal=on;try{web?.Eval("window.qhModal="+(on?"true":"false"));}catch{}};
  try{HaEvents.Start();}catch(Exception ex){DebugLog.Warn("HAEvents","start failed",ex);}
  StartExtrasTimers();
  if(HomeAssistant.WebHome)OpenWeb(true);
  WriteState("created");
 }

 void LoadConfig()
 {
  try{
   var cfg = SettingsStore.Load(ConfigPath, Root + "config.json");
   if (!string.IsNullOrEmpty(cfg.Lang)) {
    int idx = Array.IndexOf(LanguageCodes, cfg.Lang);
    if (idx >= 0) currentLang = idx;
   }
   soundEnabled = cfg.Sound;
   animationsEnabled = cfg.Animations;
   darkMode = cfg.DarkMode;
   hdmiPresetIndex[0] = Math.Clamp(cfg.Preset0, 0, HdmiPresets.Length - 1);
   hdmiPresetIndex[1] = Math.Clamp(cfg.Preset1, 0, HdmiPresets.Length - 1);
   hdmiPresetIndex[2] = Math.Clamp(cfg.Preset2, 0, HdmiPresets.Length - 1);
   for(int h=0; h<3; h++) {
    hdmiNames[h] = HdmiPresets[hdmiPresetIndex[h]].name;
    hdmiDescs[h] = GetHdmiDesc(h);
   }
   if (!string.IsNullOrEmpty(cfg.Hdmi1Name)) hdmiNames[0] = cfg.Hdmi1Name;
   if (!string.IsNullOrEmpty(cfg.Hdmi1Desc)) hdmiDescs[0] = cfg.Hdmi1Desc;
   if (!string.IsNullOrEmpty(cfg.Hdmi2Name)) hdmiNames[1] = cfg.Hdmi2Name;
   if (!string.IsNullOrEmpty(cfg.Hdmi2Desc)) hdmiDescs[1] = cfg.Hdmi2Desc;
   if (!string.IsNullOrEmpty(cfg.Hdmi3Name)) hdmiNames[2] = cfg.Hdmi3Name;
   if (!string.IsNullOrEmpty(cfg.Hdmi3Desc)) hdmiDescs[2] = cfg.Hdmi3Desc;
  }catch(Exception ex){DebugLog.Warn("Config", "LoadConfig failed", ex);}
 }

 void SaveConfig()
 {
  try{
   var cfg = new LauncherSettings {
    Lang = (currentLang >= 0 && currentLang < LanguageCodes.Length) ? LanguageCodes[currentLang] : "en",
    Sound = soundEnabled,
    Animations = animationsEnabled,
    DarkMode = darkMode,
    Preset0 = hdmiPresetIndex[0],
    Preset1 = hdmiPresetIndex[1],
    Preset2 = hdmiPresetIndex[2],
    Hdmi1Name = hdmiNames[0],
    Hdmi1Desc = hdmiDescs[0],
    Hdmi2Name = hdmiNames[1],
    Hdmi2Desc = hdmiDescs[1],
    Hdmi3Name = hdmiNames[2],
    Hdmi3Desc = hdmiDescs[2]
   };
   SettingsStore.Save(cfg, ConfigPath);
  }catch(Exception ex){DebugLog.Error("Config", "SaveConfig failed", ex);ShowError("Failed to save launcher settings.");}
 }

 protected override void OnResume()
 {
  base.OnResume();
  try{
   // During the first seconds after a background start the TV launches us several times; each launch resumes
   // this instance. Stay hidden and send the input back to the front instead of showing the dashboard.
   if(startHidden&&Environment.TickCount64<bgUntil){DebugLog.Info("Lifecycle","resume during background start -> back to source "+bgSource);var t2=new Tizen.NUI.Timer(100);t2.Tick+=(o,e)=>{BringSourceForeground(bgSource);return false;};t2.Start();return;}
   Reveal();
   Window.Instance.Raise();
   clockTimer?.Start();
   RefreshSource();
   StartCecWatcher();
   StartAutoReturn();
   StartExtrasTimers();
   Undim();
   if(web!=null){web.View.RaiseToTop();web.Focus();}
   CancelLongPress();
   longPressTriggered=false;
   waitingForLongPress=false;
   lastKey="";
   lastKeyAt=0;
   if(tabs!=null){
    if(page==0){
     area=1;
     selected=SourceIndex();
     UpdateFocus(false);
    }else if(page==2){
     RefreshSettings();
     UpdateFocus(false);
    }
   }
   appPaused=false;
   WriteState("resumed");
  }catch(Exception ex){
   DebugLog.Error("Lifecycle", "OnResume exception", ex);
  }
 }

 protected override void OnAppControlReceived(AppControlReceivedEventArgs e)
 {
  base.OnAppControlReceived(e);
  try{
   string requested=null;
   if(e!=null&&e.ReceivedAppControl!=null&&e.ReceivedAppControl.ExtraData!=null){
    e.ReceivedAppControl.ExtraData.TryGet("quiet_page",out requested);
   }
   if(requested=="overlay-test"){StopAutoReturn();OverlayTest();return;}
   if(requested=="saver"){StopAutoReturn();OpenWeb(true);dimmed=false;var st=new Tizen.NUI.Timer(1500);st.Tick+=(s2,e2)=>{Dim();return false;};st.Start();return;}
   if(requested=="web"){StopAutoReturn();OpenWeb(true);return;}
   if(HomeAssistant.WebHome&&requested!="settings"&&requested!="apps"){
    if(web==null)OpenWeb(true);
    else{web.View.RaiseToTop();web.Focus();web.Eval("try{document.dispatchEvent(new Event('webOSRelaunch'))}catch(e){}");}
    return;
   }
   if(requested=="settings")OpenSettings("settings_request");
   else if(requested=="apps"){page=1;area=1;selected=0;BuildPage(true);}
   else Home("home_request");
  }catch(Exception ex){
   DebugLog.Error("AppControl", "OnAppControlReceived exception", ex);
   Home("home_request");
  }
 }

 protected override void OnPause()
 {
  base.OnPause();
  try{
   CancelLongPress();
   longPressTriggered=false;
   waitingForLongPress=false;
   if(reordering)StopReordering();
   editing="";
   lastKey="";
   lastKeyAt=0;
   clockTimer?.Stop();
   StopCecWatcher();
   StopAutoReturn();
   StopExtrasTimers();
   CloseAudioPicker();
   appPaused=true;
   WriteState("paused");
  }catch(Exception ex){
   DebugLog.Error("Lifecycle", "OnPause exception", ex);
  }
 }

 void Home(string activity)
 {
  CancelLongPress();
  longPressTriggered=false;
  waitingForLongPress=false;
  lastKey="";
  lastKeyAt=0;
  if(reordering)StopReordering();
  clockTimer?.Start();
  RefreshSource();
  if(tabs!=null){
   if(page==0 && scene.Count>0 && modalOverlay==null){
    // Do NOT destroy and recreate the whole scene!
    // Prevents the 2-frame zoom-in / zoom-out glitch when returning from an app!
    area=1;
    selected=SourceIndex();
    UpdateFocus(false);
    WriteState(activity);
    return;
   }
   page=0;area=1;editing="";selected=SourceIndex();
   BuildPage(false);
   WriteState(activity);
  }
 }

 void OpenSettings(string activity)
 {
  CancelLongPress();
  if(reordering)StopReordering();
  clockTimer?.Start();
  page=2;area=1;selected=0;editing="";
  BuildPage(true);
  WriteState(activity);
 }

     // --- HDMI-CEC one-touch-play watcher ---
    // Panel source_type values: 13=HDMI1, 14=HDMI2 (Fire TV here), 15=HDMI3, 16=HDMI4.
    // When an external device asserts itself as active source (e.g. pressing Home on
    // the Fire TV remote) hdmicec-service updates memory/system/source_type. We poll
    // it while the launcher is in the foreground and bring that HDMI input forward.
    Tizen.NUI.Timer cecPollTimer;
    int cecLastSource = -999;
    int cecCooldownTicks = 0;
    static bool IsHdmiSource(int s){ return s >= 13 && s <= 16; }
    void BringSourceForeground(int source){
        try{
            lastSource = source;
            // already on that input (restart while the Fire TV is in front): only bring the picture back,
            // switching again makes the HDMI device lose its signal for a moment
            int cur;
            if(NativeCapabilities.GetVconfInt("memory/system/source_type", out cur) && cur == source) { DebugLog.Info("CEC", "already on source " + source + ", no switch"); try{ Window.Instance.Lower(); }catch{} }
            else NativeCapabilities.SwitchHdmiSource(source);
            try{
                var p = new System.Diagnostics.Process();
                p.StartInfo.FileName = "app_launcher";
                p.StartInfo.Arguments = "-u 5001 -s org.tizen.tv-viewer";
                p.StartInfo.UseShellExecute = false;
                p.StartInfo.CreateNoWindow = true;
                p.Start();
            }catch{}
            WriteState("cec_switch:" + source);
        }catch(Exception ex){ DebugLog.Warn("CEC", "BringSourceForeground failed for " + source, ex); }
    }
    void StartCecWatcher(){
        try{
            int cur;
            cecLastSource = NativeCapabilities.GetVconfInt("memory/system/source_type", out cur) ? cur : -999;
            // Ignore the source we resumed on for a moment so returning to the launcher
            // from an HDMI input does not immediately bounce straight back to it.
            cecCooldownTicks = 3;
            if(cecPollTimer == null){
                cecPollTimer = new Tizen.NUI.Timer(350);
                cecPollTimer.Tick += (s, e) => {
                    try{
                        int now;
                        if(NativeCapabilities.GetVconfInt("memory/system/source_type", out now)){
                            if(cecCooldownTicks > 0){
                                cecCooldownTicks--;
                                cecLastSource = now;
                                return true;
                            }
                            if(now != cecLastSource){
                                cecLastSource = now;
                                if(IsHdmiSource(now)) BringSourceForeground(now);
                            }
                        }
                    }catch{}
                    return true;
                };
            }
            cecPollTimer.Start();
            WriteState("cec_watch_start:" + cecLastSource);
        }catch(Exception ex){ DebugLog.Warn("CEC", "StartCecWatcher failed", ex); }
    }
    void StopCecWatcher(){ try{ cecPollTimer?.Stop(); }catch{} }
    // --- Auto-Rueckkehr (Nachbau des Samsung-Smart-Hub "AutoHide") ---
    // Wird Quiet Home ueber einer laufenden HDMI-Quelle geoeffnet (z.B. Fire TV),
    // bekommt der TV von der Fire-TV-Fernbedienung nichts mit. Wie der Samsung-
    // Launcher kehren wir nach kurzer Inaktivitaet der Samsung-Fernbedienung
    // automatisch zur Quelle zurueck. Jede Samsung-Taste startet den Timer neu.
    // 0 = off: a Fire TV remote key switches at once (LAN API, qh-keyrelay.sh on the Fire TV);
    // without any key Quiet Home stays and its screen saver comes after the idle time.
    const int AutoReturnMs = 0;
    Tizen.NUI.Timer autoReturnTimer;
    int autoReturnSource = -1;
    void StartAutoReturn(){
        if(AutoReturnMs <= 0){ autoReturnSource = -1; return; }
        try{
            int st;
            autoReturnSource = (NativeCapabilities.GetVconfInt("memory/system/source_type", out st) && IsHdmiSource(st)) ? st : -1;
            if(autoReturnSource < 0){ WriteState("auto_return_off"); return; }
            if(autoReturnTimer == null){
                autoReturnTimer = new Tizen.NUI.Timer((uint)AutoReturnMs);
                autoReturnTimer.Tick += (s, e) => {
                    try{
                        if(autoReturnSource >= 0 && modalOverlay == null && debugOverlay == null){
                            WriteState("auto_return:" + autoReturnSource);
                            SelectSource(autoReturnSource);
                        }
                    }catch(Exception ex){ DebugLog.Warn("AutoReturn", "tick failed", ex); }
                    return false;
                };
            }
            autoReturnTimer.Stop();
            autoReturnTimer.Start();
            WriteState("auto_return_armed:" + autoReturnSource);
        }catch(Exception ex){ DebugLog.Warn("AutoReturn", "start failed", ex); }
    }
    // Erste Samsung-Taste = "ich will ins Menue" -> Auto-Rueckkehr fuer diese
    // Menue-Sitzung komplett abschalten, damit nichts mehr blind wegspringt.
    void CancelAutoReturn(){ try{ autoReturnTimer?.Stop(); autoReturnSource = -1; }catch{} }
    void StopAutoReturn(){ try{ autoReturnTimer?.Stop(); autoReturnSource = -1; }catch{} }

    void ClaimCecActiveSource(){
        System.Threading.Tasks.Task.Run(() => {
            try{
                System.Threading.Thread.Sleep(800);
                var p = new System.Diagnostics.Process();
                p.StartInfo.FileName = "gdbus";
                p.StartInfo.Arguments = "call --timeout 3 --system --dest org.tizen.tv.hdmicec --object-path /org/tizen/tv/hdmicec --method org.tizen.tv.HdmiCec.SetActiveSource";
                p.StartInfo.UseShellExecute = false;
                p.StartInfo.RedirectStandardOutput = true;
                p.StartInfo.RedirectStandardError = true;
                p.StartInfo.CreateNoWindow = true;
                p.Start();
                var so = p.StandardOutput.ReadToEndAsync();
                var se = p.StandardError.ReadToEndAsync();
                bool done = p.WaitForExit(8000);
                string o = ((so.IsCompleted ? so.Result : "") + " " + (se.IsCompleted ? se.Result : "")).Trim();
                if(!done){ try{ p.Kill(); }catch{} }
                DebugLog.Info("CEC", "SetActiveSource done=" + done + " exit=" + (done ? p.ExitCode.ToString() : "-") + " out=" + o);
            }catch(Exception ex){ DebugLog.Warn("CEC", "SetActiveSource failed", ex); }
        });
    }

    void RefreshSource(){try{int n;if(NativeCapabilities.GetVconfInt("memory/system/source_type",out n)&&n>=13&&n<=16)lastSource=n;}catch(Exception ex){DebugLog.Warn("Source", "RefreshSource failed", ex);}}
 int SourceIndex(){return 0;}

 int ScreenWidth => (Window.Instance.WindowSize.Width > 0) ? Window.Instance.WindowSize.Width : 1920;
 int ScreenHeight => (Window.Instance.WindowSize.Height > 0) ? Window.Instance.WindowSize.Height : 1080;
 float ScaleX => ScreenWidth / 1920f;
 float ScaleY => ScreenHeight / 1080f;
 float ScaleFont => Math.Min(ScaleX, ScaleY);

 int SclX(int x) => (int)Math.Round(x * ScaleX);
 int SclY(int y) => (int)Math.Round(y * ScaleY);
 float SclF(float pt) => (float)Math.Round(pt * ScaleFont);

 View Add(View v){scene.Add(v);if(pageContainer!=null)pageContainer.Add(v);else Window.Instance.Add(v);return v;}
 View AddWindow(View v){scene.Add(v);Window.Instance.Add(v);return v;}
 View Panel(int x,int y,int w,int h,Color color,int radius=18){return Add(new View{Position2D=new Position2D(x,y),Size2D=new Size2D(w,h),BackgroundColor=color,CornerRadius=new Vector4(radius,radius,radius,radius)});}
 TextLabel Text(string text,int x,int y,int w,int h,float size,Color color,string face="Medium")
 {return (TextLabel)Add(Label(text,x,y,w,h,size,color,face));}
 TextLabel TextWindow(string text,int x,int y,int w,int h,float size,Color color,string face="Medium")
 {return (TextLabel)AddWindow(Label(text,x,y,w,h,size,color,face));}
 TextLabel Label(string text,int x,int y,int w,int h,float size,Color color,string face="Medium")
 {return new TextLabel{Text=text,Position2D=new Position2D(x,y),Size2D=new Size2D(w,h),PixelSize=size,FontFamily="Quiet Inter "+face,TextColor=color,VerticalAlignment=VerticalAlignment.Center};}

 void BuildPage(bool animate=false)
 {
  if(!animationsEnabled) animate=false;
  var stopwatch=Stopwatch.StartNew();
  if(focusAnimation!=null){focusAnimation.Stop();focusAnimation.Dispose();focusAnimation=null;}
  if(pageAnimation!=null){pageAnimation.Stop();pageAnimation.Dispose();pageAnimation=null;}
  ParkArtwork();pageArtworkCold=0;
  foreach(var v in scene){Window.Instance.Remove(v);v.Dispose();}scene.Clear();slots.Clear();
  pageContainer=null;
  Window.Instance.BackgroundColor=bg;
  wallpaperSlot=TimeOfDay.Slot(DateTime.Now);
  wallpaper=(ImageView)AddWindow(new ImageView{ResourceUrl=WallpaperUrl(wallpaperSlot),Size2D=new Size2D(ScreenWidth,ScreenHeight)});
  
  tabs=new TextLabel[3];
  string[] nav={T("inputs"), T("apps"), T("settings")};
  int curTabX = 54;
  for(int i=0; i<3; i++){
   int charCount = nav[i].Length;
   bool isWide = false;
   foreach(char c in nav[i]){
    if(c >= 0x0600) { isWide = true; break; }
   }
   int charW = isWide ? 26 : 18;
   int tabW = Math.Max(SclX(120), charCount * SclX(charW) + SclX(52));
   tabs[i] = TextWindow(nav[i], curTabX, SclY(158), tabW, SclY(68), SclF(30), muted);
   tabs[i].HorizontalAlignment = HorizontalAlignment.Center;
   curTabX += tabW + SclX(16);
  }
  clock=TextWindow(GetFormattedDate(),SclX(1180),SclY(170),SclX(660),SclY(45),SclF(24),muted);clock.HorizontalAlignment=HorizontalAlignment.End;

  pageContainer=new View{
   Size2D=new Size2D(ScreenWidth,ScreenHeight),
   Position=new Position(ScreenWidth/2f,ScreenHeight/2f,0),
   PivotPoint=new Position(0.5f,0.5f,0.5f),
   PositionUsesPivotPoint=true,
   BackgroundColor=new Color(0,0,0,0)
  };
  Window.Instance.Add(pageContainer);
  scene.Add(pageContainer);

  string pageTitle=page==0?T("home"):page==1?T("your_apps"):T("quick_settings");
  if(NativeCapabilities.IsLiteVariant)pageTitle+=" (Lite)";
  var title=TextWindow(pageTitle,SclX(76),SclY(55),SclX(1350),SclY(100),SclF(76),ink,"Display");

  if(page==0&&HomeAssistant.GlassHome){
   BuildGlassHome();
  }else if(page==0){
   // Einziges angeschlossenes Geraet: Amazon Fire TV Stick an HDMI 2 (per CEC ermittelt).
   bool haOn=HomeAssistant.Enabled;
   int heroH=haOn?SclY(318):SclY(442);
   var hero=Feature(hdmiNames[1],"hdmi:14",GetHdmiDesc(1),"feature-firetv-hero.svg",SclX(80),SclY(262),SclX(1760),heroH,"hero",!haOn);
   int ho=haOn?-SclY(30):0;
   hero.Card.Add(Label(hdmiNames[1].ToUpperInvariant(),SclX(44),SclY(52)+ho,SclX(700),SclY(40),SclF(24),new Color(.86f,.91f,1,1),"Semibold"));
   hero.Card.Add(Label("Ready to stream.",SclX(40),SclY(124)+ho,SclX(900),SclY(100),SclF(72),white,"Display"));
   hero.Card.Add(Label($"{T("switch_to")} HDMI 2",SclX(46),SclY(246)+ho*2,SclX(500),SclY(48),SclF(30),new Color(.88f,.93f,1,1)));
   if(haOn)BuildHaSection();
   Add(new ImageView{ResourceUrl=Root+(darkMode?"glass-shelf-dark.svg":"glass-shelf.svg"),Position2D=new Position2D(0,SclY(784)),Size2D=new Size2D(ScreenWidth,SclY(280))});
   Dock("Netflix","app:org.tizen.netflix-app","netflix",0);
   Dock("YouTube","app:9Ur5IzDKqV.TizenYouTube","youtube",1);
   Dock("Prime Video","app:org.tizen.primevideo","lib-prime",2);
   Dock("Disney+","app:fiZNCxMSEA.hotstar","disney",3);
   Dock("Apple TV","app:com.samsung.tv.aria-video","lib-appletv",4);
   Dock("Spotify","app:rJeHak5zRg.Spotify","lib-spotify",5);
  }else if(page==1){
   BuildLibrary();
  }else{
   RefreshSettings();
   var row0=new List<(string title,string action,string desc,string icon)>();
   if(NativeCapabilities.HasVolume)row0.Add((T("volume"),"volume",T("volume_desc"),"volume"));
   if(NativeCapabilities.HasBrightness)row0.Add((T("brightness"),"brightness",T("brightness_desc"),"brightness"));
   if(NativeCapabilities.HasGameMode)row0.Add((T("game_mode"),"game-mode",T("game_mode_desc"),"game"));
   if(NativeCapabilities.HasSleepTimer)row0.Add((T("sleep_timer"),"sleeptimer",T("sleep_timer_desc"),"sleep"));

   var row1=new List<(string title,string action,string desc,string icon)>();
   if(NativeCapabilities.HasMute)row1.Add((T("sound"),"mute",T("mute_desc"),"mute"));
   if(NativeCapabilities.HasControllers)row1.Add((T("controllers"),"controllers",T("controllers_desc"),"controller"));
   row1.Add(("Sound output","audio","Speakers, soundbar or Bluetooth","volume"));
   if(NativeCapabilities.HasAdvancedSettings)row1.Add((T("advanced"),"app:org.tizen.menu",T("advanced_desc"),"settings"));

   if(row0.Count==0&&row1.Count>0){
    row0=row1;
    row1=new List<(string title,string action,string desc,string icon)>();
   }

   for(int i=0;i<row0.Count;i++)SettingsTile(row0[i].title,row0[i].action,row0[i].desc,row0[i].icon,i,0);
   for(int i=0;i<row1.Count;i++)SettingsTile(row1[i].title,row1[i].action,row1[i].desc,row1[i].icon,i,1);
  }

  var animContainer=pageContainer;
  pageContainer=null;

  Toolbar("Wi-Fi","network","wifi",0,"Wi-Fi · Connection setup");
  // Slot 1: Launcher Settings (Wrench icon)
  Toolbar(T("launcher_settings"),"modal:settings","wrench",1,T("launcher_settings_desc"));
  Toolbar(T("settings"),"app:org.tizen.menu","settings",2,T("advanced"));
  Toolbar(darkMode?"Dark Mode":"Light Mode","toggle:theme",darkMode?"moon":"sun",3);
  toolbarHint=TextWindow("",SclX(1400),SclY(170),SclX(440),SclY(45),SclF(24),ink);toolbarHint.HorizontalAlignment=HorizontalAlignment.End;
  detail=TextWindow("",SclX(80),SclY(1030),SclX(1320),SclY(35),SclF(20),muted);
  notice=TextWindow("",SclX(80),SclY(1008),SclX(1760),SclY(34),SclF(22),accent);
  var hint=TextWindow(reordering?T("reorder_hint"):page==1?(AppLibrary.PageCount(library.Count)<=1?T("back_to_home")+" · Select to open":libraryPage+1<AppLibrary.PageCount(library.Count)?"Down for more apps · "+T("back_to_home"):"Up for previous apps · "+T("back_to_home")):T("back_to_input"),SclX(1310),SclY(1030),SclX(530),SclY(35),SclF(20),muted);hint.HorizontalAlignment=HorizontalAlignment.End;

  if(GlassActive){
   foreach(var t in tabs)t.Opacity=0;
   title.Opacity=0;clock.Opacity=0;hint.Opacity=0;
   foreach(var sl in slots)if(sl.Row==-1)sl.Card.Opacity=0;
  }
  RebuildRowCache();lastFocusedSlot=-1;
  selected=Math.Max(0,Math.Min(selected,slots.Count-1));UpdateFocus(false);

  if(animate){
   animContainer.Opacity=0.0f;
   animContainer.Scale=new Vector3(0.982f,0.982f,1.0f);
   animContainer.Position=new Position(ScreenWidth/2f,ScreenHeight/2f+SclY(24),0);
   if(!GlassActive)title.Opacity=0.0f;
   title.Position=new Position(SclX(76),SclY(55)+SclY(4),0);
   pageAnimation=new Animation(230);
   pageAnimation.AnimateTo(animContainer,"Opacity",1.0f,new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut));
   pageAnimation.AnimateTo(animContainer,"Scale",new Vector3(1.0f,1.0f,1.0f),new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut));
   pageAnimation.AnimateTo(animContainer,"Position",new Position(ScreenWidth/2f,ScreenHeight/2f,0),new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut));
   if(!GlassActive)pageAnimation.AnimateTo(title,"Opacity",1.0f,new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut));
   pageAnimation.AnimateTo(title,"Position",new Position(SclX(76),SclY(55),0),new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut));
   pageAnimation.Play();
  }

  buildMilliseconds=stopwatch.ElapsedMilliseconds;WriteState("page_ready");
 }

 void BuildLibrary()
 {
  if(library.Count==0){Text("Apps could not be loaded.",SclX(80),SclY(300),SclX(1500),SclY(70),SclF(32),ink);return;}
  int totalPages = AppLibrary.PageCount(library.Count);
  libraryPage=Math.Clamp(libraryPage,0,totalPages-1);
  int start=libraryPage*AppLibrary.PageSize,count=AppLibrary.VisibleCount(library.Count,libraryPage);
  for(int i=0;i<count;i++)
  {
   var app=library[start+i];
   int w=SclX(328),h=SclY(184);
   int x=SclX(80)+(i%5)*SclX(358),y=SclY(266)+(i/5)*SclY(245);
   var shadow=Add(new ImageView{ResourceUrl=Root+"shadow-app.svg",Position2D=new Position2D(x-SclX(24),y-SclY(10)),Size2D=new Size2D(w+SclX(48),h+SclY(64))});
   var card=Panel(x+w/2,y+h/2,w,h,HexColor(app.Background),SclX(24));
   card.PivotPoint=new Position(.5f,.5f,.5f);card.PositionUsesPivotPoint=true;
   AddAppArtwork(card,app,w,h);
   var ring=new View{Size2D=new Size2D(w,h),BackgroundColor=new Color(0,0,0,0),CornerRadius=new Vector4(SclX(24),SclX(24),SclX(24),SclX(24)),BorderlineWidth=SclX(4),BorderlineOffset=-1.0f,BorderlineColor=accent,Opacity=0};
   card.Add(ring);
   slots.Add(new Slot{Card=card,Shadow=shadow,FocusRing=ring,Label=null,Name=app.Name,Action="app:"+app.Id,Description=app.Description,Row=i/5,X=x,Y=y,W=w,H=h});
  }
  Text(library.FindAll(a=>!a.Utility).Count+" apps",SclX(80),SclY(218),SclX(500),SclY(30),SclF(21),muted);
  
  // Pagination Dots / Slider Indicator: Only active if more than 1 page exists!
  if(totalPages > 1){
   int dotSpacing = SclX(22);
   int dotWidth = SclX(10);
   int activeWidth = SclX(26);
   int totalW = (totalPages - 1) * (dotWidth + dotSpacing) + activeWidth;
   int startX = SclX(1840) - totalW;
   for(int p = 0; p < totalPages; p++){
    bool isActive = p == libraryPage;
    int currW = isActive ? activeWidth : dotWidth;
    var dot = Add(new View{
     Position2D = new Position2D(startX, SclY(226)),
     Size2D = new Size2D(currW, SclY(10)),
     BackgroundColor = isActive ? accent : (darkMode ? new Color(1,1,1,0.25f) : new Color(0,0,0,0.25f)),
     CornerRadius = new Vector4(SclX(5), SclX(5), SclX(5), SclX(5))
    });
    startX += currW + SclX(12);
   }
  }
 }

 void PlayTick()
 {
  if(!soundEnabled)return;
  try{
   if(File.Exists("/usr/share/feedback/sound/operation/move.wav"))
    NativeCapabilities.PlayKeySound("/usr/share/feedback/sound/operation/move.wav", 0);
   else if(File.Exists(Root+"click.wav"))
    NativeCapabilities.PlayKeySound(Root+"click.wav", 0);
  }catch(Exception ex){
   DebugLog.Warn("Sound", "PlayTick sound failed", ex);
  }
 }

 Color HexColor(string hex)
 {
  try{int n=Convert.ToInt32(hex.TrimStart('#'),16);return new Color(((n>>16)&255)/255f,((n>>8)&255)/255f,(n&255)/255f,1);}
  catch(Exception ex){DebugLog.Warn("Color", "HexColor failed for " + hex, ex);return white;}
 }

 void AddAppArtwork(View card,LibraryApp app,int w,int h)
 {
  if(!app.Utility){
   var cached=GetArtwork(app,w,h);
   if(cached.Image.LoadingStatus!=ImageView.LoadingStatusType.Ready)pageArtworkCold++;
   cached.Parent.Remove(cached.Image);card.Add(cached.Image);cached.Parent=card;
  }
  if(app.Utility){
   card.Add(new View{Position2D=new Position2D(w/2-SclX(28),h/2-SclY(2)),Size2D=new Size2D(SclX(56),SclY(4)),BackgroundColor=ink});
   card.Add(new View{Position2D=new Position2D(w/2-SclX(2),h/2-SclY(28)),Size2D=new Size2D(SclX(4),SclY(56)),BackgroundColor=ink});
  }
 }

 void PreloadArtwork()
 {
  artworkPreloadRoot=new View{Size2D=new Size2D(ScreenWidth,ScreenHeight),Opacity=0};
  Window.Instance.Add(artworkPreloadRoot);
  PreloadFeature("feature-firetv-hero.svg",SclX(1760),SclY(442));
  string[] quickIcons={"volume","brightness","game","sleep","mute","controller","network","settings"};
  foreach(var icon in quickIcons){
   var img=new ImageView{ResourceUrl=Root+"quick-"+icon+".png",Size2D=new Size2D(SclX(410),SclY(286)),DesiredWidth=SclX(820),DesiredHeight=SclY(572),ReleasePolicy=ReleasePolicyType.Never,CornerRadius=new Vector4(SclX(24),SclX(24),SclX(24),SclX(24))};
   quickCache[icon]=img;
   artworkPreloadRoot.Add(img);
  }
  foreach(var app in library)if(!app.Utility)GetArtwork(app,SclX(328),SclY(184));
  foreach(var id in new[]{"org.tizen.netflix-app","com.samsung.tv.cobalt-yt","org.tizen.primevideo"}){
   var app=library.Find(a=>a.Id==id);if(app!=null)GetArtwork(app,SclX(253),SclY(126));
  }
 }

 CachedArtwork GetArtwork(LibraryApp app,int w,int h)
 {
  string key=app.Id+"@"+w+"x"+h;
  if(artworkCache.TryGetValue(key,out var cached))return cached;
  bool cover=app.Fit=="cover",full=cover||app.Fit=="contain-full";
  int iw=full?w:w-SclX(54),ih=full?h:h-SclY(40);var crop=app.Crop;
  float cropWidth=crop==null?1:crop[2],cropHeight=crop==null?1:crop[3];
  var image=new ImageView{
   Position2D=new Position2D((w-iw)/2,(h-ih)/2),Size2D=new Size2D(iw,ih),
   FittingMode=cover?FittingModeType.ScaleToFill:FittingModeType.ShrinkToFit,
   DesiredWidth=(int)Math.Ceiling(iw*2/cropWidth),DesiredHeight=(int)Math.Ceiling(ih*2/cropHeight),
   ReleasePolicy=ReleasePolicyType.Destroyed,CornerRadius=new Vector4(SclX(24),SclX(24),SclX(24),SclX(24))};
  if(crop!=null)image.PixelArea=new RelativeVector4(crop[0],crop[1],crop[2],crop[3]);
  cached=new CachedArtwork{Image=image,Parent=artworkPreloadRoot};
  artworkCache.Add(key,cached);artworkViewsCreated++;
  image.ResourceReady+=(s,e)=>{artworkReadyCount++;WriteState("artwork_ready");};
  string _assetUrl=Root+app.Asset;
   try{string _assetDisk=System.IO.Path.Combine("/opt/usr/apps/com.samsung.tv.weather-viewer/res/quiet-home",(app.Asset??"").TrimStart('/','\\'));if(!System.IO.File.Exists(_assetDisk)){int _h=Math.Abs((app.Id??app.Name??"").GetHashCode())%11;string _ph="/opt/usr/apps/com.samsung.tv.weather-viewer/res/quiet-home/placeholders/card-"+_h+".svg";if(System.IO.File.Exists(_ph))_assetUrl="file://"+_ph;}}catch{}
   artworkPreloadRoot.Add(image);image.ResourceUrl=_assetUrl;
  return cached;
 }

 void PreloadFeature(string asset,int w,int h)
 {
  string key=asset+"@"+w+"x"+h;
  if(!featureCache.ContainsKey(key)){
   var img=new ImageView{ResourceUrl=Root+asset,Size2D=new Size2D(w,h),DesiredWidth=w*2,DesiredHeight=h*2,ReleasePolicy=ReleasePolicyType.Never,CornerRadius=new Vector4(SclX(28),SclX(28),SclX(28),SclX(28))};
   featureCache[key]=img;
   artworkPreloadRoot.Add(img);
  }
 }

 void ParkArtwork()
 {
  foreach(var cached in artworkCache.Values)if(cached.Parent!=artworkPreloadRoot){
   cached.Parent.Remove(cached.Image);artworkPreloadRoot.Add(cached.Image);cached.Parent=artworkPreloadRoot;
  }
  foreach(var img in featureCache.Values){
   if(img.GetParent()!=null&&img.GetParent()!=artworkPreloadRoot){
    img.GetParent().Remove(img);artworkPreloadRoot.Add(img);
   }
  }
  foreach(var img in quickCache.Values){
   if(img.GetParent()!=null&&img.GetParent()!=artworkPreloadRoot){
    img.GetParent().Remove(img);artworkPreloadRoot.Add(img);
   }
  }
 }

 int ArtworkReadyCount()
 {
  int count=0;foreach(var cached in artworkCache.Values)
   if(cached.Image.LoadingStatus==ImageView.LoadingStatusType.Ready)count++;
  return count;
 }

 string ArtworkPending()
 {
  var pending=new List<string>();
  foreach(var entry in artworkCache)
   if(entry.Value.Image.LoadingStatus!=ImageView.LoadingStatusType.Ready)
    pending.Add(entry.Key+":"+entry.Value.Image.LoadingStatus);
  return string.Join(";",pending);
 }

 Slot Feature(string label,string action,string description,string asset,int x,int y,int w,int h,string type,bool caption=true)
 {
  var shadow=Add(new ImageView{ResourceUrl=Root+"shadow-"+type+".svg",Position2D=new Position2D(x-SclX(24),y-SclY(14)),Size2D=new Size2D(w+SclX(48),h+SclY(64))});
  var card=Panel(x+w/2,y+h/2,w,h,new Color(0,0,0,0),SclX(28));card.PivotPoint=new Position(.5f,.5f,.5f);card.PositionUsesPivotPoint=true;
  string key=asset+"@"+w+"x"+h;
  if(!featureCache.TryGetValue(key,out var img)){
   img=new ImageView{ResourceUrl=Root+asset,Size2D=new Size2D(w,h),FittingMode=FittingModeType.ScaleToFill};
   featureCache[key]=img;
  }else{
   if(img.GetParent()!=null)img.GetParent().Remove(img);
   img.Size2D=new Size2D(w,h);
  }
  // Art is 1760x442; a shorter card shows the vertical middle instead of squashing it.
  float artH=w*442f/1760f;
  if(type=="hero"&&h<artH-1){float frac=h/artH;img.PixelArea=new RelativeVector4(0,(1-frac)/2,1,frac);}
  else img.PixelArea=new RelativeVector4(0,0,1,1);
  card.Add(img);
  var ring=new View{Size2D=new Size2D(w,h),BackgroundColor=new Color(0,0,0,0),CornerRadius=new Vector4(SclX(28),SclX(28),SclX(28),SclX(28)),BorderlineWidth=SclX(4),BorderlineOffset=-1.0f,BorderlineColor=accent,Opacity=0};
  card.Add(ring);
  TextLabel nameLabel=null,descLabel=null;
  if(caption){
   nameLabel=Text(label,x+SclX(4),y+h+SclY(16),w-SclX(8),SclY(36),SclF(28),captionMuted,"Semibold");
   descLabel=Text(description,x+SclX(4),y+h+SclY(52),w-SclX(8),SclY(30),SclF(21),descMuted);
  }
  var slot=new Slot{Card=card,Shadow=shadow,FocusRing=ring,Label=nameLabel,Desc=descLabel,Name=label,Action=action,Description=description,Row=0,X=x,Y=y,W=w,H=h};
  slots.Add(slot);
  return slot;
 }

 void Dock(string label,string action,string asset,int n)
 {
  int dockW=SclX(253),dockH=SclY(126);
  int x=SclX(80)+n*(dockW+SclX(48));
  var shadow=Add(new ImageView{ResourceUrl=Root+"shadow-dock.svg",Position2D=new Position2D(x-SclX(24),SclY(842)),Size2D=new Size2D(SclX(301),SclY(190))});
  var card=Panel(x+dockW/2,SclY(854)+dockH/2,dockW,dockH,new Color(0,0,0,0),SclX(22));card.PivotPoint=new Position(.5f,.5f,.5f);card.PositionUsesPivotPoint=true;
  string dockSvg=Root+"free-dock-"+asset+".svg";
  string dockPng=Root+"free-dock-"+asset+".png";
  if(File.Exists(dockPng)){
   card.Add(new ImageView{ResourceUrl=dockPng,Size2D=new Size2D(dockW,dockH),FittingMode=FittingModeType.ScaleToFill});
  }else if(File.Exists(dockSvg)){
   card.Add(new ImageView{ResourceUrl=dockSvg,Size2D=new Size2D(dockW,dockH)});
  }else{
   var official=library.Find(a=>a.Id==action.Substring(action.IndexOf(':')+1));
   if(official!=null){card.BackgroundColor=HexColor(official.Background);AddAppArtwork(card,official,dockW,dockH);}
   else card.Add(new ImageView{ResourceUrl=dockSvg,Size2D=new Size2D(dockW,dockH)});
  }
  var ring=new View{Size2D=new Size2D(dockW,dockH),BackgroundColor=new Color(0,0,0,0),CornerRadius=new Vector4(SclX(22),SclX(22),SclX(22),SclX(22)),BorderlineWidth=SclX(4),BorderlineOffset=-1.0f,BorderlineColor=accent,Opacity=0};
  card.Add(ring);
  slots.Add(new Slot{Card=card,Shadow=shadow,FocusRing=ring,Label=null,Name=label,Action=action,Description=label,Row=HomeAssistant.Enabled?2:1,X=x,Y=SclY(854),W=dockW,H=dockH,FocusScale=1.20f});
 }

 void SettingsTile(string title,string action,string description,string icon,int col,int row)
 {
  int w=SclX(410),h=SclY(286);
  int x=SclX(80)+col*SclX(450),y=SclY(262)+row*SclY(332);
  var card=Panel(x+w/2,y+h/2,w,h,new Color(0,0,0,0),SclX(24));card.PivotPoint=new Position(.5f,.5f,.5f);card.PositionUsesPivotPoint=true;
  if(!quickCache.TryGetValue(icon,out var tileImg)){
   tileImg=new ImageView{ResourceUrl=Root+"quick-"+icon+".png",Size2D=new Size2D(w,h),DesiredWidth=820,DesiredHeight=572,ReleasePolicy=ReleasePolicyType.Never,CornerRadius=new Vector4(SclX(24),SclX(24),SclX(24),SclX(24))};
   quickCache[icon]=tileImg;
  }else{
   if(tileImg.GetParent()!=null)tileImg.GetParent().Remove(tileImg);
  }
  card.Add(tileImg);
  card.Add(Label(title,SclX(26),SclY(25),SclX(348),SclY(42),SclF(29),white,"Semibold"));
  var valLabel=Label(SettingDisplay(action),SclX(26),SclY(146),SclX(358),SclY(56),SclF(38),white,"Display");card.Add(valLabel);
  var descLabel=Label(description,SclX(26),SclY(226),SclX(370),SclY(34),SclF(20),new Color(.95f,.96f,1,1));card.Add(descLabel);
  var ring=new View{Size2D=new Size2D(w,h),BackgroundColor=new Color(0,0,0,0),CornerRadius=new Vector4(SclX(24),SclX(24),SclX(24),SclX(24)),BorderlineWidth=SclX(4),BorderlineOffset=-1.0f,BorderlineColor=accent,Opacity=0};
  card.Add(ring);
  slots.Add(new Slot{Card=card,Shadow=null,FocusRing=ring,Label=valLabel,Desc=descLabel,Name=title,Action=action,Description=description,Row=row,X=x,Y=y,W=w,H=h});
 }

 string SettingDisplay(string action)
 {
  if(action=="volume")return currentVolume<0?T("unavailable"):currentVolume+"%";
  if(action=="brightness")return CanEdit("brightness")?SettingValue("brightness"):T("unavailable");
  if(action=="game-mode")return CanEdit("game-mode")?(SettingValue("game-mode")=="1"?T("on"):T("off")):T("unavailable");
  if(action=="sleeptimer")return CanEdit("sleeptimer")?(SettingValue("sleeptimer")=="0"?T("off"):SettingValue("sleeptimer")+" min"):T("unavailable");
  if(action=="mute")return currentMute<0?T("unavailable"):currentMute==1?T("muted"):T("sound_on");
  if(action=="audio")return AudioOutput.NameOf(AudioOutput.Current());
  return "";
 }

 void Toolbar(string label,string action,string icon,int n,string description="")
 {
  int tbSize=SclX(68);
  int x=SclX(1508)+n*SclX(88);
  var card=Panel(x+tbSize/2,SclY(103),tbSize,tbSize,new Color(0,0,0,0),tbSize/2);card.PivotPoint=new Position(.5f,.5f,.5f);card.PositionUsesPivotPoint=true;
  card.Add(new ImageView{ResourceUrl=Root+(darkMode?"glass-button-dark.svg":"glass-button.svg"),Position2D=new Position2D(-SclX(16),-SclY(16)),Size2D=new Size2D(SclX(100),SclY(112))});
  card.Add(new ImageView{ResourceUrl=Root+"symbol-"+icon+".png",Color=ink,Position2D=new Position2D(SclX(19),SclY(19)),Size2D=new Size2D(SclX(30),SclY(30))});
  var ring=new View{Size2D=new Size2D(tbSize,tbSize),BackgroundColor=new Color(0,0,0,0),CornerRadius=new Vector4(tbSize/2,tbSize/2,tbSize/2,tbSize/2),BorderlineWidth=3,BorderlineOffset=-1.0f,BorderlineColor=accent,Opacity=0};
  card.Add(ring);
  slots.Add(new Slot{Card=card,FocusRing=ring,Name=label,Action=action,Description=string.IsNullOrEmpty(description)?label:description,Row=-1,X=x,Y=SclY(69),W=tbSize,H=tbSize});
 }

 void RebuildRowCache()
 {
  rowCache.Clear();
  for(int i=0;i<slots.Count;i++){
   int r=slots[i].Row;
   if(!rowCache.TryGetValue(r,out var list)){list=new List<int>();rowCache[r]=list;}
   list.Add(i);
  }
 }

 List<int> Row(int row){return rowCache.TryGetValue(row,out var list)?list:emptyRow;}

 void UpdateFocus(bool animate=true)
 {
  if(!animationsEnabled) animate=false;
  if(focusAnimation!=null){focusAnimation.Stop();focusAnimation.Dispose();focusAnimation=null;}
  if(animate){focusAnimation=new Animation(180);PlayTick();}
  for(int i=0;i<3;i++){
   tabs[i].TextColor=i==page?ink:muted;
   tabs[i].FontFamily="Quiet Inter "+(i==page?"Semibold":"Medium");
   tabs[i].BackgroundColor=area==0&&i==page?(darkMode?new Color(1,1,1,0.18f):new Color(1,1,1,0.7f)):new Color(0,0,0,0);
   tabs[i].CornerRadius=new Vector4(34,34,34,34);
  }
  int curFocused = area != 0 ? selected : -1;
  if(animate && lastFocusedSlot >= 0 && lastFocusedSlot < slots.Count && lastFocusedSlot != curFocused){
   var prev = slots[lastFocusedSlot];
   focusAnimation.AnimateTo(prev.Card,"Scale",new Vector3(1,1,1));
   focusAnimation.AnimateTo(prev.Card,"Position",new Position(prev.X+prev.W/2f,prev.Y+prev.H/2f,0));
   if(prev.Shadow!=null)prev.Shadow.Opacity=darkMode?0.35f:0.55f;
   if(prev.FocusRing!=null){prev.FocusRing.Opacity=0;prev.FocusRing.BorderlineColor=accent;prev.FocusRing.BorderlineWidth=4;}
   if(prev.Label!=null&&page!=2)prev.Label.TextColor=captionMuted;
   if(prev.Desc!=null&&page!=2)prev.Desc.TextColor=descMuted;
  }
  if(curFocused >= 0 && curFocused < slots.Count){
   var cur = slots[curFocused];
   float scale=cur.FocusScale>0?cur.FocusScale:page==1&&cur.Row>=0?(reordering?1.10f:1.055f):page==2&&cur.Row>=0?1.035f:cur.Row==0?1.05f:cur.Row==1?1.20f:1.10f;
   var pos=new Position(cur.X+cur.W/2f,cur.Y+cur.H/2f-((cur.Row==0||page==1&&cur.Row>=0)?5:0),0);
   if(animate){
    focusAnimation.AnimateTo(cur.Card,"Scale",new Vector3(scale,scale,1));
    focusAnimation.AnimateTo(cur.Card,"Position",pos);
   }else{
    cur.Card.Scale=new Vector3(scale,scale,1);cur.Card.Position=pos;
   }
   if(cur.Shadow!=null)cur.Shadow.Opacity=1;
   if(cur.FocusRing!=null){
    cur.FocusRing.Opacity=1;
    cur.FocusRing.BorderlineColor=reordering?reorderColor:accent;
    cur.FocusRing.BorderlineWidth=reordering?SclX(6):SclX(4);
    cur.FocusRing.RaiseToTop();
   }
   if(cur.Label!=null&&page!=2)cur.Label.TextColor=ink;
   if(cur.Desc!=null&&page!=2)cur.Desc.TextColor=ink;
   cur.Card.RaiseToTop();
  }
  if(!animate){
   for(int i=0;i<slots.Count;i++){
    if(i==curFocused)continue;
    var s=slots[i];
    s.Card.Scale=new Vector3(1,1,1);
    s.Card.Position=new Position(s.X+s.W/2f,s.Y+s.H/2f,0);
    if(s.Shadow!=null)s.Shadow.Opacity=darkMode?0.35f:0.55f;
    if(s.FocusRing!=null){s.FocusRing.Opacity=0;s.FocusRing.BorderlineColor=accent;s.FocusRing.BorderlineWidth=4;}
    if(s.Label!=null&&page!=2)s.Label.TextColor=captionMuted;
    if(s.Desc!=null&&page!=2)s.Desc.TextColor=descMuted;
   }
  }
  lastFocusedSlot = curFocused;
  if(focusAnimation!=null)focusAnimation.Play();

  if(area==AreaToolbar){
   toolbarHint.Text="";
   detail.Text="";
  }else if(area==0){
   toolbarHint.Text="";
   detail.Text=page==0?T("inputs")+" · Direct HDMI switching":page==1?T("apps")+" · Installed streaming apps":T("settings")+" · Quick configuration";
  }else if(curFocused>=0&&curFocused<slots.Count){
   toolbarHint.Text="";
   detail.Text=slots[curFocused].Description;
  }
  if(page==2){
   foreach(var s in slots){
    if(s.Row<0||s.Label==null)continue;
    if(s.Action=="volume")s.Label.Text=SettingDisplay("volume");
    else if(s.Action=="brightness")s.Label.Text=SettingDisplay("brightness");
    else if(s.Action=="game-mode")s.Label.Text=SettingDisplay("game-mode");
    else if(s.Action=="sleeptimer")s.Label.Text=SettingDisplay("sleeptimer");
    else if(s.Action=="mute")s.Label.Text=currentMute<0?T("unavailable"):currentMute==1?T("muted"):T("sound_on");
    else if(s.Action=="controllers")s.Label.Text=T("pair_controller");
    else if(s.Action=="network")s.Label.Text=T("connections");
    else if(s.Action=="audio")s.Label.Text=SettingDisplay("audio");
    else if(s.Action=="app:org.tizen.menu")s.Label.Text=T("all_settings");
   }
  }
  if(reordering&&curFocused>=0&&curFocused<slots.Count)notice.Text=T("reorder_hint");
  if(editing!="")detail.Text="Left / Right to adjust "+editing+" · Select or Back to finish";
  GlassFocusStyle();
  WriteState("focus");
 }

 volatile bool popupModal;
 void OnKey(object sender,Window.KeyEventArgs e)
 {
  if(e.Key==null)return;
  // a key while hidden after a background start: the user wants Quiet Home
  if(startHidden&&Environment.TickCount64>=bgUntil){Reveal();try{Window.Instance.Raise();}catch{}}
  if(popupModal)return;
  string k=e.Key.KeyPressedName;
  var state=e.Key.State;
  if(state==Key.StateType.Down)CancelAutoReturn();
  if(web!=null){
   if(state==Key.StateType.Down){DebugLog.Info("Web","window key "+k);lastActivityAt=Environment.TickCount64;CancelAutoReturn();if(dimmed)Undim();}
   if(!webPermanent&&state==Key.StateType.Down&&(k=="XF86Back"||k=="Back"||k=="Escape"||k=="XF86Exit"))CloseWeb();
   return;
  }
  if(state==Key.StateType.Down){lastActivityAt=Environment.TickCount64;if(dimmed){Undim();return;}}
  if(audioPicker!=null){
   if(state==Key.StateType.Down&&audioPicker.HandleKey(k,()=>{RefreshSettings();UpdateFocus(false);}))CloseAudioPicker();
   return;
  }

  if(debugOverlay!=null){
   if(state==Key.StateType.Down&&(k=="XF86Back"||k=="Back"||k=="Escape"||k=="Return"||k=="KP_Enter"||k=="XF86Info"||k=="Info"||k=="d"||k=="D"||k=="0"||k=="MediaPlayPause"||k=="Play")){
    ToggleDebugLogView();
   }
   return;
  }

  if(state==Key.StateType.Down&&(k=="XF86Info"||k=="Info"||k=="d"||k=="D"||k=="0"||k=="MediaPlayPause"||k=="Play")){
   ToggleDebugLogView();
   return;
  }

  if(modalOverlay!=null){
   if(state==Key.StateType.Down)HandleModalKey(k);
   return;
  }

  if(state==Key.StateType.Up){
   HandleKeyUp(k);
   return;
  }

  if(state!=Key.StateType.Down)return;

  if((k=="Return"||k=="KP_Enter")&&(waitingForLongPress||longPressTriggered))return;

  long now=Environment.TickCount64;if(k==lastKey&&now-lastKeyAt<180)return;lastKey=k;lastKeyAt=now;
  try{
   if(k=="XF86Home"){CancelLongPress();if(reordering)StopReordering();Home("home_key");return;}
   if(k=="XF86SysMenu"||k=="XF86More"){CancelLongPress();if(reordering)StopReordering();OpenSettings("settings_key");return;}
   if(page==1&&HandleLibraryKey(k))return;
   if(editing!=""){if(k=="Left"||k=="Right"){int d=k=="Left"?-1:1;if(editing=="volume")ChangeVolume(d);else ChangeBrightness(d);}else if(k=="Return"||k=="KP_Enter"||k=="XF86Back"||k=="Back"||k=="Escape"){editing="";UpdateFocus();}return;}
   if(k=="Up"){
    if(area>=2&&area!=AreaToolbar){
     int target=area-1;while(target>=1&&Row(target-1).Count==0)target--;
     if(target>=1){MoveToRow(target);}else area=0;
    }
    else if(area==1){if(!GlassActive)area=0;}
    else if(area==0){area=AreaToolbar;var r=Row(-1);selected=r.Count>0?r[Math.Min(page,r.Count-1)]:0;}
    UpdateFocus();
   }
   else if(k=="Down"){
    if(area==AreaToolbar){area=0;}
    else if(area==0){area=1;selected=Row(0).Count>0?Row(0)[0]:0;}
    else if(area>=1){
     int target=area+1;while(target<=6&&Row(target-1).Count==0)target++;
     if(target<=6)MoveToRow(target);
    }
    UpdateFocus();
   }
   else if((k=="XF86RaiseChannel"||k=="XF86LowerChannel"||k=="ChannelUp"||k=="ChannelDown")&&area>=1&&area!=AreaToolbar&&selected>=0&&selected<slots.Count&&slots[selected].Entity!=null){
    HomeAssistant.Act(slots[selected].Entity,(k=="XF86RaiseChannel"||k=="ChannelUp")?"up":"down");
   }
   else if(k=="Left"||k=="Right"){
    int d=k=="Left"?-1:1;
    if(area==0){
     int next=page+d;
     if(next<0||next>2){area=AreaToolbar;var r=Row(-1);selected=r[next<0?r.Count-1:0];UpdateFocus();}
     else{page=next;selected=0;PlayTick();BuildPage(true);}
    }
    else if(area==AreaToolbar){
     var r=Row(-1);int n=r.IndexOf(selected)+d;
     if(n<0||n>=r.Count){area=0;page=n<0?2:0;selected=0;PlayTick();BuildPage(true);}
     else{selected=r[n];UpdateFocus();}
    }
    else{var r=Row(area-1);if(r.Count>0){int n=r.IndexOf(selected);selected=r[(n+d+r.Count)%r.Count];}UpdateFocus();}
   }
   else if(k=="Return"||k=="KP_Enter"){if(area==0){area=1;selected=0;UpdateFocus();}else Activate();}
   else if(k=="XF86Back"||k=="Back"||k=="Escape"||k=="XF86Exit")SelectSource(lastSource);
  }catch(Exception ex){DebugLog.Error("Key", "OnKey error for " + k, ex);ShowError(ex.Message);}
 }

 void HandleKeyUp(string k)
 {
  if(k!="Return"&&k!="KP_Enter")return;
  if(waitingForLongPress){
   waitingForLongPress=false;
   if(longPressTimer!=null){longPressTimer.Stop();longPressTimer.Dispose();longPressTimer=null;}
   Activate();
   return;
  }
  if(longPressTriggered){
   longPressTriggered=false;
   return;
  }
 }

 void CancelLongPress()
 {
  if(waitingForLongPress){
   waitingForLongPress=false;
   if(longPressTimer!=null){longPressTimer.Stop();longPressTimer.Dispose();longPressTimer=null;}
  }
 }

 void StartReordering()
 {
  if(page!=1||area!=1||slots.Count==0||selected<0||selected>=slots.Count)return;
  reordering=true;
  PlayTick();
  UpdateFocus(false);
  notice.Text=T("reorder_hint");
  WriteState("reorder_start");
 }

 void StopReordering()
 {
  if(!reordering)return;
  reordering=false;
  SaveLibrary();
  PlayTick();
  UpdateFocus(false);
  string name=selected>=0&&selected<slots.Count?slots[selected].Name:"App";
  notice.Text=$"Posición guardada: {name}";
  WriteState("reorder_done");
 }

 void SaveLibrary()
 {
  try{
   AppLibrary.Save(AppsDataPath, library);
  }catch(Exception ex){
   DebugLog.Error("Library", "SaveLibrary failed", ex);
   ShowError("Save apps failed: " + ex.Message);
  }
 }

 bool HandleLibraryKey(string k)
 {
  if(area==1&&(k=="Return"||k=="KP_Enter")){
   if(reordering){
    StopReordering();
    return true;
   }
   waitingForLongPress=true;
   longPressTriggered=false;
   if(longPressTimer!=null){longPressTimer.Stop();longPressTimer.Dispose();}
   longPressTimer=new Tizen.NUI.Timer(500);
   longPressTimer.Tick+=(s,e)=>{
    waitingForLongPress=false;
    longPressTriggered=true;
    StartReordering();
    return false;
   };
   longPressTimer.Start();
   return true;
  }

  if(reordering){
   if(k=="XF86Back"||k=="Back"||k=="Escape"){
    StopReordering();
    return true;
   }
   string moveKey=k=="Left"?"Left":k=="Right"?"Right":k=="Up"?"Up":k=="Down"?"Down":"";
   if(string.IsNullOrEmpty(moveKey))return true;
   int curIdx=libraryPage*AppLibrary.PageSize+selected;
   int next=AppLibrary.Move(library.Count,curIdx,moveKey);
   if(next>=0&&next!=curIdx){
    int targetSlot=next%AppLibrary.PageSize;
    var temp=library[curIdx];
    library[curIdx]=library[next];
    library[next]=temp;
    SaveLibrary();
    int nextPage=next/AppLibrary.PageSize;
    selected=next%AppLibrary.PageSize;
    libraryPage=nextPage;
    PlayTick();
    BuildPage(false);
    UpdateFocus(false);
    notice.Text=T("reorder_hint");
   }
   return true;
  }

  if(k=="Up"||k=="Down"||k=="Left"||k=="Right"){
   string key=k;
   if(area!=1)return false;
   int curCol=selected%5;int curRow=selected/5;
   if(k=="Up"&&curRow==0){area=0;UpdateFocus();return true;}
   if(k=="Down"){
    int totalVisible=AppLibrary.VisibleCount(library.Count,libraryPage);
    int nextRowFirst=(curRow+1)*5;
    if(nextRowFirst>=totalVisible){
     if(libraryPage+1<AppLibrary.PageCount(library.Count)){
      libraryPage++;selected=Math.Min(selected,AppLibrary.VisibleCount(library.Count,libraryPage)-1);
      PlayTick();BuildPage(true);return true;
     }
     return true;
    }
   }
   int next=AppLibrary.Move(library.Count,libraryPage*AppLibrary.PageSize+selected,key);
   if(next<0){area=0;UpdateFocus();return true;}
   int nextPage=next/AppLibrary.PageSize;selected=next%AppLibrary.PageSize;
   if(nextPage!=libraryPage){libraryPage=nextPage;PlayTick();BuildPage(true);}else UpdateFocus();
   return true;
  }
  return false;
 }

 void Activate()
 {
  PlayTick();
  string a=slots[selected].Action;notice.Text="";
  if(a=="modal:settings"){
   OpenLauncherSettings();
   return;
  }
  if(a=="toggle:theme"){
   darkMode=!darkMode;
   SaveConfig();
   BuildPage(false);
   return;
  }
  if(a.StartsWith("hdmi:")){SelectSource(int.Parse(a.Substring(5)));return;}
  if(a.StartsWith("app:org.tizen.menu")){Launch("org.tizen.menu");return;}
  if(a.StartsWith("app:")){Launch(a.Substring(4));return;}
  if(a.StartsWith("page:")){page=int.Parse(a.Substring(5));selected=0;area=1;BuildPage(true);return;}
  if(a=="controllers"){Launch("org.tizen.menu","add-bluetooth-keyboard");return;}
  if(a=="network"){Launch("org.tizen.menu","networksettings");return;}
  if(a=="audio"){OpenAudioPicker();return;}
  if(a.StartsWith("ha:")){HomeAssistant.Act(a.Substring(3),"toggle");UpdateHaSection();return;}
  if(a=="volume"||a=="brightness"){RefreshSettings();if(a=="brightness"&&!CanEdit(a)){ShowError("Brightness is unavailable for the current input.");return;}editing=a;UpdateFocus();return;}
  if(a=="game-mode"){RefreshSettings();SetSetting(a,SettingValue(a)=="1"?"0":"1");return;}
  if(a=="sleeptimer"){RefreshSettings();int n;if(int.TryParse(SettingValue(a),out n))SetSetting(a,((n+1)%5).ToString());return;}
  if(a=="mute"){int n;bool ok=false;if(NativeCapabilities.GetMasterMute(out n)){ok=NativeCapabilities.SetMasterMute(n==1?0:1);}if(!ok)ShowError("Use the remote's mute button.");RefreshSettings();UpdateFocus();WriteState("mute_changed");}
 }

 void OpenLauncherSettings()
 {
  if(modalOverlay!=null)return;
  modalRow=0;

  modalOverlay=new View{
   Position2D=new Position2D(0,0),
   Size2D=new Size2D(ScreenWidth,ScreenHeight),
   BackgroundColor=new Color(0,0,0,0.65f)
  };

  var box=new View{
   Position2D=new Position2D(SclX(410),SclY(105)),
   Size2D=new Size2D(SclX(1100),SclY(870)),
   BackgroundColor=darkMode?new Color(0.12f,0.15f,0.22f,0.98f):new Color(0.96f,0.96f,0.98f,0.98f),
   CornerRadius=new Vector4(SclX(28),SclX(28),SclX(28),SclX(28)),
   BorderlineWidth=SclX(3),
   BorderlineColor=accent
  };
  modalOverlay.Add(box);

  box.Add(new TextLabel{
   Text=T("launcher_settings"),
   Position2D=new Position2D(SclX(50),SclY(40)),
   Size2D=new Size2D(SclX(1000),SclY(50)),
   PixelSize=SclF(38),
   FontFamily="Quiet Inter Semibold",
   TextColor=ink
  });
  box.Add(new TextLabel{
   Text=T("modal_hint"),
   Position2D=new Position2D(SclX(50),SclY(96)),
   Size2D=new Size2D(SclX(1000),SclY(32)),
   PixelSize=SclF(21),
   FontFamily="Quiet Inter Medium",
   TextColor=muted
  });

  modalRowViews=new View[8];
  modalRowLabels=new TextLabel[8];
  modalRowValues=new TextLabel[8];

  string[] rowTitles = new[] {
   "HDMI 1",
   "HDMI 2",
   "HDMI 3",
   T("language"),
   T("sound"),
   T("animations"),
   "Registro de Depuracion (Debug Log)",
   T("save_close")
  };

  for(int i=0;i<8;i++){
   int y=SclY(136)+i*SclY(88);
   var rView=new View{
    Position2D=new Position2D(SclX(40),y),
    Size2D=new Size2D(SclX(1020),SclY(76)),
    BackgroundColor=i==0?(darkMode?new Color(1,1,1,0.12f):new Color(0,0,0,0.08f)):new Color(0,0,0,0),
    CornerRadius=new Vector4(SclX(16),SclX(16),SclX(16),SclX(16)),
    BorderlineWidth=i==0?SclX(2):0,
    BorderlineColor=accent
   };
   box.Add(rView);
   modalRowViews[i]=rView;

   var lbl=new TextLabel{
    Text=rowTitles[i],
    Position2D=new Position2D(SclX(24),SclY(14)),
    Size2D=new Size2D(SclX(440),SclY(48)),
    PixelSize=SclF(24),
    FontFamily="Quiet Inter Semibold",
    TextColor=ink,
    VerticalAlignment=VerticalAlignment.Center
   };
   rView.Add(lbl);
   modalRowLabels[i]=lbl;

   var val=new TextLabel{
    Text=GetModalRowValueText(i),
    Position2D=new Position2D(SclX(480),SclY(14)),
    Size2D=new Size2D(SclX(516),SclY(48)),
    PixelSize=SclF(22),
    FontFamily="Quiet Inter Medium",
    TextColor=accent,
    HorizontalAlignment=HorizontalAlignment.End,
    VerticalAlignment=VerticalAlignment.Center
   };
   rView.Add(val);
   modalRowValues[i]=val;
  }

  Window.Instance.Add(modalOverlay);
  modalOverlay.RaiseToTop();
  UpdateModalRowHighlights();
 }

 string GetModalRowValueText(int row)
 {
  if(row>=0&&row<=2){
   return $"◀  {hdmiNames[row]}  ▶";
  }
  if(row==3){
   return $"◀  {LanguageNames[currentLang]}  ▶";
  }
  if(row==4){
   return $"◀  {(soundEnabled ? T("sound_on") : T("sound_off"))}  ▶";
  }
  if(row==5){
   return $"◀  {(animationsEnabled ? T("sound_on") : T("sound_off"))}  ▶";
  }
  if(row==6){
   return "Ver / Volcar ▶";
  }
  if(row==7){
   return "OK";
  }
  return "";
 }

 void UpdateModalRowHighlights()
 {
  for(int i=0;i<8;i++){
   bool isSel = i == modalRow;
   modalRowViews[i].BackgroundColor = isSel ? (darkMode?new Color(1,1,1,0.14f):new Color(0,0,0,0.08f)) : new Color(0,0,0,0);
   modalRowViews[i].BorderlineWidth = isSel ? 3 : 0;
   modalRowViews[i].BorderlineColor = accent;
   modalRowValues[i].Text = GetModalRowValueText(i);
   modalRowValues[i].TextColor = isSel ? white : accent;
  }
 }

 void HandleModalKey(string k)
 {
  PlayTick();
  if(k=="XF86Back"||k=="Back"||k=="Escape"){
   CloseLauncherSettings();
   return;
  }
  if(k=="Up"){
   modalRow=(modalRow-1+8)%8;
   UpdateModalRowHighlights();
   return;
  }
  if(k=="Down"){
   modalRow=(modalRow+1)%8;
   UpdateModalRowHighlights();
   return;
  }
  if(k=="Left"||k=="Right"){
   int d = k=="Left" ? -1 : 1;
   AlterModalRow(modalRow, d);
   UpdateModalRowHighlights();
   return;
  }
  if(k=="Return"||k=="KP_Enter"){
   if(modalRow==6){
    ToggleDebugLogView();
    return;
   }
   if(modalRow==7){
    CloseLauncherSettings();
    return;
   }
   AlterModalRow(modalRow, 1);
   UpdateModalRowHighlights();
  }
 }

 void AlterModalRow(int row, int dir)
 {
  if(row>=0&&row<=2){
   int cur = hdmiPresetIndex[row];
   cur = (cur + dir + HdmiPresets.Length) % HdmiPresets.Length;
   hdmiPresetIndex[row] = cur;
   hdmiNames[row] = HdmiPresets[cur].name;
   hdmiDescs[row] = GetHdmiDesc(row);
   return;
  }
  if(row==3){
   currentLang = (currentLang + dir + LanguageCodes.Length) % LanguageCodes.Length;
   for(int h=0; h<3; h++) hdmiDescs[h] = GetHdmiDesc(h);
   return;
  }
  if(row==4){
   soundEnabled = !soundEnabled;
   return;
  }
  if(row==5){
   animationsEnabled = !animationsEnabled;
   return;
  }
 }

 void CloseLauncherSettings()
 {
  if(modalOverlay!=null){
   Window.Instance.Remove(modalOverlay);
   modalOverlay.Dispose();
   modalOverlay=null;
  }
  SaveConfig();
  PlayTick();
  BuildPage(false);
 }

 void RefreshSettings(){
  currentVolume=NativeCapabilities.GetMasterVolume(out var v)?v:-1;
  currentMute=NativeCapabilities.GetMasterMute(out var m)?m:-1;
  foreach(var id in new[]{"brightness","game-mode","sleeptimer"}){
   try{if(NativeCapabilities.GetItemValue(id,out var name,out var value)&&!string.IsNullOrEmpty(value)){settingValues[id]=value;settingNames[id]=name;}else{settingValues.Remove(id);settingNames.Remove(id);}
    settingEnabled[id]=NativeCapabilities.GetItemEnable(id,out var enabled)&&enabled;
   }catch(Exception ex){settingValues.Remove(id);settingNames.Remove(id);settingEnabled[id]=false;DebugLog.Warn("Settings", "Item query failed: " + id, ex);}
  }
  try{if(!NativeCapabilities.GetItemMinMaxStepValue("brightness",out brightnessMin,out brightnessMax,out brightnessStep)||brightnessStep<=0){brightnessMin=0;brightnessMax=50;brightnessStep=1;}}catch(Exception ex){brightnessMin=0;brightnessMax=50;brightnessStep=1;DebugLog.Warn("Settings", "Brightness step query failed", ex);}
 }

 string SettingValue(string id){return settingValues.TryGetValue(id,out var v)?v:"";}
 string SettingName(string id){return settingNames.TryGetValue(id,out var v)?v:"Unavailable";}
 bool CanEdit(string id){return settingEnabled.TryGetValue(id,out var enabled)&&enabled&&settingValues.ContainsKey(id);}
 void SetSetting(string id,string value){
  if(!CanEdit(id)){ShowError("This setting is unavailable for the current input.");return;}
  bool ok=false;try{ok=NativeCapabilities.SetItemValue(id,value);}catch(Exception ex){DebugLog.Error("Settings", "SetItemValue failed for " + id, ex);}
  RefreshSettings();UpdateFocus();
  bool verified=ok&&SettingValue(id)==value;
  if(!verified)ShowError("The TV could not apply this setting. Try Advanced settings.");
  WriteState("setting:"+id+":"+value+":"+verified);
 }

 void ChangeBrightness(int delta){double n;if(double.TryParse(SettingValue("brightness"),NumberStyles.Float,CultureInfo.InvariantCulture,out n))SetSetting("brightness",Math.Max(brightnessMin,Math.Min(brightnessMax,n+delta*brightnessStep)).ToString(CultureInfo.InvariantCulture));}
 void ChangeVolume(int delta){int n;bool ok=false;if(NativeCapabilities.GetMasterVolume(out n)){ok=NativeCapabilities.SetMasterVolume(Math.Max(0,Math.Min(100,n+delta)));}if(!ok)ShowError("Use the remote's volume buttons.");RefreshSettings();UpdateFocus();WriteState("volume_changed");}

 void SelectSource(int source)
 {
  try {
   int r = NativeCapabilities.SwitchHdmiSource(source);
   WriteState("source_switch:" + source + ":" + r);
   if (r == 0) {
    lastSource = source;
    return;
   }
   ShowError("Input could not be switched. Open Advanced settings to check the connection.");
   WriteState("source_failed:" + r);
  } catch(Exception ex) {
   DebugLog.Error("Source", "SelectSource exception for " + source, ex);
   ShowError(ex.Message);
  }
 }

 void Launch(string id,string menuItem=null)
 {
  try{
   notice.Text="";
   int r=NativeCapabilities.LaunchAppControl(id,menuItem);
   WriteState("launch:"+id+(menuItem==null?"":":"+menuItem)+":"+r);
   if(r==0)return;
   int res=NativeCapabilities.ExecuteSystem("app_launcher -s "+id);
   WriteState("launch:"+id+":sys:"+res);
   if(res!=0&&r!=0)ShowError("Could not open this screen. Try Advanced settings.");
  }catch(Exception ex){
   DebugLog.Error("App", "Launch exception for " + id, ex);
   ShowError(ex.Message);
  }
 }

 void ShowError(string text){notice.Text=text;}

 View debugOverlay;
 void ToggleDebugLogView()
 {
  if (debugOverlay != null)
  {
   Window.Instance.Remove(debugOverlay);
   debugOverlay.Dispose();
   debugOverlay = null;
   return;
  }

  DebugLog.DumpToFile("/tmp/quiet-home-debuglog.txt");

  debugOverlay = new View {
   Position2D = new Position2D(0, 0),
   Size2D = new Size2D(ScreenWidth, ScreenHeight),
   BackgroundColor = new Color(0, 0, 0, 0.88f)
  };

  var box = new View {
   Position2D = new Position2D(SclX(180), SclY(80)),
   Size2D = new Size2D(SclX(1560), SclY(920)),
   BackgroundColor = darkMode ? new Color(0.10f, 0.12f, 0.18f, 0.98f) : new Color(0.96f, 0.96f, 0.98f, 0.98f),
   CornerRadius = new Vector4(SclX(24), SclX(24), SclX(24), SclX(24)),
   BorderlineWidth = SclX(3),
   BorderlineColor = accent
  };
  debugOverlay.Add(box);

  box.Add(new TextLabel {
   Text = $"Registro de Depuracion (Debug Log) - {DebugLog.ErrorCount} errores, {DebugLog.WarnCount} avisos",
   Position2D = new Position2D(SclX(40), SclY(24)),
   Size2D = new Size2D(SclX(1480), SclY(45)),
   PixelSize = SclF(30),
   FontFamily = "Quiet Inter Semibold",
   TextColor = ink
  });

  box.Add(new TextLabel {
   Text = "Back or OK to close * Dump saved to /tmp/quiet-home-debuglog.txt",
   Position2D = new Position2D(SclX(40), SclY(72)),
   Size2D = new Size2D(SclX(1480), SclY(30)),
   PixelSize = SclF(18),
   FontFamily = "Quiet Inter Medium",
   TextColor = muted
  });

  var logs = DebugLog.GetAll();
  int start = Math.Max(0, logs.Count - 16);
  for (int i = start; i < logs.Count; i++)
  {
   int lineIdx = i - start;
   string line = logs[i];
   Color lineCol = line.Contains("[ERROR]") ? new Color(1f, 0.35f, 0.35f, 1) :
                   line.Contains("[WARN]") ? new Color(1f, 0.85f, 0.25f, 1) :
                   line.Contains("[STATE]") ? captionMuted : ink;

   box.Add(new TextLabel {
    Text = line,
    Position2D = new Position2D(SclX(40), SclY(115) + lineIdx * SclY(48)),
    Size2D = new Size2D(SclX(1480), SclY(42)),
    PixelSize = SclF(18),
    FontFamily = "Quiet Inter Medium",
    TextColor = lineCol
   });
  }

  Window.Instance.Add(debugOverlay);
  debugOverlay.RaiseToTop();
 }

 // ---------------- Lumen-inspired additions ----------------
 void MoveToRow(int target)
 {
  var from=Row(area-1);var to=Row(target-1);
  if(to.Count==0)return;
  int fromIdx=from.IndexOf(selected);
  // keep the horizontal position: pick the slot in the target row nearest to the current centre
  int best=to[0];
  if(selected>=0&&selected<slots.Count){
   float cx=slots[selected].X+slots[selected].W/2f;float bestD=float.MaxValue;
   foreach(var i in to){float d=Math.Abs(slots[i].X+slots[i].W/2f-cx);if(d<bestD){bestD=d;best=i;}}
  }
  if(page==2&&fromIdx>=0)best=to[Math.Max(0,Math.Min(fromIdx,to.Count-1))];
  area=target;selected=best;
 }

 string WallpaperUrl(string slot)
 {
  if(darkMode||HomeAssistant.GlassHome){
   string j0=Root+"wall-"+slot+".jpg";
   if(File.Exists(j0))return j0;
   string f=Root+"wall-"+slot+".svg";
   if(File.Exists(f))return f;
   string j=Root+"wall-"+slot+".jpg";
   if(File.Exists(j))return j;
  }
  return Root+(darkMode?"free-background-dark.svg":"free-background.svg");
 }

 void UpdateWallpaper()
 {
  try{
   string slot=TimeOfDay.Slot(DateTime.Now);
   if(wallpaper!=null&&slot!=wallpaperSlot){wallpaperSlot=slot;wallpaper.ResourceUrl=WallpaperUrl(slot);WriteState("wallpaper:"+slot);}
  }catch(Exception ex){DebugLog.Warn("Wallpaper","update failed",ex);}
 }

 void BuildHaSection()
 {
  haValueLabels.Clear();
  var cfg=HomeAssistant.Config;
  // Info strip: weather + up to four values (not focusable)
  int y=SclY(602),h=SclY(104);
  var glass=darkMode?new Color(1,1,1,0.07f):new Color(1,1,1,0.65f);
  var wPanel=Panel(SclX(80),y,SclX(520),h,glass,SclX(22));
  haWeatherTemp=Label("–",SclX(24),0,SclX(200),h,SclF(54),ink,"Display");
  wPanel.Add(haWeatherTemp);
  haWeatherText=Label("Weather",SclX(214),SclY(16),SclX(290),SclY(40),SclF(26),ink,"Semibold");
  wPanel.Add(haWeatherText);
  haStatus=Label(HomeAssistant.City,SclX(214),SclY(54),SclX(290),SclY(32),SclF(20),muted);
  wPanel.Add(haStatus);
  int vx=SclX(620),vw=SclX(290),gap=SclX(20);
  for(int i=0;i<Math.Min(4,cfg.Values.Count);i++){
   var v=cfg.Values[i];
   var p=Panel(vx+i*(vw+gap),y,vw,h,glass,SclX(22));
   p.Add(Label(v.Label??v.Entity,SclX(22),SclY(14),vw-SclX(40),SclY(32),SclF(20),muted));
   var val=Label("–",SclX(22),SclY(44),vw-SclX(40),SclY(48),SclF(36),ink,"Semibold");
   p.Add(val);
   haValueLabels.Add((val,v));
  }
  // Cards row (focusable, Row 1): OK toggles, CH +/- dims lights / fan speed
  int cy=SclY(724),ch=SclY(98),cw=SclX(330),cgap=SclX(27);
  for(int i=0;i<cfg.Cards.Count;i++){
   var c=cfg.Cards[i];
   int x=SclX(80)+i*(cw+cgap);
   var card=Panel(x+cw/2,cy+ch/2,cw,ch,glass,SclX(22));
   card.PivotPoint=new Position(.5f,.5f,.5f);card.PositionUsesPivotPoint=true;
   var glow=new View{Position2D=new Position2D(SclX(18),SclY(30)),Size2D=new Size2D(SclX(38),SclY(38)),CornerRadius=new Vector4(SclX(19),SclX(19),SclX(19),SclX(19)),BackgroundColor=new Color(1,1,1,0.18f)};
   card.Add(glow);
   var name=Label(c.Label??c.Entity,SclX(72),SclY(12),cw-SclX(90),SclY(40),SclF(24),ink,"Semibold");
   card.Add(name);
   var st=Label("–",SclX(72),SclY(52),cw-SclX(90),SclY(32),SclF(20),muted);
   card.Add(st);
   var ring=new View{Size2D=new Size2D(cw,ch),BackgroundColor=new Color(0,0,0,0),CornerRadius=new Vector4(SclX(22),SclX(22),SclX(22),SclX(22)),BorderlineWidth=SclX(4),BorderlineOffset=-1.0f,BorderlineColor=accent,Opacity=0};
   card.Add(ring);
   slots.Add(new Slot{Card=card,Shadow=null,FocusRing=ring,Label=null,Desc=st,Name=c.Label,Action="ha:"+c.Entity,Description=(c.Label??c.Entity)+" · OK switches · CH +/- dims",Row=1,X=x,Y=cy,W=cw,H=ch,FocusScale=1.08f,Entity=c.Entity,Glow=glow});
  }
  UpdateHaSection();
 }

 void UpdateHaSection()
 {
  try{
   if(page!=0||!HomeAssistant.Enabled)return;
   var cfg=HomeAssistant.Config;
   var w=HomeAssistant.Get(cfg.Weather);
   if(haWeatherTemp!=null){
    if(w!=null&&w.Available){
     haWeatherTemp.Text=w.Temperature.HasValue?Math.Round(w.Temperature.Value).ToString(CultureInfo.InvariantCulture)+"°":"–";
     haWeatherText.Text=HomeAssistant.WeatherGlyph(w.State)+"  "+HomeAssistant.WeatherText(w.State);
    }else{haWeatherTemp.Text="–";haWeatherText.Text="Weather";}
    haStatus.Text=HomeAssistant.LastError!=""?"Home Assistant offline":HomeAssistant.City;
   }
   foreach(var (val,c) in haValueLabels)val.Text=HomeAssistant.FormatValue(c);
   foreach(var s in slots){
    if(s.Entity==null)continue;
    var st=HomeAssistant.Get(s.Entity);
    string text;bool on=false;
    if(st==null)text="–";
    else if(!st.Available)text="Unavailable";
    else{
     on=st.IsOn;
     text=on?"On":"Off";
     if(on&&st.Brightness.HasValue)text="On · "+(int)Math.Round(st.Brightness.Value*100/255.0)+" %";
     if(on&&st.Percentage.HasValue)text="On · "+st.Percentage.Value+" %";
    }
    s.Desc.Text=text;
    if(s.Bar!=null&&s.BarTrack!=null){
     int pct=st!=null&&st.Available&&on?(st.Brightness.HasValue?(int)Math.Round(st.Brightness.Value*100/255.0):st.Percentage??100):0;
     s.Bar.Size2D=new Size2D(Math.Max(0,s.BarTrack.Size2D.Width*pct/100),s.BarTrack.Size2D.Height);
     s.Bar.Opacity=pct>0?1:0;
    }
    if(s.Glow!=null)s.Glow.BackgroundColor=on?new Color(1.0f,0.80f,0.35f,1):(st!=null&&!st.Available?new Color(1,0.4f,0.4f,0.35f):new Color(1,1,1,0.18f));
   }
   UpdateGlassTop();
   GlassFocusStyle();
  }catch(Exception ex){DebugLog.Warn("HA","UpdateHaSection failed",ex);}
 }

 // ---------------- Glasshouse-style Home (ported look, github.com/rorygallagher2024/glasshouse, MIT) ----------------
 static readonly Color GlassCardBg=new Color(0.09f,0.11f,0.15f,0.62f);
 static readonly Color GlassCardFocus=new Color(0.97f,0.97f,0.98f,0.97f);
 static readonly Color GlassText=new Color(0.96f,0.96f,0.97f,1);
 static readonly Color GlassSub=new Color(0.72f,0.75f,0.80f,1);
 static readonly Color GlassDark=new Color(0.10f,0.11f,0.14f,1);
 static readonly Color GlassAmber=new Color(0.96f,0.72f,0.28f,1);

 void UpdateGlassClock()
 {
  if(glassClock==null)return;
  var now=DateTime.Now;
  glassClock.Text=now.ToString("HH:mm",CultureInfo.InvariantCulture);
  glassDate.Text=now.ToString("dddd d MMMM",GetCurrentCulture());
 }

 TextLabel SectionHeader(string title,string sub,int y)
 {
  var t=Text(title,SclX(120),y,SclX(400),SclY(40),SclF(30),GlassText,"Semibold");
  float w=title.Length*SclX(17)+SclX(18);
  t.Size2D=new Size2D((int)w,SclY(40));
  var s2=Text(sub,SclX(120)+(int)w,y+SclY(3),SclX(1200),SclY(40),SclF(22),GlassSub);
  return s2;
 }

 void BuildGlassHome()
 {
  Add(new ImageView{ResourceUrl=Root+"glass-shade.svg",Position2D=new Position2D(0,0),Size2D=new Size2D(ScreenWidth,ScreenHeight)});
  bool haOn=HomeAssistant.Enabled;
  // Clock + date (top left)
  glassClock=Text("",SclX(108),SclY(10),SclX(900),SclY(230),SclF(170),GlassText,"Display");glassClock.Ellipsis=false;glassClock.VerticalAlignment=VerticalAlignment.Bottom;
  glassDate=Text("",SclX(122),SclY(222),SclX(900),SclY(50),SclF(34),GlassText,"Medium");
  UpdateGlassClock();
  // Weather + values (top right)
  haWeatherTemp=null;haValueLabels.Clear();
  if(haOn){
   var cfg=HomeAssistant.Config;
   haWeatherTemp=Text("–",SclX(1400),SclY(70),SclX(400),SclY(110),SclF(96),GlassText,"Display");haWeatherTemp.HorizontalAlignment=HorizontalAlignment.End;
   haWeatherText=Text("",SclX(1200),SclY(178),SclX(600),SclY(40),SclF(28),GlassText,"Semibold");haWeatherText.HorizontalAlignment=HorizontalAlignment.End;
   haStatus=Text(HomeAssistant.City,SclX(1200),SclY(216),SclX(600),SclY(34),SclF(22),GlassSub);haStatus.HorizontalAlignment=HorizontalAlignment.End;
   // values as a line of chips under the date
   int vx=SclX(120);
   for(int i=0;i<Math.Min(4,cfg.Values.Count);i++){
    var v=cfg.Values[i];
    var chip=Panel(vx,SclY(282),SclX(250),SclY(62),new Color(0,0,0,0.28f),SclX(31));
    chip.Add(Label(v.Label??v.Entity,SclX(20),0,SclX(120),SclY(62),SclF(19),GlassSub));
    var val=Label("–",SclX(118),0,SclX(118),SclY(62),SclF(24),GlassText,"Semibold");val.HorizontalAlignment=HorizontalAlignment.End;
    chip.Add(val);
    haValueLabels.Add((val,v));
    vx+=SclX(266);
   }
  }

  // Row 0: Apps
  int appsY=haOn?SclY(372):SclY(330);
  SectionHeader("Apps",library.FindAll(a=>!a.Utility).Count+" installed",appsY);
  int ty=appsY+SclY(50),ts=SclX(150),tx=SclX(120),tgap=SclX(28);
  int n=0;
  GlassTile("Fire TV","hdmi:14",null,"symbol-hdmi.png",tx+n++*(ts+tgap),ty,ts);
  GlassTile("Netflix","app:org.tizen.netflix-app","netflix",null,tx+n++*(ts+tgap),ty,ts);
  GlassTile("YouTube","app:9Ur5IzDKqV.TizenYouTube","youtube",null,tx+n++*(ts+tgap),ty,ts);
  GlassTile("Prime Video","app:org.tizen.primevideo","lib-prime",null,tx+n++*(ts+tgap),ty,ts);
  GlassTile("Disney+","app:fiZNCxMSEA.hotstar","disney",null,tx+n++*(ts+tgap),ty,ts);
  GlassTile("Apple TV","app:com.samsung.tv.aria-video","lib-appletv",null,tx+n++*(ts+tgap),ty,ts);
  GlassTile("Spotify","app:rJeHak5zRg.Spotify","lib-spotify",null,tx+n++*(ts+tgap),ty,ts);
  GlassTile("Apps","page:1",null,"symbol-apps.png",tx+n++*(ts+tgap),ty,ts);
  GlassTile("Settings","page:2",null,"symbol-settings.png",tx+n++*(ts+tgap),ty,ts);

  // Row 1: Inputs + sound
  int inY=ty+ts+SclY(62);
  SectionHeader("Inputs","Fire TV on HDMI 2",inY);
  int cy=inY+SclY(48);
  GlassInfoCard(hdmiNames[1],"HDMI 2 · Streaming","hdmi:14",SclX(120),cy,SclX(420),SclY(96),1);
  GlassInfoCard("Sound output",AudioOutput.NameOf(AudioOutput.Current()),"audio",SclX(560),cy,SclX(420),SclY(96),1);

  // Row 2: Home Assistant cards
  if(haOn){
   var cfg=HomeAssistant.Config;
   int hY=cy+SclY(96)+SclY(40);
   SectionHeader("Home Assistant","OK to toggle, CH Up/Down to adjust",hY);
   int hy=hY+SclY(48),hw=SclX(320),hh=SclY(122),hg=SclX(16);
   for(int i=0;i<cfg.Cards.Count;i++)GlassHaCard(cfg.Cards[i],SclX(120)+i*(hw+hg),hy,hw,hh);
  }
  UpdateHaSection();
 }

 void GlassTile(string label,string action,string dockAsset,string symbol,int x,int y,int s)
 {
  var card=Panel(x+s/2,y+s/2,s,s,GlassCardBg,SclX(26));
  card.PivotPoint=new Position(.5f,.5f,.5f);card.PositionUsesPivotPoint=true;
  if(symbol!=null){
   card.Add(new ImageView{ResourceUrl=Root+symbol,Color=GlassText,Position2D=new Position2D(s/2-SclX(30),s/2-SclY(30)),Size2D=new Size2D(SclX(60),SclY(60))});
  }else{
   string png=Root+"free-dock-"+dockAsset+".png",svg=Root+"free-dock-"+dockAsset+".svg";
   string id=action.Substring(action.IndexOf(':')+1);
   var official=library.Find(a=>a.Id==id);
   if(File.Exists(png)||File.Exists(svg)){
    // dock art is a full-bleed 2:1 card: show it as a rounded logo plate inside the tile
    int iw=s-SclX(16),ih=iw/2;
    var img=new ImageView{ResourceUrl=File.Exists(png)?png:svg,Position2D=new Position2D(SclX(8),(s-ih)/2),Size2D=new Size2D(iw,ih),CornerRadius=new Vector4(SclX(14),SclX(14),SclX(14),SclX(14))};
    card.Add(img);
   }else if(official!=null){card.BackgroundColor=HexColor(official.Background);AddAppArtwork(card,official,s,s);}
  }
  var ring=new View{Size2D=new Size2D(s,s),BackgroundColor=new Color(0,0,0,0),CornerRadius=new Vector4(SclX(26),SclX(26),SclX(26),SclX(26)),BorderlineWidth=SclX(4),BorderlineOffset=-1.0f,BorderlineColor=white,Opacity=0};
  card.Add(ring);
  var name=Text(label,x-SclX(10),y+s+SclY(10),s+SclX(20),SclY(34),SclF(22),GlassSub,"Semibold");name.HorizontalAlignment=HorizontalAlignment.Center;
  slots.Add(new Slot{Card=card,FocusRing=ring,Label=name,Name=label,Action=action,Description=label,Row=0,X=x,Y=y,W=s,H=s,FocusScale=1.10f});
 }

 void GlassInfoCard(string title,string sub,string action,int x,int y,int w,int h,int row)
 {
  var card=Panel(x+w/2,y+h/2,w,h,GlassCardBg,SclX(20));
  card.PivotPoint=new Position(.5f,.5f,.5f);card.PositionUsesPivotPoint=true;
  var t=Label(title,SclX(24),SclY(12),w-SclX(40),SclY(42),SclF(28),GlassText,"Semibold");card.Add(t);
  var d=Label(sub,SclX(24),SclY(54),w-SclX(40),SclY(30),SclF(20),GlassSub);card.Add(d);
  var ring=new View{Size2D=new Size2D(w,h),BackgroundColor=new Color(0,0,0,0),CornerRadius=new Vector4(SclX(20),SclX(20),SclX(20),SclX(20)),BorderlineWidth=SclX(4),BorderlineOffset=-1.0f,BorderlineColor=white,Opacity=0};
  card.Add(ring);
  slots.Add(new Slot{Card=card,FocusRing=ring,Label=t,Desc=d,Name=title,Action=action,Description=title+" · "+sub,Row=row,X=x,Y=y,W=w,H=h,FocusScale=1.04f,GlassCard=true});
 }

 void GlassHaCard(HaCardConfig c,int x,int y,int w,int h)
 {
  var card=Panel(x+w/2,y+h/2,w,h,GlassCardBg,SclX(22));
  card.PivotPoint=new Position(.5f,.5f,.5f);card.PositionUsesPivotPoint=true;
  var glow=new View{Position2D=new Position2D(SclX(18),SclY(16)),Size2D=new Size2D(SclX(30),SclY(30)),CornerRadius=new Vector4(SclX(15),SclX(15),SclX(15),SclX(15)),BackgroundColor=new Color(1,1,1,0.18f)};
  card.Add(glow);
  var name=Label(c.Label??c.Entity,SclX(18),SclY(52),w-SclX(36),SclY(34),SclF(24),GlassText,"Semibold");card.Add(name);
  var st=Label("–",SclX(18),SclY(82),w-SclX(36),SclY(28),SclF(20),GlassSub,"Semibold");card.Add(st);
  var track=new View{Position2D=new Position2D(SclX(18),h-SclY(14)),Size2D=new Size2D(w-SclX(36),SclY(5)),CornerRadius=new Vector4(3,3,3,3),BackgroundColor=new Color(1,1,1,0.16f)};
  card.Add(track);
  var bar=new View{Position2D=new Position2D(SclX(18),h-SclY(14)),Size2D=new Size2D(0,SclY(5)),CornerRadius=new Vector4(3,3,3,3),BackgroundColor=GlassAmber,Opacity=0};
  card.Add(bar);
  slots.Add(new Slot{Card=card,FocusRing=null,Label=name,Desc=st,Name=c.Label,Action="ha:"+c.Entity,Description=(c.Label??c.Entity)+" · OK switches · CH +/- adjusts",Row=2,X=x,Y=y,W=w,H=h,FocusScale=1.05f,Entity=c.Entity,Glow=glow,Bar=bar,BarTrack=track,GlassCard=true});
 }

 void UpdateGlassTop()
 {
  // keep the sound card current
  foreach(var s in slots)if(s.Action=="audio"&&s.Desc!=null&&GlassActive)s.Desc.Text=AudioOutput.NameOf(AudioOutput.Current());
 }

 void GlassFocusStyle()
 {
  if(!GlassActive)return;
  for(int i=0;i<slots.Count;i++){
   var s=slots[i];
   bool f=i==selected&&area!=0&&area!=AreaToolbar;
   if(s.FocusRing!=null)s.FocusRing.BorderlineColor=white;
   if(s.GlassCard){
    s.Card.BackgroundColor=f?GlassCardFocus:GlassCardBg;
    if(s.Label!=null)s.Label.TextColor=f?GlassDark:GlassText;
    if(s.Desc!=null){
     var st=s.Entity!=null?HomeAssistant.Get(s.Entity):null;
     bool on=st!=null&&st.Available&&st.IsOn;
     s.Desc.TextColor=f?new Color(0.35f,0.37f,0.42f,1):(on?GlassAmber:GlassSub);
    }
   }else if(s.Row==0&&s.Label!=null){
    s.Label.TextColor=f?GlassText:GlassSub;
   }
  }
 }

 // ---------------- Web home (Glasshouse port) ----------------
 GlasshouseBackend MakeBackend()
 {
  var b=new GlasshouseBackend();
  b.WallDir=Root.TrimEnd('/');
  b.DefaultLayoutFile=Root+"web/layout-default.json";
  b.Note=msg=>DebugLog.Info("Web",msg);
  b.Apps=()=>{
   var list=new List<GhApp>();
   foreach(var a in library){
    if(a.Utility)continue;
    string f=string.IsNullOrEmpty(a.Asset)?null:Root+a.Asset.TrimStart('/');
    list.Add(new GhApp{Id=a.Id,Title=a.Name,IconFile=(f!=null&&File.Exists(f))?f:null,Color=a.Background});
   }
   return list;
  };
  // Only what is plugged in: the Fire TV on HDMI 2, under its short name so "Last watched" fits.
  b.Devices=()=>new List<GhDevice>{
   new GhDevice{Id="hdmi2",Name=(hdmiNames[1]??"Fire TV").Replace("Amazon ",""),Port=2}
  };
  b.LastPort=()=>lastSource>=13&&lastSource<=16?lastSource-12:2;
  b.LaunchApp=id=>{
   try{
    int r=NativeCapabilities.LaunchAppControl(id,null);
    if(r!=0)r=NativeCapabilities.ExecuteSystem("app_launcher -s "+id);
    DebugLog.Info("Web","launch "+id+" -> "+r);
    return r==0;
   }catch(Exception ex){DebugLog.Warn("Web","launch failed",ex);return false;}
  };
  b.OpenPort=port=>{BringSourceForeground(12+port);return true;};
  b.OpenNative=()=>{webNativeRequested=true;};
  b.Raise=()=>{raiseRequested=true;};
  b.IsPaused=()=>appPaused;
  b.Handover=()=>{
   // Only a copy that has been up for a while gives way (the TV lost track of it, e.g. after power off).
   // During the launch burst right after a start the running copy stays and the newcomer leaves.
   double up=(DateTime.UtcNow-startedAt).TotalSeconds;
   if(up<90){try{File.AppendAllText("/tmp/quiet-home-live.log",DateTime.Now.ToString("HH:mm:ss.fff")+" [INFO] Instance: hand-over refused, up "+(int)up+" s\n");}catch{}return false;}
   // In front and just used (the Home key itself reached us, e.g. to end the screen saver): stay, no cold start.
   long idleMs=Environment.TickCount64-lastActivityAt;
   if(!appPaused&&idleMs<3000){try{File.AppendAllText("/tmp/quiet-home-live.log",DateTime.Now.ToString("HH:mm:ss.fff")+" [INFO] Instance: hand-over refused, in front and used "+idleMs+" ms ago\n");}catch{}return false;}
   try{File.AppendAllText("/tmp/quiet-home-live.log",DateTime.Now.ToString("HH:mm:ss.fff")+" [INFO] Instance: newer copy takes over, pid "+System.Diagnostics.Process.GetCurrentProcess().Id+" is killed\n");}catch{}
   new System.Threading.Thread(()=>{System.Threading.Thread.Sleep(200);try{instanceLock?.Dispose();}catch{}try{System.Diagnostics.Process.GetCurrentProcess().Kill();}catch{Environment.Exit(0);}}){IsBackground=true}.Start();
   return true;
  };

  return b;
 }

 void OpenWeb(bool permanent=false)
 {
  try{
   webPermanent=webPermanent||permanent;
   if(web!=null){web.View.RaiseToTop();web.Focus();return;}
   if(gh==null)gh=MakeBackend();
   WebHomeServer.ApiHandler=gh.Handle;
   if(!WebHomeServer.Start(Root+"web")){ShowError("Web server: "+WebHomeServer.LastError);return;}
   try{FocusManager.Instance.FocusIndicator=new View{Size2D=new Size2D(0,0)};}catch{}
   web=new WebHomeView(ScreenWidth,ScreenHeight,"http://127.0.0.1:"+WebHomeServer.Port+"/home.html");
   try{web.View.AddJavaScriptMessageHandler("QuietHome",msg=>{if(msg=="ready"){webReadySeen=true;DebugLog.Info("Web","page ready");}else if(msg=="key"){webKeySeen=true;DebugLog.Info("Web","page key");}else if(msg=="close")webCloseRequested=true;else DebugLog.Info("Web","js: "+msg);});}catch(Exception ex){DebugLog.Warn("Web","bridge failed",ex);}
   Window.Instance.Add(web.View);
   web.View.RaiseToTop();
   web.Focus();
   if(!webPermanent){
    if(webCloseTimer==null){webCloseTimer=new Tizen.NUI.Timer(120000);webCloseTimer.Tick+=(s,e)=>{CloseWeb();return false;};}
    webCloseTimer.Stop();webCloseTimer.Start();
   }
   WriteState("web_open");
  }catch(Exception ex){DebugLog.Error("Web","OpenWeb failed",ex);web=null;}
 }

 // --- Overlay test: is the HDMI picture still running under a transparent Quiet Home window? ---
 readonly List<View> overlayHidden=new List<View>();
 View overlayCard; Tizen.NUI.Timer overlayTimer;
 void OverlayTest()
 {
  try{
   EndOverlay(false);
   var layer=Window.Instance.GetDefaultLayer();
   for(uint i=0;i<layer.ChildCount;i++){var c=layer.GetChildAt(i);if(c!=null&&c.Visibility){c.Hide();overlayHidden.Add(c);}}
   try{Window.Instance.SetTransparency(true);}catch(Exception ex){DebugLog.Warn("Overlay","SetTransparency failed",ex);}
   Window.Instance.BackgroundColor=Color.Transparent;
   int w=640,h=180;
   overlayCard=new View{Size2D=new Size2D(w,h),Position2D=new Position2D(ScreenWidth-w-80,ScreenHeight-h-80),
    BackgroundColor=new Color(0.05f,0.07f,0.11f,0.88f),CornerRadius=32};
   overlayCard.Add(new TextLabel{Text="Overlay-Test",TextColor=Color.White,PointSize=30,Position2D=new Position2D(40,34),Size2D=new Size2D(w-80,60)});
   overlayCard.Add(new TextLabel{Text="Läuft das Bild dahinter weiter?",TextColor=new Color(1,1,1,0.7f),PointSize=20,Position2D=new Position2D(40,104),Size2D=new Size2D(w-80,44)});
   Window.Instance.Add(overlayCard);
   WriteState("overlay_test_on");
   overlayTimer?.Stop();
   overlayTimer=new Tizen.NUI.Timer(20000);
   overlayTimer.Tick+=(s,e)=>{EndOverlay(true);return false;};
   overlayTimer.Start();
  }catch(Exception ex){DebugLog.Error("Overlay","test failed",ex);EndOverlay(false);}
 }
 void EndOverlay(bool backToSource)
 {
  try{
   overlayTimer?.Stop();
   if(overlayCard!=null){Window.Instance.Remove(overlayCard);overlayCard.Dispose();overlayCard=null;}
   if(overlayHidden.Count>0){foreach(var v in overlayHidden)v.Show();overlayHidden.Clear();
    Window.Instance.BackgroundColor=bg;try{Window.Instance.SetTransparency(false);}catch{}
    WriteState("overlay_test_off");
    if(backToSource)BringSourceForeground(14);}
  }catch(Exception ex){DebugLog.Warn("Overlay","end failed",ex);}
 }

 void CloseWeb()
 {
  if(web==null)return;
  try{webCloseTimer?.Stop();Window.Instance.Remove(web.View);web.View.Dispose();}catch(Exception ex){DebugLog.Warn("Web","close failed",ex);}
  web=null;
  WriteState("web_closed");
  BuildPage(false);
 }

 void StartExtrasTimers()
 {
  try{
   if(HomeAssistant.Enabled){
    if(haPollTimer==null){
     haPollTimer=new Tizen.NUI.Timer((uint)(HomeAssistant.Config.PollSeconds*1000));
     haPollTimer.Tick+=(s,e)=>{HomeAssistant.RefreshAsync();return true;};
    }
    haPollTimer.Start();
    HomeAssistant.RefreshAsync();
   }
   if(uiTimer==null){
    uiTimer=new Tizen.NUI.Timer(400);
    uiTimer.Tick+=(s,e)=>{
     try{
      if(webCloseRequested){webCloseRequested=false;CloseWeb();}
      if(webKeySeen){webKeySeen=false;lastActivityAt=Environment.TickCount64;CancelAutoReturn();if(dimmed)Undim();}
      if(webNativeRequested){webNativeRequested=false;CloseWeb();page=1;area=1;selected=0;BuildPage(true);}
      if(raiseRequested){raiseRequested=false;}   // a duplicate gave up its launch; relaunching ourselves only started new duplicates (loop), so do nothing
      if(GlasshouseHa.OpenCamerasRequested){GlasshouseHa.OpenCamerasRequested=false;if(web!=null){lastActivityAt=Environment.TickCount64;web.Eval("window.qhCams&&qhCams.open()");}}
      if(HomeAssistant.Dirty){HomeAssistant.Dirty=false;UpdateHaSection();}
      if(audioPicker!=null&&audioPicker.Poll()){RefreshSettings();UpdateFocus(false);}
      if(!dimmed&&WebAdmin.SaverMinCur()>0&&audioPicker==null&&modalOverlay==null&&debugOverlay==null&&Environment.TickCount64-lastActivityAt>WebAdmin.SaverMinCur()*60000L)Dim();
     }catch(Exception ex){DebugLog.Warn("UI","tick failed",ex);}
     return true;
    };
   }
   uiTimer.Start();
  }catch(Exception ex){DebugLog.Warn("Extras","timers failed",ex);}
 }

 void StopExtrasTimers(){try{haPollTimer?.Stop();uiTimer?.Stop();}catch{}}

 void Dim()
 {
  if(dimmed)return;
  dimmed=true;
  if(web!=null){web.Eval("window.qhSaver&&qhSaver(true)");WriteState("saver_on");return;}
  if(dimShade==null){dimShade=new View{Position2D=new Position2D(0,0),Size2D=new Size2D(ScreenWidth,ScreenHeight),BackgroundColor=new Color(0,0,0,1),Opacity=0};Window.Instance.Add(dimShade);}
  dimShade.RaiseToTop();
  var a=new Animation(1500);a.AnimateTo(dimShade,"Opacity",dimOpacity);a.Play();
  WriteState("dimmed");
 }

 void Undim()
 {
  lastActivityAt=Environment.TickCount64;
  if(!dimmed)return;
  dimmed=false;
  if(web!=null)web.Eval("window.qhSaver&&qhSaver(false)");
  if(dimShade!=null)dimShade.Opacity=0;
  WriteState("undimmed");
 }

 void OpenAudioPicker()
 {
  if(audioPicker!=null)return;
  try{
   audioPicker=new AudioPicker(ScreenWidth,ScreenHeight,SclX,SclY,SclF,darkMode,ink,muted,accent);
   Window.Instance.Add(audioPicker.Overlay);
   audioPicker.Overlay.RaiseToTop();
   WriteState("audio_open");
  }catch(Exception ex){audioPicker=null;DebugLog.Error("Audio","picker failed",ex);}
 }

 void CloseAudioPicker()
 {
  if(audioPicker==null)return;
  try{Window.Instance.Remove(audioPicker.Overlay);audioPicker.Overlay.Dispose();}catch{}
  audioPicker=null;
  RefreshSettings();UpdateFocus(false);
 }

 void WriteState(string activity)
 {
  string summary = $"page={page} sel={selected} area={area} reord={reordering} key={lastKey} vol={currentVolume} mute={currentMute}";
  DebugLog.RecordState(activity, summary);
 }

 static FileStream instanceLock;
 static readonly DateTime startedAt=DateTime.UtcNow;
 [System.Runtime.InteropServices.DllImport("libaul.so.0")] static extern int aul_resume_pid(int pid);
 static void LogLive(string msg){try{File.AppendAllText("/tmp/quiet-home-live.log",DateTime.Now.ToString("HH:mm:ss.fff")+" [INFO] "+msg+"\n");}catch{}}
 static string HttpText(string url,string method){
  try{
   var req=(System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
   req.Method=method;req.Timeout=600;req.ReadWriteTimeout=600;if(method=="POST")req.ContentLength=0;
   using(var resp=(System.Net.HttpWebResponse)req.GetResponse())using(var sr=new StreamReader(resp.GetResponseStream()))return sr.ReadToEnd();
  }catch{return null;}
 }
 // Only one Quiet Home: the TV's launch pool sometimes starts several copies at once (seen 4 at 10:27:58 on 29.12.).
 // The first copy holds an exclusive lock; any other copy asks it to take the launch and exits.
 static bool TakeInstanceLock()
 {
  try{instanceLock=new FileStream("/tmp/quiet-home.lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);return true;}
  catch(IOException){}
  catch(Exception){return true;}
  // Warm return first: amd keeps a stale "launching" entry for us and so starts a new copy on every Home key.
  // Instead of a cold start, ask amd to resume the copy that is already running (same as aul_test resume_pid),
  // check within 5 s that it came back, and leave. Only if that fails does the newest copy take over.
  try{
   int oldPid=0; bool wasPaused=false; int infoPort=0;
   for(int port=8131;port<=8139&&oldPid==0;port++){
    string w=HttpText("http://127.0.0.1:"+port+"/api/qh/whoami","GET");
    if(w==null)continue;
    var m=System.Text.RegularExpressions.Regex.Match(w,"\"pid\":(\\d+)");
    if(m.Success){oldPid=int.Parse(m.Groups[1].Value);wasPaused=w.Contains("\"paused\":true");infoPort=port;}
   }
   if(oldPid>0){
    int rc=-1;try{rc=aul_resume_pid(oldPid);}catch(Exception ex){LogLive("Instance: resume_pid failed: "+ex.Message);}
    bool back=false;
    // right after standby the TV is very busy (load ~28): give the resume up to 5 s before falling back
    for(int i=0;rc>0&&i<25&&!back;i++){
     System.Threading.Thread.Sleep(200);
     string w=HttpText("http://127.0.0.1:"+infoPort+"/api/qh/whoami","GET");
     back=w!=null&&w.Contains("\"paused\":false");
    }
    LogLive("Instance: pid "+System.Diagnostics.Process.GetCurrentProcess().Id+" resumed pid "+oldPid+" (rc="+rc+", was paused="+wasPaused+", back="+back+")");
    if(rc>0&&back)return false;
   }
  }catch(Exception ex){LogLive("Instance: warm return failed: "+ex.Message);}
  // Newest wins: this copy was started by amd for a real launch (Home key, power on), so amd tracks it.
  // Ask the running copy to leave, then take the lock. If it does not leave, fall back to the old hand-over.
  try{
   bool asked=false,accepted=false;
   for(int port=8131;port<=8139&&!asked;port++){
    try{
     var req=(System.Net.HttpWebRequest)System.Net.WebRequest.Create("http://127.0.0.1:"+port+"/api/qh/handover");
     req.Method="POST";req.Timeout=600;req.ContentLength=0;
     using(var resp=(System.Net.HttpWebResponse)req.GetResponse()){
      if((int)resp.StatusCode==200){asked=true;using(var sr=new StreamReader(resp.GetResponseStream()))accepted=sr.ReadToEnd().Contains("\"accept\":true");}
     }
    }catch{}
   }
   for(int i=0;accepted&&i<30;i++){
    System.Threading.Thread.Sleep(200);
    try{
     instanceLock=new FileStream("/tmp/quiet-home.lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
     try{File.AppendAllText("/tmp/quiet-home-live.log",DateTime.Now.ToString("HH:mm:ss.fff")+" [INFO] Instance: pid "+System.Diagnostics.Process.GetCurrentProcess().Id+" took over (asked="+asked+")\n");}catch{}
     System.Threading.Thread.Sleep(300); // let the old copy's ports close
     return true;
    }catch(IOException){}
   }
  }catch{}
  try{
   for(int port=8131;port<=8139;port++){
    try{
     var req=(System.Net.HttpWebRequest)System.Net.WebRequest.Create("http://127.0.0.1:"+port+"/api/qh/raise");
     req.Method="POST";req.Timeout=600;req.ContentLength=0;
     using(var resp=(System.Net.HttpWebResponse)req.GetResponse()){if((int)resp.StatusCode==200)break;}
    }catch{}
   }
  }catch{}
  try{File.AppendAllText("/tmp/quiet-home-live.log",DateTime.Now.ToString("HH:mm:ss.fff")+" [INFO] Instance: duplicate pid "+System.Diagnostics.Process.GetCurrentProcess().Id+" handed over and exits\n");}catch{}
  return false;
 }
public static void Main(string[] args){if(!TakeInstanceLock())return;System.Threading.ThreadPool.SetMinThreads(32,32);AppDomain.CurrentDomain.UnhandledException+=(o,e)=>{try{DebugLog.Error("Crash",e.ExceptionObject?.ToString()??"unknown");}catch{}};using(var app=new QuietHome())app.Run(args);}
}
