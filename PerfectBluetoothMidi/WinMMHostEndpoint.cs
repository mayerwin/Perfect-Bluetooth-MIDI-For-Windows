using System;
using System.Collections.Generic;
using System.Threading;

namespace PerfectBluetoothMidi;

/// <summary>
/// Host endpoint backed by a pre-existing Windows MIDI Services loopback
/// endpoint, accessed through the classic WinMM API. The user is expected to
/// have created the loopback up front — either via MIDI Settings or via
/// <c>midi loopback create --root-name "BT-MIDI Bridge"</c>.
///
/// This is the legacy path we keep around so the app still works on machines
/// that don't have the WMS App SDK Runtime installed.
/// </summary>
/// <remarks>
/// <para><b>Self-echo on single-port loopbacks.</b> A WMS UMP pair has two
/// sides: what we write into "X (A)" comes out of "X (B)", never back out of
/// "X (A)". A single-port loopback — a WMS MIDI 1.0 BLOOP, or Tobias
/// Erichsen's loopMIDI — has only one side, so everything we write to its
/// output arrives straight back on its input. Without suppression the bridge
/// reads its own writes as "from apps" and sends every note the device plays
/// back to the device (issue #8, Korg Fisa Suprema on a "loopMIDIPort"): the
/// instrument hears each note doubled, and a device with MIDI thru can loop.
/// </para>
/// <para><b>Detected, not guessed.</b> Port names are user-editable (and
/// loopMIDI ports can be called anything), so a name says nothing reliable
/// about whether a port echoes. <see cref="Open"/> instead sends one tagged
/// probe SysEx and waits briefly: if it comes back on our own input, the port
/// echoes. The probe uses the non-commercial manufacturer ID 0x7D, which real
/// receivers ignore. It only ever reaches the app on the far side of the
/// loopback, never the BLE device (we drop it on receipt).</para>
/// <para>When the port echoes, we drop exactly those echoes and nothing else:
/// every message we send is queued with a timestamp, and an incoming message
/// that byte-matches the oldest matching pending entry consumes it (plus any
/// older entries, whose echoes, given loopbacks preserve order, are not
/// coming). Consuming (rather than "drop anything that looks like something
/// recent") matters: a DAW that deliberately thru-routes the device's notes
/// back to it (Local Off setups) sends a SECOND copy, which finds the queue
/// already drained and passes through.</para>
/// </remarks>
internal sealed class WinMMHostEndpoint : IHostMidiEndpoint
{
    /// <summary>An echo later than this is not an echo — stop waiting for it.</summary>
    private const long EchoWindowMs = 1000;
    /// <summary>Bound on pending entries, so a loopback that never echoes can't grow the queue.</summary>
    private const int MaxPendingEchoes = 512;
    /// <summary>
    /// How long Open waits for the probe. A self-echoing port returns it in
    /// about a millisecond, so the full wait is only paid on a port that does
    /// NOT echo, once per connect.
    /// </summary>
    private const int ProbeTimeoutMs = 250;

    private readonly int _midiInDeviceId;
    private readonly int _midiOutDeviceId;
    private readonly MidiInPort  _midiIn  = new();
    private readonly MidiOutPort _midiOut = new();
    private readonly Queue<(byte[] msg, long sentAt)> _pendingEchoes = new();
    private readonly object _echoLock = new();
    private readonly ManualResetEventSlim _probeReturned = new(false);
    private byte[]? _probe;
    private volatile bool _suppressSelfEcho;
    private bool _opened;
    private bool _echoLogged;

    public string DisplayName { get; }

    public event Action<byte[]>? MidiReceived;
    public event Action<string>? Log;

    public WinMMHostEndpoint(int midiInDeviceId, int midiOutDeviceId, string displayName)
    {
        _midiInDeviceId  = midiInDeviceId;
        _midiOutDeviceId = midiOutDeviceId;
        DisplayName      = displayName;

        _midiIn.Log         += s => Log?.Invoke(s);
        _midiOut.Log        += s => Log?.Invoke(s);
        _midiIn.MidiReceived += OnMidiIn;
    }

    public bool Open()
    {
        if (_opened) return true;
        if (!_midiOut.Open(_midiOutDeviceId))
        {
            Log?.Invoke($"Failed to open WinMM output device #{_midiOutDeviceId}.");
            return false;
        }
        if (!_midiIn.Open(_midiInDeviceId))
        {
            Log?.Invoke($"Failed to open WinMM input device #{_midiInDeviceId}.");
            _midiOut.Close();
            return false;
        }
        _opened = true;
        Log?.Invoke($"WinMM endpoint '{DisplayName}' opened (in #{_midiInDeviceId}, out #{_midiOutDeviceId}).");
        _suppressSelfEcho = ProbeForSelfEcho();
        if (_suppressSelfEcho)
            Log?.Invoke("This loopback sends the bridge's own output straight back to it (a single-port " +
                        "loopback such as loopMIDI or a MIDI 1.0 BLOOP). Those echoes are filtered out instead " +
                        "of being sent back to the device, but the app on the other side will also hear its own " +
                        "output. Prefer the virtual port, or a Windows MIDI Services A/B loopback pair.");
        return true;
    }

    /// <summary>
    /// Sends a tagged SysEx and reports whether it came back on our own input
    /// within <see cref="ProbeTimeoutMs"/>. The probe is always dropped on
    /// receipt (see <see cref="OnMidiIn"/>), even if it arrives late.
    /// </summary>
    private bool ProbeForSelfEcho()
    {
        // F0 7D 'P' 'B' 'M' n1..n4 F7. The random nonce keeps a probe from
        // another instance, or from an earlier open, from matching ours.
        Span<byte> nonce = stackalloc byte[4];
        Random.Shared.NextBytes(nonce);
        var probe = new byte[] { 0xF0, 0x7D, 0x50, 0x42, 0x4D,
                                 (byte)(nonce[0] & 0x7F), (byte)(nonce[1] & 0x7F),
                                 (byte)(nonce[2] & 0x7F), (byte)(nonce[3] & 0x7F), 0xF7 };
        _probeReturned.Reset();
        Volatile.Write(ref _probe, probe);
        _midiOut.Send(probe);
        bool echoed = _probeReturned.Wait(ProbeTimeoutMs);
        if (Diag.Verbose)
            Log?.Invoke(echoed ? "Echo probe came back: this port loops our output to our input."
                               : "Echo probe did not come back: this port does not echo our output.");
        return echoed;
    }

    public void Close()
    {
        if (!_opened) return;
        try { _midiIn.Close();  } catch (Exception ex) { Log?.Invoke($"Close in-port: {ex.Message}"); }
        try { _midiOut.Close(); } catch (Exception ex) { Log?.Invoke($"Close out-port: {ex.Message}"); }
        lock (_echoLock) _pendingEchoes.Clear();
        _opened = false;
    }

    public void Send(byte[] midi)
    {
        if (!_opened) return;
        if (_suppressSelfEcho && midi is { Length: > 0 })
        {
            // Enqueue BEFORE sending: the loopback can deliver the echo on the
            // WinMM input thread before midiOutShortMsg has even returned.
            lock (_echoLock)
            {
                if (_pendingEchoes.Count >= MaxPendingEchoes) _pendingEchoes.Dequeue();
                _pendingEchoes.Enqueue(((byte[])midi.Clone(), Environment.TickCount64));
            }
        }
        _midiOut.Send(midi);
    }

    private void OnMidiIn(byte[] msg)
    {
        var probe = Volatile.Read(ref _probe);
        if (probe is not null && msg.AsSpan().SequenceEqual(probe))
        {
            _probeReturned.Set();
            return;   // never forward our own probe to the BLE device
        }
        if (_suppressSelfEcho && IsOwnEcho(msg))
        {
            if (!_echoLogged)
            {
                _echoLogged = true;
                Log?.Invoke("Filtered the bridge's own echo from the loopback (first one shown; later ones silently).");
            }
            else if (Diag.Verbose)
            {
                Log?.Invoke($"Echo filtered: {Diag.Hex(msg)}");
            }
            return;
        }
        MidiReceived?.Invoke(msg);
    }

    private bool IsOwnEcho(byte[] msg)
    {
        long now = Environment.TickCount64;
        lock (_echoLock)
        {
            // Expire anything whose echo never came (e.g. the user switched the
            // loopback for one that doesn't echo) so it can't swallow a later,
            // genuine message from an app.
            while (_pendingEchoes.Count > 0 && now - _pendingEchoes.Peek().sentAt > EchoWindowMs)
                _pendingEchoes.Dequeue();

            // Find the oldest pending entry this matches. Loopbacks keep order,
            // so anything sent BEFORE it whose echo hasn't shown up is never
            // going to (dropped by the driver) — retire those too, or a single
            // lost echo would block matching for the whole window.
            int index = 0, match = -1;
            foreach (var (pending, _) in _pendingEchoes)
            {
                if (pending.AsSpan().SequenceEqual(msg)) { match = index; break; }
                index++;
            }
            if (match < 0) return false;
            for (int i = 0; i <= match; i++) _pendingEchoes.Dequeue();
            return true;
        }
    }

    public void Dispose()
    {
        try { Close(); } catch { }
        try { _midiIn.Dispose();  } catch { }
        try { _midiOut.Dispose(); } catch { }
        try { _probeReturned.Dispose(); } catch { }
    }
}
