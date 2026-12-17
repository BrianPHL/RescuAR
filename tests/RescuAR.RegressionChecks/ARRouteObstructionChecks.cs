using RescuAR.AR;
using System.Numerics;

internal static class ARRouteObstructionChecks
{
    public static void Run(Action<bool, string> check)
    {
        const long interval = 200_000_000;
        var confirmation = new ARRouteObstructionConfirmation();
        confirmation.SetDestination(1);
        confirmation.Observe(interval, ARRouteDepthObservation.Occupied, new Vector2(2, 3));
        confirmation.Observe(interval, ARRouteDepthObservation.Occupied, new Vector2(2, 3));
        check(!confirmation.IsBlocked, "repeat draws of the same depth image cannot confirm an obstruction");
        confirmation.Observe(2 * interval, ARRouteDepthObservation.Occupied, new Vector2(2.1f, 3));
        check(confirmation.IsBlocked, "two distinct depth images with coherent occupancy confirm a hold");

        confirmation.Observe(3 * interval, ARRouteDepthObservation.ObservedWithoutObstruction);
        confirmation.ResetEvidence(); // thermal, tracking, or registration change
        confirmation.Observe(4 * interval, ARRouteDepthObservation.ObservedWithoutObstruction);
        confirmation.Observe(5 * interval, ARRouteDepthObservation.Unknown);
        confirmation.Observe(6 * interval, ARRouteDepthObservation.ObservedWithoutObstruction);
        confirmation.Observe(7 * interval, ARRouteDepthObservation.ObservedWithoutObstruction);
        check(confirmation.IsBlocked, "thermal suspension and unknown observations cannot count toward resuming AR");
        confirmation.Observe(8 * interval, ARRouteDepthObservation.ObservedWithoutObstruction);
        check(!confirmation.IsBlocked, "three fully observed depth images release a confirmed hold");

        confirmation.Observe(9 * interval, ARRouteDepthObservation.Occupied, new Vector2(2, 3));
        confirmation.Observe(10 * interval, ARRouteDepthObservation.Occupied, new Vector2(2, 5));
        check(!confirmation.IsBlocked, "different occupied locations cannot confirm the same obstruction");
        confirmation.Observe(11 * interval, ARRouteDepthObservation.Occupied, new Vector2(2, 5));
        confirmation.SetDestination(1);
        check(confirmation.IsBlocked, "an unchanged trip retains the confirmed hold");
        confirmation.SetDestination(2);
        check(!confirmation.IsBlocked, "a new trip discards the previous obstruction");
    }
}
