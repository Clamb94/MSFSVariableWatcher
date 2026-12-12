using System.Diagnostics;
using ModelContextProtocol;
using MSFSVariableWatcher.History;
using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher.Tests
{
    public class HistoryToolsTests
    {
        private readonly FakeVars vars = new();
        private readonly FakeSimVars simVars = new();
        private readonly VariableHistoryService history;
        private readonly HistoryTools tools;

        public HistoryToolsTests()
        {
            history = new VariableHistoryService(simVars, vars, new MemoryHistoryStore(), TimeProvider.System);
            tools = new HistoryTools(history, simVars, TimeProvider.System);
        }

        [Fact]
        public void Subscribe_lvars_and_simvars()
        {
            vars.LVars["BARO"] = 1013;

            var r = tools.HistorySubscribe(
                lvars: new[] { "BARO", " " },
                simvars: new[] { new SimVarRef("plane altitude"), new SimVarRef("NOT A SIMVAR") },
                limit: 50);

            Assert.True(r[0].Ok);
            Assert.Equal("L:BARO", r[0].Id);
            Assert.False(r[1].Ok);
            Assert.True(r[2].Ok);
            Assert.Equal("A:PLANE ALTITUDE|feet", r[2].Id);
            Assert.False(r[3].Ok);

            var list = tools.HistoryList();
            Assert.Equal(2, list.Count);
            Assert.All(list, s => Assert.Equal(50, s.Limit));
            Assert.Equal(1013, list.Single(s => s.Kind == "lvar").LatestValue);
            Assert.Null(list.Single(s => s.Kind == "simvar").Warning);

            Assert.Throws<McpException>(() => tools.HistorySubscribe());
        }

        [Fact]
        public void List_warns_when_simvar_was_removed_from_watch_list()
        {
            tools.HistorySubscribe(simvars: new[] { new SimVarRef("PLANE ALTITUDE") });
            simVars.Remove(simVars.Watches[0].Id);

            Assert.Contains("watch list", tools.HistoryList()[0].Warning);
        }

        [Fact]
        public async Task Get_polls_with_afterSequence()
        {
            vars.LVars["X"] = 0;
            tools.HistorySubscribe(lvars: new[] { "X" });
            history.OnLVarChanged("X", 1);

            var first = await tools.HistoryGet();
            var series = Assert.Single(first.Series);
            Assert.Equal(new double?[] { 0, 1 }, series.Entries.Select(e => e.Value));
            Assert.Equal(1, series.Entries[1].Delta);

            history.OnLVarChanged("X", 5);
            var next = await tools.HistoryGet(new[] { "x" }, afterSequence: first.Sequence);
            var entry = Assert.Single(Assert.Single(next.Series).Entries);
            Assert.Equal(5, entry.Value);
            Assert.Equal(4, entry.Delta);

            var none = await tools.HistoryGet(afterSequence: next.Sequence);
            Assert.Empty(none.Series[0].Entries);
        }

        [Fact]
        public async Task Get_reports_unknown_names()
        {
            var r = await tools.HistoryGet(new[] { "NOPE" });
            Assert.Empty(r.Series);
            Assert.Equal(new[] { "NOPE" }, r.NotFound);
        }

        [Fact]
        public async Task Get_waits_for_a_new_entry()
        {
            tools.HistorySubscribe(lvars: new[] { "X" });
            var cursor = (await tools.HistoryGet()).Sequence;

            var sw = Stopwatch.StartNew();
            var task = tools.HistoryGet(afterSequence: cursor, waitSeconds: 30);
            await Task.Delay(200);
            Assert.False(task.IsCompleted);
            history.OnLVarChanged("X", 7);
            var r = await task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
            Assert.Equal(7, Assert.Single(r.Series[0].Entries).Value);
        }

        [Fact]
        public async Task Get_wait_ignores_other_subscriptions_and_times_out()
        {
            tools.HistorySubscribe(lvars: new[] { "WATCHED", "OTHER" });
            var cursor = (await tools.HistoryGet()).Sequence;

            var sw = Stopwatch.StartNew();
            var task = tools.HistoryGet(new[] { "WATCHED" }, afterSequence: cursor, waitSeconds: 1);
            await Task.Delay(100);
            history.OnLVarChanged("OTHER", 1);
            var r = await task;

            Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(900), $"returned after {sw.Elapsed}");
            Assert.Empty(r.Series[0].Entries);
        }

        [Fact]
        public async Task Get_validates_wait()
        {
            await Assert.ThrowsAsync<McpException>(() => tools.HistoryGet(waitSeconds: 61));
            await Assert.ThrowsAsync<McpException>(() => tools.HistoryGet(waitSeconds: -1));
        }

        [Fact]
        public void Clear_and_unsubscribe()
        {
            tools.HistorySubscribe(lvars: new[] { "A", "B" });
            history.OnLVarChanged("A", 1);

            Assert.True(tools.HistoryClear(new[] { "A" })[0].Ok);
            Assert.Equal(0, history.Get("L:A")!.Count);
            Assert.False(tools.HistoryClear(new[] { "Z" })[0].Ok);

            var r = tools.HistoryUnsubscribe(new[] { "L:A", "Z" });
            Assert.True(r[0].Ok);
            Assert.False(r[1].Ok);
            Assert.Single(history.Subscriptions);

            tools.HistoryUnsubscribe(all: true);
            Assert.Empty(history.Subscriptions);
        }
    }
}
