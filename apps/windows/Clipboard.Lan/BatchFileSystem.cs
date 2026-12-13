using System.Text;
using System.Text.RegularExpressions;

namespace Clip.Lan;

public sealed record BatchSource(string Path, long Size, long Modified);
public sealed record BatchScan(BatchItem[] Items, Dictionary<string,BatchSource> Sources, string[] Errors)
{
    public Stream Open(BatchItem item)
    {
        var source = Sources[item.Id];
        BatchFileSystem.NoLinks(source.Path);
        var info = new FileInfo(source.Path);
        if (!info.Exists || info.Length != source.Size || info.LastWriteTimeUtc.Ticks != source.Modified) throw new IOException("来源已改变或删除，请重新确认。");
        return new FileStream(source.Path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan);
    }
}

public static class BatchFileSystem
{
    public static void NoLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("不支持符号链接或目录联接点。");
    }
    public static BatchScan Scan(IEnumerable<string> selection, CancellationToken token, Action<int,int,long>? progress = null)
    {
        var items = new List<BatchItem>(); var sources = new Dictionary<string,BatchSource>(); var errors = new List<string>();
        var selected = selection.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var roots = selected.Where(path => !selected.Any(parent => parent != path && Directory.Exists(parent) && path.StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))).ToArray();
        var names = new HashSet<string>(StringComparer.Ordinal); int files=0, directories=0; long bytes=0;
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)).Normalize(NormalizationForm.FormC);
            var unique = name; for (var i=1;!names.Add(unique);i++) unique = name + $" ({i})";
            Visit(root,unique);
        }
        if (errors.Count == 0)
            try { BatchContract.Validate(items.ToArray()); }
            catch(InvalidDataException) { errors.Add("目录层级、名称或清单大小不符合传输要求，请减少选择范围或调整来源名称。"); }
        return new(items.ToArray(),sources,errors.ToArray());
        void Visit(string path, string relative)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                NoLinks(path);
                if (items.Count >= BatchContract.MaxEntries) throw new IOException("超过每任务10000个条目上限。");
                var id = Protocol.Id();
                if (Directory.Exists(path))
                {
                    items.Add(new(id,"directory",relative,null)); directories++; progress?.Invoke(files,directories,bytes);
                    foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal)) Visit(child,relative+"/"+Path.GetFileName(child).Normalize(NormalizationForm.FormC));
                }
                else
                {
                    var info = new FileInfo(path);
                    using (File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read)) { }
                    sources[id] = new(path,info.Length,info.LastWriteTimeUtc.Ticks);
                    items.Add(new(id,"file",relative,info.Length)); files++; bytes=checked(bytes+info.Length); progress?.Invoke(files,directories,bytes);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { errors.Add($"{path}: {e.Message}"); }
        }
    }
    public static string SafeName(string name)
    {
        var value = string.Concat(name.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        if (value.Length == 0) value = "文件";
        if (Regex.IsMatch(value.Split('.')[0], @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])$",RegexOptions.IgnoreCase)) value = "_"+value;
        return value.Length > 200 ? value[..200] : value;
    }
}

public sealed class BatchFolder
{
    public string DirectoryPath { get; }
    public Dictionary<string,string> Mapping { get; }
    private readonly string temporaryNamespace=Protocol.Id();
    private readonly Action<string,string?> partial;
    private readonly Action<string,string> saved;
    public BatchFolder(string directory, BatchItem[] items, Action<string,string>? saved = null, Action<string,string?>? partial = null, Dictionary<string,string>? reuse = null)
    {
        BatchContract.Validate(items); DirectoryPath=Path.GetFullPath(directory); BatchFileSystem.NoLinks(DirectoryPath);
        if (new DriveInfo(Path.GetPathRoot(DirectoryPath)!).AvailableFreeSpace < items.Sum(i => i.Size ?? 0)) throw new IOException("保存目录空间不足。");
        var probe = Path.Combine(DirectoryPath,".clip-probe-"+Protocol.Id()); using (File.Create(probe)) { } File.Delete(probe);
        this.saved = saved ?? ((_,_) => {}); this.partial=partial ?? ((_,_) => {});
        Mapping = new(StringComparer.Ordinal);
        foreach (var item in items.OrderBy(x => x.Path.Count(c => c=='/')))
        {
            var parent = item.Path.Contains('/') ? Mapping[item.Path[..item.Path.LastIndexOf('/')]] : DirectoryPath;
            var name = BatchFileSystem.SafeName(item.Path.Split('/')[^1]);
            if (reuse is not null && reuse.TryGetValue(item.Path,out var previous))
            {
                var full = Path.GetFullPath(previous);
                Protocol.Require(full.StartsWith(DirectoryPath+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(full)==parent);
                if (File.Exists(full) || Directory.Exists(full)) BatchFileSystem.NoLinks(full);
                Mapping[item.Path]=full; continue;
            }
            var target=Path.Combine(parent,name);
            for(var i=1;File.Exists(target)||Directory.Exists(target)||Mapping.Values.Contains(target,StringComparer.OrdinalIgnoreCase);i++)
                target=Path.Combine(parent,$"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
            Mapping[item.Path]=target;
        }
    }
    public string CreateDirectory(BatchItem item)
    {
        var path=Mapping[item.Path]; EnsureParents(path); Directory.CreateDirectory(path); BatchFileSystem.NoLinks(path); saved(item.Id,path); return path;
    }
    private void EnsureParents(string path)
    {
        var parent=Path.GetDirectoryName(path)!;
        // Parents must be created explicitly by their own manifest entries.
        BatchFileSystem.NoLinks(parent);
    }
    public IFileDestination Prepare(BatchItem item)
    {
        var path=Mapping[item.Path]; EnsureParents(path);
        var temporaryId=Protocol.Hash(Protocol.Fields(temporaryNamespace,item.Id))[..32];
        return new Destination(path,temporaryId,p=>saved(item.Id,p),p=>partial(temporaryId,p));
    }
    private sealed class Destination : IFileDestination
    {
        private readonly string path,temporary; private readonly FileStream stream; private readonly Action<string> saved; private readonly Action<string?> record;
        public Destination(string path,string id,Action<string> saved,Action<string?> record)
        {
            this.path=path; this.saved=saved; this.record=record; temporary=Path.Combine(Path.GetDirectoryName(path)!,".clip-"+id+".part");
            stream=new(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous);
            try { record(temporary); } catch { Dispose(); throw; }
        }
        public Stream Stream=>stream;
        public void Commit() { stream.Flush(true); stream.Dispose(); BatchFileSystem.NoLinks(Path.GetDirectoryName(path)!); File.Move(temporary,path); saved(path); }
        public void Dispose() { stream.Dispose(); File.Delete(temporary); record(null); }
    }
}
