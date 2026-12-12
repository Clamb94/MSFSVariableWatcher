using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher.Tests
{
    public class LVarQueryTests
    {
        private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        private static LVarState State(string name, long changes = 0, double? secondsAgo = null)
            => new(name, 0, Now.AddHours(-1), secondsAgo is { } s ? Now.AddSeconds(-s) : null, changes, null, 0);

        private static readonly LVarState[] States =
        {
            State("A32NX_FCU_ALT_MANAGED", changes: 3, secondsAgo: 2),
            State("A32NX_FCU_SPD_MANAGED", changes: 10, secondsAgo: 30),
            State("A32NX_ELEC_BAT_1", changes: 1, secondsAgo: 1),
            State("XMLVAR_Baro1_Mode"),
        };

        private static List<string> Names(LVarQueryOptions options)
            => LVarQuery.Run(States, options, Now).Select(s => s.Name).ToList();

        [Fact]
        public void Words_must_all_match_in_any_order_case_insensitive()
        {
            var filter = NameFilter.Create("alt fcu", null, out _)!;
            Assert.Equal(new[] { "A32NX_FCU_ALT_MANAGED" }, Names(new() { Filter = filter }));
        }

        [Fact]
        public void Regex_filters_case_insensitively()
        {
            var filter = NameFilter.Create(null, "^a32nx_(elec|fcu_spd)", out _)!;
            Assert.Equal(new[] { "A32NX_ELEC_BAT_1", "A32NX_FCU_SPD_MANAGED" }, Names(new() { Filter = filter }));
        }

        [Fact]
        public void Words_and_regex_combine()
        {
            var filter = NameFilter.Create("managed", "SPD", out _)!;
            Assert.Equal(new[] { "A32NX_FCU_SPD_MANAGED" }, Names(new() { Filter = filter }));
        }

        [Fact]
        public void Invalid_regex_reports_error()
        {
            Assert.Null(NameFilter.Create(null, "([", out var error));
            Assert.StartsWith("Invalid regex", error);
        }

        [Fact]
        public void ChangedWithin_excludes_old_and_never_changed()
        {
            Assert.Equal(new[] { "A32NX_ELEC_BAT_1", "A32NX_FCU_ALT_MANAGED" }, Names(new() { ChangedWithinSeconds = 5 }));
        }

        [Fact]
        public void MinChangeCount_filters()
        {
            Assert.Equal(new[] { "A32NX_FCU_ALT_MANAGED", "A32NX_FCU_SPD_MANAGED" }, Names(new() { MinChangeCount = 3 }));
        }

        [Fact]
        public void Blacklist_hides_unless_included()
        {
            var blacklist = new HashSet<string> { "A32NX_FCU_SPD_MANAGED" };
            Assert.DoesNotContain("A32NX_FCU_SPD_MANAGED", Names(new() { Blacklist = blacklist }));
            Assert.Contains("A32NX_FCU_SPD_MANAGED", Names(new() { Blacklist = blacklist, IncludeBlacklisted = true }));
        }

        [Fact]
        public void Sorts()
        {
            Assert.Equal(
                new[] { "A32NX_ELEC_BAT_1", "A32NX_FCU_ALT_MANAGED", "A32NX_FCU_SPD_MANAGED", "XMLVAR_Baro1_Mode" },
                Names(new() { Sort = LVarSort.Recent }));
            Assert.Equal(
                new[] { "A32NX_FCU_SPD_MANAGED", "A32NX_FCU_ALT_MANAGED", "A32NX_ELEC_BAT_1", "XMLVAR_Baro1_Mode" },
                Names(new() { Sort = LVarSort.Changes }));
        }

        [Theory]
        [InlineData(null, true, LVarSort.Name)]
        [InlineData("", true, LVarSort.Name)]
        [InlineData("RECENT", true, LVarSort.Recent)]
        [InlineData(" changes ", true, LVarSort.Changes)]
        [InlineData("bogus", false, LVarSort.Name)]
        [InlineData("7", false, LVarSort.Name)]
        public void TryParseSort(string? text, bool ok, LVarSort expected)
        {
            Assert.Equal(ok, LVarQuery.TryParseSort(text, out var sort));
            if (ok)
            {
                Assert.Equal(expected, sort);
            }
        }
    }
}
