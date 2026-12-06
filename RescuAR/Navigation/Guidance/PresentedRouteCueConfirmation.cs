using System;
using System.Collections.Generic;

namespace RescuAR.Navigation.Guidance;

/// <summary>Confirms a cue using two distinct presentations of the same route window.</summary>
public sealed class PresentedRouteCueConfirmation<TCue> where TCue : struct, Enum
{
    private long routeVersion = -1;
    private long frameTimestamp;
    private TCue cue;
    private bool confirmed;

    public bool Observe(long version, long timestamp, TCue candidate)
    {
        if (version < 0 || timestamp <= 0 || version < routeVersion ||
            (version == routeVersion && timestamp < frameTimestamp))
            return false;

        if (version != routeVersion || !EqualityComparer<TCue>.Default.Equals(cue, candidate))
        {
            routeVersion = version;
            frameTimestamp = timestamp;
            cue = candidate;
            confirmed = false;
        }
        else if (timestamp > frameTimestamp)
        {
            frameTimestamp = timestamp;
            confirmed = true;
        }

        return confirmed;
    }

    public void Reset()
    {
        routeVersion = -1;
        frameTimestamp = 0;
        confirmed = false;
    }
}
