using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clip;

// These types are needed by every new UI process, before its first window appears.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, IncludeFields = true)]
[JsonSerializable(typeof(DesktopState))]
[JsonSerializable(typeof(UiRequest))]
[JsonSerializable(typeof(UiReply))]
[JsonSerializable(typeof(UiPresence))]
[JsonSerializable(typeof(QueueView))]
[JsonSerializable(typeof(HistoryCommand))]
internal partial class DesktopJsonContext : JsonSerializerContext { }
