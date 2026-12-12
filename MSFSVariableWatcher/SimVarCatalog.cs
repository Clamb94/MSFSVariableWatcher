using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MSFSVariableWatcher
{
    /// <summary>A SimVar as listed in the SDK sample and docs.</summary>
    public sealed class SimVarInfo
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";

        /// <summary>The unit to read it with (a valid SimConnect unit string; empty for structs).</summary>
        [JsonPropertyName("unit")] public string Unit { get; set; } = "";

        /// <summary>LATLONALT/XYZ structure: needs its own SimConnect data type, not readable here yet.</summary>
        [JsonPropertyName("isStruct")] public bool IsStruct { get; set; }

        /// <summary>Docs page title, e.g. "Aircraft Engine Variables"; "Other" when undocumented.</summary>
        [JsonPropertyName("category")] public string Category { get; set; } = "";

        /// <summary>Docs index column, e.g. "Engine Index"; empty when the SimVar takes no index.</summary>
        [JsonPropertyName("index")] public string Index { get; set; } = "";

        [JsonPropertyName("description")] public string Description { get; set; } = "";

        /// <summary>Units as the docs write them, including enum value lists. Display only.</summary>
        [JsonPropertyName("docUnits")] public string DocUnits { get; set; } = "";

        /// <summary>Which SDK docs list it: "2024", "2020".</summary>
        [JsonPropertyName("sims")] public List<string> Sims { get; set; } = new();

        /// <summary>True when the SimVar is a string (e.g. TITLE, ATC ID).</summary>
        [JsonIgnore]
        public bool IsString => Unit.Equals("string", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool IsIndexed => !string.IsNullOrEmpty(Index);

        [JsonIgnore]
        public bool IsDeprecated
            => Description.Contains("deprecated", StringComparison.OrdinalIgnoreCase)
               || Description.Contains("no longer used", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The static SimVar catalogue behind search and autocomplete on the SimVars page (any
    /// name can still be watched, listed or not).
    ///
    /// SimVars cannot be enumerated from a running sim, so tools/gen-simvars builds the list
    /// from the MSFS SDK SimvarWatcher sample (reading units) and the SDK docs (category,
    /// index, description, documented units), and it is embedded in the exe.
    /// </summary>
    public static class SimVarCatalog
    {
        private const string ResourceName = "MSFSVariableWatcher.Data.SimVars.json";

        private sealed class CatalogFile
        {
            [JsonPropertyName("simVars")] public List<SimVarInfo> SimVars { get; set; } = new();
            [JsonPropertyName("units")] public List<string> Units { get; set; } = new();
        }

        private static readonly Lazy<CatalogFile> _file = new(Load);

        private static readonly Lazy<Dictionary<string, SimVarInfo>> _byName = new(
            () => _file.Value.SimVars
                .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase));

        public static IReadOnlyList<SimVarInfo> SimVars => _file.Value.SimVars;

        public static IReadOnlyList<string> Units => _file.Value.Units;

        private static readonly Lazy<IReadOnlyList<string>> _categories = new(
            () => SimVars.Select(s => s.Category).Distinct().OrderBy(c => c == "Other").ThenBy(c => c).ToList());

        public static IReadOnlyList<string> Categories => _categories.Value;

        /// <summary>
        /// Searches name and description: every whitespace-separated word must appear in one of
        /// them. Name matches rank first (prefix, then contains), then description-only matches.
        /// </summary>
        public static IEnumerable<SimVarInfo> Search(string text, string? category, bool hideDeprecated)
        {
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var phrase = string.Join(' ', words);

            return SimVars
                .Where(s => string.IsNullOrEmpty(category) || s.Category == category)
                .Where(s => !hideDeprecated || !s.IsDeprecated)
                .Where(s => words.All(w => s.Name.Contains(w, StringComparison.OrdinalIgnoreCase)
                                           || s.Description.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(s => phrase.Length == 0 ? 0
                    : s.Name.StartsWith(phrase, StringComparison.OrdinalIgnoreCase) ? 0
                    : words.All(w => s.Name.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 1
                    : 2)
                .ThenBy(s => s.Name, StringComparer.Ordinal);
        }

        public static SimVarInfo? Find(string name)
            => _byName.Value.TryGetValue(name.Trim(), out var info) ? info : null;

        private static CatalogFile Load()
        {
            try
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
                if (stream is null)
                {
                    Console.WriteLine($"SimVar catalogue resource '{ResourceName}' not found.");
                    return new CatalogFile();
                }

                return JsonSerializer.Deserialize<CatalogFile>(stream) ?? new CatalogFile();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not load SimVar catalogue: {ex.Message}");
                return new CatalogFile();
            }
        }
    }
}
