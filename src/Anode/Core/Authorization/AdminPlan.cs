using System.Globalization;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Anode.Core.Bridge;
using Anode.Core.Layers;
using Anode.Core.Util;

namespace Anode.Core.Authorization;

/// <summary>A finite, immutable, ordered list. No shell, environment, working directory,
/// command-line arguments, PID, lease identity, or approval result is supplied by an agent.</summary>
internal sealed record AdminStep(string Kind, string? Path, string? Hash, string? Publisher);
internal sealed record AdminPlan(string Scope, string Reason, AdminStep[] Steps)
{
    internal const int Limit=8;
    internal static bool Clean(string? s, int max) => !string.IsNullOrWhiteSpace(s) && s.Length<=max &&
        s.All(c=>!char.IsControl(c) && char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator));

    internal static string? Problem(JsonObject a)
    {
        string? action=a.Str("action");
        if(action=="request")
        {
            if(a.ContainsKey("requestId")||a.ContainsKey("step"))return "Request a new plan without requestId or step.";
            if(a.Str("scope") is not ("once" or "task"))return "Choose once or task explicitly.";
            if(!Clean(a.Str("reason"),240))return "Provide a short reason for the user (1–240 printable characters).";
            if(a["steps"] is not JsonArray list || list.Count is <1 or >Limit)return "List 1–8 exact operations.";
            if(a.Str("scope")=="once" && list.Count!=1)return "One-time consent covers exactly one operation.";
            foreach(var node in list)
            {
                if(node is not JsonObject s || s.Str("kind") is not ("verify" or "program" or "install"))return "Invalid administrative operation.";
                if(s.Str("kind")=="verify")
                {
                    if(s.ContainsKey("path"))return "Verification takes no path.";
                }
                else if(ApprovedFile.PathProblem(s.Str("kind")!,s.Str("path")) is { } problem)return problem;
            }
            return null;
        }
        if(action is not ("status" or "run" or "cancel" or "finish"))return "Invalid admin action.";
        if(a.ContainsKey("scope")||a.ContainsKey("reason")||a.ContainsKey("steps"))return "Approved plans cannot be edited. Cancel and request a new plan.";
        if(a.Str("requestId") is not { } id || !Guid.TryParseExact(id,"N",out _))return "Pass the exact requestId from this lease.";
        if((action=="run")!=a.ContainsKey("step"))return "Only run requires a one-based step number.";
        return null;
    }

    public static AdminPlan Read(JsonObject a)
    {
        if(Problem(a)!=null || a.Str("action")!="request")throw new ArgumentException("Invalid administrative plan.");
        var steps=a["steps"]!.AsArray().OfType<JsonObject>().Select(s=>{
            if(s.Str("kind")=="verify")return new AdminStep("verify",null,null,null);
            using var f=ApprovedFile.Open(s.Str("kind")!,s.Str("path")!);
            return f.Step;
        }).ToArray();
        return new(a.Str("scope")!,a.Str("reason")!,steps);
    }

    public void Validate()
    {
        if(Scope is not ("once" or "task") || !Clean(Reason,240) || Steps==null || Steps.Length is <1 or >Limit ||
            Scope=="once" && Steps.Length!=1)throw new InvalidDataException("Invalid authorization scope.");
        foreach(var s in Steps)
        {
            if(s is null)throw new InvalidDataException();
            if(s.Kind=="verify" && s.Path==null && s.Hash==null && s.Publisher==null)continue;
            if(s.Kind is not ("program" or "install") || ApprovedFile.PathProblem(s.Kind,s.Path)!=null ||
                s.Hash is not { Length:64 } || !s.Hash.All(char.IsAsciiHexDigit) || !Clean(s.Publisher,256))
                throw new InvalidDataException("An administrative target is invalid.");
        }
    }

    public void VerifyFiles()
    {
        Validate();
        foreach(var step in Steps)
            if(step.Kind!="verify")using(ApprovedFile.Open(step.Kind,step.Path!,step)){}
    }
}

internal sealed record ApprovalEnvelope(string Id, string Agent, int OwnerSession, int Session, int Host, int Slot,
    int Left, int Top, string Channel, AdminPlan Plan)
{
    internal void Validate()
    {
        if(!Guid.TryParseExact(Id,"N",out _) || !Agents.AgentAccess.ValidId(Agent) ||
            Session<=0 || OwnerSession<=0 || Host<=0 || Session==OwnerSession || Slot is <0 or >=TouchPlan.MaxRegions ||
            Left is <0 or >6400 || Top is <0 or >7200 || Left%LayerHub.RegionWidth!=0 || Top%LayerHub.RegionHeight!=0 ||
            Channel!=Env.Channel || Plan is null)
            throw new InvalidDataException("Invalid seat or owner for this request.");
        Plan.Validate();
    }
}

internal sealed class ApprovedFile : IDisposable
{
    private readonly FileStream _lock;
    public AdminStep Step {get;}
    private ApprovedFile(FileStream stream,AdminStep step){_lock=stream;Step=step;}
    public void Dispose()=>_lock.Dispose();

    internal static string? PathProblem(string kind,string? p)
    {
        const string reason="Select a canonical absolute path on a local drive. Use an installed signed EXE under Program Files or a signed MSI.";
        if(kind is not ("program" or "install") || !AdminPlan.Clean(p,248) || p!.Length<4 || !char.IsAsciiLetter(p[0]) ||
            p[1]!=':' || p[2]!='\\' || p.AsSpan(2).IndexOf(':')>=0 || p.Contains('/') || p.Contains('"') ||
            p.IndexOfAny(['*','?','|','<','>','%'])>=0 || p.Split('\\').Any(v=>v.EndsWith('.')||v.EndsWith(' ')))return reason;
        try
        {
            if(!Path.GetFullPath(p).Equals(p,StringComparison.OrdinalIgnoreCase))return reason;
            if(!Path.GetExtension(p).Equals(kind=="install"?".msi":".exe",StringComparison.OrdinalIgnoreCase))return reason;
            if(kind=="program")
            {
                string[] directories=[Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
                if(!directories.Any(d=>d.Length>3 && p.StartsWith(d+"\\",StringComparison.OrdinalIgnoreCase)))return reason;
                string exe=Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
                if(exe is "cmd" or "powershell" or "pwsh" or "mshta" or "wscript" or "cscript" or "rundll32" or "msiexec"
                    or "regsvr32" or "reg" or "msbuild" or "dotnet" or "node" or "bash" or "wsl" or "wt" or "windowsterminal"
                    or "python" or "pythonw" or "py" or "evo-seat" or "anode")return "Command hosts and the seat itself are not supported.";
            }
            return null;
        }
        catch(Exception e) when(e is ArgumentException or IOException or NotSupportedException){return reason;}
    }

    internal static ApprovedFile Open(string kind,string path,AdminStep? expected=null)
    {
        if(PathProblem(kind,path) is { } why)throw new ArgumentException(why);
        if(new DriveInfo(path[..3]).DriveType!=DriveType.Fixed)throw new InvalidDataException("Use a local fixed drive.");
        var file=new FileInfo(path);
        for(DirectoryInfo? directory=file.Directory;directory!=null;directory=directory.Parent)
            if((directory.Attributes & FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Links or junctions are not allowed.");
        if(!file.Exists || (file.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Select an existing local file without links.");
        var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        try
        {
            if(stream.Length is <=0 or >2147483648L)throw new InvalidDataException("Approved files must be 1 byte to 2 GiB.");
            var canonical=new System.Text.StringBuilder(1024);
            uint length=GetFinalPathNameByHandle(stream.SafeFileHandle,canonical,1024,0);
            if(length==0 || length>=1024 || !canonical.ToString().Equals(@"\\?\"+path,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("File identity could not be confirmed.");
            string hash=Convert.ToHexString(SHA256.HashData(stream));
            if(expected!=null && expected.Hash!=hash)throw new InvalidDataException("The target changed after review.");
            string publisher=Signature.Verify(path,stream.SafeFileHandle.DangerousGetHandle());
            var step=new AdminStep(kind,path,hash,publisher);
            if(expected!=null && expected!=step)throw new InvalidDataException("The approved identity changed.");
            return new ApprovedFile(stream,step);
        }
        catch{stream.Dispose();throw;}
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h,System.Text.StringBuilder name,uint size,uint flags);
}
