using System.Text.Json.Nodes;
using Anode.Core.Bridge;
using Anode.Core.Layers;
using Anode.Core.Session;
using Anode.Core.Util;

namespace Anode.Core.Authorization;

internal sealed class AdminManager(Func<string,string,bool,CancellationToken,Task<AdminOwner?>> proof, Action notify)
{
    private readonly object _gate=new();
    private readonly List<AdminTicket> _all=[];
    private readonly SemaphoreSlim _checkingFiles=new(2);

    private static JsonObject Denied(string detail)=>LayerHub.Failure("admin_denied",detail);
    internal AdminTicket[] Items()
    {
        lock(_gate)return _all.AsEnumerable().Reverse().ToArray();
    }

    internal async Task<JsonObject> Handle(JsonObject req,CancellationToken cancel)
    {
        string action=req.Str("action")!, agent=req.Str("agentId")!, token=req.Str("leaseToken")!;
        if(token?.StartsWith("layer_",StringComparison.Ordinal)!=true)
            return Denied("Administrator consent is available only for a current background region.");
        try
        {
            var owner=await proof(agent,token,true,cancel).ConfigureAwait(false);
            if(owner is null)return Denied("Acquire and observe a live, connected background region first.");
            if(action!="request")
            {
                AdminTicket? target;
                lock(_gate)target=_all.FirstOrDefault(t=>t.Envelope.Id==req.Str("requestId") && t.Owner==owner);
                if(target==null)return Denied("No such request for this lease.");
                var result=target.Reply(action,req.Int("step"));
                if(action is "finish" or "cancel")await Drain(target).ConfigureAwait(false);
                return result;
            }

            lock(_gate)if(_all.Any(t=>t.Owner==owner && t.Live))return Denied("End your existing request first.");
            if(!await _checkingFiles.WaitAsync(0,cancel).ConfigureAwait(false))return Denied("Other files are being checked. Try later.");
            AdminPlan plan;
            try {plan=await Task.Run(()=>AdminPlan.Read(req),cancel).ConfigureAwait(false);}
            finally{_checkingFiles.Release();}
            if(await proof(agent,token,true,cancel).ConfigureAwait(false)!=owner)return Denied("The lease changed during verification.");
            var ticket=new AdminTicket(owner,new(Guid.NewGuid().ToString("N"),owner.Agent,checked((int)ChildSession.CurrentSessionId()),
                owner.Session,owner.Host,owner.Slot,owner.Left,owner.Top,Env.Channel,plan));
            lock(_gate)
            {
                if(_all.Any(t=>t.Owner==owner && t.Live))return Denied("End your existing request first.");
                while(_all.Count>=64)
                {
                    int oldest=_all.FindIndex(t=>!t.Live && t.Reviewer is not { IsCompleted:false });
                    if(oldest<0)return Denied("The authorization list is full.");
                    _all.RemoveAt(oldest);
                }
                _all.Add(ticket);
            }
            _=Watch(ticket);
            notify();
            return ticket.Reply("request");
        }
        catch(Exception ex) when(ex is not OperationCanceledException)
        { return Denied(ex is ArgumentException or InvalidDataException ? ex.Message : "The file or lease could not be verified."); }
    }

    private async Task<bool> Current(AdminTicket ticket)
    {
        if(!ticket.Live)return false;
        try
        {
            using var limit=new CancellationTokenSource(3000);
            if(await proof(ticket.Owner.Agent,ticket.Owner.Token,false,limit.Token).ConfigureAwait(false)==ticket.Owner)
                return ticket.Live;
        }
        catch { }
        ticket.Stop("revoked","The seat, client or lease changed.");
        return false;
    }
    private async Task Watch(AdminTicket ticket)
    {
        while(ticket.Live)
        {
            await Task.Delay(800).ConfigureAwait(false);
            if(!await Current(ticket).ConfigureAwait(false))return;
        }
    }

    // Bound exclusively to the user's interactive confirmation. This is intentionally not a pipe operation.
    internal bool Review(AdminTicket ticket)
    {
        lock(_gate)
        {
            if(!_all.Contains(ticket) || _all.Any(t=>t.State is "reviewing" or "starting") || !ticket.BeginReview())return false;
            ticket.Reviewer=Task.Run(async ()=>
            {
                try
                {
                    if(await Current(ticket).ConfigureAwait(false))
                        await AdminReview.Offer(ticket,()=>Current(ticket)).ConfigureAwait(false);
                }
                catch(System.ComponentModel.Win32Exception e) when(e.NativeErrorCode==1223)
                {ticket.Stop("declined","Windows elevation was cancelled.");}
                catch(Exception ex)
                {
                    string fault=$"{ex.GetType().Name} 0x{ex.HResult:X8}";
                    Log.Warn($"admin review closed at {ticket.State} ({fault})");
                    ticket.Stop("revoked",$"The approval window or protected connection closed at {ticket.State} ({fault}).");
                }
                finally{ticket.Stop("revoked","Approval ended.");}
            });
            return true;
        }
    }
    private static async Task Drain(AdminTicket t)
    {
        if(t.Reviewer is { IsCompleted:false } task)
            await Task.WhenAny(task,Task.Delay(4500)).ConfigureAwait(false);
    }
    internal async Task Release(string? agent,string? token)
    {
        foreach(var ticket in Items().Where(t=>t.Owner.Agent==agent && t.Owner.Token==token))
        {
            ticket.Stop();
            await Drain(ticket).ConfigureAwait(false);
        }
    }
    internal void RevokeAll()
    {
        foreach(var ticket in Items())ticket.Stop();
    }
}
