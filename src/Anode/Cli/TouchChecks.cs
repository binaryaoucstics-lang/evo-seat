using System.Text.Json.Nodes;
using Anode.Core.Agents;
using Anode.Core.Desktop;
using Anode.Core.Layers;
using Anode.Mcp;

namespace Anode.Cli;

internal static class TouchChecks
{
    internal static string Validate()
    {
        static void Check(bool condition, string reason)
        {
            if(!condition)throw new InvalidOperationException(reason);
        }
        static JsonObject Request(params Point[][] tracks) => new() {
            ["windowId"]="w1",["contacts"]=new JsonArray(tracks.Select(path=>(JsonNode)new JsonObject{
                ["points"]=new JsonArray(path.Select(p=>(JsonNode)new JsonObject{["x"]=p.X,["y"]=p.Y}).ToArray())
            }).ToArray())
        };
        Check(!ForegroundHost.Supports("input.touch") && LayerHub.SupportsOperation("input.touch")
            && AgentAccess.RequiresLease("input.touch") && Tools.ActsOnScreen("input.touch")
            && !LayerHub.UsesForeground("input.touch",new()),"Touch has invalid ownership or input gating.");
        var rect=new Rectangle(6400,7200,1600,900);
        var pinch=Request([new(200,450),new(500,450)], [new(1400,450),new(1100,450)]);
        Check(Tools.ValidateArguments("seat_touch",pinch)==null,"Two valid touch paths failed schema validation.");
        var plan=TouchPlan.Read(44,rect,pinch);
        Check(plan.FirstId==221 && plan.Count==2 && plan.At(1,0)==new Point(7800,7650)
            && plan.At(0,plan.Steps)==plan.At(0,plan.Steps+1),"Contact coordinates or release point changed.");
        var ids=new HashSet<int>();
        for(int i=0;i<45;i++)
        {
            var five=TouchPlan.Read(i,rect,Request([new Point(0,0)],[new Point(1,1)],[new Point(2,2)],[new Point(3,3)],[new Point(1599,899)]));
            for(int k=0;k<5;k++) Check(ids.Add(five.FirstId+k),"Duplicate contact ID.");
        }
        Check(ids.Count==225 && ids.Max()<=256,"Touch IDs exceed Win32 bounds.");
        foreach(int n in new[]{1,2,3,4,10,25,76,128})
        {
            var p=Enumerable.Range(0,n).Select(i=>new Point(i*9,(i%2)*50)).ToArray();
            var args=Request(p);args["durationMs"]=4275;
            var a=TouchPlan.Read(0,rect,args);
            var points=Enumerable.Range(0,a.Steps+1).Select(s=>a.At(0,s)).ToHashSet();
            Check(points.All(rect.Contains) && p.All(i=>points.Contains(new Point(i.X+rect.X,i.Y+rect.Y))),"Lost touch waypoint.");
        }
        foreach(var bad in new[]{Request(),Request(Array.Empty<Point>()),Request([new Point(1600,0)]),
            Request([new Point(10,900)]),Request([new Point(-1,0)]),Request(new Point[129]),Request(new Point[6][] {
                [new(2,1)],[new(2,2)],[new(2,3)],[new(2,4)],[new(2,5)],[new(2,6)]})})
            Check(Tools.ValidateArguments("seat_touch",bad)!=null,"Invalid touch passed validation.");
        bool rejected=false;
        try{ TouchPlan.Read(0,rect,Request([new(3,3)],[new(3,3)])); }
        catch(ArgumentException){rejected=true;}
        Check(rejected,"Overlapping fingers accepted.");
        var synced=Request([new Point(45,80)]);
        synced["sync"]=new JsonObject{ ["id"]=Guid.NewGuid().ToString("N"),["participants"]=45 };
        Check(Tools.ValidateArguments("seat_touch",synced)==null && TouchSync.Read(synced)!.Participants==45,"Sync schema rejected.");
        synced["sync"]!["id"]="old";Check(Tools.ValidateArguments("seat_touch",synced)!=null,"Invalid sync ID.");
        int dispatched=0,refused=0;
        var gate=new TouchBatches<int>(a=>dispatched+=a.Length,_=>refused++);
        var group=new TouchSync(Guid.NewGuid(),45);
        foreach(int i in Enumerable.Range(0,44))gate.Join(group,i,i,CancellationToken.None);
        Check(dispatched==0,"Incomplete group started.");
        gate.Join(group,44,44,CancellationToken.None);
        gate.Join(group,1,1,CancellationToken.None);
        Check(dispatched==45 && refused==1,"Group size or replay.");
        using var canceled=new CancellationTokenSource();
        gate.Join(new(Guid.NewGuid(),2),0,0,canceled.Token);
        canceled.Cancel();
        Check(dispatched==45 && refused==2,"Canceled group sent contact.");
        return "45 regions, 225 IDs, pinch, tap, waypoint, input bounds and synchronized batch cancellation";
    }
}
