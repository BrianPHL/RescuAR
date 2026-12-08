# Exact field replay guidance fixes

Date: 2026-12-08 (Asia/Manila). Starting source: `dev` at `499ccee`.

The diagnostic Release APK at this revision was used for the Galaxy A54 A*
outbound and MLD return walks in `RescuAR_FieldTest_20261208_163007.zip`.

- A* reports a missing walking line separately from a registration hold and
  suppresses the shared-road locator. Near a mapped endpoint with an unmapped
  gap, the existing AR and 2D maneuver card asks the user to verify pedestrian
  access. The captured endpoint is 22.01 m from the selected destination. The
  bundled graph has no verified connecting entrance or walkway in range.
- MLD display recovery withdraws an expired conflicting registered reference
  and may requalify it using fresh paired walking observations. Geographic
  instructions and accepted routing continue during recovery.
- Fresh qualified arrival observations can retain the visual cue through 13 m
  after its 10 m entry condition passes. The original speech qualification and
  once-per-trip announcement remain in force. Explicit confirmation completes
  guidance.
- The active 2D route summary shows a loading or unavailable basemap state.
  Diagnostic performance reports include Android stall timestamps and individual
  slow AR samples alongside the timing distributions. The older capture has
  only batched AR sample timings.

The [routing guide](../../RescuAR/Navigation/Routing/README.md),
[field procedure](../field-testing/README.md), and
[replay workflow](../field-testing/navigation-replay.md) describe these contracts.
The Camera and 2D screens from the [visual reference](../design/README.md)
informed the existing cards and status styling used here.

## Verification

- The main stream contains 4,859 exact records and matches the previous audit's
  input byte for byte. All 682 progress comparisons match, with no input issues.
  The full stream retains the earlier process's two missing opening sequences.
- The replay reports the A* 22.01 m gap and 29 eligible final-approach notices,
  with zero eligible A* arrival cues. It preserves the accepted MLD route
  geometry. The new MLD reference qualifies at 16:46:12.950 PHT (sequence 4025),
  about 10.26 s after the recovery hold starts. A later hold remains near arrival.
- The MLD card qualifies on 51 observations, up from 23. Strict speech evidence
  still qualifies on 23 observations. The capture has one recorded speech
  dispatch, zero completions on observations, and one explicit completion.
- The focused host suites pass for field replay (372), route visibility (374),
  and camera lifecycle (91). Profile export checks pass (12), and the updated
  exporter reads all 2,106 profile records and 68 Android stall events in the
  source bundle. The older bundle lacks individual slow-sample timestamps.
- The diagnostic Android Release build passed. A final Android Release compile
  also passed with the narrower registration trigger. Both report the existing
  nullable warning in `SafetyCircleService.cs`.
- The documentation catalog was regenerated. The checker reports the same 25
  broken links in older backup and validation files.
- The recovery result is a host policy decision. Verify actual ribbon recovery,
  placement, occlusion, loading visibility, speech and performance on-device.
