using System.Text.Json.Nodes;
using Anode.Core.Bridge;

namespace Anode.Core.Layers;

internal sealed record TouchSync(Guid Id,int Participants)
{
    internal static bool Valid(JsonObject v)=>Guid.TryParseExact(v.Str("id"),"N",out var id) && id!=Guid.Empty &&
        v.Int("participants") is >=2 and <=TouchPlan.MaxRegions;
    internal static TouchSync? Read(JsonObject request)
    {
        if(!request.ContainsKey("sync"))return null;
        if(request.Obj("sync") is not { } v || !Valid(v))
            throw new ArgumentException("Use a fresh 32-hex sync.id and 2–45 participants.");
        return new(Guid.ParseExact(v.Str("id")!,"N"),v.Int("participants")!.Value);
    }
}

/// <summary>Optional same-frame DOWN across independent leases. Nothing is submitted
/// until exactly N validated participants arrive. There is no persistent held state.</summary>
internal sealed class TouchBatches<T>(Action<T[]> ready,Action<T> reject,int waitMs=3000)
{
    private sealed class Waiting(int n)
    {
        internal readonly int Count=n;
        internal readonly Dictionary<int,T> Entries=new();
        internal readonly long Created=Environment.TickCount64;
        internal bool Closed;
    }
    private readonly object _gate=new();
    private readonly Dictionary<Guid,Waiting> _groups=[];
    internal void Join(TouchSync key,int slot,T item,CancellationToken cancel)
    {
        lock(_gate)
        {
            if(!_groups.TryGetValue(key.Id,out var batch))
            {
                if(_groups.Count>=1024)
                {
                    foreach(var id in _groups.Where(g=>g.Value.Closed && Environment.TickCount64-g.Value.Created>=60000)
                        .Select(g=>g.Key).ToArray())_groups.Remove(id);
                    if(_groups.Count>=1024){reject(item);return;}
                }
                batch=new(key.Participants);_groups.Add(key.Id,batch);
                _=Expire(batch);
            }
            if(batch.Closed || batch.Count!=key.Participants || batch.Entries.ContainsKey(slot) ||
                Environment.TickCount64-batch.Created>=waitMs || cancel.IsCancellationRequested)
            {
                Close(batch,false);reject(item);return;
            }
            batch.Entries.Add(slot,item);
            if(batch.Entries.Count==batch.Count)Close(batch,true);
            else if(cancel.CanBeCanceled)
                cancel.Register(()=>{lock(_gate)Close(batch,false);});
        }
    }
    private async Task Expire(Waiting batch)
    {
        await Task.Delay(waitMs).ConfigureAwait(false);
        lock(_gate)Close(batch,false);
    }
    private void Close(Waiting batch,bool complete)
    {
        if(batch.Closed)return;
        batch.Closed=true;
        var items=batch.Entries.Values.ToArray();
        batch.Entries.Clear();
        if(complete)ready(items);
        else foreach(var item in items)reject(item);
    }
}
