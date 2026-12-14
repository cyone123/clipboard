using System.ComponentModel;
using Clip.Lan;

namespace Clip;

public sealed class BatchTransferDetailRow
    : INotifyPropertyChanged
{
    private readonly string path;
    private string state = "pending";
    private string? error;
    private string? savedPath;

    public BatchTransferDetailRow(BatchItem item)
    {
        Id = item.Id;
        path = item.Path;
        Label = FormatLabel();
    }

    public string Id { get; }
    public string Label { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(BatchResult? result)
    {
        var nextState = result?.State ?? "pending";
        if (state == nextState && error == result?.Error && savedPath == result?.SavedPath) return;
        state = nextState;
        error = result?.Error;
        savedPath = result?.SavedPath;
        Label = FormatLabel();
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }

    private string FormatLabel()
    {
        var status = state switch
        {
            "transferring" => "传输中",
            "delivered" => "等待保存回执",
            "saved" => "已保存",
            "failed" => "失败",
            _ => "待传输"
        };
        return $"{path} · {status}" + (string.IsNullOrEmpty(error) ? "" : $" · {error}")
            + (string.IsNullOrEmpty(savedPath) ? "" : $" · {savedPath}");
    }
}
