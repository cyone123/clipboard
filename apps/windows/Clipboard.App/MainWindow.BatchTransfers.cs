using Clip.Lan;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace Clip;

public sealed partial class MainWindow
{
    private static string BatchEntryState(string? state) => state switch
    {
        "transferring"=>"传输中", "delivered"=>"等待保存回执", "saved"=>"已保存", "failed"=>"失败", _=>"待传输"
    };
    private static string BatchState(string state) => state switch
    {
        "staging"=>"正在提交清单", "pending"=>"等待接受", "accepted"=>"传输中", "saved"=>"全部已保存", "partial"=>"部分失败",
        "failed"=>"传输失败", "cancelled"=>"已取消", "expired"=>"已过期", "rejected"=>"已拒绝", "interrupted"=>"进程中断", _=>state
    };
    private async Task RetryBatch(BatchStatus row)
    {
        if(dialogOpen||lan is null||!lan.Enabled) return;
        dialogOpen=true;
        try
        {
            var scan=await Task.Run(()=>lan.Files.Batch.RetryScan(row));
            var peer=lan.Files.Peers.Single(p=>p.Hello.DeviceId==row.Recipient);
            var dialog=TransferDialog("确认重试失败项","取消");dialog.PrimaryButtonText="重新发送邀请";
            dialog.Content=new ScrollViewer{MaxHeight=350,Content=TransferText($"发送给 {peer.Hello.Name}\n以下来源按当前位置重新检查，请确认当前内容：\n"+string.Join("\n",scan.Items.Select(i=>$"{i.Path} · {FileSize(i.Size)}")))};
            if(await dialog.ShowAsync()==ContentDialogResult.Primary) lan.Files.Batch.Offer(scan,peer,row.Task.Id);
        }
        catch(Exception error) { ShowStatus(error.Message); }
        finally { dialogOpen=false; }
    }
    private async Task SendBatch(string[] initial)
    {
        if(dialogOpen||lan is null||!lan.Enabled) { ShowStatus("请先开启 LAN 并配对设备。"); return; }
        var paths=initial.ToList(); var manager=lan.Files.Batch; var selection=new StackPanel{Spacing=6};
        var progress=TransferText(""); var targets=new ComboBox{Header="接收设备",HorizontalAlignment=HorizontalAlignment.Stretch};
        foreach(var peer in lan.Files.Peers) targets.Items.Add(new ComboBoxItem{Tag=peer,Content=$"{peer.Hello.Name} · {manager.Capability(peer)}"});
        targets.SelectedIndex=targets.Items.Count>0?0:-1;
        var addFiles=new Button{Content="添加文件…"}; var addFolder=new Button{Content="添加文件夹…"}; var scanButton=new Button{Content="扫描并预览"};
        var dialog=TransferDialog("发送文件与文件夹","取消"); dialog.PrimaryButtonText="发送"; dialog.IsPrimaryButtonEnabled=false;
        BatchScan? scan=null; using var stop=new CancellationTokenSource();
        void Reset() { scan=null; dialog.IsPrimaryButtonEnabled=false; Refresh(); }
        void Refresh()
        {
            selection.Children.Clear();
            foreach(var path in paths.ToArray())
            {
                var remove=new Button{Content=$"移除 · {path}",HorizontalAlignment=HorizontalAlignment.Stretch};
                remove.Click+=(_,_)=>{paths.Remove(path); Reset();}; selection.Children.Add(remove);
            }
        }
        addFiles.Click+=async (_,_)=>
        {
            var picker=new FileOpenPicker(); picker.FileTypeFilter.Add("*"); WinRT.Interop.InitializeWithWindow.Initialize(picker,host.Hwnd);
            foreach(var file in await picker.PickMultipleFilesAsync()) if(!paths.Contains(file.Path)) paths.Add(file.Path);
            Reset();
        };
        addFolder.Click+=async (_,_)=>{if(await PickTransferFolder(host.Hwnd) is {} path) { if(!paths.Contains(path)) paths.Add(path); Reset(); }};
        scanButton.Click+=async (_,_)=>
        {
            addFiles.IsEnabled=addFolder.IsEnabled=scanButton.IsEnabled=false; selection.IsHitTestVisible=false;
            try
            {
                var result=await Task.Run(()=>BatchFileSystem.Scan(paths,stop.Token,(f,d,b)=>DispatcherQueue.TryEnqueue(()=>progress.Text=$"扫描中 · {f} 文件 · {d} 目录 · {FileSize(b)}")),stop.Token);
                if(result.Errors.Length>0) { progress.Text=string.Join("\n",result.Errors)+"\n请移除或重新选择以上来源。"; return; }
                scan=result; var summary=BatchContract.Summary(Protocol.Id(),result.Items);
                progress.Text=$"{string.Join("、",summary.Roots)}\n{summary.Files} 文件 · {summary.Directories} 目录 · {FileSize(summary.KnownBytes)}";
                dialog.IsPrimaryButtonEnabled=true;
            }
            catch(OperationCanceledException) { }
            catch(Exception ex) { progress.Text=ex.Message; }
            finally { addFiles.IsEnabled=addFolder.IsEnabled=scanButton.IsEnabled=true; selection.IsHitTestVisible=true; }
        };
        dialog.Content=new StackPanel{Spacing=10,Children={addFiles,addFolder,new ScrollViewer{MaxHeight=180,Content=selection},scanButton,progress,targets}};
        Refresh(); dialogOpen=true;
        string? v1=null; TrustedPeer? chosen=null;
        dialog.PrimaryButtonClick+=(_,args)=>
        {
            if(scan is null||targets.SelectedItem is not ComboBoxItem{Tag:TrustedPeer peer}) { args.Cancel=true; return; }
            try
            {
                if(scan.Items.Length==1&&scan.Items[0].Kind=="file"&&scan.Items[0].Size<=FileTransfers.Limit) { v1=scan.Sources[scan.Items[0].Id].Path; chosen=peer; }
                else manager.Offer(scan,peer);
            }
            catch(Exception ex) { progress.Text=ex.Message; args.Cancel=true; }
        };
        try { await dialog.ShowAsync(); }
        finally { stop.Cancel(); dialogOpen=false; }
        if(v1 is not null) await SendFile(v1,chosen!.Hello.DeviceId);
    }
}


