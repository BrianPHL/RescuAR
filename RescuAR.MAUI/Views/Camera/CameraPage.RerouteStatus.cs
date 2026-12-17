using RescuAR.Diagnostics;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private sealed record RerouteNotice(RouteResult Route, long Trip, string Text, long ExpiresAt, bool IsAdmission);

    private RerouteNotice? rerouteNotice;
    private (RouteResult Route, long Trip, int Votes, string Stage, string? Reason)? lastRerouteAdmission;

    private void PublishRerouteAdmission(RouteResult route, long trip, OffRouteReroutePolicy.OffRouteDecision offRoute,
        RouteBacktrackingPolicy.BacktrackingDecision backtracking)
    {
        bool movingBack = !offRoute.IsCandidate && backtracking.IsCandidate;
        bool candidate = offRoute.IsCandidate || movingBack;
        int votes = movingBack ? backtracking.ConfirmationCount : offRoute.ConfirmationCount;
        int required = movingBack ? backtracking.RequiredConfirmationCount : offRoute.RequiredConfirmationCount;
        bool confirmed = offRoute.ShouldReroute || backtracking.ShouldReplan;
        string stage = confirmed ? "Confirmed" : candidate ? "Checking" : "Clear";
        string? reason = movingBack ? backtracking.Reason : offRoute.Reason;
        var admission = (route, trip, votes, stage, reason);
        if (lastRerouteAdmission == admission) return;

        lastRerouteAdmission = admission;
        if (candidate || confirmed)
        {
            Volatile.Write(ref rerouteNotice, new RerouteNotice(route, trip,
                confirmed ? "Confirmed change in route. Checking route options…" : "Checking if you left the route…",
                Environment.TickCount64 + 6_000, IsAdmission: true));
            AndroidLog.Info(RerouteLogTag,
                $"NAV_REROUTE_ADMISSION trip={trip}; stage={stage}; confirmation={votes}/{required}; reason='{reason}'.");
        }
        else if (Volatile.Read(ref rerouteNotice) is { IsAdmission: true } notice)
        {
            Interlocked.CompareExchange(ref rerouteNotice, null, notice);
        }
    }

    private void PublishRerouteResultNotice(RouteResult route, long trip, string result)
    {
        string? notice = result switch
        {
            "PositionUncertain" => "Waiting for a reliable position to update the route.",
            "AwaitingRouteConfirmation" => "Checking the proposed route against your position…",
            "NoRoute" or "ReplacementRejected" or "ReplacementAccessUnverified" or "Failed" =>
                "No verified replacement yet. Check the map.",
            _ => null
        };
        Volatile.Write(ref rerouteNotice, notice is null ? null :
            new RerouteNotice(route, trip, notice, Environment.TickCount64 + 10_000, IsAdmission: false));
    }

    private string? GetRerouteNotice(RouteResult route, long trip)
    {
        var notice = Volatile.Read(ref rerouteNotice);
        return notice is not null && ReferenceEquals(notice.Route, route) && notice.Trip == trip &&
            Environment.TickCount64 < notice.ExpiresAt ? notice.Text : null;
    }
}
