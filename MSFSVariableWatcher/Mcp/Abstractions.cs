using FSUIPC;

namespace MSFSVariableWatcher.Mcp
{
    /// <summary>What the MCP tools need from FSUIPC/WAPI. Faked in tests (no sim, no native DLL).</summary>
    public interface IMsfsVariables
    {
        bool IsConnected { get; }

        IReadOnlyList<string> LVarNames();

        /// <summary>Live value of an LVAR; false when it does not exist (or vanished mid-reconnect).</summary>
        bool TryGetLVarValue(string name, out double value);

        IReadOnlyList<string> HVarNames();

        bool IsRescanning { get; }

        /// <summary>Rescans the sim's LVARs (FSUIPC Reload) and reports which appeared. Never throws for sim-side problems.</summary>
        Task<RescanResult> RescanAsync(CancellationToken cancellationToken);
    }

    /// <summary>Result of a one-shot SimVar read: a number or a string, or an error.</summary>
    public sealed record SimVarReadResult(double? Number, string? Text, string? Error)
    {
        public static SimVarReadResult Fail(string error) => new(null, null, error);
    }

    /// <summary>What the MCP tools need from <see cref="SimConnectService"/>. Faked in tests.</summary>
    public interface ISimVarReader
    {
        bool IsConnected { get; }

        string Status { get; }

        IReadOnlyList<SimVarWatch> Watches { get; }

        bool Add(SimVarKey key, out string? reason);

        void Remove(uint id);

        /// <summary>
        /// Raised for a watched SimVar's first reading and whenever its displayed value changes.
        /// Fires on the SimConnect thread: handlers must be quick and thread-safe.
        /// </summary>
        event Action<SimVarKey, SimVarReading>? ReadingChanged;

        /// <summary>Reads a SimVar once without putting it on the watch list.</summary>
        Task<SimVarReadResult> ReadOnceAsync(SimVarKey key, TimeSpan timeout, CancellationToken cancellationToken);
    }

    /// <summary>The real <see cref="IMsfsVariables"/>, straight on <see cref="MSFSVariableServices"/>.</summary>
    public sealed class FsuipcVariables : IMsfsVariables
    {
        private static readonly TimeSpan RescanSettle = TimeSpan.FromSeconds(5);

        private readonly TimeProvider time;

        public FsuipcVariables(TimeProvider time)
        {
            this.time = time;
        }

        public bool IsRescanning => MSFSService.IsReloading;

        public async Task<RescanResult> RescanAsync(CancellationToken cancellationToken)
        {
            if (!IsConnected)
            {
                return RescanResult.Fail("FSUIPC/WAPI is not connected (is MSFS running?).", 0);
            }
            if (MSFSService.IsReloading)
            {
                return RescanResult.Fail("A rescan is already running.", LVarNames().Count);
            }

            try
            {
                return await LVarRescan.RunAsync(
                    async () =>
                    {
                        if (!await MSFSService.ReloadAsync())
                        {
                            throw new InvalidOperationException("A rescan is already running.");
                        }
                    },
                    LVarNames, time, RescanSettle, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return RescanResult.Fail($"Rescan failed: {ex.Message}", LVarNames().Count);
            }
        }

        public bool IsConnected
        {
            get
            {
                try
                {
                    return MSFSVariableServices.IsRunning;
                }
                catch
                {
                    return false;
                }
            }
        }

        public IReadOnlyList<string> LVarNames()
        {
            try
            {
                return MSFSVariableServices.LVars.Names.ToList();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        public bool TryGetLVarValue(string name, out double value)
        {
            value = 0;
            try
            {
                // The LVAR set is rebuilt on reconnect, so check and read can race; hence the catch.
                if (!MSFSVariableServices.LVars.Names.Contains(name))
                {
                    return false;
                }
                value = MSFSVariableServices.LVars[name].Value;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public IReadOnlyList<string> HVarNames()
        {
            try
            {
                return MSFSVariableServices.HVars.Names.ToList();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }
    }
}
