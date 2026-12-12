using System.Collections.Concurrent;
using MSFSVariableWatcher.History;
using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher.Tests
{
    internal sealed class FakeVars : IMsfsVariables
    {
        public bool IsConnected { get; set; } = true;
        public ConcurrentDictionary<string, double> LVars { get; } = new();
        public List<string> HVars { get; } = new();

        public IReadOnlyList<string> LVarNames() => LVars.Keys.ToList();

        public bool TryGetLVarValue(string name, out double value) => LVars.TryGetValue(name, out value);

        public IReadOnlyList<string> HVarNames() => HVars.ToList();

        /// <summary>LVARs the next rescan "finds", added shortly after the reload returns (like the WASM module).</summary>
        public List<string> PendingOnRescan { get; } = new();

        public TimeSpan RescanSettle { get; set; } = TimeSpan.FromSeconds(1);

        public int Reloads { get; private set; }

        public bool IsRescanning { get; private set; }

        public async Task<RescanResult> RescanAsync(CancellationToken cancellationToken)
        {
            if (!IsConnected)
            {
                return RescanResult.Fail("FSUIPC/WAPI is not connected (is MSFS running?).", 0);
            }
            IsRescanning = true;
            try
            {
                return await LVarRescan.RunAsync(
                    () =>
                    {
                        Reloads++;
                        var pending = PendingOnRescan.ToList();
                        PendingOnRescan.Clear();
                        // Names trickle in after the reload returns, one every 100ms.
                        _ = Task.Run(async () =>
                        {
                            foreach (var name in pending)
                            {
                                await Task.Delay(100);
                                LVars[name] = 0;
                            }
                        });
                        return Task.CompletedTask;
                    },
                    LVarNames, TimeProvider.System, RescanSettle, cancellationToken);
            }
            finally
            {
                IsRescanning = false;
            }
        }
    }

    internal sealed class FakeSimVars : ISimVarReader
    {
        private readonly List<SimVarWatch> watches = new();
        private uint nextId = 1;

        public bool IsConnected { get; set; } = true;
        public string Status { get; set; } = "Connected to FakeSim";

        /// <summary>FullName (upper case) -> result. Anything else reads as UNRECOGNIZED_ID.</summary>
        public Dictionary<string, SimVarReadResult> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<SimVarKey> Reads { get; } = new();

        public IReadOnlyList<SimVarWatch> Watches => watches.ToList();

        public event Action<SimVarKey, SimVarReading>? ReadingChanged;

        /// <summary>Simulates SimConnect delivering a new value for a watched SimVar.</summary>
        public void Deliver(SimVarKey key, double? number, string? text = null)
        {
            var watch = watches.First(w => w.Key.SameAs(key));
            var reading = new SimVarReading(number, text, DateTime.Now, DateTime.Now);
            watch.Reading = reading;
            ReadingChanged?.Invoke(watch.Key, reading);
        }

        public bool Add(SimVarKey key, out string? reason)
        {
            if (watches.Any(w => w.Key.SameAs(key)))
            {
                reason = $"{key.FullName} is already watched.";
                return false;
            }
            watches.Add(new SimVarWatch(nextId++, key));
            reason = null;
            return true;
        }

        public void Remove(uint id) => watches.RemoveAll(w => w.Id == id);

        public Task<SimVarReadResult> ReadOnceAsync(SimVarKey key, TimeSpan timeout, CancellationToken cancellationToken)
        {
            lock (Reads)
            {
                Reads.Add(key);
            }
            if (!IsConnected)
            {
                return Task.FromResult(SimVarReadResult.Fail("SimConnect is not connected."));
            }
            return Task.FromResult(Values.TryGetValue(key.FullName, out var result)
                ? result
                : SimVarReadResult.Fail("Unknown SimVar or unit (UNRECOGNIZED_ID)"));
        }
    }

    internal sealed class FakeBlacklist : IBlacklist
    {
        public HashSet<string> Names { get; } = new();

        public IReadOnlySet<string> Load() => Names;
    }

    internal sealed class MemoryHistoryStore : IHistoryStore
    {
        public List<HistorySubscriptionConfig> Saved { get; set; } = new();

        public IReadOnlyList<HistorySubscriptionConfig> Load() => Saved.ToList();

        public void Save(IReadOnlyList<HistorySubscriptionConfig> subscriptions) => Saved = subscriptions.ToList();
    }

    /// <summary>A clock the test moves by hand.</summary>
    internal sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public void Advance(double milliseconds) => Now = Now.AddMilliseconds(milliseconds);
    }

    /// <summary>Tools wired to fakes, with helpers to drive LVAR values through the history.</summary>
    internal sealed class ToolsFixture
    {
        public FakeVars Vars { get; } = new();
        public FakeSimVars SimVars { get; } = new();
        public FakeBlacklist Blacklist { get; } = new();
        public LVarHistory History { get; } = new();
        public MsfsTools Tools { get; }

        public ToolsFixture()
        {
            Tools = new MsfsTools(Vars, SimVars, History, Blacklist, TimeProvider.System);
        }

        /// <summary>Sets an LVAR in the fake sim and feeds it to the history, as LVarTracker would.</summary>
        public void Set(string name, double value, DateTime? utc = null)
        {
            Vars.LVars[name] = value;
            History.Observe(name, value, utc ?? DateTime.UtcNow);
        }
    }
}
