namespace PartnerBridge;

internal enum ClearOutcome { Cleared, Replaced, Changed, Unavailable, Failed }
internal readonly record struct ClipboardSnapshot(nint Owner,uint Sequence);

// Win32 operations behind an interface so the precise publication/clear
// contract is independently exercised without accessing a clipboard.
internal interface IClipboardBackend : IDisposable
{
    nint Window {get;}
    nint Owner {get;}
    uint Sequence {get;}
    bool PrepareFormats();
    bool Open(TimeSpan budget);
    bool Close();
    bool Empty();
    bool SetMarker(string name,uint value);
    bool VerifyMarker(string name,uint value);
    bool SetText(ReadOnlySpan<char> text);
    void Pump();
}

internal static class ClipboardPolicy
{
    // Official per-item exclusion, not user-wide settings. Install all before text.
    internal static readonly (string Name,uint Value)[] Markers=[
        ("ExcludeClipboardContentFromMonitorProcessing",1),
        ("CanIncludeInClipboardHistory",0),("CanUploadToCloudClipboard",0)
    ];
    static readonly TimeSpan LockBudget=TimeSpan.FromSeconds(2);
    static bool MarkersVerified(IClipboardBackend b)=>Markers.All(m=>b.VerifyMarker(m.Name,m.Value));
    static void Need(bool ok,string code){if(!ok)throw new Denied(code);}

    internal static ClipboardSnapshot Publish(IClipboardBackend b,ReadOnlySpan<char> text)
    {
        Need(b.PrepareFormats(),"clipboard_exclusion_unavailable");
        Need(b.Open(LockBudget),"clipboard_busy");
        bool emptied=false;
        try
        {
            Need(b.Empty(),"clipboard_empty_failed");emptied=true;
            Need(b.Owner==b.Window&&b.Window!=0,"clipboard_owner_mismatch");
            foreach(var marker in Markers)
                Need(b.SetMarker(marker.Name,marker.Value),"clipboard_marker_failed");
            Need(MarkersVerified(b),"clipboard_marker_unverified");
            // Never set text unless all exclusion metadata was successfully read back
            // while the same exclusive clipboard transaction is still held.
            Need(b.SetText(text),"clipboard_text_failed");
            Need(b.Owner==b.Window&&MarkersVerified(b),"clipboard_exclusion_unverified");
            uint sequence=b.Sequence;
            Need(sequence!=0,"clipboard_sequence_unavailable");
            return new ClipboardSnapshot(b.Window,sequence);
        }
        catch
        {
            // Only our own replacement (exclusive lock still held) can be removed.
            if(emptied&&b.Owner==b.Window)
                Need(b.Empty(),"clipboard_failed_to_clear_own_item");
            throw;
        }
        finally
        {
            Need(b.Close(),"clipboard_close_failed");
        }
    }

    internal static ClearOutcome Clear(IClipboardBackend b,ClipboardSnapshot lease)
    {
        if(!b.Open(LockBudget))return ClearOutcome.Unavailable;
        ClearOutcome outcome;
        try
        {
            // No reading of clipboard text or formats of another owner.
            if(b.Owner!=lease.Owner||lease.Owner!=b.Window)outcome=ClearOutcome.Replaced;
            else if(b.Sequence!=lease.Sequence)outcome=ClearOutcome.Changed;
            else if(!MarkersVerified(b))outcome=ClearOutcome.Failed;
            else outcome=b.Empty()?ClearOutcome.Cleared:ClearOutcome.Failed;
        }
        catch {outcome=ClearOutcome.Failed;}
        finally {if(!b.Close())outcome=ClearOutcome.Failed;}
        return outcome;
    }

    // The only activation gate. Cleanup runs even on callback exception or timeout.
    internal static (bool confirmed,ClearOutcome cleared) WithLease(IClipboardBackend backend,
        ReadOnlySpan<char> text,Func<bool> confirm)
    {
        var lease=Publish(backend,text);
        bool confirmed=false;
        ClearOutcome outcome;
        try{confirmed=confirm();}
        finally{outcome=Clear(backend,lease);}
        return(confirmed,outcome);
    }

    internal static bool MayIssue(bool confirmed,ClearOutcome outcome)=>
        confirmed&&outcome==ClearOutcome.Cleared;
}
