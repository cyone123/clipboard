namespace Clip.Lan;

public static class DavDownload
{
    public static async Task<bool> Run(WebDavTransport transport,Change asset,string directory,Func<string,Task> install,CancellationToken token)
    {
        Directory.CreateDirectory(directory); var transfer=new BlobTransfer(directory);
        var metadata=Path.Combine(directory,asset.PayloadHash+".length"); var length=asset.ByteSize.ToString();
        if(!File.Exists(metadata) || File.ReadAllText(metadata)!=length) { transfer.Reset(asset); File.WriteAllText(metadata,length); }
        var offset=transfer.Offset(asset);
        while(offset<asset.ByteSize)
        {
            token.ThrowIfCancellationRequested(); var count=(int)Math.Min(Protocol.ChunkSize,asset.ByteSize-offset);
            var bytes=await transport.Request("GET",$"blobs/{asset.PayloadHash![..2]}/{asset.PayloadHash}",headers:new(){["Range"]=$"bytes={offset}-{offset+count-1}"},limit:(int)asset.ByteSize,token:token);
            if(bytes is null) return false;
            if(transport.LastStatus==206)
            {
                Protocol.Require(bytes.Length>0 && bytes.Length<=count && transport.LastRange==$"bytes {offset}-{offset+bytes.Length-1}/{asset.ByteSize}");
                if(await transfer.Append(asset,offset,bytes,install,token)) { File.Delete(metadata); return true; } offset+=bytes.Length;
            }
            else
            {
                Protocol.Require(transport.LastStatus==200 && bytes.LongLength==asset.ByteSize); transfer.Reset(asset); offset=0;
                while(offset<bytes.Length) { var part=bytes.AsSpan((int)offset,(int)Math.Min(Protocol.ChunkSize,bytes.Length-offset)).ToArray();
                    if(await transfer.Append(asset,offset,part,install,token)) { File.Delete(metadata); return true; } offset+=part.Length; }
            }
        }
        return false;
    }
}
