using System.Text;
using System.Runtime.InteropServices;
using Anode.Core.Util;

namespace Anode.Core.Authorization;

internal static class AdminPanel
{
    private static Form? _center;
    private static ConfirmForm? _decision;
    // UI thread only. Never replace the plan under an existing pointer or keyboard focus.
    internal static void Present(AdminManager manager, bool raise=false)
    {
        if (_decision is {IsDisposed:false} open)
        {
            if (raise){open.WindowState=FormWindowState.Normal;open.Activate();}
            return;
        }
        var item=manager.Items().LastOrDefault(v=>v.State=="pending");
        if(item==null)return;
        var dialog=_decision=Confirmation(item.Envelope);
        var timer=new System.Windows.Forms.Timer {Interval=300};
        void Refresh()
        {
            if(item.State!="pending"){dialog.Close();return;}
            int left=(int)((item.RemainingMs+999)/1000);
            dialog.Remaining(left);
        }
        dialog.Approving+=()=>{
            if(!Seat.SeatDesktop.IsInteractiveDefault() || Native.Native.WTSGetActiveConsoleSessionId()!=item.Envelope.OwnerSession)
                return false;
            return manager.Review(item);
        };
        dialog.FormClosed+=(_,_)=>{
            timer.Dispose();
            if(item.State=="pending")item.Stop("declined","The user closed the request.");
            _decision=null;
            // Leave a gap before presenting a different task, especially after a double click.
            var next=new System.Windows.Forms.Timer{Interval=700};
            next.Tick+=(_,_)=>{next.Dispose();Present(manager);};
            next.Start();
        };
        timer.Tick+=(_,_)=>Refresh();
        dialog.Remaining((int)((item.RemainingMs+999)/1000));
        dialog.Show();dialog.Activate();timer.Start();
    }
    private static readonly Color Ink=Color.FromArgb(27,41,59),Muting=Color.FromArgb(70,89,110),
        Accent=Color.FromArgb(0,94,98),Danger=Color.FromArgb(151,55,26);
    private static readonly Dictionary<string,string> Names=new()
    {
        ["pending"]="等待审核",["reviewing"]="正在审核",["starting"]="正在建立连接",["approved"]="已授权",
        ["queued"]="等待执行",["preparing"]="核对文件",["running"]="正在执行",["holding"]="程序已启动",
        ["completed"]="已完成",["finished"]="已结束",["expired"]="已过期",["cancelled"]="已取消",
        ["revoked"]="已撤销",["declined"]="已拒绝",["failed"]="执行失败"
    };
    private static string Scope(ApprovalEnvelope e)=>e.Plan.Scope=="task"?"仅当前任务":"仅本次操作";
    private static string Describe(ApprovalEnvelope e)
    {
        var s=new StringBuilder();
        s.AppendLine($"申请编号  {e.Id}").AppendLine($"客户端  {e.Agent}").AppendLine()
            .AppendLine("申请方填写的原因").AppendLine(e.Plan.Reason).AppendLine().AppendLine("固定操作清单");
        int n=0;
        foreach(var step in e.Plan.Steps)
        {
            s.AppendLine($"{++n}. "+(step.Kind switch {
                "verify"=>"只读检查管理员身份、后台会话与桌面名称",
                "program"=>"以管理员身份打开此程序（不附加参数）",
                "install"=>"静默安装此 MSI 软件包（不自动重启）",
                _=>throw new InvalidDataException()
            }));
            if(step.Path!=null)s.AppendLine(step.Path).AppendLine($"签名者  {step.Publisher}").AppendLine($"SHA-256  {step.Hash}");
            s.AppendLine();
        }
        return s.ToString();
    }
    private static void Style(Form f,string title,int height)
    {
        f.Text=title+" · EVO Seat";
        f.Font=new Font("Microsoft YaHei UI",15,FontStyle.Regular,GraphicsUnit.Pixel);
        f.ForeColor=Ink;f.BackColor=Color.White;
        f.StartPosition=FormStartPosition.CenterScreen;
        f.AutoScaleMode=AutoScaleMode.Dpi;
        f.AutoScaleDimensions=new SizeF(96,96);
        f.ClientSize=new Size(690,height);
        f.MinimumSize=new Size(600,480);
        f.MaximizeBox=false;
        f.ShowIcon=false;
    }
    private static Label Heading(string text,bool title=false)=>new()
    {
        Text=text,AutoEllipsis=true,UseMnemonic=false,Dock=DockStyle.Fill,
        Font=new Font("Microsoft YaHei UI",title?22:15,title?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel),
        TextAlign=ContentAlignment.MiddleLeft,ForeColor=title?Ink:Muting,Margin=Padding.Empty
    };
    private static TableLayoutPanel Stack(Form f,params int[] heights)
    {
        var t=new TableLayoutPanel {ColumnCount=1,RowCount=heights.Length,Dock=DockStyle.Fill,Padding=new Padding(24,15,24,16)};
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        foreach(int h in heights)t.RowStyles.Add(new RowStyle(h==0?SizeType.Percent:SizeType.Absolute,h==0?100:h));
        f.Controls.Add(t);
        return t;
    }
    private static TextBox Details()=>new() {ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Vertical,
        WordWrap=true,Dock=DockStyle.Fill,BackColor=Color.FromArgb(245,248,250),ForeColor=Ink,
        Margin=new Padding(0,6,0,8),BorderStyle=BorderStyle.FixedSingle,AccessibleName="申请详情与完整文件路径"};
    private static FlowLayoutPanel Buttons()=>new() {Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false,Margin=Padding.Empty};
    private static Button ActionButton(string text,bool primary=false)=>new()
    {
        Text=text,Size=new Size(158,39),FlatStyle=FlatStyle.Flat,UseMnemonic=false,
        ForeColor=primary?Color.White:Ink,BackColor=primary?Accent:Color.White,Margin=new Padding(10,4,0,0)
    };

    internal static void Open(AdminManager manager)
    {
        if(_center is {IsDisposed:false} current){current.WindowState=FormWindowState.Normal;current.Activate();return;}
        _center=Center(manager);
        _center.Show();
    }
    internal static Form Center(AdminManager manager)
    {
        var f=new Form();Style(f,"管理员授权",595);
        var t=Stack(f,44,38,40,36,0,52,50);
        t.Controls.Add(Heading("管理员授权",true));
        var hint=Heading("所有后台分区默认使用普通权限。先选申请，再查看完整清单。");
        t.Controls.Add(hint);
        var list=new ComboBox {DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill,AccessibleName="选择后台申请",Margin=Padding.Empty};
        t.Controls.Add(list);
        var label=Heading("");t.Controls.Add(label);
        var detail=Details();t.Controls.Add(detail);
        var notice=Heading("新申请会自动弹出。核对分区和编号后，在申请窗口直接允许或拒绝。");
        t.Controls.Add(notice);
        var buttons=Buttons();t.Controls.Add(buttons);
        var review=ActionButton("显示当前申请",true);var stop=ActionButton("拒绝或撤销");var close=ActionButton("关闭");
        buttons.Controls.AddRange([review,stop,close]);
        f.CancelButton=close;close.Click+=(_,_)=>f.Close();
        AdminTicket[] items=[];
        AdminTicket? Selected()=>list.SelectedIndex is int i && i>=0 && i<items.Length?items[i]:null;
        void ShowTicket()
        {
            var item=Selected();
            bool pending=item?.State=="pending";
            review.Enabled=pending && !items.Any(v=>v.State is "reviewing" or "starting");
            review.BackColor=review.Enabled?Accent:Color.FromArgb(228,235,240);
            stop.Enabled=item?.Live==true;
            stop.Text=pending?"拒绝申请":"撤销剩余授权";
            if(item==null){label.Text="目前没有申请";detail.Text="";return;}
            var e=item.Envelope;
            label.Text=$"{Names[item.State]}    ·    后台会话 {e.Session}    ·    分区 {e.Slot+1}    ·    {Scope(e)}    ·    共 {e.Plan.Steps.Length} 步";
            string body=Describe(e);
            if(detail.Text!=body){detail.Text=body;detail.Select(0,0);}
            notice.Text=item.Live && !pending?"撤销会停止后续步骤并关闭受管程序。已经完成的更改不会自动回滚。":
                pending?"新申请会自动弹出。核对分区和编号后，在申请窗口直接允许或拒绝。":"这份申请已结束。再次执行需要新申请。";
        }
        void Refresh()
        {
            var now=manager.Items();
            if(!now.SequenceEqual(items))
            {
                var selected=Selected();
                list.BeginUpdate();
                items=now;list.Items.Clear();
                foreach(var item in items)
                {
                    var e=item.Envelope;
                    list.Items.Add($"分区 {e.Slot+1}   ·   {Scope(e)}   ·   {e.Id[..8]}   ·   {e.Agent}");
                }
                if(items.Length>0)list.SelectedIndex=Math.Max(0,Array.IndexOf(items,selected));
                list.EndUpdate();
            }
            ShowTicket();
        }
        list.SelectedIndexChanged+=(_,_)=>ShowTicket();
        review.Click+=(_,_)=>{Present(manager,true);Refresh();};
        stop.Click+=(_,_)=>{if(Selected() is { } ticket)ticket.Stop(ticket.State=="pending"?"declined":"revoked");Refresh();};
        var timer=new System.Windows.Forms.Timer {Interval=600};
        timer.Tick+=(_,_)=>Refresh();timer.Start();f.Disposed+=(_,_)=>timer.Dispose();
        Refresh();
        return f;
    }

    internal static ConfirmForm Confirmation(ApprovalEnvelope e)=>new(e);

    // Only a local interactive press can grant consent. MCP, programmatic invoke
    // and synthetic SendInput from a regular automation client cannot approve.
    private sealed class ConsentButton : Button
    {
        [StructLayout(LayoutKind.Sequential)] private struct Source { public uint Device,Origin; }
        [DllImport("user32.dll")] private static extern bool GetCurrentInputMessageSource(out Source source);
        private bool _press;
        protected override void WndProc(ref Message m)
        {
            bool release=m.Msg is 0x0202 or 0x0101; // WM_LBUTTONUP or WM_KEYUP
            if(m.Msg is 0x0201 or 0x0100)
                _press=GetCurrentInputMessageSource(out var input) && input.Origin==1 && input.Device!=0;
            try{base.WndProc(ref m);}
            finally{if(release)_press=false;}
        }
        protected override void OnClick(EventArgs e)
        {
            if(!_press || !Focused)return;
            _press=false;
            base.OnClick(e);
        }
    }

    internal sealed class ConfirmForm : Form
    {
        private readonly Label _state;
        internal event Func<bool>? Approving;
        internal ConfirmForm(ApprovalEnvelope e)
        {
            Style(this,"管理员授权",550);
            TopMost=true;MinimizeBox=false;
            var t=Stack(this,45,34,0,62,34,48);
            t.Controls.Add(Heading(e.Plan.Scope=="once"?"允许这次管理员操作吗？":"允许这个任务使用管理员权限吗？",true));
            t.Controls.Add(Heading($"后台会话 {e.Session}    ·    分区 {e.Slot+1}    ·    {Scope(e)}    ·    {e.Plan.Steps.Length} 步    ·    编号 {e.Id[..8]}"));
            var detail=Details();detail.Text=Describe(e);detail.Select(0,0);t.Controls.Add(detail);
            var warning=Heading(e.Plan.Steps.Any(s=>s.Kind!="verify")
                ?"管理员程序可能更改整台电脑。请核对完整清单和签名。撤销只能停止后续操作，已生效的更改不会自动恢复。"
                :"本次只读检查会核对管理员身份和所在桌面，不安装软件或更改系统设置。");
            warning.ForeColor=Danger;t.Controls.Add(warning);
            _state=Heading("");t.Controls.Add(_state);Remaining(120);
            var buttons=Buttons();t.Controls.Add(buttons);
            var deny=ActionButton("拒绝");deny.Click+=(_,_)=>Close();
            var allow=new ConsentButton {Text=e.Plan.Scope=="once"?"允许一次":"允许本任务",
                Size=new Size(158,39),FlatStyle=FlatStyle.Flat,UseMnemonic=false,ForeColor=Color.White,
                BackColor=Accent,Margin=new Padding(10,4,0,0)};
            allow.Click+=(_,_)=>{
                if(Approving?.Invoke()==true) Close();
                else _state.Text="现在无法批准，请先结束其他确认或等待本次申请过期。";
            };
            buttons.Controls.AddRange([allow,deny]);
            CancelButton=deny;ActiveControl=deny;
        }
        internal void Remaining(int seconds)
        {
            _state.Text=$"剩余 {seconds} 秒    ·    授权最长 10 分钟，分区结束时自动收回。";
            _state.ForeColor=seconds<20 ? Danger : Accent;
        }
    }
}
