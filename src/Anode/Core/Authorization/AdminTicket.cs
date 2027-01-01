using System.Text.Json.Nodes;
using Anode.Core.Bridge;
using Anode.Core.Layers;

namespace Anode.Core.Authorization;

internal sealed record AdminOwner(string Agent,string Token,int Session,int Host,int Slot,int Left,int Top,int Client,long Started);
internal sealed record AdminOrder(string Action,int Step=0)
{
    internal static readonly AdminOrder Stop = new("stop");
    internal static readonly AdminOrder Wait = new("wait");
}
internal sealed record AdminEvent(string State,int Step=0,string? Detail=null,int? Pid=null,int? ExitCode=null);

/// <summary>In-memory, bounded, non-transferable consent. A run is accepted exactly once.
/// The worker first pins the file, then needs a second live lease check before launch.</summary>
internal sealed class AdminTicket
{
    internal const int ReviewMs=120_000, TaskMs=600_000;
    internal readonly ApprovalEnvelope Envelope;
    internal readonly AdminOwner Owner;
    private readonly Func<long> _now;
    private readonly object _gate=new();
    private readonly List<AdminEvent> _receipts=new();
    private string _state="pending";
    private string? _notice;
    private long _end;
    private bool _hasProgram;
    internal Task? Reviewer;
    internal AdminTicket(AdminOwner owner,ApprovalEnvelope envelope,Func<long>? now=null)
    {
        envelope.Validate();
        if(owner.Agent!=envelope.Agent || owner.Session!=envelope.Session || owner.Host!=envelope.Host ||
            owner.Slot!=envelope.Slot || owner.Left!=envelope.Left || owner.Top!=envelope.Top)
            throw new InvalidDataException("The plan does not belong to this lease.");
        Owner=owner;Envelope=envelope;
        _now=now ?? (()=>Environment.TickCount64);
        _end=_now()+ReviewMs;
    }

    internal long RemainingMs {get{lock(_gate){Expire();return Open?Math.Max(0,_end-_now()):0;}}}
    internal bool Live {get{lock(_gate){Expire();return Open;}}}
    internal string State {get{lock(_gate){Expire();return _state;}}}
    private bool Open => _state is "pending" or "reviewing" or "starting" or "approved" or "queued"
        or "preparing" or "running" or "holding";
    private void Expire()
    {
        if(Open && _now()>=_end)End("expired","Approval expired.");
    }
    private void End(string state,string? note)
    {
        if(!Open)return;
        if(_state=="running")
            note=(note+" A dispatched action may have taken effect. Check it manually. Never replay it automatically.").Trim();
        _state=state;_notice=note;
    }
    internal void Stop(string state="revoked",string? note=null)
    {
        lock(_gate)End(state,note);
    }
    internal bool BeginReview()
    {
        lock(_gate)
        {
            Expire();
            if(_state!="pending")return false;
            _state="reviewing";
            return true;
        }
    }
    // Called only on the dedicated pipe from the user-reviewed, elevated process.
    internal AdminOrder Receive(AdminEvent ev)
    {
        lock(_gate)
        {
            Expire();
            if(!Open)return AdminOrder.Stop;
            int n=_receipts.Count+1;
            switch(ev.State)
            {
                case "review" when _state=="reviewing": return AdminOrder.Wait;
                case "declined" when _state=="reviewing": End("declined","The user declined.");return AdminOrder.Stop;
                case "consent" when _state=="reviewing":
                    _end=_now()+TaskMs;_state="starting";return AdminOrder.Wait;
                case "starting" when _state=="starting": return AdminOrder.Wait;
                case "idle" when _state=="starting":_state="approved";return AdminOrder.Wait;
                case "idle" when _state is "holding" or "approved": return AdminOrder.Wait;
                case "idle" when _state=="queued":
                    _state="preparing";return new("prepare",n);
                case "busy" when ev.Step==n && _state is "running" or "preparing":return AdminOrder.Wait;
                case "ready" when ev.Step==n && _state=="preparing":
                    _state="running";return new("go",n);
                case "receipt" when ev.Step==n && _state=="running":
                    _receipts.Add(ev);
                    _hasProgram|=Envelope.Plan.Steps[n-1].Kind=="program";
                    _state=n<Envelope.Plan.Steps.Length ? "approved" : _hasProgram ? "holding" : "completed";
                    return Open ? AdminOrder.Wait : AdminOrder.Stop;
                case "failed":
                    if(ev.Step==n && _state is "running" or "preparing")_receipts.Add(ev);
                    End("failed",ev.Detail??"The administrator operation failed.");
                    return AdminOrder.Stop;
                default:
                    End("failed","Unexpected authorization state. The plan was revoked.");
                    return AdminOrder.Stop;
            }
        }
    }

    internal JsonObject Reply(string action,int? step=null)
    {
        lock(_gate)
        {
            Expire();
            switch(action)
            {
                case "run":
                    if(_state!="approved" || step!=_receipts.Count+1 || step>Envelope.Plan.Steps.Length)
                        return LayerHub.Failure("admin_denied","Check status. Only the next approved step can be submitted once.");
                    _state="queued";break;
                case "cancel":End("cancelled","The client cancelled the plan.");break;
                case "finish":End("finished","Remaining operations were revoked.");break;
                case "request":case "status":break;
                default:return LayerHub.Failure("invalid_arguments","Unknown approval action.");
            }
            var log=new JsonArray();
            foreach(var e in _receipts)log.Add(new JsonObject { ["step"]=e.Step,["kind"]=Envelope.Plan.Steps[e.Step-1].Kind,
                ["result"]=e.State,["detail"]=e.Detail,["pid"]=e.Pid,["exitCode"]=e.ExitCode });
            return JsonLine.Ok(new JsonObject {
                ["requestId"]=Envelope.Id,["scope"]=Envelope.Plan.Scope,["state"]=_state,
                ["slot"]=Envelope.Slot,["session"]=Envelope.Session,["stepCount"]=Envelope.Plan.Steps.Length,
                ["nextStep"]=_state=="approved" ? _receipts.Count+1 : null,["receipts"]=log,
                ["remainingMs"]=Open ? Math.Max(0,_end-_now()) : 0,["leaseRequired"]=true,
                ["note"]=_notice??(_state switch {
                    "pending"=>"EVO Seat opened the approval window. Only the user may confirm. Pending requests are also in the system tray.",
                    "holding"=>"All steps dispatched. Finish to close owned programs and end this authorization.",
                    "approved"=>"Use run with nextStep. Do not repeat a dispatched step.",
                    "queued" or "preparing" or "running"=>"Accepted. Poll status for the result. Do not retry.",
                    _=>null })
            });
        }
    }
}
