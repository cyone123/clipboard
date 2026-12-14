using System.Diagnostics;
using System.Security.Cryptography;
using Clip;
using Clip.Lan;

internal sealed record ValidationEntry(string Path, string Kind, long? Size, string? Hash);
internal sealed record ValidationDataset(string Name, string Root, ValidationEntry[] Entries)
{
    public long Bytes => Entries.Sum(x => x.Size ?? 0);
}

internal static class BatchValidation
{
    internal static ValidationDataset[] Read(string root) => Protocol.Decode<ValidationDataset[]>(File.ReadAllText(Path.Combine(root,"catalog.json")));
    internal static void Create(string root)
    {
        Directory.CreateDirectory(root);
        var datasets = new List<ValidationDataset>();
        foreach (var name in new[]{"baseline","large","mixed","small"})
        {
            var directory = Directory.CreateDirectory(Path.Combine(root,name)).FullName;
            var entries = new List<ValidationEntry> { new(name,"directory",null,null) };
            void Dir(string path) { Directory.CreateDirectory(Path.Combine(directory,path)); entries.Add(new(name+"/"+path.Replace('\\','/'),"directory",null,null)); }
            void FileData(string path, long size, int seed)
            {
                var buffer = Enumerable.Range(0,65536).Select(i=>(byte)((i*31+seed)%251)).ToArray();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var output = new FileStream(Path.Combine(directory,path),FileMode.Create,FileAccess.Write,FileShare.Read,65536);
                for(long remaining=size;remaining>0;) { var count=(int)Math.Min(buffer.Length,remaining); output.Write(buffer,0,count);hash.AppendData(buffer,0,count);remaining-=count; }
                entries.Add(new(name+"/"+path.Replace('\\','/'),"file",size,Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()));
            }
            switch(name)
            {
                case "baseline": FileData("baseline.bin",32L*1024*1024,1); break;
                case "large": FileData("超过1GiB.bin",(1L<<30)+65536,2); break;
                case "mixed":
                    Dir("嵌套");Dir("嵌套/空目录"); FileData("first.bin",600L*1024*1024,3);FileData("嵌套/second.bin",600L*1024*1024,4);FileData("嵌套/零字节",0,5);FileData("中文.txt",1234,6);break;
                case "small":
                    Dir("空目录");
                    for(var bucket=0;bucket<10;bucket++) { Dir($"目录{bucket:D2}");for(var i=0;i<100;i++) FileData($"目录{bucket:D2}/{i:D3}.txt",127+(i%7),i+bucket); }
                    break;
            }
            datasets.Add(new(name,directory,entries.ToArray()));
            Console.WriteLine($"Generated {name}: {entries.Count} entries / {entries.Sum(x=>x.Size??0)} bytes");
        }
        File.WriteAllText(Path.Combine(root,"catalog.json"),Protocol.Encode(datasets));
    }
    internal static ValidationEntry[] Verify(ValidationDataset dataset,string target)
    {
        var actual = Directory.EnumerateFileSystemEntries(target,"*",SearchOption.AllDirectories).Select(path=>
        {
            var relative = Path.GetRelativePath(target,path).Replace('\\','/');
            if(Directory.Exists(path)) return new ValidationEntry(relative,"directory",null,null);
            using var stream = File.OpenRead(path);
            return new ValidationEntry(relative,"file",stream.Length,Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant());
        }).OrderBy(x=>x.Path,StringComparer.Ordinal).ToArray();
        if(!actual.SequenceEqual(dataset.Entries.OrderBy(x=>x.Path,StringComparer.Ordinal))) throw new Exception("Directory tree, byte length or SHA-256 mismatch: "+dataset.Name);
        return actual;
    }
    private sealed class MemorySample : IDisposable
    {
        private readonly Process process=Process.GetCurrentProcess();
        private readonly Timer timer;
        private readonly object gate=new();
        public long HeapPeak,PrivatePeak,WorkingSetPeak;
        public readonly long HeapBefore=GC.GetTotalMemory(false);
        public MemorySample() { Sample(); timer=new(_=>Sample(),null,50,50); }
        private void Sample() { lock(gate) { process.Refresh();HeapPeak=Math.Max(HeapPeak,GC.GetTotalMemory(false));PrivatePeak=Math.Max(PrivatePeak,process.PrivateMemorySize64);WorkingSetPeak=Math.Max(WorkingSetPeak,process.WorkingSet64); } }
        public void Finish() { timer.Change(Timeout.Infinite,Timeout.Infinite);Sample(); }
        public void Dispose() { timer.Dispose();process.Dispose(); }
    }
    internal static async Task Windows(string root,string output)
    {
        var measurements=new List<object>();var datasets=Read(root);var runId=Protocol.Id();
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        foreach(var concurrency in new[]{1,2}) foreach(var dataset in datasets)
        {
            var work=Path.Combine(root,"windows",runId,$"{concurrency}-{dataset.Name}");Directory.CreateDirectory(work);
            var target=Directory.CreateDirectory(Path.Combine(work,"received")).FullName;
            var senderStore=new HistoryRepository(Path.Combine(work,"sender"));var receiverStore=new HistoryRepository(Path.Combine(work,"receiver"));
            using var senderId=new DeviceIdentity(Protocol.Id(),"validation sender",ECDsa.Create(ECCurve.NamedCurves.nistP256));senderId.SetListenPort(Protocol.Port);
            using var receiverId=new DeviceIdentity(Protocol.Id(),"validation receiver",ECDsa.Create(ECCurve.NamedCurves.nistP256));receiverId.SetListenPort(Protocol.Port);
            var sender=new LanBatchManager(senderId,senderStore);var receiver=new LanBatchManager(receiverId,receiverStore,concurrency);
            sender.Server.Start();receiver.Server.Start();var endpoint=new SyncEndpoint(senderId,senderStore);
            await using var host=await LanHttpsHost.Start(senderId,endpoint.Dispatch,0,true,authenticate:endpoint.Authenticate,batches:sender.Server);
            var peer=new TrustedPeer(receiverId.Hello,null);senderStore.SavePeer(peer);receiverStore.SavePeer(new(senderId.Hello,host.Address.ToString()));
            using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(20));var senderJob=sender.Run(stop.Token);var receiverJob=receiver.Run(stop.Token);
            try
            {
                for(var i=0;!sender.Supported(peer)&&i<200;i++)await Task.Delay(25,stop.Token);
                var scan=BatchFileSystem.Scan([dataset.Root],stop.Token);var id=sender.Offer(scan,peer);
                BatchStatus? invite=null;
                for(var i=0;invite is null&&i<200;i++) { invite=receiver.Rows.FirstOrDefault(x=>x.Task.Id==id);if(invite is null)await Task.Delay(25,stop.Token); }
                if(invite is null)throw new Exception("Missing benchmark invitation");
                var exchanges=0;using var trafficStop=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var traffic=Task.Run(async()=>
                {
                    using var sync=new SyncConnection(receiverId,new(senderId.Hello,host.Address.ToString()));
                    try { while(!trafficStop.IsCancellationRequested) {
                        if(sender.Server.Results(id).Any(x=>x.State=="transferring")) { Protocol.Decode<ExchangeResult>(await sync.Call("exchange",Protocol.Encode(new ExchangeRequest([],[])),trafficStop.Token));Interlocked.Increment(ref exchanges); }
                        await Task.Delay(100,trafficStop.Token);
                    } }catch(OperationCanceledException)when(trafficStop.IsCancellationRequested){}
                });
                using var memory=new MemorySample();var clock=Stopwatch.StartNew();
                await receiver.Decide(invite,"accept",target);clock.Stop();trafficStop.Cancel();await traffic;
                if(sender.Rows.Single(x=>x.Task.Id==id).State!="saved")throw new Exception("Benchmark batch did not save completely");
                var verify=Stopwatch.StartNew();var actual=Verify(dataset,target);verify.Stop();memory.Finish();
                if(dataset.Bytes>1L<<30 && memory.HeapPeak-memory.HeapBefore>256L*1024*1024)throw new Exception("Large body caused excessive managed heap growth");
                if(dataset.Bytes>32L*1024*1024&&exchanges==0)throw new Exception("No clipboard exchange completed during the file stream");
                var treeFile=Path.Combine(Path.GetDirectoryName(output)!,$"windows-{concurrency}-{dataset.Name}-tree.json");File.WriteAllText(treeFile,Protocol.Encode(actual));
                measurements.Add(new {direction="Windows-Windows",dataset=dataset.Name,concurrency,bytes=dataset.Bytes,entries=actual.Length,elapsedMs=clock.Elapsed.TotalMilliseconds,throughputMiBs=dataset.Bytes/1048576d/clock.Elapsed.TotalSeconds,heapBefore=memory.HeapBefore,heapPeak=memory.HeapPeak,privatePeak=memory.PrivatePeak,workingSetPeak=memory.WorkingSetPeak,verifyMs=verify.Elapsed.TotalMilliseconds,clipboardExchanges=exchanges,state="saved",tree=Path.GetFileName(treeFile)});
                File.WriteAllText(output,Protocol.Encode(measurements));Console.WriteLine($"PASS Windows {dataset.Name} concurrency={concurrency}: {clock.Elapsed.TotalSeconds:0.00}s, {dataset.Bytes/1048576d/clock.Elapsed.TotalSeconds:0.0} MiB/s, heap peak {memory.HeapPeak/1048576d:0.0} MiB");
            }
            finally { stop.Cancel();await Task.WhenAll(senderJob,receiverJob);sender.Server.Stop();receiver.Server.Stop(); }
            Directory.Delete(target,true);
        }
    }
    internal static async Task Server(string fixture,string root)
    {
        var datasets=Read(root);var directory=Path.Combine(root,"interop-server",Protocol.Id());
        var store=new HistoryRepository(directory);using var identity=DeviceIdentity.LoadWindows(Path.Combine(directory,"identity"));identity.SetListenPort(Protocol.Port);
        var endpoint=new SyncEndpoint(identity,store);endpoint.OpenPairing();var confirmed=false;
        endpoint.Changed+=()=>{if(!confirmed&&endpoint.PairCode is {} code){confirmed=true;endpoint.ConfirmPairing(code);}};
        var manager=new LanBatchManager(identity,store);manager.Server.Start();
        using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(30));Task run=Task.CompletedTask;var running=false;
        var prepared=new Dictionary<string,(BatchSummary Summary,BatchScan Scan)>();
        var offers=new List<object>();const string recipient="66666666666666666666666666666666";
        foreach(var concurrency in new[]{1,2})foreach(var dataset in datasets)
        {
            var scan=BatchFileSystem.Scan([dataset.Root],stop.Token);var summary=BatchContract.Summary(Protocol.Id(),scan.Items);
            prepared[summary.Id]=(summary,scan);
            offers.Add(new {id=summary.Id,dataset=dataset.Name,concurrency});
        }
        await using var host=await LanHttpsHost.Start(identity,endpoint.Dispatch,0,true,authenticate:endpoint.Authenticate,batches:manager.Server);
        File.WriteAllText(fixture,Protocol.Encode(new {address=host.Address.ToString(),hello=identity.Hello,root,datasets,offers,serverPid=Environment.ProcessId}));
        var accepted=new HashSet<string>();
        try { while(!stop.IsCancellationRequested) {
            if(!running && store.Peers().Any(x=>x.Hello.DeviceId==recipient)) { running=true;run=manager.Run(stop.Token); }
            var requestFile=Path.Combine(root,"request.json");
            if(running && File.Exists(requestFile)) {
                string? requested=null;
                try { requested=Protocol.Decode<string>(File.ReadAllText(requestFile)); }catch(IOException){}catch(System.Text.Json.JsonException){}
                if(requested is not null) {
                    var offer=prepared[requested];manager.Server.Offer(identity.Hello.DeviceId,recipient,offer.Summary,offer.Scan.Items,offer.Scan.Open);File.Delete(requestFile);
                }
            }
            foreach(var row in manager.Rows.Where(x=>x.Recipient==identity.Hello.DeviceId&&x.State=="pending")) {
                if(!accepted.Add(row.Task.Id))continue;
                var target=Directory.CreateDirectory(Path.Combine(root,"windows-receive",row.Task.Id)).FullName;
                await manager.Decide(row,"accept",target);
            }
            await Task.Delay(50,stop.Token);
        } }catch(OperationCanceledException)when(stop.IsCancellationRequested){}finally{stop.Cancel();await run;manager.Server.Stop();}
    }
}
