namespace MSFSVariableWatcher.Mcp
{
    /// <summary>Outcome of an LVAR rescan: counts before/after and the names that appeared.</summary>
    public sealed record RescanResult(int Before, int After, IReadOnlyList<string> Added, string? Error)
    {
        public static RescanResult Fail(string error, int count) => new(count, count, Array.Empty<string>(), error);
    }

    /// <summary>
    /// Runs an LVAR rescan (<c>MSFSVariableServices.Reload()</c>) and waits for the list to settle.
    /// The WASM module answers asynchronously, so the new names usually arrive after Reload returns:
    /// this polls the name list until its count has changed and then held still for two polls, or
    /// until <c>settle</c> runs out (an unchanged list is a valid result: nothing new to find).
    /// Separate from FSUIPC so the waiting logic is testable.
    /// </summary>
    public static class LVarRescan
    {
        public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

        public static async Task<RescanResult> RunAsync(
            Func<Task> reload,
            Func<IReadOnlyList<string>> names,
            TimeProvider time,
            TimeSpan settle,
            CancellationToken cancellationToken)
        {
            var before = names().ToHashSet(StringComparer.Ordinal);

            await reload().ConfigureAwait(false);

            var deadline = time.GetUtcNow() + settle;
            var last = -1;
            var stable = 0;
            while (time.GetUtcNow() < deadline)
            {
                await Task.Delay(PollInterval, time, cancellationToken).ConfigureAwait(false);
                var count = names().Count;
                if (count != before.Count && count == last)
                {
                    if (++stable >= 2)
                    {
                        break;
                    }
                }
                else
                {
                    stable = 0;
                }
                last = count;
            }

            var after = names();
            var added = after.Where(n => !before.Contains(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            return new RescanResult(before.Count, after.Count, added, null);
        }
    }
}
