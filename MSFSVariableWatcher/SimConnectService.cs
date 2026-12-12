using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.FlightSimulator.SimConnect;
using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher
{
    /// <summary>The latest reading of a watched SimVar. Immutable, swapped in as a whole.</summary>
    public sealed record SimVarReading(double? Number, string? Text, DateTime Received, DateTime? LastChanged)
    {
        public string Display => Text ?? Format(Number);

        /// <summary>
        /// Invariant culture, 9 decimals (as the SDK SimvarWatcher shows them). "Changed" is
        /// judged on this text, so float noise far below it (e.g. 6.5E-13 rpm on a stopped
        /// engine) does not keep a row highlighted.
        /// </summary>
        public static string Format(double? number)
            => number?.ToString("0.#########", CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>A SimVar on the watch list, with its latest reading and any SimConnect error.</summary>
    public sealed class SimVarWatch
    {
        internal SimVarWatch(uint id, SimVarKey key)
        {
            Id = id;
            Key = key;
        }

        /// <summary>Used as both the SimConnect data definition ID and request ID.</summary>
        public uint Id { get; }

        public SimVarKey Key { get; }

        // Reference writes are atomic, so the Blazor thread always sees a whole reading.
        private volatile SimVarReading? reading;
        public SimVarReading? Reading { get => reading; internal set => reading = value; }

        private volatile string? error;
        public string? Error { get => error; internal set => error = value; }
    }

    /// <summary>
    /// Reads SimVars through SimConnect (FSUIPC WAPI only covers L:/H: variables).
    ///
    /// A single dedicated thread owns the <see cref="SimConnect"/> object: it connects (and
    /// reconnects every 3s while MSFS is not there), pumps messages via a wait handle (this
    /// app has no window for the usual WM_USER message), and runs every request the UI makes.
    /// The UI never touches SimConnect itself; it queues commands, so no SimConnect call ever
    /// happens on two threads at once.
    ///
    /// Each watch gets its own data definition and request, read with
    /// SIMCONNECT_PERIOD.VISUAL_FRAME + CHANGED, so SimConnect only sends a value when it
    /// changes. The watch list is shared by all browser tabs and persisted by
    /// <see cref="SimVarWatchStore"/>.
    /// </summary>
    public sealed class SimConnectService : BackgroundService, ISimVarReader
    {
        private const string ClientName = "MSFSVariableWatcher";
        private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);

        // The managed API takes enums for definition and request IDs; any uint cast to this
        // enum works, which lets every watch use its own numeric ID.
        private enum DynamicId : uint { }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
        private struct String256
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string Value;
        }

        private readonly object gate = new();
        private readonly List<SimVarWatch> watches = new();
        private uint nextId = 1;

        // Commands take no SimConnect parameter on purpose: nothing reachable from the
        // constructor or the public API may mention a SimConnect type, or a missing/broken
        // Microsoft.FlightSimulator.SimConnect.dll would throw there and take the whole app
        // (LVAR pages included) down. Only the SimConnect thread touches those types, and it
        // turns a load failure into a status message.
        private readonly ConcurrentQueue<Action> commands = new();
        private readonly AutoResetEvent commandSignal = new(false);
        private readonly AutoResetEvent simConnectSignal = new(false);

        // Packet ID of each AddToDataDefinition/RequestDataOnSimObject -> watch ID, so an
        // asynchronous SimConnect exception can be pinned on the watch that caused it.
        private readonly ConcurrentDictionary<uint, uint> sentPackets = new();

        // One-shot reads (ReadOnceAsync, used by the MCP tools): their own definition/request
        // IDs, far above the watch IDs, so they never collide and never show up on the watch list.
        private sealed class OneShot
        {
            public OneShot(SimVarKey key) => Key = key;
            public SimVarKey Key { get; }
            public TaskCompletionSource<SimVarReadResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private const uint FirstOneShotId = 0x8000_0000;
        private readonly ConcurrentDictionary<uint, OneShot> oneShots = new();
        private int nextOneShot;

        private SimConnect? simConnect; // only touched on the SimConnect thread

        // Watch IDs registered on the current connection (SimConnect thread only). An Add that
        // races the connect would otherwise register twice: once from its own queued command
        // and once from OnRecvOpen, and a second AddToDataDefinition appends a second field.
        private readonly HashSet<uint> registered = new();

        private volatile bool connected;
        private volatile string status = "Not connected";
        private long version;

        public SimConnectService()
        {
            foreach (var key in SimVarWatchStore.Load())
            {
                watches.Add(new SimVarWatch(nextId++, key));
            }
        }

        /// <inheritdoc />
        public event Action<SimVarKey, SimVarReading>? ReadingChanged;

        /// <summary>True once MSFS has acknowledged the connection (SIMCONNECT_RECV_OPEN).</summary>
        public bool IsConnected => connected;

        /// <summary>Human-readable connection state, e.g. the sim version or the last failure.</summary>
        public string Status => status;

        /// <summary>Bumped on every change (values, list, connection); the UI polls it to throttle renders.</summary>
        public long Version => Interlocked.Read(ref version);

        public IReadOnlyList<SimVarWatch> Watches
        {
            get { lock (gate) { return watches.ToList(); } }
        }

        /// <summary>Adds a watch. Returns false (with a reason) when the key is invalid or already watched.</summary>
        public bool Add(SimVarKey key, out string? reason)
        {
            key = key with { Name = key.Name.Trim(), Unit = key.IsString ? "" : key.Unit.Trim() };

            if (string.IsNullOrWhiteSpace(key.Name))
            {
                reason = "Enter a SimVar name.";
                return false;
            }
            if (!key.IsString && string.IsNullOrWhiteSpace(key.Unit))
            {
                reason = "Enter a unit (or tick String).";
                return false;
            }
            if (key.Index < 0)
            {
                reason = "Index must be 0 or more.";
                return false;
            }

            SimVarWatch watch;
            lock (gate)
            {
                if (watches.Any(w => w.Key.SameAs(key)))
                {
                    reason = $"{key.FullName} is already watched.";
                    return false;
                }

                watch = new SimVarWatch(nextId++, key);
                watches.Add(watch);
                SimVarWatchStore.Save(watches.Select(w => w.Key));
            }

            Enqueue(() => Register(watch));
            Touch();
            reason = null;
            return true;
        }

        public void Remove(uint id)
        {
            SimVarWatch? watch;
            lock (gate)
            {
                watch = watches.FirstOrDefault(w => w.Id == id);
                if (watch is null)
                {
                    return;
                }
                watches.Remove(watch);
                SimVarWatchStore.Save(watches.Select(w => w.Key));
            }

            Enqueue(() => Unregister(watch));
            Touch();
        }

        public void RemoveAll()
        {
            List<SimVarWatch> removed;
            lock (gate)
            {
                removed = watches.ToList();
                watches.Clear();
                SimVarWatchStore.Save(Array.Empty<SimVarKey>());
            }

            Enqueue(() => removed.ForEach(Unregister));
            Touch();
        }

        /// <summary>
        /// Reads a SimVar once (SIMCONNECT_PERIOD.ONCE) without putting it on the watch list.
        /// Never throws for sim-side problems: a disconnect, an unknown name/unit or a timeout
        /// come back as <see cref="SimVarReadResult.Error"/>.
        /// </summary>
        public async Task<SimVarReadResult> ReadOnceAsync(SimVarKey key, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (!connected)
            {
                return SimVarReadResult.Fail($"SimConnect is not connected ({status}).");
            }

            // Wraps within the upper half of the uint range; by then the oldest is long gone.
            var id = FirstOneShotId + ((uint)Interlocked.Increment(ref nextOneShot) & 0x7FFF_FFFF);
            var shot = new OneShot(key);
            oneShots[id] = shot;
            Enqueue(() => StartOneShot(id, shot));

            try
            {
                return await shot.Result.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return SimVarReadResult.Fail($"No answer from SimConnect within {timeout.TotalSeconds:0.#}s.");
            }
            finally
            {
                // Still pending (timeout/cancel): drop it and free its data definition.
                if (oneShots.TryRemove(id, out _))
                {
                    Enqueue(() => ClearDefinition(id));
                }
            }
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // A real thread rather than a pool task: it blocks on wait handles for the whole
            // app lifetime, and it must never run on the host startup path.
            var tcs = new TaskCompletionSource();
            var thread = new Thread(() =>
            {
                try
                {
                    Run(stoppingToken);
                }
                catch (Exception ex)
                {
                    // Typically FileNotFound/BadImageFormat for the SimConnect DLLs.
                    // Assembly load failures can come with an empty Message, so name the file too.
                    var file = (ex as FileNotFoundException)?.FileName ?? (ex as BadImageFormatException)?.FileName;
                    status = $"SimConnect unavailable ({ex.GetType().Name}{(file is null ? "" : $", {file}")}). {ex.Message}".Trim();
                    Console.WriteLine(status);
                    Touch();
                }
                finally
                {
                    try
                    {
                        Close();
                    }
                    catch (Exception)
                    {
                        // Close() cannot even be compiled when the SimConnect DLL failed to load.
                    }
                    tcs.TrySetResult();
                }
            })
            {
                IsBackground = true,
                Name = "SimConnect",
            };
            thread.Start();
            return tcs.Task;
        }

        private void Run(CancellationToken stoppingToken)
        {
            var handles = new WaitHandle[] { simConnectSignal, commandSignal, stoppingToken.WaitHandle };

            while (!stoppingToken.IsCancellationRequested)
            {
                if (simConnect is null && !TryOpen())
                {
                    // Commands queued while disconnected are dropped: everything on the watch
                    // list is registered again on the next connect anyway.
                    commands.Clear();
                    stoppingToken.WaitHandle.WaitOne(RetryInterval);
                    continue;
                }

                // The timeout is only a safety net; SimConnect signals its handle per message.
                WaitHandle.WaitAny(handles, TimeSpan.FromSeconds(1));

                try
                {
                    while (simConnect is not null && commands.TryDequeue(out var command))
                    {
                        command();
                    }

                    simConnect?.ReceiveMessage();
                }
                catch (COMException ex)
                {
                    // ReceiveMessage throws once MSFS has gone away without a clean quit.
                    Console.WriteLine($"SimConnect connection lost: {ex.Message}");
                    Close();
                    status = "Connection lost, reconnecting...";
                    Touch();
                }
            }
        }

        private bool TryOpen()
        {
            try
            {
                // hWnd 0 + an event handle: SimConnect signals the handle instead of posting
                // a window message, and ReceiveMessage() dispatches to the handlers below.
                var sc = new SimConnect(ClientName, IntPtr.Zero, 0, simConnectSignal, 0);
                sc.OnRecvOpen += OnRecvOpen;
                sc.OnRecvQuit += OnRecvQuit;
                sc.OnRecvException += OnRecvException;
                sc.OnRecvSimobjectData += OnRecvSimobjectData;
                simConnect = sc;
                status = "Connecting...";
                Touch();
                return true;
            }
            catch (COMException)
            {
                // Expected whenever MSFS is not running; retried every 3s.
                if (status != "Not connected")
                {
                    status = "Not connected";
                    Touch();
                }
                return false;
            }
        }

        private void Close()
        {
            connected = false;
            sentPackets.Clear();
            registered.Clear();
            foreach (var id in oneShots.Keys.ToList())
            {
                if (oneShots.TryRemove(id, out var shot))
                {
                    shot.Result.TrySetResult(SimVarReadResult.Fail("SimConnect connection closed."));
                }
            }
            try
            {
                simConnect?.Dispose(); // same as SimConnect_Close
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SimConnect close failed: {ex.Message}");
            }
            simConnect = null;
        }

        private void OnRecvOpen(SimConnect sender, SIMCONNECT_RECV_OPEN data)
        {
            connected = true;
            status = $"Connected to {data.szApplicationName} {data.dwApplicationVersionMajor}.{data.dwApplicationVersionMinor}";
            Console.WriteLine($"SimConnect: {status}");

            foreach (var watch in Watches)
            {
                Register(watch);
            }
            Touch();
        }

        private void OnRecvQuit(SimConnect sender, SIMCONNECT_RECV data)
        {
            Console.WriteLine("SimConnect: MSFS has exited.");
            Close();
            status = "MSFS has exited, waiting for it to come back...";
            Touch();
        }

        private void OnRecvException(SimConnect sender, SIMCONNECT_RECV_EXCEPTION data)
        {
            var code = (SIMCONNECT_EXCEPTION)data.dwException;
            // SimConnect answers an unknown SimVar name or unit with UNRECOGNIZED_ID.
            var exception = code == SIMCONNECT_EXCEPTION.UNRECOGNIZED_ID
                ? "Unknown SimVar or unit (UNRECOGNIZED_ID)"
                : code.ToString();
            if (sentPackets.TryGetValue(data.dwSendID, out var id) && oneShots.TryRemove(id, out var shot))
            {
                shot.Result.TrySetResult(SimVarReadResult.Fail(exception));
                ClearDefinition(id);
            }
            else if (sentPackets.TryGetValue(data.dwSendID, out id) && Find(id) is { } watch)
            {
                watch.Error = exception;
            }
            else
            {
                Console.WriteLine($"SimConnect exception: {exception} (packet {data.dwSendID})");
            }
            Touch();
        }

        private void OnRecvSimobjectData(SimConnect sender, SIMCONNECT_RECV_SIMOBJECT_DATA data)
        {
            if (oneShots.TryRemove(data.dwRequestID, out var shot))
            {
                if (data.dwData.Length == 0)
                {
                    shot.Result.TrySetResult(SimVarReadResult.Fail("SimConnect returned no data."));
                }
                else if (shot.Key.IsString)
                {
                    shot.Result.TrySetResult(new SimVarReadResult(null, ((String256)data.dwData[0]).Value ?? "", null));
                }
                else
                {
                    shot.Result.TrySetResult(new SimVarReadResult((double)data.dwData[0], null, null));
                }
                ClearDefinition(data.dwRequestID);
                return;
            }

            if (Find(data.dwRequestID) is not { } watch || data.dwData.Length == 0)
            {
                return; // a request for a watch that has since been removed
            }

            var now = DateTime.Now;
            var previous = watch.Reading;
            SimVarReading reading;
            bool changed;

            if (watch.Key.IsString)
            {
                var text = ((String256)data.dwData[0]).Value ?? "";
                changed = previous is not null && previous.Text != text;
                reading = new SimVarReading(null, text, now, changed ? now : previous?.LastChanged);
            }
            else
            {
                var number = (double)data.dwData[0];
                changed = previous is not null && previous.Display != SimVarReading.Format(number);
                reading = new SimVarReading(number, null, now, changed ? now : previous?.LastChanged);
            }

            watch.Reading = reading;
            watch.Error = null;
            Touch();

            if (changed || previous is null)
            {
                try
                {
                    ReadingChanged?.Invoke(watch.Key, reading);
                }
                catch (Exception ex)
                {
                    // A subscriber bug must not take down the SimConnect thread.
                    Console.WriteLine($"SimVar reading handler failed: {ex.Message}");
                }
            }
        }

        private void Register(SimVarWatch watch)
        {
            if (simConnect is not { } sc || !connected || !registered.Add(watch.Id))
            {
                return; // OnRecvOpen registers the whole list once the sim answers
            }

            var id = (DynamicId)watch.Id;
            try
            {
                if (watch.Key.IsString)
                {
                    sc.AddToDataDefinition(id, watch.Key.FullName, null, SIMCONNECT_DATATYPE.STRING256, 0f, SimConnect.SIMCONNECT_UNUSED);
                    TrackPacket(sc, watch);
                    // Without this the managed marshaller hands back a uint instead of the value.
                    sc.RegisterDataDefineStruct<String256>(id);
                }
                else
                {
                    sc.AddToDataDefinition(id, watch.Key.FullName, watch.Key.Unit, SIMCONNECT_DATATYPE.FLOAT64, 0f, SimConnect.SIMCONNECT_UNUSED);
                    TrackPacket(sc, watch);
                    sc.RegisterDataDefineStruct<double>(id);
                }

                sc.RequestDataOnSimObject(id, id, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                    SIMCONNECT_PERIOD.VISUAL_FRAME, SIMCONNECT_DATA_REQUEST_FLAG.CHANGED, 0, 0, 0);
                TrackPacket(sc, watch);
            }
            catch (COMException ex)
            {
                watch.Error = ex.Message;
            }
        }

        private void Unregister(SimVarWatch watch)
        {
            if (simConnect is not { } sc || !connected || !registered.Remove(watch.Id))
            {
                return;
            }

            var id = (DynamicId)watch.Id;
            try
            {
                sc.RequestDataOnSimObject(id, id, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                    SIMCONNECT_PERIOD.NEVER, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
                sc.ClearDataDefinition(id);
            }
            catch (COMException ex)
            {
                Console.WriteLine($"Could not stop reading {watch.Key.FullName}: {ex.Message}");
            }
        }

        private void StartOneShot(uint id, OneShot shot)
        {
            if (!oneShots.ContainsKey(id))
            {
                return; // timed out before the SimConnect thread got to it
            }
            if (simConnect is not { } sc || !connected)
            {
                if (oneShots.TryRemove(id, out _))
                {
                    shot.Result.TrySetResult(SimVarReadResult.Fail("SimConnect is not connected."));
                }
                return;
            }

            var defId = (DynamicId)id;
            try
            {
                if (shot.Key.IsString)
                {
                    sc.AddToDataDefinition(defId, shot.Key.FullName, null, SIMCONNECT_DATATYPE.STRING256, 0f, SimConnect.SIMCONNECT_UNUSED);
                    sentPackets[sc.GetLastSentPacketID()] = id;
                    sc.RegisterDataDefineStruct<String256>(defId);
                }
                else
                {
                    sc.AddToDataDefinition(defId, shot.Key.FullName, shot.Key.Unit, SIMCONNECT_DATATYPE.FLOAT64, 0f, SimConnect.SIMCONNECT_UNUSED);
                    sentPackets[sc.GetLastSentPacketID()] = id;
                    sc.RegisterDataDefineStruct<double>(defId);
                }

                sc.RequestDataOnSimObject(defId, defId, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                    SIMCONNECT_PERIOD.ONCE, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
                sentPackets[sc.GetLastSentPacketID()] = id;
            }
            catch (COMException ex)
            {
                if (oneShots.TryRemove(id, out _))
                {
                    shot.Result.TrySetResult(SimVarReadResult.Fail(ex.Message));
                }
                ClearDefinition(id);
            }
        }

        /// <summary>Frees a one-shot's data definition (SimConnect thread only). Best-effort.</summary>
        private void ClearDefinition(uint id)
        {
            // Its packets can no longer fail, and agents may read thousands of times.
            foreach (var packet in sentPackets.Where(p => p.Value == id).Select(p => p.Key).ToList())
            {
                sentPackets.TryRemove(packet, out _);
            }

            if (simConnect is not { } sc || !connected)
            {
                return;
            }
            try
            {
                sc.ClearDataDefinition((DynamicId)id);
            }
            catch (COMException)
            {
                // Already gone with the connection; nothing to free.
            }
        }

        private void TrackPacket(SimConnect sc, SimVarWatch watch)
        {
            sentPackets[sc.GetLastSentPacketID()] = watch.Id;
        }

        private SimVarWatch? Find(uint id)
        {
            lock (gate)
            {
                return watches.FirstOrDefault(w => w.Id == id);
            }
        }

        private void Enqueue(Action command)
        {
            commands.Enqueue(command);
            commandSignal.Set();
        }

        private void Touch() => Interlocked.Increment(ref version);

        public override void Dispose()
        {
            base.Dispose();
            commandSignal.Dispose();
            simConnectSignal.Dispose();
        }
    }
}
