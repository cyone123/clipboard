
using Clip.Lan;

internal sealed class InteropFileDestination(string path) : IFileDestination
{
    private readonly MemoryStream stream = new();
    public Stream Stream => stream;
    public void Commit() => File.WriteAllBytes(path, stream.ToArray());
    public void Dispose() => stream.Dispose();
}
