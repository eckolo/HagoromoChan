using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Resources;
using System.Buffers.Binary;
using System.Globalization;

// The observer is deliberately read-only and invokes the actual production
// types compiled into the existing Core regression assembly. Expected.cs is
// hand-maintained. Witness hashes are observations for migration comparisons,
// never substituted for independent expected values.
if (args.Length != 3) throw new ArgumentException("Core DLL, compiled WPF .g.resources, native Assets folder");
var lib=Path.GetFullPath(args[0]);
foreach(var dep in new[]{"HagoromoChan.Contracts.dll","HagoromoChan.Relay.dll"})
    Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(lib)!,dep));
var assembly=Assembly.LoadFrom(lib);
var state=assembly.GetType("HagoromoChan.Desktop.CharacterReactionState",true)!;
var local=assembly.GetType("HagoromoChan.Desktop.LocalMotionCells",true)!;
var previewSpec=assembly.GetType("HagoromoChan.Desktop.MotionPreviewSpec",true)!;
const BindingFlags fields=BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public;
var activationType=assembly.GetType("HagoromoChan.Desktop.MotionActivationCatalog",false);
var actual=(IDictionary)(activationType?.GetProperty("Canonical",fields)?.GetValue(null) ?? state.GetField("Motions",fields)!.GetValue(null)!);
var previews=(IDictionary)state.GetField("PreviewMotions",fields)!.GetValue(null)!;
var report=new SortedDictionary<string,object>();
int samples=0, assertions=0;
void Check(bool ok,string msg)
{ assertions++; if(!ok)throw new InvalidOperationException(msg); }
object? P(object o,string n)=>o.GetType().GetProperty(n)!.GetValue(o);
object? Call(object o,string n,params object?[] a)=>o.GetType().GetMethod(n)!.Invoke(o,a);
void Eq(object? a,object? b,string path)=>Check(Equals(a,b),$"{path}: actual={a} expected={b}");
void Near(double a,double b,string path)=>Check(Math.Abs(a-b)<1e-12,$"{path}: actual={a} expected={b}");
void Keys(IEnumerable actualKeys,IEnumerable<string> expectedKeys,string tag)
{
    var a=actualKeys.Cast<object>().Select(x=>x.ToString()!).ToArray();var e=expectedKeys.ToArray();
    Check(a.Length==e.Length && a.Distinct().Count()==a.Length && e.Distinct().Count()==e.Length && a.ToHashSet().SetEquals(e),tag+" inventory");
}
(object Part,long Position) Find(Expected.Timeline t,long elapsed)
{
    var bounded=Math.Max(0,elapsed);
    var at=t.Repeat?bounded%t.Duration:Math.Min(bounded,t.Duration-1);
    foreach(var p in t.Parts){if(at<p.Ms)return(p,at);at-=p.Ms;}
    throw new Exception("bad independent timeline");
}
bool YieldAt(Expected.Timeline t,long ms)=>!t.Repeat && ms>=t.Duration || ((Expected.Part)Find(t,ms).Part).Yield;
string TestTimeline(object t,Expected.Timeline expected,string tag)
{
    Eq(P(t,"Duration"),expected.Duration,tag+" duration");
    var methods=new[]{"Cell","ShowsResting","CanYieldAt","Progress","PhaseTime"}.ToDictionary(n=>n,n=>t.GetType().GetMethod(n)!);
    object V(string n,long at)=>methods[n].Invoke(t,new object[]{at})!;
    var witness=new StringBuilder();
    long last=expected.Repeat?expected.Duration*2L+1:expected.Duration+1L;
    for(long at=0;at<=last;at++)
    {
        var (p0,pos)=Find(expected,at);var p=(Expected.Part)p0;
        int cell=!expected.Repeat&&at>=expected.Duration?-1:p.Cell;
        double progress=!expected.Repeat&&at>=expected.Duration?expected.Parts[^1].To:p.From+(p.To-p.From)*pos/p.Ms;
        Eq(V("Cell",at),cell,tag+" cell "+at);Eq(V("ShowsResting",at),p.Rest,tag+" resting "+at);
        Eq(V("CanYieldAt",at),YieldAt(expected,at),tag+" yield "+at);
        Near((double)V("Progress",at),progress,tag+" progress "+at);
        Eq(V("PhaseTime",at),expected.Repeat?at%expected.Duration:Math.Min(at,expected.Duration),tag+" time "+at);
        witness.Append(at).Append('|').Append(V("Cell",at)).Append('|').Append(V("ShowsResting",at)).Append('|')
            .Append(V("CanYieldAt",at)).Append('|').Append(((double)V("Progress",at)).ToString("R",CultureInfo.InvariantCulture))
            .Append('|').Append(V("PhaseTime",at)).Append('\n');
        samples++;
    }
    // Independently compute by walking actual integer times, not by using
    // the production phase-seeking algorithm; crossing and next loop.
    var edges=new List<long>{0};
    foreach(var p in expected.Parts)edges.Add(edges[^1]+p.Ms);
    if(expected.Repeat)edges.AddRange(edges.Skip(1).ToArray().Select(x=>x+expected.Duration));
    foreach(var edge in edges)
    foreach(var from in new[]{Math.Max(0,edge-101),Math.Max(0,edge-1),edge,edge+1})
    foreach(var to in new[]{edge-1,edge,edge+1,edge+101})
    {
        bool result=false;
        for(long ms=from;ms<=to;ms++)if(YieldAt(expected,ms)){result=true;break;}
        Eq(Call(t,"CanYieldBetween",from,to),result,tag+" crossed yield "+from+"/"+to);
    }
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(witness.ToString())));
}
Keys(actual.Keys,Expected.Definitions.Keys,"pose");
Keys(Enum.GetNames(assembly.GetType("HagoromoChan.Desktop.ReactionPose",true)!),Expected.Definitions.Keys,"enum");
Keys(previews.Keys,Expected.Previews.Keys,"preview");
var observedDefs=new Dictionary<string,object>();
foreach(DictionaryEntry item in actual)
{
    var pose=item.Key.ToString()!;var d=item.Value!;var e=Expected.Definitions[pose];
    Eq(P(d,"Artwork"),e.Art,pose+" art");Eq(P(d,"LeftArtwork"),e.Left,pose+" left");
    Eq(P(d,"Aim")!.ToString(),e.Aim,pose+" aim");Eq(P(d,"Visible"),e.Visible,pose+" visible");
    Eq(P(d,"Coalesce"),e.Coalesce,pose+" coalesce");Eq(P(d,"WhileMenuOpen"),e.Menu,pose+" menu");
    Eq(P(d,"ShutdownPlaybackLimitMs"),e.Shutdown,pose+" shutdown");Eq(P(d,"RestingOnStandard"),e.StandardRest,pose+" standard rest");
    Eq(P(d,"PreferredIntervalMs"),activationType is not null || d.GetType().GetProperty("InlinePreferredIntervalMs") is not null ? e.StandardCadence??e.Interval : e.Interval,pose+" interval");Eq(P(d,"DirectArtwork"),e.Direct,pose+" direct");
    Eq(P(d,"UnreadLookFrom"),e.UnreadFrom,pose+" unread marker");Eq(P(d,"PreviewAlias")?.ToString(),e.Alias,pose+" alias");
    var standard=P(d,"Timeline")!;var customData=P(d,"CustomData");var legacy=d.GetType().GetProperty("ProjectedCustomTimeline")?.GetValue(d) ?? (customData is not null?P(customData,"Timeline"):d.GetType().GetProperty("CustomTimeline")?.GetValue(d));
    Eq(P(d,"RestAfterMs"),e.RestAfter,pose+" trailing rest");
    Eq(Call(d,"SamplingInterval",false),e.StandardCadence??e.Interval,pose+" standard cadence");
    Eq(Call(d,"SamplingInterval",true),e.CustomCadence??e.Interval,pose+" custom cadence");
    var projection=d.GetType().GetProperty("ProjectedTimeline")?.GetValue(d);
    var migratedBackground=d.GetType().GetProperty("TriggerId")?.GetValue(d) is not null;
    var expectedCustomId=pose switch
    {
        "ConversationOpen" when projection is not null=>"CustomCuriosity",
        "Idle" when migratedBackground=>"CustomIdle",
        "Thinking" when migratedBackground=>"CustomThinking",
        "Unread" when migratedBackground=>"CustomUnread",
        _=>e.CustomId
    };
    Eq(P(d,"CustomDataId")?.ToString(),expectedCustomId,pose+" custom ID");
    Eq(legacy is null,e.Custom is null,pose+" custom override");
    var stdHash=TestTimeline(standard,e.Standard,pose+"/standard");
    var custHash=TestTimeline(legacy??standard,e.Custom??e.Standard,pose+"/custom");
    observedDefs[pose]=new { artwork=e.Art, standard=e.Standard.Duration, custom=(e.Custom??e.Standard).Duration, stdHash,custHash };
}
object GetDefinition(string pose)=>actual[actual.Keys.Cast<object>().Single(x=>x.ToString()==pose)]!;
Check(ReferenceEquals(P(GetDefinition("Farewell"),"Timeline"),P(GetDefinition("Shutdown"),"Timeline")),"farewell/shutdown share exact reference");
Check(!ReferenceEquals(P(GetDefinition("Wave"),"Timeline"),P(GetDefinition("Farewell"),"Timeline")),"different wave and farewell");
report["definitionWitnesses"]=observedDefs;
var observedPreviews=new Dictionary<string,object>();
foreach(DictionaryEntry entry in previews)
{
    var key=(string)entry.Key;var p=entry.Value!;var e=Expected.Previews[key];
    Eq(P(p,"Artwork"),e.Art,key+" art");Eq(P(p,"StartMs"),e.Start,key+" offset");Eq(P(p,"DurationMs"),e.Length,key+" length");
    Eq(P(p,"GazeX"),e.X,key+" x");Eq(P(p,"GazeY"),e.Y,key+" y");
    if(key=="work-transitions")TestTimeline(P(p,"Timeline")!,Expected.Transitions,key+" inspection-only timeline");
    else Check(ReferenceEquals(P(p,"Timeline"),P(GetDefinition(e.Pose),"Timeline")),key+" same source");
    for(long t=-1;t<=e.Length+1L;t++)Eq(Call(p,"TimelineTime",t),(long)e.Start+Math.Clamp(t,0,e.Length-1L),key+" time");
    object?[] parse=[new[]{"--preview-motion",key},null];
    Eq(previewSpec.GetMethod("TryParse")!.Invoke(null,parse),true,key+" actual parser");
    var spec=parse[1]!; Eq(P(spec,"BeforeMs"),1000,key+" before");Eq(P(spec,"AfterMs"),1000,key+" after");
    Eq(P(spec,"DurationMs"),2000+e.Length,key+" total");
    foreach(long t in new[]{999L,1000L,e.Length+999L,e.Length+1000L})
        Eq(Call(spec,"ShowingMotion",t),t>=1000 && t<1000+e.Length,key+" padding");
    observedPreviews[key]=new { e.Pose,e.Art,e.Start,e.Length,e.X,e.Y };
}
report["previewWitnesses"]=observedPreviews;
var localKeys=(IEnumerable)local.GetProperty("Keys")!.GetValue(null)!;
Keys(localKeys,Expected.Atlases.Keys,"local keys");
var aliases=(IDictionary)local.GetProperty("LegacyPackKeys")!.GetValue(null)!;
Keys(aliases.Keys,Expected.Aliases.Keys,"legacy aliases");
foreach(var (k,v) in Expected.Aliases)Eq(aliases[k],v,k+" local alias");
foreach(var (k,n) in Expected.Atlases)Eq(local.GetMethod("CountFor")!.Invoke(null,new[]{k}),n,k+" cells");
Eq(local.GetMethod("StandardKeyFor")!.Invoke(null,new[]{"conversation-close"}),"startup-bow","common standard bow");
Keys((IEnumerable)local.GetProperty("StandardKeys")!.GetValue(null)!,Expected.Atlases.Keys.Where(k=>k!="conversation-close"),"physical local keys");
foreach(var (x,v) in new[]{("Width",288),("Height",368),("FootX",144),("FootY",360),("Count",3)})
    Eq(local.GetField(x,fields)!.GetRawConstantValue(),v,"geometry "+x);
var resources=new SortedDictionary<string,string>();
var physical=Expected.Atlases.Where(k=>k.Key!="conversation-close").ToDictionary(k=>"localactions/"+k.Key+".png",k=>k.Value);
foreach(var (key,count) in Expected.ReaderAtlases)physical.Add("workactivity/"+key+".png",count);
using(var rr=new ResourceReader(args[1]))
{
    var it=rr.GetEnumerator();
    while(it.MoveNext())
    {
        var name=(string)it.Key;const string prefix="assets/";
        if(!name.StartsWith(prefix)||!name.EndsWith(".png"))continue;
        var key=name[prefix.Length..];
        if(!key.StartsWith("localactions/")&&!key.StartsWith("workactivity/")&&key!="mascothalfblink.png"&&key!="mascotreactions.png")continue;
        Check(physical.ContainsKey(key)||key=="mascothalfblink.png"||key=="mascotreactions.png","unexpected embedded atlas "+key);
        using var ms=new MemoryStream();((Stream)it.Value!).CopyTo(ms);var bytes=ms.ToArray();
        var native=key.StartsWith("localactions/")?Path.Combine(args[2],"LocalActions",key.Split('/')[1]):
            key.StartsWith("workactivity/")?Path.Combine(args[2],"WorkActivity",key.Split('/')[1]):
            Path.Combine(args[2],key=="mascothalfblink.png"?"MascotHalfBlink.png":"MascotReactions.png");
        Check(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(native)),"embedded byte mismatch "+key);
        var w=physical.TryGetValue(key,out var n)?288*n:key=="mascothalfblink.png"?288:864;
        var h=key=="mascotreactions.png"?1104:368;
        Eq(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16,4)),w,key+" width");
        Eq(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20,4)),h,key+" height");
        resources.Add(key,Convert.ToHexString(SHA256.HashData(bytes)));
    }
}
Keys(resources.Keys,physical.Keys.Append("mascothalfblink.png").Append("mascotreactions.png"),"embedded");report["resources"]=resources;
// Additional final-catalog resource evidence, separate from the frozen
// acceptance witness. The 24 physical motion files must all be present,
// match the independent known names, and decode to the exact native bytes.
if(activationType is not null)
{
    var paths=new[]{"MascotReactions.png","MascotHalfBlink.png","MascotThinkingBody.png","MascotThinkingHead.png",
        "MascotThinkingEyes.png","MascotThinkingHand.png","MascotFarewellBody.png","MascotFarewellHand.png",
        "MascotUnread.png","MascotUnreadEyes.png"}
        .Concat(Expected.Atlases.Keys.Where(k=>k!="conversation-close").Select(k=>"LocalActions/"+k+".png"))
        .Concat(Expected.ReaderAtlases.Keys.Select(k=>"WorkActivity/"+k+".png")).ToArray();
    var assetType=assembly.GetType("HagoromoChan.Desktop.MotionAssets",true)!;
    var declared=((IEnumerable<string>)assetType.GetProperty("PhysicalFiles",fields)!.GetValue(null)!).ToHashSet(StringComparer.Ordinal);
    if(!declared.SetEquals(paths))throw new InvalidOperationException("Physical motion catalog keys do not resolve.");
    using var readerResources=new ResourceReader(args[1]);
    var index=readerResources.GetEnumerator();
    var expectedPaths=paths.ToDictionary(p=>"assets/"+p.ToLowerInvariant(),StringComparer.Ordinal);
    var seen=new HashSet<string>(StringComparer.Ordinal);
    while(index.MoveNext())
    {
        var key=(string)index.Key;
        if(!expectedPaths.TryGetValue(key,out var file))continue;
        using var ms=new MemoryStream();((Stream)index.Value!).CopyTo(ms);
        if(!ms.ToArray().AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(args[2],file)))||!seen.Add(key))
            throw new InvalidOperationException("Physical resource byte mismatch: "+key);
    }
    if(seen.Count!=paths.Length)throw new InvalidOperationException("Physical motion resource missing.");
    Console.Error.WriteLine($"Final motion physical resource verification: {seen.Count}/{paths.Length} exact.");
}
var reader=assembly.GetType("HagoromoChan.Desktop.WorkActivityCells",true)!;
var readerCell=reader.GetNestedType("Cell",BindingFlags.Public|BindingFlags.NonPublic)!;
var cells=Enum.GetValues(readerCell);Eq(cells.Length,32,"Reader cells");
for(int i=0;i<32;i++)
{
    var c=cells.GetValue(i)!;
    Eq(reader.GetMethod("Duration")!.Invoke(null,new[]{c}),Expected.ReaderExposure[i],"Reader exposure "+i);
    Eq(reader.GetMethod("CanYield")!.Invoke(null,new[]{c}),Expected.ReaderYield.Contains(i),"Reader yield "+i);
}
object New(bool custom=false,int slot=0,Func<string,bool>? available=null)=>Activator.CreateInstance(state,
    [custom,(Func<int,int,int>)((min,max)=>min==0?Math.Min(slot,max-1):min),available])!;
var runtimeObservations=new StringBuilder();
object Sample(object s,long ms)
{
    var f=Call(s,"Sample",ms)!;
    runtimeObservations.Append(ms).Append('|');
    foreach(var name in new[]{"Pose","ElapsedMs","DurationMs","GazeX","GazeY","AllowsGaze","ArtworkProgress",
        "DirectGaze","Artwork","LooksAtUnread","ArtworkCell","PreferredIntervalMs","SamplingIntervalMs"})
        runtimeObservations.Append(Convert.ToString(P(f,name),CultureInfo.InvariantCulture)).Append('|');
    runtimeObservations.Append('\n');
    return f;
}
void At(object s,long ms,string pose,string? art=null,int? cell=null,int? duration=null,int? interval=null)
{
    var f=Sample(s,ms);
    Eq(P(f,"Pose")!.ToString(),pose,"runtime pose "+pose+" "+ms);
    if(art!=null)Eq(P(f,"Artwork"),art,pose+" artwork "+ms);
    if(cell.HasValue)Eq(P(f,"ArtworkCell"),cell.Value,pose+" cell "+ms);
    if(duration.HasValue)Eq(P(f,"DurationMs"),duration.Value,pose+" duration "+ms);
    if(interval.HasValue)Eq(P(f,"SamplingIntervalMs"),interval.Value,pose+" cadence "+ms);
}
void Conversation(object s,bool was,bool visible,long now,bool mascot,double offset=0,bool wave=true)=>
    Call(s,"ConversationChanged",was,visible,now,wave,mascot,offset);
void Arrival(object s,long now)
{
    var type=Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(lib)!,"HagoromoChan.Contracts.dll"))
        .GetType("HagoromoChan.Contracts.ChatMessage",true)!;
    var rows=Array.CreateInstance(type,1);
    rows.SetValue(Activator.CreateInstance(type,[1L,"fixture-1","assistant","fixture",null,DateTimeOffset.UnixEpoch]),0);
    Call(s,"Receive",rows,now);
}
var entries=new (string Pose,string Art,Action<object> Start)[]
{
    ("Wave","waving",s=>Conversation(s,false,true,0,false)),
    ("Farewell","farewell",s=>Conversation(s,true,false,0,false)),
    ("Review","review",s=>Call(s,"SendAccepted","fixture-request",0L)),
    ("Failed","failed",s=>Call(s,"Fail",0L)),
    ("Jump","jumping",s=>Arrival(s,0)),
    ("Shutdown","farewell",s=>Call(s,"BeginShutdown",0L,true)),
    ("StartupBow","startup-bow",s=>Call(s,"ObserveStartup",true,true,0L)),
    ("MenuPeek","head-tilt-right",s=>Call(s,"ObserveMenu",true,-20d,0L)),
    ("MenuPeek","head-tilt-left",s=>Call(s,"ObserveMenu",true,20d,0L)),
    ("ConversationOpen","peek-right",s=>Conversation(s,false,true,0,true,20)),
    ("ConversationOpen","peek-left",s=>Conversation(s,false,true,0,true,-20)),
    ("ConversationClose","conversation-close",s=>Conversation(s,true,false,0,true))
};
int entryFrames=0;
foreach(bool custom in new[]{false,true})
foreach(var e in entries)
{
    var s=New(custom);e.Start(s);var def=Expected.Definitions[e.Pose];
    var tl=custom?def.Custom??def.Standard:def.Standard;
    if(def.RestAfter>0)tl=new(false,[..tl.Parts,Expected.Rest(def.RestAfter)]);
    var art=custom?def.CustomArt??e.Art:e.Pose=="ConversationClose"?"startup-bow":e.Art;
    var cadence=(custom?def.CustomCadence:def.StandardCadence)??def.Interval??50;
    for(long ms=0;ms<tl.Duration;ms++)
    {
        var part=(Expected.Part)Find(tl,ms).Part;
        At(s,ms,part.Rest?"Still":e.Pose,part.Rest?"frozen":art,part.Rest?-1:part.Cell,tl.Duration,cadence);
        entryFrames++;
    }
}
foreach(bool custom in new[]{false,true})
{
    var idle=New(custom);At(idle,0,"Idle",custom?"idle":"frozen",-1,custom?1000:1000,100);
    var quiet=New(custom);Call(quiet,"SetEnabled",false,0L);At(quiet,0,"Still","frozen",-1,1000,50);
    var un=New(custom);Call(un,"SetUnread",true,0L);
    At(un,0,"Unread","unread",-1,7000,100);
    // Custom progress differs but all original boundaries must stay intact.
    Eq(P(Sample(un,5999),"LooksAtUnread"),false,"unread before glance");
    Eq(P(Sample(un,6999),"LooksAtUnread"),true,"unread during glance");
    Eq(P(Sample(un,7000),"LooksAtUnread"),false,"unread next cycle");
    var think=New(custom);Call(think,"SendAccepted","fixture-2",0L);At(think,799,"Review","review");
    At(think,800,"Thinking","thinking",-1,6000,100);At(think,6800,"Thinking","thinking");
    var look=New(custom);Call(look,"ObserveCursor",(ValueTuple<double,double>?)(1d,0d));
    At(look,0,"Look","look",-1,181,100);Near((double)P(Sample(look,179),"GazeX")!,179d/180,"gaze intro");
    Near((double)P(Sample(look,180),"GazeX")!,1,"gaze settled");
    Call(look,"ObserveCursor",(ValueTuple<double,double>?)(0d,1d));
    Near((double)P(Sample(look,181),"GazeY")!,1,"retarget without restarting");
    var close=New(custom);Conversation(close,false,true,0,true);Conversation(close,true,false,300,true);
    if(custom){At(close,634,"ConversationOpen","peek-right",2);At(close,635,"ConversationClose","conversation-close",0);}
    else{At(close,399,"ConversationOpen","peek-right",2);At(close,400,"ConversationClose","startup-bow",0);}
}
foreach(var (slot,pose,art) in new[]{
    (0,"EyeBlink","eye-blink"),(2,"EyeBlinkDouble","eye-blink"),
    (3,"EyeGlance","idle-glance-left"),(4,"EyeGlance","idle-glance-right"),(5,"Breeze","idle-breeze")})
{
    var s=New(slot:slot);Call(s,"ObserveStartup",true,true,0L);
    At(s,1020,"Idle","frozen");At(s,6019,"Idle","frozen");At(s,6020,pose,art,0);
}
var unread=New(slot:0);Call(unread,"ObserveStartup",true,true,0L);Call(unread,"SetUnread",true,1020L);
At(unread,6019,"Unread","unread");At(unread,6020,"EyeBlink","unread-blink",0);
var noDraw=New(slot:6);Call(noDraw,"ObserveStartup",true,true,0L);At(noDraw,1020,"Idle","frozen");At(noDraw,6020,"Idle","frozen");
var unavailable=New(slot:0,available:_=>false);Call(unavailable,"ObserveStartup",true,true,0L);At(unavailable,1020,"Idle","frozen");At(unavailable,6020,"Idle","frozen");
// Explicit non-mascot suppressed open, ordinary queued priority & hold,
// M124 reopen, motion off, bounded shutdown. Synthetic values only.
var suppressed=New();Conversation(suppressed,false,true,0,false,wave:false);At(suppressed,0,"Idle","frozen");
var protectedWave=New();Conversation(protectedWave,false,true,0,false);
Call(protectedWave,"Suspend",true,200L,false);At(protectedWave,250,"Wave","waving");
Call(protectedWave,"Suspend",false,300L,false);At(protectedWave,699,"Wave","waving");At(protectedWave,700,"Idle","frozen");
var reopen=New();Conversation(reopen,false,true,0,true);Conversation(reopen,true,false,300,true);Conversation(reopen,false,true,350,true);
At(reopen,399,"ConversationOpen","peek-right",2);At(reopen,400,"ConversationOpen","peek-right",1);
var stopped=New();Call(stopped,"Fail",0L);Call(stopped,"BeginShutdown",1L,true);
At(stopped,800,"Shutdown","farewell");At(stopped,1601,"Still","frozen");Eq(P(stopped,"ShutdownReady"),true,"bounded shutdown");
// Actual Reader entrance and storage; the evidence source itself is
// covered by the unchanged full Core ReaderWorkActivityChecks.
var observedReader=New(available:_=>true);Call(observedReader,"ObserveStartup",true,true,0L);
At(observedReader,1020,"Idle","frozen");
void ObserveReader(long now,string? id="fixture")=>Call(observedReader,"ObserveReaderActivity",id,id is null?0L:now+1000,now,false);
ObserveReader(1100);Check(P(Sample(observedReader,1100),"Pose")!.ToString()!="WorkActivity","first Reader observation");
ObserveReader(1600);Check(P(Sample(observedReader,1600),"Pose")!.ToString()!="WorkActivity","short Reader observation");
ObserveReader(2100);At(observedReader,2100,"WorkActivity","work-activity",1,105,30);
for(long t=2130;t<9500;t+=30)
{
    ObserveReader(t);var f=Sample(observedReader,t);Eq(P(f,"Pose")!.ToString(),"WorkActivity","live Reader");
    int cell=(int)P(f,"ArtworkCell")!;Check(cell<19||cell is 28 or 29 or 30,"Reader must not infer creation or spell");
}
ObserveReader(9500,null);for(long t=9500;t<13000;t+=30)Sample(observedReader,t);
Check(P(Sample(observedReader,13000),"Pose")!.ToString()!="WorkActivity","Reader storage finishes");
// Counts explicitly label what was sampled; native Windows rendering and
// real pack file loading are deliberately not claimed by this Core observer.
report["runtimeWitness"]=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(runtimeObservations.ToString())));
report["coverage"]=new { poseDefinitions=actual.Count,previewBindings=previews.Count,embeddedAtlases=resources.Count,
    timelineSamples=samples,finiteEntryFrames=entryFrames,assertions };
Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
