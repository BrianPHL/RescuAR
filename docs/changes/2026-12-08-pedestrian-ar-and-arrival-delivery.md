# Pedestrian AR and arrival delivery

Date: 2026-12-08 (Asia/Manila). Starting source: `dev` at `e2bc657`.

The Galaxy A54 follow-up captured two A* attempts and a complete MLD return in
`RescuAR_FieldTest_20261208_173324.zip`. A* drew no floor ribbon. The MLD ribbon
crossed gate and wall faces while its tracking and registration were supported.
The MLD arrival card appeared, then fell back to ordinary vicinity near the
entrance. The diagnostic log captured a speech request and both recordings lack
audio. The same field bundle captured repeated presentation stalls.

- Require mapped pedestrian evidence for the MLD floor display and associated
  cyan cues. Retain the accepted route and geographic directions. Existing A*
  walking-line safeguards also apply during its offline walks.
- Record speech lifecycle evidence and keep an entrance instruction available
  when the close card exits but the current position still supports confirmation.
  Automatic guidance feedback leaves the trip active. Manual confirmation
  continues to use a fresh eligible fix.
- Add Android trace points and a short capture configuration for comparing
  scheduler activity, UI work, rendering and camera conversion. The prior
  captured stalls were shorter than the camera restart thresholds.
- Check the active A* bundle for the missing final approach. The nearest line
  was 22.01 m from the selected pin. No mapped pedestrian line or entrance in
  range supplies a connection to that pin. Two short footways intersect the
  recorded road corridor farther away. Leave the dataset unchanged pending
  verified access geometry. Apply a verified update using the
  [routing data workflow](../../RescuAR/Navigation/Data/QC_IMPORT.md).

See the [field procedure](../field-testing/README.md) and the
[routing guide](../../RescuAR/Navigation/Routing/README.md) for current behavior.
The [Camera visual reference](../design/README.md) informed the existing
maneuver-card and banner presentation.

## Verification

- Re-extracted all 5,348 exact records. The new export matches the audit export
  byte for byte. All three process captures are contiguous.
- Host replay reproduced 705 progress comparisons without differences or input
  issues. All accepted route geometry fingerprints matched the baseline. All
  277 MLD navigation observations lacked a qualifying walking line. A* retained
  the 22.01 m unmapped gap and 74 endpoint-notice observations.
- At sequence 1984, just after the close card exited at 13.18 m, an entrance
  reminder became eligible. It qualified on 23 observations. The capture has
  one recorded speech request, no engine outcome records, and one manual
  completion. Automatic cue observations never complete the route.
- Focused host suites passed for field replay (383), route visibility (378),
  placement and hazards (390), and camera lifecycle (91).
- The diagnostic Android Release build and final compile passed. The final
  compile reports the existing `SafetyCircleService.cs` nullable warning.
- The documentation catalog was regenerated. Verification reports the same
  25 broken links in older backup and validation files.
- The replay checks the navigation decisions. Verify the resulting ribbon,
  audible playback, and stall timing on the device using a new capture.
