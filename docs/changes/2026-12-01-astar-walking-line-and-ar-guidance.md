# A* walking lines and synchronized AR guidance

Date: 2026-12-01 (Asia/Manila)
Starting source: `dev` at `00a4072`

## Changes and purpose

- Carry A* walking-line evidence into the route and limit floor guidance to
  the qualifying forward span. Continue the geographic trip and 2D guidance
  across unsupported spans and keep existing placement and hazard checks.
- Base the camera maneuver card and locator on the applied route and the
  presented camera frame. Use geographic guidance while cyan is held and keep
  a locator cue for a drawable route outside the viewport.
- Update the [routing guide](../../RescuAR/Navigation/Routing/README.md) and
  [physical-device procedure](../field-testing/README.md#astar-walking-line-and-camera-guidance-checks).
  The Camera AR and 2D reference screens were inspected. The change reuses the
  current maneuver card, status banner, locator, and cyan route style.

## Verification

- The Release Evergine host build passed with zero warnings and errors. The
  `--route-visibility` suite passed 362 checks and `--placement-hazards` passed
  390. Coverage includes mixed walking and shared-road spans, marked crossings,
  stale and superseded draws, viewport clipping, and repeated UI callbacks.
- The ARM64 diagnostic Android Release APK passed package and native bridge
  verification. The build emitted the existing nullable assignment warning in
  `SafetyCircleService.cs:274`. The APK, app-source diff, and package evidence
  are under the ignored `artifacts/ar-guidance-20261201/` directory.
  APK SHA-256 `4350ea7bfa59b02574dfd5140463fd57cd5f5b5056809b889cdb26fbf84d3125`.
- The documentation catalog was regenerated. Its verifier reported ten existing
  broken links in the tracked hotline backup.
- Physical alignment, camera panning, and cue transitions on a device remain open.

## Follow-up

Run the physical-device procedure with the exact candidate APK and capture the
paired recording and logs. The change concerns mapped walking evidence and
guidance presentation. Physical alignment and temporary obstacles require
observation on the device.
