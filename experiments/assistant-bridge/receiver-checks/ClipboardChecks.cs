using PartnerBridge;

internal static class ClipboardChecks
{
    sealed class Fake : IClipboardBackend
    {
        public nint Window=>1;
        public nint Owner{get;private set;}=2;
        public uint Sequence{get;private set;}=100;
        public Dictionary<string,uint> Values=new(StringComparer.Ordinal);
        public string Text="unrelated";
        public List<string> Calls=[];
        public bool Ready=true,CanOpen=true,OpenState=false,TextWorks=true,CloseWorks=true;
        public string? MarkerFailure;
        public bool PrepareFormats(){Calls.Add("prepare");return Ready;}
        public bool Open(TimeSpan _){Calls.Add("open");if(!CanOpen||OpenState)return false;OpenState=true;return true;}
        public bool Close(){Calls.Add("close");OpenState=false;return CloseWorks;}
        public bool Empty(){CheckOpen();Calls.Add("empty");Owner=Window;Sequence++;Text="";Values.Clear();return true;}
        public bool SetMarker(string k,uint v){CheckOpen();Calls.Add("set:"+k);if(MarkerFailure==k)return false;Values[k]=v;Sequence++;return true;}
        public bool VerifyMarker(string k,uint v){CheckOpen();Calls.Add("verify:"+k);return Values.TryGetValue(k,out var got)&&got==v;}
        public bool SetText(ReadOnlySpan<char> value){CheckOpen();Calls.Add("text");if(!TextWorks)return false;Text=value.ToString();Sequence++;return true;}
        public void Pump(){}
        public void Dispose(){}
        void CheckOpen(){Require(OpenState,"clipboard lock not held");}
        public void Replace(bool sameOwner){Owner=sameOwner?Window:3;Sequence++;Text="new unrelated item";Values.Clear();}
    }
    static void Require(bool ok,string error){if(!ok)throw new InvalidOperationException(error);}
    static void Rejected(Action action,string code){
        try{action();throw new InvalidOperationException("expected rejection");}
        catch(Denied d){Require(d.Code==code,"unexpected policy rejection");}
    }

    internal static object Run()
    {
        // Dummy only: no real-grant secret or native clipboard is used by these checks.
        const string dummy="public-synthetic-dummy";
        var f=new Fake();
        var lease=ClipboardPolicy.Publish(f,dummy.AsSpan());
        Require(f.Owner==f.Window&&f.Sequence==lease.Sequence&&f.Text==dummy,"publication mismatch");
        string[] marks=["ExcludeClipboardContentFromMonitorProcessing","CanIncludeInClipboardHistory","CanUploadToCloudClipboard"];
        Require(f.Values.Count==3&&f.Values[marks[0]]==1&&f.Values[marks[1]]==0&&f.Values[marks[2]]==0,"marker flags");
        int text=f.Calls.IndexOf("text");
        foreach(var name in marks)
            Require(f.Calls.IndexOf("set:"+name)>=0&&f.Calls.IndexOf("set:"+name)<text&&
                f.Calls.IndexOf("verify:"+name)>=0&&f.Calls.IndexOf("verify:"+name)<text,"markers before text");
        var cleared=ClipboardPolicy.Clear(f,lease);
        Require(cleared==ClearOutcome.Cleared&&f.Text==""&&ClipboardPolicy.MayIssue(true,cleared),"clear exact own item");

        foreach(bool sameOwner in new[]{false,true})
        {
            f=new Fake();lease=ClipboardPolicy.Publish(f,dummy.AsSpan());f.Replace(sameOwner);
            int empty=f.Calls.Count(x=>x=="empty"),verify=f.Calls.Count(x=>x.StartsWith("verify:"));
            var outcome=ClipboardPolicy.Clear(f,lease);
            Require(outcome==(sameOwner?ClearOutcome.Changed:ClearOutcome.Replaced),"owner/seq fence");
            Require(f.Text=="new unrelated item"&&f.Calls.Count(x=>x=="empty")==empty&&
                f.Calls.Count(x=>x.StartsWith("verify:"))==verify&&!ClipboardPolicy.MayIssue(true,outcome),"unrelated item modified or inspected");
        }
        f=new Fake{Ready=false};
        Rejected(()=>ClipboardPolicy.Publish(f,dummy.AsSpan()),"clipboard_exclusion_unavailable");
        Require(f.Text=="unrelated"&&!f.Calls.Contains("empty"),"setup failure destroyed unrelated item");
        foreach(string name in marks){
            f=new Fake{MarkerFailure=name};
            Rejected(()=>ClipboardPolicy.Publish(f,dummy.AsSpan()),"clipboard_marker_failed");
            Require(f.Text==""&&!f.Calls.Contains("text")&&!f.OpenState,"marker failure put text or did not clean");
        }
        f=new Fake{TextWorks=false};
        Rejected(()=>ClipboardPolicy.Publish(f,dummy.AsSpan()),"clipboard_text_failed");
        Require(f.Text==""&&!f.OpenState,"text failure not cleaned");
        f=new Fake{CanOpen=false};
        Rejected(()=>ClipboardPolicy.Publish(f,dummy.AsSpan()),"clipboard_busy");
        Require(f.Text=="unrelated"&&!f.Calls.Contains("empty"),"busy at publication modified unrelated item");
        f=new Fake();lease=ClipboardPolicy.Publish(f,dummy.AsSpan());f.CanOpen=false;
        Require(ClipboardPolicy.Clear(f,lease)==ClearOutcome.Unavailable&&!ClipboardPolicy.MayIssue(true,ClearOutcome.Unavailable),"cleanup lock failure accepted");
        f=new Fake();lease=ClipboardPolicy.Publish(f,dummy.AsSpan());f.Values.Remove(marks[2]);
        Require(ClipboardPolicy.Clear(f,lease)==ClearOutcome.Failed&&!ClipboardPolicy.MayIssue(true,ClearOutcome.Failed),"changed markers accepted");
        f=new Fake{CloseWorks=false};
        Rejected(()=>ClipboardPolicy.Publish(f,dummy.AsSpan()),"clipboard_close_failed");

        f=new Fake();
        var timeout=ClipboardPolicy.WithLease(f,dummy.AsSpan(),()=>false);
        Require(!timeout.confirmed&&timeout.cleared==ClearOutcome.Cleared&&f.Text==""&&!ClipboardPolicy.MayIssue(timeout.confirmed,timeout.cleared),"timeout must not activate");
        f=new Fake();
        try{ClipboardPolicy.WithLease(f,dummy.AsSpan(),()=>throw new ArgumentException("synthetic fault"));throw new InvalidOperationException("expected fault");}
        catch(ArgumentException){}
        Require(f.Text==""&&!f.OpenState,"exception not cleaned");
        f=new Fake();
        var done=ClipboardPolicy.WithLease(f,dummy.AsSpan(),()=>true);
        Require(ClipboardPolicy.MayIssue(done.confirmed,done.cleared)&&f.Text=="","confirmed clear gate");
        return new {status="passed",dummy_only=true,marker_before_text=true,owner_and_sequence_fence=true,
            failures_no_activation=true,timeout_and_exception_cleanup=true,confirmed_clear_gate=true,native_clipboard_used=false};
    }
}
