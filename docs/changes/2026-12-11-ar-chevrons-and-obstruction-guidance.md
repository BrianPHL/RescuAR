# AR chevrons and obstruction guidance

Date: 2026-12-11 (Asia/Manila). Starting source: `dev` at `36b5c7c`.

## Changes and purpose

- Replace the world-space route ribbon and arrowhead with a cyan-to-teal
  chevron trail and a simple procedural character that points along it. The
  supplied chevron screenshot supplies the shape. The Camera Route screens in
  the [visual reference](../design/README.md) supply the cyan/teal camera style.
- Reuse a six-chevron pool and shared materials. Update the glow at most ten
  times per second, and use static cores with fewer draw calls in reduced
  workload modes. Keep the evidence thresholds for placement and obstruction.
  Report the rendered chevrons and obstruction state in field logs.
- Require stronger placement evidence for both providers. Add a route response
  identity and attribute MLD geometry to the directed pedestrian edges in the
  identical central app bundle. Geographic routing and arrival remain usable
  when world guidance is held.
- Use compatible, pose-matched ARCore Depth to assess raised geometry near the
  qualified route, once per distinct image. Hold the chevrons, character and
  locator after two agreeing obstruction observations and require three fully
  observed samples to resume. Retain a confirmed hold across missing Depth.
  Keep the crash quarantine and thermal limits, and provide a manual **Path
  blocked** control. Obstruction behavior needs field measurements.

The [routing guide](../../RescuAR/Navigation/Routing/README.md),
[data import guide](../../RescuAR/Navigation/Data/QC_IMPORT.md) and
[field procedure](../field-testing/README.md) cover operation and evidence.

## Verification

- The Release host `--ar-chevron-guidance` suite passed 219 checks. It covers
  chevron reuse and corners, cue ownership, Depth-hold confirmation and recovery,
  walking placement, and MLD segment attribution. The initial restricted run
  stopped in the Evergine add-on resolver. The run with installed tooling passed.
- Android Release built with `RescuArDiagnosticBuild=false`, with one existing
  nullable assignment warning in `SafetyCircleService.cs:274` and zero errors.
  The locally built `com.rescuar.app-Signed.apk` came from the uncommitted
  working tree. Its SHA-256 is
  `b88d652fbcb8b693dadf5436510dccd19bc38b94fdfb66adb4802f9f99deb5b4`.
- `git diff --check` passed. The documentation catalog was regenerated. The
  checker reported 25 existing broken links in archived backup and validation
  documents. No device checks or MLD deployment were performed.

## Follow-up

- This checkout contains regional routing data. MLD floor guidance needs an
  app and server built from the same verified central bundle. Check the
  qualified app and server pair with the field procedure before release.
- On Galaxy A54 and Honor X9B, measure sidewalk and corner placement, the
  obstruction hold and recovery, and temperature/frame cadence over repeatable
  clear and blocked trials. Use the exact build and its baseline Depth policy.

## December 17 field follow-up

- The detached logger records Logcat exit status and verifies that the live
  session can still write both a fresh marker and a navigation event. Collection
  saves recoverable Android ring-buffer events separately when capture is
  incomplete. The field guide covers the new preflight and recovery.
- An accepted matching MLD route can acquire its directed walking-line evidence
  when the local index is ready. Readiness refreshes current AR guidance
  without resetting route progress. Diagnostic replay records the evidence
  available at each MLD fix. A* and MLD share acquisition-time GPS and pose
  pairing for heading recovery, and the character can fit on a short
  qualified route window with a single chevron when there is room. The routing
  guide records the evidence requirements and the geographic fallback.
- Navigation coalesces progress refreshes and reuses rendered map geometry for
  distance-only changes. Reroute requests and validation run off the UI thread.
  The 2D view updates its route layer after a validated route changes and
  reports recalculation while it waits. Field logs include request,
  road-access, validation and visible map-redraw timings, plus the character's
  enabled state. GPS, hazard, alignment and obstruction thresholds were kept.
- Host verification passed 49 field logger checks, 226 chevron, obstruction and
  placement checks, 400 field replay and route continuity checks, and
  71 navigation presentation checks. Phone verification
  remains necessary for USB-detach survival, real sidewalk placement, cue
  recovery, reroute timings and heat.
- The signed ARM64 Release diagnostic APK uses source label
  `36b5c7c-local-field-recovery-97def01a` and SHA-256
  `c0f5afff5d4514fa1221dbb72312003382232e309a87f696db7ba9cd5f9baaec`.
  Package checks passed and the embedded manifest, roads, points and routing
  policy matched the verified `central-97def01a…` bundle. The signing
  certificate matched the previous field APK. The build reported the existing
  nullable warning in `SafetyCircleService.cs:274`.
- The documentation checker still reports 25 existing broken links outside
  the guides and record updated here.
