using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
namespace PartnerBridge;
internal sealed class PrivateStorage
{
    readonly string root;
    public string DatabasePath => Path.Combine(root,"partner.sqlite");
    PrivateStorage(string path)=>root=path;
    [SupportedOSPlatform("windows")]
    public static PrivateStorage OpenWindows()
    {
        var parent=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if(string.IsNullOrWhiteSpace(parent)||!Path.IsPathFullyQualified(parent))throw new InvalidDataException("profile unavailable");
        CheckKind(parent,true);
        var path=Path.Combine(parent,"HagoromoChanPartnerBridge");
        if(!Directory.Exists(path)){
            var owner=WindowsIdentity.GetCurrent().User??throw new InvalidDataException("owner unavailable");
            var acl=new DirectorySecurity();acl.SetOwner(owner);acl.SetAccessRuleProtection(true,false);
            foreach(var sid in new[]{owner,new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null)})
                acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            new DirectoryInfo(path).Create(acl);
        }
        var storage=new PrivateStorage(path);storage.CheckRoot();return storage;
    }
    // Only the separately built check executable invokes this path, never Program.
    internal static PrivateStorage OpenFixture(string path){
        if(OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        if(!Directory.Exists(path))Directory.CreateDirectory(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var s=new PrivateStorage(path);s.CheckRoot();return s;
    }
    static void CheckKind(string p,bool directory){
        var a=File.GetAttributes(p);
        if(a.HasFlag(FileAttributes.ReparsePoint)||a.HasFlag(FileAttributes.Directory)!=directory)throw new InvalidDataException("unexpected file kind");
    }
    [SupportedOSPlatform("windows")]
    static void CheckAcl(FileSystemSecurity acl,bool directoryRoot){
        var owner=WindowsIdentity.GetCurrent().User??throw new InvalidDataException("owner unavailable");
        var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
        if(!owner.Equals(acl.GetOwner(typeof(SecurityIdentifier)))||(directoryRoot&&!acl.AreAccessRulesProtected))throw new InvalidDataException("unexpected ACL");
        var rules=acl.GetAccessRules(true,!directoryRoot,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        bool Full(SecurityIdentifier sid)=>rules.Any(r=>sid.Equals(r.IdentityReference)&&(r.FileSystemRights&FileSystemRights.FullControl)==FileSystemRights.FullControl);
        if(!Full(owner)||!Full(system)||rules.Any(r=>r.AccessControlType!=AccessControlType.Allow||!(owner.Equals(r.IdentityReference)||system.Equals(r.IdentityReference))))throw new InvalidDataException("private ACL expected");
    }
    void CheckRoot(){
        CheckKind(root,true);
        if(OperatingSystem.IsWindows())CheckAcl(new DirectoryInfo(root).GetAccessControl(),true);
        else if(File.GetUnixFileMode(root)!=(UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute))throw new InvalidDataException("private directory expected");
    }
    static void CheckFile(string path){
        CheckKind(path,false);
        if(OperatingSystem.IsWindows())CheckAcl(new FileInfo(path).GetAccessControl(),false);
        else if(File.GetUnixFileMode(path)!=(UnixFileMode.UserRead|UnixFileMode.UserWrite))throw new InvalidDataException("private file expected");
    }
    public void PrepareDatabase(){
        CheckRoot();
        if(!File.Exists(DatabasePath)){
            try{using var stream=NewFile(DatabasePath,FileShare.ReadWrite);}
            catch(IOException) when(File.Exists(DatabasePath)){}
        }
        CheckFile(DatabasePath);
        foreach(var suffix in new[]{"-journal","-wal","-shm"}){
            var path=DatabasePath+suffix;
            if(File.Exists(path))CheckFile(path);
        }
    }
    // Validate the private root and main DB again before every connection; never recreate at runtime.
    public void ValidateDatabase(){CheckRoot();CheckFile(DatabasePath);}
    public FileStream LockRole(string role){
        if(role is not("bot" or "dot"))throw new InvalidDataException("role");
        var path=Path.Combine(root,role+".lock");
        if(!File.Exists(path)){try{using var stream=NewFile(path,FileShare.None);}catch(IOException) when(File.Exists(path)){}}
        CheckFile(path);return new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
    }
    static FileStream NewFile(string path,FileShare share){
        var o=new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.ReadWrite,Share=share};
        if(!OperatingSystem.IsWindows())o.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
        return new FileStream(path,o);
    }
}

