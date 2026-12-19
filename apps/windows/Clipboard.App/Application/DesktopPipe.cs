using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
namespace Clip;

internal static class DesktopPipe
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        IncludeFields = true,
        TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(
            DesktopJsonContext.Default, new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver())
    };
    private const int Limit = 32 * 1024 * 1024;
    internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > Limit) throw new InvalidDataException("界面消息超过大小限制。");
        var size = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
        await stream.WriteAsync(size, token).ConfigureAwait(false); await stream.WriteAsync(bytes, token).ConfigureAwait(false); await stream.FlushAsync(token).ConfigureAwait(false);
    }
    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var size = new byte[4]; await stream.ReadExactlyAsync(size, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length <= 0 || length > Limit) throw new InvalidDataException("无效的界面消息长度。");
        var bytes = new byte[length]; await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("无效的界面消息。");
    }
    internal static JsonElement Element(object? value) => JsonSerializer.SerializeToElement(value, Json);
    [DllImport("kernel32.dll", SetLastError=true)]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError=true)]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}

internal sealed class DesktopPipeServer : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Func<int,bool> authorize;
    private readonly Func<UiRequest,Task<object?>> handle;
    private readonly List<Task> clients = [];
    private readonly Task accept;
    internal string Name { get; } = "Clip.Desktop." + Guid.NewGuid().ToString("N");
    internal DesktopPipeServer(Func<int,bool> authorize, Func<UiRequest,Task<object?>> handle)
    { this.authorize=authorize; this.handle=handle; accept=Task.Run(AcceptAsync); }
    private async Task AcceptAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 16, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(stop.Token); }
                catch { pipe.Dispose(); throw; }
                clients.RemoveAll(task => task.IsCompleted);
                clients.Add(ServeAsync(pipe));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                if (!DesktopPipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle,out var pid) || !authorize((int)pid)) return;
                var request = await DesktopPipe.ReadAsync<UiRequest>(pipe, timeout.Token);
                UiReply reply;
                try { reply = new(DesktopPipe.Element(await handle(request))); }
                catch (Exception error)
                {
                    Diagnostics.Log("ui-command",error);
                    reply = new(DesktopPipe.Element(null), error is HotkeyConflictException ? "hotkey-conflict" :
                        error is InvalidOperationException ? error.Message : "后台操作未完成，请重试。");
                }
                await DesktopPipe.WriteAsync(pipe,reply,timeout.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or System.Text.Json.JsonException) { }
        }
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel(); await accept; await Task.WhenAll(clients); stop.Dispose();
    }
}

internal sealed class DesktopPipeClient(string name, int parentId, DesktopState initial) : IDesktopPeer
{
    internal int ParentId => parentId;
    public DesktopState State { get; internal set; } = initial;
    public T Call<T>(string operation, object? value = null) => CallAsync<T>(operation,value).GetAwaiter().GetResult();
    public async Task<T> CallAsync<T>(string operation, object? value = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000,timeout.Token).ConfigureAwait(false);
        if (!DesktopPipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle,out var pid) || pid != parentId)
            throw new IOException("后台进程身份不匹配。");
        await DesktopPipe.WriteAsync(pipe,new UiRequest(operation,DesktopPipe.Element(value)),timeout.Token).ConfigureAwait(false);
        var response = await DesktopPipe.ReadAsync<UiReply>(pipe,timeout.Token).ConfigureAwait(false);
        if (response.Error == "hotkey-conflict") throw new HotkeyConflictException();
        if (response.Error is not null) throw new InvalidOperationException(response.Error);
        return response.Value.Deserialize<T>(DesktopPipe.Json)!;
    }
}
