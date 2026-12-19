using RescuAR.Navigation.Timing;
using RescuAR.Diagnostics;
using RescuAR.AR;
using RescuAR.MAUI.Services.Location;
using RescuAR.Navigation.Data;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Hazards;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;
using RescuAR.Navigation.State;
#if ANDROID
using RescuAR.MAUI.Platforms.Android.Services;
#endif

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private long arrivalSessionGeneration;
    private bool userArrivalPromptOpen;
    private ArrivalCompletion arrivalCompletion;
    private long observedDestinationVersion = -1;
    private long activeDestinationVersion;
    private string arrivalNoticeCategory = "HIDDEN";
    private readonly ArrivalGuidancePolicy arrivalGuidance = new();
    private readonly AutomaticArrivalPolicy automaticArrival = new();
    private static readonly Lazy<Task<VerifiedArrivalEntranceCatalog>> verifiedEntranceCatalog =
        new(() => Task.Run(LoadVerifiedEntranceCatalogAsync));
    private AutomaticArrivalCandidate? automaticArrivalCandidate;
    private AutomaticArrivalPolicy.Status automaticArrivalStatus;
    private ArrivalAccessReading? lastArrivalAccessReading;
    private volatile ArrivalCard arrivalCardAtLastObservation;
    private CancellationTokenSource? arrivalSpeechCancellation;
    private CancellationTokenSource? automaticArrivalSpeechCancellation;
    private long? failedArrivalSpeechTrip;
    private const string ArrivalCueTitle = "You appear to be at your destination";
    private const string EntranceReminderTitle = "Check the destination entrance";
    private const string ArrivalCueDetail = "Confirm when you’re at the entrance.";
    private ArrivalCard visibleArrivalCard;

    private enum ArrivalCard { None, CloseCue, EntranceReminder }
    private enum ArrivalCompletion { None, UserReported, VerifiedEntrance }

    private sealed record AutomaticArrivalCandidate(long Session, RouteResult Route, VerifiedArrivalEntrance Entrance,
        LocationReading Reading, SafeZoneConfirmationService.SafeZoneDecision Decision);
    private readonly record struct ArrivalAccessReading(long Trip, ArrivalGuidancePolicy.Observation Reading, bool Blocked);

    private string ArrivalStatusSource => safeZoneConfirmed ? CompletionSource(arrivalCompletion) :
        lastSafeZoneDecision.IsConfirmed && !lastSafeZoneDecision.IsObservationHeld
            ? "GPS_VICINITY_GUIDANCE_ACTIVE" : "UNCONFIRMED";

    private static string CompletionSource(ArrivalCompletion completion) => completion switch
    {
        ArrivalCompletion.UserReported => "USER_REPORTED",
        ArrivalCompletion.VerifiedEntrance => "VERIFIED_ENTRANCE",
        _ => "UNCONFIRMED"
    };

    private static async Task<VerifiedArrivalEntranceCatalog> LoadVerifiedEntranceCatalogAsync()
    {
        try
        {
            using var stream = await FileSystem.OpenAppPackageFileAsync("verified-arrival-entrances.json").ConfigureAwait(false);
            return VerifiedArrivalEntranceCatalog.Read(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AndroidLog.Warn(SafeZoneLogTag, "Verified entrance catalog unavailable. Manual arrival remains available.");
            return VerifiedArrivalEntranceCatalog.Empty;
        }
    }

    private SafeZoneConfirmationService.SafeZoneDecision EvaluateArrivalReading(LocationReading reading,
        RescuAR.Navigation.Models.GeoCoordinate destination, double radius, double remaining,
        bool majorRoadBarrier, long trip, bool geographicHeld = false)
    {
        lock (routeProgressFusionSync)
        {
            var selectedDestination = NavigationDestinationBridge.Current;
            if (!selectedDestination.IsAvailable || selectedDestination.Version != trip)
                return SafeZoneConfirmationService.SafeZoneDecision.Unavailable;
            var evaluatedAt = NavigationClock.UtcNow;
            var observation = new ArrivalGuidancePolicy.Observation(reading.Coordinate, reading.AccuracyMeters,
                reading.Provider, reading.ObservationTime);
            var decision = arrivalGuidance.Evaluate(_safeZoneConfirmationService, observation,
                destination, radius, remaining, evaluatedAt, trip, majorRoadBarrier, geographicHeld);
            if (destination == selectedDestination.Coordinate &&
                arrivalGuidance.GetConfirmationObservation(trip, destination) == observation)
                lastArrivalAccessReading = new(trip, observation, majorRoadBarrier);
            arrivalCardAtLastObservation = ReadArrivalCardEvidence(selectedDestination, evaluatedAt);
            LogReplayArrivalObservation(reading, destination, radius, remaining, majorRoadBarrier,
                trip, geographicHeld, decision, evaluatedAt);
            return decision;
        }
    }

    // Called by the GPS progress worker while it owns routeProgressFusionSync.
    private void EvaluateAutomaticArrival(RouteResult route, LocationReading reading, RoadGraph? arrivalGraph,
        long trip, RouteProgressTracker.RouteProgressUpdate match, double committedRemainingMeters,
        bool geographicHeld, bool rerouteRequested)
    {
        automaticArrivalCandidate = null;
        var destination = NavigationDestinationBridge.Current;
        if (destination.Version != trip || string.IsNullOrWhiteSpace(destination.FacilityId)) return;
        var catalog = verifiedEntranceCatalog.Value;
        if (!catalog.IsCompletedSuccessfully) return;
        var entrance = catalog.Result.Find(destination.FacilityId, route.Provenance.DatasetId);
        var observation = new ArrivalGuidancePolicy.Observation(reading.Coordinate, reading.AccuracyMeters,
            reading.Provider, reading.ObservationTime);
        var now = NavigationClock.UtcNow;
        bool geographicallyQualified = !geographicHeld && arrivalGuidance.LastEvidence.IsAccepted &&
            arrivalGuidance.GetConfirmationObservation(trip, destination.Coordinate) == observation;
        bool usableMatch = match.IsAccepted && !match.IsOffRoute && match.MatchConfidence >= RouteMatchConfidence.Medium &&
            !_gpsPdrFusionPolicy.IsRouteIdentitySuspended;
        bool hold = entrance is null || arrivalGraph is null || route.Provenance.DatasetId != NavigationDataBootstrap.DatasetId ||
            !geographicallyQualified || rerouteRequested || !usableMatch ||
            reading.Coordinate.DistanceTo(entrance.Entrance) > entrance.ApproachLengthMeters + 6 ||
            !CanUseArrivalCue(destination) || !IsVerifiedEntranceAccessClear(arrivalGraph, reading, entrance);

        var status = automaticArrival.Observe(trip, route, entrance, observation, now,
            committedRemainingMeters, usableMatch, hold);
        if (automaticArrivalStatus != status)
        {
            automaticArrivalStatus = status;
            LogAutomaticArrivalState("state", trip, status, committedRemainingMeters, reading.AccuracyMeters);
        }
        if (status != AutomaticArrivalPolicy.Status.Ready || entrance is null) return;
        automaticArrivalCandidate = new AutomaticArrivalCandidate(Interlocked.Read(ref arrivalSessionGeneration),
            route, entrance, reading, new SafeZoneConfirmationService.SafeZoneDecision(
                IsAvailable: true, IsCandidate: false, IsConfirmed: true,
                ConfirmationCount: 0, RequiredConfirmationCount: 0,
                DistanceToDestinationMeters: reading.Coordinate.DistanceTo(entrance.Entrance),
                ArrivalRadiusMeters: AutomaticArrivalPolicy.EntranceRadiusMeters,
                RemainingRouteMeters: committedRemainingMeters,
                MaximumRemainingRouteMeters: AutomaticArrivalPolicy.MaximumRemainingRouteMeters,
                AccuracyMeters: reading.AccuracyMeters, ObservedAt: reading.ObservationTime,
                Reason: "Measured approach and dwell at a verified pedestrian entrance.", DestinationVersion: trip));
    }

    // The arrival handler calls this on the UI thread. No location or routing request is started here.
    private bool TryTakeAutomaticArrival(NavigationDestinationBridge.DestinationSnapshot destination,
        DateTimeOffset observedAt, out SafeZoneConfirmationService.SafeZoneDecision decision)
    {
        lock (routeProgressFusionSync)
        {
            decision = default;
            if (automaticArrivalCandidate is not { } candidate || candidate.Decision.DestinationVersion != destination.Version ||
                candidate.Reading.ObservationTime != observedAt) return false;
            automaticArrivalCandidate = null;
            var now = NavigationClock.UtcNow;
            var age = now - candidate.Reading.ObservationTime;
            if (candidate.Session != Interlocked.Read(ref arrivalSessionGeneration) ||
                !ReferenceEquals(candidate.Route, activeRoute) || latestRouteStartupReading != candidate.Reading ||
                !CanUseArrivalCue(destination) || age < TimeSpan.Zero || age > UserArrivalConfirmationPolicy.MaximumFixAge ||
                arrivalRoadGraph is not { } graph || !IsVerifiedEntranceAccessClear(graph, candidate.Reading, candidate.Entrance))
            {
                automaticArrival.Reset();
                LogAutomaticArrivalState("cancelled", destination.Version, automaticArrivalStatus,
                    candidate.Decision.RemainingRouteMeters, candidate.Reading.AccuracyMeters);
                automaticArrivalStatus = AutomaticArrivalPolicy.Status.AwaitingApproach;
                return false;
            }
            decision = candidate.Decision;
            return true;
        }
    }

    private bool IsVerifiedEntranceAccessClear(RoadGraph graph, LocationReading reading, VerifiedArrivalEntrance entrance)
    {
        if (graph.AccessCrossesMajorRoad(reading.Coordinate, entrance.Entrance) ||
            graph.AccessCrossesMajorRoad(entrance.ApproachStart, entrance.Entrance)) return false;
        foreach (var hazard in _hazardReroutingService.GetRouteHazards())
        {
            if (RouteHazardGeometry.DistancePointToSegmentMeters(hazard.Coordinate, reading.Coordinate,
                    entrance.Entrance).DistanceMeters <= hazard.RadiusMeters + reading.AccuracyMeters.GetValueOrDefault() ||
                RouteHazardGeometry.DistancePointToSegmentMeters(hazard.Coordinate, entrance.ApproachStart,
                    entrance.Entrance).DistanceMeters <= hazard.RadiusMeters + entrance.ClearHalfWidthMeters) return false;
        }
        return true;
    }

    private static void LogAutomaticArrivalState(string phase, long trip,
        AutomaticArrivalPolicy.Status status, double remainingMeters, double? accuracyMeters)
    {
        AndroidLog.Info(SafeZoneLogTag, $"NAV_ARRIVAL_AUTO phase={phase}; trip={trip}; status={status}; " +
            $"remaining={remainingMeters:F1}m; accuracy={accuracyMeters:F1}m.");
#if RESCUAR_DIAGNOSTICS
        NavigationReplayCapture.Record($"arrival.auto.{phase}", new { trip, status = status.ToString(), remainingMeters,
            accuracyMeters, evaluatedAtUtc = NavigationClock.UtcNow });
#endif
    }

    private ArrivalGuidancePolicy.Observation? GetQualifiedArrivalReading(
        NavigationDestinationBridge.DestinationSnapshot destination)
    {
        lock (routeProgressFusionSync)
            return arrivalGuidance.GetConfirmationObservation(destination.Version, destination.Coordinate);
    }

    private void ResetArrivalEvidence()
    {
        lock (routeProgressFusionSync)
        {
            arrivalGuidance.Reset();
            automaticArrival.Reset();
            automaticArrivalCandidate = null;
            automaticArrivalStatus = AutomaticArrivalPolicy.Status.NoVerifiedEntrance;
            lastArrivalAccessReading = null;
            arrivalCardAtLastObservation = ArrivalCard.None;
        }
        automaticArrivalSpeechCancellation?.Cancel();
    }

    private bool HasArrivalNoticePriority()
    {
        var destination = NavigationDestinationBridge.Current;
        if (!pageIsVisible || cameraMapWindowStopped || safeZoneConfirmed || emergencyAdvisoryVisible || !destination.IsAvailable ||
            activeDestinationVersion != destination.Version ||
            GetQualifiedArrivalReading(destination) is not { } reading) return false;
        TimeSpan age = NavigationClock.UtcNow - reading.ObservedAt;
        return age >= TimeSpan.FromSeconds(-2) && age <= UserArrivalConfirmationPolicy.MaximumFixAge &&
            reading.Coordinate.DistanceTo(destination.Coordinate) <=
                Math.Min(destination.SafeZoneRadiusMeters, SafeZoneConfirmationService.MaximumAutomaticConfirmationRadiusMeters);
    }

    private void SetTurnGuidanceVisible(bool visible) =>
        turnGuidancePanel.IsVisible = visible && !routeHazardBlocksGuidance;

    private bool CanOfferUserArrival() =>
        TryGetUserArrivalReading(NavigationDestinationBridge.Current, out _);

    private bool CanUseArrivalCue(NavigationDestinationBridge.DestinationSnapshot destination)
    {
        if (!pageIsVisible || cameraMapWindowStopped || safeZoneConfirmed || emergencyAdvisoryVisible ||
            currentCameraModuleView == CameraModuleViewMode.FloodDepth || !destination.IsAvailable ||
            activeDestinationVersion != destination.Version || activeDestinationCoordinate != destination.Coordinate ||
            _activeRouteUsesCustom2DOrigin || dynamicRerouteInProgress ||
            routeHazardBlocksGuidance) return false;
#if RESCUAR_DIAGNOSTICS
        if (currentCameraModuleView == CameraModuleViewMode.ArCamera &&
            ARRouteRenderer.CurrentRoadDiagnosticPlacement.Active) return false;
#endif
        return !RouteHazardGeometry.IsDestinationExcluded(destination.Coordinate, _hazardReroutingService.GetRouteHazards());
    }

    private ArrivalCard GetArrivalCard(NavigationDestinationBridge.DestinationSnapshot destination,
        DateTimeOffset now)
    {
        lock (routeProgressFusionSync)
        {
            ArrivalCard card = ReadArrivalCardEvidence(destination, now);
            return card != ArrivalCard.None && CanUseArrivalCue(destination) &&
                TryGetUserArrivalReading(destination, out _) ? card : ArrivalCard.None;
        }
    }

    private ArrivalCard ReadArrivalCardEvidence(NavigationDestinationBridge.DestinationSnapshot destination, DateTimeOffset now)
    {
        if (arrivalGuidance.HasArrivalCue(destination.Version, destination.Coordinate, now))
            return ArrivalCard.CloseCue;
        return arrivalGuidance.HasEntranceReminder(destination.Version, destination.Coordinate, now) ||
            HasActionableFinalApproach(destination, now) ? ArrivalCard.EntranceReminder : ArrivalCard.None;
    }

    private bool HasActionableFinalApproach(NavigationDestinationBridge.DestinationSnapshot destination, DateTimeOffset now)
    {
        var progress = _routeProgressTracker.Current;
        if (activeRoute is not { } route || !progress.HasRoute || !progress.HasProgress ||
            !HasCurrentGuidancePosition(progress, now) || !double.IsFinite(progress.RemainingMeters) ||
            progress.RemainingMeters < 0 || progress.RemainingMeters > UserArrivalConfirmationPolicy.MaximumDistanceMeters ||
            DestinationAccessPolicy.GetUnmappedGapMeters(route, destination.Coordinate) is not null ||
            ARCameraSpatialController.GetRouteObstruction(destination.Version).BlocksGuidance ||
            !TryGetUserArrivalReading(destination, out _)) return false;

        // A qualified manual action can share the maneuver card when the only
        // remaining instruction is the final approach. Keep real turns visible.
        var guidance = _turnGuidanceService.Evaluate(route, progress.CommittedProgressMeters, progress.SegmentIndex);
        return guidance.IsAvailable && guidance.Instruction is
            PedestrianTurnGuidanceService.TurnInstruction.Continue or PedestrianTurnGuidanceService.TurnInstruction.Arrive;
    }

    private bool TryShowArrivalCue(ArrivalCard card)
    {
        bool changed = visibleArrivalCard != card;
        visibleArrivalCard = card;
        if (card != ArrivalCard.CloseCue && arrivalSpeechCancellation is not null &&
            (arrivalCardAtLastObservation != ArrivalCard.CloseCue || !CanUseArrivalCue(NavigationDestinationBridge.Current)))
            CancelArrivalAnnouncement();
        if (card == ArrivalCard.None) return false;

        if (changed)
        {
            CancelCameraInstructionSpeech();
            SetTurnGuidanceStyle(correctiveGuidance: false);
        }

        SetGuidanceImage(turnDirectionIconLabel, card == ArrivalCard.CloseCue ? "lucide_circle_check_big_teal.png" : "lucide_map_teal.png");
        SetLabelText(turnInstructionLabel, card == ArrivalCard.CloseCue ? ArrivalCueTitle : EntranceReminderTitle);
        var progress = _routeProgressTracker.Current;
        SetLabelText(turnDistanceLabel, progress.HasRoute && progress.HasProgress &&
            HasCurrentGuidancePosition(progress, NavigationClock.UtcNow) &&
            progress.RemainingMeters is >= 0.5 and <= UserArrivalConfirmationPolicy.MaximumDistanceMeters
            ? $"~{progress.RemainingMeters:0} m on route · {ArrivalCueDetail}"
            : ArrivalCueDetail);
        SetTurnGuidanceVisible(true);
        if (card == ArrivalCard.CloseCue && !_isVoiceMuted && !userArrivalPromptOpen)
            _ = AnnounceArrivalAsync();
        return true;
    }

    private async Task AnnounceArrivalAsync()
    {
        var destination = NavigationDestinationBridge.Current;
        var now = NavigationClock.UtcNow;
        lock (routeProgressFusionSync)
        {
            if (_isVoiceMuted || userArrivalPromptOpen || arrivalSpeechCancellation is not null ||
                failedArrivalSpeechTrip == destination.Version || GetArrivalCard(destination, now) != ArrivalCard.CloseCue ||
                NavigationDestinationBridge.Current != destination ||
                !arrivalGuidance.CanClaimAnnouncement(destination.Version, destination.Coordinate, now, !_isVoiceMuted))
                return;
        }

        CancelCameraInstructionSpeech();
        var cancellation = new CancellationTokenSource();
        arrivalSpeechCancellation = cancellation;
        var token = cancellation.Token;
        string utteranceId = Guid.NewGuid().ToString("N");
        bool queued = false;
        bool claimed = false;
        bool failed = false;
        try
        {
            LogArrivalSpeech("requested");
#if ANDROID
            await AndroidCameraSpeech.SpeakAsync($"{ArrivalCueTitle}. {ArrivalCueDetail}", utteranceId,
                token, LogArrivalSpeech,
                () => MainThread.InvokeOnMainThreadAsync(() =>
                {
                    var currentTime = NavigationClock.UtcNow;
                    lock (routeProgressFusionSync)
                    {
                        claimed = !token.IsCancellationRequested && !_isVoiceMuted && !userArrivalPromptOpen &&
                            GetArrivalCard(destination, currentTime) == ArrivalCard.CloseCue &&
                            arrivalGuidance.TryClaimAnnouncement(destination.Version, destination.Coordinate, currentTime, voiceEnabled: true);
                        if (claimed) LogReplayArrivalCue(destination.Version, currentTime, utteranceId);
                        return claimed;
                    }
                }));
#else
            lock (routeProgressFusionSync)
                claimed = arrivalGuidance.TryClaimAnnouncement(destination.Version, destination.Coordinate, now, voiceEnabled: true);
            if (!claimed) return;
            LogReplayArrivalCue(destination.Version, now, utteranceId);
            await TextToSpeech.Default.SpeakAsync($"{ArrivalCueTitle}. {ArrivalCueDetail}", cancelToken: token);
            queued = true;
            LogArrivalSpeech(cancellation.IsCancellationRequested ? "cancelled" : "provider_returned");
#endif
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            LogArrivalSpeech("cancelled");
        }
        catch (Exception exception)
        {
            LogArrivalSpeech("error", exception.GetType().Name);
        }
        finally
        {
            if (claimed && !queued)
                lock (routeProgressFusionSync) arrivalGuidance.ReleaseUnqueuedAnnouncement(destination.Version);
            if (failed) failedArrivalSpeechTrip = destination.Version;
            if (ReferenceEquals(arrivalSpeechCancellation, cancellation)) arrivalSpeechCancellation = null;
            cancellation.Dispose();
        }

        void LogArrivalSpeech(string phase, string? detail = null)
        {
            if (phase == "queued") queued = true;
            if (phase == "error") failed = true;
            string message = $"NAV_ARRIVAL_SPEECH trip={destination.Version}; id={utteranceId}; phase={phase}; detail={detail ?? "none"}.";
            if (phase == "error") AndroidLog.Warn(SafeZoneLogTag, message);
            else AndroidLog.Info(SafeZoneLogTag, message);
            LogReplayArrivalSpeech(destination.Version, utteranceId, phase, detail);
        }
    }

    private void CancelArrivalAnnouncement() => arrivalSpeechCancellation?.Cancel();

    private async Task AnnounceAutomaticArrivalAsync(string destinationName, long trip, long session)
    {
        if (_isVoiceMuted) return;
        using var cancellation = new CancellationTokenSource();
        automaticArrivalSpeechCancellation = cancellation;
        try
        {
            string text = $"Arrived at {destinationName}";
#if ANDROID
            await AndroidCameraSpeech.SpeakAsync(text, Guid.NewGuid().ToString("N"), cancellation.Token,
                stillEligible: () => MainThread.InvokeOnMainThreadAsync(() =>
                    !cancellation.IsCancellationRequested && !_isVoiceMuted && pageIsVisible &&
                    arrivalCompletion == ArrivalCompletion.VerifiedEntrance &&
                    NavigationDestinationBridge.Current.Version == trip &&
                    Interlocked.Read(ref arrivalSessionGeneration) == session));
#else
            await TextToSpeech.Default.SpeakAsync(text, cancelToken: cancellation.Token);
#endif
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            AndroidLog.Warn(SafeZoneLogTag, "Arrival announcement could not be completed: " +
                DiagnosticPrivacyPolicy.FormatException(exception));
        }
        finally
        {
            if (ReferenceEquals(automaticArrivalSpeechCancellation, cancellation))
                automaticArrivalSpeechCancellation = null;
        }
    }

    private bool TryGetUserArrivalReading(NavigationDestinationBridge.DestinationSnapshot destination,
        out ArrivalGuidancePolicy.Observation reading)
    {
        reading = default;
        if (!pageIsVisible || cameraMapWindowStopped || safeZoneConfirmed || emergencyAdvisoryVisible ||
            currentCameraModuleView == CameraModuleViewMode.FloodDepth ||
            !destination.IsAvailable || activeDestinationVersion != destination.Version ||
            activeDestinationCoordinate != destination.Coordinate) return false;

        lock (routeProgressFusionSync)
        {
            if (lastArrivalAccessReading is not { } access || access.Trip != destination.Version || access.Blocked ||
                arrivalGuidance.GetConfirmationObservation(destination.Version, destination.Coordinate) != access.Reading)
                return false;
            reading = access.Reading;
        }
        return UserArrivalConfirmationPolicy.CanOffer(reading.Coordinate, destination.Coordinate,
            reading.AccuracyMeters, reading.ObservedAt, NavigationClock.UtcNow);
    }

    private async void OnConfirmUserArrivalClicked(object? sender, EventArgs e)
    {
        NavigationDestinationBridge.DestinationSnapshot destination;
        long sessionGeneration;
        long confirmationRevision;
        lock (routeProgressFusionSync)
        {
            destination = NavigationDestinationBridge.Current;
            if (userArrivalPromptOpen || !TryGetUserArrivalReading(destination, out _)) return;
            sessionGeneration = Interlocked.Read(ref arrivalSessionGeneration);
            confirmationRevision = arrivalGuidance.ConfirmationRevision;
            userArrivalPromptOpen = true;
        }
        confirmUserArrivalButton.IsEnabled = false;
        mapConfirmUserArrivalButton.IsEnabled = false;
        CancelArrivalAnnouncement();
        try
        {
            bool accepted = await DisplayAlert("Confirm your arrival",
                $"Are you physically at {destination.Name}? This records your confirmation and stops route guidance. GPS has not verified your arrival.",
                "Confirm arrival", "Keep guiding");
            if (!accepted) return;

            lock (routeProgressFusionSync)
            {
                if (sessionGeneration != Interlocked.Read(ref arrivalSessionGeneration) ||
                    confirmationRevision != arrivalGuidance.ConfirmationRevision ||
                    NavigationDestinationBridge.Current != destination ||
                    !TryGetUserArrivalReading(destination, out var reading)) return;
                var progress = _routeProgressTracker.Current;
                var decision = new SafeZoneConfirmationService.SafeZoneDecision(
                    IsAvailable: true, IsCandidate: false, IsConfirmed: true,
                    ConfirmationCount: 0,
                    RequiredConfirmationCount: SafeZoneConfirmationService.RequiredConfirmationCount,
                    DistanceToDestinationMeters: reading.Coordinate.DistanceTo(destination.Coordinate),
                    ArrivalRadiusMeters: SafeZoneConfirmationService.ArrivalRadiusMeters,
                    RemainingRouteMeters: progress.RemainingMeters,
                    MaximumRemainingRouteMeters: SafeZoneConfirmationService.MaximumRemainingRouteMeters,
                    AccuracyMeters: reading.AccuracyMeters, ObservedAt: reading.ObservedAt,
                    Reason: "User reported arrival; GPS proximity and facility entry are unverified.",
                    DestinationVersion: destination.Version);
                HandleSafeZoneDecision(decision, userReported: true);
            }
        }
        catch (Exception exception)
        {
#if ANDROID
            global::Android.Util.Log.Warn(SafeZoneLogTag,
                "User arrival confirmation could not be completed: " + DiagnosticPrivacyPolicy.FormatException(exception));
#endif
        }
        finally
        {
            userArrivalPromptOpen = false;
            confirmUserArrivalButton.IsEnabled = true;
            mapConfirmUserArrivalButton.IsEnabled = true;
            RefreshCameraModuleDynamicUi();
        }
    }
}
