using RescuAR.Navigation.Timing;
using RescuAR.Diagnostics;
using RescuAR.AR;
using RescuAR.MAUI.Services.Location;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Hazards;
using RescuAR.Navigation.State;
#if ANDROID
using RescuAR.MAUI.Platforms.Android.Services;
#endif

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private long arrivalSessionGeneration;
    private bool userArrivalPromptOpen;
    private bool arrivalWasUserReported;
    private long observedDestinationVersion = -1;
    private long activeDestinationVersion;
    private string arrivalNoticeCategory = "HIDDEN";
    private readonly ArrivalGuidancePolicy arrivalGuidance = new();
    private volatile ArrivalCard arrivalCardAtLastObservation;
    private CancellationTokenSource? arrivalSpeechCancellation;
    private long? failedArrivalSpeechTrip;
    private const string ArrivalCueTitle = "You appear to be at your destination";
    private const string EntranceReminderTitle = "Check the destination entrance";
    private const string ArrivalCueDetail = "Confirm when you’re at the entrance.";
    private ArrivalCard visibleArrivalCard;

    private enum ArrivalCard { None, CloseCue, EntranceReminder }

    private string ArrivalStatusSource => safeZoneConfirmed ? "USER_REPORTED" :
        lastSafeZoneDecision.IsConfirmed && !lastSafeZoneDecision.IsObservationHeld
            ? "GPS_VICINITY_GUIDANCE_ACTIVE" : "UNCONFIRMED";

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
            var decision = arrivalGuidance.Evaluate(_safeZoneConfirmationService,
                new(reading.Coordinate, reading.AccuracyMeters, reading.Provider, reading.ObservationTime),
                destination, radius, remaining, evaluatedAt, trip, majorRoadBarrier, geographicHeld);
            arrivalCardAtLastObservation = ReadArrivalCardEvidence(selectedDestination, evaluatedAt);
            LogReplayArrivalObservation(reading, destination, radius, remaining, majorRoadBarrier,
                trip, geographicHeld, decision, evaluatedAt);
            return decision;
        }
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
            arrivalCardAtLastObservation = ArrivalCard.None;
        }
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

    private ArrivalCard ReadArrivalCardEvidence(NavigationDestinationBridge.DestinationSnapshot destination, DateTimeOffset now) =>
        arrivalGuidance.HasArrivalCue(destination.Version, destination.Coordinate, now) ? ArrivalCard.CloseCue :
        arrivalGuidance.HasEntranceReminder(destination.Version, destination.Coordinate, now)
            ? ArrivalCard.EntranceReminder : ArrivalCard.None;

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

        turnDirectionIconLabel.Source = card == ArrivalCard.CloseCue ? "lucide_circle_check_big_teal.png" : "lucide_map_teal.png";
        turnInstructionLabel.Text = card == ArrivalCard.CloseCue ? ArrivalCueTitle : EntranceReminderTitle;
        turnDistanceLabel.Text = ArrivalCueDetail;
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

    private bool TryGetUserArrivalReading(NavigationDestinationBridge.DestinationSnapshot destination,
        out ArrivalGuidancePolicy.Observation reading)
    {
        reading = default;
        if (!pageIsVisible || cameraMapWindowStopped || safeZoneConfirmed || emergencyAdvisoryVisible ||
            currentCameraModuleView == CameraModuleViewMode.FloodDepth ||
            !destination.IsAvailable || activeDestinationVersion != destination.Version ||
            activeDestinationCoordinate != destination.Coordinate ||
            GetQualifiedArrivalReading(destination) is not { } observation) return false;

        reading = observation;
        return UserArrivalConfirmationPolicy.CanOffer(reading.Coordinate, destination.Coordinate,
            reading.AccuracyMeters, reading.ObservedAt, NavigationClock.UtcNow,
            majorRoadBarrier: arrivalRoadGraph is null || arrivalRoadGraph.AccessCrossesMajorRoad(
                reading.Coordinate, destination.Coordinate));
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
            RefreshCameraModuleDynamicUi();
        }
    }
}
