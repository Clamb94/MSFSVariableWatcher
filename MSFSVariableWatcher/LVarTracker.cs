using FSUIPC;
using MSFSVariableWatcher.History;
using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher
{
    /// <summary>
    /// Feeds the app-wide <see cref="LVarHistory"/> that the MCP tools query. Unlike the change
    /// tracking in Pages/Lvars.razor (per browser tab, gone when the tab closes), this runs for the
    /// whole app lifetime, so an agent sees change history without a UI open.
    ///
    /// Changes come from <see cref="MSFSVariableServices.OnValuesChanged"/>, which hands over the
    /// batch in <see cref="MSFSVariableServices.LVarsChanged"/>. A slow sweep over every LVAR also
    /// registers newly appeared LVARs (their first value counts as "seen", not as a change) and
    /// catches anything the event missed, e.g. around a reconnect.
    /// </summary>
    public sealed class LVarTracker : BackgroundService
    {
        private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(2);

        private readonly LVarHistory history;
        private readonly VariableHistoryService subscriptions;
        private readonly TimeProvider time;
        private volatile bool stopped;

        public LVarTracker(LVarHistory history, VariableHistoryService subscriptions, TimeProvider time)
        {
            this.history = history;
            this.subscriptions = subscriptions;
            this.time = time;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Off the host startup path, like ConnectionMonitor: nothing FSUIPC-related may run
            // synchronously inside StartAsync.
            await Task.Yield();

            try
            {
                MSFSVariableServices.OnValuesChanged += OnValuesChanged;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"LVAR tracker could not subscribe to FSUIPC: {ex.Message}");
                return;
            }

            try
            {
                using var timer = new PeriodicTimer(SweepInterval, time);
                do
                {
                    Sweep();
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
            finally
            {
                stopped = true;
                MSFSVariableServices.OnValuesChanged -= OnValuesChanged;
            }
        }

        private void OnValuesChanged(object? sender, EventArgs e)
        {
            if (stopped)
            {
                return;
            }

            try
            {
                var now = time.GetUtcNow().UtcDateTime;
                foreach (FsLVar lvar in MSFSVariableServices.LVarsChanged)
                {
                    Observe(lvar.Name, lvar.Value, now);
                }
            }
            catch (Exception ex)
            {
                // Never let an exception escape into the FSUIPC callback thread.
                Console.WriteLine($"LVAR tracker error: {ex.Message}");
            }
        }

        private void Observe(string name, double value, DateTime now)
        {
            if (history.Observe(name, value, now))
            {
                // Only real changes: the history service records the initial value itself on subscribe.
                subscriptions.OnLVarChanged(name, value);
            }
        }

        private void Sweep()
        {
            try
            {
                if (!MSFSVariableServices.IsRunning)
                {
                    return;
                }

                var now = time.GetUtcNow().UtcDateTime;
                foreach (FsLVar lvar in MSFSVariableServices.LVars)
                {
                    Observe(lvar.Name, lvar.Value, now);
                }
            }
            catch (Exception ex)
            {
                // The collection is rebuilt on reconnect, so enumeration can fail mid-sweep; the
                // next sweep picks up where this one left off.
                Console.WriteLine($"LVAR tracker sweep failed: {ex.Message}");
            }
        }
    }
}
