using System;
using Windows.Devices.Midi2;

namespace PerfectBluetoothMidi;

/// <summary>
/// Probe for the in-box Windows MIDI Services API (<c>Windows.Devices.Midi2</c>),
/// the successor to the separately-installed App SDK. Kept in its own class so
/// the only code that touches these projected types is code that runs after
/// <see cref="WmsRuntime.IsInBoxCapableOs"/> said yes.
/// </summary>
/// <remarks>
/// Unlike the App SDK there is no initializer object to create and keep alive:
/// Microsoft deleted it ("no special logic is required to load the SDK
/// runtime"). <see cref="MidiApi.EnsureServiceAvailable"/> is the whole probe.
/// Which copy of the API answers depends on the machine: Windows' own once it
/// ships in-box, otherwise the one bundled in this exe from the NuGet package
/// (see the csproj). The go-live licence for the bundled copy asks us to tell
/// users when they are running the preview API, hence the log line below.
/// </remarks>
internal static class WmsInbox
{
    /// <summary>Returns null on success, or a human-readable failure reason.</summary>
    public static string? TryInitialize(Action<string>? log)
    {
        try
        {
            if (Diag.Verbose) log?.Invoke("WMS: checking the in-box Windows MIDI Services API…");
            if (!MidiApi.EnsureServiceAvailable())
                return "the in-box API could not start the Windows MIDI Services service";

            bool system = MidiApi.IsSystemProvided();
            log?.Invoke(system
                ? "Windows MIDI Services: using the API built into Windows."
                : "Windows MIDI Services: using the preview of Microsoft's in-box MIDI API bundled with this app " +
                  "(Windows doesn't include it yet). Nothing to install.");
            return null;
        }
        catch (Exception ex)
        {
            return $"the in-box API threw {ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}";
        }
    }
}
