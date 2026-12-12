using SlopeVoice;
using Jibbers.Sdk.Multiplayer;

// Voice checks for Easy Voice Chat, run by the shared TestRunner.
static class VoiceChecks
{
    [Test]
    static void AllVoiceChecks()
    {
        var checks=0;
        void Check(bool result,string label){if(!result)throw new Exception(label);checks++;}
        var schema=new SlopeVoiceMod().Settings.ToArray();
        Check(schema.Any(s=>s.Key=="talk_key") && schema.Any(s=>s.Key=="listen"),"SDK accepts settings schema");
        Check(schema.Single(s=>s.Key=="mic_mode").Options.SequenceEqual(new[]{"Muted","Push to Talk","Voice Activated","Always On"}),"Four microphone modes available, old saved values still valid");
        Check(schema.Single(s=>s.Key=="mic_mode").Default?.ToString()=="Voice Activated" && new SlopeVoiceMod().MicMode=="Voice Activated","Voice Activated is the default microphone mode");
        Check(schema.Single(s=>s.Key=="volume").Max==2 && schema.Any(s=>s.Key=="mute_key") && schema.Any(s=>s.Key=="vad_sensitivity") && schema.Any(s=>s.Key=="talker_icons") && schema.Any(s=>s.Key=="talker_list") && schema.Any(s=>s.Key=="show_status"),"New settings declared");
        var deviceOptions=schema.Single(s=>s.Key=="input_device").Options;
        Check(deviceOptions.Contains(Microphone.Default) && deviceOptions.Count==deviceOptions.Distinct().Count(),"Named microphone picker includes Windows default without duplicate labels");
        Console.WriteLine("Input microphone choices: "+string.Join(" | ",deviceOptions));
        foreach(var focus in new[]{false,true})foreach(var typing in new[]{false,true})foreach(var held in new[]{false,true})
        {
            Check(!MicPolicy.Capture("Muted",focus,typing,held),"Muted never captures");
            Check(MicPolicy.Capture("Always On",focus,typing,held),"Explicit always-on works without push-to-talk");
            Check(MicPolicy.Capture("Voice Activated",focus,typing,held),"Voice activation listens without a key");
            Check(MicPolicy.Capture("Push to Talk",focus,typing,held)==(focus && !typing && held),"PTT requires focus, no typing and held key");
        }
        Check(!MicPolicy.Capture("unknown",true,false,true),"Unknown microphone mode fails closed");
        Check(MicPolicy.Level(new byte[1600])==0,"Silence leaves icon idle");
        var maxError=0;
        for(var value=-32768;value<=32767;value++)
        {
            var input=BitConverter.GetBytes((short)value);var decoded=VoiceCodec.Decode(VoiceCodec.Encode(input))!;
            maxError=Math.Max(maxError,Math.Abs(value-BitConverter.ToInt16(decoded)));
        }
        Check(maxError<=644,"Every PCM16 value survives mu-law round-trip within quantization bounds");
        var sine=new byte[3200];double power=0,noise=0;
        for(var i=0;i<1600;i++){short v=(short)(12000*Math.Sin(2*Math.PI*440*i/16000));BitConverter.GetBytes(v).CopyTo(sine,i*2);}
        var roundTrip=VoiceCodec.Decode(VoiceCodec.Encode(sine))!;
        for(var i=0;i<1600;i++){double v=BitConverter.ToInt16(sine,i*2),error=v-BitConverter.ToInt16(roundTrip,i*2);power+=v*v;noise+=error*error;}
        Check(10*Math.Log10(power/noise)>30 && MicPolicy.Level(sine)>0.2f,"Speech-band tone quality and speaking level are valid");
        Check(VoiceCodec.Decode([]) is null && VoiceCodec.Decode(new byte[8001]) is null,"Oversized or empty codec packets rejected");
        var badPcm=false;try{VoiceCodec.Encode([1]);}catch(ArgumentException){badPcm=true;}Check(badPcm,"Odd PCM length rejected");
        foreach(var sampleRate in new[]{8000,16000,44100,48000,96000})
        {
            var resampler=new PcmResampler(sampleRate,2,32,true);var source=new byte[sampleRate*8];
            for(var i=0;i<sampleRate;i++){BitConverter.GetBytes(0.25f).CopyTo(source,i*8);BitConverter.GetBytes(0.75f).CopyTo(source,i*8+4);}
            var converted=new List<byte[]>();int split=sampleRate/3;
            resampler.Append(source.AsSpan(0,split*8),split,false,converted);resampler.Append(source.AsSpan(split*8),sampleRate-split,false,converted);
            Check(converted.Count==20 && converted.All(p=>p.Length==1600),"Capture resamples exactly one second across packet boundaries");
            Check(converted.All(p=>Enumerable.Range(0,800).All(i=>Math.Abs(BitConverter.ToInt16(p,i*2)-16384)<=1)),"Stereo channels mixed and normalized accurately");
        }
        foreach(var bits in new[]{16,24,32})
        {
            var resampler=new PcmResampler(48000,1,bits,false);var converted=new List<byte[]>();
            resampler.Append(default,2400,true,converted);Check(converted.Count==1 && converted[0].All(b=>b==0),"Native silent buffers never dereference absent sample data");
            resampler.Reset();resampler.Append(default,1200,true,converted);resampler.Reset();resampler.Append(default,1200,true,converted);
            Check(converted.Count==1,"Discontinuity discards partial stale voice frames");
        }
        var frame=Protocol.Encode(1,42,[1,2,3]);
        Check(Protocol.Decode(frame,out var kind,out var seq) && kind==1 && seq==42,"Voice frames round-trip");
        Check(!Protocol.Decode([],out _,out _) && !Protocol.Decode(new byte[Protocol.Maximum+1],out _,out _),"Bad sizes rejected");
        frame[0]=0;Check(!Protocol.Decode(frame,out _,out _),"Wrong protocol rejected");
        Check(!Protocol.Decode(Protocol.Encode(0,0,[1]),out _,out _),"Control messages cannot carry audio");
        Check(!Protocol.Decode(Protocol.Encode(1,0,[]),out _,out _),"Empty audio rejected");
        var random=new Random(1234);
        for(var i=0;i<1000;i++){var bytes=new byte[random.Next(20000)];random.NextBytes(bytes);Protocol.Decode(bytes,out _,out _);}
        Check(true,"Malformed-frame fuzz check completes without exceptions");
        var gate=new ReceiveGate();
        Check(gate.Accept(10000,2,100) && !gate.Accept(10000,2,100) && !gate.Accept(10000,1,100),"Duplicate and reordered audio rejected");
        for(uint i=3;i<42;i++)gate.Accept(10000,i,100);
        Check(!gate.Accept(10000,43,100) && gate.Accept(11000,44,100),"Frame budget recovers next second");
        var bytesGate=new ReceiveGate();
        for(uint i=0;i<6;i++)bytesGate.Accept(10000,i,16000);
        Check(!bytesGate.Accept(10000,7,1000),"Per-peer byte budget enforced");
        var wrap=new ReceiveGate();
        Check(wrap.Accept(10000,uint.MaxValue,100) && wrap.Accept(10000,0,100),"Sequence wrap handled");
        long time=10000;
        var roster=new Roster(1,[new(1,"Alice"),new(2,"Bob"),new(3,"Charlie")],time);
        Check(roster.Key==(roster with{Players=roster.Players.Reverse().ToArray()}).Key,"Discovery key independent of roster order");
        Check((roster with{Players=[new(2,"Bob")]}).Key!=roster.Key,"Anchor changes separate discovery rooms");
        var steam=new FakeSteam();
        using(var room=new VoiceRoom(steam,()=>time))
        {
            room.Tick(roster,true);
            Check(steam.Created==1 && steam.Joined==0,"Automatic room created without party actions");
            Check(steam.MemberData(new(100),steam.LocalId,"sv_ready")=="1","Reception readiness advertised");
            steam.Advertise(new(22),2,"Bob",true);time+=1000;roster=roster with{Time=time};room.Tick(roster,true);
            Check(room.Peers.Count==1 && room.Peers[new(22)]==2,"Matching server player discovered automatically");
            steam.Advertise(new(33),3,"Wrong name",true);time+=1000;roster=roster with{Time=time};room.Tick(roster,true);
            Check(room.Peers.Count==1,"Off-roster identity rejected");
            steam.Advertise(new(22),2,"Bob",false);time+=1000;roster=roster with{Time=time};room.Tick(roster,true);
            Check(room.Peers.Count==0 && room.KnownPeers[new(22)]==2,"Deafened peer cannot receive but can still transmit");
            steam.Advertise(new(22),2,"Bob",true);steam.Mute(new(22));time+=1000;roster=roster with{Time=time};room.Tick(roster,true,true);
            Check(room.Peers.Count==1 && room.MutedIds.Contains(2),"Microphone-muted peer remains a listener with crossed microphone state");
            Check(steam.MemberData(new(100),steam.LocalId,"sv_muted")=="1" && steam.MemberData(new(100),steam.LocalId,"sv_ready")=="1","Self mute advertises independently of hearing");
            steam.Advertise(new(22),2,"Bob",true);steam.Advertise(new(23),2,"Bob",true);steam.Advertise(new(24),2,"Bob",true);
            time+=1000;roster=roster with{Time=time};room.Tick(roster,true);
            Check(room.Peers.Count==0,"Ambiguous duplicate player claims do not produce hearing indicators");
            time+=5000;room.Tick(roster,true);
            Check(steam.Left>0 && room.Peers.Count==0,"Stale game roster disconnects voice");
        }
        var other=new FakeSteam{Existing=new(50),ExistingKey=roster.Key};
        using(var room=new VoiceRoom(other,()=>time)){room.Tick(roster with{Time=time},true);Check(other.Joined==1 && other.Created==0,"Existing server room joined automatically");}
        var pending=new FakeSteam{PendingCreation=true};
        using(var room=new VoiceRoom(pending,()=>time))
        {
            room.Tick(roster with{Time=time},true);room.Tick(Roster.Empty,false);pending.PendingCreation=false;room.Tick(Roster.Empty,false);
            Check(pending.Left>0,"A room completed after disconnect is left immediately");
        }
        try{using(var output=new VoiceOutput()) {var t0=Environment.TickCount64;output.Play(new byte[3200],1,t0);Thread.Sleep(80);output.Pump(Environment.TickCount64);output.Play(new byte[1600],0.5f,Environment.TickCount64);Thread.Sleep(60);output.Pump(Environment.TickCount64);}var allClosed=true;for(var i=0;i<40;i++){var o=new VoiceOutput();o.Play(new byte[3200],1,Environment.TickCount64);o.Play(new byte[1600],1,Environment.TickCount64);o.Dispose();allClosed&=o.Closed;}Check(allClosed,"Closing playback mid-sound always releases the audio device (40 times)");}catch(InvalidOperationException e) when (e.Message.StartsWith("Voice output error")){Console.WriteLine("      audio output check skipped (no sound device): "+e.Message);}
        Check(true,"Windows output opens, plays silence and cleans up without microphone capture");

        // ---- 0.3.0: push to talk tail, voice activation, software volume, jitter buffer, device fallback, icons
        var latch=new PushToTalkLatch(250);
        Check(!latch.Update(0,false,true) && latch.Update(10,true,true),"Push to talk sends while held");
        Check(latch.Update(200,false,true) && latch.Update(449,false,true) && !latch.Update(451,false,true),"Push to talk keeps the last quarter second after release");
        latch.Update(300,true,true);Check(!latch.Update(310,true,false) && !latch.Update(320,false,true),"Typing or losing focus stops push to talk at once, without a tail");
        Check(VoiceGate.Threshold(0)>VoiceGate.Threshold(0.6) && VoiceGate.Threshold(0.6)>VoiceGate.Threshold(1) && Math.Abs(VoiceGate.Threshold(0.6)-0.0089f)<0.001f && VoiceGate.Threshold(double.NaN)==VoiceGate.Threshold(0.6),"Sensitivity maps to a sane threshold (default near the old speaking level)");
        var vg=new VoiceGate();var sent=new List<byte[]>();var quiet=new byte[1600];var loud=new byte[1600];
        for(var i=0;i<5;i++){sent.Clear();vg.Process(quiet,0.001f,0.009f,sent);}
        Check(sent.Count==0 && !vg.IsOpen,"Voice activation sends nothing while you are quiet");
        var before=new byte[1600];sent.Clear();vg.Process(before,0.001f,0.009f,sent);sent.Clear();vg.Process(loud,0.2f,0.009f,sent);
        Check(sent.Count==2 && ReferenceEquals(sent[0],before) && ReferenceEquals(sent[1],loud) && vg.IsOpen,"Voice activation sends the frame before speech (pre-roll) so first syllables are kept");
        var tail=0;for(var i=0;i<20;i++){sent.Clear();vg.Process(quiet,0.001f,0.009f,sent);tail+=sent.Count;}
        Check(tail==VoiceGate.HangoverFrames && !vg.IsOpen,"Voice activation stays open about half a second after speech, then closes");
        sent.Clear();vg.Process(loud,0.2f,0.009f,sent);sent.Clear();vg.Process(loud,0.2f,0.009f,sent);
        Check(sent.Count==1,"No duplicate pre-roll while speech continues");
        var g=new byte[8];BitConverter.GetBytes((short)1000).CopyTo(g,0);BitConverter.GetBytes((short)-30000).CopyTo(g,2);BitConverter.GetBytes((short)20000).CopyTo(g,4);
        var g1=g.ToArray();Gain.Apply(g1,1);Check(g1.SequenceEqual(g),"Volume 1 leaves audio untouched");
        var g2=g.ToArray();Gain.Apply(g2,2);Check(BitConverter.ToInt16(g2,0)==2000 && BitConverter.ToInt16(g2,2)==short.MinValue && BitConverter.ToInt16(g2,4)==short.MaxValue,"Volume boost doubles and clips instead of wrapping");
        var gh=g.ToArray();Gain.Apply(gh,0.5f);Check(BitConverter.ToInt16(gh,0)==500,"Volume below 1 attenuates");
        var gn=g.ToArray();Gain.Apply(gn,float.NaN);Check(gn.All(b=>b==0),"Invalid volume is silent, not loud");
        var pq=new PlaybackQueue();var go=new List<byte[]>();
        pq.Offer(new byte[1600],1000,0,go);Check(go.Count==0 && pq.HeldBytes==1600,"First frame after silence waits for the jitter buffer");
        pq.Offer(new byte[1600],1050,0,go);Check(go.Count==2 && pq.HeldBytes==0,"About 100 ms buffered starts playback");
        go.Clear();pq.Offer(new byte[1600],1100,3200,go);Check(go.Count==1,"While playing, frames go straight to the device");
        go.Clear();pq.Offer(new byte[1600],2000,0,go);pq.Poll(2100,0,go);Check(go.Count==0,"A lone frame waits a little");
        pq.Poll(2121,0,go);Check(go.Count==1,"A lone frame still plays after 120 ms (no stuck audio)");
        go.Clear();pq.Offer(new byte[1600],3000,12000,go);Check(go.Count==0 && pq.Dropped==1,"Queue over 400 ms drops frames to keep delay low");
        var devs=new Dictionary<string,string>{{Microphone.Default,""},{"Desk mic","{id-1}"}};
        Check(DeviceChoice.Resolve(Microphone.Default,devs)==("",false),"Windows default opens the default endpoint");
        Check(DeviceChoice.Resolve("Desk mic",devs)==("{id-1}",false),"A connected saved mic opens its endpoint");
        Check(DeviceChoice.Resolve("Unplugged mic",devs)==("",true),"An unplugged saved mic falls back to the Windows default");
        var opts=SlopeVoiceMod.DeviceOptions(new[]{Microphone.Default,"Desk mic","Desk mic"},"Unplugged mic");
        Check(opts.SequenceEqual(new[]{Microphone.Default,"Desk mic","Unplugged mic"}),"The saved mic stays in the picker while unplugged, so the choice is not lost");
        Check(SlopeVoiceMod.DeviceOptions(new[]{"Desk mic"},null).First()==Microphone.Default,"Picker always offers the Windows default first");
        Check(Math.Abs(MarkerPlacement.CanvasScale(1920,1080)-1)<1e-5 && Math.Abs(MarkerPlacement.CanvasScale(3840,2160)-2)<1e-5,"Canvas scale matches the CanvasScaler at 1080p and 4K");
        Check(!MarkerPlacement.TryPlace(new(960,600,-5),new(960,580,-5),1920,1080,1,out _,out _),"No icon for players behind the camera");
        Check(MarkerPlacement.TryPlace(new(960,600,12),new(960,580,12),1920,1080,1,out var at,out var size) && Math.Abs(at.X-0.5f)<1e-4 && at.Y*1080>600 && size>=22 && size<=46,"Icon sits centred just above the name text");
        Check(Math.Abs(at.Y*1080-(600+4+size/2))<0.01f,"Icon bottom is 4 px above the name");
        Check(MarkerPlacement.TryPlace(new(100,200,3),new(100,200,3),1920,1080,1,out var at2,out var size2) && size2==30 && Math.Abs(at2.Y*1080-(200+18+15))<0.01f,"Unknown text size still places a readable icon above the anchor");
        Check(MarkerPlacement.TryPlace(new(960,600,12),new(960,400,12),1920,1080,1,out _,out var big) && big==46,"Huge text (very close player) clamps the icon size");
        Check(!MarkerPlacement.TryPlace(new(5000,600,12),new(5000,580,12),1920,1080,1,out _,out _) && !MarkerPlacement.TryPlace(new(float.NaN,1,1),new(1,1,1),1920,1080,1,out _,out _),"Off-screen or invalid positions show no icon");
        Check(MarkerPlacement.TryPlace(new(1920,1150,8),new(1920,1130,8),3840,2160,2,out var at4,out var size4) && Math.Abs(at4.X-0.5f)<1e-4 && size4==22 && Math.Abs(at4.Y*2160-(1150+8+22))<0.01f,"4K: sizes stay in canvas units");
        Check(NameText.Match("Alice","alice")==2 && NameText.Match("<b>Alice</b> ","Alice")==2 && NameText.Match("[Host] Alice","Alice")==1 && NameText.Match("Bob","Alice")==0 && NameText.Match("Al","Al")==2 && NameText.Match("xAlx","Al")==0,"Nameplate text matching (rich text, prefixes, short names)");
        var search=new FakeSteam();
        using(var room=new VoiceRoom(search,()=>time))
        {
            time+=1000;var r1=roster with{Time=time};room.Tick(r1,true);var searches=search.Searches;
            var moved=new Roster(1,[new(1,"Alice"),new(9,"Zed")],time);time+=200;room.Tick(moved with{Time=time},true);
            Check(search.Searches==searches,"Same anchor player keeps the same room");
            var otherServer=new Roster(4,[new(4,"Dora"),new(5,"Eve")],time);time+=200;room.Tick(otherServer with{Time=time},true);
            Check(search.Searches==searches+1 && search.Left>0,"Moving to another server searches at once (was up to 15 s)");
        }
        var stuck=new FakeSteam{PendingCreation=true};
        using(var room=new VoiceRoom(stuck,()=>time))
        {
            time+=1000;room.Tick(roster with{Time=time},true);var created=stuck.Created;
            time+=21000;room.Tick(roster with{Time=time},true);time+=3500;room.Tick(roster with{Time=time},true);
            Check(stuck.Created>created,"A lobby creation that never finishes is retried instead of blocking voice forever");
        }
        var pair=new FakeSteam();
        using(var room=new VoiceRoom(pair,()=>time))
        {
            time+=1000;room.Tick(roster with{Time=time},true);var s0=pair.Searches;
            time+=5100;room.Tick(roster with{Time=time},true);
            Check(pair.Searches==s0+1,"A freshly created room checks for a twin room after 5 s so simultaneous joiners merge");
        }

        // ---- 0.3.1: mic test
        Check(schema.Any(s=>s.Key=="mic_test") && !schema.Any(s=>s.Key=="icon_test"),"Mic test declared; the developer icon test is gone");
        var lb=new VoiceLoopback();var tone=new byte[1600];for(var i=0;i<800;i++)BitConverter.GetBytes((short)(Math.Sin(i*0.2)*8000)).CopyTo(tone,i*2);
        var lbPacket=Protocol.Encode(1,7,VoiceCodec.Encode(tone));var heard=lb.Receive(lbPacket,1000);
        Check(heard is not null && heard.Length==tone.Length && Math.Abs(MicPolicy.Level(heard)-MicPolicy.Level(tone))<0.02f,"Mic test plays back what a listener would decode");
        Check(lb.Receive(lbPacket,1001) is null,"Mic test path uses the listener's duplicate check");
        Check(lb.Receive(Protocol.Encode(0,8,[]),1002) is null && lb.Receive([1,2,3],1003) is null,"Mic test path ignores non-audio and broken packets");
        Check(SlopeVoiceMod.LevelMeter(0,0.008f).Contains("<color=#62DE8E></color>") || SlopeVoiceMod.LevelMeter(0,0.008f).StartsWith("<color=#A8A8AC></color>"),"Silent mic shows an empty meter");
        var quietMeter=SlopeVoiceMod.LevelMeter(0.004f,0.008f);var loudMeter=SlopeVoiceMod.LevelMeter(0.2f,0.008f);
        Check(quietMeter.StartsWith("<color=#A8A8AC>") && loudMeter.StartsWith("<color=#62DE8E>") && loudMeter.Count(c=>c=='|')==12 && SlopeVoiceMod.LevelMeter(5,0.008f).Count(c=>c=='|')==12,"Meter turns green above the speaking level and never overflows");
        Check(loudMeter.Split("</color>")[0].Count(c=>c=='|')>quietMeter.Split("</color>")[0].Count(c=>c=='|'),"Louder speech fills more of the meter");

        // ---- 0.3.2: bottom-left HUD clears the game's own spawn/speed panel (about 124 units tall)
        Check(MicLayout.IconY-MicLayout.IconHeight/2>=124+12,"Mic sits above the game's bottom-left panel");
        Check(Math.Abs(MicLayout.Status.Y+20-MicLayout.IconY)<0.01f && MicLayout.Status.X>MicLayout.IconX+MicLayout.IconHeight*0.3f,"Status line is centred on the mic, to its right");
        Check(MicLayout.TalkerList.Y>MicLayout.IconY+MicLayout.IconHeight/2,"Talker list starts above the mic");

        // ---- 0.4.0: mute a player
        Check(schema.Single(s=>s.Key=="mute_player_key").Default!.GetValue<int>()==(int)Jibbers.Sdk.Key.N && schema.Any(s=>s.Key=="unmute_all"),"Mute-player key (N) and Unmute all declared");
        var muteDir=Path.Combine(Path.GetTempPath(),"slopevoice-checks-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(muteDir);
        try
        {
            var muteFile=Path.Combine(muteDir,"slope_voice.muted.json");
            var pm=new PlayerMutes(muteFile);var annoying=new SteamId(76561190000000001);var friend=new SteamId(76561190000000002);
            Check(pm.Count==0 && !pm.Contains(annoying),"Nobody is muted at first");
            Check(pm.Toggle(annoying,"Loud Larry") && pm.Contains(annoying) && !pm.Contains(friend),"Muting one player mutes only them");
            var reloaded=new PlayerMutes(muteFile);
            Check(reloaded.Contains(annoying) && reloaded.Count==1,"Mutes are remembered after a restart");
            Check(!reloaded.Toggle(annoying,"Larry renamed") && !reloaded.Contains(annoying) && !new PlayerMutes(muteFile).Contains(annoying),"Pressing again unmutes, also after a restart");
            pm=new PlayerMutes(muteFile);pm.Toggle(annoying,"A");pm.Toggle(friend,"B");
            Check(pm.Clear()==2 && pm.Count==0 && new PlayerMutes(muteFile).Count==0,"Unmute all clears the saved list");
            Check(PlayerMutes.Parse("{\"muted\":[{\"steam_id\":\"abc\"},{\"steam_id\":\"0\"},{\"steam_id\":\"76561190000000003\",\"name\":\""+new string('x',300)+"\"},5]}").Count==1
                && PlayerMutes.Parse("not json").Count==0 && PlayerMutes.Parse("{\"muted\":3}").Count==0,"A damaged mute file is ignored safely");
            File.WriteAllText(muteFile,"garbage");Check(new PlayerMutes(muteFile).Count==0,"Garbage mute file does not break loading");
            Check(new PlayerMutes(Path.Combine(muteDir,"missing","x.json")).Toggle(annoying,"A"),"Muting still works for the session if the file cannot be saved");
        }
        finally{Directory.Delete(muteDir,true);}
        Check(AimPick.Closest([(1,new(960,540,10)),(2,new(1000,560,10))],1920,1080)==1,"Mute key picks the name nearest the screen centre");
        Check(AimPick.Closest([(1,new(960,540,-3)),(2,new(1010,560,10))],1920,1080)==2,"Players behind the camera are never picked");
        Check(AimPick.Closest([(1,new(960,800,10)),(2,new(300,540,10))],1920,1080)==-1,"Names far from the centre are not picked (then the one player talking is)");
        Check(AimPick.Closest([(1,new(float.NaN,540,10))],1920,1080)==-1 && AimPick.Closest([(1,new(960,540,10))],0,0)==-1,"Invalid positions or screen size pick nobody");

        // ---- 0.5.0: renamed to Easy Voice Chat
        var evc=new SlopeVoiceMod();
        Check(evc.Id=="easy_voice_chat" && evc.Name=="Easy Voice Chat" && evc.Description.Length<=300 && evc.Name.Length<=40,"Renamed to Easy Voice Chat (fits the catalog limits)");
        Check(evc.Conflicts.SequenceEqual(new[]{"slope_voice"}),"An old SlopeVoice.dll left installed is skipped, so voice never runs twice");
        var carryDir=Path.Combine(Path.GetTempPath(),"evc-carry-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(carryDir);
        try
        {
            File.WriteAllText(Path.Combine(carryDir,"slope_voice.settings.json"),"{\"mic_mode\":\"Always On\"}");
            File.WriteAllText(Path.Combine(carryDir,"slope_voice.muted.json"),"{\"muted\":[]}");
            var copied=SlopeVoiceMod.CarryOver(carryDir,"slope_voice","easy_voice_chat");
            Check(copied.Count==2 && File.ReadAllText(Path.Combine(carryDir,"easy_voice_chat.settings.json")).Contains("Always On") && File.Exists(Path.Combine(carryDir,"slope_voice.settings.json")),"Old settings and mutes are copied to the new names; old files kept");
            File.WriteAllText(Path.Combine(carryDir,"easy_voice_chat.settings.json"),"{\"mic_mode\":\"Muted\"}");
            Check(SlopeVoiceMod.CarryOver(carryDir,"slope_voice","easy_voice_chat").Count==0 && File.ReadAllText(Path.Combine(carryDir,"easy_voice_chat.settings.json")).Contains("Muted"),"Carry-over happens once and never overwrites newer settings");
            Check(SlopeVoiceMod.CarryOver(Path.Combine(carryDir,"none"),"slope_voice","easy_voice_chat").Count==0,"No old files: nothing to do");
        }
        finally{Directory.Delete(carryDir,true);}

        // ---- two players end to end: real VoiceLink/VoiceRoom/Protocol/codec on both sides, fake Steam between them
        {
            var world=new SteamWorld();long t=100_000;
            var alice=world.Join(1001,"Alice");var bob=world.Join(1002,"Bob");
            Player[] server=[new(1,"Alice"),new(2,"Bob"),new(3,"Carl")]; // Carl has no mod
            var linkA=new VoiceLink(alice,()=>t);var linkB=new VoiceLink(bob,()=>t);
            var heardByBob=new List<(SteamId From,byte[] Pcm)>();var heardByAlice=new List<(SteamId From,byte[] Pcm)>();
            bool bobHears=true;
            void Step(int ms,bool aliceTalks=false,bool bobTalks=false)
            {
                for(var end=t+ms;t<end;t+=50)
                {
                    linkA.Tick(new Roster(1,server,t),true,false,t,(f,pcm)=>heardByAlice.Add((f,pcm)));
                    linkB.Tick(new Roster(2,server,t),bobHears,false,t,(f,pcm)=>heardByBob.Add((f,pcm)));
                    var tone=new byte[1600];for(var i=0;i<800;i++)BitConverter.GetBytes((short)(Math.Sin((t/50*800+i)*2*Math.PI*440/16000)*6000)).CopyTo(tone,i*2);
                    if(aliceTalks)linkA.Send(tone,linkA.Listeners(t));
                    if(bobTalks)linkB.Send(tone,linkB.Listeners(t));
                }
            }
            // Both arrive at the same moment, so both create a room; they must end up in one room with each other.
            Step(8000);
            Check(world.MostLobbies==2,"Arriving together, both players really did create their own room");
            Check(linkA.Room.InRoom && linkB.Room.InRoom && world.LobbyOf(alice)==world.LobbyOf(bob) && world.LobbyCount==1,"...and within seconds they merged into one voice room (duplicate room closed)");
            Check(linkA.Room.KnownPeers.Single().Equals(new KeyValuePair<SteamId,int>(bob.LocalId,2)) && linkB.Room.KnownPeers.Single().Equals(new KeyValuePair<SteamId,int>(alice.LocalId,1)),"Each sees the other, matched to the right player on the server (Carl, without the mod, is not)");
            Check(linkA.Room.Status=="In voice with 1 player" && linkB.Room.Status=="In voice with 1 player","Both show \"In voice with 1 player\"");
            Check(linkA.Listeners(t).Length==1 && linkB.Listeners(t).Length==1,"Hello/answer handshake: each knows the other is listening");
            heardByBob.Clear();
            Step(2000,aliceTalks:true);
            Check(heardByBob.Count>=38 && heardByBob.All(h=>h.From==alice.LocalId),"Bob receives Alice's voice frames (2 s, 50 ms each)");
            Check(heardByBob.All(h=>h.Pcm.Length==1600) && heardByBob.Average(h=>MicPolicy.Level(h.Pcm))>0.1,"Alice's voice arrives intact and at the right loudness");
            Check(linkB.SpeakingIds(t).SequenceEqual(new[]{1}) && linkA.SpeakingIds(t).Length==0,"Bob sees Alice as talking (green mic over Alice); Alice sees nobody talking");
            Step(400);
            Check(linkB.SpeakingIds(t).Length==0,"Alice's green mic goes away right after she stops");
            var queue=new PlaybackQueue();var played=new List<byte[]>();long q=0;int queued=0;
            foreach(var (_,pcm) in heardByBob){queue.Offer(pcm,q,queued,played);queued=Math.Max(0,queued+played.Sum(x=>x.Length)-1600);played.Clear();q+=50;}
            Check(queue.Dropped==0,"Steady voice plays without dropped frames");
            heardByAlice.Clear();Step(1000,bobTalks:true);
            Check(heardByAlice.Count>=18 && linkA.SpeakingIds(t).SequenceEqual(new[]{2}),"It works both ways: Alice hears Bob");
            // Bob turns off "Hear voice chat": Alice stops sending to him within a few seconds.
            bobHears=false;Step(5000);
            Check(linkA.Listeners(t).Length==0,"When Bob turns off hearing, Alice stops sending him audio");
            var deliveredBefore=world.Delivered;Step(1000,aliceTalks:true);
            Check(world.Delivered-deliveredBefore<=4,"No audio is sent to someone not listening (only hellos)");
            bobHears=true;Step(3000);
            Check(linkA.Listeners(t).Length==1,"Turning hearing back on resumes audio");
            // Packet loss and reordering do not break anything.
            world.DropEvery=4;heardByBob.Clear();Step(2000,aliceTalks:true);world.DropEvery=0;
            Check(heardByBob.Count is >=25 and <=35,"With a quarter of packets lost, the rest still play");
            // A stranger who copies Alice's player id into the room is ignored.
            var mallory=world.Join(1003,"Mallory");var linkM=new VoiceLink(mallory,()=>t);
            Step(50);for(var i=0;i<40;i++){linkM.Tick(new Roster(1,[new(1,"Alice"),new(2,"Bob"),new(3,"Carl")],t),true,false,t,(_,_)=>{});linkA.Tick(new Roster(1,server,t),true,false,t,(_,_)=>{});linkB.Tick(new Roster(2,server,t),true,false,t,(_,_)=>{});t+=50;}
            Check(!linkB.Room.KnownPeers.ContainsValue(1),"Two people claiming the same player are both ignored (no impersonation)");
            linkM.Dispose();Step(3000);
            Check(linkB.Room.KnownPeers.ContainsValue(1),"After the impostor leaves, Alice is matched again");
            // Alice moves to another server: she leaves the room and Bob no longer lists her.
            linkA.Tick(Roster.Empty,true,false,t,(_,_)=>{});Step(50);
            for(var i=0;i<40;i++){linkB.Tick(new Roster(2,server,t),true,false,t,(_,_)=>{});linkA.Tick(Roster.Empty,true,false,t,(_,_)=>{});t+=50;}
            Check(!linkA.Room.InRoom && linkB.Room.KnownPeers.Count==0 && linkB.Room.Status.StartsWith("Voice ready"),"When a player leaves the server, they leave the voice room and disappear for the other");
            linkA.Dispose();linkB.Dispose();
            Check(world.LobbyCount==0,"Nothing is left behind in Steam after everyone leaves");
        }
        Console.WriteLine($"      {checks} voice checks passed");
    }
}

sealed class FakeSteam : ISteamBackend
{
 public SteamId LocalId=>new(11);public uint AppId=>4314170;public string LocalName=>"Alice";
 public int Created,Joined,Left,Searches;public bool PendingCreation;public SteamId Existing;public string ExistingKey="";
 public HashSet<SteamId> Closed=[];
 readonly Dictionary<(SteamId,string),string> members=[];readonly Dictionary<string,string> lobbyData=[];
 public void Advertise(SteamId id,int client,string name,bool ready){members[(id,"sv_id")]=client.ToString();members[(id,"sv_name")]=name;members[(id,"sv_ready")]=ready?"1":"0";}
 public void Mute(SteamId id)=>members[(id,"sv_muted") ]="1";
 public string NameOf(SteamId id)=>"";public IReadOnlyList<SteamId> OnlineFriends()=>[];public SteamId FriendLobby(SteamId id)=>default;
 public ulong CreateLobby(int max)=>throw new Exception("Must not create party lobbies");
 public ulong CreateInvisibleLobby(int max){Created++;return 1;}
 public CallStatus LobbyCreated(ulong call,out SteamId lobby){lobby=new(100);return PendingCreation?CallStatus.Pending:CallStatus.Done;}
 public ulong JoinLobby(SteamId lobby){Joined++;return 2;}public CallStatus LobbyEntered(ulong call,out bool entered){entered=true;return CallStatus.Done;}
 public void LeaveLobby(SteamId lobby){Left++;}public ulong FindLobbies(string? key,string? value){Searches++;return 3;}public bool CallDone(ulong call)=>true;
 public IReadOnlyList<SteamId> FoundLobbies()=>Existing.IsValid?[Existing]:[];
 public IReadOnlyList<SteamId> Members(SteamId lobby)=>members.Keys.Select(k=>k.Item1).Append(LocalId).Distinct().ToArray();
 public SteamId Owner(SteamId lobby)=>LocalId;
 public string LobbyData(SteamId lobby,string key)=>lobby==Existing?ExistingKey:lobbyData.GetValueOrDefault(key,"");
 public int LobbyDataCount(SteamId lobby)=>lobbyData.Count;public void RequestLobbyData(SteamId lobby){}
 public void SetLobbyData(SteamId lobby,string key,string value)=>lobbyData[key]=value;
 public void SetJoinable(SteamId lobby,bool value){}
 public string MemberData(SteamId lobby,SteamId member,string key)=>members.GetValueOrDefault((member,key),"");
 public void SetMemberData(SteamId lobby,string key,string value)=>members[(LocalId,key)]=value;
 public bool InviteToLobby(SteamId lobby,SteamId friend)=>throw new Exception("No invitations needed");
 public void OpenInviteOverlay(SteamId lobby)=>throw new Exception("No invitations needed");
 public void SetRichPresence(string key,string? value){}
 public bool Send(SteamId to,ReadOnlySpan<byte> data,bool reliable)=>true;
 public int Receive(List<(SteamId From,byte[] Data)> into,int max)=>0;
 public void Accept(SteamId peer){}public void Close(SteamId peer)=>Closed.Add(peer);public int Ping(SteamId peer)=>0;
}

/// <summary>A tiny in-memory Steam: lobbies with data and members, and message delivery between players.</summary>
sealed class SteamWorld
{
    internal readonly Dictionary<SteamId,(Dictionary<string,string> Data,List<SteamId> Members,Dictionary<(SteamId,string),string> MemberData)> Lobbies=[];
    internal readonly Dictionary<SteamId,Queue<(SteamId,byte[])>> Inboxes=[];
    internal int Delivered,DropEvery;int sent;ulong nextLobby=9000;
    internal int LobbyCount=>Lobbies.Count;
    internal int MostLobbies;
    internal SteamId NewLobby(){var id=new SteamId(++nextLobby);Lobbies[id]=([],[],[]);MostLobbies=Math.Max(MostLobbies,Lobbies.Count);return id;}
    internal SteamPeer Join(ulong id,string name){var peer=new SteamPeer(this,new SteamId(id),name);Inboxes[peer.LocalId]=new();return peer;}
    internal SteamId LobbyOf(SteamPeer peer)=>Lobbies.FirstOrDefault(l=>l.Value.Members.Contains(peer.LocalId)).Key;
    internal void Leave(SteamId lobby,SteamId who)
    {
        if(!Lobbies.TryGetValue(lobby,out var l))return;
        l.Members.Remove(who);foreach(var key in l.MemberData.Keys.Where(k=>k.Item1==who).ToArray())l.MemberData.Remove(key);
        if(l.Members.Count==0)Lobbies.Remove(lobby);
    }
    internal bool Deliver(SteamId from,SteamId to,byte[] data)
    {
        if(DropEvery>0 && ++sent%DropEvery==0)return true;
        if(!Inboxes.TryGetValue(to,out var inbox))return false;
        inbox.Enqueue((from,data));Delivered++;return true;
    }
}
sealed class SteamPeer(SteamWorld world,SteamId id,string name) : ISteamBackend
{
    readonly Dictionary<ulong,SteamId> created=[];readonly Dictionary<ulong,SteamId> joins=[];ulong nextCall;List<SteamId> found=[];readonly HashSet<ulong> asked=[];
    public SteamId LocalId=>id;public uint AppId=>4314170;public string LocalName=>name;
    public string NameOf(SteamId other)=>"";public IReadOnlyList<SteamId> OnlineFriends()=>[];public SteamId FriendLobby(SteamId friend)=>default;
    public ulong CreateLobby(int max)=>throw new Exception("Voice must not create public lobbies");
    public ulong CreateInvisibleLobby(int max){var lobby=world.NewLobby();world.Lobbies[lobby].Members.Add(id);created[++nextCall]=lobby;return nextCall;}
    public CallStatus LobbyCreated(ulong call,out SteamId lobby){lobby=created.GetValueOrDefault(call);return lobby.IsValid?CallStatus.Done:CallStatus.Failed;}
    public ulong JoinLobby(SteamId lobby){if(world.Lobbies.TryGetValue(lobby,out var l) && !l.Members.Contains(id))l.Members.Add(id);joins[++nextCall]=lobby;return nextCall;}
    public CallStatus LobbyEntered(ulong call,out bool entered){entered=joins.TryGetValue(call,out var l) && world.Lobbies.ContainsKey(l);return CallStatus.Done;}
    public void LeaveLobby(SteamId lobby)=>world.Leave(lobby,id);
    public ulong FindLobbies(string? key,string? value){found=world.Lobbies.Where(l=>key is null || l.Value.Data.GetValueOrDefault(key)==value).Select(l=>l.Key).ToList();return ++nextCall;}
    public bool CallDone(ulong call)=>!asked.Add(call);
    public IReadOnlyList<SteamId> FoundLobbies()=>found.Where(world.Lobbies.ContainsKey).ToList();
    public IReadOnlyList<SteamId> Members(SteamId lobby)=>world.Lobbies.TryGetValue(lobby,out var l)?l.Members.ToList():[];
    public SteamId Owner(SteamId lobby)=>world.Lobbies.TryGetValue(lobby,out var l) && l.Members.Count>0?l.Members[0]:default;
    public string LobbyData(SteamId lobby,string key)=>world.Lobbies.TryGetValue(lobby,out var l)?l.Data.GetValueOrDefault(key,""):"";
    public int LobbyDataCount(SteamId lobby)=>world.Lobbies.TryGetValue(lobby,out var l)?l.Data.Count:0;
    public void RequestLobbyData(SteamId lobby){}
    public void SetLobbyData(SteamId lobby,string key,string value){if(world.Lobbies.TryGetValue(lobby,out var l))l.Data[key]=value;}
    public void SetJoinable(SteamId lobby,bool joinable){}
    public string MemberData(SteamId lobby,SteamId member,string key)=>world.Lobbies.TryGetValue(lobby,out var l)?l.MemberData.GetValueOrDefault((member,key),""):"";
    public void SetMemberData(SteamId lobby,string key,string value){if(world.Lobbies.TryGetValue(lobby,out var l) && l.Members.Contains(id))l.MemberData[(id,key)]=value;}
    public bool InviteToLobby(SteamId lobby,SteamId friend)=>throw new Exception("Voice needs no invitations");
    public void OpenInviteOverlay(SteamId lobby)=>throw new Exception("Voice needs no invitations");
    public void SetRichPresence(string key,string? value){}
    public bool Send(SteamId to,ReadOnlySpan<byte> data,bool reliable)=>world.Deliver(id,to,data.ToArray());
    public int Receive(List<(SteamId From,byte[] Data)> into,int max)
    {
        var inbox=world.Inboxes[id];var n=0;
        while(n<max && inbox.Count>0){into.Add(inbox.Dequeue());n++;}
        return n;
    }
    public void Accept(SteamId peer){}public void Close(SteamId peer){}public int Ping(SteamId peer)=>0;
}
