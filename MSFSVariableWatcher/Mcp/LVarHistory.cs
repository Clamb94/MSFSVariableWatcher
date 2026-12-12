namespace MSFSVariableWatcher.Mcp
{
    /// <summary>The tracked state of one LVAR. Immutable, replaced as a whole on every change.</summary>
    public sealed record LVarState(
        string Name,
        double Value,
        DateTime FirstSeenUtc,
        DateTime? LastChangedUtc,
        long ChangeCount,
        double? PreviousValue,
        long LastChangeSequence);

    /// <summary>A mark taken by <see cref="LVarHistory.Mark"/>: a value snapshot to diff against later.</summary>
    public sealed record LVarMark(int Id, DateTime CreatedUtc, long Sequence);

    /// <summary>How one LVAR moved since a mark.</summary>
    public sealed record LVarChange(
        string Name,
        double? ValueAtMark,
        double Value,
        long ChangesSinceMark,
        DateTime? LastChangedUtc)
    {
        /// <summary>False when the LVAR changed but is back at its marked value (e.g. a momentary button).</summary>
        public bool NetChanged => ValueAtMark is not { } v || !v.Equals(Value);
    }

    /// <summary>
    /// App-wide LVAR change history, fed by <see cref="LVarTracker"/> and read by the MCP tools.
    /// Pure bookkeeping (no FSUIPC types), so it is unit-testable without a sim.
    ///
    /// The first <see cref="Observe"/> of a name only records it as seen; every later Observe with a
    /// different value counts as a change. Every change bumps a global sequence number, which marks
    /// and <see cref="WaitForChangeAsync"/> use as their cursor. Thread-safe: Observe is called from
    /// the FSUIPC callback thread, everything else from request threads.
    /// </summary>
    public sealed class LVarHistory
    {
        /// <summary>Oldest marks are dropped beyond this, so forgotten marks cannot pile up snapshots.</summary>
        public const int MaxMarks = 20;

        private readonly object gate = new();
        private readonly Dictionary<string, LVarState> states = new(StringComparer.Ordinal);
        private readonly LinkedList<(LVarMark Mark, Dictionary<string, (double Value, long Count)> Snapshot)> marks = new();
        private long sequence;
        private int nextMarkId = 1;

        // Completed and replaced on every change; waiters await the instance they saw.
        private TaskCompletionSource changed = NewSignal();

        /// <summary>Global change counter: bumped once per recorded change.</summary>
        public long Sequence
        {
            get { lock (gate) { return sequence; } }
        }

        public int Count
        {
            get { lock (gate) { return states.Count; } }
        }

        /// <summary>Records the current value of <paramref name="name"/>. Returns true when it counted as a change.</summary>
        public bool Observe(string name, double value, DateTime utcNow)
        {
            TaskCompletionSource? toSignal = null;
            lock (gate)
            {
                if (!states.TryGetValue(name, out var state))
                {
                    states[name] = new LVarState(name, value, utcNow, null, 0, null, 0);
                    return false;
                }

                // Equals, not ==, so NaN -> NaN is "same" and does not count as a change forever.
                if (state.Value.Equals(value))
                {
                    return false;
                }

                sequence++;
                states[name] = state with
                {
                    Value = value,
                    PreviousValue = state.Value,
                    LastChangedUtc = utcNow,
                    ChangeCount = state.ChangeCount + 1,
                    LastChangeSequence = sequence,
                };

                toSignal = changed;
                changed = NewSignal();
            }

            toSignal.TrySetResult();
            return true;
        }

        public LVarState? Get(string name)
        {
            lock (gate)
            {
                return states.TryGetValue(name, out var state) ? state : null;
            }
        }

        public IReadOnlyList<LVarState> All()
        {
            lock (gate)
            {
                return states.Values.ToList();
            }
        }

        /// <summary>Snapshots every value; diff against it later with <see cref="ChangesSince"/>.</summary>
        public LVarMark Mark(DateTime utcNow)
        {
            lock (gate)
            {
                var mark = new LVarMark(nextMarkId++, utcNow, sequence);
                var snapshot = states.Values.ToDictionary(s => s.Name, s => (s.Value, s.ChangeCount), StringComparer.Ordinal);
                marks.AddLast((mark, snapshot));
                while (marks.Count > MaxMarks)
                {
                    marks.RemoveFirst();
                }
                return mark;
            }
        }

        public LVarMark? GetMark(int id)
        {
            lock (gate)
            {
                return FindMark(id)?.Value.Mark;
            }
        }

        public bool ReleaseMark(int id)
        {
            lock (gate)
            {
                var node = FindMark(id);
                if (node is null)
                {
                    return false;
                }
                marks.Remove(node);
                return true;
            }
        }

        /// <summary>
        /// Every LVAR that changed after the mark (including ones first seen after it, with a null
        /// <see cref="LVarChange.ValueAtMark"/>), most recently changed first. Null when the mark
        /// is unknown or was dropped.
        /// </summary>
        public IReadOnlyList<LVarChange>? ChangesSince(int markId)
        {
            lock (gate)
            {
                var node = FindMark(markId);
                if (node is null)
                {
                    return null;
                }

                var (mark, snapshot) = node.Value;
                var result = new List<LVarChange>();
                foreach (var state in states.Values)
                {
                    if (snapshot.TryGetValue(state.Name, out var atMark))
                    {
                        if (state.LastChangeSequence > mark.Sequence)
                        {
                            result.Add(new LVarChange(state.Name, atMark.Value, state.Value,
                                state.ChangeCount - atMark.Count, state.LastChangedUtc));
                        }
                    }
                    else
                    {
                        // Appeared after the mark: everything about it is new.
                        result.Add(new LVarChange(state.Name, null, state.Value, state.ChangeCount, state.LastChangedUtc));
                    }
                }

                return result
                    .OrderByDescending(c => c.LastChangedUtc ?? DateTime.MinValue)
                    .ThenBy(c => c.Name, StringComparer.Ordinal)
                    .ToList();
            }
        }

        /// <summary>Completes once <see cref="Sequence"/> is greater than <paramref name="afterSequence"/>.</summary>
        public async Task WaitForChangeAsync(long afterSequence, CancellationToken cancellationToken)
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
                    signal = changed.Task;
                }
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private LinkedListNode<(LVarMark Mark, Dictionary<string, (double Value, long Count)> Snapshot)>? FindMark(int id)
        {
            for (var node = marks.First; node is not null; node = node.Next)
            {
                if (node.Value.Mark.Id == id)
                {
                    return node;
                }
            }
            return null;
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
