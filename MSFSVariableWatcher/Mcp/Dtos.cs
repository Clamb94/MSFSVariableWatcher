using System.ComponentModel;
using System.Text.Json.Serialization;

namespace MSFSVariableWatcher.Mcp
{
    /// <summary>The UI's persisted LVAR blacklist, as the MCP tools see it. Faked in tests.</summary>
    public interface IBlacklist
    {
        IReadOnlySet<string> Load();
    }

    public sealed class PersistedBlacklist : IBlacklist
    {
        public IReadOnlySet<string> Load() => BlacklistStore.Load();
    }

    /// <summary>A SimVar to read or watch, as an agent passes it.</summary>
    public sealed record SimVarRef(
        [property: Description("SimVar name, e.g. \"PLANE ALTITUDE\" or \"GENERAL ENG RPM:1\" (':N' = index). An 'A:' prefix is ignored.")]
        string Name,
        [property: Description("SimConnect unit, e.g. \"feet\", \"knots\", \"bool\", \"string\". Optional: defaults to the catalogue unit.")]
        string? Unit = null,
        [property: Description("Index for indexed SimVars (engine, tank, ...). Optional; same as ':N' in the name.")]
        int? Index = null);

    public sealed record StatusResult(
        bool FsuipcConnected,
        int LVarCount,
        int TrackedLVars,
        int HVarCount,
        bool SimConnectConnected,
        string SimConnectStatus,
        string? Aircraft,
        long ChangeSequence,
        DateTime ServerTimeUtc);

    public sealed record LVarInfo(
        string Name,
        double? Value,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? PreviousValue,
        long ChangeCount,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LastChangedSecondsAgo);

    public sealed record LVarListResult(
        int Total,
        int Offset,
        [property: JsonPropertyName("lvars")] IReadOnlyList<LVarInfo> LVars,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note);

    public sealed record LVarGetItem(
        string Name,
        bool Exists,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Value,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? PreviousValue,
        long ChangeCount,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LastChangedSecondsAgo);

    public sealed record MarkResult(int MarkId, long Sequence, DateTime CreatedUtc, int TrackedLVars, string Note);

    public sealed record LVarChangeInfo(
        string Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ValueAtMark,
        double? Value,
        bool NetChanged,
        bool New,
        long ChangesSinceMark,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LastChangedSecondsAgo);

    public sealed record ChangesResult(
        int MarkId,
        double SecondsSinceMark,
        int Total,
        IReadOnlyList<LVarChangeInfo> Changes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note);

    public sealed record RescanSummary(int Before, int After, int AddedCount, IReadOnlyList<string> Added);

    public sealed record NameListResult(int Total, int Offset, IReadOnlyList<string> Names, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note);

    public sealed record SimVarCatalogItem(
        string Name,
        string Unit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Index,
        string Category,
        string Description,
        string DocUnits,
        bool IsString,
        bool IsStruct,
        bool Deprecated,
        IReadOnlyList<string> Sims);

    public sealed record SimVarSearchResult(
        int Total,
        int Offset,
        IReadOnlyList<SimVarCatalogItem> Results,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Categories);

    public sealed record SimVarValue(
        string Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Value,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note);

    public sealed record SimVarWatchInfo(
        uint Id,
        string Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Value,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LastChangedSecondsAgo,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error);

    public sealed record SimVarWatchListResult(bool SimConnectConnected, string SimConnectStatus, IReadOnlyList<SimVarWatchInfo> Watches);

    public sealed record WatchChangeResult(string Name, bool Ok, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);

    public sealed record KEventItem(string Name, string Group, string Category, int ParameterCount, string Parameters, string Description);

    public sealed record KEventSearchResult(
        int Total,
        int Offset,
        IReadOnlyList<KEventItem> Results);
}
