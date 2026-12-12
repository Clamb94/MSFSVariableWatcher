using System.Globalization;
using FSUIPC;

namespace MSFSVariableWatcher
{
    public static class MSFSService
    {
        public static void InitMSFSServices()
        {
            // Handle events
            MSFSVariableServices.OnLogEntryReceived += VS_OnLogEntryReceived; // Fired when the WASM module sends a log entry

            MSFSVariableServices.Init(); // Initialise 
            MSFSVariableServices.LogLevel = LOGLEVEL.LOG_LEVEL_INFO; // Set the level of logging
        }

        private static void VS_OnLogEntryReceived(object? sender, LogEventArgs e)
        {
            Console.WriteLine(e.LogEntry);
        }

        public static void Start() => MSFSVariableServices.Start();

        private static int reloading;

        /// <summary>True while <see cref="ReloadAsync"/> runs.</summary>
        public static bool IsReloading => Volatile.Read(ref reloading) == 1;

        /// <summary>
        /// Asks the WASM module to rescan the sim's LVARs/HVARs, so LVARs created after the last scan
        /// (e.g. by aircraft systems that start up late) show up without a reconnect. Reload() is a
        /// native call, so it runs on the thread pool, and only one runs at a time: returns false
        /// when one is already in flight.
        /// </summary>
        public static async Task<bool> ReloadAsync()
        {
            if (Interlocked.Exchange(ref reloading, 1) == 1)
            {
                return false;
            }
            try
            {
                await Task.Run(MSFSVariableServices.Reload).ConfigureAwait(false);
                return true;
            }
            finally
            {
                Volatile.Write(ref reloading, 0);
            }
        }

        public static void Stop() => MSFSVariableServices.Stop();

        /// <summary>
        /// Fires a K: event by handing the WASM module the equivalent calculator code,
        /// e.g. "1 2 (&gt;K:KOHLSMAN_SET)". Parameters are formatted invariant-culture.
        /// Returns the code that was sent (for display in the UI).
        /// </summary>
        public static string SendKeyEvent(string name, IEnumerable<double> parameters)
        {
            var args = string.Join(" ", parameters.Select(p => p.ToString(CultureInfo.InvariantCulture)));
            var code = string.IsNullOrEmpty(args) ? $"(>K:{name})" : $"{args} (>K:{name})";
            MSFSVariableServices.ExecuteCalculatorCode(code);
            return code;
        }

        /// <summary>
        /// Writes <paramref name="value"/> to L:<paramref name="name"/> via calculator code.
        /// The WASM module registers the named variable when it does not exist yet, so this
        /// doubles as "create an LVAR": it shows up in MSFSVariableServices.LVars on the next
        /// scan. Value is formatted invariant-culture.
        /// </summary>
        public static void CreateOrSetLVar(string name, double value)
        {
            var code = $"{value.ToString(CultureInfo.InvariantCulture)} (>L:{name})";
            MSFSVariableServices.ExecuteCalculatorCode(code);
        }

        /// <summary>
        /// Author-sanctioned recovery: Stop() resets the native data-definition state, then
        /// Start() re-attempts the connection. Existing FsLVar.OnValueChanged subscriptions
        /// survive the cycle. Safe to call even when not currently connected.
        /// </summary>
        public static void Reconnect()
        {
            MSFSVariableServices.Stop();
            MSFSVariableServices.Start();
        }
    }
}
