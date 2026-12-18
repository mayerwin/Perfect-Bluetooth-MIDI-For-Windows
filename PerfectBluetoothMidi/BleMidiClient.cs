using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace PerfectBluetoothMidi;

/// <summary>
/// Discovers BLE MIDI devices by scanning for the MIDI service UUID, connects
/// to a chosen one, and exposes two things:
///   1. An event fired when the device sends MIDI (already decoded to
///      self-contained MIDI messages by <see cref="BleMidiParser"/>).
///   2. A <see cref="SendMidiAsync"/> method to send MIDI to the device.
///
/// Thread-safety:
///   - ConnectAsync / DisconnectAsync / Dispose run on the UI thread (awaited).
///   - ValueChanged (RX) and ConnectionStatusChanged fire on WinRT thread-pool
///     threads. All mutations of shared state happen inside a try/catch and
///     under the intent that only one connect/disconnect is in flight at a
///     time — the UI enforces that by disabling the Connect button while
///     awaiting.
///   - BLE writes (TX) are serialized through <see cref="_sendLock"/> so that
///     SysEx chunks for one message never interleave with chunks for another.
///
/// Connect flow (the order matters — see comments inline):
///   1. Acquire BluetoothLEDevice by address.
///   2. Open a GattSession with MaintainConnection=true — this is what forces
///      Windows to actually bring up the BLE link. Without this, service
///      queries routinely return <c>Unreachable</c>.
///   3. Query the MIDI service with retries.
///   4. Make sure the device is paired/bonded. Some devices (notably the
///      Roland FP-series) refuse to let clients enable notifications on the
///      MIDI characteristic until the link is encrypted — they surface this
///      as ATT error 0x0F (InsufficientEncryption, HRESULT 0x8065000F).
///      Pairing with <see cref="DevicePairingProtectionLevel.Encryption"/>
///      promotes the link.
///   5. Enable notifications (CCCD write), also with retries. If the first
///      try fails with InsufficientEncryption, we fall back to explicitly
///      pairing and retrying — handles the case where the bond existed but
///      got invalidated between sessions.
/// </summary>
internal sealed class BleMidiClient : IDisposable
{
    // BLE MIDI service and characteristic UUIDs (Apple 2015 spec).
    public static readonly Guid ServiceUuid        = new("03B80E5A-EDE8-4B33-A751-6CE34EC4C700");
    public static readonly Guid CharacteristicUuid = new("7772E5DB-3868-4112-A1A9-F2669D106BF3");

    // ATT error code returned when the device requires an encrypted link
    // before allowing the read/write. Encoded in the low byte of the HRESULT.
    private const int E_BLUETOOTH_ATT_INSUFFICIENT_ENCRYPTION = unchecked((int)0x8065000F);
    private const int E_BLUETOOTH_ATT_INSUFFICIENT_AUTHENTICATION = unchecked((int)0x80650005);
    private const int E_BLUETOOTH_ATT_INSUFFICIENT_AUTHORIZATION  = unchecked((int)0x80650008);

    // HRESULTs that mean "the WinRT object you're holding is dead", not "the
    // operation failed". Seen when a pairing negotiation bounced the ACL link
    // underneath handles we resolved before pairing (observed: Yamaha WU-BT10
    // dongle on a Casio PX-S1100) — the GattCharacteristic/GattDeviceService
    // is still a live managed reference but its backing object is gone.
    private const int RO_E_CLOSED         = unchecked((int)0x80000013);
    private const int RPC_E_DISCONNECTED  = unchecked((int)0x80010108);

    public event Action<byte[]>? MidiReceived;
    public event Action<string>? Log;
    public event Action<bool>?   ConnectionChanged;

    /// <summary>
    /// Optional host-supplied hint: given a device address, returns true if the
    /// device is known to reject the targeted by-UUID GATT service query, so the
    /// connect path should skip straight to full enumeration. Null (default) =
    /// always try the fast by-UUID query first. MainWindow wires this to the
    /// persisted per-device <c>PreferFullServiceDiscovery</c> flag; the CLI
    /// leaves it null. Pure performance hint — correctness never depends on it.
    /// </summary>
    public Func<ulong, bool>? ShouldPreferFullServiceDiscovery;

    /// <summary>
    /// Raised the first time a connect discovers (via the full-enumeration
    /// fallback) that a device only answers full discovery, not the by-UUID
    /// query. The host can persist this so later connects skip the doomed
    /// by-UUID attempts. Fires on a WinRT thread-pool thread mid-connect —
    /// handlers must be quick and thread-safe.
    /// </summary>
    public event Action<ulong>? FullServiceDiscoveryNeeded;

    /// <summary>
    /// Optional host-supplied hint: given a device address, returns true if
    /// proactive pairing (step 4a of the connect) is known to fail for this
    /// device while the device works fine unbonded, so it should be skipped.
    /// Null (default) = always attempt it. Reason: on a device that refuses
    /// bonding (Korg Fisa Suprema, issue #8) the failed PairAsync costs ~25 s
    /// and bounces the link on EVERY connect. The lazy pair-on-error path in
    /// <see cref="EnableNotificationsAsync"/> still runs if the device turns
    /// out to need an encrypted link after all.
    /// </summary>
    public Func<ulong, bool>? ShouldSkipProactivePairing;

    /// <summary>
    /// Raised after a successful connect with the outcome of proactive
    /// pairing: true = the device ended up bonded, false = pairing failed but
    /// the device connected unbonded anyway. Not raised when pairing was
    /// skipped or not needed (already bonded). The host uses it to maintain
    /// the <see cref="ShouldSkipProactivePairing"/> hint. Fires on a WinRT
    /// thread-pool thread mid-connect — handlers must be quick and thread-safe.
    /// </summary>
    public event Action<ulong, bool>? ProactivePairingOutcome;

    private BluetoothLEDevice?  _device;
    private GattDeviceService?  _service;
    private GattCharacteristic? _characteristic;
    private GattSession?        _session;
    private readonly BleMidiParser _parser = new();
    // _parser isn't internally thread-safe; OnValueChanged (WinRT pool) and
    // DisconnectAsync.Reset (UI thread) can race. Guard both with this lock.
    private readonly object _parserLock = new();
    private int _maxWriteSize = 20; // Safe default (ATT MTU 23 − 3-byte header).

    // Serializes all BLE writes. One message, one semaphore acquisition — guarantees
    // that multi-packet SysEx sequences arrive at the device contiguously.
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private int _isConnected; // 0/1, accessed with Volatile.
    public bool IsConnected => Volatile.Read(ref _isConnected) != 0;

    private ulong _currentAddress;
    /// <summary>BLE MAC of the currently-connected device (0 when none).</summary>
    public ulong CurrentAddress => Volatile.Read(ref _currentAddress);

    /// <summary>
    /// The connected device's own name, or null. Used when the advertisement
    /// we found it by carried no name (some devices, e.g. the iRig BlueBoard,
    /// only put it in the scan response). Read-only; never throws.
    /// </summary>
    public string? ConnectedDeviceName
    {
        get
        {
            try { var n = _device?.Name; return string.IsNullOrWhiteSpace(n) ? null : n; }
            catch { return null; }
        }
    }

    // Set per-connect by ConnectAsync. False for devices discovered as already
    // paired, where removing the bond would lose the device entirely.
    private bool _removeStaleBond = true;

    private int _transmitChannel; // 0 = pass-through; 1..16 = rewrite channel nibble to this
    /// <summary>
    /// If 1..16, all channel-scoped outgoing messages (NoteOn/Off, CC, PC, PitchBend,
    /// Poly/ChannelPressure) have their channel nibble rewritten to this channel
    /// before being sent. SysEx and system real-time messages are unaffected.
    /// This lives here (not in Bridge) so that on-screen keyboard output is
    /// rewritten too — the keyboard hands raw ch1 bytes straight to SendMidiAsync.
    /// 0 = pass-through (default). Set per-device from MainWindow / CLI.
    /// </summary>
    public int TransmitChannel
    {
        get => Volatile.Read(ref _transmitChannel);
        set
        {
            if (value < 0 || value > 16)
                throw new ArgumentOutOfRangeException(nameof(value), "TransmitChannel must be 0..16 (0 = passthrough).");
            Volatile.Write(ref _transmitChannel, value);
        }
    }

    /// <summary>
    /// Scan for advertising BLE MIDI devices. Callback fires once per unique
    /// device address with its advertised name (or "(unnamed)") and address.
    /// Caller is responsible for calling Stop() on the returned watcher.
    /// </summary>
    public BluetoothLEAdvertisementWatcher StartScan(Action<ulong, string> onFound)
    {
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active
        };
        // Filter: only devices advertising the MIDI service UUID.
        watcher.AdvertisementFilter.Advertisement.ServiceUuids.Add(ServiceUuid);

        var seen = new HashSet<ulong>();
        var seenLock = new object();
        watcher.Received += (s, e) =>
        {
            try
            {
                lock (seenLock) { if (!seen.Add(e.BluetoothAddress)) return; }
                string name = string.IsNullOrEmpty(e.Advertisement.LocalName)
                    ? "(unnamed)"
                    : e.Advertisement.LocalName;
                onFound(e.BluetoothAddress, name);
                if (Diag.Verbose)
                    Log?.Invoke($"ADV rx addr={FormatAddress(e.BluetoothAddress)} rssi={e.RawSignalStrengthInDBm}dBm name='{name}'");
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Advertisement handler error: {ex.Message}");
            }
        };
        watcher.Stopped += (s, e) =>
        {
            Log?.Invoke($"Scan stopped: {e.Error}");
        };
        watcher.Start();
        Log?.Invoke("Scanning for BLE MIDI devices…");
        return watcher;
    }

    /// <summary>
    /// Find BLE-MIDI devices that are bonded to Windows AND currently
    /// connected, but not advertising.
    ///
    /// Both halves of that matter. "Bonded" alone is not enough: a Windows
    /// pairing record outlives the device indefinitely, so filtering on it
    /// alone lists hardware that is switched off or in another building. The
    /// presence check inside the loop is what keeps this honest.
    ///
    /// Why this exists alongside <see cref="StartScan"/>: the advertisement
    /// watcher only ever sees devices that are actively broadcasting. Plenty of
    /// BLE-MIDI peripherals — pedal-style controllers especially (M-Vave /
    /// Cuvave Chocolate Plus reported in issue #3) — stop advertising the
    /// moment they are bonded and auto-connected to a host. Those devices are
    /// invisible to a scan no matter how long it runs, which is why they show
    /// up in apps that enumerate bonded devices (MIDIberry, BLE-MIDI Connect)
    /// but never showed up here. The FP-90X hid this gap for a long time
    /// because it advertises continuously whenever its Bluetooth screen is open.
    ///
    /// Uses <see cref="BluetoothCacheMode.Cached"/> throughout: we are reading
    /// Windows' stored GATT database for an already-bonded device, so this
    /// needs no radio traffic, cannot disturb an existing connection, and
    /// returns fast. A device that is bonded but has never had its services
    /// enumerated may be missed; that is an acceptable trade for not poking
    /// every paired device on the machine on every scan.
    ///
    /// Best-effort throughout — a failure here must never break the normal
    /// advertisement scan, which stays the primary discovery path.
    /// </summary>
    public async Task FindPairedDevicesAsync(Action<ulong, string> onFound)
    {
        List<DeviceInformation> paired;
        try
        {
            string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            var found = await DeviceInformation.FindAllAsync(selector);
            paired = found.ToList();
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Paired-device lookup failed ({FormatException(ex)}); advertisement scan continues.");
            return;
        }

        if (Diag.Verbose)
            Log?.Invoke($"Paired-device lookup: {paired.Count} bonded BLE device(s) to check for a MIDI service.");

        foreach (var info in paired)
        {
            BluetoothLEDevice? dev = null;
            try
            {
                dev = await BluetoothLEDevice.FromIdAsync(info.Id);
                if (dev is null) continue;

                // PRESENCE CHECK — do not remove.
                //
                // A Windows pairing record outlives the device by design: it
                // survives the device being switched off, taken to another
                // room, or left in another building, and FromIdAsync happily
                // returns an object for one that is nowhere near. The cached
                // GATT database persists with it, so the MIDI-service check
                // below passes for absent devices too. Without this gate the
                // scan lists every BLE MIDI device the machine has EVER been
                // paired with, and Connect on one of those grinds through the
                // full 20-attempt retry loop before failing.
                //
                // ConnectionStatus is the discriminator that matters, and it
                // is exactly right for the case this whole method exists to
                // solve: a device that is bonded and auto-connected to Windows
                // is Connected while being silent on the air, which is why the
                // advertisement watcher misses it. A device that is merely
                // remembered reads Disconnected.
                //
                // Deliberate gap: a device that is present, bonded, NOT
                // connected and NOT advertising is not detectable here. That
                // state is rare — a present-but-unconnected device normally
                // advertises, which is how Windows reconnects it, so the
                // watcher picks it up instead.
                if (dev.ConnectionStatus != BluetoothConnectionStatus.Connected)
                {
                    if (Diag.Verbose)
                        Log?.Invoke($"Paired device '{info.Name}' is not currently connected — " +
                                    "skipping (a pairing record alone doesn't mean the device is here).");
                    continue;
                }

                if (!await HasCachedMidiServiceAsync(dev).ConfigureAwait(false)) continue;

                string name = string.IsNullOrWhiteSpace(dev.Name) ? "(unnamed)" : dev.Name;
                Log?.Invoke($"Paired BLE MIDI device, connected but not advertising: '{name}' {FormatAddress(dev.BluetoothAddress)}.");
                onFound(dev.BluetoothAddress, name);
            }
            catch (Exception ex)
            {
                if (Diag.Verbose)
                    Log?.Invoke($"Paired-device check skipped for '{info.Name}': {FormatException(ex)}.");
            }
            finally
            {
                try { dev?.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// Does this bonded device expose the BLE-MIDI service according to
    /// Windows' cached GATT database? Tries the targeted by-UUID lookup first,
    /// then a full cached enumeration — the same two-step used on the connect
    /// path, because some peripherals (Roland Go:Keys 5) reject by-UUID queries
    /// outright. Never connects.
    /// </summary>
    private static async Task<bool> HasCachedMidiServiceAsync(BluetoothLEDevice dev)
    {
        try
        {
            var byUuid = await dev.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Cached);
            if (byUuid.Status == GattCommunicationStatus.Success && byUuid.Services.Count > 0)
            {
                foreach (var s in byUuid.Services) { try { s.Dispose(); } catch { } }
                return true;
            }
        }
        catch { /* fall through to full enumeration */ }

        try
        {
            var all = await dev.GetGattServicesAsync(BluetoothCacheMode.Cached);
            if (all.Status != GattCommunicationStatus.Success) return false;
            bool hit = false;
            foreach (var s in all.Services)
            {
                if (s.Uuid == ServiceUuid) hit = true;
                try { s.Dispose(); } catch { }
            }
            return hit;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Connect, retrying up to <paramref name="maxAttempts"/> times (500 ms
    /// between attempts) because a single unbond-then-connect round trip
    /// sometimes races with the Windows BLE stack settling. Each attempt
    /// starts from scratch — the failed-connect path inside
    /// <see cref="TryConnectOnceAsync"/> calls <see cref="DisconnectAsync"/>
    /// + <see cref="TryRemoveStaleBondAsync"/> again.
    /// </summary>
    /// <summary>
    /// <paramref name="removeStaleBond"/> should be false for a device that was
    /// discovered through <see cref="FindPairedDevicesAsync"/> rather than by
    /// advertisement. Such a device is only visible to us BECAUSE it is bonded:
    /// wiping the bond would sever the link and, since it does not advertise,
    /// we would have no way to find it again. The user would have to re-pair by
    /// hand in Windows Settings. For advertising devices the wipe stays on, as
    /// it fixes a real class of stale-bond failures (see
    /// <see cref="TryRemoveStaleBondAsync"/>).
    /// </summary>
    public async Task<bool> ConnectAsync(ulong bluetoothAddress, int maxAttempts = 20, int retryDelayMs = 500,
                                         bool removeStaleBond = true)
    {
        // A connect supersedes any resume-after-link-loss still in flight.
        Interlocked.Increment(ref _connectGeneration);
        StopLostLinkWatcher();
        _removeStaleBond = removeStaleBond;
        _retryIsPointless = false;
        if (!removeStaleBond)
            Log?.Invoke("Keeping the existing Windows pairing for this device (it was found as a paired device, not by advertisement).");

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (attempt > 1)
                Log?.Invoke($"Connect retry {attempt}/{maxAttempts}…");

            bool ok = await TryConnectOnceAsync(bluetoothAddress).ConfigureAwait(false);
            if (ok) return true;
            if (_retryIsPointless)
            {
                Log?.Invoke("Stopped retrying: the device refused the pairing, so another attempt would only ask again. " +
                            "If it is a phone or tablet: in its Bluetooth settings, forget this PC; then click Connect again " +
                            "and accept the pairing request on the device, checking that its code matches the one shown here.");
                return false;
            }

            if (attempt < maxAttempts)
                await Task.Delay(retryDelayMs).ConfigureAwait(false);
        }
        Log?.Invoke($"Connect failed after {maxAttempts} attempts. Try power-cycling the device and clicking Connect again.");
        return false;
    }

    private async Task<bool> TryConnectOnceAsync(ulong bluetoothAddress)
    {
        // Always start from a clean slate — safe even if caller forgot.
        await DisconnectAsync().ConfigureAwait(false);

        // Remove any prior Windows bond before connecting. If the device was
        // paired in an earlier session and the bond is now inconsistent (common
        // if the device was meanwhile paired to another host, cycled, or got a
        // firmware update), a fresh connect against the stale bond silently
        // fails — WriteValueWithResultAsync returns Success while the device
        // ignores our writes, CCCD enablement may fail with InsufficientEncryption,
        // or notifications never fire. Unconditionally wiping + re-pairing costs
        // ~300-500 ms and saves the user from a confusing class of bugs.
        // First connect (no prior bond) takes the no-op branch below.
        if (_removeStaleBond)
            await TryRemoveStaleBondAsync(bluetoothAddress).ConfigureAwait(false);

        try
        {
            Log?.Invoke($"Connecting to {FormatAddress(bluetoothAddress)}…");
            _device = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress);
            if (_device is null)
            {
                Log?.Invoke("Device not found (radio off, out of range, or Windows denied access).");
                return false;
            }

            // Step 2: open a GATT session *before* touching services. This is
            // what actually convinces Windows to bring the ACL link up; without
            // it the very first service query often returns Unreachable. It
            // also negotiates MTU early so our max write size is known by the
            // time we start sending.
            if (!await OpenGattSessionAsync().ConfigureAwait(false))
            {
                await DisconnectAsync().ConfigureAwait(false);
                return false;
            }

            // Step 3: query the MIDI service, with retries. On a cold stack
            // this can still transiently return Unreachable even after the
            // session is up — 3 tries at 400 ms is enough in practice.
            if (!await EnsureMidiServiceAsync(bluetoothAddress).ConfigureAwait(false))
            {
                await DisconnectAsync().ConfigureAwait(false);
                return false;
            }

            // Windows sometimes demands explicit access per-session.
            var access = await _service!.RequestAccessAsync();
            if (access != DeviceAccessStatus.Allowed)
            {
                Log?.Invoke($"Windows denied access to MIDI service: {access}.");
                await DisconnectAsync().ConfigureAwait(false);
                return false;
            }

            // Get the single MIDI I/O characteristic.
            var chResult = await _service.GetCharacteristicsForUuidAsync(CharacteristicUuid, BluetoothCacheMode.Uncached);
            if (chResult.Status != GattCommunicationStatus.Success || chResult.Characteristics.Count == 0)
            {
                Log?.Invoke($"MIDI I/O characteristic not found (status={chResult.Status}).");
                await DisconnectAsync().ConfigureAwait(false);
                return false;
            }
            _characteristic = chResult.Characteristics[0];

            // Diagnostic dump: list every GATT service and characteristic the
            // device exposes. If the FP-90X has a proprietary Roland service
            // alongside the standard BLE-MIDI one, this is where we'll see it.
            await LogAllGattServicesAsync().ConfigureAwait(false);

            // Step 4a: proactively pair (bond) with the device.
            //
            // Why BEFORE doing anything MIDI-ish: several popular BLE MIDI
            // devices — Roland FP-90X observed first-hand — silently drop
            // MIDI IN data from an unencrypted/unbonded link. The GATT write
            // returns Success at the ATT layer so the host thinks it
            // delivered, but the device's MIDI engine never processes the
            // bytes. Unlike a normal spec-violation, this is invisible (no
            // InsufficientEncryption error), so lazy pair-on-error doesn't
            // fire. The fix is to make the link bonded before we send the
            // first note — which is exactly what Roland's own iPad app does
            // internally via Core Bluetooth.
            //
            // For spec-compliant devices that don't require bonding, Just
            // Works pairing still completes in the background without UI,
            // so this costs ~100-500 ms on first connect and nothing on
            // subsequent connects (Windows caches the bond).
            bool skipPairing = false;
            if (!_device!.DeviceInformation.Pairing.IsPaired)
            {
                try { skipPairing = ShouldSkipProactivePairing?.Invoke(bluetoothAddress) == true; }
                catch { skipPairing = false; }
            }
            bool? proactivePaired = null;   // null = not attempted (already bonded, or skipped)
            if (skipPairing)
            {
                Log?.Invoke("Skipping proactive pairing: this device has repeatedly refused to pair " +
                            "but worked without it. It will still be paired if it asks for encryption.");
            }
            else if (!_device.DeviceInformation.Pairing.IsPaired)
            {
                proactivePaired = await PairIfNeededAsync(bluetoothAddress, force: false).ConfigureAwait(false);
                if (proactivePaired == false)
                {
                    // Not fatal: some devices work fine unbonded. Keep going;
                    // EnableNotificationsAsync still has a lazy-pair fallback
                    // if the CCCD write actually does return an auth error.
                    Log?.Invoke("Proactive pairing did not succeed — continuing without bond. " +
                                "If MIDI IN is silently ignored by the device, that's why.");
                }
            }

            // Step 4b+5: enable notifications, pairing lazily if the device
            // demands an encrypted link. With the proactive step above this
            // is usually a single successful write; the retry/pair-on-error
            // path stays as belt-and-braces.
            if (!await EnableNotificationsAsync(bluetoothAddress).ConfigureAwait(false))
            {
                await DisconnectAsync().ConfigureAwait(false);
                return false;
            }
            _characteristic.ValueChanged += OnValueChanged;

            // Decide how to write to this characteristic. BLE-MIDI wants
            // WriteWithoutResponse for latency, but some devices only advertise
            // Write. Doing this once up front avoids runtime detection per-note.
            ResolveWriteOption();

            // Subscribe to link-status changes now, not earlier — otherwise
            // transient Connected/Disconnected flaps during GATT discovery
            // would briefly show the UI as "connected" when we aren't yet.
            _device!.ConnectionStatusChanged += OnConnectionStatusChanged;

            Volatile.Write(ref _isConnected, 1);
            Volatile.Write(ref _currentAddress, bluetoothAddress);
            ConnectionChanged?.Invoke(true);
            Log?.Invoke($"Connected. Max BLE write size = {_maxWriteSize} bytes.");

            // Report whether the bond held, judged on the FINAL state: the
            // lazy pair-on-error path may have bonded after all, which must
            // count as success so the skip hint is never learned for a device
            // that actually needs encryption.
            if (proactivePaired is not null)
            {
                bool bonded = _device?.DeviceInformation.Pairing.IsPaired == true;
                try { ProactivePairingOutcome?.Invoke(bluetoothAddress, bonded); } catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Connect failed: {FormatException(ex)}");
            await DisconnectAsync().ConfigureAwait(false);
            return false;
        }
    }

    // ------------------------------------------------------------- sub-steps

    /// <summary>Opens GattSession with MaintainConnection=true, computes MTU.</summary>
    private async Task<bool> OpenGattSessionAsync()
    {
        try
        {
            _session = await GattSession.FromDeviceIdAsync(_device!.BluetoothDeviceId);
            _session.MaintainConnection = true;
            _maxWriteSize = Math.Max(20, (int)_session.MaxPduSize - 3);
            if (Diag.Verbose)
                Log?.Invoke($"GATT session MaxPduSize={_session.MaxPduSize} → maxWrite={_maxWriteSize}");
            // Give Windows a moment to complete the LL connection + MTU
            // exchange that MaintainConnection kicked off. Empirically 100 ms
            // is enough for the FP-90X; the retry loop below handles anything
            // slower.
            await Task.Delay(100).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Could not open GATT session: {FormatException(ex)}.");
            return false;
        }
    }

    /// <summary>Resolves the MIDI service with retries to ride out the cold-stack Unreachable window.</summary>
    private async Task<bool> EnsureMidiServiceAsync(ulong bluetoothAddress)
    {
        // Performance hint: if the host tells us this device is known to reject
        // the targeted by-UUID query (observed on the Roland Go:Keys 5), skip the
        // 3 doomed attempts and go straight to the full-enumeration path that
        // works for it. Pure optimisation — correctness never depends on it, so a
        // throwing/incorrect hint provider must not break the connect.
        bool preferFull = false;
        try { preferFull = ShouldPreferFullServiceDiscovery?.Invoke(bluetoothAddress) == true; }
        catch { preferFull = false; }

        if (preferFull)
        {
            Log?.Invoke("Skipping the targeted by-UUID service query (this device previously needed full enumeration).");
        }
        else
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                GattDeviceServicesResult? svcResult = null;
                try
                {
                    svcResult = await _device!.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached);
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"Service query attempt {attempt}/3 threw {FormatException(ex)}.");
                }
                if (svcResult is { Status: GattCommunicationStatus.Success, Services.Count: > 0 })
                {
                    _service = svcResult.Services[0];
                    return true;
                }
                if (svcResult is not null)
                    Log?.Invoke($"Service query attempt {attempt}/3: status={svcResult.Status}, found={svcResult.Services.Count}.");
                if (attempt < 3) await Task.Delay(400).ConfigureAwait(false);
            }
        }

        // Failover (or the preferred path when the hint above is set): some
        // peripherals/stacks reject the ATT "find-by-type-value" request that
        // GetGattServicesForUuidAsync issues — observed on the Roland Go:Keys 5,
        // which throws ERROR_BAD_COMMAND (HRESULT 0x80070016) on every by-UUID
        // attempt — yet still answer a full primary-service discovery normally.
        // When reached via fallback this runs ONLY after the normal query has
        // exhausted its retries, so devices that already work (they resolve on
        // the first by-UUID attempt and return above) never reach it.
        if (await TryFindMidiServiceViaFullEnumerationAsync(bluetoothAddress, alreadyKnown: preferFull).ConfigureAwait(false))
            return true;

        Log?.Invoke(
            "MIDI service not found. Most common causes:" +
            "  (1) the device stopped advertising (on the FP-90X: press Function→Bluetooth and toggle Bluetooth On)," +
            "  (2) Windows thinks the device is still connected from a previous session — turn the device off/on, OR" +
            "  (3) Remove the device under Settings → Bluetooth & devices and retry. " +
            "  (4) On Roland Go:Keys and similar: put the keyboard in Bluetooth pairing mode (long-press Menu) just before connecting.");
        return false;
    }

    /// <summary>
    /// MIDI-service lookup via full primary-service discovery. Used as a failover
    /// after the targeted by-UUID query in <see cref="EnsureMidiServiceAsync"/>
    /// has failed every retry, OR directly (when <paramref name="alreadyKnown"/>
    /// is true) for a device the host has flagged as by-UUID-incompatible.
    /// Enumerates ALL primary services with a plain <c>GetGattServicesAsync</c>
    /// and scans for the BLE-MIDI service UUID by hand.
    ///
    /// Why this can succeed where the by-UUID call fails: the by-UUID variant
    /// issues an ATT "Read By Type Value" for the service UUID, which a handful
    /// of peripherals (observed: Roland Go:Keys 5) reject with ERROR_BAD_COMMAND
    /// (HRESULT 0x80070016). Full primary-service discovery uses "Read By Group
    /// Type" instead, which those same devices answer normally.
    ///
    /// The first time we learn a device needs this (<paramref name="alreadyKnown"/>
    /// is false and we succeed), raises <see cref="FullServiceDiscoveryNeeded"/>
    /// so the host can persist the hint and skip the by-UUID attempts next time.
    /// </summary>
    private async Task<bool> TryFindMidiServiceViaFullEnumerationAsync(ulong bluetoothAddress, bool alreadyKnown)
    {
        if (!alreadyKnown)
            Log?.Invoke("Targeted MIDI-service query failed; trying a full GATT service enumeration as a fallback…");

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            GattDeviceServicesResult? all = null;
            try
            {
                all = await _device!.GetGattServicesAsync(BluetoothCacheMode.Uncached);
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Full service-discovery attempt {attempt}/2 threw {FormatException(ex)}.");
            }

            if (all is { Status: GattCommunicationStatus.Success })
            {
                foreach (var svc in all.Services)
                {
                    if (svc.Uuid == ServiceUuid)
                    {
                        _service = svc;
                        Log?.Invoke(alreadyKnown
                            ? "MIDI service found via full GATT enumeration."
                            : "MIDI service found via full GATT enumeration fallback (this device rejected the targeted by-UUID query).");
                        if (!alreadyKnown)
                        {
                            // Let the host persist a per-device hint so the next
                            // connect skips straight here instead of burning the
                            // by-UUID retries. Best-effort; never break connect.
                            try { FullServiceDiscoveryNeeded?.Invoke(bluetoothAddress); } catch { }
                        }
                        return true;
                    }
                }
                Log?.Invoke($"Full service-discovery attempt {attempt}/2: device exposes " +
                            $"{all.Services.Count} service(s), none of them BLE-MIDI.");
            }
            else if (all is not null)
            {
                Log?.Invoke($"Full service-discovery attempt {attempt}/2: status={all.Status}.");
            }

            if (attempt < 2) await Task.Delay(400).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>
    /// Enable CCCD notifications. If the device rejects the write because the
    /// link isn't encrypted, transparently trigger pairing and retry.
    /// </summary>
    private async Task<bool> EnableNotificationsAsync(ulong bluetoothAddress)
    {
        bool paired = _device!.DeviceInformation.Pairing.IsPaired;
        bool triedPairing = false;
        bool triedStaleRebind = false;
        // Already paired with a code this session: don't escalate again.
        bool triedAuthenticated = NeedsAuthenticatedPairing(bluetoothAddress);
        bool escalated = false;
        int authRefusalsAfterPairing = 0;

        // Up to 4 passes: first unpaired attempt, (optional) pair, re-try,
        // then a final safety retry to ride out any transient failure.
        // Code-confirmed pairing (see EscalateToAuthenticatedPairingAsync)
        // gets two passes of its own on top.
        int lastAttempt = 4;
        for (int attempt = 1; attempt <= lastAttempt; attempt++)
        {
            if (_characteristic is null) return false;

            GattCommunicationStatus cccd;
            try
            {
                cccd = await _characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify);
                if (cccd == GattCommunicationStatus.Success)
                {
                    if (triedPairing) Log?.Invoke("Notifications enabled after pairing.");
                    return true;
                }
                Log?.Invoke($"Enable-notifications attempt {attempt}/{lastAttempt}: status={cccd}.");
            }
            catch (Exception ex) when (IsInsufficientSecurity(ex))
            {
                Log?.Invoke($"Enable-notifications attempt {attempt}/{lastAttempt}: {FormatException(ex)} (device wants an encrypted link).");
                if (!triedPairing)
                {
                    triedPairing = true;
                    if (!await PairIfNeededAsync(bluetoothAddress, force: true).ConfigureAwait(false))
                        return false;
                    // Re-resolve service + characteristic with the now-encrypted
                    // link. Without this the old characteristic handle still
                    // fails with the same error.
                    if (!await RebindCharacteristicAsync(bluetoothAddress).ConfigureAwait(false))
                        return false;
                    continue; // retry immediately on the fresh characteristic
                }
                if (ex.HResult == E_BLUETOOTH_ATT_INSUFFICIENT_AUTHENTICATION)
                {
                    // Bonded, yet still 0x05: the bond must be authenticated.
                    // Wait for a SECOND refusal, so a device that refuses once
                    // and then recovers on the plain retry keeps the old path.
                    if (!triedAuthenticated && ++authRefusalsAfterPairing >= 2)
                    {
                        triedAuthenticated = true;
                        escalated = true;
                        if (!await EscalateToAuthenticatedPairingAsync(bluetoothAddress).ConfigureAwait(false))
                            return false;
                        lastAttempt = attempt + 2;
                        continue; // retry immediately on the fresh characteristic
                    }
                    if (escalated)
                    {
                        // Even a code-confirmed bond is refused. Unpairing
                        // and re-pairing again cannot change that.
                        _retryIsPointless = true;
                    }
                }
            }
            catch (Exception ex) when (IsStaleHandle(ex) && !triedStaleRebind)
            {
                // The handle itself is dead rather than the write being
                // rejected. This happens when the proactive pairing in
                // TryConnectOnceAsync (step 4a) ran a real negotiation that
                // bounced the ACL link, invalidating the service +
                // characteristic we resolved *before* pairing. Reported on a
                // Yamaha WU-BT10 dongle driving a Casio PX-S1100 (issue #6):
                // every CCCD write threw and the connect retried forever,
                // because the rebind above only fires for security errors.
                //
                // Re-acquire once, then retry on the fresh characteristic.
                // Deliberately narrow — devices whose handles survive pairing
                // (FP-90X, Go:Keys 5) never throw here and keep the fast path.
                triedStaleRebind = true;
                Log?.Invoke($"Enable-notifications attempt {attempt}/{lastAttempt}: {FormatException(ex)} " +
                            "(GATT handles went stale — re-acquiring after pairing).");
                if (!await RebindCharacteristicAsync(bluetoothAddress).ConfigureAwait(false))
                    return false;
                continue; // retry immediately on the fresh characteristic
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Enable-notifications attempt {attempt}/{lastAttempt} threw {FormatException(ex)}.");
            }

            // On first attempt, if we're not paired yet, trigger pairing
            // preemptively before retrying — some devices return
            // AccessDenied/ProtocolError rather than a clean 0x8065000F.
            if (attempt == 1 && !paired && !triedPairing)
            {
                triedPairing = true;
                if (!await PairIfNeededAsync(bluetoothAddress, force: false).ConfigureAwait(false))
                    return false;
                if (_device!.DeviceInformation.Pairing.IsPaired)
                {
                    if (!await RebindCharacteristicAsync(bluetoothAddress).ConfigureAwait(false))
                        return false;
                }
            }

            if (attempt < lastAttempt) await Task.Delay(300).ConfigureAwait(false);
        }

        Log?.Invoke(
            "Could not enable notifications after pairing. Try: (1) turn the device off/on, " +
            "(2) remove it in Windows Settings → Bluetooth & devices → '…' → Remove device, then reconnect, " +
            "(3) make sure no other computer/phone is currently connected to the piano.");
        return false;
    }

    /// <summary>
    /// Pair (bond) the device if it isn't already, using Just-Works +
    /// encryption. Returns true if the device is paired after this call.
    /// <paramref name="force"/> is set to true when the caller has seen an
    /// InsufficientEncryption error despite IsPaired being true — in that
    /// case the caller still wants us to drive the re-acquire path (the
    /// actual relinking is done in <see cref="RebindCharacteristicAsync"/>).
    /// </summary>
    private async Task<bool> PairIfNeededAsync(ulong bluetoothAddress, bool force)
    {
        if (_device is null) return false;
        bool authenticated = NeedsAuthenticatedPairing(bluetoothAddress);
        var pairing = _device.DeviceInformation.Pairing;
        if (pairing.IsPaired && !force) return true;

        if (pairing.IsPaired && force)
        {
            // Already paired but Windows still rejects the write — try to
            // refresh the bond. We can't "re-pair" from Custom, but we can
            // nudge Windows to re-establish the encrypted link by disposing
            // and re-acquiring the device (done by the caller).
            Log?.Invoke("Device reports paired, but the link isn't encrypted. Re-establishing…");
            return true;
        }

        Log?.Invoke(authenticated
            ? "Device is not paired yet. Starting pairing with a confirmation code — watch for a pairing request on the device…"
            : "Device is not paired yet. Starting pairing (Just Works, encrypted)…");

        var custom = pairing.Custom;
        // BLE MIDI uses Just Works: no passkey, no confirmation UI on the
        // peripheral. We still have to handle PairingRequested to call
        // Accept(), otherwise PairAsync hangs.
        //
        // The code-based kinds below are only ever OFFERED in authenticated
        // mode (see EscalateToAuthenticatedPairingAsync), so for every other
        // device Windows never raises them and this behaves exactly as before.
        TypedEventHandler<DeviceInformationCustomPairing, DevicePairingRequestedEventArgs>? handler = null;
        handler = (_, args) =>
        {
            try
            {
                if (args.PairingKind == DevicePairingKinds.ConfirmOnly) args.Accept();
                else if (authenticated && args.PairingKind == DevicePairingKinds.ConfirmPinMatch)
                {
                    // Numeric comparison: the device shows the same code and
                    // the user confirms it THERE. That confirmation is what
                    // makes the bond authenticated; we accept our side.
                    Log?.Invoke($"Pairing code: {args.Pin}. Check that your device shows the same code and confirm it there.");
                    args.Accept();
                }
                else if (authenticated && args.PairingKind == DevicePairingKinds.DisplayPin)
                {
                    Log?.Invoke($"Pairing code: {args.Pin}. Enter this code on your device when it asks.");
                    args.Accept();
                }
                else Log?.Invoke($"Pairing requested with kind={args.PairingKind} — not supported for BLE MIDI.");
            }
            catch (Exception ex)
            {
                Log?.Invoke($"PairingRequested handler error: {ex.Message}");
            }
        };
        custom.PairingRequested += handler;

        DevicePairingResult result;
        try
        {
            // Encryption = LE Secure Connections / Legacy Pairing with
            // encryption. "EncryptionAndAuthentication" would require MITM
            // protection which Just-Works can't provide.
            result = authenticated
                ? await custom.PairAsync(DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch |
                                         DevicePairingKinds.DisplayPin,
                                         DevicePairingProtectionLevel.EncryptionAndAuthentication)
                : await custom.PairAsync(DevicePairingKinds.ConfirmOnly,
                                         DevicePairingProtectionLevel.Encryption);
        }
        catch (Exception ex)
        {
            // PairAsync throws (rather than returning a status) when Windows
            // considers the request invalid for the current state — e.g. a
            // pairing already in flight, or the bond having completed since we
            // read the stale DeviceInformation.Pairing.IsPaired snapshot.
            // Without this catch the exception escapes to the connect-level
            // handler, failing an attempt that may well be fine.
            Log?.Invoke($"PairAsync threw {FormatException(ex)}.");
            return _device?.DeviceInformation.Pairing.IsPaired == true;
        }
        finally
        {
            custom.PairingRequested -= handler;
        }

        if (result.Status == DevicePairingResultStatus.Paired ||
            result.Status == DevicePairingResultStatus.AlreadyPaired)
        {
            Log?.Invoke($"Pairing succeeded ({result.Status}, protection={result.ProtectionLevelUsed}).");
            return true;
        }

        Log?.Invoke($"Pairing failed: {result.Status}. " +
                    "Try removing the device under Windows Settings → Bluetooth & devices and reconnecting.");
        return false;
    }

    // ---- Authenticated (code-confirmed) pairing --------------------------
    //
    // Just Works gives an encrypted but UNAUTHENTICATED bond. Most BLE-MIDI
    // peripherals are happy with that. Phones and tablets acting as a BLE-MIDI
    // peripheral are not: an iPhone (identified by its ANCS/AMS services in a
    // user's log) kept answering the CCCD write with ATT 0x05
    // InsufficientAuthentication after a successful Just Works pairing, and
    // the connect loop then unpaired and re-paired it 20 times over, with a
    // pairing prompt on the phone each time. ATT 0x05 on a link that is
    // already bonded means "this attribute needs an authenticated key", so
    // the fix is to re-pair once with a confirmation code (numeric
    // comparison), which is also what pairing from Windows Settings does.
    //
    // This path is reached only after Just Works pairing succeeded AND the
    // device still answered 0x05, a combination that previously always ended
    // in failure, so devices that connect today never take it.

    /// <summary>Addresses that needed code-confirmed pairing this session.</summary>
    private readonly HashSet<ulong> _authPairingAddrs = new();
    private bool NeedsAuthenticatedPairing(ulong addr) { lock (_authPairingAddrs) return _authPairingAddrs.Contains(addr); }

    /// <summary>
    /// Set when retrying the connect cannot help (the device refused even
    /// code-confirmed pairing). <see cref="ConnectAsync"/> then stops instead
    /// of unpairing and re-pairing the device over and over.
    /// </summary>
    private volatile bool _retryIsPointless;

    /// <summary>
    /// Drop the unauthenticated bond and pair again with a confirmation code.
    /// Leaves fresh handles in place on success.
    /// </summary>
    private async Task<bool> EscalateToAuthenticatedPairingAsync(ulong bluetoothAddress)
    {
        Log?.Invoke("The device accepted the pairing but still refuses MIDI: it wants a pairing confirmed with a code " +
                    "(typical of phones and tablets). Pairing again with a code…");
        lock (_authPairingAddrs) _authPairingAddrs.Add(bluetoothAddress);

        try
        {
            // Fresh DeviceInformation: _device's snapshot can still say
            // "not paired" right after pairing.
            var info = await DeviceInformation.CreateFromIdAsync(_device!.DeviceId).AsTask().ConfigureAwait(false);
            if (info.Pairing.IsPaired)
            {
                var un = await info.Pairing.UnpairAsync().AsTask().ConfigureAwait(false);
                if (Diag.Verbose) Log?.Invoke($"Unpair before code pairing: {un.Status}.");
                await Task.Delay(300).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Could not remove the previous pairing ({FormatException(ex)}); trying anyway.");
        }

        if (!await RebindCharacteristicAsync(bluetoothAddress).ConfigureAwait(false)) return false;
        if (!await PairIfNeededAsync(bluetoothAddress, force: false).ConfigureAwait(false))
        {
            _retryIsPointless = true;
            return false;
        }
        return await RebindCharacteristicAsync(bluetoothAddress).ConfigureAwait(false);
    }

    /// <summary>
    /// After pairing, dispose and re-acquire the device + service +
    /// characteristic so WinRT sees the encrypted link.
    /// </summary>
    private async Task<bool> RebindCharacteristicAsync(ulong bluetoothAddress)
    {
        try
        {
            // Detach ValueChanged if it was wired — caller re-wires after success.
            if (_characteristic is not null)
            {
                try { _characteristic.ValueChanged -= OnValueChanged; } catch { }
                _characteristic = null;
            }
            try { _service?.Dispose(); } catch { }
            _service = null;
            if (_session is not null)
            {
                try { _session.MaintainConnection = false; } catch { }
                try { _session.Dispose(); } catch { }
                _session = null;
            }
            if (_device is not null)
            {
                try { _device.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
                try { _device.Dispose(); } catch { }
                _device = null;
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Rebind cleanup warning: {ex.Message}.");
        }

        try
        {
            _device = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress);
            if (_device is null) { Log?.Invoke("Re-acquire device failed (null)."); return false; }

            if (!await OpenGattSessionAsync().ConfigureAwait(false)) return false;
            if (!await EnsureMidiServiceAsync(bluetoothAddress).ConfigureAwait(false)) return false;

            var access = await _service!.RequestAccessAsync();
            if (access != DeviceAccessStatus.Allowed)
            {
                Log?.Invoke($"Windows denied access after pairing: {access}.");
                return false;
            }

            var chResult = await _service.GetCharacteristicsForUuidAsync(CharacteristicUuid, BluetoothCacheMode.Uncached);
            if (chResult.Status != GattCommunicationStatus.Success || chResult.Characteristics.Count == 0)
            {
                Log?.Invoke($"MIDI characteristic gone after pairing (status={chResult.Status}).");
                return false;
            }
            _characteristic = chResult.Characteristics[0];
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Rebind failed: {FormatException(ex)}.");
            return false;
        }
    }

    private static bool IsInsufficientSecurity(Exception ex)
    {
        return ex.HResult == E_BLUETOOTH_ATT_INSUFFICIENT_ENCRYPTION
            || ex.HResult == E_BLUETOOTH_ATT_INSUFFICIENT_AUTHENTICATION
            || ex.HResult == E_BLUETOOTH_ATT_INSUFFICIENT_AUTHORIZATION;
    }

    /// <summary>
    /// True when the exception means the WinRT object we called on is dead
    /// (link dropped / proxy torn down) rather than the GATT operation having
    /// been refused. Callers treat this as "re-acquire the handles and retry",
    /// not "the device said no".
    /// </summary>
    private static bool IsStaleHandle(Exception ex)
    {
        return ex is ObjectDisposedException
            || ex.HResult == RO_E_CLOSED
            || ex.HResult == RPC_E_DISCONNECTED;
    }

    /// <summary>
    /// WinRT/COM exceptions often surface with an empty Message (HRESULT only).
    /// This renders something always-useful for the log, including well-known
    /// Bluetooth ATT HRESULT names.
    /// </summary>
    private static string FormatException(Exception ex)
    {
        string msg = string.IsNullOrWhiteSpace(ex.Message) ? "(no message)" : ex.Message;
        string? hname = NameForHResult(ex.HResult);
        return hname is null
            ? $"{ex.GetType().Name} HRESULT=0x{ex.HResult:X8}: {msg}"
            : $"{ex.GetType().Name} HRESULT=0x{ex.HResult:X8} ({hname}): {msg}";
    }

    /// <summary>
    /// Friendly names for the Bluetooth ATT HRESULT range, plus a couple of
    /// Win32-wrapped HRESULTs commonly seen during GATT service discovery.
    /// </summary>
    private static string? NameForHResult(int hresult) => hresult switch
    {
        // Win32-wrapped (HRESULT_FROM_WIN32). Seen when a device refuses the
        // operation in its current state — e.g. the Roland Go:Keys 5 rejecting
        // the targeted by-UUID service query (see EnsureMidiServiceAsync).
        unchecked((int)0x80070016) => "ERROR_BAD_COMMAND",
        // The handle is dead rather than the operation refused — see IsStaleHandle.
        RO_E_CLOSED                => "RO_E_CLOSED",
        RPC_E_DISCONNECTED         => "RPC_E_DISCONNECTED",
        unchecked((int)0x80650001) => "InvalidHandle",
        unchecked((int)0x80650002) => "ReadNotPermitted",
        unchecked((int)0x80650003) => "WriteNotPermitted",
        unchecked((int)0x80650004) => "InvalidPdu",
        unchecked((int)0x80650005) => "InsufficientAuthentication",
        unchecked((int)0x80650006) => "RequestNotSupported",
        unchecked((int)0x80650007) => "InvalidOffset",
        unchecked((int)0x80650008) => "InsufficientAuthorization",
        unchecked((int)0x80650009) => "PrepareQueueFull",
        unchecked((int)0x8065000A) => "AttributeNotFound",
        unchecked((int)0x8065000B) => "AttributeNotLong",
        unchecked((int)0x8065000C) => "InsufficientEncryptionKeySize",
        unchecked((int)0x8065000D) => "InvalidAttributeValueLength",
        unchecked((int)0x8065000E) => "UnlikelyError",
        unchecked((int)0x8065000F) => "InsufficientEncryption",
        unchecked((int)0x80650010) => "UnsupportedGroupType",
        unchecked((int)0x80650011) => "InsufficientResources",
        _ => null,
    };

    /// <summary>
    /// Remove the OS-level Bluetooth pairing (bond) for the currently connected
    /// device, if any. Called at app shutdown to guarantee the piano is released
    /// for other consumers (phone apps, another PC, etc.) rather than left in a
    /// "Windows thinks it owns this device" state.
    ///
    /// Safe to call when nothing is connected — no-ops cleanly.
    /// Unpairing drops the active link as a side-effect; we still follow it up
    /// with a full DisconnectAsync to tear down our own handles / events.
    /// Subsequent connects will re-pair (adds ~300 ms to cold connect).
    /// </summary>
    public async Task UnpairAsync()
    {
        var device = _device;
        if (device is null) return;

        try
        {
            var pairing = device.DeviceInformation.Pairing;
            if (!pairing.IsPaired)
            {
                Log?.Invoke("Unpair skipped: device is not paired.");
                return;
            }

            var result = await pairing.UnpairAsync().AsTask().ConfigureAwait(false);
            if (result.Status == DeviceUnpairingResultStatus.Unpaired ||
                result.Status == DeviceUnpairingResultStatus.AlreadyUnpaired)
            {
                Log?.Invoke("Unpaired (bond removed; device released for other hosts).");
            }
            else
            {
                Log?.Invoke($"Unpair returned status={result.Status}.");
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Unpair error: {FormatException(ex)}");
        }
    }

    /// <summary>
    /// Best-effort removal of a leftover Windows pairing for the given BLE MAC,
    /// called at the top of every <see cref="ConnectAsync"/>. Unlike the
    /// public <see cref="UnpairAsync"/> it doesn't require an already-acquired
    /// device handle — we briefly open one just to inspect/clear the bond,
    /// then dispose it so the real connect flow starts from scratch. A 300 ms
    /// settle after a successful unpair lets the BLE stack drop the old link
    /// before the next <c>FromBluetoothAddressAsync</c> call recreates it.
    /// Swallows all errors: if anything goes wrong here we still want the
    /// connect proper to run — worst case the connect itself fails visibly.
    /// </summary>
    private async Task TryRemoveStaleBondAsync(ulong bluetoothAddress)
    {
        BluetoothLEDevice? tmp = null;
        try
        {
            tmp = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress);
            if (tmp is null) return; // device not reachable yet — nothing to unpair
            var pairing = tmp.DeviceInformation.Pairing;
            if (!pairing.IsPaired) return; // no prior bond — skip silently, no log spam

            Log?.Invoke("Device is already paired in Windows — removing the bond before reconnecting (fixes stale-bond silent failures).");
            var result = await pairing.UnpairAsync().AsTask().ConfigureAwait(false);
            Log?.Invoke(result.Status == DeviceUnpairingResultStatus.Unpaired ||
                        result.Status == DeviceUnpairingResultStatus.AlreadyUnpaired
                        ? "Previous bond removed."
                        : $"Unpair returned status={result.Status}; continuing with connect anyway.");
            await Task.Delay(300).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Stale-bond cleanup skipped ({FormatException(ex)}); continuing with connect.");
        }
        finally
        {
            try { tmp?.Dispose(); } catch { }
        }
    }

    public async Task DisconnectAsync()
    {
        StopLostLinkWatcher();

        // Wait for any in-flight send to finish so we don't race with the GATT
        // write handle being torn down underneath it.
        try { await _sendLock.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { /* already disposed */ return; }

        try
        {
            if (_characteristic is not null)
            {
                try { _characteristic.ValueChanged -= OnValueChanged; } catch { }
                try
                {
                    await _characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.None).AsTask().ConfigureAwait(false);
                }
                catch { /* expected when already disconnected */ }
                _characteristic = null;
            }
            if (_session is not null)
            {
                try { _session.MaintainConnection = false; } catch { }
                try { _session.Dispose(); } catch { }
                _session = null;
            }
            try { _service?.Dispose(); } catch { }
            _service = null;
            if (_device is not null)
            {
                try { _device.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
                try { _device.Dispose(); } catch { }
                _device = null;
            }
        }
        finally
        {
            _sendLock.Release();
            if (Interlocked.Exchange(ref _isConnected, 0) != 0)
            {
                ConnectionChanged?.Invoke(false);
                Log?.Invoke("Disconnected.");
            }
            Volatile.Write(ref _currentAddress, 0);
            lock (_parserLock) { _parser.Reset(); }
            // So the next connect can re-evaluate write mode against the new
            // characteristic (different device, or rebind after pairing).
            _writeOption         = GattWriteOption.WriteWithoutResponse;
            _writeOptionResolved = false;
            // Reset first-activity flags so the next connect re-announces the
            // first TX/RX messages.
            Interlocked.Exchange(ref _firstTxLogged, 0);
            Interlocked.Exchange(ref _firstRxLogged, 0);
        }
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        try
        {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
            {
                Log?.Invoke("Link lost.");
                // Don't tear the whole session down here — Windows will try to
                // auto-reconnect while _session.MaintainConnection is true. We
                // only flip the visible status so Bridge stops forwarding until
                // the link is back.
                if (Interlocked.Exchange(ref _isConnected, 0) != 0)
                    ConnectionChanged?.Invoke(false);
                StartLostLinkWatcher(CurrentAddress);
            }
            else if (sender.ConnectionStatus == BluetoothConnectionStatus.Connected)
            {
                // Do NOT just flip the status back to connected. The link
                // coming back does not mean notifications did: the CCCD
                // subscription is per-connection unless the device stores it
                // for a bond, and a device that was power-cycled has forgotten
                // it either way. Reporting "Connected" here is how the app
                // showed Connected with no MIDI arriving (issue #4, iRig
                // BlueBoard switched off and on). Re-subscribe first.
                if (Volatile.Read(ref _isConnected) == 0)
                    _ = ResubscribeAfterLinkRestoredAsync();
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"ConnectionStatusChanged handler error: {ex.Message}");
        }
    }

    private int _resubscribing;
    /// <summary>Bumped by every ConnectAsync; a resume that sees it change stands down.</summary>
    private int _connectGeneration;
    private BluetoothLEAdvertisementWatcher? _lostLinkWatcher;
    private readonly object _lostLinkLock = new();

    /// <summary>
    /// MaintainConnection is supposed to bring a dropped link back on its
    /// own, but after a power cycle it sometimes never does: the device sits
    /// there advertising and nobody connects (issue #4). A device that is
    /// advertising is by definition not connected to us, so while the link is
    /// down we listen for that address and, when it shows up, resume
    /// ourselves. Bonded devices that stop advertising never trigger this and
    /// keep relying on MaintainConnection, as before.
    /// </summary>
    private void StartLostLinkWatcher(ulong addr)
    {
        if (addr == 0) return;
        lock (_lostLinkLock)
        {
            if (_lostLinkWatcher is not null) return;
            try
            {
                var w = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
                w.Received += (watcher, args) =>
                {
                    if (args.BluetoothAddress != addr) return;
                    if (Volatile.Read(ref _isConnected) != 0 || CurrentAddress != addr) { StopLostLinkWatcher(); return; }
                    // Several advertisements can already be queued when the
                    // first one stops the watcher; only the one that actually
                    // stopped it acts. (Resubscribe is guarded anyway; this
                    // just stops the log line appearing twice.)
                    if (!StopLostLinkWatcher(w)) return;   // the captured local, not the event sender: CsWinRT may hand us a different wrapper
                    Log?.Invoke("Device is advertising again — resuming the connection.");
                    _ = ResubscribeAfterLinkRestoredAsync();
                };
                w.Start();
                _lostLinkWatcher = w;
                Log?.Invoke("Waiting for the device to come back (it will be reconnected automatically).");
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Could not start watching for the device to return: {FormatException(ex)}");
            }
        }
    }

    private void StopLostLinkWatcher()
    {
        lock (_lostLinkLock)
        {
            if (_lostLinkWatcher is null) return;
            try { _lostLinkWatcher.Stop(); } catch { }
            _lostLinkWatcher = null;
        }
    }

    /// <summary>
    /// Stops <paramref name="expected"/> if it is still the live watcher.
    /// Returns true only for the caller that actually stopped it.
    /// </summary>
    private bool StopLostLinkWatcher(BluetoothLEAdvertisementWatcher expected)
    {
        lock (_lostLinkLock)
        {
            if (!ReferenceEquals(_lostLinkWatcher, expected)) return false;
            try { _lostLinkWatcher.Stop(); } catch { }
            _lostLinkWatcher = null;
            return true;
        }
    }

    /// <summary>
    /// Called when Windows brings a dropped link back on its own
    /// (MaintainConnection). Re-enables notifications on the existing
    /// characteristic; if its handles died with the link, re-acquires them;
    /// if even that fails, runs a full reconnect, which is what the user's
    /// manual Disconnect + Connect did to recover. Only then reports
    /// Connected, so the status means "MIDI is flowing", not "radio link up".
    /// </summary>
    private async Task ResubscribeAfterLinkRestoredAsync()
    {
        if (Interlocked.Exchange(ref _resubscribing, 1) != 0) return;
        try
        {
            ulong addr = CurrentAddress;
            int gen = Volatile.Read(ref _connectGeneration);
            if (addr == 0) return;   // user disconnected meanwhile
            Log?.Invoke("Link re-established. Re-enabling MIDI notifications…");

            bool ok = false;
            try { await _sendLock.WaitAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { return; }
            try
            {
                if (_characteristic is null || CurrentAddress != addr ||
                    gen != Volatile.Read(ref _connectGeneration)) return;   // torn down / superseded meanwhile
                // After a power cycle Windows has already closed the old
                // handles, so this first try fails with RO_E_CLOSED. That is
                // expected, not an error: say so plainly instead of logging
                // the exception. Still try, since a link that MaintainConnection
                // restored without a power cycle can keep working handles.
                ok = await TryEnableNotifyAsync(_characteristic, quietIfClosed: true).ConfigureAwait(false);
                if (!ok)
                {
                    Log?.Invoke("The old connection handles are gone (normal after a power cycle) — re-acquiring them.");
                    try { _characteristic.ValueChanged -= OnValueChanged; } catch { }
                    if (await RebindCharacteristicAsync(addr).ConfigureAwait(false) && _characteristic is not null)
                    {
                        _characteristic.ValueChanged += OnValueChanged;
                        // Rebind replaced _device and does not re-hook this.
                        _device!.ConnectionStatusChanged += OnConnectionStatusChanged;
                        ok = await TryEnableNotifyAsync(_characteristic).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                try { _sendLock.Release(); } catch (ObjectDisposedException) { }
            }

            if (ok)
            {
                StopLostLinkWatcher();
                lock (_parserLock) { _parser.Reset(); }   // drop any half-parsed packet from before the drop
                if (Interlocked.Exchange(ref _isConnected, 1) == 0)
                    ConnectionChanged?.Invoke(true);
                Log?.Invoke("MIDI notifications re-enabled — bridging again.");
                return;
            }

            if (CurrentAddress != addr || gen != Volatile.Read(ref _connectGeneration)) return;   // user acted meanwhile
            Log?.Invoke("Could not resume on the restored link — reconnecting from scratch.");
            bool reconnected = await ConnectAsync(addr, maxAttempts: 3, removeStaleBond: _removeStaleBond).ConfigureAwait(false);
            if (!reconnected)
                Log?.Invoke("Automatic reconnect failed. Switch the device off and on, or click Disconnect then Connect.");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Resume after link loss failed: {FormatException(ex)}");
        }
        finally
        {
            Volatile.Write(ref _resubscribing, 0);
        }
    }

    private async Task<bool> TryEnableNotifyAsync(GattCharacteristic ch, bool quietIfClosed = false)
    {
        try
        {
            var status = await ch.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask().ConfigureAwait(false);
            if (status != GattCommunicationStatus.Success)
                Log?.Invoke($"Re-enable notifications: status={status}.");
            return status == GattCommunicationStatus.Success;
        }
        catch (ObjectDisposedException) when (quietIfClosed)
        {
            // RO_E_CLOSED: the handles died with the link. Caller explains.
            if (Diag.Verbose) Log?.Invoke("Re-enable notifications: old handles closed (RO_E_CLOSED).");
            return false;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Re-enable notifications: {FormatException(ex)}.");
            return false;
        }
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        try
        {
            var reader = DataReader.FromBuffer(args.CharacteristicValue);
            var bytes = new byte[reader.UnconsumedBufferLength];
            if (bytes.Length == 0) return;
            reader.ReadBytes(bytes);

            if (Diag.Verbose)
                Log?.Invoke($"BLE RX {bytes.Length}B: {Diag.Hex(bytes)}");
            else if (Interlocked.Exchange(ref _firstRxLogged, 1) == 0)
                Log?.Invoke($"BLE RX: first message from device received ({bytes.Length} bytes). " +
                            "Device→PC is working. Further RX traffic is silent unless Verbose is on.");

            // Snapshot the parsed messages under lock, then invoke subscribers
            // outside the lock so a slow handler can't block the parser.
            List<byte[]>? messages = null;
            lock (_parserLock)
            {
                foreach (var m in _parser.Parse(bytes))
                {
                    (messages ??= new List<byte[]>()).Add(m);
                }
            }
            if (messages is not null)
            {
                foreach (var msg in messages)
                {
                    try { MidiReceived?.Invoke(msg); }
                    catch (Exception ex) { Log?.Invoke($"MidiReceived handler threw: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"RX error: {ex.Message}");
        }
    }

    /// <summary>
    /// Send one MIDI message (short or SysEx) to the connected device. Safe to
    /// call from any thread; concurrent callers are serialized.
    /// </summary>
    public async Task SendMidiAsync(byte[] midi)
    {
        if (midi is null || midi.Length == 0) return;
        if (!IsConnected) return;

        // Apply per-device transmit-channel override. Only rewrite channel-scoped
        // status bytes (0x80..0xEF); SysEx (0xF0..0xF7) and system real-time
        // (0xF8..0xFF) are untouched. Clone before mutating so callers passing
        // in shared arrays aren't surprised. Middle of the hot path: keep the
        // allocation out of the common case where the override is off.
        int tc = TransmitChannel;
        if (tc >= 1 && tc <= 16)
        {
            byte s = midi[0];
            if (s >= 0x80 && s < 0xF0)
            {
                byte newStatus = (byte)((s & 0xF0) | ((tc - 1) & 0x0F));
                if (newStatus != s)
                {
                    midi = (byte[])midi.Clone();
                    midi[0] = newStatus;
                }
            }
        }

        // Acquire the lock before touching _characteristic so Disconnect can't
        // null it mid-send.
        try { await _sendLock.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }

        try
        {
            if (_characteristic is null || !IsConnected) return;

            if (midi[0] == 0xF0)
            {
                foreach (var pkt in BleMidiParser.EncodeSysEx(midi, _maxWriteSize))
                {
                    if (_characteristic is null || !IsConnected) return;
                    await WriteRawAsync(pkt).ConfigureAwait(false);
                }
                if (Diag.Verbose)
                    Log?.Invoke($"BLE TX SysEx {midi.Length}B: {Diag.Hex(midi)}");
                else if (Interlocked.Exchange(ref _firstTxLogged, 1) == 0)
                    Log?.Invoke($"BLE TX: first SysEx sent to device ({midi.Length} bytes). " +
                                "PC→device is working at the BLE layer. Further TX traffic is silent unless Verbose is on.");
            }
            else
            {
                var pkt = BleMidiParser.EncodeSingle(midi);
                if (pkt.Length <= _maxWriteSize)
                {
                    await WriteRawAsync(pkt).ConfigureAwait(false);
                    if (Diag.Verbose)
                        Log?.Invoke($"BLE TX {Diag.DescribeStatus(midi[0])}: {Diag.Hex(midi)}");
                    else if (Interlocked.Exchange(ref _firstTxLogged, 1) == 0)
                        Log?.Invoke($"BLE TX: first message sent to device ({Diag.DescribeStatus(midi[0])}, {pkt.Length}B on the wire). " +
                                    "PC→device is working at the BLE layer (if the device isn't producing sound, " +
                                    "check its MIDI/Local-Control settings — BLE confirms delivery, not audio routing).");
                }
                else
                {
                    // Extremely unlikely for a non-SysEx (max 3 bytes + 2 header).
                    Log?.Invoke($"MIDI message too large for BLE MTU ({pkt.Length} > {_maxWriteSize}).");
                }
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"TX error: {ex.Message}");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // Resolved once on connect — which write mode is actually supported by
    // this characteristic. BLE-MIDI prefers WriteWithoutResponse, but some
    // devices only expose Write-with-response on their MIDI characteristic.
    private GattWriteOption _writeOption = GattWriteOption.WriteWithoutResponse;
    private bool _writeOptionResolved;

    // One-shot "first activity" flags. Surface visible proof that MIDI is
    // flowing in each direction right after a connect — otherwise users with
    // Verbose OFF see only the "Connected." line and wonder whether the link
    // is actually carrying notes.
    private int _firstTxLogged;
    private int _firstRxLogged;

    private async Task WriteRawAsync(byte[] pkt)
    {
        var ch = _characteristic;
        if (ch is null) return;
        var buffer = pkt.AsBuffer();

        // Use WriteValueWithResultAsync so silent failures surface. Plain
        // WriteValueAsync with WriteWithoutResponse returns Success even when
        // the stack dropped the packet — which is exactly the PC→piano case
        // that had us chasing ghosts.
        GattWriteResult result;
        try
        {
            result = await ch.WriteValueWithResultAsync(buffer, _writeOption);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"BLE TX threw ({_writeOption}): {FormatException(ex)}.");
            // One-shot fallback: if we threw with the preferred mode, try the
            // other and remember it for the rest of the session.
            if (_writeOption == GattWriteOption.WriteWithoutResponse &&
                (ch.CharacteristicProperties & GattCharacteristicProperties.Write) != 0)
            {
                _writeOption = GattWriteOption.WriteWithResponse;
                Log?.Invoke("Switching to Write-with-response for subsequent sends.");
            }
            return;
        }

        if (result.Status != GattCommunicationStatus.Success)
        {
            Log?.Invoke(
                $"BLE TX failed: status={result.Status}, mode={_writeOption}, " +
                $"protoError=0x{result.ProtocolError:X2}, {pkt.Length}B: {Diag.Hex(pkt)}");
            // Flip the write mode if the peer rejected this one — re-send is
            // skipped (caller will send the next event on its own), but future
            // notes use the supported mode.
            if (_writeOption == GattWriteOption.WriteWithoutResponse &&
                (ch.CharacteristicProperties & GattCharacteristicProperties.Write) != 0)
            {
                _writeOption = GattWriteOption.WriteWithResponse;
                Log?.Invoke("Switching to Write-with-response for subsequent sends.");
            }
        }
        else if (Diag.Verbose)
        {
            Log?.Invoke($"BLE TX ok ({_writeOption}, {pkt.Length}B)");
        }
    }

    /// <summary>
    /// Pick the appropriate write mode for this characteristic once, on connect.
    /// The BLE-MIDI 1.0 spec says WriteWithoutResponse is the REQUIRED property,
    /// and in theory we'd prefer it for latency. In practice, several popular
    /// devices (observed: Roland FP-90X) silently drop MIDI data received via
    /// WriteWithoutResponse: the GATT write returns Success so the host thinks
    /// everything's fine, but the device's MIDI engine never processes the
    /// bytes. Using Write (with response) is slightly slower per message but
    /// reliably triggers processing on those firmwares, and is still well
    /// within audible latency tolerances for performance use.
    ///
    /// Strategy: if the characteristic advertises Write at all, prefer it.
    /// Only fall back to WriteWithoutResponse if Write is not advertised
    /// (which would be a spec-violation but we handle it defensively).
    /// </summary>
    private void ResolveWriteOption()
    {
        if (_writeOptionResolved || _characteristic is null) return;
        var props = _characteristic.CharacteristicProperties;
        if ((props & GattCharacteristicProperties.Write) != 0)
            _writeOption = GattWriteOption.WriteWithResponse;
        else if ((props & GattCharacteristicProperties.WriteWithoutResponse) != 0)
            _writeOption = GattWriteOption.WriteWithoutResponse;
        else
            Log?.Invoke($"Warning: MIDI characteristic advertises no write properties (props={props}).");
        _writeOptionResolved = true;
        Log?.Invoke($"MIDI characteristic properties: {props}. TX mode: {_writeOption}.");
    }

    /// <summary>
    /// Dump every GATT service on the device and, for each, every characteristic
    /// UUID and its properties. Used on connect to catch the case where a device
    /// exposes a proprietary service alongside the standard BLE-MIDI service
    /// (suspected for FP-90X). Logs at Info level — this is a one-shot per
    /// connect, not per-message noise.
    ///
    /// We deliberately do not Dispose() the service objects returned here: the
    /// `_service` we're already holding was obtained via a separate call and
    /// has its own lifetime, but playing it safe is cheap and the COM wrappers
    /// will be reclaimed by GC.
    /// </summary>
    private async Task LogAllGattServicesAsync()
    {
        if (_device is null) return;
        try
        {
            var services = await _device.GetGattServicesAsync(BluetoothCacheMode.Uncached);
            if (services.Status != GattCommunicationStatus.Success)
            {
                Log?.Invoke($"GATT enumeration: status={services.Status} — cannot list services.");
                return;
            }

            Log?.Invoke($"GATT enumeration: device exposes {services.Services.Count} service(s).");
            foreach (var svc in services.Services)
            {
                string label = DescribeKnownUuid(svc.Uuid, isService: true);
                try
                {
                    var chResult = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
                    if (chResult.Status != GattCommunicationStatus.Success)
                    {
                        Log?.Invoke($"  service {svc.Uuid} [{label}]: characteristics status={chResult.Status}");
                        continue;
                    }
                    Log?.Invoke($"  service {svc.Uuid} [{label}]: {chResult.Characteristics.Count} characteristic(s)");
                    foreach (var ch in chResult.Characteristics)
                    {
                        string chLabel = DescribeKnownUuid(ch.Uuid, isService: false);
                        Log?.Invoke($"    char {ch.Uuid} [{chLabel}] props={ch.CharacteristicProperties}");
                    }
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"  service {svc.Uuid} [{label}]: enumeration threw {FormatException(ex)}");
                }
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"GATT enumeration failed: {FormatException(ex)}");
        }
    }

    /// <summary>
    /// Friendly name for a UUID we recognise. 16-bit SIG UUIDs are encoded as
    /// 0000XXXX-0000-1000-8000-00805F9B34FB; anything else is proprietary.
    /// Flagging proprietary UUIDs in the log is the whole point of the dump.
    /// </summary>
    private static string DescribeKnownUuid(Guid uuid, bool isService)
    {
        if (uuid == ServiceUuid)        return "BLE-MIDI service (Apple 2015)";
        if (uuid == CharacteristicUuid) return "BLE-MIDI I/O characteristic";

        string s = uuid.ToString("D").ToUpperInvariant();
        if (s.StartsWith("0000", StringComparison.Ordinal) &&
            s.EndsWith("-0000-1000-8000-00805F9B34FB", StringComparison.Ordinal))
        {
            string shortId = s.Substring(4, 4);
            if (isService)
            {
                return shortId switch
                {
                    "1800" => "Generic Access (SIG)",
                    "1801" => "Generic Attribute (SIG)",
                    "180A" => "Device Information (SIG)",
                    "180F" => "Battery (SIG)",
                    _      => $"SIG 0x{shortId} service",
                };
            }
            return shortId switch
            {
                "2A00" => "Device Name (SIG)",
                "2A01" => "Appearance (SIG)",
                "2A04" => "Peripheral Pref Conn Params (SIG)",
                "2A05" => "Service Changed (SIG)",
                "2A19" => "Battery Level (SIG)",
                "2A24" => "Model Number (SIG)",
                "2A25" => "Serial Number (SIG)",
                "2A26" => "Firmware Revision (SIG)",
                "2A27" => "Hardware Revision (SIG)",
                "2A28" => "Software Revision (SIG)",
                "2A29" => "Manufacturer Name (SIG)",
                "2A50" => "PnP ID (SIG)",
                _      => $"SIG 0x{shortId} characteristic",
            };
        }

        // ISSC / Microchip "Transparent UART" service + characteristics: the
        // first 4 bytes spell ASCII "ISSC" (0x49 0x53 0x53 0x43). Several BLE
        // MIDI gadgets (Roland Go:Keys 5 observed) carry this alongside the
        // standard BLE-MIDI service — it's the BLE module's serial passthrough,
        // not MIDI-related. Labelling it keeps support logs readable and tells
        // us the module vendor at a glance.
        if (s.StartsWith("49535343-", StringComparison.Ordinal))
            return isService
                ? "ISSC/Microchip Transparent UART service"
                : "ISSC/Microchip Transparent UART characteristic";

        return "PROPRIETARY — investigate";
    }

    private static string FormatAddress(ulong addr)
    {
        return string.Join(":",
            BitConverter.GetBytes(addr).Take(6).Reverse().Select(b => b.ToString("X2")));
    }

    public void Dispose()
    {
        // Best-effort teardown. We block on DisconnectAsync so the caller can
        // be sure no GATT callbacks will fire after Dispose returns.
        try { DisconnectAsync().GetAwaiter().GetResult(); }
        catch { /* best-effort during shutdown */ }
        try { _sendLock.Dispose(); } catch { }
    }
}
