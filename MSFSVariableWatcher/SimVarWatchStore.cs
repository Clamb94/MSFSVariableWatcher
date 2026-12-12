using System.Text.Json;
using System.Text.Json.Serialization;

namespace MSFSVariableWatcher
{
    /// <summary>
    /// What to watch: a SimVar name, its index (0 = none), the unit to read it in, and
    /// whether it is a string. Two watches with the same key are the same watch.
    /// </summary>
    public sealed record SimVarKey(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("unit")] string Unit,
        [property: JsonPropertyName("isString")] bool IsString)
    {
        /// <summary>The name as SimConnect expects it, e.g. "GENERAL ENG RPM:1".</summary>
        [JsonIgnore]
        public string FullName => Index > 0 ? $"{Name}:{Index}" : Name;

        /// <summary>Case-insensitive identity, so "plane altitude" and "PLANE ALTITUDE" match.</summary>
        public bool SameAs(SimVarKey other)
            => string.Equals(FullName, other.FullName, StringComparison.OrdinalIgnoreCase)
               && IsString == other.IsString
               && (IsString || string.Equals(Unit, other.Unit, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Persists the SimVar watch list to %LOCALAPPDATA%\MSFSVariableWatcher\simvars.json so it
    /// survives between launches. All IO is best-effort: failures are logged and swallowed.
    /// Only <see cref="SimConnectService"/> calls this, under its own lock.
    /// </summary>
    public static class SimVarWatchStore
    {
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MSFSVariableWatcher",
            "simvars.json");

        public static List<SimVarKey> Load()
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return new List<SimVarKey>();
                }

                var keys = JsonSerializer.Deserialize<List<SimVarKey>>(File.ReadAllText(FilePath));
                return keys?.Where(k => !string.IsNullOrWhiteSpace(k.Name)).ToList() ?? new List<SimVarKey>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not load SimVar watch list: {ex.Message}");
                return new List<SimVarKey>();
            }
        }

        public static void Save(IEnumerable<SimVarKey> keys)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var json = JsonSerializer.Serialize(keys.ToList(), new JsonSerializerOptions { WriteIndented = true });

                // Write-then-rename so a crash mid-write cannot leave a truncated file.
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not save SimVar watch list: {ex.Message}");
            }
        }
    }
}
