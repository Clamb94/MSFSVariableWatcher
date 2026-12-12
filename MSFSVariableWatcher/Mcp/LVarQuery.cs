using System.Text.RegularExpressions;

namespace MSFSVariableWatcher.Mcp
{
    /// <summary>
    /// Name matching shared by the MCP tools. "contains" is a list of space-separated words that
    /// must all appear in the name (any order, case-insensitive), so "fcu alt" finds
    /// "A32NX_FCU_ALT_MANAGED". "regex" is a .NET regex, case-insensitive. Both may be given;
    /// a name must then match both.
    /// </summary>
    public sealed class NameFilter
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

        private readonly string[] words;
        private readonly Regex? regex;

        private NameFilter(string[] words, Regex? regex)
        {
            this.words = words;
            this.regex = regex;
        }

        public static readonly NameFilter All = new(Array.Empty<string>(), null);

        /// <summary>Returns null (with <paramref name="error"/>) when the regex does not parse.</summary>
        public static NameFilter? Create(string? contains, string? regex, out string? error)
        {
            error = null;
            var words = (contains ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            Regex? compiled = null;
            if (!string.IsNullOrWhiteSpace(regex))
            {
                try
                {
                    compiled = new Regex(regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
                }
                catch (ArgumentException ex)
                {
                    error = $"Invalid regex: {ex.Message}";
                    return null;
                }
            }

            return new NameFilter(words, compiled);
        }

        public bool Matches(string name)
        {
            foreach (var word in words)
            {
                if (!name.Contains(word, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (regex is null)
            {
                return true;
            }

            try
            {
                return regex.IsMatch(name);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
    }

    public enum LVarSort
    {
        Name,
        Recent,
        Changes,
    }

    public sealed record LVarQueryOptions
    {
        public NameFilter Filter { get; init; } = NameFilter.All;

        /// <summary>Only LVARs whose last change is at most this many seconds old.</summary>
        public double? ChangedWithinSeconds { get; init; }

        /// <summary>Only LVARs that changed at least this often since tracking began.</summary>
        public long? MinChangeCount { get; init; }

        /// <summary>Names hidden unless <see cref="IncludeBlacklisted"/> (the UI's persisted blacklist).</summary>
        public IReadOnlySet<string> Blacklist { get; init; } = new HashSet<string>();

        public bool IncludeBlacklisted { get; init; }

        public LVarSort Sort { get; init; } = LVarSort.Name;
    }

    public static class LVarQuery
    {
        /// <summary>Filters and sorts the tracked LVARs. Paging is left to the caller.</summary>
        public static List<LVarState> Run(IEnumerable<LVarState> states, LVarQueryOptions options, DateTime utcNow)
        {
            var query = states.Where(s =>
                (options.IncludeBlacklisted || !options.Blacklist.Contains(s.Name))
                && options.Filter.Matches(s.Name)
                && (options.MinChangeCount is not { } min || s.ChangeCount >= min)
                && (options.ChangedWithinSeconds is not { } within
                    || (s.LastChangedUtc is { } changed && (utcNow - changed).TotalSeconds <= within)));

            return (options.Sort switch
            {
                LVarSort.Recent => query
                    .OrderByDescending(s => s.LastChangedUtc ?? DateTime.MinValue)
                    .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
                LVarSort.Changes => query
                    .OrderByDescending(s => s.ChangeCount)
                    .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
                _ => query.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
            }).ToList();
        }

        /// <summary>Parses "name" / "recent" / "changes" (case-insensitive); null or empty means name.</summary>
        public static bool TryParseSort(string? text, out LVarSort sort)
        {
            sort = LVarSort.Name;
            return string.IsNullOrWhiteSpace(text) || Enum.TryParse(text.Trim(), ignoreCase: true, out sort)
                && Enum.IsDefined(sort);
        }
    }
}
