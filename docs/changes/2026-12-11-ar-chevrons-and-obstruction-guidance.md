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

## December 17 recurring field failures

- The recorded MLD response reported a legacy dataset after a Git deployment
  replaced the verified archive. Production deployment `485f7db7` restored
  `central-97def01a…`. The Docker build rejects missing central inputs by default.
  Railway watches the central PBF and manifest and checks the approved dataset
  at startup. Six public route probes returned the approved identity and tagged
  nodes. The [import guide](../../RescuAR/Navigation/Data/QC_IMPORT.md) covers
  the release checks.
- Added distinct MLD walking-evidence states and kept the existing world
  placement gates. The character can use a later verified gap when a corner
  makes the first gap too short. A* and live MLD qualified the same 116.7 m
  Marikina City Hall sidewalk corner and 79.6 m straight sidewalk. Host layout
  generated chevrons and a guide pose for each route and provider. The original
  field route still lacks qualified walking geometry near its start.
- The distance filter now accepts a tighter reference after multiple precise
  same-route fixes and waits for corroborated travel before crediting progress.
  The exact captures replayed without input errors. The MLD replay held
  131 of 143 GPS observations, down from 143, and computed up to 12.01 m of
  progress at the recorded inputs, compared with 3.41 m previously. The A*
  replay held 71 of 79 fixes, down from 73. These are policy-stage comparisons
  against recorded state.
- Moved serial GPS policy work off the UI thread and deferred hidden maps
  and closed directions. Prepare 2D route layers away from the UI and
  measure startup, deviation confirmation, provider request and map apply
  separately. Collect Android HWUI stalls and use the platform's typed
  thermal status reading, with the existing workload and Depth rules.
- Host checks passed for navigation (64), field replay and route continuity
  (403), chevrons and placement (229), navigation presentation (71), and
  Android performance export (12). The signed ARM64 Release diagnostic APK
  uses source label `0034493-local-marikina-97def01a` and SHA-256
  `86a7fb168cf8440a0134dbca1e05df98faf192a106bd293dd3eb6c546dee8603`.
  Package checks passed and the embedded roads, points, manifest and policy
  match the production bundle. Physical placement, thermal results and
  replacement-route timing need the same-phone field trial.

## December 17 user-relative centerline guidance

- Both providers can show a short route-directed cue on a verified shared-road
  centerline. It uses three preallocated cyan chevrons, the coherent camera
  pose and the existing glow and power settings. Verified pavement geometry
  remains eligible for ground chevrons and the character.
- Direction confidence acquires immediately with a strong fix, otherwise uses
  distinct agreeing observations, and can retain direction for 1.25 seconds
  through a soft dip. A conflicting turn requires confirmation. Hard safety,
  trip and tracking changes invalidate the previous cue. Mapped placement
  keeps its existing accuracy and age limits with grace for one weak fix.
- Updated the [routing guide](../../RescuAR/Navigation/Routing/README.md) and
  [phone procedure](../field-testing/README.md). The focused chevron,
  obstruction and placement suite passed 274 host checks. The field replay
  suite passed 411 checks. The signed Release diagnostic APK uses source label
  `0034493-local-relative-chevron-97def01a` and SHA-256
  `3ec9bfdea08f275b57960eb36b745bff96a09f4ed101459a30c26c483ddcba4e`.
  Signature, native bridge and embedded shared dataset checks passed. Actual
  rendering, transition timing and sustained workload remain to be checked
  on the phone.

## December 17 stalls, pointing guide, rerouting and arrival

- The follow-up recordings showed hovering chevrons for both providers. The
  relative renderer now draws one pooled pointing character with those chevrons.
  The character shares the direction, qualification and obstruction holds and
  yields to the pavement cue. Its diagnostics record scene draw completion.
- On a switch to 2D, the map opens while the Android renderer drains the current
  frame on its attached surface. Stop admitting new frames before hiding the
  surface. Android-driven detach retains its native safety drain. Coalesce
  viewport checks and move exact replay encoding and Logcat writes onto a
  bounded ordered writer with explicit drop receipts. Diagnostic traces cover
  graphics boundaries, resize, GPS fusion and 2D viewport work.
- Shared navigation location requests wake on native candidates and existing
  deadlines. Precise fixes clearly beyond the full route corridor can confirm
  a reroute between scheduled assessments. Independent fix, elapsed time,
  destination, ambiguity, hazard and cooldown checks still apply.
- Automatic navigation completion uses a reviewed entrance and a measured
  directed approach for either provider in either view. The bundled entrance
  list is empty pending a site review. The manual action now has space in the
  2D route layout. Both providers can explain a gap at the end of the route.
- The [routing guide](../../RescuAR/Navigation/Routing/README.md) documents the
  entrance input and the [field procedure](../field-testing/README.md) covers
  same-phone timing, placement, rerouting and arrival acceptance. The two
  original captures retain zero differences across 1,397 available progress
  comparisons. One capture has a gap in its first two replay records.
- Focused host suites passed for camera lifecycle (91), chevrons and placement
  (276), field cadence (587), arrival and replay (419), and replay transport (8).
  XAML, JSON and whitespace checks passed. The documentation checker still
  reports 25 pre-existing links in archived material.
- The ARM64 Release diagnostic APK built with the existing nullable warning in
  `SafetyCircleService.cs`. Its SHA-256 is
  `84d5e2e668d8bb638b3dbf98c29bd76e12db7b9f3914319af8cc4149284dea84`.
  APK signature and native bridge checks passed. The embedded roads, points,
  manifest and policy match the field bundle. Device rendering, repeat stall
  timing, reroute latency and verified-entrance field checks remain pending.
