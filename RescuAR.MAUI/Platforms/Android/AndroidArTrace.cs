#if RESCUAR_DIAGNOSTICS
using Android.OS;

namespace RescuAR.MAUI.Platforms.Android;

/// <summary>Marks synchronous AR work on the thread that executes it.</summary>
internal readonly ref struct AndroidArTrace
{
    private readonly bool active;

    private AndroidArTrace(bool active) => this.active = active;

    public static AndroidArTrace Begin(string name)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29) || !Trace.IsEnabled)
            return default;

        Trace.BeginSection(name);
        return new AndroidArTrace(true);
    }

    public static void RecordProfileClock()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29) && Trace.IsEnabled)
            Trace.SetCounter("RescuAR.AR.ProfileMonotonicMs", System.Environment.TickCount64);
    }

    public void Dispose()
    {
        if (active) Trace.EndSection();
    }
}
#endif
