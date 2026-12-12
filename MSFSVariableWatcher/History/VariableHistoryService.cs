using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher.History
{
    public enum HistoryKind
    {
        LVar,
        SimVar,
    }

    /// <summary>One recorded value. <see cref="Previous"/> is null for the first entry (the value at subscribe time).</summary>
    public sealed record HistoryEntry(long Sequence, DateTime Utc, double? Number, string? Text, double? Previous)
    {
        public double? Delta => Number is { } n && Previous is { } p ? n - p : null;
    }

    /// <summary>A snapshot of a subscription for display. Entries are not included (see <see cref="VariableHistoryService.Entries"/>).</summary>
    public sealed record HistorySubscriptionInfo(
        string Id,
        HistoryKind Kind,
        string Name,
        SimVarKey? SimVar,
        int Limit,
        int MinIntervalMs,
        int Count,
        long Dropped,
        HistoryEntry? Latest,
        DateTime CreatedUtc);

    /// <summary>
    /// Change history for variables the user (UI) or an agent (MCP) subscribed to. App-wide and
    /// shared, so a subscription made by an agent shows up on the History page and vice versa.
    ///
    /// Every subscription keeps its newest <c>Limit</c> entries (older ones are dropped). With a
    /// minimum interval, changes arriving faster than that are coalesced: the newest entry is
    /// replaced (new sequence number, new time) instead of appending, so at most one entry per
    /// interval is added and the last value of a burst is never lost.
    ///
    /// LVAR changes come from <see cref="LVarTracker"/> via <see cref="OnLVarChanged"/>. SimVars
    /// are only read while on the SimConnect watch list, so subscribing to one adds it there, and
    /// readings arrive through <see cref="ISimVarReader.ReadingChanged"/>.
    ///
    /// The subscription list is persisted through <see cref="IHistoryStore"/>; the entries are not.
    /// Thread-safe: values arrive on the FSUIPC and SimConnect threads, everything else on request threads.
    /// </summary>
    public sealed class VariableHistoryService : IDisposable
    {
        public const int DefaultLimit = 1000;
        public const int MaxLimit = 10_000;
        public const int MaxSubscriptions = 100;
        public const int MaxMinIntervalMs = 60_000;

        private sealed class Subscription
        {
            public required string Id { get; init; }
            public required HistoryKind Kind { get; init; }
            public required string Name { get; init; }
            public SimVarKey? SimVar { get; init; }
            public required DateTime CreatedUtc { get; init; }
            public required long Order { get; init; }
            public int Limit { get; set; }
            public int MinIntervalMs { get; set; }
            public LinkedList<HistoryEntry> Entries { get; } = new();
            public long Dropped { get; set; }

            // When the newest entry was appended (not replaced): start of the coalescing window.
            public DateTime LastAppendUtc { get; set; } = DateTime.MinValue;
        }

        private readonly object gate = new();
        private readonly Dictionary<string, Subscription> subscriptions = new(StringComparer.OrdinalIgnoreCase);
        private readonly ISimVarReader simVars;
        private readonly IMsfsVariables vars;
        private readonly IHistoryStore store;
        private readonly TimeProvider time;
        private long sequence;
        private long version;
        private long nextOrder;
        private TaskCompletionSource appended = NewSignal();

        public VariableHistoryService(ISimVarReader simVars, IMsfsVariables vars, IHistoryStore store, TimeProvider time)
        {
            this.simVars = simVars;
            this.vars = vars;
            this.store = store;
            this.time = time;

            foreach (var config in store.Load())
            {
                if (subscriptions.Count >= MaxSubscriptions)
                {
                    break;
                }
                var sub = config.Kind == HistoryKind.SimVar && config.SimVar is { } key
                    ? NewSubscription(HistoryKind.SimVar, key.FullName, key)
                    : config.Kind == HistoryKind.LVar && !string.IsNullOrWhiteSpace(config.Name)
                        ? NewSubscription(HistoryKind.LVar, config.Name.Trim(), null)
                        : null;
                if (sub is null || subscriptions.ContainsKey(sub.Id))
                {
                    continue;
                }
                sub.Limit = ClampLimit(config.Limit);
                sub.MinIntervalMs = ClampInterval(config.MinIntervalMs);
                subscriptions[sub.Id] = sub;
                if (sub.SimVar is { } simVar)
                {
                    simVars.Add(simVar, out _); // already watched is fine
                }
            }

            simVars.ReadingChanged += OnSimVarReading;
        }

        /// <summary>Global entry counter, the cursor for <see cref="EntriesAfter"/> and <see cref="WaitForEntryAsync"/>.</summary>
        public long Sequence
        {
            get { lock (gate) { return sequence; } }
        }

        /// <summary>Bumped on every change (entries and subscriptions); the UI polls it to throttle renders.</summary>
        public long Version => Interlocked.Read(ref version);

        public static string LVarId(string name) => $"L:{name}";

        public static string SimVarId(SimVarKey key) => $"A:{key.FullName}|{(key.IsString ? "string" : key.Unit)}";

        // ---------------------------------------------------------------- subscribe / manage

        public HistorySubscriptionInfo? SubscribeLVar(string name, int? limit, int? minIntervalMs, out string? error)
        {
            name = (name ?? "").Trim();
            if (name.StartsWith("L:", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(2).Trim();
            }
            if (name.Length == 0)
            {
                error = "Empty LVAR name.";
                return null;
            }

            var info = Subscribe(NewSubscription(HistoryKind.LVar, name, null), limit, minIntervalMs, out error, out var isNew);
            if (info is not null && isNew && vars.TryGetLVarValue(name, out var value))
            {
                Record(info.Id, value, null, initial: true);
                info = Get(info.Id);
            }
            return info;
        }

        public HistorySubscriptionInfo? SubscribeSimVar(SimVarKey key, int? limit, int? minIntervalMs, out string? error)
        {
            var info = Subscribe(NewSubscription(HistoryKind.SimVar, key.FullName, key), limit, minIntervalMs, out error, out var isNew);
            if (info is null)
            {
                return null;
            }

            if (!simVars.Add(key, out _))
            {
                // Already on the watch list: start with its current reading, if any.
                var reading = simVars.Watches.FirstOrDefault(w => w.Key.SameAs(key))?.Reading;
                if (isNew && reading is not null)
                {
                    Record(info.Id, reading.Number, reading.Text, initial: true);
                    info = Get(info.Id);
                }
            }
            return info;
        }

        public bool Unsubscribe(string id)
        {
            bool removed;
            lock (gate)
            {
                removed = subscriptions.Remove(id);
                if (removed)
                {
                    SaveUnlocked();
                }
            }
            if (removed)
            {
                Touch();
            }
            return removed;
        }

        public void UnsubscribeAll()
        {
            lock (gate)
            {
                subscriptions.Clear();
                SaveUnlocked();
            }
            Touch();
        }

        public bool Clear(string id)
        {
            lock (gate)
            {
                if (!subscriptions.TryGetValue(id, out var sub))
                {
                    return false;
                }
                sub.Entries.Clear();
                sub.Dropped = 0;
                sub.LastAppendUtc = DateTime.MinValue;
            }
            Touch();
            return true;
        }

        /// <summary>Changes limit and/or minimum interval. Shrinking the limit drops the oldest entries at once.</summary>
        public bool Configure(string id, int? limit, int? minIntervalMs)
        {
            lock (gate)
            {
                if (!subscriptions.TryGetValue(id, out var sub))
                {
                    return false;
                }
                if (limit is { } l)
                {
                    sub.Limit = ClampLimit(l);
                    Trim(sub);
                }
                if (minIntervalMs is { } m)
                {
                    sub.MinIntervalMs = ClampInterval(m);
                }
                SaveUnlocked();
            }
            Touch();
            return true;
        }

        // ---------------------------------------------------------------- queries

        public IReadOnlyList<HistorySubscriptionInfo> Subscriptions
        {
            get
            {
                lock (gate)
                {
                    return subscriptions.Values.OrderBy(s => s.Order).Select(ToInfo).ToList();
                }
            }
        }

        public HistorySubscriptionInfo? Get(string id)
        {
            lock (gate)
            {
                return subscriptions.TryGetValue(id, out var sub) ? ToInfo(sub) : null;
            }
        }

        public bool IsLVarSubscribed(string name)
        {
            lock (gate)
            {
                return subscriptions.ContainsKey(LVarId(name));
            }
        }

        public bool IsSimVarSubscribed(SimVarKey key)
        {
            lock (gate)
            {
                return subscriptions.ContainsKey(SimVarId(key));
            }
        }

        /// <summary>
        /// Finds subscriptions by id ("L:NAME", "A:NAME|unit") or plain name (case-insensitive).
        /// A plain name can match several SimVar subscriptions (one per unit).
        /// </summary>
        public IReadOnlyList<HistorySubscriptionInfo> Resolve(string idOrName)
        {
            var text = (idOrName ?? "").Trim();
            lock (gate)
            {
                if (subscriptions.TryGetValue(text, out var exact))
                {
                    return new[] { ToInfo(exact) };
                }
                var name = text.StartsWith("L:", StringComparison.OrdinalIgnoreCase) || text.StartsWith("A:", StringComparison.OrdinalIgnoreCase)
                    ? text.Substring(2)
                    : text;
                return subscriptions.Values
                    .Where(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.Id)
                    .Select(ToInfo)
                    .ToList();
            }
        }

        /// <summary>All entries of a subscription, oldest first.</summary>
        public IReadOnlyList<HistoryEntry> Entries(string id)
        {
            lock (gate)
            {
                return subscriptions.TryGetValue(id, out var sub) ? sub.Entries.ToList() : Array.Empty<HistoryEntry>();
            }
        }

        /// <summary>
        /// Entries with a sequence above <paramref name="afterSequence"/>, oldest first, at most
        /// <paramref name="limit"/> (the oldest ones, so a caller can page forward). Without a
        /// cursor, the newest <paramref name="limit"/> entries.
        /// </summary>
        public (IReadOnlyList<HistoryEntry> Entries, bool HasMore) EntriesAfter(string id, long? afterSequence, int limit)
        {
            limit = Math.Max(1, limit);
            lock (gate)
            {
                if (!subscriptions.TryGetValue(id, out var sub))
                {
                    return (Array.Empty<HistoryEntry>(), false);
                }

                if (afterSequence is { } after)
                {
                    var newer = sub.Entries.Where(e => e.Sequence > after).ToList();
                    return (newer.Take(limit).ToList(), newer.Count > limit);
                }

                var skip = Math.Max(0, sub.Entries.Count - limit);
                return (sub.Entries.Skip(skip).ToList(), skip > 0);
            }
        }

        /// <summary>Completes once <see cref="Sequence"/> is greater than <paramref name="afterSequence"/>.</summary>
        public async Task WaitForEntryAsync(long afterSequence, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task signal;
                lock (gate)
                {
                    if (sequence > afterSequence)
                    {
                        return;
                    }
                    signal = appended.Task;
                }
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // ---------------------------------------------------------------- feeds

        /// <summary>Called by <see cref="LVarTracker"/> for every LVAR change.</summary>
        public void OnLVarChanged(string name, double value)
        {
            Record(LVarId(name), value, null, initial: false);
        }

        private void OnSimVarReading(SimVarKey key, SimVarReading reading)
        {
            Record(SimVarId(key), reading.Number, reading.Text, initial: false);
        }

        private void Record(string id, double? number, string? text, bool initial)
        {
            TaskCompletionSource? toSignal;
            lock (gate)
            {
                if (!subscriptions.TryGetValue(id, out var sub))
                {
                    return;
                }

                var now = time.GetUtcNow().UtcDateTime;
                var last = sub.Entries.Last?.Value;

                // Same value as the newest entry (e.g. the initial value then its first reading): nothing to record.
                if (last is not null && Equals(last.Number, number) && last.Text == text)
                {
                    return;
                }

                sequence++;
                var coalesce = !initial
                               && last is not null
                               && sub.MinIntervalMs > 0
                               && (now - sub.LastAppendUtc).TotalMilliseconds < sub.MinIntervalMs
                               && sub.Entries.Count > 1; // never overwrite the initial value
                if (coalesce)
                {
                    sub.Entries.RemoveLast();
                    sub.Entries.AddLast(new HistoryEntry(sequence, now, number, text, last!.Previous));
                }
                else
                {
                    sub.Entries.AddLast(new HistoryEntry(sequence, now, number, text, last?.Number));
                    sub.LastAppendUtc = now;
                    Trim(sub);
                }

                toSignal = appended;
                appended = NewSignal();
            }

            Touch();
            toSignal.TrySetResult();
        }

        // ---------------------------------------------------------------- helpers

        private HistorySubscriptionInfo? Subscribe(Subscription candidate, int? limit, int? minIntervalMs, out string? error, out bool isNew)
        {
            error = null;
            isNew = false;
            lock (gate)
            {
                if (!subscriptions.TryGetValue(candidate.Id, out var sub))
                {
                    if (subscriptions.Count >= MaxSubscriptions)
                    {
                        error = $"At most {MaxSubscriptions} history subscriptions; unsubscribe some first.";
                        return null;
                    }
                    sub = candidate;
                    sub.Limit = DefaultLimit;
                    subscriptions[sub.Id] = sub;
                    isNew = true;
                }

                // Subscribing again just updates the settings.
                if (limit is { } l)
                {
                    sub.Limit = ClampLimit(l);
                    Trim(sub);
                }
                if (minIntervalMs is { } m)
                {
                    sub.MinIntervalMs = ClampInterval(m);
                }
                SaveUnlocked();
                Touch();
                return ToInfo(sub);
            }
        }

        private Subscription NewSubscription(HistoryKind kind, string name, SimVarKey? key) => new()
        {
            Id = kind == HistoryKind.LVar ? LVarId(name) : SimVarId(key!),
            Kind = kind,
            Name = name,
            SimVar = key,
            CreatedUtc = time.GetUtcNow().UtcDateTime,
            Order = Interlocked.Increment(ref nextOrder),
        };

        private static void Trim(Subscription sub)
        {
            while (sub.Entries.Count > sub.Limit)
            {
                sub.Entries.RemoveFirst();
                sub.Dropped++;
            }
        }

        private static int ClampLimit(int limit) => Math.Clamp(limit <= 0 ? DefaultLimit : limit, 1, MaxLimit);

        private static int ClampInterval(int ms) => Math.Clamp(ms, 0, MaxMinIntervalMs);

        private static HistorySubscriptionInfo ToInfo(Subscription s)
            => new(s.Id, s.Kind, s.Name, s.SimVar, s.Limit, s.MinIntervalMs, s.Entries.Count, s.Dropped, s.Entries.Last?.Value, s.CreatedUtc);

        private void SaveUnlocked()
        {
            store.Save(subscriptions.Values
                .OrderBy(s => s.Order)
                .Select(s => new HistorySubscriptionConfig(s.Kind, s.Name, s.SimVar, s.Limit, s.MinIntervalMs))
                .ToList());
        }

        private void Touch() => Interlocked.Increment(ref version);

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            simVars.ReadingChanged -= OnSimVarReading;
        }
    }
}
