using System.Reflection;
using System.Collections;
using System.Text.Json;
var library=Path.GetFullPath(args[0]);
foreach(var dependency in new[]{"HagoromoChan.Contracts.dll","HagoromoChan.Relay.dll"}) Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(library)!,dependency));
var asm=Assembly.LoadFrom(library);
var state=asm.GetType("HagoromoChan.Desktop.CharacterReactionState",true)!;
var catalog=(IDictionary)state.GetField("PreviewMotions",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
var results=new Dictionary<string,object>();
foreach(var key in new[]{"work-research","work-transitions"})
{
    var clip=catalog[key]!;
    var timeline=clip.GetType().GetProperty("Timeline")!.GetValue(clip)!;
    int duration=(int)timeline.GetType().GetProperty("Duration")!.GetValue(timeline)!;
    var cell=timeline.GetType().GetMethod("Cell")!;
    var resting=timeline.GetType().GetMethod("ShowsResting")!;
    var yield=timeline.GetType().GetMethod("CanYieldAt")!;
    var sequence=new List<object>();
    int prev=-2,start=0; bool prevYield=false;
    for(int ms=0;ms<=duration;ms++)
    {
        int current=ms==duration?-3:(bool)resting.Invoke(timeline,new object[]{(long)ms})!?0:(int)cell.Invoke(timeline,new object[]{(long)ms})!;
        bool y=ms!=duration&&(bool)yield.Invoke(timeline,new object[]{(long)ms})!;
        if(current==prev && y==prevYield)continue;
        if(prev>=0) sequence.Add(new{cell=prev,start_ms=start,duration_ms=ms-start,can_yield=prevYield});
        prev=current;prevYield=y;start=ms;
    }
    results[key]=new {duration_ms=duration,sequence};
}
Console.WriteLine(JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
