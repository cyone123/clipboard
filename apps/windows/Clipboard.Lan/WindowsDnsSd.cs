using System.Net;
using System.Runtime.InteropServices;

namespace Clip.Lan;

/// <summary>Windows dnsapi DNS-SD adapter. Delegates and native requests live until completion/cancellation.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsDnsSd : IDisposable
{
    public sealed record Found(string Name, string Address);
    private const string Type = "_clip-sync._tcp.local";
    private readonly RegisterCallback registerCallback;
    private readonly BrowseCallback browseCallback;
    private readonly ResolveCallback resolveCallback;
    private readonly List<Found> found = [];
    private readonly List<nint> resolves = [];
    private nint service, registerRequest, browseRequest, cancel;
    private bool stopping;
    private bool registering, deregistering;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<WindowsDnsSd, byte> Roots = new();
    private readonly object gate = new();
    public event Action? Changed;
    public string? Error { get; private set; }
    public Found[] Results { get { lock (gate) return found.ToArray(); } }
    public WindowsDnsSd()
    {
        registerCallback = (status, _, instance) =>
        {
            lock (gate)
            {
                if (instance != 0 && instance != service) DnsServiceFreeInstance(instance);
                if (deregistering || status != 0)
                {
                    if (service != 0) DnsServiceFreeInstance(service); service = 0;
                    if (registerRequest != 0) Marshal.FreeHGlobal(registerRequest); registerRequest = 0;
                    registering = deregistering = false; ReleaseRoot();
                }
                else { registering = false; if (stopping) Deregister(); }
            }
        };
        resolveCallback = (status, context, instance) =>
        {
            try
            {
                if (status != 0 || instance == 0 || stopping) return;
                var info = Marshal.PtrToStructure<Instance>(instance);
                var host = Marshal.PtrToStringUni(info.Host); var name = Marshal.PtrToStringUni(info.Name);
                if (host is null || name is null || info.Port == 0) return;
                var address = info.Ip4 != 0 ? new IPAddress((uint)Marshal.ReadInt32(info.Ip4)).ToString() : host.TrimEnd('.');
                lock (gate) { if (found.Count >= 64) return; found.RemoveAll(f => f.Name == name); found.Add(new(name, $"https://{address}:{info.Port}/")); }
                Changed?.Invoke();
            }
            finally
            {
                if (instance != 0) DnsServiceFreeInstance(instance);
                lock (gate) { if (resolves.Remove(context)) { var req = Marshal.PtrToStructure<ResolveRequest>(context); Marshal.FreeHGlobal(req.Name); Marshal.FreeHGlobal(context); } }
                ReleaseRoot();
            }
        };
        browseCallback = (status, _, records) =>
        {
            try
            {
                if (status != 0 || stopping) return;
                for (var record = records; record != 0; record = Marshal.ReadIntPtr(record))
                {
                    if ((ushort)Marshal.ReadInt16(record, IntPtr.Size * 2) != 12) continue;
                    // DNS_RECORDW's fixed header is 32 bytes on Windows x64, union begins with PTR target pointer.
                    var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(record, 32)); if (name is null || !name.EndsWith(Type, StringComparison.OrdinalIgnoreCase) && !name.EndsWith(Type + ".", StringComparison.OrdinalIgnoreCase)) continue;
                    Resolve(name);
                }
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { Error = "发现结果不可解析，请手动填写地址"; }
            finally { if (records != 0) DnsRecordListFree(records, 1);
            if (status == 995) lock (gate)
            {
                if (browseRequest != 0) { Marshal.FreeHGlobal(Marshal.PtrToStructure<BrowseRequest>(browseRequest).Name); Marshal.FreeHGlobal(browseRequest); browseRequest = 0; }
                if (cancel != 0) { Marshal.FreeHGlobal(cancel); cancel = 0; } ReleaseRoot();
            }
            }
        };
    }
    public void Start(string deviceId, int port)
    {
        Protocol.Require(IntPtr.Size == 8 && Protocol.ValidId(deviceId) && port is > 0 and <= 65535);
        if (registerRequest != 0) { if (stopping) throw new InvalidOperationException("DNS-SD is stopping"); return; }
        Roots[this] = 0;
        stopping = false;
        var strings = new[] { "v", "id", "1", deviceId }.Select(Marshal.StringToHGlobalUni).ToArray();
        var keys = Marshal.AllocHGlobal(IntPtr.Size * 2); var values = Marshal.AllocHGlobal(IntPtr.Size * 2);
        try {
            Marshal.WriteIntPtr(keys, 0, strings[0]); Marshal.WriteIntPtr(keys, IntPtr.Size, strings[1]);
            Marshal.WriteIntPtr(values, 0, strings[2]); Marshal.WriteIntPtr(values, IntPtr.Size, strings[3]);
            service = DnsServiceConstructInstance($"Clip-{deviceId[..8]}.{Type}", Dns.GetHostName() + ".local", 0, 0, (ushort)port, 0, 0, 2, keys, values);
        } finally { foreach (var value in strings) Marshal.FreeHGlobal(value); Marshal.FreeHGlobal(keys); Marshal.FreeHGlobal(values); }
        if (service == 0) throw new InvalidOperationException("DNS-SD instance creation failed");
        registerRequest = Allocate(new RegisterRequest { Version = 1, Service = service, Callback = Marshal.GetFunctionPointerForDelegate(registerCallback) });
        registering = true; var status = DnsServiceRegister(registerRequest, 0);
        if (status != 9506 && status != 0) { registering = false; Error = "设备广播不可用，可使用手动地址"; Marshal.FreeHGlobal(registerRequest); registerRequest = 0; DnsServiceFreeInstance(service); service = 0; ReleaseRoot(); }
    }
    public void Browse()
    {
        if (browseRequest != 0) return;
        Roots[this] = 0;
        stopping = false; cancel = Marshal.AllocHGlobal(IntPtr.Size); Marshal.WriteIntPtr(cancel, 0);
        browseRequest = Allocate(new BrowseRequest { Version = 1, Name = Marshal.StringToHGlobalUni(Type), Callback = Marshal.GetFunctionPointerForDelegate(browseCallback) });
        var status = DnsServiceBrowse(browseRequest, cancel);
        if (status != 9506 && status != 0) { Error = "设备发现不可用，可使用手动地址"; Marshal.FreeHGlobal(Marshal.PtrToStructure<BrowseRequest>(browseRequest).Name); Marshal.FreeHGlobal(browseRequest); browseRequest = 0; Marshal.FreeHGlobal(cancel); cancel = 0; ReleaseRoot(); Changed?.Invoke(); }
    }
    private void Resolve(string name)
    {
        lock (gate)
        {
            if (stopping || resolves.Count >= 8) return;
            var memory = Marshal.AllocHGlobal(Marshal.SizeOf<ResolveRequest>());
            var request = new ResolveRequest { Version = 1, Name = Marshal.StringToHGlobalUni(name), Callback = Marshal.GetFunctionPointerForDelegate(resolveCallback), Context = memory };
            Marshal.StructureToPtr(request, memory, false); resolves.Add(memory);
            var status = DnsServiceResolve(memory, 0);
            if (status != 9506 && status != 0) { resolves.Remove(memory); Marshal.FreeHGlobal(request.Name); Marshal.FreeHGlobal(memory); }
        }
    }
    private static nint Allocate<T>(T value) where T : struct { var p = Marshal.AllocHGlobal(Marshal.SizeOf<T>()); Marshal.StructureToPtr(value, p, false); return p; }
    public void Dispose()
    {
        if (stopping) return; stopping = true;
        if (cancel != 0) DnsServiceBrowseCancel(cancel);
        lock (gate) { if (registerRequest != 0 && !registering) Deregister(); ReleaseRoot(); }
    }
    private void Deregister()
    {
        if (deregistering) return; deregistering = true;
        var status = DnsServiceDeRegister(registerRequest, 0);
        if (status != 9506 && status != 0) { Marshal.FreeHGlobal(registerRequest); registerRequest = 0; DnsServiceFreeInstance(service); service = 0; deregistering = false; ReleaseRoot(); }
    }
    private void ReleaseRoot() { lock (gate) if (registerRequest == 0 && browseRequest == 0 && resolves.Count == 0) Roots.TryRemove(this, out _); }
    [StructLayout(LayoutKind.Sequential)] private struct RegisterRequest { public uint Version, Interface; public nint Service, Callback, Context, Credentials; public int Unicast; }
    [StructLayout(LayoutKind.Sequential)] private struct BrowseRequest { public uint Version, Interface; public nint Name, Callback, Context; }
    [StructLayout(LayoutKind.Sequential)] private struct ResolveRequest { public uint Version, Interface; public nint Name, Callback, Context; }
    [StructLayout(LayoutKind.Sequential)] private struct Instance { public nint Name, Host, Ip4, Ip6; public ushort Port, Priority, Weight; public uint PropertyCount; public nint Keys, Values; public uint Interface; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void RegisterCallback(uint status, nint context, nint instance);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void BrowseCallback(uint status, nint context, nint records);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void ResolveCallback(uint status, nint context, nint instance);
    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)] private static extern nint DnsServiceConstructInstance(string name, string host, nint ip4, nint ip6, ushort port, ushort priority, ushort weight, uint properties, nint keys, nint values);
    [DllImport("dnsapi.dll")] private static extern uint DnsServiceRegister(nint request, nint cancel);
    [DllImport("dnsapi.dll")] private static extern uint DnsServiceDeRegister(nint request, nint cancel);
    [DllImport("dnsapi.dll")] private static extern uint DnsServiceBrowse(nint request, nint cancel);
    [DllImport("dnsapi.dll")] private static extern uint DnsServiceBrowseCancel(nint cancel);
    [DllImport("dnsapi.dll")] private static extern uint DnsServiceResolve(nint request, nint cancel);
    [DllImport("dnsapi.dll")] private static extern void DnsServiceFreeInstance(nint instance);
    [DllImport("dnsapi.dll")] private static extern void DnsRecordListFree(nint records, int freeType);
}
