using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Projection;

internal static class PresentedRouteCueChecks
{
    private enum Cue { Straight, Left, Right }

    public static void Run(Action<bool, string> check)
    {
        var confirmation = new PresentedRouteCueConfirmation<Cue>();
        check(!confirmation.Observe(10, 100, Cue.Left) &&
            !confirmation.Observe(10, 100, Cue.Left) &&
            confirmation.Observe(10, 101, Cue.Left),
            "multiple UI callbacks for one presented camera frame cannot confirm a directional cue");
        check(!confirmation.Observe(10, 102, Cue.Right) &&
            !confirmation.Observe(10, 101, Cue.Left) &&
            confirmation.Observe(10, 103, Cue.Right),
            "a changed cue requires fresh support and an old presentation cannot vote");
        check(!confirmation.Observe(11, 104, Cue.Right) &&
            !confirmation.Observe(10, 105, Cue.Right) &&
            confirmation.Observe(11, 106, Cue.Right),
            "replacement windows cannot inherit the previous window's cue confirmation");
        confirmation.Reset();
        check(!confirmation.Observe(11, 106, Cue.Right),
            "losing qualified presentation clears directional cue confirmation");

        const long oneFrame = 33_000_000;
        const long stable = 750_000_000;
        var pacedConfirmation = new PresentedRouteCueConfirmation<Cue>(stable);
        check(!pacedConfirmation.Observe(20, oneFrame, Cue.Straight) &&
            !pacedConfirmation.Observe(21, oneFrame, Cue.Straight, continueAcrossWindow: true) &&
            !pacedConfirmation.Observe(21, 2 * oneFrame, Cue.Straight, continueAcrossWindow: true) &&
            pacedConfirmation.Observe(22, oneFrame + stable, Cue.Straight, continueAcrossWindow: true),
            "rolling windows can confirm the same maneuver only after distinct frames and sufficient dwell time");
        check(!pacedConfirmation.Observe(22, 2 * oneFrame + stable, Cue.Right, continueAcrossWindow: true) &&
            !pacedConfirmation.Observe(22, 3 * oneFrame + stable, Cue.Straight, continueAcrossWindow: true) &&
            !pacedConfirmation.Observe(23, 3 * oneFrame + 2 * stable, Cue.Straight),
            "a changed maneuver or unrelated window returns to unconfirmed geographic guidance");

        ArHorizontalRoutePoint[] shortCorner = [new(0, 0, 0), new(0, -2, 2), new(2, -2, 4)];
        var turns = new PedestrianTurnGuidanceService();
        var visibleTurn = turns.EvaluateVisibleRoute(shortCorner, enabledPointCount: 3);
        check(visibleTurn.Instruction == PedestrianTurnGuidanceService.TurnInstruction.Right &&
            visibleTurn.DistanceToTurnMeters == 2 && visibleTurn.VisibleHorizonMeters == 4,
            "a short bend between regular maneuver samples is still reported from drawn geometry");
        var hiddenTurn = turns.EvaluateVisibleRoute(shortCorner, enabledPointCount: 2);
        check(hiddenTurn.Instruction == PedestrianTurnGuidanceService.TurnInstruction.Continue &&
            hiddenTurn.VisibleHorizonMeters == 2 &&
            !turns.EvaluateVisibleRoute(shortCorner, enabledPointCount: 1).IsAvailable,
            "occluded route points contribute neither a maneuver nor displayed horizon");
    }
}
