# Field test AR recovery and arrival feedback

Date: 2026-12-08 (Asia/Manila). Starting source: `dev` at `8c545a3`.

The field recording showed an MLD trip with geographic progress and prolonged
AR direction holds, a short apparent camera freeze, intermittent cyan guidance
near the destination, and an approximate 0 m display before user confirmation.
The tester reported a separate unrecorded camera interruption during overheating.
The recording's installed APK was unidentified. Device logs were unavailable for
that audit.

- Add a close arrival cue and use the existing maneuver card in AR and 2D. Use
  two independent qualified fixes within 10 m of the active destination,
  at least three seconds apart, with verified mapped access. Voice announces
  eligibility once per trip when enabled. The route stays active until the user
  confirms, and approximate route distance has separate endpoint wording.
- Watch camera acquisition and completed presentation separately. Route a stalled
  worker or missing presented frames through the existing serialized recovery.
  Keep geographic guidance and the 2D option available if the camera worker fails
  to drain. Report the first and longest running AR blockers to distinguish camera,
  heading, location and placement interruptions. Validate the trip, route and
  tracking frame again before applying an asynchronous heading recovery.
- Match the route banner and maneuver card to camera presentation. Keep geographic
  maneuvers during unqualified or off-screen placement and stabilize the return
  to cyan guidance. In-flight draws from an invalidated owner cannot reinstate a
  cue. A parked vehicle can still obstruct a mapped route. Field testing must
  assess that case separately from position accuracy and Depth occlusion.
- Present ordinary surface attachment as camera preparation. Apply the selected
  tab and its visible content in one dispatcher turn. Show 2D map loading and
  unavailable states until there is basemap content in the opening viewport.
  Geographic instructions remain usable in the meantime.
- The Camera AR, 2D guidance and arrival screens in the [visual reference](../design/README.md)
  informed the presentation. The existing guidance card, map status panel and
  action styling are reused.

See the [routing contract](../../RescuAR/Navigation/Routing/README.md) and
[field verification](../field-testing/README.md#manual-device-matrix).

## Verification

- Release host build passed. Focused suites passed for field replay (356),
  camera lifecycle (91), route visibility (368) and device reliability (775).
  The reliability suite initially exposed an older A* heading fixture that
  lacked mapped walking-line metadata. With that fixture corrected, both
  routing algorithms pass the registered-publisher checks.
- The diagnostic Android Release build passed. The last hazard-speech change
  also passed an Android Release compile. Both report the existing nullable
  warning in `SafetyCircleService.cs`.
- The documentation catalog was regenerated. The checker reports 25 existing
  broken links in the Hotline backup and historical validation reports.
- Still requires device verification for spoken delivery, real camera recovery,
  thermal behavior, physical alignment and parked-vehicle occlusion.
