// Run against a compiled HagoromoChan.Tests.dll and optional .g.resources.
// The same extractor is applied independently to the fixed baseline and
// candidate; the two JSON outputs must be exactly identical for motion data.
using System.Reflection;
using System.Collections;
using System.Resources;
using System.Security.Cryptography;
using System.Text.Json;

var dll=Path.GetFullPath(args[0]);var folder=Path.GetDirectoryName(dll)!;
var contracts=Assembly.LoadFrom(Path.Combine(folder,"HagoromoChan.Contracts.dll"));
Assembly.LoadFrom(Path.Combine(folder,"HagoromoChan.Relay.dll"));
var asm=Assembly.LoadFrom(dll);
var state=asm.GetType("HagoromoChan.Desktop.CharacterReactionState",true)!;
var catalog=(IDictionary)state.GetField("PreviewMotions",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
object? P(object o,string name)=>o.GetType().GetProperty(name)!.GetValue(o);
object? Call(object o,string name,params object?[] a)=>o.GetType().GetMethod(name)!.Invoke(o,a);
var results=new Dictionary<string,object>();
foreach(var key in new[]{"wave","jump"})
{
    var preview=catalog[key]!;var timeline=P(preview,"Timeline")!;var duration=(int)P(preview,"DurationMs")!;
    var samples=Enumerable.Range(0,duration+1).Select(ms=>new{ms,cell=Call(timeline,"Cell",(long)ms),yield=Call(timeline,"CanYieldAt",(long)ms),rest=Call(timeline,"ShowsResting",(long)ms),progress=Call(timeline,"Progress",(long)ms)}).ToArray();
    var events=new Dictionary<string,object>();
    foreach(bool custom in new[]{false,true})
    {
        var ctor=state.GetConstructors().Single();var values=ctor.GetParameters().Select(p=>p.Name=="customArtwork"?(object)custom:p.Name=="nextRandom"?(Func<int,int,int>)((l,h)=>l):p.DefaultValue).ToArray();
        var live=ctor.Invoke(values);
        if(key=="wave")Call(live,"ConversationChanged",false,true,0L,true,false,0d);
        else
        {
            var msgType=contracts.GetType("HagoromoChan.Contracts.ChatMessage",true)!;
            var row=Activator.CreateInstance(msgType,1L,"fixture","assistant","fixture",null,DateTimeOffset.UnixEpoch)!;
            var rows=Array.CreateInstance(msgType,1);rows.SetValue(row,0);
            Call(live,"Receive",rows,0L);
        }
        var frames=new List<object>();
        for(long ms=0;ms<=duration;++ms)
        {
            var f=Call(live,"Sample",ms,false,true)!;
            frames.Add(new{ms,pose=P(f,"Pose")!.ToString(),elapsed=P(f,"ElapsedMs"),duration=P(f,"DurationMs"),artwork=P(f,"Artwork"),cell=P(f,"ArtworkCell"),progress=P(f,"ArtworkProgress"),sampling=P(f,"SamplingIntervalMs")});
        }
        events[custom?"custom":"standard"]=frames;
    }
    results[key]=new{artwork=P(preview,"Artwork"),duration,samples,events};
}
if(args.Length>1)
{
    using var r=new ResourceReader(args[1]);var entries=r.GetEnumerator();var selected=new List<string>();
    while(entries.MoveNext())if(entries.Key is string key&&(key.Contains("wave",StringComparison.OrdinalIgnoreCase)||key.Contains("jump",StringComparison.OrdinalIgnoreCase)||key.Equals("assets/mascotreactions.png",StringComparison.OrdinalIgnoreCase)))selected.Add(key);
    var resources=new Dictionary<string,string>();
    foreach(var key in selected.Order(StringComparer.Ordinal)){r.GetResourceData(key,out var type,out var data);resources[key]=type+":"+Convert.ToHexString(SHA256.HashData(data));}
    results["resources"]=resources;
}
Console.WriteLine(JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
