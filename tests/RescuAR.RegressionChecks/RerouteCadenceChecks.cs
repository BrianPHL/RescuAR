using RescuAR.Navigation.Progress;

internal static class RerouteCadenceChecks
{
    public static void Run(Action<bool, string> check)
    {
        var now = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        var far = new RouteProgressTracker.RouteProgressUpdate(false, true, false, 0, 0, 0, 200,
            60, 6, default, default, string.Empty, 22, RouteMatchConfidence.Low, 60, 60);
        var adjacent = far with { CrossTrackErrorMeters = 29, NearestRouteDistanceMeters = 29,
            MatchConfidence = RouteMatchConfidence.Medium };
        var onRoute = adjacent with { IsAccepted = true, IsOffRoute = false, CrossTrackErrorMeters = 3,
            NearestRouteDistanceMeters = 3 };
        var policy = new OffRouteReroutePolicy();

        OffRouteReroutePolicy.OffRouteDecision? Observe(RouteProgressTracker.RouteProgressUpdate match,
            double seconds, bool scheduled = false, bool eligible = true, bool near = false) =>
            policy.EvaluateReliableFix(match, now.AddSeconds(seconds), scheduled, eligible, near);

        check(Observe(far, 0, scheduled: true) is { ConfirmationCount: 1, ShouldReroute: false } &&
            Observe(far, 0) is { ShouldReroute: false } && Observe(far, 0.5) is { ConfirmationCount: 1 } &&
            Observe(far, 1.1) is { ConfirmationCount: 2, ShouldReroute: false } &&
            Observe(far, 2.2) is { ShouldReroute: false } && Observe(far, 3.3) is { ShouldReroute: true },
            "Clear whole-route departure qualifies before three scheduled assessments using distinct, spaced GPS fixes");
        policy.MarkRerouteCompleted(now.AddSeconds(3.4));
        check(Observe(far, 7) is { ConfirmationCount: 0, ShouldReroute: false } &&
            Observe(far, 22) is { ConfirmationCount: 0, ShouldReroute: false } &&
            Observe(far, 24) is { ConfirmationCount: 1, ShouldReroute: false },
            "Early route departure cannot bypass the post-reroute cooldown or carry votes from it");

        policy.Reset();
        check(Observe(adjacent, 0, scheduled: true) is { ConfirmationCount: 1 } &&
            Observe(adjacent, 1) is null && Observe(adjacent, 2) is null &&
            Observe(adjacent, 3, scheduled: true) is { ConfirmationCount: 2, ShouldReroute: false } &&
            Observe(adjacent, 6, scheduled: true) is { ShouldReroute: true },
            "A nearby or parallel corridor still requires three scheduled assessments");

        policy.Reset();
        _ = Observe(far, 0, scheduled: true);
        _ = Observe(far, 1.5);
        check(Observe(onRoute, 2) is { ConfirmationCount: 0, IsCandidate: false } &&
            Observe(far, 3.1) is { ConfirmationCount: 1, ShouldReroute: false },
            "An accepted on-route fix promptly revokes departure evidence");

        policy.Reset();
        _ = Observe(far, 0, scheduled: true);
        _ = Observe(far, 1.5);
        check(Observe(far, 3, near: true) is { ConfirmationCount: 0, IsCandidate: false } &&
            Observe(far, 4) is { ConfirmationCount: 1, ShouldReroute: false } &&
            Observe(far with { AccuracyMeters = 20 }, 5.5) is null &&
            Observe(far, 7) is { ConfirmationCount: 1, ShouldReroute: false } &&
            Observe(far, 8.5, eligible: false) is null &&
            Observe(far, 10) is { ConfirmationCount: 1, ShouldReroute: false } &&
            Observe(far, 16) is { ConfirmationCount: 1, ShouldReroute: false },
            "Destination holds, weak/rejected fixes, and gaps break early departure confirmation");
    }
}
