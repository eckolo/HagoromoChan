using System.Text.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PartnerBridge;

// Default off, no config file/env-based path, no old Relay dependencies.
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Windows-only runtime. Use the separate local test harness for synthetic verification.");
    return 2;
}
if (args is not [("rotate" or "stop" or "status" or "serve-local-probe"),("bot" or "dot")] and not ["probe-prepare","dot"] and not ["probe-read","dot",_] and not ["self-test"])
{
    Console.Error.WriteLine("Usage: PartnerBridge {rotate|stop|status|serve-local-probe} {bot|dot}; probe-prepare dot; probe-read dot UUID; self-test");
    return 2;
}
try
{
    var storage=PrivateStorage.OpenWindows();
    if(args is ["self-test"]){Console.WriteLine(JsonSerializer.Serialize(await LocalSelfTest.RunAsync(storage,48733,48734)));return 0;}
    string role=args[1];
    var ledger=new PartnerLedger(storage);
    // Serialize local state-changing commands with the one-shot self-test.
    using var management=args[0] is "rotate" or "stop" or "probe-prepare"?storage.LockManagement():null;
    switch(args[0]){
        case "rotate":
            if(Console.IsInputRedirected||Console.IsOutputRedirected)
                throw new Denied("interactive_console_required");
            var chars=new char[64];
            try{
                Console.WriteLine("Enter a locally generated 64-character lowercase hex secret (masked; 32 CSPRNG bytes).");
                int length=0;
                while(true){
                    var key=Console.ReadKey(intercept:true);
                    if(key.Key==ConsoleKey.Enter)break;
                    if(key.Key==ConsoleKey.Backspace){if(length>0)chars[--length]='\0';continue;}
                    if(length>=chars.Length||!char.IsAsciiHexDigitLower(key.KeyChar))throw new Denied("invalid_token");
                    chars[length++]=key.KeyChar;
                }
                var hash=PartnerLedger.HashMaskedToken(chars.AsSpan(0,length));
                try{ledger.Rotate(role,hash);}finally{CryptographicOperations.ZeroMemory(hash);}
            }finally{CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chars.AsSpan()));}
            Console.WriteLine("Grant rotated; old key revoked. Restart only the selected role if needed. Expires in 2 hours.");
            break;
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

