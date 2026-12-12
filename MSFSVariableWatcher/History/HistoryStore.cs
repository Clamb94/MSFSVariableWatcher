using System.Text.Json;
using System.Text.Json.Serialization;

namespace MSFSVariableWatcher.History
{
    /// <summary>A persisted history subscription (settings only, never the entries).</summary>
    public sealed record HistorySubscriptionConfig(
        [property: JsonPropertyName("kind")] HistoryKind Kind,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("simVar")] SimVarKey? SimVar,
        [property: JsonPropertyName("limit")] int Limit,
        [property: JsonPropertyName("minIntervalMs")] int MinIntervalMs);

    public interface IHistoryStore
    {
        IReadOnlyList<HistorySubscriptionConfig> Load();

        void Save(IReadOnlyList<HistorySubscriptionConfig> subscriptions);
    }

    /// <summary>
    /// %LOCALAPPDATA%\MSFSVariableWatcher\history.json. Best-effort like the other stores:
    /// failures are logged and swallowed. Only <see cref="VariableHistoryService"/> calls it, under its lock.
    /// </summary>
    public sealed class HistoryFileStore : IHistoryStore
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        private readonly string filePath;

        public HistoryFileStore()
            : this(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MSFSVariableWatcher",
                "history.json"))
        {
        }

        public HistoryFileStore(string filePath)
        {
            this.filePath = filePath;
        }

        public IReadOnlyList<HistorySubscriptionConfig> Load()
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    return Array.Empty<HistorySubscriptionConfig>();
                }
                return JsonSerializer.Deserialize<List<HistorySubscriptionConfig>>(File.ReadAllText(filePath), Options)
                       ?? new List<HistorySubscriptionConfig>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not load history subscriptions: {ex.Message}");
                return Array.Empty<HistorySubscriptionConfig>();
            }
        }

        public void Save(IReadOnlyList<HistorySubscriptionConfig> subscriptions)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                var tmp = filePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(subscriptions, Options));
                File.Move(tmp, filePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not save history subscriptions: {ex.Message}");
            }
        }
    }
}
