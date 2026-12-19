using Clip.Lan;

namespace Clip;

internal static class Program
{
    internal static string DataDirectory { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipRustPoc");

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--self-test"])
        {
            DataDirectory = Path.Combine(Path.GetTempPath(), "ClipRustSync-" + Guid.NewGuid().ToString("N"));
            return Checks.Run().GetAwaiter().GetResult();
        }
        if (args is ["--host-check"])
        {
            DataDirectory = Path.Combine(Path.GetTempPath(), "ClipRustHost-" + Guid.NewGuid().ToString("N"));
            try { return RunHost(true); }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (Directory.Exists(DataDirectory)) Directory.Delete(DataDirectory,true);
            }
        }
        return args is ["--host"] ? RunHost(false) : 1;
    }

    private static int RunHost(bool test)
    {
        if (!Console.IsInputRedirected) return 1;
        using var instance = new Mutex(true, test ? null : @"Local\ClipRustPoc.Sync", out var first);
        if (!first) return 2;
        ApplicationConfiguration.Initialize();
        try
        {
            using var center = new Center();
            center.Start();
            if (test) center.BeginInvoke(() => Console.WriteLine("ready"));
            Application.Run();
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e.GetType().Name); return 1; }
    }
}
