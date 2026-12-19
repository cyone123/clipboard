using System.Net.NetworkInformation;
using System.Net.Sockets;
using Clip.Lan;

namespace Clip;

internal sealed class Center : Form
{
    readonly HistoryService history = new();
    readonly LanManager lan;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 600 };
    readonly Label status = Caption("");
    readonly Label message = Caption("");
    readonly Label pair = Caption("");
    readonly Label local = Caption("");
    readonly TextBox address = new() { Width=355, PlaceholderText="https://192.168.1.2:47381/" };
    readonly NumericUpDown port = new() { Minimum=1024, Maximum=65535, Width=95 };
    readonly CheckBox realtime = new() { AutoSize=true, Text="允许在线设备的新复制更新本机剪贴板" };
    readonly ComboBox found = new() { Width=420, DropDownStyle=ComboBoxStyle.DropDownList };
    readonly ListBox peers = new() { Width=550, Height=94 };
    readonly Button toggle, confirm;
    readonly FlowLayoutPanel network;
    PairingClient? client;
    CancellationTokenSource? attempt;
    string? clientCode, displayed;
    bool closing, switching, flushing, confirming;

    internal Center()
    {
        lan = new(history, autoStart:false, transfers:false);
        lan.WriteRequested = async (asset, current) =>
        {
            await history.Flush();
            var id = history.Repository.LocalId(asset.ContentId);
            if (current() && id != null) Console.WriteLine("live " + id);
        };
        Text = "Clip  ·  局域网同步";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleDimensions = new SizeF(96,96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(625,680);
        BackColor = Color.White;
        var layout = Column();
        layout.Dock = DockStyle.Fill;
        layout.AutoScroll = true;
        layout.Padding = new Padding(16);
        Controls.Add(layout);
        port.Value = lan.Port;
        toggle = ActionButton("开启 LAN", Toggle);
        confirm = ActionButton("配对码一致，确认", ConfirmPair);
        status.ForeColor = Color.DarkSlateBlue;
        message.ForeColor = Color.Firebrick;
        pair.ForeColor = Color.RoyalBlue;
        realtime.Checked = lan.ReceiveRealtime;
        realtime.CheckedChanged += (_,_) => lan.SetRealtime(realtime.Checked);
        found.DisplayMember = nameof(WindowsDnsSd.Found.Name);
        found.SelectionChangeCommitted += (_,_) => {
            if (found.SelectedItem is WindowsDnsSd.Found device) address.Text = device.Address;
        };
        network = Column();
        layout.Controls.AddRange([
            Row(Caption("本机端口"),port,toggle),status,message,
            Caption("同步文本、图片、收藏和删除。历史补齐不会改动系统剪贴板。"),
            network
        ]);
        network.Controls.AddRange([
            local,realtime,
            Row(ActionButton("允许新设备配对", () => { CancelPair(); lan.Endpoint.OpenPairing(); }),
                ActionButton("取消配对请求", CancelPair)),
            pair,confirm,
            Caption("附近设备 · 选择后填入地址，也可手动输入"),
            Row(found,ActionButton("重新发现", lan.Discover)),
            Row(address,ActionButton("发起配对", StartPair)),
            Caption("可信设备"),peers,
            Row(ActionButton("重新连接",lan.Retry),ActionButton("重试缺失内容",lan.RetryIncompleteSync),
                ActionButton("移除设备",Revoke))
        ]);
        PerformAutoScale();
        timer.Tick += async (_,_) => await TickAsync();
        FormClosing += (_,e) =>
        {
            if (closing) return;
            e.Cancel = true;
            CancelPair();
            Hide();
            if (!lan.Enabled && !switching) _ = Stop();
        };
    }

    internal void Start()
    {
        _ = Handle;
        timer.Start();
        if (history.Repository.GetSetting("lan.running")=="true")
            BeginInvoke(async () => await Enable());
        _ = Task.Run(() =>
        {
            while (Console.ReadLine() is string line)
            {
                if (line != "open") continue;
                BeginInvoke(() =>
                {
                    UpdateView();
                    Show();
                    WindowState = FormWindowState.Normal;
                    Activate();
                });
            }
            if (!closing) BeginInvoke(async () => await Stop());
        });
    }

    async Task Stop()
    {
        if (closing) return;
        closing = true;
        timer.Dispose();
        CancelPair();
        await lan.DisposeAsync();
        Application.ExitThread();
    }

    async Task Toggle()
    {
        if (switching) return;
        if (!lan.Enabled)
        {
            if (MessageBox.Show(this,"开启后将与可信设备共享现有和今后的文本、图片历史、收藏和删除。请先检查敏感记录。继续吗？",
                "开启局域网同步",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes)
                await Enable();
            return;
        }
        switching = true;
        CancelPair();
        try { await lan.Disable(); }
        finally { switching = false; if (!Visible) await Stop(); }
    }

    async Task Enable()
    {
        switching = true;
        try
        {
            UpdateView();
            // Replay offline history before admitting peers. Never send it as live clipboard data.
            await Task.Run(async () =>
            {
                history.Repository.EnableLan(lan.Identity.Hello.DeviceId);
                await history.Flush();
            });
            if (closing) return;
            await lan.Enable((int)port.Value);
            local.Text = "本机地址  " + string.Join("  ", NetworkInterface.GetAllNetworkInterfaces()
                .Where(n=>n.OperationalStatus==OperationalStatus.Up).SelectMany(n=>n.GetIPProperties().UnicastAddresses)
                .Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a.Address)
                    && LanHttpsHost.LocalAddress(a.Address)).Select(a=>$"https://{a.Address}:{lan.Port}/"));
        }
        catch(Exception e)
        {
            Error(e);
            Console.WriteLine("error");
        }
        finally { switching = false; if (!closing) UpdateView(); }
    }

    async Task TickAsync()
    {
        if (flushing || closing || switching) return;
        flushing = true;
        try
        {
            if (lan.Enabled) await Task.Run(() => history.Flush(true));
            if (attempt?.IsCancellationRequested==true) CancelPair();
            if (Visible && !closing) UpdateView();
        }
        catch(Exception e) { Error(e); }
        finally { flushing = false; }
    }

    sealed record Peer(string Id,string Label)
    {
        public override string ToString() => Label;
    }
    void UpdateView()
    {
        network.Enabled = lan.Enabled && !switching;
        port.Enabled = !lan.Enabled && !switching;
        toggle.Text = switching ? "请稍候…" : lan.Enabled ? "关闭 LAN" : "开启 LAN";
        toggle.Enabled = !switching;
        status.Text = switching ? "正在切换同步状态…" : lan.ConnectionProblem ?? lan.Problem ?? lan.Status;
        var seconds = lan.Endpoint.PairingSecondsRemaining;
        displayed = clientCode ?? (seconds > 0 ? lan.Endpoint.PairCode : null);
        var name = client?.Server?.Name ?? lan.Endpoint.PairName;
        pair.Text = displayed != null ? $"请在两端核对  {displayed}   ·   {name}" :
            seconds > 0 ? $"等待新设备连接，还剩 {seconds} 秒" : "配对前，请在另一台设备上允许配对。";
        confirm.Visible = displayed != null;
        confirm.Enabled = !confirming && !lan.Endpoint.PairConfirmedLocally;
        confirm.Text = confirm.Enabled ? "配对码一致，确认" : "等待对方确认…";
        var devices = lan.Found;
        if (!found.DroppedDown && !devices.SequenceEqual(found.Items.Cast<WindowsDnsSd.Found>()))
        {
            found.Items.Clear();
            found.Items.AddRange(devices);
        }
        var rows = history.Repository.Peers().Select(p=>new Peer(p.Hello.DeviceId,
            $"{p.Hello.Name}   ·   {(lan.IsConnected(p.Hello.DeviceId) ? "已连接" : "等待上线")}   ·   {p.Hello.DeviceId[..8]}")).ToArray();
        if (!rows.SequenceEqual(peers.Items.Cast<Peer>()))
        {
            var selected = (peers.SelectedItem as Peer)?.Id;
            peers.Items.Clear();
            peers.Items.AddRange(rows);
            peers.SelectedIndex = Array.FindIndex(rows,p=>p.Id==selected);
        }
    }

    async Task StartPair()
    {
        CancelPair();
        var candidate = new PairingClient(lan.Identity,address.Text.Trim());
        client = candidate;
        attempt = new(TimeSpan.FromSeconds(120));
        try
        {
            await candidate.Start(attempt.Token);
            if (client==candidate) clientCode = candidate.Code;
        }
        catch { if (client==candidate) CancelPair(); throw; }
    }

    void CancelPair()
    {
        attempt?.Cancel();
        attempt?.Dispose();
        attempt = null;
        client?.Dispose();
        client = null;
        clientCode = displayed = null;
        lan.Endpoint.CancelPairing();
    }

    async Task ConfirmPair()
    {
        if (displayed == null || confirming) return;
        if (client is not { } candidate)
        {
            lan.Endpoint.ConfirmPairing(displayed);
            return;
        }
        var token = attempt!.Token;
        confirming = true;
        try
        {
            var done = await candidate.Confirm(token);
            while (!done)
            {
                await Task.Delay(1000,token);
                done = await candidate.Status(token);
            }
            token.ThrowIfCancellationRequested();
            history.Repository.SavePeer(new(candidate.Server!,candidate.Address));
            lan.Retry();
        }
        finally { confirming=false; if (client==candidate) CancelPair(); }
    }

    async Task Revoke()
    {
        if (peers.SelectedItem is Peer peer && MessageBox.Show(this,$"移除 {peer.Label}？","取消信任",
            MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes)
            await lan.Revoke(peer.Id);
    }

    static FlowLayoutPanel Column() => new() { AutoSize=true, WrapContents=false, FlowDirection=FlowDirection.TopDown };
    static FlowLayoutPanel Row(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { AutoSize=true, WrapContents=false };
        panel.Controls.AddRange(controls);
        return panel;
    }
    static Label Caption(string text) => new() { Text=text, AutoSize=true, MaximumSize=new Size(560,0),
        Margin=new Padding(4,7,4,5), UseMnemonic=false };
    Button ActionButton(string text, Action action) => ActionButton(text, () => { action(); return Task.CompletedTask; });
    Button ActionButton(string text, Func<Task> action)
    {
        var button = new Button { Text=text, AutoSize=true, Padding=new Padding(5,2,5,2) };
        button.Click += async (_,_) =>
        {
            button.Enabled = false;
            message.Text = "";
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception e) { Error(e); }
            finally { button.Enabled = true; if (!closing) UpdateView(); }
        };
        return button;
    }
    void Error(Exception e) => message.Text = e switch {
        UriFormatException => "请输入完整的局域网 HTTPS 地址。",
        HttpRequestException => "连接失败，请检查设备地址、网络和证书。",
        _ => $"操作未完成，请检查端口、配对状态和存储空间。({e.GetType().Name})"
    };
}
