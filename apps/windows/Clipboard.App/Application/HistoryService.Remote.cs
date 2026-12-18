namespace Clip;
internal sealed partial class HistoryService
{
    private readonly IDesktopPeer? remote;
    internal HistoryService(IDesktopPeer remote)
    {
        this.remote = remote;
        clipboard = null!; captures = null!; clock = () => Environment.TickCount64; log = Diagnostics.Log;
        Repository = new HistoryRepository(remote); Images = new(); Ready = Task.CompletedTask;
        Settings = remote.State.Settings;
    }
    internal void ApplyRemoteSettings(AppSettings settings) => Settings = settings;
    private async Task SaveRemoteSettingsAsync(AppSettings settings)
    {
        Settings = await remote!.CallAsync<AppSettings>("settings.save",settings);
        Changed?.Invoke();
    }
    internal Task ExecuteAsync(HistoryCommand command) => remote is not null
        ? remote.CallAsync<bool>("history.command",command)
        : ChangeQueueAsync(repository => ApplyCommand(repository,command));
    internal static void ApplyCommand(HistoryRepository repository, HistoryCommand command)
    {
        switch(command.Operation)
        {
            case "favorite": repository.SetFavorite(command.Ids!,command.Value); break;
            case "delete": repository.Delete(command.Ids); break;
            case "queue.add": repository.AddToQueue(command.Ids!); break;
            case "queue.remove": repository.RemoveQueueEntry(command.Ids![0]); break;
            case "queue.reorder": repository.ReorderQueue(command.Ids!,command.Revision); break;
            case "queue.clear": repository.ClearQueue(); break;
            case "queue.back": repository.BackQueue(); break;
            case "queue.restore": repository.RestorePreviousQueue(); break;
            default: throw new InvalidDataException("未知历史操作。");
        }
    }
}
