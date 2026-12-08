using System;
using System.Collections.Generic;

namespace RescuAR.Navigation.Guidance;

/// <summary>Confirms a cue using distinct camera presentations and optional dwell time.</summary>
public sealed class PresentedRouteCueConfirmation<TCue>(long minimumStableNanoseconds = 0) where TCue : struct, Enum
{
    private long routeVersion = -1;
    private long frameTimestamp;
    private long candidateTimestamp;
    private TCue cue;
    private bool confirmed;

    // A rolling window may continue the candidate only after the caller
    // verifies that trip, route and alignment frame ownership still agree.
    public bool Observe(long version, long timestamp, TCue candidate, bool continueAcrossWindow = false)
    {
        if (version < 0 || timestamp <= 0 || version < routeVersion || timestamp < frameTimestamp)
            return false;

        if (routeVersion < 0 || (version != routeVersion && !continueAcrossWindow) ||
            !EqualityComparer<TCue>.Default.Equals(cue, candidate))
        {
            routeVersion = version;
            candidateTimestamp = frameTimestamp = timestamp;
            cue = candidate;
            confirmed = false;
        }
        else
        {
            routeVersion = version;
            if (timestamp > frameTimestamp)
            {
                frameTimestamp = timestamp;
                confirmed = timestamp - candidateTimestamp >= minimumStableNanoseconds;
            }
        }

        return confirmed;
    }

    public void Reset()
    {
        routeVersion = -1;
        frameTimestamp = 0;
        candidateTimestamp = 0;
        confirmed = false;
    }
}
