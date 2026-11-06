using System.Runtime.InteropServices;
using System.Text;

namespace Clip.Lan;

public interface IDavCredentials
{
    (string User,string Password)? Load(string profile);
    void Save(string profile,string user,string password);
    void Delete(string profile);
}
public sealed class WindowsCredentialStore : IDavCredentials
{
    public (string User,string Password)? Load(string profile)=>WindowsDavCredentials.Load(profile);
    public void Save(string profile,string user,string password)=>WindowsDavCredentials.Save(profile,user,password);
    public void Delete(string profile)=>WindowsDavCredentials.Delete(profile);
}

public static class WindowsDavCredentials
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Credential
    { public uint Flags, Type; public string Target; public string? Comment; public long LastWritten; public uint Size; public nint Blob; public uint Persist, Attributes; public nint Attribute; public string? Alias; public string User; }
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Write(ref Credential value, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Read(string target, uint type, uint flags, out nint value);
    [DllImport("advapi32.dll")] private static extern void CredFree(nint value);
    [DllImport("advapi32.dll", EntryPoint="CredDeleteW", CharSet=CharSet.Unicode)] private static extern bool CredDelete(string target,uint type,uint flags);
    public static void Delete(string profile) => CredDelete("Clip/WebDAV/"+profile,1,0);
    public static void Save(string profile, string user, string password)
    {
        var bytes = Encoding.UTF8.GetBytes(password); var blob = Marshal.AllocHGlobal(bytes.Length);
        try { Marshal.Copy(bytes, 0, blob, bytes.Length); var value = new Credential { Type = 1, Target = "Clip/WebDAV/" + profile, User = user, Size = (uint)bytes.Length, Blob = blob, Persist = 2 }; if (!Write(ref value, 0)) throw new System.ComponentModel.Win32Exception(); }
        finally { Marshal.FreeHGlobal(blob); Array.Clear(bytes); }
    }
    public static (string User, string Password)? Load(string profile)
    {
        if (!Read("Clip/WebDAV/" + profile, 1, 0, out var pointer)) return null;
        try { var value = Marshal.PtrToStructure<Credential>(pointer); var bytes = new byte[value.Size]; Marshal.Copy(value.Blob, bytes, 0, bytes.Length); return (value.User, Encoding.UTF8.GetString(bytes)); }
        finally { CredFree(pointer); }
    }
}
