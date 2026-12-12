using System.Diagnostics;
using ModelContextProtocol;
using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher.Tests
{
    public class MsfsToolsTests
    {
        [Fact]
        public void LVarList_reports_values_and_history()
        {
            var f = new ToolsFixture();
            f.Set("A32NX_FCU_ALT", 0);
            f.Set("A32NX_FCU_ALT", 1000);
            f.Set("XMLVAR_Quiet", 5);

            var result = f.Tools.LVarList(contains: "fcu");

            Assert.Equal(1, result.Total);
            var lvar = Assert.Single(result.LVars);
            Assert.Equal(1000, lvar.Value);
            Assert.Equal(0, lvar.PreviousValue);
            Assert.Equal(1, lvar.ChangeCount);
            Assert.NotNull(lvar.LastChangedSecondsAgo);
            Assert.Null(result.Note);
        }

        [Fact]
        public void LVarList_only_reports_LVars_that_exist_now()
        {
            var f = new ToolsFixture();
            f.Set("OLD_AIRCRAFT_VAR", 1);
            f.Set("CURRENT_VAR", 1);
            f.Vars.LVars.TryRemove("OLD_AIRCRAFT_VAR", out _); // aircraft changed

            Assert.Equal(new[] { "CURRENT_VAR" }, f.Tools.LVarList().LVars.Select(l => l.Name));
        }

        [Fact]
        public void LVarList_filters_recent_changes_and_respects_blacklist()
        {
            var f = new ToolsFixture();
            var old = DateTime.UtcNow.AddMinutes(-5);
            f.Set("OLD", 0, old);
            f.Set("OLD", 1, old);
            f.Set("NOISY", 0);
            f.Set("NOISY", 1);
            f.Set("FRESH", 0);
            f.Set("FRESH", 1);
            f.Blacklist.Names.Add("NOISY");

            Assert.Equal(new[] { "FRESH" }, f.Tools.LVarList(changedWithinSeconds: 60).LVars.Select(l => l.Name));
            Assert.Equal(new[] { "FRESH", "NOISY" },
                f.Tools.LVarList(changedWithinSeconds: 60, includeBlacklisted: true).LVars.Select(l => l.Name));
        }

        [Fact]
        public void LVarList_pages()
        {
            var f = new ToolsFixture();
            for (var i = 0; i < 10; i++)
            {
                f.Set($"V{i}", i);
            }

            var page = f.Tools.LVarList(limit: 3, offset: 4);

            Assert.Equal(10, page.Total);
            Assert.Equal(4, page.Offset);
            Assert.Equal(new[] { "V4", "V5", "V6" }, page.LVars.Select(l => l.Name));
        }

        [Fact]
        public void LVarList_rejects_bad_input_with_a_message()
        {
            var f = new ToolsFixture();
            Assert.Contains("regex", Assert.Throws<McpException>(() => f.Tools.LVarList(regex: "([")).Message);
            Assert.Contains("sort", Assert.Throws<McpException>(() => f.Tools.LVarList(sort: "size")).Message);
        }

        [Fact]
        public void LVarList_notes_when_disconnected()
        {
            var f = new ToolsFixture();
            f.Vars.IsConnected = false;

            Assert.Contains("not connected", f.Tools.LVarList().Note);
        }

        [Fact]
        public void LVarGet_reads_live_values_and_strips_prefix()
        {
            var f = new ToolsFixture();
            f.Set("BARO", 1013);
            f.Set("BARO", 1012);
            f.Vars.LVars["NAN_VAR"] = double.NaN;

            var items = f.Tools.LVarGet(new[] { "L:BARO", "MISSING", "NAN_VAR" });

            Assert.Equal("BARO", items[0].Name);
            Assert.True(items[0].Exists);
            Assert.Equal(1012, items[0].Value);
            Assert.Equal(1013, items[0].PreviousValue);
            Assert.False(items[1].Exists);
            Assert.True(items[2].Exists);
            Assert.Null(items[2].Value); // JSON has no NaN
        }

        [Fact]
        public void Mark_and_changes_since()
        {
            var f = new ToolsFixture();
            f.Set("SWITCH", 0);
            f.Set("BUTTON", 0);
            f.Set("NOISE", 0);
            f.Blacklist.Names.Add("NOISE");

            var mark = f.Tools.LVarMark();
            f.Set("SWITCH", 1);
            f.Set("BUTTON", 1);
            f.Set("BUTTON", 0);
            f.Set("NOISE", 1);

            var all = f.Tools.LVarChangesSince(mark.MarkId);
            Assert.Equal(2, all.Total);
            var button = all.Changes.Single(c => c.Name == "BUTTON");
            Assert.False(button.NetChanged);
            Assert.Equal(2, button.ChangesSinceMark);

            var net = f.Tools.LVarChangesSince(mark.MarkId, onlyNetChanged: true, release: true);
            var sw = Assert.Single(net.Changes);
            Assert.Equal("SWITCH", sw.Name);
            Assert.Equal(0, sw.ValueAtMark);
            Assert.Equal(1, sw.Value);

            Assert.Contains("Unknown markId", Assert.Throws<McpException>(() => f.Tools.LVarChangesSince(mark.MarkId)).Message);
        }

        [Fact]
        public async Task RecordChanges_waits_the_full_window()
        {
            var f = new ToolsFixture();
            f.Set("A", 0);
            f.Set("B", 0);

            var sw = Stopwatch.StartNew();
            var task = f.Tools.LVarRecordChanges(seconds: 1);
            await Task.Delay(200);
            f.Set("A", 1);
            f.Set("B", 1);
            var result = await task;

            Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(900), $"returned after {sw.Elapsed}");
            Assert.Equal(new[] { "A", "B" }, result.Changes.Select(c => c.Name).OrderBy(n => n));
            Assert.Null(f.History.GetMark(result.MarkId)); // released
        }

        [Fact]
        public async Task RecordChanges_stops_soon_after_first_matching_change()
        {
            var f = new ToolsFixture();
            f.Set("OTHER", 0);
            f.Set("TARGET", 0);

            var sw = Stopwatch.StartNew();
            var task = f.Tools.LVarRecordChanges(seconds: 30, contains: "target", stopOnFirstChange: true);
            await Task.Delay(200);
            f.Set("OTHER", 1); // does not match the filter: keeps waiting
            await Task.Delay(300);
            Assert.False(task.IsCompleted);
            f.Set("TARGET", 1);
            var result = await task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"returned after {sw.Elapsed}");
            Assert.Equal("TARGET", Assert.Single(result.Changes).Name);
        }

        [Fact]
        public async Task RecordChanges_validates_seconds()
        {
            var f = new ToolsFixture();
            await Assert.ThrowsAsync<McpException>(() => f.Tools.LVarRecordChanges(seconds: 0));
            await Assert.ThrowsAsync<McpException>(() => f.Tools.LVarRecordChanges(seconds: 500));
        }

        [Fact]
        public async Task Rescan_waits_for_names_to_settle_and_reports_new_ones()
        {
            var f = new ToolsFixture();
            f.Vars.LVars["EXISTING"] = 1;
            f.Vars.PendingOnRescan.AddRange(new[] { "LATE_B", "LATE_A", "LATE_C" });
            f.Vars.RescanSettle = TimeSpan.FromSeconds(10);

            var sw = Stopwatch.StartNew();
            var r = await f.Tools.RescanLVars();

            Assert.Equal(1, f.Vars.Reloads);
            Assert.Equal(1, r.Before);
            Assert.Equal(4, r.After);
            Assert.Equal(new[] { "LATE_A", "LATE_B", "LATE_C" }, r.Added);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"did not stop once settled ({sw.Elapsed})");
        }

        [Fact]
        public async Task Rescan_with_nothing_new_returns_after_the_settle_time()
        {
            var f = new ToolsFixture();
            f.Vars.LVars["EXISTING"] = 1;

            var r = await f.Tools.RescanLVars();

            Assert.Equal(1, r.After);
            Assert.Empty(r.Added);
        }

        [Fact]
        public async Task Rescan_errors_when_disconnected()
        {
            var f = new ToolsFixture();
            f.Vars.IsConnected = false;

            Assert.Contains("not connected", (await Assert.ThrowsAsync<McpException>(() => f.Tools.RescanLVars())).Message);
        }

        [Fact]
        public void HVarList_filters_and_sorts()
        {
            var f = new ToolsFixture();
            f.Vars.HVars.AddRange(new[] { "A320_Neo_MFD_BTN_CSTR_1", "A320_Neo_CDU_1_BTN_A", "A320_Neo_MFD_BTN_WPT_1" });

            var r = f.Tools.HVarList(contains: "mfd");

            Assert.Equal(new[] { "A320_Neo_MFD_BTN_CSTR_1", "A320_Neo_MFD_BTN_WPT_1" }, r.Names);
        }

        [Fact]
        public void KEventSearch_finds_name_matches_first()
        {
            var f = new ToolsFixture();
            var r = f.Tools.KEventSearch("kohlsman_set");

            Assert.True(r.Total > 0);
            Assert.Equal("KOHLSMAN_SET", r.Results[0].Name);
            Assert.Equal(0, f.Tools.KEventSearch("zzzz no such event").Total);
        }

        [Fact]
        public void SimVarSearch_with_nothing_lists_categories()
        {
            var f = new ToolsFixture();
            var r = f.Tools.SimVarSearch();

            Assert.NotNull(r.Categories);
            Assert.NotEmpty(r.Categories!);
        }

        [Fact]
        public void SimVarSearch_finds_by_words()
        {
            var f = new ToolsFixture();
            var r = f.Tools.SimVarSearch("plane altitude");

            Assert.Equal("PLANE ALTITUDE", r.Results[0].Name);
            Assert.Null(r.Categories);
        }

        [Fact]
        public async Task SimVarRead_resolves_units_and_reports_errors_per_item()
        {
            var f = new ToolsFixture();
            f.SimVars.Values["PLANE ALTITUDE"] = new SimVarReadResult(3500.5, null, null);
            f.SimVars.Values["TITLE"] = new SimVarReadResult(null, "Cessna 172", null);
            f.SimVars.Values["GENERAL ENG RPM:1"] = new SimVarReadResult(double.PositiveInfinity, null, null);

            var r = await f.Tools.SimVarRead(new[]
            {
                new SimVarRef("plane altitude"),
                new SimVarRef("TITLE"),
                new SimVarRef("GENERAL ENG RPM:1"),
                new SimVarRef("NOT A SIMVAR"),
                new SimVarRef("NOT A SIMVAR EITHER", "number"),
            }, CancellationToken.None);

            Assert.Equal(3500.5, r[0].Value);
            Assert.Equal("feet", r[0].Unit);
            Assert.Equal("Cessna 172", r[1].Text);
            Assert.Equal("string", r[1].Unit);
            Assert.Null(r[2].Value); // infinity -> null
            Assert.Contains("unit is required", r[3].Error);
            Assert.Contains("UNRECOGNIZED_ID", r[4].Error);

            // The unknown name without a unit never reached SimConnect.
            Assert.Equal(4, f.SimVars.Reads.Count);
        }

        [Fact]
        public async Task SimVarRead_limits_batch_size()
        {
            var f = new ToolsFixture();
            await Assert.ThrowsAsync<McpException>(() => f.Tools.SimVarRead(Array.Empty<SimVarRef>(), CancellationToken.None));
            var tooMany = Enumerable.Range(0, 51).Select(_ => new SimVarRef("TITLE")).ToArray();
            await Assert.ThrowsAsync<McpException>(() => f.Tools.SimVarRead(tooMany, CancellationToken.None));
        }

        [Fact]
        public void Watch_add_list_remove()
        {
            var f = new ToolsFixture();

            var added = f.Tools.SimVarWatchAdd(new[] { new SimVarRef("GENERAL ENG RPM", Index: 1), new SimVarRef("BOGUS") });
            Assert.True(added[0].Ok);
            Assert.Equal("GENERAL ENG RPM:1", added[0].Name);
            Assert.False(added[1].Ok);

            var dup = f.Tools.SimVarWatchAdd(new[] { new SimVarRef("general eng rpm:1") });
            Assert.False(dup[0].Ok);

            var list = f.Tools.SimVarWatchList();
            Assert.Equal("GENERAL ENG RPM:1", Assert.Single(list.Watches).Name);

            var removed = f.Tools.SimVarWatchRemove(new[] { "A:general eng rpm:1", "NOPE" });
            Assert.True(removed[0].Ok);
            Assert.False(removed[1].Ok);
            Assert.Empty(f.Tools.SimVarWatchList().Watches);
        }

        [Fact]
        public async Task GetStatus_reads_aircraft_title_when_connected()
        {
            var f = new ToolsFixture();
            f.SimVars.Values["TITLE"] = new SimVarReadResult(null, "Airbus A320neo", null);
            f.Set("X", 1);
            f.Vars.HVars.Add("H1");

            var s = await f.Tools.GetStatus(CancellationToken.None);
            Assert.Equal("Airbus A320neo", s.Aircraft);
            Assert.Equal(1, s.LVarCount);
            Assert.Equal(1, s.HVarCount);
            Assert.True(s.FsuipcConnected);

            f.SimVars.IsConnected = false;
            Assert.Null((await f.Tools.GetStatus(CancellationToken.None)).Aircraft);
        }
    }
}
