using System.Diagnostics;
using System.IO.Pipes;
using Anode.Core.Launch;
using Anode.Core.Session;
using Anode.Core.Util;
using Anode.Seat;

namespace Anode.Core.Authorization;

internal static class AdminReview
{
    // A local user decision precedes Windows runas. The relay binds to that exact reviewed plan.
    internal static async Task Offer(AdminTicket ticket,Func<Task<bool>> current)
    {
        if(!SeatDesktop.IsInteractiveDefault() || Native.Native.WTSGetActiveConsoleSessionId()!=ticket.Envelope.OwnerSession)
            throw new UnauthorizedAccessException();
        string key=Guid.NewGuid().ToString("N");
        using var pipe=AdminWire.Listen(key);
        var start=new ProcessStartInfo(Env.ExecutablePath){ UseShellExecute=true,Verb="runas",WorkingDirectory=AppContext.BaseDirectory };
        foreach(string s in new[]{"--channel",Env.Channel,"__admin-review",Environment.ProcessId.ToString(),key,AdminWire.Fingerprint(ticket.Envelope)})
            start.ArgumentList.Add(s);
        using var reviewer=Process.Start(start)??throw new InvalidOperationException();
        await AdminWire.Accept(pipe,reviewer.Id,ticket.Envelope.OwnerSession,false,12_000).ConfigureAwait(false);
        if(reviewer.HasExited || !await current().ConfigureAwait(false))return;
        await AdminWire.Send(pipe,ticket.Envelope).ConfigureAwait(false);
        while(true)
        {
            var ev=await AdminWire.Read<AdminEvent>(pipe,12_000).ConfigureAwait(false);
            if(ev.State is "ready" or "consent" || ev.State=="idle" && ticket.State=="queued")
                await current().ConfigureAwait(false);
            var order=ticket.Receive(ev);
            await AdminWire.Send(pipe,order).ConfigureAwait(false);
            if(order.Action=="stop")
            {
                try{await reviewer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);}catch(TimeoutException){}
                return;
            }
        }
    }

    internal static int Run(string[] args)
    {
        if(args.Length!=3 || !Preconditions.IsElevated() || !AdminWire.Elevated(Environment.ProcessId) ||
            ChildSession.CurrentSessionId()!=Native.Native.WTSGetActiveConsoleSessionId() ||
            !SeatDesktop.IsInteractiveDefault())return 5;
        try
        {
            using var pipe=AdminWire.Join(args[..2],false);
            var env=AdminWire.Read<ApprovalEnvelope>(pipe).GetAwaiter().GetResult();
            env.Validate();
            if(!Connected(env) || AdminWire.Fingerprint(env)!=args[2])return 5;
            try
            {
                if(Exchange(pipe,new("consent")).GetAwaiter().GetResult().Action!="wait")return 5;
                return Relay(pipe,env).GetAwaiter().GetResult();
            }
            catch(Exception e)
            {
                Exchange(pipe,new("failed",Detail:"The approved worker could not continue in the background session ("+
                    e.GetType().Name+$" 0x{e.HResult:X8}).")).GetAwaiter().GetResult();return 5;
            }
        }
        catch{return 5;}
    }

    private static bool Connected(ApprovalEnvelope e)=>e.OwnerSession==ChildSession.CurrentSessionId() &&
        e.OwnerSession==Native.Native.WTSGetActiveConsoleSessionId() && e.Session==ChildSession.TryGetId() &&
        ChildSession.ProcessInSession(e.Host,(uint)e.Session) && AdminWire.SameImage(e.Host);

    private static async Task<AdminOrder> Exchange(Stream daemon,AdminEvent ev)
    {
        await AdminWire.Send(daemon,ev).ConfigureAwait(false);
        return await AdminWire.Read<AdminOrder>(daemon).ConfigureAwait(false);
    }

    private static async Task<int> Relay(Stream daemon,ApprovalEnvelope e)
    {
        long deadline=Environment.TickCount64+AdminTicket.TaskMs;
        string key=Guid.NewGuid().ToString("N");
        using var worker=AdminWire.Listen(key);
        // Only this fixed, authenticated role may cross into the already verified child session.
        // No path, arguments or elevated instructions from an agent are passed to the scheduler.
        var start=Task.Run(async ()=>{
            if(!Connected(e))throw new UnauthorizedAccessException();
            SeatLauncher.LaunchInSession((uint)e.Session,Env.ExecutablePath,
                $"--channel {Env.Channel} __admin-transfer {Environment.ProcessId} {key}",AppContext.BaseDirectory,
                elevated:true,purpose:"user-approved EVO Seat operation in the background region");
            await AdminWire.Accept(worker,null,e.Session,true,12_000).ConfigureAwait(false);
        });
        while(!start.IsCompleted)
        {
            if(Environment.TickCount64>deadline || (await Exchange(daemon,new("starting")).ConfigureAwait(false)).Action!="wait")
                return 5;
            await Task.Delay(220).ConfigureAwait(false);
        }
        await start.ConfigureAwait(false);
        if(!Connected(e))return 5;
        await AdminWire.Send(worker,e).ConfigureAwait(false);
        int next=1,prepared=0,dispatched=0;
        while(true)
        {
            var ev=await AdminWire.Read<AdminEvent>(worker).ConfigureAwait(false);
            if(ev.State is not ("ready" or "receipt" or "failed" or "busy" or "idle"))return 5;
            if(ev.State=="receipt")
            {
                if(ev.Step!=dispatched || ev.Step!=next)return 5;
                next++;dispatched=0;prepared=0;
            }
            var cmd=await Exchange(daemon,ev).ConfigureAwait(false);
            if(cmd.Action=="stop")
            {
                await AdminWire.Send(worker,AdminOrder.Stop).ConfigureAwait(false);
                try{await AdminWire.Read<AdminEvent>(worker,2000).ConfigureAwait(false);}catch(IOException){}
                return 0;
            }
            if(Environment.TickCount64>=deadline || !Connected(e) || !SeatDesktop.IsActive("Default"))return 5;
            if(cmd.Action=="prepare" && ev.State=="idle" && prepared==0 && cmd.Step==next && next<=e.Plan.Steps.Length)prepared=next;
            else if(cmd.Action=="go" && ev.State=="ready" && ev.Step==next && cmd.Step==next && prepared==next && dispatched==0)dispatched=next;
            else if(cmd.Action!="wait")return 5;
            await AdminWire.Send(worker,cmd).ConfigureAwait(false);
        }
    }
}
