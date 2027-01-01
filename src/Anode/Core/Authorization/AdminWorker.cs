using System.Diagnostics;
using Anode.Core.Launch;
using Anode.Core.Layers;
using Anode.Core.Processes;
using Anode.Core.Session;
using Anode.Seat;

namespace Anode.Core.Authorization;

/// <summary>Single-use executor. No command parser, token export, general input,
/// arbitrary arguments, or listening endpoint in the elevated child session.</summary>
internal sealed class AdminWorker(ApprovalEnvelope plan) : IDisposable
{
    private readonly LayerWindows _apps=new(plan.Agent,new Rectangle(plan.Left,plan.Top,
        LayerHub.RegionWidth,LayerHub.RegionHeight),SeatDesktop.FullName);
    private Task<ApprovedFile?>? _checking;
    private ApprovedFile? _file;
    private ExecutionJobObject? _installer;
    private Process? _msi;
    private int _index;
    private bool _prepared;
    private long _end=Environment.TickCount64+AdminTicket.TaskMs;

    // The scheduler starts on Default inside the child session. Start the fixed
    // worker with STARTUPINFO.lpDesktop, just like the regular seat host.
    internal static int Transfer(string[] args)
    {
        uint session=ChildSession.CurrentSessionId(),owner=Native.Native.WTSGetActiveConsoleSessionId();
        if(session is 0 or uint.MaxValue || owner is 0 or uint.MaxValue || session==owner ||
            args.Length!=2 || !int.TryParse(args[0],out int reviewer) || !Guid.TryParseExact(args[1],"N",out _) ||
            !Preconditions.IsElevated() || !AdminWire.Elevated(Environment.ProcessId) ||
            !ChildSession.ProcessInSession(reviewer,owner) || !AdminWire.SameImage(reviewer) ||
            !AdminWire.Elevated(reviewer) || !SeatDesktop.IsActive())return 5;
        try
        {
            int pid=SeatDesktop.StartOnSeat(["__admin-worker",args[0],args[1]]);
            using var worker=Process.GetProcessById(pid);
            worker.WaitForExit();
            return worker.ExitCode;
        }
        catch{return 5;}
    }

    internal static int Run(string[] args)
    {
        if(!Preconditions.IsElevated() || !AdminWire.Elevated(Environment.ProcessId) ||
            ChildSession.CurrentSessionId()==Native.Native.WTSGetActiveConsoleSessionId())return 5;
        int result=5;
        var thread=new Thread(()=>
        {
            try
            {
                using var pipe=AdminWire.Join(args,true);
                var env=AdminWire.Read<ApprovalEnvelope>(pipe).GetAwaiter().GetResult();
                env.Validate();
                try
                {
                    CheckSeat(env);
                    SeatDesktop.VerifyHostDesktop();
                    using(var worker=new AdminWorker(env))
                        worker.Loop(pipe);
                }
                catch(Exception error)
                {
                    AdminWire.Send(pipe,new AdminEvent("failed",Detail:$"Worker stopped on session validation or transport ({error.GetType().Name} 0x{error.HResult:X8})."))
                        .GetAwaiter().GetResult();
                    return;
                }
                AdminWire.Send(pipe,new AdminEvent("closed")).GetAwaiter().GetResult();
                result=0;
            }
            catch{result=5;}
        }){Name="EVO Seat authorized operation"};
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static void CheckSeat(ApprovalEnvelope env)
    {
        if(ChildSession.CurrentSessionId()!=env.Session ||
            Native.Native.WTSGetActiveConsoleSessionId()!=env.OwnerSession ||
            !ChildSession.ProcessInSession(env.Host,(uint)env.Session) || !AdminWire.SameImage(env.Host) ||
            !SeatDesktop.IsActive())throw new UnauthorizedAccessException("The background desktop changed.");
    }

    private void Loop(Stream pipe)
    {
        AdminEvent ev=new("idle");
        while(true)
        {
            AdminWire.Send(pipe,ev).GetAwaiter().GetResult();
            var cmd=AdminWire.Read<AdminOrder>(pipe).GetAwaiter().GetResult();
            if(cmd.Action=="stop" || ev.State=="failed")return;
            try
            {
                if(Environment.TickCount64>=_end)throw new TimeoutException();
                CheckSeat(plan);
                SeatDesktop.VerifyHostDesktop();
                _apps.ConstrainAll();
                if(cmd.Action=="wait")
                {
                    Thread.Sleep(225);
                    ev=Poll();
                    continue;
                }
                if(_index>=plan.Plan.Steps.Length || cmd.Step!=_index+1 || _msi!=null)throw new InvalidDataException();
                var step=plan.Plan.Steps[_index];
                if(cmd.Action=="prepare" && !_prepared && _checking==null && ev.State=="idle")
                {
                    _checking=Task.Run<ApprovedFile?>(()=>step.Kind=="verify" ? null :
                        ApprovedFile.Open(step.Kind,step.Path!,step));
                    ev=Poll();
                }
                else if(cmd.Action=="go" && ev.State=="ready" && _prepared && _checking==null)
                {
                    _prepared=false;
                    if(step.Kind!="verify" && _file?.Step!=step)throw new InvalidDataException();
                    ev=Execute(step);
                }
                else throw new InvalidDataException();
            }
            catch(Exception e)
            {
                ev=new("failed",_index+1,e is InvalidDataException ? e.Message : $"Operation stopped ({e.GetType().Name}).");
            }
        }
    }

    private AdminEvent Poll()
    {
        if(_checking is not null)
        {
            if(!_checking.IsCompleted)return new("busy",_index+1);
            _file=_checking.GetAwaiter().GetResult();
            _checking=null;_prepared=true;
        }
        if(_prepared)return new("ready",_index+1);
        if(_msi==null)return new("idle");
        if(!_msi.HasExited)return new("busy",_index+1);
        int code=_msi.ExitCode;
        _msi.Dispose();_msi=null;
        _installer!.Dispose();_installer=null;
        _file?.Dispose();_file=null;
        if(code is not (0 or 3010))return new("failed",_index+1,"Windows Installer returned an error.",ExitCode:code);
        return new("receipt",++_index,code==3010 ? "Installed. A restart is needed. No restart was requested." : "Installed.",ExitCode:code);
    }

    private AdminEvent Execute(AdminStep step)
    {
        if(!Preconditions.IsElevated() || !AdminWire.Elevated(Environment.ProcessId))throw new UnauthorizedAccessException();
        switch(step.Kind)
        {
            case "verify":
                return new("receipt",++_index,$"Elevated=true, session={plan.Session}, desktop={SeatDesktop.FullName}. Read-only check.",Environment.ProcessId);
            case "program":
                var app=new ProcessStartInfo(step.Path!){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(step.Path!)!};
                int pid=_apps.Launch(app,$"admin-{plan.Id}-{_index+1}");
                _file!.Dispose();_file=null;
                return new("receipt",++_index,"Started the approved program. No input or result is implied.",pid);
            case "install":
                _installer=new ExecutionJobObject();
                var sys=Environment.SystemDirectory;
                DetachedProcess.Start(Path.Combine(sys,"msiexec.exe"),["/i",step.Path!,"/qn","/norestart"],sys,(pid,handle)=>{
                    _installer.Assign(handle);
                    if(!ChildSession.ProcessInSession(pid,(uint)plan.Session))throw new UnauthorizedAccessException();
                    _msi=Process.GetProcessById(pid);
                    _=_msi.Handle;
                },desktop:SeatDesktop.FullName);
                return new("busy",_index+1);
            default:throw new InvalidDataException();
        }
    }
    public void Dispose()
    {
        _installer?.Dispose();_msi?.Dispose();
        _apps.Dispose();
        _file?.Dispose();
        if(_checking!=null)_=_checking.ContinueWith(t=>t.Result?.Dispose(),TaskContinuationOptions.OnlyOnRanToCompletion);
    }
}
