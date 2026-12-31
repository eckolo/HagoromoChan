using System.Reflection;
using System.Collections;
using System.Resources;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
var dll = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (_,name) => {
 var p=Path.Combine(Path.GetDirectoryName(dll)!,name.Name+".dll");
 return File.Exists(p)?AssemblyLoadContext.Default.LoadFromAssemblyPath(p):null;};
var assembly=Assembly.LoadFrom(dll);
var state=assembly.GetType("HagoromoChan.Desktop.CharacterReactionState",true)!;
var catalog=(IDictionary)state.GetField("PreviewMotions",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
object P(object x,string n)=>x.GetType().GetProperty(n,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.GetValue(x)!;
object Invoke(object x,string n,long time)=>x.GetType().GetMethod(n,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.Invoke(x,new object[]{time})!;
string D(object x)=>Convert.ToString(x,CultureInfo.InvariantCulture)!;
int count=0;
using(var result=File.CreateText(args[2])) {
 foreach(var key in catalog.Keys.Cast<string>().OrderBy(s=>s,StringComparer.Ordinal)) {
  var m=catalog[key]!;
  var t=P(m,"Timeline"); var dur=(int)P(m,"DurationMs"); var start=(int)P(m,"StartMs");
  result.WriteLine(string.Join("|",key,P(m,"JapaneseName"),P(m,"Purpose"),P(m,"Artwork"),dur,start,D(P(m,"GazeX")),D(P(m,"GazeY"))));
  for(long i=0;i<dur;i++) {
   long now=start+i;
   result.WriteLine(string.Join("|",D(Invoke(t,"Cell",now)),D(Invoke(t,"ShowsResting",now)),D(Invoke(t,"CanYieldAt",now)),D(Invoke(t,"Progress",now))));
   count++;
  }
 }
}
Console.WriteLine($"Existing preview samples={count}");
foreach(var key in new[]{"work-research","work-transitions"}) {
 if(!catalog.Contains(key))continue;
 var m=catalog[key]!;var t=P(m,"Timeline");var dur=(int)P(m,"DurationMs");
 var cells=new List<string>();string prior="";int first=0;
 for(var i=0;i<dur;i++) {
  string cell=D(Invoke(t,"ShowsResting",i))=="True"?"rest":D(Invoke(t,"Cell",i));
  if(i==0){prior=cell;continue;}
  if(cell!=prior){cells.Add($"{prior}:{i-first}");first=i;prior=cell;}
 }
 cells.Add($"{prior}:{dur-first}");
 Console.WriteLine($"{key} {dur}ms {cells.Count} exposures {string.Join(",",cells)}");
}
using var rr=new ResourceReader(args[1]);
var entries=rr.GetEnumerator(); var resources=new SortedDictionary<string,string>(StringComparer.Ordinal);
while(entries.MoveNext()) {
 var n=(string)entries.Key;
 rr.GetResourceData(n,out var kind,out var bytes);
 resources.Add(n,Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
}
using(var w=File.CreateText(args[3])) foreach(var a in resources) w.WriteLine($"{a.Key} {a.Value}");
foreach(var a in resources.Where(x=>x.Key.StartsWith("assets/workactivity/"))) Console.WriteLine($"resource {a.Key} {a.Value}");
