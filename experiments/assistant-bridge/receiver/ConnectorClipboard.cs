using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
namespace PartnerBridge;

internal static class CredentialInput
{
    internal static void InteractiveOnly()
    {
        if(Console.IsInputRedirected||Console.IsOutputRedirected||!Environment.UserInteractive)
            throw new Denied("interactive_console_required");
    }
    internal static byte[] ReadMaskedDigest()
    {
        InteractiveOnly();
        var chars=new char[64];
        try
        {
            Console.WriteLine("Enter a locally generated 64-character lowercase hex secret (masked; 32 CSPRNG bytes).");
            int length=0;
            while(true)
            {
                var key=Console.ReadKey(intercept:true);
                if(key.Key==ConsoleKey.Enter)break;
                if(key.Key==ConsoleKey.Escape)throw new Denied("credential_input_cancelled");
                if(key.Key==ConsoleKey.Backspace){if(length>0)chars[--length]='\0';continue;}
                if(length>=chars.Length||!char.IsAsciiHexDigitLower(key.KeyChar))throw new Denied("invalid_token");
                chars[length++]=key.KeyChar;
            }
            return PartnerLedger.HashMaskedToken(chars.AsSpan(0,length));
        }
        finally{CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chars.AsSpan()));}
    }
}

// Interactive operation: no clipboard activity until an explicit COPY command,
// and no durable connector grant until exact-owned clipboard item was removed.
[SupportedOSPlatform("windows10.0.17763")]
internal static class ConnectorClipboard
{
    // One minute to paste into a single secure header field. Never place a live grant on clipboard.
    static readonly TimeSpan LeaseTime=TimeSpan.FromSeconds(60);

    static void Consent(bool dummy)
    {
        CredentialInput.InteractiveOnly();
        Console.WriteLine(dummy
            ?"NONSECRET dummy only. This replaces the current clipboard item, excluding this item from Windows history/sync. Type COPY then Enter, or anything else to cancel."
            :"This replaces the current clipboard item. A new grant is NOT active until the safe clear completes. Type COPY then Enter only if the nonsecret dummy succeeded and Grok's secure header field is open.");
        if(Console.ReadLine()!="COPY")throw new Denied("clipboard_cancelled");
    }

    static bool ConfirmWithin(IClipboardBackend backend,TimeSpan duration)
    {
        var watch=Stopwatch.StartNew();
        Span<char> keys=stackalloc char[5];
        int count=0;
        while(watch.Elapsed<duration)
        {
            backend.Pump();
            if(Console.KeyAvailable)
            {
                var k=Console.ReadKey(intercept:true);
                if(k.Key==ConsoleKey.Escape)return false;
                if(k.Key==ConsoleKey.Enter)return keys[..count].SequenceEqual("READY");
                if(k.Key==ConsoleKey.Backspace){if(count>0)count--;continue;}
                if(count>=keys.Length||!"READY".Contains(k.KeyChar))return false;
                keys[count++]=k.KeyChar;
            }
            else Thread.Sleep(25);
        }
        return false;
    }

    internal sealed record DummyResult(string status,string marker,bool history_sync_exclusion_markers_verified,bool confirmed,string clear,bool real_grant_issued);
    internal static DummyResult Dummy()
    {
        Consent(dummy:true);
        using var backend=new WindowsClipboard();
        string marker="HAGOROMO-PARTNER-DUMMY-"+Guid.NewGuid().ToString("N");
        Console.WriteLine("Nonsecret marker: "+marker);
        var (ready,clear)=ClipboardPolicy.WithLease(backend,marker.AsSpan(),()=>{
            Console.WriteLine("Ready. Paste into a local text editor and check Win+V only if already enabled. Verify marker is absent from history. Return here; type READY then Enter (60 s), or Escape.");
            return ConfirmWithin(backend,LeaseTime);
        });
        // A second dummy run may deliberately replace the marker with another nonsecret item.
        // In that case, report replacement without deleting that other content.
        return new DummyResult(ready&&(clear is ClearOutcome.Cleared or ClearOutcome.Replaced)?"dummy_checked":"dummy_not_confirmed",
            marker,true,ready,clear.ToString().ToLowerInvariant(),false);
    }

    internal static object Issue(PartnerLedger ledger)
    {
        ledger.RequireInactiveBot();
        Consent(dummy:false);
        using var backend=new WindowsClipboard();
        char[] token=new char[64];char[] header=new char[71];
        Span<byte> random=stackalloc byte[32];
        byte[]? digest=null;
        try
        {
            RandomNumberGenerator.Fill(random);
            const string hex="0123456789abcdef";
            for(int i=0;i<random.Length;i++){token[2*i]=hex[random[i]>>4];token[2*i+1]=hex[random[i]&15];}
            digest=PartnerLedger.HashMaskedToken(token);
            "Bearer ".AsSpan().CopyTo(header);
            token.AsSpan().CopyTo(header.AsSpan(7));
            CryptographicOperations.ZeroMemory(random);
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(token.AsSpan()));
            var (ready,outcome)=ClipboardPolicy.WithLease(backend,header,()=>{
                Console.WriteLine("Ready. Paste the clipboard item only as Authorization value into Grok's secure header field. Do not save/connect yet. Return here; type READY then Enter within 60 s (Escape cancels).");
                return ConfirmWithin(backend,LeaseTime);
            });
            if(!ClipboardPolicy.MayIssue(ready,outcome))
                throw new Denied("connector_grant_not_issued_"+outcome.ToString().ToLowerInvariant());
            // No live grant existed while a secret was on the clipboard. Commit only
            // after safe exact-item clear. This operation also atomically rejects
            // replacement of a pre-existing active Bot grant.
            ledger.IssueConnectorBot(digest);
            return new{status="grant_issued",role="bot",expires_in_seconds=PartnerLedger.ConnectorGrantLifetime,
                clipboard_cleared=true,secure_header_confirmed=true};
        }
        finally
        {
            CryptographicOperations.ZeroMemory(random);
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(token.AsSpan()));
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(header.AsSpan()));
            if(digest is not null)CryptographicOperations.ZeroMemory(digest);
        }
    }
}
