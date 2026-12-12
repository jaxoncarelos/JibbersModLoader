using System.Text.Json.Nodes;
using Jibbers.Sdk;
using Jibbers.Sdk.Multiplayer;
using Jibbers.Sdk.UI;

namespace SlopeVoice;
public sealed class SlopeVoiceMod : JibbersMod
{
    // Formerly "Slope Voice" (id slope_voice, SlopeVoice.dll). Saved settings and mutes are carried over once,
    // and the old DLL is skipped by the loader if it is still installed, so nobody runs voice chat twice.
    const string OldId="slope_voice";
    public override string Id=>"easy_voice_chat";
    public override string Name=>"Easy Voice Chat";
    public override IReadOnlyList<string> Conflicts=>[OldId];
    public override string Author=>"convrist";
    public override string Description=>"Talk to other players on your server who have Easy Voice Chat. A green mic shows who is talking; press N to mute someone.";
    [Choice("Microphone mode",MicModes.VoiceActivated,MicModes.Muted,MicModes.PushToTalk,MicModes.VoiceActivated,MicModes.AlwaysOn,Key="mic_mode",Section="Microphone",
        Tooltip="Push to Talk: hold the talk key. Voice Activated: sends only while you speak. Always On: sends everything, also when the game is in the background. Muted: you still hear everyone.")]
    public string MicMode{get;private set;}=MicModes.VoiceActivated;
    [KeyBinding("Push to talk key",Key.V,Key="talk_key",Section="Microphone",Tooltip="Hold to talk in Push to Talk mode. Keeps sending a quarter second after you let go, so your last word is not cut off.")]
    public Key TalkKey{get;private set;}=Key.V;
    [KeyBinding("Mute toggle key",Key.M,Key="mute_key",Section="Microphone",Tooltip="Press to mute your mic; press again to go back to the mode you had.")]
    public Key MuteKey{get;private set;}=Key.M;
    [Slider("Voice activation sensitivity",0.6,0,1,0.05,Key="vad_sensitivity",Section="Microphone",
        Tooltip="Voice Activated mode only. Higher picks up quieter speech; lower ignores more background noise. Your own mic turns green while it is sending.")]
    public float Sensitivity{get;private set;}=0.6f;
    [Toggle("Hear voice chat",true,Key="listen",Section="Playback")] public bool Listen{get;private set;}=true;
    [Slider("Voice volume",1,0,2,0.05,Key="volume",Section="Playback",Tooltip="1 is normal, 2 is twice as loud. Changes voice chat only, never the game's own volume.")]
    public float Volume{get;private set;}=1f;
    [Toggle("Green mic above talking players",true,Key="talker_icons",Section="Display",Tooltip="Shows the green mic over a player's name while they talk.")]
    public bool TalkerIcons{get;private set;}=true;
    [Toggle("List who is talking",true,Key="talker_list",Section="Display",Tooltip="Names of the players talking, above your mic. Also works when their nameplate is out of sight.")]
    public bool TalkerList{get;private set;}=true;
    [Toggle("Show my mic and voice status",true,Key="show_status",Section="Display",Tooltip="Your mic in the bottom-left corner (black idle, green sending, crossed muted) and how many players are in voice.")]
    public bool ShowStatus{get;private set;}=true;
    [Toggle("Mic test: hear yourself",false,Key="mic_test",Section="Microphone",
        Tooltip="Plays your own voice back to you exactly as other players hear it, with a level meter next to your mic. Works anywhere, no server needed. Follows your microphone mode (hold the talk key in Push to Talk). Use headphones. Turns itself off when the game restarts.")]
    public bool MicTest{get;private set;}
    [KeyBinding("Mute a player key",Key.N,Key="mute_player_key",Section="Players",
        Tooltip="Press while an annoying player is talking to mute them. If several are talking, put that player's name near the middle of your screen first. Press it the same way to unmute. Only you stop hearing them; they are not told. Remembered after restarts.")]
    public Key MutePlayerKey{get;private set;}=Key.N;
    [Toggle("Unmute all players",false,Key="unmute_all",Section="Players",Tooltip="Turn on to unmute everyone you muted. It switches itself back off.")]
    public bool UnmuteAll{get;private set;}
    volatile Dictionary<string,string> devices=Microphone.Devices();
    readonly string[] deviceOptions;
    public override IEnumerable<Setting> Settings=>base.Settings.Append(Setting.Choice("input_device","Input microphone",deviceOptions,Microphone.Default).InSection("Microphone")
        .WithTooltip("The microphone to send. Changes apply immediately. If it is unplugged, Windows' default microphone is used until it comes back. Restart the game to list a newly connected microphone."));
    readonly MicIcons icons=new();
    readonly GamePlayers players=new();
    readonly TalkerMarkers markers;
    readonly PlayerMutes mutes;
    /// <summary>Game client id to Steam id of the Easy Voice Chat players here (published by the voice thread).</summary>
    volatile Dictionary<int,SteamId> voicePeers=[];
    readonly PushToTalkLatch pushToTalk=new();
    Roster roster=Roster.Empty;
    volatile bool stopping,talkAllowed,replay,micFailed,micFallback,micSilent;
    volatile float micLevel;
    volatile string roomStatus="",toast="";
    volatile int[] speakingIds=[];
    long mainTick,nextRoster,nextHud,nextHudRefresh,localSpeakingUntil,toastUntil;
    string lastError="",unmuteMode=MicModes.VoiceActivated;int lastCount=-1;
    MicImage? localIcon;Thread? worker;
    HudPanel? hud;HudLabel? statusLabel,talkLabel;string shownStatus="",shownTalk="";bool hudVisible;
    public SlopeVoiceMod()
    {
        CarryOverOldFiles();
        deviceOptions=DeviceOptions(devices.Keys,SavedDevice());
        markers=new(icons,Log);
        var folder=ModFolder();
        mutes=new(folder is null?null:Path.Combine(folder,Id+".muted.json"),Log);
    }
    /// <summary>Picker options: Windows default, the connected inputs, and the saved one even while it is unplugged (so the choice is not lost).</summary>
    internal static string[] DeviceOptions(IEnumerable<string> connected,string? saved)
    {
        var options=new List<string>{Microphone.Default};
        foreach(var name in connected)if(!options.Contains(name))options.Add(name);
        if(!string.IsNullOrWhiteSpace(saved) && !options.Contains(saved))options.Add(saved);
        return options.ToArray();
    }
    /// <summary>The JibbersMods folder (this DLL lives in JibbersMods\cs).</summary>
    static string? ModFolder()
    {
        var folder=Path.GetDirectoryName(typeof(SlopeVoiceMod).Assembly.Location);
        return string.IsNullOrEmpty(folder)?null:Path.GetDirectoryName(folder)??folder;
    }
    /// <summary>
    /// First start after the rename: copy the old settings and mute list to the new names. Runs in the
    /// constructor, before the SDK reads the settings file. The old files are left in place.
    /// </summary>
    void CarryOverOldFiles()
    {
        var folder=ModFolder();
        if(folder is not null)carriedOver.AddRange(CarryOver(folder,OldId,Id));
    }
    internal static List<string> CarryOver(string folder,string oldId,string newId)
    {
        var copied=new List<string>();
        foreach(var suffix in new[]{".settings.json",".muted.json"})
        {
            try
            {
                string from=Path.Combine(folder,oldId+suffix),to=Path.Combine(folder,newId+suffix);
                if(File.Exists(from) && !File.Exists(to)){File.Copy(from,to);copied.Add(oldId+suffix);}
            }
            catch(Exception e) when (e is IOException or UnauthorizedAccessException){}
        }
        return copied;
    }
    readonly List<string> carriedOver=[];
    string? SavedDevice()
    {
        try
        {
            var folder=ModFolder();
            if(folder is null)return null;
            var file=Path.Combine(folder,Id+".settings.json");
            return File.Exists(file)?JsonNode.Parse(File.ReadAllText(file))?["input_device"]?.GetValue<string>():null;
        }
        catch(Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException){return null;}
    }
    public override void OnLoad()
    {
        hud=Hud.Register("voice",new HudOptions{SortingOrder=926});
        statusLabel=hud.AddText("status",new HudTextOptions{Anchor=HudAnchor.BottomLeft,Offset=MicLayout.Status,Size=new(900,40),FontSize=20,Color=new(1,1,1,0.92f),Alignment=HudTextAlignment.Left,RichText=true});
        talkLabel=hud.AddText("talking",new HudTextOptions{Anchor=HudAnchor.BottomLeft,Offset=MicLayout.TalkerList,Size=new(700,200),FontSize=23,Color=new(1,1,1,1),Alignment=HudTextAlignment.BottomLeft,RichText=true});
        Jibbers.Sdk.Game.Env.Manager.UpdateMethod.Before((_,_)=>Frame());
        Jibbers.Sdk.Game.Event.EnterReplay.Subscribe(_=>{replay=true;talkAllowed=false;});
        Jibbers.Sdk.Game.Event.ExitReplay.Subscribe(_=>replay=false);
        Jibbers.Sdk.Game.Event.ChangeScene.Subscribe(_=>{talkAllowed=false;Volatile.Write(ref roster,Roster.Empty);players.Invalidate();markers.Reset();});
        Input.OnPressed(()=>MuteKey,ToggleMute);
        Input.OnPressed(()=>MutePlayerKey,MutePlayer);
        if(UnmuteAll)SetSetting("unmute_all",JsonValue.Create(false));
        if(mutes.Count>0)Log($"{mutes.Count} muted player(s) loaded");
        if(carriedOver.Count>0)Log($"Renamed from Slope Voice: carried over {string.Join(" and ",carriedOver)}");
        if(MicMode!=MicModes.Muted)unmuteMode=MicMode;
        // The mic test is for one session only, so a forgotten test never keeps playing you back.
        if(MicTest)SetSetting("mic_test",JsonValue.Create(false));
        worker=new Thread(Run){IsBackground=true,Name="Easy Voice Chat"};worker.Start();
        Log($"Loaded v{Version}. Microphone mode: {MicMode}. Input devices: {string.Join(", ",devices.Keys)}");
    }
    void ToggleMute()
    {
        try
        {
            if(MicMode==MicModes.Muted){SetSetting("mic_mode",JsonValue.Create(unmuteMode));Toast($"Mic on ({unmuteMode})");}
            else{unmuteMode=MicMode;SetSetting("mic_mode",JsonValue.Create(MicModes.Muted));Toast($"Mic muted. Press {KeyName(MuteKey)} to unmute");}
        }
        catch(Exception e){Report(e);}
    }
    bool IsMuted(int id)=>voicePeers.TryGetValue(id,out var steam) && mutes.Contains(steam);
    /// <summary>Main thread (key callback): mute or unmute the player you are looking at, else the one player talking.</summary>
    void MutePlayer()
    {
        try
        {
            var current=Volatile.Read(ref roster);var peers=voicePeers;var key=KeyName(MutePlayerKey);
            if(!Enabled || current.LocalId<0)return;
            var candidates=peers.Keys.Where(id=>id!=current.LocalId)
                .Select(id=>(Id:id,Name:current.Players.FirstOrDefault(p=>p.Id==id)?.Name??""))
                .Where(c=>c.Name.Length>0).ToArray();
            if(candidates.Length==0){Toast("Nobody else here has Easy Voice Chat");return;}
            var target=markers.Aimed(candidates,players,Environment.TickCount64);
            if(target<0)
            {
                var talking=speakingIds.Where(id=>candidates.Any(c=>c.Id==id)).ToArray();
                if(talking.Length==1)target=talking[0];
                else
                {
                    Toast(talking.Length>1?$"Several players are talking: put the name of the one to mute near the middle of your screen, then press {key}"
                        :$"Press {key} while a player is talking, or with their name near the middle of your screen");
                    return;
                }
            }
            var name=candidates.First(c=>c.Id==target).Name;
            var nowMuted=mutes.Toggle(peers[target],name);
            Log(nowMuted?$"Muted {name}":$"Unmuted {name}");
            Toast(nowMuted?$"Muted {name} (only for you). Press {key} on them again to unmute":$"Unmuted {name}");
        }
        catch(Exception e){Report(e);}
    }
    void Toast(string text){toast=text;Interlocked.Exchange(ref toastUntil,Environment.TickCount64+2500);}
    static string KeyName(Key key)=>key.ToString() switch{var s when s.Length==2 && s[0]=='D' && char.IsDigit(s[1])=>s[1..],var s=>s};
    void Frame()
    {
        if(stopping)return;
        var now=Environment.TickCount64;
        var focused=Input.GameFocused;var typing=focused && Input.Typing;
        var pushing=pushToTalk.Update(now,Input.IsDown(TalkKey),MicMode==MicModes.PushToTalk && focused && !typing);
        talkAllowed=Enabled && !replay && (MicModes.OpenMic(MicMode) || pushing);
        Interlocked.Exchange(ref mainTick,now);
        if(now>=nextRoster)
        {
            nextRoster=now+250;
            try
            {
                if(Enabled)
                {
                    var current=players.Refresh(now);
                    Volatile.Write(ref roster,current);
                    if(current.Players.Length!=lastCount)
                    {lastCount=current.Players.Length;Log($"Server players: {lastCount} (you are {current.LocalId})");}
                }
                else{Volatile.Write(ref roster,Roster.Empty);}
            }
            catch(Exception e){talkAllowed=false;Volatile.Write(ref roster,Roster.Empty);Report(e);}
        }
        var snapshot=Volatile.Read(ref roster);
        var onServer=Enabled && snapshot.LocalId>=0;
        var talking=speakingIds;
        try{markers.Draw(talking,IsMuted,snapshot,players,now,onServer && !replay && TalkerIcons);}
        catch(Exception e){Report(e);}
        if(now<nextHud)return;
        nextHud=now+100;
        try
        {
            if(localIcon is null || localIcon.Dead){localIcon?.Dispose();localIcon=new(icons);}
            var muted=MicMode==MicModes.Muted || micFailed;
            var state=muted?MicState.Muted:now<Interlocked.Read(ref localSpeakingUntil) && talkAllowed?MicState.Speaking:MicState.Idle;
            var testing=Enabled && MicTest;
            localIcon.Show(state,(onServer || testing) && !replay && ShowStatus);
            UpdateHud(onServer,testing,snapshot,talking,now);
        }
        catch(Exception e){Report(e);}
    }
    void UpdateHud(bool onServer,bool testing,Roster current,IReadOnlyCollection<int> talking,long now)
    {
        var status="";var talk="";
        var toasting=now<Interlocked.Read(ref toastUntil);
        if((onServer || testing) && !replay && (ShowStatus || testing || toasting))status=now<Interlocked.Read(ref toastUntil)?toast:StatusLine(onServer,testing);
        if(onServer && TalkerList)
        {
            // Players you muted still show while they talk, in grey, so you can see the mute working and undo it.
            var names=talking.Select(id=>(Name:current.Players.FirstOrDefault(p=>p.Id==id)?.Name,Muted:IsMuted(id)))
                .Where(n=>n.Name is not null).DistinctBy(n=>n.Name).OrderBy(n=>n.Muted).ToArray();
            talk=string.Join("\n",names.Take(5).Select(n=>n.Muted?$"<color=#8A8A8E><noparse>{Escape(n.Name!)}</noparse> (muted)</color>":$"<color=#62DE8E><noparse>{Escape(n.Name!)}</noparse></color>"))
                +(names.Length>5?$"\n<color=#A8A8AC>+{names.Length-5} more</color>":"");
        }
        var visible=status.Length>0 || talk.Length>0;
        if(hud is null)return;
        // Re-send the text once a second while shown: the SDK rebuilds its canvas on update if a scene change destroyed it.
        var refresh=visible && now>=nextHudRefresh;if(refresh)nextHudRefresh=now+1000;
        if((status!=shownStatus || refresh) && statusLabel is not null){statusLabel.Text=status;shownStatus=status;}
        if((talk!=shownTalk || refresh) && talkLabel is not null){talkLabel.Text=talk;shownTalk=talk;}
        if(visible!=hudVisible){if(visible)hud.Show();else hud.Hide();hudVisible=visible;}
    }
    /// <summary>One short line: connection, then what your mic is doing.</summary>
    string StatusLine(bool onServer,bool testing)
    {
        var room=testing?"<color=#62DE8E>Mic test</color> "+LevelMeter(micLevel,MicMode==MicModes.VoiceActivated?VoiceGate.Threshold(Sensitivity):MicPolicy.SpeakingLevel)
            :roomStatus.Length==0?"Connecting to voice...":roomStatus;
        if(testing && onServer && roomStatus.Length>0)room+=$"  -  {roomStatus}";
        string mic;
        if(micFailed)mic="<color=#E4584A>mic not working</color> (check Input microphone in Options > Mods)";
        else if(micSilent && MicMode!=MicModes.Muted)mic="<color=#E4584A>mic sends only silence</color> (check Windows Settings > Privacy > Microphone, or pick another Input microphone)";
        else if(MicMode==MicModes.Muted)mic=$"muted, press {KeyName(MuteKey)} to unmute";
        else if(MicMode==MicModes.PushToTalk)mic=$"hold {KeyName(TalkKey)} to talk";
        else if(MicMode==MicModes.VoiceActivated)mic="voice activated";
        else mic="mic always on";
        var fallback=micFallback && !micFailed?" (saved mic not found, using Windows default)":"";
        return $"<color=#E8E8EA>{room}</color><color=#A8A8AC>  -  {mic}{fallback}</color>";
    }
    /// <summary>A text level meter: green bars above the speaking level, grey below it.</summary>
    internal static string LevelMeter(float level,float speaking)
    {
        const int Bars=12;
        var filled=level>0?(int)Math.Clamp(Math.Round((20*Math.Log10(level)+60)/50*Bars),0,Bars):0;
        var color=level>speaking?"#62DE8E":"#A8A8AC";
        return $"<color={color}>{new string('|',filled)}</color><color=#4A4A4E>{new string('|',Bars-filled)}</color>";
    }
    static string Escape(string text)=>text.Replace("</noparse>","",StringComparison.OrdinalIgnoreCase);
    void Report(Exception e){lock(this){if(lastError!=e.Message){lastError=e.Message;Log(e.ToString());}}}
    void Run()
    {
        SteamFlat? steam=null;
        while(!stopping && steam is null){steam=SteamFlat.TryOpen(out _);if(steam is null)Thread.Sleep(500);}
        if(steam is null)return;
        var outputs=new Dictionary<SteamId,(VoiceOutput Output,long Used)>();
        var voiceGate=new VoiceGate();var send=new List<byte[]>();
        var loopback=new VoiceLoopback();VoiceOutput? echo=null;long lastSound=0;
        long retryMic=0,nextState=0,nextDeviceScan=0;string device="\0";bool rescan=false;
        var lastPeers="\0";
        Microphone? mic=null;
        try
        {
            using var link=new VoiceLink(steam);
            var room=link.Room;
            while(!stopping)
            {
                var now=Environment.TickCount64;
                try
                {
                    var current=Volatile.Read(ref roster);
                    var connected=Enabled && current.LocalId>=0 && now-current.Time<4000;
                    var canHear=connected && Listen && Volume>0;
                    link.Tick(connected?current:Roster.Empty,canHear,MicMode==MicModes.Muted || micFailed,now,(from,pcm)=>
                    {
                        // Muted players still count as talking (crossed mic, grey name) but are not played.
                        if(mutes.Contains(from)){if(outputs.Remove(from,out var silenced))silenced.Output.Dispose();return;}
                        try
                        {
                            if(!outputs.TryGetValue(from,out var output))
                            {if(outputs.Count>=16)return;output=(new VoiceOutput(),now);}
                            outputs[from]=(output.Output,now);
                            output.Output.Play(pcm,Volume,now);
                        }
                        catch(Exception e){Report(e);if(outputs.Remove(from,out var failed))failed.Output.Dispose();}
                    });
                    if(now>=nextState)
                    {
                        nextState=now+100;
                        var map=new Dictionary<int,SteamId>();foreach(var (steamId,clientId) in room.KnownPeers)map.TryAdd(clientId,steamId);
                        voicePeers=map;
                        speakingIds=link.SpeakingIds(now);
                        roomStatus=connected?room.Status:"";
                        var names=string.Join(", ",room.KnownPeers.Values.Order().Select(id=>current.Players.FirstOrDefault(p=>p.Id==id)?.Name??$"#{id}"));
                        // Logged on every change, including "joined but alone": that line proves the Steam side works without a second player.
                        var line=names.Length>0?$"Voice connected with {room.KnownPeers.Count}: {names}":connected && room.InRoom?"Voice room joined (Steam OK); nobody else on this server has Easy Voice Chat yet":connected?"Voice: looking for the server's voice room...":"Voice: not on a server";
                        if(line!=lastPeers){lastPeers=line;Log(line);}
                    }
                    var listeners=link.Listeners(now);
                    // The saved microphone, or Windows' default while it is missing. The list is checked again every 5 s
                    // while falling back, and also when the saved mic stops working (it may have been unplugged mid-game).
                    var selected=GetString("input_device");if(selected.Length==0)selected=Microphone.Default;
                    var (endpoint,fallback)=DeviceChoice.Resolve(selected,devices);
                    if((fallback || rescan) && now>=nextDeviceScan)
                    {
                        nextDeviceScan=now+5000;rescan=false;
                        devices=Microphone.Devices();(endpoint,fallback)=DeviceChoice.Resolve(selected,devices);
                        if(!fallback && micFallback)Log($"Microphone '{selected}' is connected again");
                    }
                    if(fallback && !micFallback)Log($"Microphone '{selected}' not found; using the Windows default microphone");
                    micFallback=fallback;
                    var testing=Enabled && MicTest;
                    var active=(connected || testing) && !replay && talkAllowed && MicMode!=MicModes.Muted && now-Interlocked.Read(ref mainTick)<1000;
                    if(!active || endpoint!=device)
                    {
                        mic?.Dispose();mic=null;voiceGate.Reset();Interlocked.Exchange(ref localSpeakingUntil,0);micLevel=0;lastSound=now;micSilent=false;
                        if(endpoint!=device){device=endpoint;retryMic=0;micFailed=false;}
                    }
                    if(active && now>=retryMic)
                    {
                        try
                        {
                            mic??=new Microphone(endpoint);micFailed=false;
                            var gated=MicMode==MicModes.VoiceActivated;var threshold=VoiceGate.Threshold(Sensitivity);
                            foreach(var pcm in mic.Read())
                            {
                                var level=MicPolicy.Level(pcm);micLevel=level;
                                // Exact digital silence for 5 s usually means Windows privacy settings block the mic.
                                if(level>0)lastSound=now;micSilent=now-lastSound>5000;
                                send.Clear();
                                if(gated)voiceGate.Process(pcm,level,threshold,send);else send.Add(pcm);
                                if(gated?voiceGate.IsOpen:level>MicPolicy.SpeakingLevel)Interlocked.Exchange(ref localSpeakingUntil,now+250);
                                foreach(var frame in send)
                                {
                                    if(listeners.Length==0 && !testing)break;
                                    var packet=link.Send(frame,listeners);
                                    // Mic test: the exact packet a listener gets, decoded and played back here.
                                    if(testing && loopback.Receive(packet,now) is {} back)
                                    {
                                        // A playback problem must not be mistaken for a broken microphone.
                                        try{echo??=new VoiceOutput();echo.Play(back,Volume,now);}
                                        catch(Exception e){Report(e);echo?.Dispose();echo=null;}
                                    }
                                }
                            }
                        }
                        catch(Exception e){mic?.Dispose();mic=null;micFailed=true;retryMic=now+2000;if(endpoint.Length>0)rescan=true;Report(e);}
                    }
                    if(echo is not null)
                    {
                        try{echo.Pump(now);}catch(Exception e){Report(e);echo.Dispose();echo=null;}
                        if(!testing){echo?.Dispose();echo=null;}
                    }
                    if(!active){micLevel=0;micSilent=false;}
                    foreach(var peer in outputs.Keys.ToArray())
                    {
                        var item=outputs[peer];
                        try{item.Output.Pump(now);}
                        catch(Exception e){Report(e);item.Output.Dispose();outputs.Remove(peer);continue;}
                        if(!canHear || !room.KnownPeers.ContainsKey(peer) || now-item.Used>10000){item.Output.Dispose();outputs.Remove(peer);}
                    }
                }
                catch(Exception e)
                {
                    // Anything unexpected is logged and voice carries on, instead of stopping for the rest of the session.
                    Report(e);Thread.Sleep(250);
                }
                Thread.Sleep(20);
            }
        }
        catch(Exception e){micFailed=true;Report(e);}
        finally{mic?.Dispose();echo?.Dispose();Interlocked.Exchange(ref localSpeakingUntil,0);speakingIds=[];voicePeers=[];foreach(var item in outputs.Values)item.Output.Dispose();}
    }
    public override void OnSettingChanged(string key,JsonNode value)
    {
        if(key is "enabled" or "mic_mode" or "input_device" or "talk_key")talkAllowed=false;
        if(key=="unmute_all" && UnmuteAll)
        {
            var count=mutes.Clear();SetSetting("unmute_all",JsonValue.Create(false));
            if(count>0)Log($"Unmuted all {count} muted player(s)");
            Toast(count==0?"Nobody was muted":count==1?"Unmuted 1 player":$"Unmuted {count} players");
        }
        if(key=="mic_test" && worker is not null)Toast(MicTest?(MicMode==MicModes.Muted?$"Mic test on, but you are muted: press {KeyName(MuteKey)}":"Mic test on: talk and you should hear yourself"):"Mic test off");
        if(key=="mic_mode" && MicMode!=MicModes.Muted)unmuteMode=MicMode;
        if(key=="enabled" && !Enabled)
        {
            Volatile.Write(ref roster,Roster.Empty);
            MainThread.Later(()=>{localIcon?.Show(MicState.Muted,false);});
        }
    }
    public override void OnUnload()
    {
        stopping=true;talkAllowed=false;worker?.Join(1500);
        hud?.Dispose();
        MainThread.Later(()=>{markers.Dispose();players.Dispose();localIcon?.Dispose();icons.Dispose();});
    }
}
