using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using Anode.Core.Bridge;
using Anode.Core.Desktop;
using Anode.Core.Session;
using Anode.Seat;

namespace Anode.Core.Layers;

/// <summary>One input source for the hidden child session, up to five contacts per lease.
/// Every frame includes all active contacts. A lease keeps its shared input turn until UP.</summary>
internal sealed class TouchFrames
{
    private const uint Down=0x10006, Move=0x20006, Up=0x40000, Canceled=0x8000;
    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        public uint type,id,frame,flags;
        public IntPtr source,target;
        public Point point,himetric,raw,rawHimetric;
        public uint time,history;
        public int inputData;
        public uint keyStates;
        public ulong performance;
        public uint button;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Contact
    {
        public PointerInfo pointer;
        public uint touchFlags,touchMask;
        public int left,top,right,bottom,rawLeft,rawTop,rawRight,rawBottom;
        public uint orientation,pressure;
    }
    [DllImport("user32.dll",SetLastError=true)]
    private static extern bool InitializeTouchInjection(uint maxCount,uint feedback);
    [DllImport("user32.dll",SetLastError=true)]
    private static extern bool InjectTouchInput(uint count, [In] Contact[] contacts);
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();

    internal static readonly TouchFrames Shared = new();
    private readonly object _gate=new();
    private readonly Queue<Gesture[]> _incoming=new();
    private readonly AutoResetEvent _wake=new(false);
    private readonly TouchBatches<Gesture> _batches;
    private TouchFrames() => _batches=new(Enqueue,g=>g.Done.TrySetResult(Denied("sync_incomplete",
        "The synchronized group did not assemble or used a repeated ID. No contact was sent.",false)));
    private bool _running, _fault;
    private static JsonObject Denied(string code,string message,bool started)
    {
        var denied=LayerHub.Failure(code,message);
        denied["started"]=started;
        return denied;
    }
    internal Task<JsonObject> Submit(int slot, LayerWindows windows, WindowTarget target,
        Size screen, JsonObject request, CancellationToken cancel)
    {
        TouchPlan plan;
        TouchSync? sync;
        try
        {
            sync=TouchSync.Read(request);
            plan=TouchPlan.Read(slot,windows.Bounds,request);
            if (!windows.TouchHits(target,plan.Paths.SelectMany(path=>path)))
                return Task.FromResult(Denied("layer_target","Every point must hit the exact owned window. No contact was sent.",false));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return Task.FromResult(Denied("layer_target",e.Message+" No touch was sent.",false)); }
        var g=new Gesture(plan,windows,target,screen,cancel){Group=sync?.Id};
        if(sync==null)Enqueue([g]);
        else _batches.Join(sync,slot,g,cancel);
        // Do not release the layer gate upon cancellation until the pump has released the contacts.
        return g.Done.Task;
    }

    private void Enqueue(Gesture[] entries)
    {
        lock(_gate)
        {
            if (_fault)
            {
                foreach(var g in entries)g.Done.TrySetResult(Denied("touch_unavailable","The previous touch stream stopped. Check the session before starting another gesture.",false));
                return;
            }
            if (entries.Sum(g=>g.Plan.Count)>TouchPlan.FrameBudget)
            {
                foreach(var g in entries)g.Done.TrySetResult(Denied("touch_capacity",
                    "A synchronized start supports up to 90 contacts total. Nothing was sent.",false));
                return;
            }
            if (!_running)
            {
                var thread=new Thread(Pump){ IsBackground=true,Name="EVO Seat multi-touch" };
                thread.Start();_running=true;
            }
            _incoming.Enqueue(entries);
            _wake.Set();
        }
    }

    private sealed class Gesture(TouchPlan plan,LayerWindows windows,WindowTarget target,Size screen,CancellationToken ct)
    {
        public readonly TouchPlan Plan=plan;
        public Guid? Group;
        public readonly Size Screen=screen;
        public readonly TaskCompletionSource<JsonObject> Done=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long First, Due;
        public int Step, Peak;
        public bool Abort, Advance;
        public bool StillOwned(int sample)
        {
            try
            {
                return !ct.IsCancellationRequested && windows.Bounds==Plan.Bounds &&
                    windows.TouchHits(target,Enumerable.Range(0,Plan.Count).Select(f=>Plan.At(f,sample))) && !ct.IsCancellationRequested;
            }
            catch(Exception ex) when(ex is not OutOfMemoryException){return false;}
        }
        public void Append(List<Contact> frame,long now)
        {
            Advance=Step==0 || now>=Due;
            int position=Advance?Step:Step-1;
            Abort=!StillOwned(position);
            if(Abort && Step==0)return;
            if(Abort)position=Step-1;
            uint flags=Abort ? Up|Canceled : Step==0 ? Down : position>Plan.Steps ? Up : Move;
            Rectangle area=Plan.Bounds;
            for(int f=0;f<Plan.Count;f++)
            {
                var p=Plan.At(f,position);
                frame.Add(new Contact {
                    pointer=new PointerInfo{type=2,id=(uint)(Plan.FirstId+f),point=p,flags=flags},
                    touchMask=7,left=Math.Max(area.Left,p.X-3),right=Math.Min(area.Right,p.X+3),
                    top=Math.Max(area.Top,p.Y-3),bottom=Math.Min(area.Bottom,p.Y+3),orientation=90,pressure=512
                });
            }
        }
        public bool Sent(long frame,int heldCount,long now)
        {
            Peak=Math.Max(Peak,heldCount);
            if(Abort)
            {
                Done.TrySetResult(Denied("touch_cancelled","Touch cancelled because the lease or target changed. Check partial effects before acting again.",true));
                return true;
            }
            if(!Advance)return false;
            if(Step==0) First=frame;
            if(Step++>Plan.Steps)
            {
                Done.TrySetResult(JsonLine.Ok(new JsonObject{
                    ["submitted"]=true,["slot"]=Plan.Slot,["contacts"]=Plan.Count,
                    ["firstFrame"]=First,["lastFrame"]=frame,["peakHeld"]=Peak,
                    ["note"]="Windows accepted the frames. Verify the result in the target app."
                }));
                return true;
            }
            Due=now+Math.Clamp(Plan.DurationMs/(Plan.Steps+1),8,25);
            return false;
        }
    }

    private static bool OnSeat()
    {
        uint console=WTSGetActiveConsoleSessionId(),session=ChildSession.CurrentSessionId();
        return session>0 && session!=uint.MaxValue && console!=session && console!=uint.MaxValue && SeatDesktop.IsActive();
    }
    private static void Inject(Contact[] frame)
    {
        for(int retry=0;;retry++)
        {
            if(InjectTouchInput((uint)frame.Length,frame))return;
            int error=Marshal.GetLastWin32Error();
            // ERROR_NOT_READY specifically guarantees that no data was injected.
            if(error!=21 || retry>=2 || !OnSeat())throw new InvalidOperationException("InjectTouchInput failed ("+error+").");
            Thread.Sleep(1);
        }
    }
    // TickCount64 on some Windows builds advances only once per timer tick.
    // Use a high-resolution monotonic clock so equal gestures advance together.
    private static long Milliseconds()=>Stopwatch.GetTimestamp()*1000L/Stopwatch.Frequency;

    private void Pump()
    {
        var active=new List<Gesture>();
        var contacts=new List<Contact>(TouchPlan.MaxRegions*TouchPlan.Fingers);
        Contact[] held=[];
        long serial=0;
        bool attempted=false;
        try
        {
            SeatHost.VerifyCurrentSession();
            if(!OnSeat()||Marshal.SizeOf<Contact>()!=144)
                throw new InvalidOperationException("Touch requires an active, verified 64-bit background desktop.");
            if(!InitializeTouchInjection(TouchPlan.Fingers*TouchPlan.MaxRegions,3))
                throw new InvalidOperationException("Cannot initialize touch ("+Marshal.GetLastWin32Error()+").");
            while(true)
            {
                bool idle;
                lock(_gate)idle=active.Count==0 && _incoming.Count==0;
                if(idle)_wake.WaitOne();
                lock(_gate)
                {
                    int used=active.Sum(g=>g.Plan.Count);
                    // Whole gestures (including all their fingers) start together. Further
                    // independent calls join as soon as a complete group fits. No splitting.
                    while(_incoming.TryPeek(out var arriving))
                    {
                        int needed=arriving.Sum(g=>g.Plan.Count);
                        if(used+needed>TouchPlan.FrameBudget)break;
                        used+=needed;_incoming.Dequeue();active.AddRange(arriving);
                    }
                }
                if(active.Count==0)continue;
                if(active.Select(g=>g.Plan.Slot).Distinct().Count()!=active.Count)
                    throw new InvalidOperationException("Conflicting touch leases.");
                Size size=active[0].Screen;
                if(!OnSeat() || !LayerHub.AtLayout(size) || active.Any(g=>g.Screen!=size))
                    throw new InvalidOperationException("The active desktop or display changed.");
                contacts.Clear();
                long now=Milliseconds();
                foreach(var g in active)g.Append(contacts,now);
                // A group either enters on one DOWN frame or sends nothing. After DOWN,
                // a disappearing window cancels its own fingers, not unrelated gestures.
                if(active.Any(g=>g.Abort && g.Step==0 && g.Group.HasValue))
                {
                    var broken=active.Where(g=>g.Abort && g.Step==0 && g.Group.HasValue).Select(g=>g.Group).ToHashSet();
                    foreach(var g in active.Where(g=>g.Step==0 && broken.Contains(g.Group)))
                    {
                        g.Abort=true;
                        contacts.RemoveAll(p=>p.pointer.id>=g.Plan.FirstId && p.pointer.id<g.Plan.FirstId+g.Plan.Count);
                    }
                }
                for(int i=active.Count-1;i>=0;i--)
                {
                    var g=active[i];
                    if(g.Abort && g.Step==0)
                    {
                        active.RemoveAt(i);
                        g.Done.TrySetResult(Denied("layer_target","The touch target or lease changed before contact. Nothing was sent.",false));
                    }
                }
                if(contacts.Count==0)continue;
                if(!OnSeat())throw new InvalidOperationException("The input desktop changed during a gesture.");
                attempted=true;
                Inject(contacts.ToArray());
                attempted=false;
                serial++;
                held=contacts.Where(p=>(p.pointer.flags&Up)==0).ToArray();
                now=Milliseconds();
                for(int i=active.Count-1;i>=0;i--)
                    if(active[i].Sent(serial,held.Length,now))active.RemoveAt(i);
                if(active.Count>0)
                {
                    long until=active.Min(g=>g.Due);
                    do
                    {
                        int ms=(int)Math.Clamp(until-Milliseconds(),1,25);
                        Thread.Sleep(ms);
                    } while(Milliseconds()<until); // New contacts join the next complete frame.
                }
            }
        }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            lock(_gate)
            {
                _fault=true;
                while(_incoming.TryDequeue(out var batch))active.AddRange(batch);
            }
            try
            {
                if (held.Length>0 && OnSeat() && active.Count>0 && LayerHub.AtLayout(active[0].Screen))
                {
                    for(int i=0;i<held.Length;i++)held[i].pointer.flags=Up|Canceled;
                    InjectTouchInput((uint)held.Length,held);
                }
            }
            finally
            {
                foreach(var g in active)
                {
                    bool changed=attempted || g.Step>0;
                    g.Done.TrySetResult(Denied(changed?"outcome_unknown":"touch_unavailable",
                        ex.Message+(changed?" Inspect for partial results, do not retry automatically.":" No touch was sent."),changed));
                }
            }
        }
    }
}
