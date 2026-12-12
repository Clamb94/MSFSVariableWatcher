using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MSFSVariableWatcher.History;

namespace MSFSVariableWatcher.Mcp
{
    public sealed record HistorySubscribeItem(
        string Name,
        bool Ok,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);

    public sealed record HistorySubscriptionDto(
        string Id,
        string Kind,
        string Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unit,
        int Limit,
        int MinIntervalMs,
        int Count,
        long Dropped,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LatestValue,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LatestText,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LatestSecondsAgo,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Warning);

    public sealed record HistoryEntryDto(
        long Seq,
        DateTime Utc,
        double SecondsAgo,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Value,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Delta);

    public sealed record HistorySeries(
        string Id,
        string Name,
        int Count,
        long Dropped,
        bool HasMore,
        IReadOnlyList<HistoryEntryDto> Entries);

    public sealed record HistoryGetResult(
        [property: Description("Pass this as afterSequence next time to get only newer entries.")] long Sequence,
        IReadOnlyList<HistorySeries> Series,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? NotFound);

    /// <summary>
    /// MCP tools for the shared variable history (<see cref="VariableHistoryService"/>): the same
    /// subscriptions the History page shows.
    /// </summary>
    [McpServerToolType]
    public sealed class HistoryTools
    {
        private const int MaxWaitSeconds = 60;

        private readonly VariableHistoryService history;
        private readonly ISimVarReader simVars;
        private readonly TimeProvider time;

        public HistoryTools(VariableHistoryService history, ISimVarReader simVars, TimeProvider time)
        {
            this.history = history;
            this.simVars = simVars;
            this.time = time;
        }

        [McpServerTool(Name = "history_subscribe", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
        [Description("Starts recording every change of the given LVARs and/or SimVars (time + value), keeping the newest `limit` entries each. " +
                     "Shared with the app's History page and persisted across restarts (values are not). Subscribing to a SimVar also adds it to the SimVars watch list. " +
                     "Subscribing again updates limit/minIntervalMs. Read the entries with history_get.")]
        public IReadOnlyList<HistorySubscribeItem> HistorySubscribe(
            [Description("LVAR names (an 'L:' prefix is ignored).")] string[]? lvars = null,
            [Description("SimVars; the unit defaults to the catalogue unit.")] SimVarRef[]? simvars = null,
            [Description("Entries to keep per variable, 1 to 10000 (default 1000). Oldest are dropped.")] int? limit = null,
            [Description("Coalesce changes faster than this (ms, 0 to 60000): at most one entry per interval, keeping the latest value. Useful for SimVars that change every frame.")] int? minIntervalMs = null)
        {
            if ((lvars?.Length ?? 0) + (simvars?.Length ?? 0) == 0)
            {
                throw new McpException("Pass at least one LVAR or SimVar.");
            }

            var results = new List<HistorySubscribeItem>();
            foreach (var name in lvars ?? Array.Empty<string>())
            {
                var info = history.SubscribeLVar(name, limit, minIntervalMs, out var error);
                results.Add(new HistorySubscribeItem(name, info is not null, info?.Id, error));
            }

            foreach (var r in simvars ?? Array.Empty<SimVarRef>())
            {
                var resolved = SimVarRequest.Resolve(r.Name, r.Unit, r.Index, SimVarCatalog.Find, out var error);
                if (resolved is null)
                {
                    results.Add(new HistorySubscribeItem(r.Name, false, null, error));
                    continue;
                }
                var info = history.SubscribeSimVar(resolved.Key, limit, minIntervalMs, out error);
                results.Add(new HistorySubscribeItem(resolved.Key.FullName, info is not null, info?.Id, error ?? resolved.Note));
            }
            return results;
        }

        [McpServerTool(Name = "history_unsubscribe", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
        [Description("Stops recording and deletes the history of the given subscriptions (by id or name), or of all with all=true. SimVars stay on the watch list.")]
        public IReadOnlyList<HistorySubscribeItem> HistoryUnsubscribe(
            [Description("Subscription ids (\"L:NAME\", \"A:NAME|unit\") or names.")] string[]? names = null,
            [Description("Remove every subscription.")] bool all = false)
        {
            if (all)
            {
                var count = history.Subscriptions.Count;
                history.UnsubscribeAll();
                return new[] { new HistorySubscribeItem("*", true, null, $"Removed {count} subscription(s).") };
            }

            return (names ?? Array.Empty<string>()).Select(name =>
            {
                var matches = history.Resolve(name);
                foreach (var m in matches)
                {
                    history.Unsubscribe(m.Id);
                }
                return new HistorySubscribeItem(name, matches.Count > 0, null, matches.Count > 0 ? null : "No such subscription.");
            }).ToList();
        }

        [McpServerTool(Name = "history_list", ReadOnly = true, OpenWorld = false)]
        [Description("Lists the history subscriptions with entry counts, settings and the latest value.")]
        public IReadOnlyList<HistorySubscriptionDto> HistoryList()
        {
            var now = time.GetUtcNow().UtcDateTime;
            var watches = simVars.Watches;
            return history.Subscriptions.Select(s => new HistorySubscriptionDto(
                s.Id,
                s.Kind == HistoryKind.LVar ? "lvar" : "simvar",
                s.Name,
                s.SimVar is { } key ? (key.IsString ? "string" : key.Unit) : null,
                s.Limit,
                s.MinIntervalMs,
                s.Count,
                s.Dropped,
                Num(s.Latest?.Number),
                s.Latest?.Text,
                s.Latest is { } l ? Math.Round((now - l.Utc).TotalSeconds, 1) : null,
                s.SimVar is { } k && !watches.Any(w => w.Key.SameAs(k))
                    ? "Not on the SimVars watch list, so no new values arrive. Subscribe again to re-add it."
                    : null)).ToList();
        }

        [McpServerTool(Name = "history_get", ReadOnly = true, OpenWorld = false)]
        [Description("Recorded entries (oldest first) of one or more subscriptions. Without afterSequence: the newest `limit` entries. " +
                     "With afterSequence (the `sequence` of a previous call): only newer entries, so polling returns each change once. " +
                     "waitSeconds > 0 blocks until at least one new entry arrives for these subscriptions (or the time runs out) - use it to follow values live.")]
        public async Task<HistoryGetResult> HistoryGet(
            [Description("Subscription ids or names. Empty = all subscriptions.")] string[]? names = null,
            [Description("Only entries after this sequence number.")] long? afterSequence = null,
            [Description("Max entries per subscription (default 200, max 10000).")] int limit = 200,
            [Description("Wait up to this many seconds (max 60) for a new entry if there is none yet.")] double waitSeconds = 0,
            CancellationToken cancellationToken = default)
        {
            if (double.IsNaN(waitSeconds) || waitSeconds < 0 || waitSeconds > MaxWaitSeconds)
            {
                throw new McpException($"waitSeconds must be between 0 and {MaxWaitSeconds}.");
            }
            limit = Math.Clamp(limit, 1, VariableHistoryService.MaxLimit);

            var notFound = new List<string>();
            List<HistorySubscriptionInfo> targets;
            if (names is null || names.Length == 0)
            {
                targets = history.Subscriptions.ToList();
            }
            else
            {
                targets = new List<HistorySubscriptionInfo>();
                foreach (var name in names)
                {
                    var matches = history.Resolve(name);
                    if (matches.Count == 0)
                    {
                        notFound.Add(name);
                    }
                    targets.AddRange(matches.Where(m => targets.All(t => t.Id != m.Id)));
                }
            }

            var cursor = afterSequence ?? history.Sequence;
            if (waitSeconds > 0 && targets.Count > 0)
            {
                using var elapsed = new CancellationTokenSource(TimeSpan.FromSeconds(waitSeconds), time);
                using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, elapsed.Token);
                try
                {
                    var seen = cursor;
                    while (!targets.Any(t => history.EntriesAfter(t.Id, cursor, 1).Entries.Count > 0))
                    {
                        await history.WaitForEntryAsync(seen, window.Token);
                        seen = history.Sequence;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Nothing new within waitSeconds.
                }
            }

            // Read the sequence before the entries: an entry landing in between shows up again next
            // time rather than never.
            var sequence = history.Sequence;
            var now = time.GetUtcNow().UtcDateTime;
            var series = targets.Select(t =>
            {
                var (entries, hasMore) = history.EntriesAfter(t.Id, afterSequence, limit);
                var current = history.Get(t.Id) ?? t;
                return new HistorySeries(t.Id, t.Name, current.Count, current.Dropped, hasMore,
                    entries.Select(e => new HistoryEntryDto(
                        e.Sequence, e.Utc, Math.Round((now - e.Utc).TotalSeconds, 3),
                        Num(e.Number), e.Text, Num(e.Delta))).ToList());
            }).ToList();

            return new HistoryGetResult(sequence, series, notFound.Count > 0 ? notFound : null);
        }

        [McpServerTool(Name = "history_clear", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
        [Description("Deletes the recorded entries of the given subscriptions but keeps recording.")]
        public IReadOnlyList<HistorySubscribeItem> HistoryClear(
            [Description("Subscription ids or names.")] string[] names)
        {
            return names.Select(name =>
            {
                var matches = history.Resolve(name);
                foreach (var m in matches)
                {
                    history.Clear(m.Id);
                }
                return new HistorySubscribeItem(name, matches.Count > 0, null, matches.Count > 0 ? null : "No such subscription.");
            }).ToList();
        }

        private static double? Num(double? value)
            => value is { } v && double.IsFinite(v) ? v : null;
    }
}
