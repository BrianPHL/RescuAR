using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;
using static RescuAR.Navigation.Progress.RouteRelativeCueConfidencePolicy;

internal static class RouteRelativeCueConfidenceChecks
{
    public static void Run(Action<bool, string> check)
    {
        foreach (string provider in new[] { "AStar", "MLD (Railway OSRM)" })
        {
            var route = new RouteResult([new(new(14.64, 121.095), 0), new(new(14.64, 121.096), 108)], 108, provider);
            var owner = new Owner(route, 1, 2, 3, 4, 5);
            var at = DateTimeOffset.UnixEpoch;
            var match = new RouteProgressTracker.RouteProgressUpdate(true, false, true, 0, 2, 2, 106,
                7, 4, route.Points[0].Coordinate, route.Points[0].Coordinate, "", 15, RouteMatchConfidence.High, 5);
            var first = new Evidence(at, match, 2, 0);
            var gate = new RouteRelativeCueConfidencePolicy();

            var live = gate.Evaluate(owner, at, first, true, true, false);
            check(live.State == Confidence.Live && live.DirectionX == 1 && live.DirectionZ == 0,
                $"{provider}: a fresh strong sidewalk-side corridor match qualifies without a second polling delay");
            var weak = first with { At = at.AddSeconds(1), Match = match with { AccuracyMeters = 18 }, DirectionX = -1 };
            var retained = gate.Evaluate(owner, at.AddSeconds(1), weak, true, true, false);
            check(retained.State == Confidence.Retained && retained.DirectionX == 1 &&
                !gate.Evaluate(owner, at.AddSeconds(2.3), weak, true, true, false).IsVisible,
                $"{provider}: a brief weak fix retains the verified tangent and repeated weak input cannot renew it");
            gate.Reset();
            gate.Evaluate(owner, at, first, true, true, false);
            var sideways = first with { At = at.AddSeconds(1), Match = match with { CourseAlignmentErrorDegrees = 130 } };
            check(gate.Evaluate(owner, at.AddSeconds(1), sideways, true, true, false).State == Confidence.Retained,
                $"{provider}: a single inconsistent course on the accepted corridor is treated as a soft gap");

            var moderate = first with { Match = match with { AccuracyMeters = 8, MatchConfidence = RouteMatchConfidence.Medium } };
            gate.Reset();
            check(gate.Evaluate(owner, at, moderate, true, true, false).State == Confidence.Acquiring &&
                !gate.Evaluate(owner, at.AddSeconds(1), moderate, true, true, false).IsVisible &&
                gate.Evaluate(owner, at.AddSeconds(1), moderate with { At = at.AddSeconds(1) }, true, true, false).IsVisible,
                $"{provider}: weaker qualified corridor evidence needs agreeing independent fixes");

            gate.Reset();
            gate.Evaluate(owner, at, first, true, true, false);
            check(!gate.Evaluate(owner, at.AddMilliseconds(100), first, false, true, false).IsVisible &&
                gate.Evaluate(owner, at.AddMilliseconds(500), first, true, true, false).State == Confidence.Live &&
                gate.Evaluate(owner, at.AddMilliseconds(550), first, true, false, false).State == Confidence.Retained,
                $"{provider}: a missing pose cannot render, while a brief same-owner recovery does not reacquire the route");
            check(!gate.Evaluate(owner with { World = 6 }, at.AddMilliseconds(800), null, true, false, false).IsVisible,
                $"{provider}: a new tracking world cannot retain the prior direction");
            gate.Reset();
            gate.Evaluate(owner, at, first, true, true, false);
            gate.Evaluate(owner, at.AddMilliseconds(100), first, false, true, false);
            check(!gate.Evaluate(owner, at.AddMilliseconds(1400), first, true, true, false).IsVisible,
                $"{provider}: a recovered frame cannot revive the old sample after an extended tracking gap");

            gate.Reset();
            gate.Evaluate(owner, at, first, true, true, false);
            check(!gate.Evaluate(owner, at.AddSeconds(1), first, true, true, true).IsVisible &&
                !gate.Evaluate(owner, at.AddSeconds(1.2), first, true, true, false).IsVisible &&
                gate.Evaluate(owner, at.AddSeconds(2), first with { At = at.AddSeconds(2) }, true, true, false).IsVisible,
                $"{provider}: a hard block clears the cue and requires a fresh sample before resuming");
            var departed = first with { At = at.AddSeconds(3), Match = match with { IsOffRoute = true } };
            check(!gate.Evaluate(owner, at.AddSeconds(3), departed, true, true, false).IsVisible,
                $"{provider}: confirmed off-route evidence clears the cue immediately");

            gate.Reset();
            gate.Evaluate(owner, at, first, true, true, false);
            check(!gate.Evaluate(owner, at.AddSeconds(4.26), first, true, true, false).IsVisible,
                $"{provider}: stale GPS cannot keep the cue visible");

            gate.Reset();
            gate.Evaluate(owner, at, first, true, true, false);
            var sharpTurn = first with { At = at.AddSeconds(1), DirectionX = 0, DirectionZ = -1 };
            check(gate.Evaluate(owner, at.AddSeconds(1), sharpTurn, true, true, false).State == Confidence.Acquiring &&
                !gate.Evaluate(owner, at.AddSeconds(1.9), sharpTurn, true, true, false).IsVisible &&
                gate.Evaluate(owner, at.AddSeconds(2), sharpTurn with { At = at.AddSeconds(2) }, true, true, false)
                    is { State: Confidence.Live, DirectionZ: -1 },
                $"{provider}: a conflicting fresh turn needs another agreeing fix before changing the cue");
        }
    }
}
