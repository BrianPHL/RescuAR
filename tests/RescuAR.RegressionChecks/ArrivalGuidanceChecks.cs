using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Models;

internal static class ArrivalGuidanceChecks
{
    private static GeoCoordinate C(double east) => new(0, east / 6371008.8 * 180 / Math.PI);

    public static void Run(Action<bool, string> check)
    {
        var at = DateTimeOffset.Parse("2026-11-05T09:30:00Z");
        var vicinity = new SafeZoneConfirmationService();
        var policy = new ArrivalGuidancePolicy();
        SafeZoneConfirmationService.SafeZoneDecision Observe(double metres, int seconds,
            double accuracy = 7.5, string provider = "gps", bool held = false,
            double remaining = double.PositiveInfinity, long trip = 1, bool barrier = false) =>
            policy.Evaluate(vicinity, new(C(metres), accuracy, provider, at.AddSeconds(seconds)),
                C(0), 30, remaining, at.AddSeconds(seconds), trip, barrier, held);

        var first = Observe(23.4, 0);
        var nearby = Observe(24.3, 4, 8.5);
        check(first.IsCandidate && nearby.IsConfirmed && double.IsPositiveInfinity(nearby.RemainingRouteMeters) &&
            !ArrivalGuidancePolicy.ShouldComplete(nearby, false, false),
            "nearby startup: repeated vicinity observations without a route never complete or suppress geographic guidance");
        for (int seconds = 8; seconds <= 24; seconds += 4)
            nearby = Observe(24, seconds);
        check(nearby.IsConfirmed && !ArrivalGuidancePolicy.ShouldComplete(nearby, false, true),
            "vicinity: repeated raw GPS votes remain informational even when the explicit action is eligible");

        policy.Reset();
        vicinity.Reset();
        check(!Observe(10, 0, 21.9, "network").IsCandidate && vicinity.Current.ConfirmationCount == 0,
            "arrival evidence: the field's 21.9m network observation cannot vote despite the legacy 25m vicinity cap");
        check(Observe(10, 1).ConfirmationCount == 1 &&
            !Observe(10, 5, held: true).IsConfirmed && vicinity.Current.ConfirmationCount == 1,
            "arrival evidence: a geographically held navigation sample cannot add a vicinity vote");
        nearby = Observe(10, 9);
        check(nearby.IsConfirmed && !ArrivalGuidancePolicy.ShouldComplete(nearby, false, true),
            "arrival evidence: fresh recovery can resume proximity assessment without AR tracking or an automatic trip stop");

        bool eligible = UserArrivalConfirmationPolicy.CanOffer(C(10), C(0), 7.5,
            at.AddSeconds(9), at.AddSeconds(9));
        var explicitArrival = nearby with { IsCandidate = false, IsConfirmed = true };
        check(eligible && ArrivalGuidancePolicy.ShouldComplete(explicitArrival, true, eligible) &&
            !ArrivalGuidancePolicy.ShouldComplete(explicitArrival, false, eligible) &&
            !ArrivalGuidancePolicy.ShouldComplete(explicitArrival, true, false) &&
            !ArrivalGuidancePolicy.ShouldComplete(explicitArrival with { IsObservationHeld = true }, true, true),
            "explicit arrival: only an eligible confirmed user action completes guidance; proximity and held evidence cannot do so");
        check(!UserArrivalConfirmationPolicy.CanOffer(C(10), C(0), 7.5, at, at.AddSeconds(6)) &&
            !UserArrivalConfirmationPolicy.CanOffer(C(10), C(0), 7.5, at, at, majorRoadBarrier: true),
            "explicit arrival: freshness and mapped crossing checks still apply independently of AR availability");

        policy.Reset();
        vicinity.Reset();
        Observe(40, 0);
        var disputed = Observe(12, 1, 15, "network");
        check(!disputed.IsCandidate && disputed.IsObservationHeld && !policy.LastEvidence.IsAccepted &&
            vicinity.Current.ConfirmationCount == 0,
            "provider replay: a coarser 28m network jump toward the destination cannot vote against a recent precise GPS reference");
        Observe(39, 4);
        disputed = Observe(12, 4, 15, "network");
        check(disputed.IsObservationHeld && vicinity.Current.ConfirmationCount == 0,
            "provider replay: intermittent GPS/network jumps cannot manufacture repeated arrival evidence without AR input");
        check(Observe(12, 20, 15, "network").ConfirmationCount == 1 &&
            Observe(12, 24, 15, "network").IsConfirmed,
            "provider recovery: the bounded old-provider reference expires and fresh consistent observations can qualify again");

        var walkingPolicy = new ArrivalGuidancePolicy();
        var walkingVicinity = new SafeZoneConfirmationService();
        walkingPolicy.Evaluate(walkingVicinity, new(C(40), 7.5, "gps", at), C(0), 30,
            40, at, 1);
        var walking = walkingPolicy.Evaluate(walkingVicinity,
            new(C(15), 15, "network", at.AddSeconds(10)), C(0), 30, 15,
            at.AddSeconds(10), 1);
        check(walkingPolicy.LastEvidence.IsAccepted && walking.IsCandidate && !walking.IsObservationHeld,
            "provider walking: a coarser fix after a plausible 25m walk in ten seconds is not rejected against an old GPS position");

        var departed = Observe(60, 40, 7.5);
        check(!departed.IsConfirmed && departed.ConfirmationCount == 0,
            "vicinity: a qualified geographic departure clears the informational proximity state");
        var newTrip = Observe(10, 44, 30, "network", trip: 2);
        check(!newTrip.IsConfirmed && newTrip.ConfirmationCount == 0 && newTrip.DestinationVersion == 2 &&
            !Observe(10, 45, trip: 1).IsAvailable,
            "arrival ownership: an unqualified first fix on a new trip cannot inherit old votes and stale trip callbacks remain rejected");

        policy.Reset();
        vicinity.Reset();
        Observe(40, 0, 4);
        check(Observe(10, 1, 4).IsObservationHeld && vicinity.Current.ConfirmationCount == 0,
            "geographic replay: a same-provider jump beyond pedestrian motion and uncertainty cannot supply arrival evidence");
        check(!Observe(10, 20, barrier: true).IsConfirmed,
            "vicinity: a loaded mapped barrier still prevents confirmation");

        policy.Reset();
        vicinity.Reset();
        Observe(10, 2, 4);
        long promptRevision = policy.ConfirmationRevision;
        check(policy.GetConfirmationObservation(1, C(0)) is { } promptFix &&
            UserArrivalConfirmationPolicy.CanOffer(promptFix.Coordinate, C(0), promptFix.AccuracyMeters,
                promptFix.ObservedAt, at.AddSeconds(2)),
            "explicit arrival: a current qualified fix can open a confirmation prompt");
        Observe(50, 1, 8, "network", held: true);
        check(policy.GetConfirmationObservation(1, C(0)) is { } currentFix &&
            currentFix.ObservedAt == at.AddSeconds(2) && policy.ConfirmationRevision == promptRevision,
            "explicit arrival: a delayed held reading cannot invalidate newer confirmation evidence");
        var conflict = Observe(50, 4, 8, "network");
        check(conflict.IsObservationHeld && policy.GetConfirmationObservation(1, C(0)) is null &&
            policy.ConfirmationRevision != promptRevision && vicinity.Current.ConfirmationCount == 1,
            "explicit arrival: a fresh conflicting fix revokes eligibility and invalidates a prompt without adding a vicinity vote");
        Observe(10, 3, 4);
        Observe(10, 4, 4);
        check(policy.GetConfirmationObservation(1, C(0)) is null,
            "explicit arrival: older and same-time fixes cannot undo the newer hold");
        Observe(10, 5, 4);
        check(policy.GetConfirmationObservation(1, C(0)) is { } recoveredFix &&
            recoveredFix.ObservedAt == at.AddSeconds(5) && policy.ConfirmationRevision != promptRevision,
            "explicit arrival: newer qualified GPS restores eligibility for a new prompt only");
        Observe(10, 6, 4, trip: 2);
        long newTripRevision = policy.ConfirmationRevision;
        Observe(100, 7, 10, "network", held: true, trip: 1);
        check(policy.GetConfirmationObservation(1, C(0)) is null &&
            policy.GetConfirmationObservation(2, C(10)) is null &&
            policy.GetConfirmationObservation(2, C(0)) is { } newTripFix &&
            newTripFix.ObservedAt == at.AddSeconds(6) && policy.ConfirmationRevision == newTripRevision,
            "explicit arrival: evidence and prompt validity belong to the selected trip and coordinate");

        CheckAutomaticAnnouncement(check, at);
        CheckArrivalCueRetention(check, at);
        CheckVerifiedEntranceArrival(check, at);
    }

    private static void CheckVerifiedEntranceArrival(Action<bool, string> check, DateTimeOffset at)
    {
        const string sharedDataset = "test-dataset";
        GeoCoordinate Point(double east, double north = 0) => new(C(north).Longitude, C(east).Longitude);
        var entrance = new VerifiedArrivalEntrance("test-facility", sharedDataset, Point(100), Point(80), 5);
        RouteResult Route(string provider, double end = 100, double north = 0, string dataset = sharedDataset) =>
            new([new RoutePoint(Point(60, north), 0), new RoutePoint(Point(end, north), end - 60)],
                end - 60, provider, new RouteProvenance(provider, dataset));
        var aStar = Route("ASTAR");
        var mld = Route("MLD");
        check(entrance.IsValid && entrance.MatchesRoute(aStar) && entrance.MatchesRoute(mld) &&
            !entrance.MatchesRoute(Route("MLD", end: 78)) &&
            !entrance.MatchesRoute(Route("ASTAR", north: 6)) &&
            !entrance.MatchesRoute(Route("MLD", dataset: "another-bundle")) &&
            !entrance.MatchesRoute(new RouteResult([new RoutePoint(Point(130), 0), new RoutePoint(Point(100), 30)],
                30, "MLD", new RouteProvenance("MLD", sharedDataset))),
            "automatic arrival: both engines must reach the vetted approach from the right direction on the same dataset");

        var policy = new AutomaticArrivalPolicy();
        AutomaticArrivalPolicy.Status Observe(RouteResult route, double behindEntrance, int seconds,
            double? remaining = null, double accuracy = 2, double lateral = 0, bool blocked = false,
            string provider = "gps", long trip = 1, int? evaluatedAt = null, bool hasEntrance = true,
            bool matched = true) =>
            policy.Observe(trip, route, hasEntrance ? entrance : null,
                new(Point(100 - behindEntrance, lateral), accuracy, provider, at.AddSeconds(seconds)),
                at.AddSeconds(evaluatedAt ?? seconds), remaining ?? behindEntrance, matched, blocked);

        foreach (var route in new[] { aStar, mld })
        {
            policy.Reset();
            check(Observe(route, 13, 0) == AutomaticArrivalPolicy.Status.AwaitingApproach &&
                Observe(route, 5, 3) == AutomaticArrivalPolicy.Status.Confirming &&
                Observe(route, 5, 3, evaluatedAt: 5) != AutomaticArrivalPolicy.Status.Ready &&
                Observe(route, 3, 5) == AutomaticArrivalPolicy.Status.Confirming &&
                Observe(route, 2, 6) == AutomaticArrivalPolicy.Status.Ready,
                $"automatic arrival ({route.Algorithm}): an independent measured approach and three close fixes over three seconds qualify");
        }

        policy.Reset();
        check(Observe(aStar, 13, 0, hasEntrance: false) == AutomaticArrivalPolicy.Status.NoVerifiedEntrance &&
            Observe(Route("MLD", end: 78), 2, 1, remaining: 0) == AutomaticArrivalPolicy.Status.NoVerifiedEntrance,
            "automatic arrival: a facility pin or zero remaining on a disconnected route cannot complete guidance");
        policy.Reset();
        Observe(aStar, 13, 0);
        check(Observe(aStar, 5, 3, remaining: 10) == AutomaticArrivalPolicy.Status.AwaitingApproach &&
            Observe(aStar, 3, 4, lateral: 4) == AutomaticArrivalPolicy.Status.AwaitingApproach &&
            Observe(aStar, 2, 6) == AutomaticArrivalPolicy.Status.AwaitingApproach,
            "automatic arrival: remaining route and the measured uncertainty within the reviewed corridor gate proximity");
        policy.Reset();
        Observe(aStar, 13, 0);
        Observe(aStar, 5, 3);
        check(Observe(aStar, 3, 5, blocked: true) == AutomaticArrivalPolicy.Status.AwaitingApproach &&
            Observe(aStar, 2, 6) == AutomaticArrivalPolicy.Status.AwaitingApproach,
            "automatic arrival: a hazard, road barrier or geographic hold revokes qualifying approach evidence");
        policy.Reset();
        Observe(aStar, 13, 0);
        Observe(aStar, 5, 3);
        check(Observe(aStar, 3, 5, provider: "network") == AutomaticArrivalPolicy.Status.AwaitingApproach &&
            Observe(aStar, 2, 6, evaluatedAt: 12) == AutomaticArrivalPolicy.Status.AwaitingApproach &&
            Observe(aStar, 2, 13, matched: false) == AutomaticArrivalPolicy.Status.AwaitingApproach,
            "automatic arrival: network, stale and unqualified route observations cannot supply arrival evidence");
        policy.Reset();
        Observe(aStar, 13, 0);
        Observe(aStar, 5, 3);
        check(Observe(mld, 3, 5) == AutomaticArrivalPolicy.Status.AwaitingApproach &&
            Observe(mld, 2, 6, trip: 2) == AutomaticArrivalPolicy.Status.AwaitingApproach,
            "automatic arrival: engine replacement and trip changes discard the old approach and dwell");
    }

    private static void CheckAutomaticAnnouncement(Action<bool, string> check, DateTimeOffset at)
    {
        var vicinity = new SafeZoneConfirmationService();
        var policy = new ArrivalGuidancePolicy();
        SafeZoneConfirmationService.SafeZoneDecision Observe(double metres, int seconds,
            double accuracy = 7.5, long trip = 10, bool held = false, bool barrier = false,
            double remaining = 0, int? evaluatedAt = null) =>
            policy.Evaluate(vicinity, new(C(metres), accuracy, "gps", at.AddSeconds(seconds)),
                C(0), 30, remaining, at.AddSeconds(evaluatedAt ?? seconds), trip, barrier, held);
        bool HasCue(int seconds, long trip = 10) => policy.HasArrivalCue(trip, C(0), at.AddSeconds(seconds));

        Observe(24, 0, remaining: .2);
        Observe(23, 4, remaining: .2);
        check(!HasCue(4), "arrival cue: rounded zero and qualified vicinity alone cannot announce destination");

        Observe(7, 10);
        Observe(7, 10, evaluatedAt: 14);
        check(!HasCue(14), "arrival cue: duplicate UI or acquisition time does not qualify as a second fix");
        Observe(6, 14, remaining: double.PositiveInfinity);
        check(HasCue(14) && !HasCue(20) &&
            !policy.HasArrivalCue(10, C(50), at.AddSeconds(14)),
            "arrival cue: staggered close fixes qualify even without a route, with fresh and destination-owned presentation");
        check(!policy.TryClaimAnnouncement(10, C(0), at.AddSeconds(14), voiceEnabled: false) &&
            policy.TryClaimAnnouncement(10, C(0), at.AddSeconds(14), voiceEnabled: true) &&
            !policy.TryClaimAnnouncement(10, C(0), at.AddSeconds(14), voiceEnabled: true),
            "arrival cue: mute leaves the visual cue and one spoken claim is shared across repeated mode refreshes");
        policy.ReleaseUnqueuedAnnouncement(11);
        check(!policy.CanClaimAnnouncement(10, C(0), at.AddSeconds(14), voiceEnabled: true),
            "arrival cue: another trip cannot release the owned utterance");
        policy.ReleaseUnqueuedAnnouncement(10);
        check(policy.TryClaimAnnouncement(10, C(0), at.AddSeconds(14), voiceEnabled: true),
            "arrival cue: readiness can be retried when cancellation prevented the claimed utterance from queuing");

        Observe(6, 18, held: true);
        Observe(6, 18);
        Observe(6, 17);
        check(!HasCue(18), "arrival cue: a new hold revokes the display and duplicate or older fixes cannot undo it");
        Observe(6, 22, barrier: true);
        Observe(6, 26, accuracy: 15.5);
        Observe(6, 30);
        check(!HasCue(30), "arrival cue: across-barrier and inaccurate readings cannot supply close arrival votes");
        Observe(6, 34);
        check(HasCue(34) && !policy.TryClaimAnnouncement(10, C(0), at.AddSeconds(34), voiceEnabled: true),
            "arrival cue: requalification restores the card without repeating speech for the same trip");

        Observe(7, 67);
        check(!HasCue(67), "arrival cue: a long acquisition gap discards old close evidence");
        Observe(6, 72);
        Observe(6, 76, trip: 11);
        check(!HasCue(76, 11) && !HasCue(76), "arrival cue: a destination change discards close evidence from the prior trip");
        var decision = Observe(6, 80, trip: 11);
        check(policy.TryClaimAnnouncement(11, C(0), at.AddSeconds(80), voiceEnabled: true) &&
            !ArrivalGuidancePolicy.ShouldComplete(decision, userReported: false, explicitActionEligible: true) &&
            ArrivalGuidancePolicy.ShouldComplete(decision, userReported: true, explicitActionEligible: true),
            "arrival cue: a new trip can announce once and only eligible user confirmation completes guidance");
    }

    private static void CheckArrivalCueRetention(Action<bool, string> check, DateTimeOffset at)
    {
        var vicinity = new SafeZoneConfirmationService();
        var policy = new ArrivalGuidancePolicy();
        const long trip = 1;
        var destination = C(0);
        void Observe(double meters, int seconds, bool barrier = false, bool held = false, double accuracy = 2) =>
            policy.Evaluate(vicinity, new(C(meters), accuracy, "gps", at.AddSeconds(seconds)),
                destination, 30, 0, at.AddSeconds(seconds), trip, barrier, held);
        bool Visible(int seconds) => policy.HasArrivalCue(trip, destination, at.AddSeconds(seconds));

        Observe(12, 0);
        Observe(12, 4);
        check(!Visible(4) && !policy.HasEntranceReminder(trip, destination, at.AddSeconds(4)),
            "arrival display: the exit margin alone cannot activate an arrival or entrance card");
        Observe(9, 5);
        Observe(9, 8);
        Observe(10.76, 9);
        Observe(12.77, 11);
        check(Visible(11) && !policy.HasArrivalAnnouncementEvidence(trip, destination, at.AddSeconds(11)) &&
            !policy.TryClaimAnnouncement(trip, destination, at.AddSeconds(11), voiceEnabled: true),
            "arrival display: fresh fixes around the entrance retain a qualified card but cannot create a new spoken cue outside 10 m");
        Observe(13.18, 12);
        check(!Visible(12) && policy.HasEntranceReminder(trip, destination, at.AddSeconds(12)) &&
            !policy.HasArrivalAnnouncementEvidence(trip, destination, at.AddSeconds(12)),
            "arrival display: the field's 13.18 m fix switches to a quieter entrance reminder without reannouncing");
        Observe(12, 13);
        check(!Visible(13) && policy.HasEntranceReminder(trip, destination, at.AddSeconds(13)) &&
            !policy.HasEntranceReminder(trip, destination, at.AddSeconds(19)),
            "arrival display: a fresh manual-eligible fix retains the reminder after exit, and staleness clears it");

        Observe(9, 14);
        Observe(8, 17);
        Observe(12, 18, barrier: true);
        check(!Visible(18) && !policy.HasEntranceReminder(trip, destination, at.AddSeconds(18)),
            "arrival display: a mapped barrier immediately revokes either arrival card");
        Observe(8, 19);
        Observe(8, 22);
        Observe(12, 23, held: true);
        check(!Visible(23) && !policy.HasEntranceReminder(trip, destination, at.AddSeconds(23)),
            "arrival display: a held fix immediately revokes either arrival card");
        Observe(8, 24);
        Observe(8, 27);
        Observe(12, 28, accuracy: 15.5);
        check(!Visible(28), "arrival display: a new fix beyond the confirmation accuracy cap cannot retain the card");

        Observe(8, 29);
        Observe(8, 32);
        check(Visible(32) && !Visible(38), "arrival display: the original fix freshness applies inside the exit margin");
        Observe(12, 39);
        check(!Visible(39), "arrival display: a new fix in the exit margin cannot reopen an expired card");
        Observe(15.1, 40);
        check(!policy.HasEntranceReminder(trip, destination, at.AddSeconds(40)),
            "arrival display: the reminder cannot survive a fix beyond the manual confirmation radius");
        Observe(12, 41);
        policy.Reset();
        check(!policy.HasEntranceReminder(trip, destination, at.AddSeconds(41)),
            "arrival display: restarting the route clears the previous arrival card history");
    }
}
