using MSFSVariableWatcher.History;

namespace MSFSVariableWatcher.Tests
{
    public class VariableHistoryServiceTests
    {
        private readonly FakeVars vars = new();
        private readonly FakeSimVars simVars = new();
        private readonly MemoryHistoryStore store = new();
        private readonly ManualTime time = new();

        private VariableHistoryService Create() => new(simVars, vars, store, time);

        private static readonly SimVarKey Alt = new("PLANE ALTITUDE", 0, "feet", false);

        [Fact]
        public void LVar_subscribe_records_initial_value_then_changes()
        {
            vars.LVars["BARO"] = 1013;
            var h = Create();

            var info = h.SubscribeLVar("L:BARO", null, null, out var error)!;
            Assert.Null(error);
            Assert.Equal("L:BARO", info.Id);
            Assert.Equal(VariableHistoryService.DefaultLimit, info.Limit);

            time.Advance(100);
            h.OnLVarChanged("BARO", 1012);
            h.OnLVarChanged("OTHER", 1); // not subscribed: ignored

            var entries = h.Entries(info.Id);
            Assert.Equal(2, entries.Count);
            Assert.Null(entries[0].Previous);
            Assert.Equal(1013, entries[0].Number);
            Assert.Equal(1012, entries[1].Number);
            Assert.Equal(-1, entries[1].Delta);
            Assert.True(entries[1].Sequence > entries[0].Sequence);
            Assert.True(h.IsLVarSubscribed("BARO"));
        }

        [Fact]
        public void Repeated_value_is_not_recorded_twice()
        {
            vars.LVars["X"] = 1;
            var h = Create();
            var id = h.SubscribeLVar("X", null, null, out _)!.Id;

            h.OnLVarChanged("X", 1);

            Assert.Single(h.Entries(id));
        }

        [Fact]
        public void Limit_drops_oldest_and_counts_them()
        {
            var h = Create();
            var id = h.SubscribeLVar("X", 3, null, out _)!.Id;

            for (var i = 1; i <= 5; i++)
            {
                h.OnLVarChanged("X", i);
            }

            Assert.Equal(new double?[] { 3, 4, 5 }, h.Entries(id).Select(e => e.Number));
            Assert.Equal(2, h.Get(id)!.Dropped);

            h.Configure(id, 1, null);
            Assert.Equal(5, Assert.Single(h.Entries(id)).Number);
            Assert.Equal(4, h.Get(id)!.Dropped);
        }

        [Fact]
        public void Limits_and_intervals_are_clamped()
        {
            var h = Create();
            var info = h.SubscribeLVar("X", 999_999, -5, out _)!;
            Assert.Equal(VariableHistoryService.MaxLimit, info.Limit);
            Assert.Equal(0, info.MinIntervalMs);

            info = h.SubscribeLVar("X", 0, 999_999, out _)!; // re-subscribe updates settings
            Assert.Equal(VariableHistoryService.DefaultLimit, info.Limit);
            Assert.Equal(VariableHistoryService.MaxMinIntervalMs, info.MinIntervalMs);
            Assert.Single(h.Subscriptions);
        }

        [Fact]
        public void Min_interval_coalesces_bursts_and_keeps_the_last_value()
        {
            vars.LVars["ALT"] = 0;
            var h = Create();
            var id = h.SubscribeLVar("ALT", null, 1000, out _)!.Id;

            // Burst within one interval: the first lands, the rest replace it.
            time.Advance(10);
            h.OnLVarChanged("ALT", 1);
            time.Advance(100);
            h.OnLVarChanged("ALT", 2);
            time.Advance(100);
            h.OnLVarChanged("ALT", 3);

            var entries = h.Entries(id);
            Assert.Equal(new double?[] { 0, 3 }, entries.Select(e => e.Number));
            Assert.Equal(0, entries[1].Previous); // previous of the replaced entry is kept

            // After the interval, a new entry is appended.
            time.Advance(1000);
            h.OnLVarChanged("ALT", 4);
            Assert.Equal(new double?[] { 0, 3, 4 }, h.Entries(id).Select(e => e.Number));
        }

        [Fact]
        public void Coalesced_entries_get_new_sequence_numbers_so_pollers_see_them()
        {
            var h = Create();
            var id = h.SubscribeLVar("ALT", null, 1000, out _)!.Id;
            h.OnLVarChanged("ALT", 1);
            h.OnLVarChanged("ALT", 2);
            var cursor = h.Sequence;

            h.OnLVarChanged("ALT", 3); // within the interval: replaces "2"

            var (entries, _) = h.EntriesAfter(id, cursor, 10);
            Assert.Equal(3, Assert.Single(entries).Number);
        }

        [Fact]
        public void EntriesAfter_pages_forward_or_returns_newest()
        {
            var h = Create();
            var id = h.SubscribeLVar("X", null, null, out _)!.Id;
            for (var i = 1; i <= 10; i++)
            {
                h.OnLVarChanged("X", i);
            }

            var (newest, hasMoreNewest) = h.EntriesAfter(id, null, 3);
            Assert.Equal(new double?[] { 8, 9, 10 }, newest.Select(e => e.Number));
            Assert.True(hasMoreNewest);

            var (page, hasMore) = h.EntriesAfter(id, 0, 4);
            Assert.Equal(new double?[] { 1, 2, 3, 4 }, page.Select(e => e.Number));
            Assert.True(hasMore);

            var (rest, more) = h.EntriesAfter(id, page[^1].Sequence, 100);
            Assert.Equal(6, rest.Count);
            Assert.False(more);

            Assert.Empty(h.EntriesAfter("L:NOPE", null, 10).Entries);
        }

        [Fact]
        public void SimVar_subscribe_adds_watch_and_records_readings()
        {
            var h = Create();

            var info = h.SubscribeSimVar(Alt, null, null, out _)!;
            Assert.Equal("A:PLANE ALTITUDE|feet", info.Id);
            Assert.Single(simVars.Watches);

            simVars.Deliver(Alt, 1000);
            simVars.Deliver(Alt, 1100);

            Assert.Equal(new double?[] { 1000, 1100 }, h.Entries(info.Id).Select(e => e.Number));
            Assert.True(h.IsSimVarSubscribed(Alt with { Name = "plane altitude" }));
        }

        [Fact]
        public void SimVar_already_watched_starts_with_its_current_reading()
        {
            simVars.Add(Alt, out _);
            simVars.Deliver(Alt, 2500);
            var h = Create();

            var info = h.SubscribeSimVar(Alt, null, null, out _)!;

            Assert.Equal(2500, Assert.Single(h.Entries(info.Id)).Number);
        }

        [Fact]
        public void String_simvars_record_text()
        {
            var title = new SimVarKey("TITLE", 0, "", true);
            var h = Create();
            var id = h.SubscribeSimVar(title, null, null, out _)!.Id;

            simVars.Deliver(title, null, "Cessna");
            simVars.Deliver(title, null, "Airbus");

            Assert.Equal(new[] { "Cessna", "Airbus" }, h.Entries(id).Select(e => e.Text));
            Assert.Equal("A:TITLE|string", id);
        }

        [Fact]
        public void Subscriptions_persist_but_entries_do_not()
        {
            var h = Create();
            h.SubscribeLVar("X", 50, 250, out _);
            h.SubscribeSimVar(Alt, null, null, out _);
            h.OnLVarChanged("X", 1);
            h.Dispose();

            var fresh = new FakeSimVars();
            var reloaded = new VariableHistoryService(fresh, vars, store, time);

            var subs = reloaded.Subscriptions;
            Assert.Equal(new[] { "L:X", "A:PLANE ALTITUDE|feet" }, subs.Select(s => s.Id));
            Assert.Equal(50, subs[0].Limit);
            Assert.Equal(250, subs[0].MinIntervalMs);
            Assert.All(subs, s => Assert.Equal(0, s.Count));
            Assert.Single(fresh.Watches); // the SimVar is watched again so values keep coming
        }

        [Fact]
        public void Unsubscribe_clear_and_resolve()
        {
            var h = Create();
            h.SubscribeLVar("X", null, null, out _);
            h.SubscribeSimVar(Alt, null, null, out _);
            h.SubscribeSimVar(Alt with { Unit = "meters" }, null, null, out _);
            h.OnLVarChanged("X", 5);

            Assert.Single(h.Resolve("x"));
            Assert.Single(h.Resolve("L:X"));
            Assert.Equal(2, h.Resolve("plane altitude").Count);
            Assert.Single(h.Resolve("A:PLANE ALTITUDE|meters"));
            Assert.Empty(h.Resolve("nope"));

            Assert.True(h.Clear("L:X"));
            Assert.Empty(h.Entries("L:X"));
            Assert.True(h.IsLVarSubscribed("X"));

            Assert.True(h.Unsubscribe("L:X"));
            Assert.False(h.Unsubscribe("L:X"));
            Assert.Equal(2, store.Saved.Count);

            h.UnsubscribeAll();
            Assert.Empty(h.Subscriptions);
            Assert.Empty(store.Saved);
        }

        [Fact]
        public void Subscription_count_is_capped()
        {
            var h = Create();
            for (var i = 0; i < VariableHistoryService.MaxSubscriptions; i++)
            {
                Assert.NotNull(h.SubscribeLVar($"V{i}", null, null, out _));
            }

            Assert.Null(h.SubscribeLVar("ONE_TOO_MANY", null, null, out var error));
            Assert.Contains("At most", error);
            Assert.NotNull(h.SubscribeLVar("V0", 10, null, out _)); // existing ones can still be updated
        }

        [Fact]
        public async Task WaitForEntry_wakes_on_new_entry()
        {
            var h = Create();
            h.SubscribeLVar("X", null, null, out _);

            var wait = h.WaitForEntryAsync(h.Sequence, CancellationToken.None);
            Assert.False(wait.IsCompleted);

            h.OnLVarChanged("X", 1);
            await wait.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public void Concurrent_feeds_lose_nothing()
        {
            var h = Create();
            for (var t = 0; t < 4; t++)
            {
                h.SubscribeLVar($"V{t}", VariableHistoryService.MaxLimit, null, out _);
            }

            Parallel.For(0, 4, t =>
            {
                for (var i = 1; i <= 1000; i++)
                {
                    h.OnLVarChanged($"V{t}", i);
                }
            });

            Assert.All(h.Subscriptions, s => Assert.Equal(1000, s.Count));
            Assert.Equal(4000, h.Sequence);
        }
    }
}
