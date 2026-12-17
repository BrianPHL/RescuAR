using RescuAR.AR;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;

internal static class NavigationPipelineChecks
{
    private static GeoCoordinate C(double east) => new(14.644778,
        121.095031 + east / (6371008.8 * Math.Cos(14.644778 * Math.PI / 180)) * 180 / Math.PI);
    private static RouteBacktrackingPolicy.TrackedMotion M(float x, long epoch = 1) => new(x, 0, 0, 1, 1, epoch);

    public static void Run(Action<bool, string> check)
    {
        foreach (string algorithm in new[] { "AStar", "MLD (Railway OSRM)" })
        {
            var route = new RouteResult(new[] { new RoutePoint(C(0), 0), new RoutePoint(C(250), 250) }, 250, algorithm);
            var policy = new RouteProgressMotionPolicy();
            var at = DateTimeOffset.UtcNow;
            double Filter(double x, double progress, int seconds, RouteBacktrackingPolicy.TrackedMotion? motion,
                out bool held, double accuracy = 7) => policy.Filter(route, C(x), accuracy, at.AddSeconds(seconds),
                    10, progress, motion, out held);
            check(Filter(0, 10, 0, M(0), out _) == 10, $"{algorithm}: trip distance establishes its own fixed motion anchor");
            for (int i = 1; i <= 16; i++)
                check(Filter(8 * Math.Sin(i), i % 2 == 0 ? 4 : 19, i * 5, M((i % 3) * .1f), out bool held) == 10 && held,
                    $"{algorithm}: stationary sample {i} cannot ratchet or reverse trip distance");
            check(Filter(3, 13, 85, M(3), out bool walking) == 13 && !walking,
                $"{algorithm}: accumulated physical walking releases the distance hold");
            check(Filter(3, 40, 85, M(4), out bool duplicate) == 10 && duplicate,
                $"{algorithm}: duplicate acquisitions cannot alter trip distance");
            policy.Reset();
            Filter(0, 10, 0, null, out _);
            check(Filter(7, 18, 5, null, out bool gpsNoise) == 10 && gpsNoise,
                $"{algorithm}: GPS-only displacement inside combined accuracy is held");
            check(Filter(8, 19, 10, null, out bool repeated) == 10 && repeated,
                $"{algorithm}: GPS-only holds retain the original anchor rather than accumulating noise");
            check(Filter(15, 25, 15, null, out bool moved) == 25 && !moved,
                $"{algorithm}: GPS-only movement outside uncertainty remains usable");
            policy.Reset(); Filter(0, 10, 0, null, out _);
            Filter(0, 10, 5, M(0), out _);
            check(Filter(1, 13, 10, M(3), out bool acquired) == 13 && !acquired,
                $"{algorithm}: acquiring AR motion does not leave distance stuck behind GPS uncertainty");
            check(Filter(1, 50, 15, M(3), out bool bad, double.NaN) == 10 && bad,
                $"{algorithm}: invalid accuracy cannot change trip distance");
            policy.Reset();
            policy.Filter(route, C(0), 6.5, at, 20.757, 20.757, M(0), out _);
            double capturedForward = policy.Filter(route, C(-9.926), 14.07, at.AddMilliseconds(4449),
                20.757, 30.816, new(.036f, -.026f, 0, 1, 1, 1), out bool forwardHeld);
            check(forwardHeld && capturedForward == 20.757,
                $"{algorithm}: captured 10.059m forward jump with 4.4cm camera movement is held");
            policy.Reset();
            policy.Filter(route, C(0), 6.5, at, 30.816, 30.816, M(0), out _);
            double capturedBackward = policy.Filter(route, C(3.328), 6, at.AddMilliseconds(3708),
                30.816, 27.816, new(.141f, -.082f, 0, 1, 1, 1), out bool backwardHeld);
            check(backwardHeld && capturedBackward == 30.816,
                $"{algorithm}: captured 3m backward correction with 16.3cm camera movement is held");
            CheckGpsReferenceRecovery(route, at, check);
            ARRouteBridge.Clear();
            var guidance = new PedestrianTurnGuidanceService().Evaluate(route, 10, 0);
            check(guidance.IsAvailable && Math.Abs(guidance.RemainingRouteMeters - 240) < .1,
                $"{algorithm}: geographic text remains available without an AR window");
        }
    }

    private static void CheckGpsReferenceRecovery(RouteResult route, DateTimeOffset at, Action<bool, string> check)
    {
        var policy = new RouteProgressMotionPolicy();
        var algorithm = route.Algorithm;
        double Observe(double east, double accuracy, int seconds, double previous, double target,
            double crossTrack = 1, RouteMatchConfidence confidence = RouteMatchConfidence.High)
        {
            var coordinate = C(east);
            var matched = new RouteProgressTracker.RouteProgressUpdate(true, false, false, 0, east,
                east, route.TotalDistanceMeters - east, crossTrack, accuracy, coordinate, coordinate,
                string.Empty, 15, confidence, double.NaN);
            return policy.Filter(route, coordinate, accuracy, at.AddSeconds(seconds), previous, target,
                motion: null, out _, match: matched);
        }

        Observe(0, 23.5, 0, 0, 0);
        check(Observe(4, 2, 1, 0, 4) == 0 && Observe(4.1, 2, 2, 0, 4.1) == 0 &&
            Observe(4.2, 2, 2, 0, 4.2) == 0 &&
            Observe(4, 2, 3, 0, 4) == 0 &&
            policy.LastReferenceDecision == RouteProgressMotionPolicy.ReferenceDecision.Refined,
            $"{algorithm}: three distinct precise fixes replace a coarse reference without advancing distance");

        check(Observe(4.5, 1, 4, 0, 4.5) == 0 && Observe(4.4, 1, 5, 0, 4.4) == 0 &&
            Observe(14, 1, 8, 0, 14) == 0 && Observe(4.4, 1, 9, 0, 4.4) == 0 &&
            Observe(9, 1, 11, 0, 9, crossTrack: 7) == 0 &&
            Observe(9.5, 1, 12, 0, 9.5, confidence: RouteMatchConfidence.Medium) == 0,
            $"{algorithm}: stationary jitter, a single GPS jump and an ambiguous parallel match stay held");

        check(Observe(9, 1, 13, 0, 9) == 0 &&
            Math.Abs(Observe(10, 1, 14, 0, 10) - 6) < 0.001 &&
            policy.LastReferenceDecision == RouteProgressMotionPolicy.ReferenceDecision.MovementConfirmed,
            $"{algorithm}: corroborated walking releases the hold without backfilling the old estimate");

        policy.Reset();
        Observe(12, 23.5, 0, 10, 10);
        Observe(12, 2, 1, 10, 12);
        Observe(12, 2, 2, 10, 12);
        Observe(12, 2, 3, 10, 12);
        check(Observe(8, 1, 5, 10, 14) == 10 &&
            Observe(7, 1, 6, 10, 15) == 10 &&
            Math.Abs(Observe(6, 1, 7, 10, 4) - 4) < 0.001,
            $"{algorithm}: inferred reverse motion cannot credit forward progress and a qualified correction stays bounded");

        policy.Reset();
        Observe(0, 23.5, 0, 0, 0);
        Observe(4, 2, 1, 0, 4);
        Observe(4, 2, 2, 0, 4);
        Observe(4, 2, 3, 0, 4);
        check(Observe(30, 7, 40, 0, 6, confidence: RouteMatchConfidence.Medium) == 6,
            $"{algorithm}: after a late accuracy drop, movement outside the original uncertainty still advances");
    }
}
