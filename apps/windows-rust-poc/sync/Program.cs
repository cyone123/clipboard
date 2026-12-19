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
        return 1;
    }
}
