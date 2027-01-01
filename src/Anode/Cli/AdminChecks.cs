using System.Text.Json.Nodes;
using Anode.Core.Agents;
using Anode.Core.Authorization;
using Anode.Core.Bridge;
using Anode.Core.Desktop;
using Anode.Core.Layers;
using Anode.Core.Session;
using Anode.Core.Util;
using Anode.Mcp;

namespace Anode.Cli;

internal static class AdminChecks
{
    private static void Check(bool v,string message)
    {
        if(!v)throw new InvalidOperationException(message);
    }
    private static JsonObject Request(string scope,int n)
    {
        var steps=new JsonArray();
        for(int i=0;i<n;i++)steps.Add(new JsonObject { ["kind"]="verify" });
        return new JsonObject { ["action"]="request",["scope"]=scope,["reason"]="Verify administrator status",["steps"]=steps };
    }
    internal static string Validate()
    {
        Check(AgentAccess.RequiresLease("desktop.admin") && AgentAccess.RequiresLease("admin.probe") &&
            LayerHub.SupportsOperation("desktop.admin") && !ForegroundHost.Supports("desktop.admin"),"Invalid administrative lease gate.");
        bool Valid(JsonObject req)=>Tools.ValidateArguments("seat_admin",req)==null;
        Check(Valid(Request("once",1)) && Valid(Request("task",8)) && !Valid(Request("task",9)) &&
            !Valid(Request("once",2)) && !Valid(Request("task",0)) && !Valid(Request("always",1)),"Invalid plan sizes.");
        foreach(string field in new[]{"approved","agentId","leaseToken","program","commandLine","expiresInMs","step","requestId"})
        {
            var q=Request("once",1);q[field]="1";Check(!Valid(q),"Untrusted request extension accepted.");
        }
        foreach(string field in new[]{"path","args","runas","pid","desktop","secret"})
        {
            var q=Request("task",1);q["steps"]![0]![field]="1";Check(!Valid(q),"Untrusted verify extension accepted.");
        }
        foreach(string s in new[]{"","ok\nSpoofed text","ok\u202eexe","ok\u2028new",new string('x',241)})
        {
            var q=Request("once",1);q["reason"]=s;Check(!Valid(q),"Unsafe prompt accepted.");
        }
        foreach(string p in new[]{@"C:\Temp\app.exe",@"C:\Windows\System32\cmd.exe",@"\\server\share\a.exe",@"\\?\C:\a.exe",
            "app.exe","https://invalid",Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"pwsh.exe"),
            @"C:\Program Files\a.exe:b.exe",@"C:\Program Files\..\other.exe",@"C:\Program Files\app.exe -s"})
            Check(ApprovedFile.PathProblem("program",p)!=null,"Unsafe program path accepted.");
        Check(ApprovedFile.PathProblem("install",@"C:\My App\installer.msi")==null &&
            ApprovedFile.PathProblem("install",@"\\local\share\installer.msi")!=null &&
            ApprovedFile.PathProblem("install",@"C:\My App\installer.msi:fake.msi")!=null,"Unsafe installer path accepted.");
        var f=Path.Combine(Path.GetTempPath(),$"evo-unsigned-{Guid.NewGuid():N}.msi");
        try
        {
            File.WriteAllText(f,"read-only verification only");
            try{using var a=ApprovedFile.Open("install",f);throw new InvalidOperationException("Unsigned file accepted.");}
            catch(InvalidDataException){}
            try{using var a=ApprovedFile.Open("install",f,new("install",f,new string('0',64),"fake"));throw new InvalidOperationException("Changed file accepted.");}
            catch(InvalidDataException e){Check(e.Message.Contains("changed"),"File change wasn't detected.");}
        }
        finally{File.Delete(f);}
        Check(AdminWire.SameImage(Environment.ProcessId) && AdminWire.Elevated(Environment.ProcessId)==Preconditions.IsElevated(),
            "Self process identity mismatch.");
        return "closed schema, lease, path, unsigned and changed targets, process identity";
    }

    internal static ApprovalEnvelope Sample(string scope="task",int count=2)=>new(Guid.NewGuid().ToString("N"),
        "test-client",1,2,99,44,6400,7200,Env.Channel,AdminPlan.Read(Request(scope,count)));
    private static readonly AdminOwner Owner=new("test-client","layer_test",2,99,44,6400,7200,7,123);
    internal static string Lifecycle()
    {
        long now=1000;
        bool Good(JsonObject j)=>j.Bool("ok")==true;
        var t=new AdminTicket(Owner,Sample(),()=>now);
        Check(!Good(t.Reply("approve")) && !Good(t.Reply("run",1)),"Client approved itself.");
        Check(t.BeginReview() && !t.BeginReview() && !Good(t.Reply("run",1)),"Review was reusable.");
        Check(t.Receive(new("consent"))==AdminOrder.Wait && t.Receive(new("idle"))==AdminOrder.Wait,"Invalid handshake.");
        for(int i=1;i<=2;i++)
        {
            Check(!Good(t.Reply("run",i+1)) && !Good(t.Reply("run",i-1)),"Out-of-order operation accepted.");
            int accepted=0;
            Parallel.For(0,30,_=>{if(Good(t.Reply("run",i)))Interlocked.Increment(ref accepted);});
            Check(accepted==1 && t.Receive(new("idle"))==new AdminOrder("prepare",i),"Duplicate submission accepted.");
            Check(t.Receive(new("busy",i))==AdminOrder.Wait && t.Receive(new("ready",i))==new AdminOrder("go",i)
                && !Good(t.Reply("run",i)),"Duplicate dispatch accepted.");
            t.Receive(new("receipt",i,"ok"));
        }
        Check(t.State=="completed" && !t.Live && t.Reply("status").Obj("result")!["receipts"]!.AsArray().Count==2,"Missing receipts.");
        var old=new AdminTicket(Owner,Sample("once",1),()=>now);
        now+=AdminTicket.ReviewMs;
        Check(!old.BeginReview() && old.State=="expired","Stale approval accepted.");
        var timeout=new AdminTicket(Owner,Sample(),()=>now);
        timeout.BeginReview();timeout.Receive(new("consent"));timeout.Receive(new("idle"));
        now+=AdminTicket.TaskMs;
        Check(!Good(timeout.Reply("run",1)) && !timeout.Live,"Task timeout failed.");
        foreach(string action in new[]{"cancel","finish"})
        {
            var closed=new AdminTicket(Owner,Sample(),()=>now);
            closed.BeginReview();closed.Receive(new("consent"));closed.Receive(new("idle"));closed.Reply("run",1);closed.Receive(new("idle"));
            Check(Good(closed.Reply(action)) && closed.Receive(new("ready",1))==AdminOrder.Stop && !closed.Live,"Revoked plan dispatched.");
        }
        var refused=new AdminTicket(Owner,Sample());
        refused.BeginReview();refused.Receive(new("declined"));
        Check(!refused.Live && refused.State=="declined","Decision was ignored.");
        var replay=new AdminTicket(Owner,Sample());
        replay.BeginReview();replay.Receive(new("consent"));replay.Receive(new("idle"));
        replay.Reply("run",1);replay.Receive(new("idle"));replay.Receive(new("ready",1));
        Check(replay.Receive(new("ready",1))==AdminOrder.Stop && !replay.Live,"Repeated ready was accepted.");
        return "once and task authorization, concurrent replay, ordered dispatch, refusal, expiry, cancellation and receipts";
    }
    // Diagnostic used by the background MCP integration test only. Never elevates.
    // All arguments are fixed except the random log correlation ID.
    internal static int CheckPlacement(string[] args)
    {
        try
        {
            if (Preconditions.IsElevated() || args.Length != 2 || !Guid.TryParseExact(args[1],"N",out _) ||
                args[0] is not ("parent" or "child")) return 5;
            Seat.SeatHost.VerifyCurrentSession();
            if (!Seat.SeatDesktop.IsActive()) return 5;
            if (args[0]=="parent")
            {
                int pid=Seat.SeatDesktop.StartOnSeat(["__placement-smoke","child",args[1]]);
                using var check=System.Diagnostics.Process.GetProcessById(pid);
                if (!check.WaitForExit(8000)) return 5;
                return check.ExitCode;
            }
            Seat.SeatDesktop.VerifyHostDesktop();
            Log.Info($"placement verified {args[1]} session={ChildSession.CurrentSessionId()} desktop={Seat.SeatDesktop.FullName} elevated=false");
            return 0;
        }
        catch {return 5;}
    }

    internal static async Task<string> Transport()
    {
        string key=Guid.NewGuid().ToString("N");
        using var server=AdminWire.Listen(key);
        var pending=AdminWire.Accept(server,Environment.ProcessId,(int)ChildSession.CurrentSessionId(),false,4000);
        using var client=new System.IO.Pipes.NamedPipeClientStream(".","EVO-Seat-approval-"+key,System.IO.Pipes.PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.Asynchronous,System.Security.Principal.TokenImpersonationLevel.Identification);
        await client.ConnectAsync(3000);
        await pending;
        var envelope=Sample();
        await AdminWire.Send(server,envelope);
        var decoded=await AdminWire.Read<ApprovalEnvelope>(client);
        decoded.Validate();
        Check(decoded.Id==envelope.Id && decoded.Plan.Steps.Length==2 && AdminWire.Fingerprint(decoded)==AdminWire.Fingerprint(envelope)
            && AdminWire.Fingerprint(decoded)!=AdminWire.Fingerprint(envelope with {Slot=3}),"Authorization frame changed.");
        await AdminWire.Send(client,new AdminOrder("go",1));
        Check(await AdminWire.Read<AdminOrder>(server)==new AdminOrder("go",1),"Command frame changed.");
        await client.WriteAsync(new byte[]{255,255,255,255});
        try{await AdminWire.Read<AdminOrder>(server);throw new InvalidOperationException("Invalid frame size accepted.");}
        catch(InvalidDataException){}
        return "separate one-client local approval pipe, PID, bounded frames and immutable plan round-trip";
    }
}
