using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
namespace PartnerBridge;

// Win32 clipboard transaction, eager HGLOBAL data (no delayed rendering).
// This class never reads clipboard text, writes settings, invokes OLE or launches another app.
[SupportedOSPlatform("windows10.0.17763")]
internal sealed class WindowsClipboard : IClipboardBackend
{
    const uint CF_UNICODETEXT=13,GMEM_MOVEABLE=2,PM_REMOVE=1;
    readonly Dictionary<string,uint> formats=new(StringComparer.Ordinal);
    readonly int thread=Environment.CurrentManagedThreadId;
    bool opened;
    public nint Window {get; private set;}
    public nint Owner {get {CheckThread();return GetClipboardOwner();}}
    public uint Sequence {get {CheckThread();return GetClipboardSequenceNumber();}}

    public WindowsClipboard()
    {
        // OpenClipboard requires a valid window for non-null ownership after EmptyClipboard.
        // Own a private message-only predefined STATIC window, not another app's window.
        Window=CreateWindowExW(0,"STATIC","",0,0,0,0,0,new nint(-3),0,GetModuleHandleW(null),0);
        if(Window==0)throw new Denied("clipboard_window_failed");
        GetWindowThreadProcessId(Window,out uint pid);
        if(pid!=(uint)Environment.ProcessId){
            DestroyWindow(Window);Window=0;throw new Denied("clipboard_window_owner_failed");
        }
    }
    void CheckThread(){if(thread!=Environment.CurrentManagedThreadId||Window==0)throw new Denied("clipboard_thread_invalid");}
    public bool PrepareFormats(){
        CheckThread();
        foreach(var marker in ClipboardPolicy.Markers){
            uint f=RegisterClipboardFormatW(marker.Name);
            if(f==0)return false;
            formats[marker.Name]=f;
        }
        return formats.Values.Distinct().Count()==ClipboardPolicy.Markers.Length;
    }
    public bool Open(TimeSpan budget){
        CheckThread();
        if(opened)return false;
        var clock=Stopwatch.StartNew();
        do{
            if(OpenClipboard(Window)){opened=true;return true;}
            Pump();Thread.Sleep(25);
        }while(clock.Elapsed<budget);
        return false;
    }
    public bool Close(){
        CheckThread();if(!opened)return false;
        if(!CloseClipboard())return false;
        opened=false;return true;
    }
    public bool Empty(){CheckThread();return opened&&EmptyClipboard();}
    bool Place(uint format,nuint size,Action<nint> fill){
        CheckThread();if(!opened||format==0)return false;
        nint h=GlobalAlloc(GMEM_MOVEABLE,size);if(h==0)return false;
        try{
            nint pointer=GlobalLock(h);if(pointer==0)return false;
            try{fill(pointer);}finally{GlobalUnlock(h);}
            if(SetClipboardData(format,h)==0)return false;
            h=0; // Windows owns the handle on success. Do not free or mutate it.
            return true;
        }finally{if(h!=0)GlobalFree(h);}
    }
    public bool SetMarker(string name,uint value)=>formats.TryGetValue(name,out uint format)&&
        Place(format,4,p=>Marshal.WriteInt32(p,unchecked((int)value)));

    public bool VerifyMarker(string name,uint value){
        CheckThread();if(!opened||!formats.TryGetValue(name,out uint format)||!IsClipboardFormatAvailable(format))return false;
        nint h=GetClipboardData(format);if(h==0||GlobalSize(h)<4)return false;
        nint p=GlobalLock(h);if(p==0)return false;
        try{return unchecked((uint)Marshal.ReadInt32(p))==value;}finally{GlobalUnlock(h);}
    }
    public bool SetText(ReadOnlySpan<char> value)
    {
        if(value.IsEmpty||value.Length>256||value.IndexOf('\0')>=0)return false;
        char[] bytes=new char[value.Length+1];value.CopyTo(bytes); // trailing NUL
        try{return Place(CF_UNICODETEXT,(nuint)(bytes.Length*sizeof(char)),p=>Marshal.Copy(bytes,0,p,bytes.Length));}
        finally{CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(bytes.AsSpan()));}
    }
    public void Pump(){
        CheckThread();
        for(int i=0;i<64&&PeekMessageW(out var msg,0,0,0,PM_REMOVE);i++){
            TranslateMessage(ref msg);DispatchMessageW(ref msg);
        }
    }
    public void Dispose(){
        if(Window==0)return;
        CheckThread();
        if(opened)Close();
        DestroyWindow(Window);Window=0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Message {public nint Hwnd;public uint Msg;public nuint WParam;public nint LParam;public uint Time;public int X,Y;public uint Private;}
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern nint CreateWindowExW(uint exStyle,string className,string name,uint style,int x,int y,int width,int height,nint parent,nint menu,nint instance,nint param);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint h,out uint pid);
    [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool DestroyWindow(nint h);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)] static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool CloseClipboard();
    [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll",SetLastError=true)] static extern nint SetClipboardData(uint format,nint h);
    [DllImport("user32.dll",SetLastError=true)] static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("kernel32.dll",SetLastError=true)] static extern nint GlobalAlloc(uint flags,nuint size);
    [DllImport("kernel32.dll",SetLastError=true)] static extern nint GlobalLock(nint h);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool GlobalUnlock(nint h);
    [DllImport("kernel32.dll",SetLastError=true)] static extern nuint GlobalSize(nint h);
    [DllImport("kernel32.dll",SetLastError=true)] static extern nint GlobalFree(nint h);
    [DllImport("user32.dll",ExactSpelling=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool PeekMessageW(out Message msg,nint h,uint min,uint max,uint remove);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool TranslateMessage(ref Message msg);
    [DllImport("user32.dll",ExactSpelling=true)] static extern nint DispatchMessageW(ref Message msg);
}
