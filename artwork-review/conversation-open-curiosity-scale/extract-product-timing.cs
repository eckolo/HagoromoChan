using System.Reflection;
using System.Collections;
using System.Text.Json;
var lib=Path.GetFullPath(args[0]);
foreach(var dep in new[]{"HagoromoChan.Contracts.dll","HagoromoChan.Relay.dll"})Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(lib)!,dep));
var assembly=Assembly.LoadFrom(lib);
var state=assembly.GetType("HagoromoChan.Desktop.CharacterReactionState",true)!;
var catalog=(IDictionary)state.GetField("PreviewMotions",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
var outputs=new Dictionary<string,object>();
foreach(var key in new[]{"peek-left","peek-right"})
{
    var motion=catalog[key]!;
    var tl=motion.GetType().GetProperty("Timeline")!.GetValue(motion)!;
    var duration=(int)tl.GetType().GetProperty("Duration")!.GetValue(tl)!;
    var preview=(int)motion.GetType().GetProperty("DurationMs")!.GetValue(motion)!;
    var cell=tl.GetType().GetMethod("Cell")!;
    var rest=tl.GetType().GetMethod("ShowsResting")!;
    var yield=tl.GetType().GetMethod("CanYieldAt")!;
    var seq=new List<object>();int prior=-2,begin=0;bool priorYield=false;
    for(int ms=0;ms<=duration;ms++)
    {
        int n=(ms==duration)?-3:(bool)rest.Invoke(tl,new object[]{(long)ms})!?-1:(int)cell.Invoke(tl,new object[]{(long)ms})!;
        bool y=ms!=duration&&(bool)yield.Invoke(tl,new object[]{(long)ms})!;
        if(n==prior&&y==priorYield)continue;
        if(prior>=-1)seq.Add(new{cell=prior,start_ms=begin,duration_ms=ms-begin,can_yield=priorYield});
        prior=n;priorYield=y;begin=ms;
    }
    outputs[key]=new{artwork=motion.GetType().GetProperty("Artwork")!.GetValue(motion),preview_ms=preview,event_ms=duration,sequence=seq};
}
Console.WriteLine(JsonSerializer.Serialize(outputs,new JsonSerializerOptions{WriteIndented=true}));
