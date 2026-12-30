using System.Text.Json;
using System.Security.Cryptography;
using PartnerBridge;
if(args.Length<3||args[1] is not("bot" or "dot"))return 2;
try{
    // Test-only executable and synthetic temp directory. Never installed as runtime.
    var role=args[1];var storage=PrivateStorage.OpenFixture(args[2]);var ledger=new PartnerLedger(storage);
    using var management=args[0] is "rotate" or "stop" or "probe-prepare" or "grant-connector"?storage.LockManagement():null;
    switch(args[0]){
        case "rotate":
            var hash=PartnerLedger.HashMaskedToken((Console.ReadLine()??"").AsSpan());
            try{ledger.Rotate(role,hash);}finally{CryptographicOperations.ZeroMemory(hash);}
            return 0;
        case "stop":ledger.Revoke(role);return 0;
        case "clipboard-policy":Console.WriteLine(JsonSerializer.Serialize(ClipboardChecks.Run()));return 0;
        case "grant-connector":
            if(role!="bot")return 2;
            var fakeDigest=PartnerLedger.HashMaskedToken((Console.ReadLine()??"").AsSpan());
            try{ledger.RequireInactiveBot();ledger.IssueConnectorBot(fakeDigest);}finally{CryptographicOperations.ZeroMemory(fakeDigest);}
            return 0;
        case "status":Console.WriteLine(JsonSerializer.Serialize(ledger.RoleStatus(role)));return 0;
        case "self-test":
        case "self-test-pause":
        case "self-test-timeout":
            Func<CancellationToken,Task>? pause=args[0]=="self-test"?null:ct=>Task.Delay(Timeout.Infinite,ct);
            Console.WriteLine(JsonSerializer.Serialize(await LocalSelfTest.RunAsync(storage,int.Parse(args[3]),int.Parse(args[4]),pause,args[0]=="self-test-timeout"?TimeSpan.FromSeconds(3):null)));return 0;
        case "probe-prepare":Console.WriteLine(JsonSerializer.Serialize(ledger.PrepareOwnerProbe()));return 0;
        case "probe-read":Console.WriteLine(JsonSerializer.Serialize(ledger.InspectOwnerProbe(args[3])));return 0;
        case "run":
            using(var held=storage.LockRole(role)){
                var grant=ledger.StartGrant(role);var host=ReceiverHost.Build(ledger,grant,int.Parse(args[3]));
                await host.RunAsync();
            }return 0;
        case "claim":
            Console.WriteLine(ledger.Claim(ledger.StartGrant(role),args[3])?"claimed":"not_claimed");return 0;
        default:return 2;
    }
}catch(Denied d){Console.Error.WriteLine(d.Code);return 1;}
catch(Exception e){Console.Error.WriteLine(e.GetType().Name+": "+e.Message);return 1;}

