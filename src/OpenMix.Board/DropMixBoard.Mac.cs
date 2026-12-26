using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace OpenMix.Board;

/// <summary>macOS driver for the physical DropMix board. The GATT link runs in a small CoreBluetooth helper app
/// (Mac/ble-helper.swift, built as ble-helper.app); this class launches it through LaunchServices, talks to it
/// over a Unix domain socket (newline-delimited JSON) and exposes the same reverse-engineered protocol as the
/// WinRT driver in DropMixBoard.cs: poll the slots, detect card add/remove, drive the LEDs, read the battery
/// and firmware, relay the EQ button, and report scan/link status.
///
/// The pure protocol layer (BoardProtocol, SlotTracker, BoardLeds, CardSignature) is shared with the Windows build.</summary>
public sealed class DropMixBoard : IAsyncDisposable
{
    private HelperConnection? _helper;
    private volatile bool _ready;

    private readonly SemaphoreSlim _reqLock = new(1, 1);
    private readonly BoardProtocol.FrameReassembler _reassembler = new();
    private readonly SlotTracker _tracker = new();
    private TaskCompletionSource<BoardProtocol.Frame>? _pending;

    private TaskCompletionSource<JsonElement?>? _scanTcs;
    private TaskCompletionSource<bool>? _connectTcs;
    private readonly Dictionary<int, TaskCompletionSource<(bool ok, string? error)>> _writes = new();
    private readonly Dictionary<int, TaskCompletionSource<(bool ok, string? hex, string? error)>> _reads = new();
    private int _nextId;

    private Dictionary<string, int> _charProps = new();   // characteristic name → GATT properties bitmask (replaced on connect)

    public event Action<CardEvent>? CardChanged;

    /// <summary>While true, slot polling pauses (the app suppresses card-count requests during the wheel,
    /// coin flip and Clash start) and resumes reading afterwards.</summary>
    public Func<bool>? SuspendPolling { get; set; }

    /// <summary>What the tracker believes is on each game slot (bottom → top).</summary>
    public IReadOnlyList<Cti>[] Contents() => Enumerable.Range(0, 5).Select(i => _tracker.Contents((Slot)i)).ToArray();
    public int CardCount => Contents().Sum(c => c.Count);

    /// <summary>Seed the tracker with known stacks (after a reconnect).</summary>
    public void Seed(IReadOnlyList<Cti>[] stacks) { for (int i = 0; i < 5 && i < stacks.Length; i++) _tracker.Seed((Slot)i, stacks[i]); }

    /// <summary>BluetoothBoardReader kAutomatic read size: Tiny if &lt;10 cards and no stack ≥4; Small if a stack has
    /// 4–6 or there are 10–24 cards; Medium if &lt;45 cards and no stack ≥10; else Large.</summary>
    public static BoardProtocol.ReadSize AutoReadSize(int total, int tallest) =>
        total < 10 && tallest < 4 ? BoardProtocol.ReadSize.Tiny
        : tallest <= 6 && total < 25 ? BoardProtocol.ReadSize.Small
        : total < 45 && tallest < 10 ? BoardProtocol.ReadSize.Medium
        : BoardProtocol.ReadSize.Large;
    public event Action<SlotContents>? SlotResynced;
    public event Action<BoardButton>? ButtonPressed;
    public event Action<int>? BatteryLevelChanged;      // percent
    public event Action<string>? Log;
    /// <summary>Raw traffic trace (hex), for tuning against hardware. Null = off.</summary>
    public Action<string>? Trace { get; set; }
    /// <summary>Raised when the BLE link drops after a successful connect.</summary>
    public event Action? Disconnected;
    public string? DeviceName { get; private set; }

    public string? FirmwareVersion { get; private set; }
    public bool IsConnected => _ready && _helper is { IsOpen: true };

    // ---- connection ------------------------------------------------------------

    /// <summary>Scan for a board and connect. Returns false on timeout.</summary>
    /// <summary>GetBluetoothRSSIConnectThreshold: adverts weaker than this (dBm) don't connect (-60); the connect
    /// panel's retry sets IgnoreRssi (the original's threshold -999).</summary>
    public int RssiThreshold { get; set; } = -60;
    public bool IgnoreRssi { get; set; }
    /// <summary>A board was heard but too far away (BluetoothConnectionChecker OutOfRange).</summary>
    public event Action<short>? OutOfRange;
    /// <summary>BluetoothBoardReader: not board-ready within 8 s of connecting → disconnect, connection failed.</summary>
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(8);

    public async Task<bool> ConnectAsync(TimeSpan timeout, bool includeOta = false)
    {
        ConnectFailed = false;
        _ready = false;
        await CloseHelperAsync().ConfigureAwait(false);

        HelperConnection helper;
        try { helper = await HelperConnection.StartAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false); }
        catch (Exception ex)
        {
            Log?.Invoke($"Bluetooth helper: {ex.Message}");
            ConnectFailed = true;
            return false;
        }
        _helper = helper;
        helper.Message += OnHelperMessage;
        helper.Closed += OnHelperClosed;

        // scan: the helper reports weak boards (OutOfRange) and the first acceptable one ("found")
        var scanTcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _scanTcs = scanTcs;
        helper.Send(new { cmd = "scan", timeout = timeout.TotalSeconds, rssiThreshold = RssiThreshold, ignoreRssi = IgnoreRssi, includeOta });
        var scanWait = await Task.WhenAny(scanTcs.Task, Task.Delay(timeout + TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        _scanTcs = null;
        if (scanWait != scanTcs.Task || scanTcs.Task.Result is not { } found) return false;

        string id = Str(found, "id") ?? "";
        string name = Str(found, "name") ?? "";
        int rssi = found.TryGetProperty("rssi", out var rv) ? rv.GetInt32() : 0;
        Log?.Invoke($"found '{name}' ({id}, rssi {rssi})");

        var connectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectTcs = connectTcs;
        helper.Send(new { cmd = "connect", id, timeout = (ReadyTimeout + TimeSpan.FromSeconds(4)).TotalSeconds });
        var ready = connectTcs.Task;
        if (await Task.WhenAny(ready, Task.Delay(ReadyTimeout)).ConfigureAwait(false) != ready)
        {
            Log?.Invoke("BLE Connect: connection failed (not ready within 8 s)");
            ConnectFailed = true;
            _connectTcs = null;
            try { helper.Send(new { cmd = "disconnect" }); } catch { }
            return false;
        }
        _connectTcs = null;
        bool ok = ready.Result;
        ConnectFailed = !ok;
        return ok;
    }
    /// <summary>The last attempt found a board but couldn't get it ready (the panel's "ERROR CONNECTING").</summary>
    public bool ConnectFailed { get; private set; }

    private void OnHelperMessage(JsonElement m)
    {
        string ev = Str(m, "event") ?? "";
        switch (ev)
        {
            case "log":
                if (Str(m, "msg") is { Length: > 0 } msg) Log?.Invoke(msg);
                break;
            case "scan_out_of_range":
                if (m.TryGetProperty("rssi", out var orv)) OutOfRange?.Invoke((short)orv.GetInt32());
                break;
            case "found":
                _scanTcs?.TrySetResult(m.Clone());
                break;
            case "scan_timeout":
                _scanTcs?.TrySetResult(null);
                break;
            case "scan_failed":
                Log?.Invoke(Str(m, "error") ?? "scan failed");
                _scanTcs?.TrySetResult(null);
                break;
            case "connected":
                {
                    DeviceName = Str(m, "name");
                    FirmwareVersion = Str(m, "firmware") is { Length: > 0 } fw ? fw : null;
                    var props = new Dictionary<string, int>();
                    if (m.TryGetProperty("chars", out var chars) && chars.ValueKind == JsonValueKind.Object)
                        foreach (var p in chars.EnumerateObject()) if (p.Value.TryGetInt32(out var v)) props[p.Name] = v;
                    _charProps = props;
                    _ready = true;
                    foreach (var (label, key) in new[] { ("REQ_OP", "req_op"), ("DATA_TX", "data_tx"), ("OP_STS", "op_sts"), ("BTN_STS", "btn_sts"), ("IMD_LED", "imd_led"), ("LED_BRT_SEQ", "led_brt_seq"), ("LED_TIME", "led_time") })
                        Trace?.Invoke($"{label}: {(_charProps.TryGetValue(key, out var pv) ? PropsText(pv) : "missing")}");
                    Log?.Invoke($"connected to {DeviceName} (fw {FirmwareVersion ?? "?"})");
                    _connectTcs?.TrySetResult(true);
                    break;
                }
            case "connect_failed":
                Log?.Invoke(Str(m, "error") ?? "connection failed");
                _connectTcs?.TrySetResult(false);
                break;
            case "disconnected":
                if (_ready) { _ready = false; Disconnected?.Invoke(); }
                break;
            case "notify":
                {
                    string rawHex = Str(m, "hex") ?? "";
                    byte[] raw;
                    try { raw = Convert.FromHexString(rawHex); } catch { break; }
                    switch (Str(m, "char"))
                    {
                        case "data_tx": OnDataTx(raw); break;
                        case "op_sts": Trace?.Invoke($"rx OP_STS {rawHex}"); break;
                        case "btn_sts": OnButton(raw); break;
                    }
                    break;
                }
            case "write_done":
                {
                    if (m.TryGetProperty("id", out var idv) && idv.TryGetInt32(out int id) && TakePending(_writes, id, out var tcs))
                        tcs.TrySetResult((m.TryGetProperty("ok", out var okv) && okv.ValueKind == JsonValueKind.True, Str(m, "error")));
                    break;
                }
            case "read_done":
                {
                    if (m.TryGetProperty("id", out var idv) && idv.TryGetInt32(out int id) && TakePending(_reads, id, out var tcs))
                        tcs.TrySetResult((m.TryGetProperty("ok", out var okv) && okv.ValueKind == JsonValueKind.True, Str(m, "hex"), Str(m, "error")));
                    break;
                }
        }
    }

    private void OnHelperClosed()
    {
        bool wasReady = _ready;
        _ready = false;
        _scanTcs?.TrySetResult(null);
        _connectTcs?.TrySetResult(false);
        lock (_writes) foreach (var t in _writes.Values) t.TrySetResult((false, "Bluetooth helper closed"));
        lock (_reads) foreach (var t in _reads.Values) t.TrySetResult((false, null, "Bluetooth helper closed"));
        if (wasReady) Disconnected?.Invoke();
    }

    private static bool TakePending<T>(Dictionary<int, T> map, int id, out T value)
    {
        lock (map) return map.Remove(id, out value!);
    }

    private static string? Str(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>GATT property bitmask (CoreBluetooth raw values) → the property names the WinRT driver traces.</summary>
    private static string PropsText(int props)
    {
        var parts = new List<string>();
        if ((props & 0x01) != 0) parts.Add("Broadcast");
        if ((props & 0x02) != 0) parts.Add("Read");
        if ((props & 0x04) != 0) parts.Add("WriteWithoutResponse");
        if ((props & 0x08) != 0) parts.Add("Write");
        if ((props & 0x10) != 0) parts.Add("Notify");
        if ((props & 0x20) != 0) parts.Add("Indicate");
        if ((props & 0x40) != 0) parts.Add("AuthenticatedSignedWrites");
        if ((props & 0x80) != 0) parts.Add("ExtendedProperties");
        return parts.Count == 0 ? "None" : string.Join(", ", parts);
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b);

    private void OnDataTx(byte[] raw)
    {
        Trace?.Invoke($"rx DATA_TX {Hex(raw)}");
        BoardProtocol.Frame? frame = _reassembler.Feed(raw);
        if (_reassembler.NeedsContinue)
        {
            // pull the next fragment
            WriteAsync("op_sts", BoardProtocol.ContinueCommand.ToArray()).ContinueWith(t => Log?.Invoke($"continue failed: {t.Exception?.InnerException?.Message}"), TaskContinuationOptions.OnlyOnFaulted);
            return;
        }
        if (frame is { } f) _pending?.TrySetResult(f);
    }

    private void OnButton(byte[] b)
    {
        Trace?.Invoke($"rx BTN_STS {Hex(b)}");
        if (b.Length > 0 && Enum.IsDefined(typeof(BoardButton), (int)b[0]))
            ButtonPressed?.Invoke((BoardButton)b[0]);
    }

    /// <summary>Send a request on REQ_OP and await the matching reassembled response.</summary>
    private async Task<BoardProtocol.Frame> RequestAsync(byte[] request, TimeSpan? timeout = null)
    {
        await _reqLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _pending = new TaskCompletionSource<BoardProtocol.Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
            await WriteAsync("req_op", request).ConfigureAwait(false);
            var done = await Task.WhenAny(_pending.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(2)))
                                 .ConfigureAwait(false);
            if (done != _pending.Task) throw new TimeoutException($"no response to op 0x{request[0]:X2}");
            return _pending.Task.Result;
        }
        finally { _pending = null; _reqLock.Release(); }
    }

    // ---- high-level operations -------------------------------------------------

    /// <summary>Poll all slots once; emit card add/remove events, resolving ambiguous
    /// changes with an A5 full read.</summary>
    public async Task PollAsync()
    {
        var (total, tallest) = _tracker.Heights();
        var poll = await RequestAsync(BoardProtocol.BuildPoll(0x1F, AutoReadSize(total, tallest)));
        if (poll.Opcode != BoardProtocol.OpPoll) return;
        var summaries = BoardProtocol.ParsePoll(poll.Payload);

        var events = _tracker.Update(summaries, out var needFull);
        foreach (var ev in events) CardChanged?.Invoke(ev);

        foreach (var slot in needFull)
        {
            var read = await RequestAsync(BoardProtocol.BuildReadCtis(BoardProtocol.SlotMaskBit(slot)));
            if (read.Opcode != BoardProtocol.OpReadCtis) continue;
            var ctis = BoardProtocol.ParseCtis(read.Payload);
            foreach (var ev in _tracker.ApplyFullRead(slot, ctis)) CardChanged?.Invoke(ev);
            SlotResynced?.Invoke(new SlotContents(slot, ctis));
        }
    }

    /// <summary>Continuously poll until the token is cancelled.</summary>
    public async Task RunPollLoopAsync(TimeSpan interval, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { if (SuspendPolling?.Invoke() != true) await PollAsync(); }
            catch (Exception ex) { Log?.Invoke($"poll error: {ex.Message}"); }
            try { await Task.Delay(interval, token); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Read the 64-bit UIDs of the cards in a slot (A4).</summary>
    public async Task<ulong[]> ReadUidsAsync(Slot slot)
    {
        var f = await RequestAsync(BoardProtocol.BuildReadUids(BoardProtocol.SlotMaskBit(slot)));
        return f.Opcode == BoardProtocol.OpReadUids ? BoardProtocol.ParseUids(f.Payload) : Array.Empty<ulong>();
    }

    /// <summary>Request the ECDSA signature bytes for a card UID (A6). A 3-byte payload
    /// means the board reported failure (returns empty).</summary>
    public async Task<byte[]> ReadSignatureAsync(ulong uid, TimeSpan? timeout = null)
    {
        var f = await RequestAsync(BoardProtocol.BuildSignatureRequest(uid), timeout ?? TimeSpan.FromSeconds(4));
        return f.Payload.Length <= 3 ? Array.Empty<byte>() : f.Payload;
    }

    public Task SetLedsAsync(IReadOnlyList<LedColor> leds10) =>
        WriteAsync("imd_led", BoardProtocol.EncodeImmediateLeds(leds10));

    /// <summary>IMD_LED with 20 pre-encoded bytes (see <see cref="BoardLeds"/>).</summary>
    public Task SetLedsRawAsync(byte[] bytes20) => HasChar("imd_led") ? WriteAsync("imd_led", bytes20) : Task.CompletedTask;

    /// <summary>LED_BRT_SEQ with 20 pre-encoded bytes (5 slots × 8 nibbles).</summary>
    public Task SetBrightnessRawAsync(byte[] bytes20) => HasChar("led_brt_seq") ? WriteAsync("led_brt_seq", bytes20) : Task.CompletedTask;

    public Task SetBrightnessSequenceAsync(float[][] perSlot8) =>
        WriteAsync("led_brt_seq", BoardProtocol.EncodeBrightnessSeq(perSlot8));

    public Task SetLedStepTimeAsync(byte value = 0x14) =>
        HasChar("led_time") ? WriteAsync("led_time", BoardProtocol.LedTime(value)) : Task.CompletedTask;

    private bool HasChar(string name) => _ready && _charProps.ContainsKey(name);

    public async Task<int> ReadBatteryPercentAsync()
    {
        var helper = _helper;
        if (helper == null || !HasChar("battery")) return -1;
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<(bool ok, string? hex, string? error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_reads) _reads[id] = tcs;
        try
        {
            helper.Send(new { cmd = "read", id, @char = "battery" });
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            if (done != tcs.Task || !tcs.Task.Result.ok) return -1;
            if (string.IsNullOrEmpty(tcs.Task.Result.hex)) return -1;
            byte[] bytes; try { bytes = Convert.FromHexString(tcs.Task.Result.hex!); } catch { return -1; }
            if (bytes.Length == 0) return -1;
            int pct = bytes[0];
            BatteryLevelChanged?.Invoke(pct);
            return pct;
        }
        finally { lock (_reads) _reads.Remove(id); }
    }

    // ---- buffer helpers --------------------------------------------------------

    private static string CharUuidPrefix(string name) => name switch
    {
        "req_op" => BoardUuids.ReqOp.ToString()[..8],
        "data_tx" => BoardUuids.DataTx.ToString()[..8],
        "op_sts" => BoardUuids.OpSts.ToString()[..8],
        "btn_sts" => BoardUuids.BtnSts.ToString()[..8],
        "imd_led" => BoardUuids.ImdLed.ToString()[..8],
        "led_brt_seq" => BoardUuids.LedBrtSeq.ToString()[..8],
        "led_time" => BoardUuids.LedTime.ToString()[..8],
        _ => name,
    };

    private async Task WriteAsync(string name, byte[] data)
    {
        var helper = _helper ?? throw new IOException($"write {CharUuidPrefix(name)}: not connected");
        if (!_ready) throw new IOException($"write {CharUuidPrefix(name)}: not connected");
        string hex = Convert.ToHexString(data);
        Trace?.Invoke($"tx {CharUuidPrefix(name)} {hex}");
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<(bool ok, string? error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_writes) _writes[id] = tcs;
        try
        {
            helper.Send(new { cmd = "write", id, @char = name, hex });
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            if (done != tcs.Task) throw new IOException($"write {CharUuidPrefix(name)}: timed out");
            var (ok, error) = tcs.Task.Result;
            if (!ok) throw new IOException($"write {CharUuidPrefix(name)}: {error ?? "failed"}");
        }
        finally { lock (_writes) _writes.Remove(id); }
    }

    // ---- diagnostics: list every BLE advertiser for a while (TestConsole --scan) --------

    /// <summary>Scan all advertisers for <paramref name="duration"/> and pass a line per advertiser to
    /// <paramref name="log"/>. Returns how many advertisers were heard.</summary>
    public static async Task<int> ScanAllAsync(TimeSpan duration, Action<string> log, CancellationToken ct = default)
    {
        await using var helper = await HelperConnection.StartAsync(TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new HashSet<string>();
        helper.Message += m =>
        {
            string ev = Str(m, "event") ?? "";
            if (ev == "advertiser")
            {
                string id = Str(m, "id") ?? "";
                string name = Str(m, "name") ?? "";
                bool svc = m.TryGetProperty("service", out var sv) && sv.ValueKind == JsonValueKind.True;
                bool board = m.TryGetProperty("board", out var bv) && bv.ValueKind == JsonValueKind.True;
                int rssi = m.TryGetProperty("rssi", out var rv) ? rv.GetInt32() : 0;
                lock (seen)
                {
                    if (!seen.Add(id)) return;
                    log($"{(board ? "BOARD " : "      ")}{id}  rssi {rssi,4}  '{name}'{(svc ? "  [card service]" : "")}");
                }
            }
            else if (ev == "scan_end")
                done.TrySetResult(m.TryGetProperty("count", out var cv) ? cv.GetInt32() : 0);
            else if (ev == "scan_failed")
            {
                log("scan: " + (Str(m, "error") ?? "failed"));
                done.TrySetResult(0);
            }
        };
        helper.Closed += () => done.TrySetResult(-1);
        helper.Send(new { cmd = "scan_all", timeout = duration.TotalSeconds });
        using var reg = ct.Register(() => done.TrySetResult(-1));
        int count = await done.Task.ConfigureAwait(false);
        try { helper.Send(new { cmd = "quit" }); } catch { }
        return count;
    }

    private async Task CloseHelperAsync()
    {
        var helper = _helper;
        _helper = null;
        _ready = false;
        if (helper == null) return;
        helper.Message -= OnHelperMessage;
        helper.Closed -= OnHelperClosed;
        try { helper.Send(new { cmd = "quit" }); } catch { }
        await helper.DisposeAsync().ConfigureAwait(false);
        OnHelperClosed();
    }

    public async ValueTask DisposeAsync()
    {
        try { await CloseHelperAsync().ConfigureAwait(false); }
        catch { /* ignore */ }
        await Task.CompletedTask;
    }

    // =====================================================================================
    // Helper process plumbing: a Unix domain socket + the ble-helper.app bundle.
    // =====================================================================================

    private sealed class HelperConnection : IAsyncDisposable
    {
        private readonly Socket _socket;
        private readonly StreamWriter _out;
        private readonly Task _readLoop;
        private volatile bool _closed;
        private int _disposed;

        public event Action<JsonElement>? Message;
        public event Action? Closed;
        public bool IsOpen => !_closed;

        private HelperConnection(Socket socket)
        {
            _socket = socket;
            _out = new StreamWriter(new NetworkStream(socket, ownsSocket: false), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _readLoop = Task.Run(ReadLoop);
        }

        /// <summary>Listen on a private Unix socket, launch ble-helper.app (through LaunchServices, so macOS
        /// attributes Bluetooth permission to the helper's own Info.plist), and wait for it to connect back.</summary>
        public static async Task<HelperConnection> StartAsync(TimeSpan acceptTimeout, CancellationToken ct = default)
        {
            string helper = FindHelper();
            // Keep the socket path short: sockaddr_un.sun_path is 104 bytes on macOS.
            string sockPath = $"/tmp/om-ble-{Environment.ProcessId}-{Random.Shared.Next(0x100000, 0xFFFFFF):X}.sock";
            try { File.Delete(sockPath); } catch { }
            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            Socket accepted;
            try
            {
                listener.Bind(new UnixDomainSocketEndPoint(sockPath));
                listener.Listen(1);
                Launch(helper, sockPath);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(acceptTimeout);
                accepted = await listener.AcceptAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("the Bluetooth helper didn't start (macOS may have blocked it)");
            }
            finally
            {
                try { listener.Close(); } catch { }
                try { File.Delete(sockPath); } catch { }
            }
            return new HelperConnection(accepted);
        }

        private static void Launch(string helper, string sockPath)
        {
            ProcessStartInfo psi;
            if (Directory.Exists(helper) && helper.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                // An .app bundle: open(1) goes through LaunchServices, giving the helper its own TCC identity.
                psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                psi.ArgumentList.Add("-n");        // new instance
                psi.ArgumentList.Add("-g");        // don't bring to the foreground
                psi.ArgumentList.Add(helper);
                psi.ArgumentList.Add("--args");
                psi.ArgumentList.Add(sockPath);
            }
            else
            {
                // A plain executable (OPENMIX_BLE_HELPER override for development).
                psi = new ProcessStartInfo(helper) { UseShellExecute = false };
                psi.ArgumentList.Add(sockPath);
            }
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("couldn't launch ble-helper");
        }

        private static string FindHelper()
        {
            var env = Environment.GetEnvironmentVariable("OPENMIX_BLE_HELPER");
            if (!string.IsNullOrEmpty(env) && (Directory.Exists(env) || File.Exists(env))) return env;
            foreach (var cand in new[]
            {
                Path.Combine(AppContext.BaseDirectory, "ble-helper.app"),
                Path.Combine(AppContext.BaseDirectory, "tools", "ble-helper.app"),
            })
                if (Directory.Exists(cand)) return cand;
            throw new FileNotFoundException("ble-helper.app wasn't found next to OpenMix (build it with Mac/ble-helper.swift)");
        }

        public void Send(object payload)
        {
            if (_closed) throw new IOException("Bluetooth helper connection is closed");
            string json = JsonSerializer.Serialize(payload);
            lock (_out)
            {
                _out.Write(json);
                _out.Write('\n');
                _out.Flush();
            }
        }

        private async Task ReadLoop()
        {
            try
            {
                using var reader = new StreamReader(new NetworkStream(_socket, ownsSocket: false), new UTF8Encoding(false));
                while (true)
                {
                    string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    JsonElement root;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        root = doc.RootElement.Clone();
                    }
                    catch { continue; }
                    try { Message?.Invoke(root); } catch { }
                }
            }
            catch { /* socket closed */ }
            finally
            {
                _closed = true;
                try { Closed?.Invoke(); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _closed = true;
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _socket.Close(); } catch { }
            try { await Task.WhenAny(_readLoop, Task.Delay(500)).ConfigureAwait(false); } catch { }
            try { _out.Dispose(); } catch { }
        }
    }
}
