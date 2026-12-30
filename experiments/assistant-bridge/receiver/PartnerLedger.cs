using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
namespace PartnerBridge;
internal sealed class Denied(string code,int status=400):Exception(code){
    public string Code{get;}=code;public int Status{get;}=status;
}
internal sealed record Grant(string Role,byte[] Hash,long Generation,long Expires,bool Enabled);
internal sealed record Entry(string RequestId,string Partner,string Kind,string Query,string ExpiresAt,long Expires,string InputDigest,string DispatchState,string? ResultId,string? ResultJson,string? ResultDigest);
internal sealed class PartnerLedger
{
    public const string Partner="fumibato-probe",Kind="bridge_probe",Event="assistant.result.created",Channel="hagoromo-partner-result";
    public const int GrantLifetime=7200,RequestLifetime=1800,Limit=128,TrialGrantLifetime=75,ConnectorGrantLifetime=1800;
    readonly PrivateStorage storage;readonly Func<long> clock;
    internal PartnerLedger(PrivateStorage s,Func<long>? clock=null){
        storage=s;this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        storage.PrepareDatabase();
        using var c=Connect();using var t=c.BeginTransaction(deferred:false);
        long v=Count(c,t,"PRAGMA user_version");
        if(v==0){
            Need(Count(c,t,"SELECT count(*) FROM sqlite_master WHERE type='table'")==0,"unexpected_schema");
            Run(c,t,"""
              CREATE TABLE grants(role TEXT PRIMARY KEY CHECK(role IN('dot','bot')),hash BLOB NOT NULL UNIQUE,generation INTEGER NOT NULL,expires INTEGER NOT NULL,enabled INTEGER NOT NULL CHECK(enabled IN(0,1)));
              CREATE TABLE grant_history(hash BLOB PRIMARY KEY);
              CREATE TABLE requests(request_id TEXT PRIMARY KEY,partner TEXT NOT NULL,kind TEXT NOT NULL,query TEXT NOT NULL,expires_at TEXT NOT NULL,expires INTEGER NOT NULL,input_digest TEXT NOT NULL,dispatch_state TEXT NOT NULL CHECK(dispatch_state IN('ready','unknown','accepted')),result_id TEXT UNIQUE,result_json TEXT,result_digest TEXT,CHECK((result_id IS NULL AND result_json IS NULL AND result_digest IS NULL) OR (result_id IS NOT NULL AND result_json IS NOT NULL AND result_digest IS NOT NULL)));
              CREATE TABLE outbox(request_id TEXT PRIMARY KEY REFERENCES requests(request_id),result_id TEXT UNIQUE NOT NULL,event_name TEXT NOT NULL,data TEXT NOT NULL);
              PRAGMA user_version=1;
              """);
        }else Need(v==1,"unexpected_schema");
        t.Commit();
    }
    SqliteConnection Connect(){
        storage.ValidateDatabase();
        var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=storage.DatabasePath,Mode=SqliteOpenMode.ReadWrite,Cache=SqliteCacheMode.Private,Pooling=false,DefaultTimeout=3}.ToString());
        try{c.Open();using var cmd=c.CreateCommand();cmd.CommandText="PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL; PRAGMA busy_timeout=3000";cmd.ExecuteNonQuery();return c;}catch{c.Dispose();throw;}
    }
    static SqliteCommand Cmd(SqliteConnection c,SqliteTransaction? t,string sql,params object?[] args){
        var cmd=c.CreateCommand();cmd.Transaction=t;cmd.CommandText=sql;
        for(int i=0;i<args.Length;i++)cmd.Parameters.AddWithValue("$p"+i,args[i]??DBNull.Value);
        return cmd;
    }
    static object? Scalar(SqliteConnection c,SqliteTransaction? t,string sql,params object?[] args){using var cmd=Cmd(c,t,sql,args);return cmd.ExecuteScalar();}
    static long Count(SqliteConnection c,SqliteTransaction? t,string sql,params object?[] args)=>Convert.ToInt64(Scalar(c,t,sql,args),CultureInfo.InvariantCulture);
    static void Run(SqliteConnection c,SqliteTransaction? t,string sql,params object?[] args){using var cmd=Cmd(c,t,sql,args);cmd.ExecuteNonQuery();}
    static void Need(bool ok,string code="invalid_arguments",int status=400){if(!ok)throw new Denied(code,status);}
    static void Role(string role)=>Need(role is "bot" or "dot","invalid_role");
    static void Id(string id)=>Need(Guid.TryParseExact(id,"D",out var g)&&g!=Guid.Empty&&g.ToString("D")==id);
    internal static byte[] HashMaskedToken(ReadOnlySpan<char> token){
        Need(token.Length==64&&token.IndexOfAnyExcept("0123456789abcdef")<0,"invalid_token");
        Span<byte> bytes=stackalloc byte[64];Encoding.ASCII.GetBytes(token,bytes);
        try{return SHA256.HashData(bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    static Grant? ReadGrant(SqliteConnection c,SqliteTransaction? t,string role){
        using var cmd=Cmd(c,t,"SELECT hash,generation,expires,enabled FROM grants WHERE role=$p0",role);
        using var r=cmd.ExecuteReader();return r.Read()?new Grant(role,(byte[])r[0],r.GetInt64(1),r.GetInt64(2),r.GetInt64(3)==1):null;
    }
    static bool Same(Grant? current,Grant expected,long now)=>current is not null&&current.Enabled&&now<current.Expires&&current.Generation==expected.Generation&&CryptographicOperations.FixedTimeEquals(current.Hash,expected.Hash);
    internal void Rotate(string role,byte[] hash){
        Role(role);Need(hash.Length==32&&!storage.IsTrial,"invalid_hash");
        using var c=Connect();using var t=c.BeginTransaction(deferred:false);
        RotateInTxn(c,t,role,hash,GrantLifetime);
        t.Commit();
    }
    internal void RotateTrial(string role,byte[] hash){
        Role(role);Need(storage.IsTrial&&hash.Length==32,"not_trial");
        using var c=Connect();using var t=c.BeginTransaction(deferred:false);
        RotateInTxn(c,t,role,hash,TrialGrantLifetime);t.Commit();
    }
    void RotateInTxn(SqliteConnection c,SqliteTransaction t,string role,byte[] hash,int lifetime){
        Need(Scalar(c,t,"SELECT 1 FROM grant_history WHERE hash=$p0",hash)is null,"grant_reuse");
        Need(Count(c,t,"SELECT count(*) FROM grant_history")<256,"grant_history_full");
        var prev=ReadGrant(c,t,role);Run(c,t,"INSERT INTO grant_history VALUES($p0)",hash);
        Run(c,t,"INSERT INTO grants VALUES($p0,$p1,$p2,$p3,1) ON CONFLICT(role) DO UPDATE SET hash=excluded.hash,generation=excluded.generation,expires=excluded.expires,enabled=1",role,hash,(prev?.Generation??0)+1,clock()+lifetime);
    }
    internal void Revoke(string role){Role(role);using var c=Connect();using var t=c.BeginTransaction(deferred:false);Run(c,t,"UPDATE grants SET enabled=0 WHERE role=$p0",role);t.Commit();}
    internal void RequireInactiveBot(){using var c=Connect();var g=ReadGrant(c,null,"bot");Need(g is null||!g.Enabled||clock()>=g.Expires,"active_bot_grant");}
    internal void IssueConnectorBot(byte[] hash){
        Need(!storage.IsTrial&&hash.Length==32,"invalid_hash");
        using var c=Connect();using var t=c.BeginTransaction(deferred:false);
        var g=ReadGrant(c,t,"bot");Need(g is null||!g.Enabled||clock()>=g.Expires,"active_bot_grant");
        RotateInTxn(c,t,"bot",hash,ConnectorGrantLifetime);t.Commit();
    }
    internal bool HasActiveGrant(){using var c=Connect();long now=clock();return new[]{ReadGrant(c,null,"bot"),ReadGrant(c,null,"dot")}.Any(g=>g is not null&&g.Enabled&&now<g.Expires);}
    internal object RoleStatus(string role){
        Role(role);using var c=Connect();var g=ReadGrant(c,null,role);
        return new{role,enabled=g is not null&&g.Enabled&&clock()<g.Expires,expires_at=g is null?null:DateTimeOffset.FromUnixTimeSeconds(g.Expires).ToString("O")};
    }
    internal Grant StartGrant(string role){Role(role);using var c=Connect();var g=ReadGrant(c,null,role);Need(g is not null&&Same(g,g,clock()),"grant_disabled",401);return g!;}
    internal bool ProcessValid(Grant g){using var c=Connect();return Same(ReadGrant(c,null,g.Role),g,clock());}
    internal Grant Authenticate(string token,Grant expected){
        byte[] supplied;try{supplied=HashMaskedToken(token.AsSpan());}catch(Denied){throw new Denied("unauthorized",401);}
        try{
            using var c=Connect();var d=ReadGrant(c,null,"dot");var b=ReadGrant(c,null,"bot");
            bool dm=CryptographicOperations.FixedTimeEquals(supplied,d?.Hash??new byte[32]),bm=CryptographicOperations.FixedTimeEquals(supplied,b?.Hash??new byte[32]);
            var match=dm&&d is not null?d:bm&&b is not null?b:null;
            Need(match is not null,"unauthorized",401);Need(match!.Role==expected.Role,"forbidden",403);Need(Same(match,expected,clock()),"grant_disabled",401);
            return expected;
        }finally{CryptographicOperations.ZeroMemory(supplied);}
    }
    T InTxn<T>(Grant g,string role,Func<SqliteConnection,SqliteTransaction,long,T> work){
        Need(g.Role==role,"forbidden",403);using var c=Connect();using var t=c.BeginTransaction(deferred:false);
        long now=clock();Need(Same(ReadGrant(c,t,role),g,now),"grant_disabled",401);var r=work(c,t,now);t.Commit();return r;
    }
    static long Exp(string v){Need(DateTimeOffset.TryParseExact(v,"yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var dt));return dt.ToUnixTimeSeconds();}
    static string Canonical(params(string name,string value)[] v)=>JsonSerializer.Serialize(new SortedDictionary<string,string>(v.ToDictionary(x=>x.name,x=>x.value),StringComparer.Ordinal));
    static string Digest(string v)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(v)));
    static bool Matches(string v,string p)=>Regex.IsMatch(v,p,RegexOptions.CultureInvariant);
    static Entry? Find(SqliteConnection c,SqliteTransaction t,string id){
        using var cmd=Cmd(c,t,"SELECT * FROM requests WHERE request_id=$p0",id);using var r=cmd.ExecuteReader();
        return r.Read()?new Entry(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetInt64(5),r.GetString(6),r.GetString(7),r.IsDBNull(8)?null:r.GetString(8),r.IsDBNull(9)?null:r.GetString(9),r.IsDBNull(10)?null:r.GetString(10)):null;
    }
    static Entry Exact(SqliteConnection c,SqliteTransaction t,string id){var e=Find(c,t,id);Need(e is not null&&e.Partner==Partner&&e.Kind==Kind,"not_found",404);return e!;}
    static object Status(Entry e,long now)=>new{request_id=e.RequestId,input_digest=e.InputDigest,state=e.ResultId is not null?"completed":now>=e.Expires?"expired":"pending",dispatch_state=e.DispatchState,result_id=e.ResultId,expires_at=e.ExpiresAt};
    static object Receipt(Entry e)=>new{request_id=e.RequestId,result_id=e.ResultId,result_digest=e.ResultDigest,stored=true};
    internal object Create(Grant g,string request_id,string partner,string kind,string query,string expires_at){
        Id(request_id);Need(partner==Partner&&kind==Kind&&Matches(query,@"\APING:[A-F0-9]{32}\z"));long exp=Exp(expires_at);
        string d=Digest(Canonical(("request_id",request_id),("partner",partner),("kind",kind),("query",query),("expires_at",expires_at)));
        return InTxn(g,"dot",(c,t,now)=>{
            var e=Find(c,t,request_id);if(e is not null){Need(e.InputDigest==d,"conflict",409);return Status(e,now);}
            Need(now<exp&&exp<=now+RequestLifetime,"invalid_expiry");Need(Count(c,t,"SELECT count(*) FROM requests")<Limit,"ledger_full");
            Need(Count(c,t,"SELECT count(*) FROM requests WHERE result_id IS NULL AND expires>$p0",now)==0,"busy",409);
            Run(c,t,"INSERT INTO requests(request_id,partner,kind,query,expires_at,expires,input_digest,dispatch_state) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,'ready')",request_id,partner,kind,query,expires_at,exp,d);
            return Status(Exact(c,t,request_id),now);
        });
    }
    internal object RequestStatus(Grant g,string request_id){Id(request_id);return InTxn(g,"dot",(c,t,now)=>Status(Exact(c,t,request_id),now));}
    internal object Get(Grant g,string request_id){
        Id(request_id);return InTxn(g,"bot",(c,t,now)=>{
            var e=Exact(c,t,request_id);Need(now<e.Expires,"expired");Need(e.ResultId is null,"completed");
            return new{request_id=e.RequestId,partner=e.Partner,kind=e.Kind,query=e.Query,expires_at=e.ExpiresAt,input_digest=e.InputDigest};
        });
    }
    internal object Submit(Grant g,string request_id,string result_id,JsonElement result){
        Id(request_id);Id(result_id);Need(result.ValueKind==JsonValueKind.Object&&result.EnumerateObject().Select(x=>x.Name).Order(StringComparer.Ordinal).SequenceEqual(new[]{"input_digest","kind","response"}));
        var f=result.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value,StringComparer.Ordinal);Need(f.Values.All(v=>v.ValueKind==JsonValueKind.String));
        string kind=f["kind"].GetString()!,input=f["input_digest"].GetString()!,answer=f["response"].GetString()!;
        Need(kind==Kind&&Matches(input,@"\A[a-f0-9]{64}\z")&&Matches(answer,@"\APONG:[A-F0-9]{32}\z"));
        string body=Canonical(("kind",kind),("input_digest",input),("response",answer)),d=Digest(body);
        return InTxn(g,"bot",(c,t,now)=>{
            var e=Exact(c,t,request_id);if(e.ResultId is not null){Need(e.ResultId==result_id&&e.ResultDigest==d,"conflict",409);return Receipt(e);}
            Need(now<e.Expires,"expired");Need(e.InputDigest==input&&answer=="PONG:"+e.Query[5..],"correlation_mismatch");
            Need(Scalar(c,t,"SELECT 1 FROM requests WHERE result_id=$p0",result_id)is null,"conflict",409);
            Run(c,t,"UPDATE requests SET result_id=$p0,result_json=$p1,result_digest=$p2 WHERE request_id=$p3",result_id,body,d,request_id);
            Run(c,t,"INSERT INTO outbox VALUES($p0,$p1,$p2,$p3)",request_id,result_id,Event,Canonical(("channel_id",Channel),("request_id",request_id),("result_id",result_id)));
            return Receipt(Exact(c,t,request_id));
        });
    }
    internal object Result(Grant g,string request_id){
        Id(request_id);return InTxn(g,"dot",(c,t,now)=>{
            var e=Exact(c,t,request_id);Need(e.ResultId is not null,now>=e.Expires?"expired":"not_ready");using var doc=JsonDocument.Parse(e.ResultJson!);
            return new{request_id=e.RequestId,result_id=e.ResultId,result_digest=e.ResultDigest,stored=true,result=doc.RootElement.Clone()};
        });
    }
    // Explicit local-owner pilot operation, not a remotely authenticated Dot invocation.
    // If no active Dot grant exists, create a random digest with no exposed bearer preimage.
    // Never overwrite an active grant; an actual D connector will use an explicit rotation.
    internal object PrepareOwnerProbe(){
        Grant grant;
        using(var c=Connect())using(var t=c.BeginTransaction(deferred:false)){
            var prior=ReadGrant(c,t,"dot");
            if(prior is not null&&Same(prior,prior,clock()))grant=prior;
            else{Need(!storage.IsTrial,"not_owner_storage");RotateInTxn(c,t,"dot",RandomNumberGenerator.GetBytes(32),GrantLifetime);grant=ReadGrant(c,t,"dot")!;}
            t.Commit();
        }
        string id=Guid.NewGuid().ToString("D"),query="PING:"+Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string exp=DateTimeOffset.FromUnixTimeSeconds(clock()+RequestLifetime).UtcDateTime.ToString("yyyy-MM-dd\u0027T\u0027HH:mm:ss\u0027Z\u0027",CultureInfo.InvariantCulture);
        var state=Create(grant,id,Partner,Kind,query,exp);
        return new{request_id=id,partner=Partner,kind=Kind,query,expires_at=exp,state};
    }
    internal object InspectOwnerProbe(string request_id){
        Id(request_id);var grant=StartGrant("dot");
        return InTxn<object>(grant,"dot",(c,t,now)=>{
            var e=Exact(c,t,request_id);
            if(e.ResultId is null)return new{status=Status(e,now),result=(object?)null,result_outbox=(object?)null};
            using var result=JsonDocument.Parse(e.ResultJson!);
            using var cmd=Cmd(c,t,"SELECT event_name,data FROM outbox WHERE request_id=$p0 AND result_id=$p1",request_id,e.ResultId);
            using var row=cmd.ExecuteReader();Need(row.Read(),"missing_outbox");using var data=JsonDocument.Parse(row.GetString(1));
            return new{status=Status(e,now),result=(object)new{request_id,result_id=e.ResultId,result_digest=e.ResultDigest,stored=true,body=result.RootElement.Clone()},result_outbox=(object)new{name=row.GetString(0),data=data.RootElement.Clone()}};
        });
    }
    // Internal only, no webhook networking; prevents resend after crash.
    internal bool Claim(Grant g,string request_id){
        Id(request_id);return InTxn(g,"dot",(c,t,now)=>{
            var e=Exact(c,t,request_id);if(now>=e.Expires||e.ResultId is not null||e.DispatchState!="ready")return false;
            Run(c,t,"UPDATE requests SET dispatch_state='unknown' WHERE request_id=$p0",request_id);return true;
        });
    }
}

