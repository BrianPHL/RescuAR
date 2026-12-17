using RescuAR.AR;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Projection;

internal static class ArrivalArrowChecks
{
    private static GeoCoordinate C(double metres) => new(0, metres / 6371008.8 * 180 / Math.PI);
    private static ArHorizontalRoutePoint P(float x, float z, double d) => new(x, z, d);

    public static void Run(Action<bool, string> check)
    {
        Span<ARRouteChevronLayout.Mark> marks = stackalloc ARRouteChevronLayout.Mark[ARRouteChevronLayout.Capacity];
        var straight = new[] { P(3, -2, 0), P(3, -42, 40) };
        int count = ARRouteChevronLayout.Fill(straight, RouteVisualKind.RouteWindow, 0, marks);
        check(count == ARRouteChevronLayout.Capacity && marks[0].Center == P(3, -3.25f, 1.25) &&
            marks[count - 1].Center == P(3, -9.5f, 7.5),
            "chevrons: a long corridor uses a bounded six-mark trail along the mapped line");
        check(ARRouteChevronLayout.TryGetGuidePose(straight, marks[..count], out var pose) &&
            pose.Center.X == 3 && pose.Direction.Y < -0.99f &&
            pose.Center.DistanceFromWindowStartMeters > marks[0].EndProgress &&
            pose.Center.DistanceFromWindowStartMeters < marks[1].Center.DistanceFromWindowStartMeters,
            "chevrons: the pointing guide uses the route tangent and stands in the gap between marks");

        var shifted = new[] { P(3, -3.1f, 0), P(3, -42, 38.9) };
        count = ARRouteChevronLayout.Fill(shifted, RouteVisualKind.RouteWindow, 1.1, marks);
        check(count == ARRouteChevronLayout.Capacity && Math.Abs(marks[0].Center.Z + 4.5f) < 0.001f &&
            Math.Abs(marks[count - 1].Center.Z + 10.75f) < 0.001f,
            "chevrons: advancing progress recycles the rear mark while overlapping marks stay at world positions");

        var corner = new[] { P(0, 0, 0), P(0, -3.75f, 3.75), P(8, -3.75f, 11.75) };
        count = ARRouteChevronLayout.Fill(corner, RouteVisualKind.RouteWindow, 0, marks);
        check(count >= 3 && marks[1].Direction.Y < -0.99f && marks[2].Direction.X > 0.99f &&
            marks[1].EndProgress < 3.75 && marks[2].Center.DistanceFromWindowStartMeters > 3.75 &&
            marks[2].Center == P(1.25f, -3.75f, 5),
            "chevrons: marks on each side of a turn stay on their own leg and skip a mark spanning the corner");

        var guideCorner = new[] { P(0, 0, 0), P(0, -1.875f, 1.875), P(8, -1.875f, 9.875) };
        count = ARRouteChevronLayout.Fill(guideCorner, RouteVisualKind.RouteWindow, 0, marks);
        check(count >= 3 && !ARRouteChevronLayout.TryGetGuidePose(guideCorner, marks[..2], out _) &&
            ARRouteChevronLayout.TryGetGuidePose(guideCorner, marks[..count], out pose) &&
            pose.Center.X > 0 && pose.Center.Z == -1.875f && pose.Direction.X > 0.99f,
            "chevrons: the guide skips the sharp bend and points along the next safe gap");

        var shortAccess = new[] { P(0, 0, 0), P(0, -1.1f, 1.1) };
        count = ARRouteChevronLayout.Fill(shortAccess, RouteVisualKind.ApproachConnector, double.NaN, marks);
        check(count == 1 && marks[0].EndProgress <= 1.1 && marks[0].Center.Z < 0,
            "chevrons: a qualified short connector fits a mark before the supported endpoint");
        float finalMark = marks[0].Center.Z;
        count = ARRouteChevronLayout.Fill(new[] { P(0, -0.2f, 0), P(0, -1.1f, 0.9) },
            RouteVisualKind.RouteWindow, 0.2, marks);
        check(count == 1 && Math.Abs(marks[0].Center.Z - finalMark) < 0.001f,
            "chevrons: a shortened final window holds its last chevron at the mapped endpoint");
        var oneMarkWindow = new[] { P(0, 0, 0), P(0, -1.8f, 1.8) };
        count = ARRouteChevronLayout.Fill(oneMarkWindow, RouteVisualKind.RouteWindow, 0, marks);
        check(count == 1 && ARRouteChevronLayout.TryGetGuidePose(oneMarkWindow, marks[..count], out pose) &&
            pose.Center.DistanceFromWindowStartMeters > 0 && pose.EndProgress < 1.25 - 0.31 &&
            pose.Direction.Y < -0.99f,
            "chevrons: a short mapped window still fits the guide outside its only mark");
        count = ARRouteChevronLayout.Fill(shortAccess, RouteVisualKind.RouteWindow, 0, marks);
        check(count == 1 && !ARRouteChevronLayout.TryGetGuidePose(shortAccess, marks[..count], out _),
            "chevrons: the guide stays hidden where the only mark leaves no room");
        check(ARRouteChevronLayout.Fill(straight, RouteVisualKind.Unavailable, 0, marks) == 0 &&
            ARRouteChevronLayout.Fill(straight, RouteVisualKind.RouteWindow, double.NaN, marks) == 0 &&
            ARRouteChevronLayout.Fill(new[] { P(0, 0, 0), P(float.NaN, -2, 2) }, RouteVisualKind.RouteWindow, 0, marks) == 0 &&
            ARRouteChevronLayout.Fill(new[] { P(0, 0, 0), P(0, -8, 8), P(2, -8, 8) }, RouteVisualKind.RouteWindow, 0, marks) == 0 &&
            ARRouteChevronLayout.Fill(new[] { P(0, 0, 0), P(0, -8, 8), P(0, -3, 3) }, RouteVisualKind.RouteWindow, 0, marks) == 0,
            "chevrons: unavailable, invalid, and reversed windows produce no guidance");

        var at = DateTimeOffset.Parse("2026-10-31T08:00:00Z");
        foreach (double distance in new[] { 75, 61, 34, 15.1 })
            check(!UserArrivalConfirmationPolicy.CanOffer(C(distance), C(0), 4, at, at),
                $"manual arrival: a {distance}m position cannot expose the button or replace turn guidance");
        check(UserArrivalConfirmationPolicy.CanOffer(C(10), C(0), 4, at, at.AddSeconds(4)) &&
            UserArrivalConfirmationPolicy.CanShowNotice(C(10), C(0), 4, at, at.AddSeconds(4)),
            "manual arrival: a fresh precise near-destination position enables the explicit user action and matching notice");
        foreach (double? accuracy in new double?[] { null, 16, 50, double.NaN })
            check(!UserArrivalConfirmationPolicy.CanOffer(C(10), C(0), accuracy, at, at),
                "manual arrival: uncertain accuracy cannot expose the action");
        check(!UserArrivalConfirmationPolicy.CanOffer(C(10), C(0), 4, at, at.AddSeconds(6)) &&
            !UserArrivalConfirmationPolicy.CanShowNotice(C(10), C(0), 4, at, at.AddSeconds(6)) &&
            !UserArrivalConfirmationPolicy.CanOffer(C(10), C(0), 4, at.AddSeconds(3), at) &&
            !UserArrivalConfirmationPolicy.CanOffer(C(10), C(0), 4, at, at, majorRoadBarrier: true) &&
            !UserArrivalConfirmationPolicy.CanOffer(C(10), C(0), 4, at, at, observationHeld: true),
            "manual arrival: stale/future, held and separated-by-major-road fixes remain ineligible");

        var arrival = new SafeZoneConfirmationService();
        SafeZoneConfirmationService.SafeZoneDecision Observe(double distance, double seconds,
            double accuracy = 4, bool barrier = false, long trip = 1) => arrival.Evaluate(C(distance), C(0),
                30, accuracy, 0, at.AddSeconds(seconds), barrier, at.AddSeconds(seconds), trip);
        check(!Observe(61, 0).IsCandidate && !Observe(34, 3).IsConfirmed,
            "automatic arrival: route-end progress alone cannot confirm a distant destination");
        check(!Observe(10, 6).IsConfirmed && !Observe(10, 6).IsConfirmed && !Observe(10, 8).IsConfirmed &&
            Observe(10, 9).IsConfirmed,
            "automatic arrival: distinct accurate fixes and the existing three-second duration still confirm valid vicinity");
        check(!Observe(10, 10, trip: 2).IsConfirmed && !Observe(10, 13, barrier: true, trip: 2).IsConfirmed,
            "automatic arrival: a new destination trip and a mapped crossing cannot inherit a previous confirmation");
    }
}
