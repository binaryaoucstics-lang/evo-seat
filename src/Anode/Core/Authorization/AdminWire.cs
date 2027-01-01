using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anode.Core.Session;
using Anode.Core.Util;
using Microsoft.Win32.SafeHandles;

namespace Anode.Core.Authorization;

/// <summary>Private, single-connection exchange. No changes to normal seat pipes.
/// Caller IDs come from the kernel. The review process never delegates its token.</summary>
internal static class AdminWire
{
    private const int Limit=65536;
    private static readonly JsonSerializerOptions Options=new() {
        MaxDepth=8, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow
    };
    private static string Name(string key)=>"EVO-Seat-approval-"+key;
    internal static string Fingerprint(ApprovalEnvelope env)=>Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(env,Options)));

    internal static NamedPipeServerStream Listen(string key)
    {
        using var identity=WindowsIdentity.GetCurrent();
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(identity.User!,PipeAccessRights.FullControl,AccessControlType.Allow));
        acl.SetOwner(identity.User!);
        return NamedPipeServerStreamAcl.Create(Name(key),PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,8192,8192,acl);
    }

    internal static async Task Accept(NamedPipeServerStream pipe,int? expected,int session,bool high,int timeout)
    {
        using var c=new CancellationTokenSource(timeout);
        await pipe.WaitForConnectionAsync(c.Token).ConfigureAwait(false);
        if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out int pid) || expected.HasValue && pid!=expected ||
            !ChildSession.ProcessInSession(pid,(uint)session) || !SameImage(pid) || high && !Elevated(pid))
            throw new UnauthorizedAccessException("The review client could not be verified.");
    }
    internal static NamedPipeClientStream Join(string[] args,bool needElevatedPeer)
    {
        if(args.Length!=2 || !int.TryParse(args[0],out int expected) || expected<=0 ||
            !Guid.TryParseExact(args[1],"N",out _))throw new InvalidDataException("Invalid review identity.");
        var pipe=new NamedPipeClientStream(".",Name(args[1]),PipeDirection.InOut,
            PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
        try
        {
            pipe.Connect(4000);
            if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out int pid) || pid!=expected ||
                !ChildSession.ProcessInSession(pid,Native.Native.WTSGetActiveConsoleSessionId()) ||
                !SameImage(pid) || needElevatedPeer && !Elevated(pid))
                throw new UnauthorizedAccessException("The approval owner could not be verified.");
            if(!needElevatedPeer)
            {
                // A same-image CLI caller is not an approval authority. Cross-check
                // the well-known control server without sending it any operation.
                using var owner=new NamedPipeClientStream(".",Env.ControlPipe,PipeDirection.InOut,
                    PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
                owner.Connect(2500);
                if(!GetNamedPipeServerProcessId(owner.SafePipeHandle,out var daemon) || daemon!=expected)
                    throw new UnauthorizedAccessException("Only the active user-facing EVO Seat daemon may issue a plan.");
            }
            return pipe;
        }
        catch {pipe.Dispose();throw;}
    }

    internal static bool SameImage(int pid)
    {
        using var p=OpenProcess(0x1000,false,pid); // PROCESS_QUERY_LIMITED_INFORMATION
        int size=32768;
        var name=new StringBuilder(size);
        return !p.IsInvalid && QueryFullProcessImageNameW(p,0,name,ref size) &&
            string.Equals(name.ToString(),Env.ExecutablePath,StringComparison.OrdinalIgnoreCase);
    }
    internal static bool Elevated(int pid)
    {
        using var p=OpenProcess(0x1000,false,pid);
        if(p.IsInvalid || !OpenProcessToken(p,8,out var token))return false;
        using(token)
        {
            using var me=WindowsIdentity.GetCurrent();
            using var other=new WindowsIdentity(token.DangerousGetHandle());
            return me.User==other.User && GetTokenInformation(token,20,out int elevated,4,out _) && elevated!=0;
        }
    }

    internal static async Task Send<T>(Stream pipe,T value)
    {
        byte[] data=JsonSerializer.SerializeToUtf8Bytes(value,Options);
        if(data.Length is <=0 or >Limit)throw new InvalidDataException();
        using var timeout=new CancellationTokenSource(4000);
        byte[] length=new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length,data.Length);
        await pipe.WriteAsync(length,timeout.Token).ConfigureAwait(false);
        await pipe.WriteAsync(data,timeout.Token).ConfigureAwait(false);
        await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
    }
    internal static async Task<T> Read<T>(Stream pipe,int milliseconds=5000)
    {
        using var timeout=new CancellationTokenSource(milliseconds);
        byte[] length=new byte[4];
        await pipe.ReadExactlyAsync(length,timeout.Token).ConfigureAwait(false);
        int n=BinaryPrimitives.ReadInt32LittleEndian(length);
        if(n is <=0 or >Limit)throw new InvalidDataException();
        byte[] data=new byte[n];
        await pipe.ReadExactlyAsync(data,timeout.Token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(data,Options)??throw new InvalidDataException();
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access,bool inherit,int pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle p,int flags,StringBuilder text,ref int n);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle p,int access,out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token,int kind,out int data,int size,out int taken);
}
