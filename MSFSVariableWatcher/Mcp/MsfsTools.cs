using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MSFSVariableWatcher.Mcp
{
    /// <summary>
    /// The MCP tools. Read-only towards the sim: nothing here writes an LVAR, triggers an HVAR or
    /// fires a K: event. The only state they change is the app's own SimVar watch list.
    /// </summary>
    [McpServerToolType]
    public sealed class MsfsTools
    {
        private const int MaxLimit = 1000;
        private const int MaxSimVarsPerRead = 50;
        private const int MaxRecordSeconds = 120;
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);

        private readonly IMsfsVariables vars;
        private readonly ISimVarReader simVars;
        private readonly LVarHistory history;
        private readonly IBlacklist blacklist;
        private readonly TimeProvider time;

        public MsfsTools(IMsfsVariables vars, ISimVarReader simVars, LVarHistory history, IBlacklist blacklist, TimeProvider time)
        {
            this.vars = vars;
            this.simVars = simVars;
            this.history = history;
            this.blacklist = blacklist;
            this.time = time;
        }

        private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

        // ---------------------------------------------------------------- status

        [McpServerTool(Name = "get_status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
        [Description("Connection state of FSUIPC/WAPI (LVARs, HVARs) and SimConnect (SimVars), LVAR/HVAR counts and the loaded aircraft title. Call this first when other tools return nothing.")]
        public async Task<StatusResult> GetStatus(CancellationToken cancellationToken)
        {
            string? aircraft = null;
            if (simVars.IsConnected)
            {
                var title = await simVars.ReadOnceAsync(new SimVarKey("TITLE", 0, "", true), ReadTimeout, cancellationToken);
                aircraft = title.Text;
            }

            return new StatusResult(
                FsuipcConnected: vars.IsConnected,
                LVarCount: vars.LVarNames().Count,
                TrackedLVars: history.Count,
                HVarCount: vars.HVarNames().Count,
                SimConnectConnected: simVars.IsConnected,
                SimConnectStatus: simVars.Status,
                Aircraft: aircraft,
                ChangeSequence: history.Sequence,
                ServerTimeUtc: UtcNow);
        }

        // ---------------------------------------------------------------- LVARs

        [McpServerTool(Name = "lvar_list", ReadOnly = true, OpenWorld = false)]
        [Description("Lists and filters LVARs (L: variables) of the loaded aircraft with their current value and change history (tracked app-wide since the LVAR first appeared). " +
                     "Use changedWithinSeconds or sort=recent to find what is moving right now, sort=changes to find noisy ones. Hides the UI's blacklisted LVARs unless includeBlacklisted.")]
        public LVarListResult LVarList(
            [Description("Space-separated words that must all appear in the name (case-insensitive), e.g. \"fcu alt\".")] string? contains = null,
            [Description(".NET regular expression on the name (case-insensitive), e.g. \"^A32NX_(ELEC|HYD)_\".")] string? regex = null,
            [Description("Only LVARs whose last change is at most this many seconds old.")] double? changedWithinSeconds = null,
            [Description("Only LVARs that changed at least this many times.")] long? minChangeCount = null,
            [Description("Include LVARs the user blacklisted in the UI (usually noisy ones).")] bool includeBlacklisted = false,
            [Description("Sort order: \"name\" (default), \"recent\" (last changed first) or \"changes\" (most changes first).")] string? sort = null,
            [Description("Max results (default 100, max 1000).")] int limit = 100,
            [Description("Results to skip, for paging.")] int offset = 0)
        {
            var filter = NameFilter.Create(contains, regex, out var error) ?? throw new McpException(error!);
            if (!LVarQuery.TryParseSort(sort, out var sortOrder))
            {
                throw new McpException($"Unknown sort '{sort}'. Use name, recent or changes.");
            }

            var now = UtcNow;
            var current = vars.LVarNames().ToHashSet(StringComparer.Ordinal);
            string? note = vars.IsConnected ? null : "FSUIPC/WAPI is not connected (is MSFS running?), so no LVARs are available.";

            // The history outlives aircraft changes; only report LVARs that exist right now.
            var states = history.All().Where(s => current.Contains(s.Name));
            var matches = LVarQuery.Run(states, new LVarQueryOptions
            {
                Filter = filter,
                ChangedWithinSeconds = changedWithinSeconds,
                MinChangeCount = minChangeCount,
                Blacklist = includeBlacklisted ? new HashSet<string>() : blacklist.Load(),
                IncludeBlacklisted = includeBlacklisted,
                Sort = sortOrder,
            }, now);

            var (skip, take) = Page(offset, limit);
            var page = matches.Skip(skip).Take(take).Select(s => ToInfo(s, now)).ToList();
            return new LVarListResult(matches.Count, skip, page, note);
        }

        [McpServerTool(Name = "lvar_get", ReadOnly = true, OpenWorld = false)]
        [Description("Current value and change history of specific LVARs by exact name (an 'L:' prefix is ignored).")]
        public IReadOnlyList<LVarGetItem> LVarGet(
            [Description("Exact LVAR names, e.g. [\"A32NX_ENGINE_N1:1\", \"XMLVAR_Baro1_Mode\"].")] string[] names)
        {
            var now = UtcNow;
            return names.Select(raw =>
            {
                var name = StripPrefix(raw.Trim(), "L:");
                var state = history.Get(name);
                if (!vars.TryGetLVarValue(name, out var value))
                {
                    return new LVarGetItem(name, false, null, null, state?.ChangeCount ?? 0, Ago(state?.LastChangedUtc, now));
                }
                return new LVarGetItem(name, true, Num(value), Num(state?.PreviousValue), state?.ChangeCount ?? 0, Ago(state?.LastChangedUtc, now));
            }).ToList();
        }

        [McpServerTool(Name = "lvar_mark", ReadOnly = true, OpenWorld = false)]
        [Description("Snapshots all LVAR values and returns a markId. Then let something happen in the cockpit (or ask the user to press a button) and call lvar_changes_since(markId) to see exactly which LVARs changed. " +
                     "Only the latest 20 marks are kept.")]
        public MarkResult LVarMark()
        {
            var mark = history.Mark(UtcNow);
            return new MarkResult(mark.Id, mark.Sequence, mark.CreatedUtc, history.Count,
                "Call lvar_changes_since with this markId. Pass release=true on the last call to free it.");
        }

        [McpServerTool(Name = "lvar_changes_since", ReadOnly = true, OpenWorld = false)]
        [Description("LVARs that changed since lvar_mark, most recent first, with the value at the mark, the current value and how often each changed. " +
                     "netChanged=false means it changed but is back at its marked value (e.g. a momentary button).")]
        public ChangesResult LVarChangesSince(
            [Description("markId returned by lvar_mark.")] int markId,
            [Description("Space-separated words that must all appear in the name.")] string? contains = null,
            [Description(".NET regular expression on the name.")] string? regex = null,
            [Description("Only LVARs whose current value differs from the marked value.")] bool onlyNetChanged = false,
            [Description("Include LVARs the user blacklisted in the UI.")] bool includeBlacklisted = false,
            [Description("Free the mark after this call.")] bool release = false,
            [Description("Max results (default 200, max 1000).")] int limit = 200)
        {
            var mark = history.GetMark(markId)
                ?? throw new McpException($"Unknown markId {markId} (expired or released). Take a new one with lvar_mark.");
            var filter = NameFilter.Create(contains, regex, out var error) ?? throw new McpException(error!);

            var result = BuildChanges(mark, filter, onlyNetChanged, includeBlacklisted, limit, note: null);
            if (release)
            {
                history.ReleaseMark(markId);
            }
            return result;
        }

        [McpServerTool(Name = "lvar_record_changes", ReadOnly = true, OpenWorld = false)]
        [Description("Records LVAR changes for a number of seconds, then returns them (same format as lvar_changes_since). " +
                     "Use it while the user operates a cockpit control to find the LVARs behind it. With stopOnFirstChange it returns shortly after the first matching change.")]
        public async Task<ChangesResult> LVarRecordChanges(
            [Description("How long to record, 1 to 120 seconds (default 10).")] double seconds = 10,
            [Description("Space-separated words that must all appear in the name.")] string? contains = null,
            [Description(".NET regular expression on the name.")] string? regex = null,
            [Description("Return about half a second after the first matching change instead of waiting the full time.")] bool stopOnFirstChange = false,
            [Description("Only LVARs whose final value differs from the starting value.")] bool onlyNetChanged = false,
            [Description("Include LVARs the user blacklisted in the UI.")] bool includeBlacklisted = false,
            [Description("Max results (default 200, max 1000).")] int limit = 200,
            CancellationToken cancellationToken = default)
        {
            if (seconds is < 1 or > MaxRecordSeconds || double.IsNaN(seconds))
            {
                throw new McpException($"seconds must be between 1 and {MaxRecordSeconds}.");
            }
            var filter = NameFilter.Create(contains, regex, out var error) ?? throw new McpException(error!);
            var blacklisted = includeBlacklisted ? new HashSet<string>() : blacklist.Load();

            var mark = history.Mark(UtcNow);
            try
            {
                using var elapsed = new CancellationTokenSource(TimeSpan.FromSeconds(seconds), time);
                using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, elapsed.Token);

                var seen = mark.Sequence;
                try
                {
                    if (!stopOnFirstChange)
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, window.Token);
                    }

                    while (true)
                    {
                        await history.WaitForChangeAsync(seen, window.Token);
                        seen = history.Sequence;

                        if ((history.ChangesSince(mark.Id) ?? Array.Empty<LVarChange>())
                                .Any(c => filter.Matches(c.Name) && !blacklisted.Contains(c.Name) && (!onlyNetChanged || c.NetChanged)))
                        {
                            // Short grace period: related LVARs usually land in the next update batches.
                            await Task.Delay(TimeSpan.FromMilliseconds(500), time, cancellationToken);
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Recording window elapsed.
                }

                var note = vars.IsConnected ? null : "FSUIPC/WAPI is not connected (is MSFS running?), so nothing could change.";
                return BuildChanges(mark, filter, onlyNetChanged, includeBlacklisted, limit, note);
            }
            finally
            {
                history.ReleaseMark(mark.Id);
            }
        }

        [McpServerTool(Name = "lvar_rescan", ReadOnly = true, OpenWorld = false)]
        [Description("Asks the sim to rescan its LVARs (FSUIPC Reload), so LVARs created after the last scan show up (e.g. ones an aircraft creates when a system starts). " +
                     "Waits up to ~5s for the list to settle and returns the counts and the new names. Use it when an expected LVAR is missing from lvar_list/lvar_get.")]
        public async Task<RescanSummary> RescanLVars(
            [Description("Max new names to return (default 200, max 1000).")] int limit = 200,
            CancellationToken cancellationToken = default)
        {
            var result = await vars.RescanAsync(cancellationToken);
            if (result.Error is not null)
            {
                throw new McpException(result.Error);
            }
            var (_, take) = Page(0, limit);
            return new RescanSummary(result.Before, result.After, result.Added.Count, result.Added.Take(take).ToList());
        }

        // ---------------------------------------------------------------- HVARs / K: events

        [McpServerTool(Name = "hvar_list", ReadOnly = true, OpenWorld = false)]
        [Description("Lists the H: variables (HTML events) the loaded aircraft exposes. HVARs are write-only triggers with no readable value; this only lists their names.")]
        public NameListResult HVarList(
            [Description("Space-separated words that must all appear in the name.")] string? contains = null,
            [Description(".NET regular expression on the name.")] string? regex = null,
            [Description("Max results (default 200, max 1000).")] int limit = 200,
            [Description("Results to skip, for paging.")] int offset = 0)
        {
            var filter = NameFilter.Create(contains, regex, out var error) ?? throw new McpException(error!);
            var matches = vars.HVarNames().Where(filter.Matches).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            var (skip, take) = Page(offset, limit);
            var note = vars.IsConnected ? null : "FSUIPC/WAPI is not connected (is MSFS running?).";
            return new NameListResult(matches.Count, skip, matches.Skip(skip).Take(take).ToList(), note);
        }

        [McpServerTool(Name = "kevent_search", ReadOnly = true, Idempotent = true, OpenWorld = false)]
        [Description("Searches the static catalogue of ~2000 K: events (key events) from the MSFS 2020/2024 SDK docs by name and description. Lookup only: nothing is sent to the sim.")]
        public KEventSearchResult KEventSearch(
            [Description("Space-separated words that must all appear in the name or description, e.g. \"autopilot heading\".")] string? query = null,
            [Description("Optional group filter (exact, case-insensitive), e.g. \"Autopilot\".")] string? group = null,
            [Description("Max results (default 25, max 1000).")] int limit = 25,
            [Description("Results to skip, for paging.")] int offset = 0)
        {
            var matches = KEventCatalog.Search(KEventCatalog.Events, query, group).ToList();
            var (skip, take) = Page(offset, limit);
            var page = matches.Skip(skip).Take(take)
                .Select(e => new KEventItem(e.Name, e.Group, e.Category, e.ParameterCount, e.Parameters, e.Description))
                .ToList();
            return new KEventSearchResult(matches.Count, skip, page);
        }

        // ---------------------------------------------------------------- SimVars

        [McpServerTool(Name = "simvar_search", ReadOnly = true, Idempotent = true, OpenWorld = false)]
        [Description("Searches the catalogue of ~1700 SimVars (A: variables) from the MSFS SDK by name and description. SimVars cannot be listed from the sim, so use this to find names and units, then simvar_read. " +
                     "With neither query nor category, returns the category list.")]
        public SimVarSearchResult SimVarSearch(
            [Description("Space-separated words that must all appear in the name or description, e.g. \"fuel quantity\".")] string? query = null,
            [Description("Optional category filter (exact), e.g. \"Aircraft Engine Variables\".")] string? category = null,
            [Description("Include SimVars the docs mark as deprecated.")] bool includeDeprecated = false,
            [Description("Max results (default 25, max 1000).")] int limit = 25,
            [Description("Results to skip, for paging.")] int offset = 0)
        {
            var categories = string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(category) ? SimVarCatalog.Categories : null;
            var cat = string.IsNullOrWhiteSpace(category)
                ? null
                : SimVarCatalog.Categories.FirstOrDefault(c => c.Equals(category.Trim(), StringComparison.OrdinalIgnoreCase)) ?? category.Trim();

            var matches = SimVarCatalog.Search(query ?? "", cat, hideDeprecated: !includeDeprecated).ToList();
            var (skip, take) = Page(offset, limit);
            var page = matches.Skip(skip).Take(take).Select(s => new SimVarCatalogItem(
                s.Name, s.Unit, s.IsIndexed ? s.Index : null, s.Category, s.Description, s.DocUnits,
                s.IsString, s.IsStruct, s.IsDeprecated, s.Sims)).ToList();
            return new SimVarSearchResult(matches.Count, skip, page, categories);
        }

        [McpServerTool(Name = "simvar_read", ReadOnly = true, OpenWorld = false)]
        [Description("Reads the current value of up to 50 SimVars once via SimConnect (does not add them to the watch list). Unit defaults to the catalogue unit; indexed SimVars take ':N', e.g. \"GENERAL ENG RPM:1\".")]
        public async Task<IReadOnlyList<SimVarValue>> SimVarRead(
            [Description("SimVars to read.")] SimVarRef[] simvars,
            CancellationToken cancellationToken)
        {
            if (simvars.Length == 0 || simvars.Length > MaxSimVarsPerRead)
            {
                throw new McpException($"Pass 1 to {MaxSimVarsPerRead} SimVars.");
            }

            var reads = simvars.Select(async r =>
            {
                var resolved = SimVarRequest.Resolve(r.Name, r.Unit, r.Index, SimVarCatalog.Find, out var error);
                if (resolved is null)
                {
                    return new SimVarValue(r.Name, r.Unit, null, null, error, null);
                }

                var key = resolved.Key;
                var unit = key.IsString ? "string" : key.Unit;
                var result = await simVars.ReadOnceAsync(key, ReadTimeout, cancellationToken);
                return new SimVarValue(key.FullName, unit, Num(result.Number), result.Text, result.Error, resolved.Note);
            });

            return await Task.WhenAll(reads);
        }

        [McpServerTool(Name = "simvar_watch_list", ReadOnly = true, OpenWorld = false)]
        [Description("The SimVar watch list shown on the app's SimVars page (shared with the user), with live values and when each last changed.")]
        public SimVarWatchListResult SimVarWatchList()
        {
            var now = DateTime.Now; // SimVarReading times are local
            var watches = simVars.Watches.Select(w =>
            {
                var reading = w.Reading;
                return new SimVarWatchInfo(
                    w.Id,
                    w.Key.FullName,
                    w.Key.IsString ? "string" : w.Key.Unit,
                    Num(reading?.Number),
                    reading?.Text,
                    reading?.LastChanged is { } changed ? Math.Round((now - changed).TotalSeconds, 1) : null,
                    w.Error);
            }).ToList();
            return new SimVarWatchListResult(simVars.IsConnected, simVars.Status, watches);
        }

        [McpServerTool(Name = "simvar_watch_add", ReadOnly = false, Destructive = false, OpenWorld = false)]
        [Description("Adds SimVars to the watch list on the app's SimVars page (persisted, visible to the user) so they are read continuously and their last change is tracked. For one-off values use simvar_read instead.")]
        public IReadOnlyList<WatchChangeResult> SimVarWatchAdd(
            [Description("SimVars to watch.")] SimVarRef[] simvars)
        {
            return simvars.Select(r =>
            {
                var resolved = SimVarRequest.Resolve(r.Name, r.Unit, r.Index, SimVarCatalog.Find, out var error);
                if (resolved is null)
                {
                    return new WatchChangeResult(r.Name, false, error);
                }
                var ok = simVars.Add(resolved.Key, out var reason);
                return new WatchChangeResult(resolved.Key.FullName, ok, ok ? resolved.Note : reason);
            }).ToList();
        }

        [McpServerTool(Name = "simvar_watch_remove", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
        [Description("Removes SimVars from the watch list on the app's SimVars page, by full name as simvar_watch_list shows it (e.g. \"GENERAL ENG RPM:1\"; every unit of that name is removed).")]
        public IReadOnlyList<WatchChangeResult> SimVarWatchRemove(
            [Description("Full names to remove.")] string[] names)
        {
            var watches = simVars.Watches;
            return names.Select(raw =>
            {
                var name = StripPrefix(raw.Trim(), "A:");
                var matching = watches.Where(w => w.Key.FullName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var w in matching)
                {
                    simVars.Remove(w.Id);
                }
                return new WatchChangeResult(name, matching.Count > 0, matching.Count > 0 ? null : "Not on the watch list.");
            }).ToList();
        }

        // ---------------------------------------------------------------- helpers

        private ChangesResult BuildChanges(LVarMark mark, NameFilter filter, bool onlyNetChanged, bool includeBlacklisted, int limit, string? note)
        {
            var changes = history.ChangesSince(mark.Id)
                ?? throw new McpException($"Mark {mark.Id} expired while in use.");
            var blacklisted = includeBlacklisted ? new HashSet<string>() : blacklist.Load();
            var now = UtcNow;

            var matches = changes
                .Where(c => filter.Matches(c.Name) && !blacklisted.Contains(c.Name) && (!onlyNetChanged || c.NetChanged))
                .ToList();
            var (_, take) = Page(0, limit);
            var page = matches.Take(take).Select(c => new LVarChangeInfo(
                c.Name, Num(c.ValueAtMark), Num(c.Value), c.NetChanged, c.ValueAtMark is null,
                c.ChangesSinceMark, Ago(c.LastChangedUtc, now))).ToList();

            return new ChangesResult(mark.Id, Math.Round((now - mark.CreatedUtc).TotalSeconds, 1), matches.Count, page, note);
        }

        private static LVarInfo ToInfo(LVarState s, DateTime now)
            => new(s.Name, Num(s.Value), Num(s.PreviousValue), s.ChangeCount, Ago(s.LastChangedUtc, now));

        private static (int Skip, int Take) Page(int offset, int limit)
            => (Math.Max(0, offset), Math.Clamp(limit, 1, MaxLimit));

        private static double? Ago(DateTime? utc, DateTime now)
            => utc is { } t ? Math.Round((now - t).TotalSeconds, 1) : null;

        /// <summary>JSON has no NaN/Infinity; those become null.</summary>
        private static double? Num(double? value)
            => value is { } v && double.IsFinite(v) ? v : null;

        private static string StripPrefix(string name, string prefix)
            => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name.Substring(prefix.Length) : name;
    }
}
