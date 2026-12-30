using System.Text.Json;
using System.Security.Cryptography;
using PartnerBridge;

// Default off, no config file/env-based path, no old Relay dependencies.
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Windows-only runtime. Use the separate local test harness for synthetic verification.");
    return 2;
}
if (args is not [("rotate" or "stop" or "status" or "serve-local-probe"),("bot" or "dot")] and not ["probe-prepare","dot"] and not ["probe-read","dot",_] and not ["self-test"] and not ["clipboard-dummy"] and not ["grant-copy","bot","--dummy-confirmed"] and not ["grant-manual","bot"])
{
    Console.Error.WriteLine("Usage: PartnerBridge {rotate|stop|status|serve-local-probe} {bot|dot}; probe-prepare dot; probe-read dot UUID; self-test; clipboard-dummy; grant-copy bot --dummy-confirmed; grant-manual bot");
    return 2;
}
try
{
    if(args is ["clipboard-dummy"]){
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,17763))throw new Denied("clipboard_exclusion_unavailable");
        var result=ConnectorClipboard.Dummy();Console.WriteLine(JsonSerializer.Serialize(result));return result.status=="dummy_checked"?0:1;
    }
    var storage=PrivateStorage.OpenWindows();
    if(args is ["self-test"]){Console.WriteLine(JsonSerializer.Serialize(await LocalSelfTest.RunAsync(storage,48733,48734)));return 0;}
    string role=args[1];
    var ledger=new PartnerLedger(storage);
    // Serialize local state-changing commands with the one-shot self-test.
    using var management=args[0] is "rotate" or "stop" or "probe-prepare" or "grant-copy" or "grant-manual"?storage.LockManagement():null;
    switch(args[0]){
        case "rotate":
            {
                var hash=CredentialInput.ReadMaskedDigest();
                try{ledger.Rotate(role,hash);}finally{CryptographicOperations.ZeroMemory(hash);}
                Console.WriteLine("Grant rotated; old key revoked. Restart only the selected role if needed. Expires in 2 hours.");
                break;
            }
        case "grant-copy":
            if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,17763))throw new Denied("clipboard_exclusion_unavailable");
            Console.WriteLine(JsonSerializer.Serialize(ConnectorClipboard.Issue(ledger)));
            break;
        case "grant-manual":
            {
                ledger.RequireInactiveBot();
                var hash=CredentialInput.ReadMaskedDigest();
                try{ledger.IssueConnectorBot(hash);}finally{CryptographicOperations.ZeroMemory(hash);}
                Console.WriteLine(JsonSerializer.Serialize(new{status="grant_issued",role="bot",expires_in_seconds=PartnerLedger.ConnectorGrantLifetime,clipboard_used=false}));
                break;
            }
        case "stop":ledger.Revoke(role);Console.WriteLine("Grant revoked; selected listener will stop.");break;
        case "status":Console.WriteLine(JsonSerializer.Serialize(ledger.RoleStatus(role)));break;
        case "probe-prepare":Console.WriteLine(JsonSerializer.Serialize(ledger.PrepareOwnerProbe()));break;
        case "probe-read":Console.WriteLine(JsonSerializer.Serialize(ledger.InspectOwnerProbe(args[2])));break;
        case "serve-local-probe":
            using(var roleLock=storage.LockRole(role)){
                var grant=ledger.StartGrant(role);
                int port=role=="bot"?48733:48734;
                var host=ReceiverHost.Build(ledger,grant,port);
                Console.WriteLine($"Synthetic role={role} local port={port}. No public tunnel.");
                await host.RunAsync();
            }
            break;
    }
    return 0;
}
catch(Denied e){Console.Error.WriteLine(e.Code);return 1;}
catch{Console.Error.WriteLine("Private storage or runtime operation failed.");return 1;}

