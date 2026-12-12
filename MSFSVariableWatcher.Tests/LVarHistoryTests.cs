using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher.Tests
{
    public class LVarHistoryTests
    {
        private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void First_observation_is_seen_not_changed()
        {
            var h = new LVarHistory();

            Assert.False(h.Observe("A", 1, T0));

            var s = h.Get("A")!;
            Assert.Equal(1, s.Value);
            Assert.Equal(0, s.ChangeCount);
            Assert.Null(s.LastChangedUtc);
            Assert.Null(s.PreviousValue);
            Assert.Equal(T0, s.FirstSeenUtc);
            Assert.Equal(0, h.Sequence);
        }

        [Fact]
        public void Different_value_counts_as_change()
        {
            var h = new LVarHistory();
            h.Observe("A", 1, T0);

            Assert.True(h.Observe("A", 2, T0.AddSeconds(1)));
            Assert.True(h.Observe("A", 3, T0.AddSeconds(2)));

            var s = h.Get("A")!;
            Assert.Equal(3, s.Value);
            Assert.Equal(2, s.PreviousValue);
            Assert.Equal(2, s.ChangeCount);
            Assert.Equal(T0.AddSeconds(2), s.LastChangedUtc);
            Assert.Equal(2, h.Sequence);
            Assert.Equal(2, s.LastChangeSequence);
        }

        [Fact]
        public void Same_value_is_not_a_change_including_NaN()
        {
            var h = new LVarHistory();
            h.Observe("A", 1, T0);
            h.Observe("N", double.NaN, T0);

            Assert.False(h.Observe("A", 1, T0.AddSeconds(1)));
            Assert.False(h.Observe("N", double.NaN, T0.AddSeconds(1)));
            Assert.Equal(0, h.Sequence);
        }

        [Fact]
        public void ChangesSince_reports_old_and_new_values_most_recent_first()
        {
            var h = new LVarHistory();
            h.Observe("A", 0, T0);
            h.Observe("B", 0, T0);
            h.Observe("Quiet", 5, T0);
            h.Observe("A", 1, T0); // before the mark: not reported

            var mark = h.Mark(T0.AddSeconds(1));
            h.Observe("A", 2, T0.AddSeconds(2));
            h.Observe("B", 7, T0.AddSeconds(3));

            var changes = h.ChangesSince(mark.Id)!;

            Assert.Equal(new[] { "B", "A" }, changes.Select(c => c.Name));
            var a = changes.Single(c => c.Name == "A");
            Assert.Equal(1, a.ValueAtMark);
            Assert.Equal(2, a.Value);
            Assert.Equal(1, a.ChangesSinceMark);
            Assert.True(a.NetChanged);
        }

        [Fact]
        public void Momentary_change_back_to_marked_value_is_not_net_changed()
        {
            var h = new LVarHistory();
            h.Observe("BTN", 0, T0);
            var mark = h.Mark(T0);

            h.Observe("BTN", 1, T0.AddSeconds(1));
            h.Observe("BTN", 0, T0.AddSeconds(2));

            var c = Assert.Single(h.ChangesSince(mark.Id)!);
            Assert.False(c.NetChanged);
            Assert.Equal(2, c.ChangesSinceMark);
        }

        [Fact]
        public void LVar_appearing_after_mark_is_reported_as_new()
        {
            var h = new LVarHistory();
            var mark = h.Mark(T0);

            h.Observe("NEW", 4, T0.AddSeconds(1));

            var c = Assert.Single(h.ChangesSince(mark.Id)!);
            Assert.Null(c.ValueAtMark);
            Assert.Equal(4, c.Value);
            Assert.True(c.NetChanged);
        }

        [Fact]
        public void Unknown_or_released_mark_returns_null()
        {
            var h = new LVarHistory();
            var mark = h.Mark(T0);

            Assert.Null(h.ChangesSince(mark.Id + 1));
            Assert.True(h.ReleaseMark(mark.Id));
            Assert.False(h.ReleaseMark(mark.Id));
            Assert.Null(h.ChangesSince(mark.Id));
            Assert.Null(h.GetMark(mark.Id));
        }

        [Fact]
        public void Oldest_marks_are_evicted()
        {
            var h = new LVarHistory();
            var first = h.Mark(T0);
            for (var i = 0; i < LVarHistory.MaxMarks; i++)
            {
                h.Mark(T0);
            }

            Assert.Null(h.GetMark(first.Id));
            Assert.NotNull(h.ChangesSince(first.Id + LVarHistory.MaxMarks));
        }

        [Fact]
        public async Task WaitForChange_completes_on_next_change()
        {
            var h = new LVarHistory();
            h.Observe("A", 0, T0);

            var wait = h.WaitForChangeAsync(h.Sequence, CancellationToken.None);
            Assert.False(wait.IsCompleted);

            h.Observe("A", 0, T0); // same value: still waiting
            await Task.Delay(20);
            Assert.False(wait.IsCompleted);

            h.Observe("A", 1, T0);
            await wait.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task WaitForChange_returns_at_once_when_already_past_and_honours_cancel()
        {
            var h = new LVarHistory();
            h.Observe("A", 0, T0);
            h.Observe("A", 1, T0);

            await h.WaitForChangeAsync(0, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.WaitForChangeAsync(h.Sequence, cts.Token));
        }

        [Fact]
        public void Concurrent_observers_lose_no_changes()
        {
            var h = new LVarHistory();
            const int threads = 8, perThread = 2000;
            for (var t = 0; t < threads; t++)
            {
                h.Observe($"V{t}", -1, T0);
            }

            Parallel.For(0, threads, t =>
            {
                for (var i = 0; i < perThread; i++)
                {
                    h.Observe($"V{t}", i, T0);
                }
            });

            Assert.Equal(threads * perThread, h.Sequence);
            Assert.All(h.All(), s => Assert.Equal(perThread, s.ChangeCount));
        }
    }
}
