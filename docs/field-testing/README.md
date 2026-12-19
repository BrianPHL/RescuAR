# Current Android field procedure

Aligned with source on 2026-11-05, starting at `dev` revision `60986f0` plus the
[A* continuity, arrival and exact replay changes](../changes/2026-11-05-navigation-replay-and-astar-continuity.md).
The [November 27 trip guidance changes](../changes/2026-11-27-ar-trip-guidance-safeguards.md)
extend the arrival, hazard, shelter selection and offline re-entry cases.
The [AR release gate and profiling record](../changes/2026-11-27-ar-release-gate-and-profiling.md)
tracks package identity and performance evidence for the Phase 3 candidate.
This is the current procedure. Dated reports retain their own candidate results;
none establishes acceptance of a later build.

## Build and identify the candidate

Keep the pinned [compatibility profile](../../ARCORE_DEPENDENCY_COMPATIBILITY_MATRIX.md).
From the repository root, build a diagnostic candidate for field evidence:

```powershell
$fieldRevision = (git rev-parse HEAD).Trim()
$projectFile = (Resolve-Path ./RescuAR.weproj).Path
./build/Verify-ARCoreReleaseReadiness.ps1
dotnet publish RescuAR.MAUI/RescuAR.MAUI.csproj -c Release -f net9.0-android -r android-arm64 -p:AndroidPackageFormats=apk -p:RescuArDiagnosticBuild=true "-p:EvergineProjectFilePath=$projectFile" "-p:RescuArSourceRevision=$fieldRevision"
```

If source has uncommitted edits, retain the diff and identify the candidate with
an explicit revision suffix; HEAD alone cannot identify modified source. Record
the exact output APK's SHA-256 and packaged source/build profile. Use that same
APK on both devices. Historical APKs under ignored `artifacts/` may exist only on
the original machine; a filename in a report is not a reproducible source release.

Run package verification against the exact candidate path:

```powershell
./build/Test-ARCorePackage.ps1 -ArtifactPath "<absolute-path-to-candidate.apk>" -ExpectedDiagnosticBuild true -ExpectedSourceRevision $fieldRevision -OutputDirectory artifacts/package-evidence
```

Native ELF verification needs the configured NDK tools. For rebuilding the native
bridge and recording provenance, follow the
[CI sequence](../../.github/workflows/arcore-native-bridge.yml). A production-profile
package must explicitly use `RescuArDiagnosticBuild=false` and be checked with
`ExpectedDiagnosticBuild=false`. Local Release builds default to diagnostics on.

## Current policy and expected behavior

- Camera initial registration seeds from one already qualified, pose-paired
  observation. A* replacement without retained registration requires two later
  independent observations. Registration does not replace independent road-entry,
  heading, tracking, ground, hazard or arrival checks.
- Fresh accepted geographic observations can update map position, guidance and
  arrival while AR placement is held. A stale map marker ages visibly and cannot
  become fresh routing or arrival evidence.
- Informational vicinity still needs two distinct qualifying fresh observations,
  precision/destination ownership and mapped-barrier checks. Current policy allows
  up to 30 seconds between qualifying observations; this does not relax each
  observation's freshness requirement. Held or conflicting geographic readings
  cannot vote. Vicinity leaves guidance active. Trip completion requires an
  eligible user confirmation or a measured approach and dwell at a reviewed
  entrance. Pin overlap alone is insufficient for verified entry.
- When a fresh held or conflicting fix arrives, the arrival action must become
  unavailable. If the confirmation dialog is already open, accepting it must
  leave the route active. A later qualified fix can enable a new confirmation.
- The close arrival cue uses fresh, consistent position observations for the
  selected destination and verified mapped access. The rounded remaining route
  distance is a separate display value. Expect one spoken cue per trip with
  voice enabled, shared across AR and 2D. The card still appears with voice muted.
  A trip with a reviewed entrance can complete automatically after the measured
  arrival checks pass. Other trips use the manual confirmation.
- Live tracked visual continuity is bounded by time, distance and frame/route
  ownership; it does not create geographic progress or arrival evidence.
- A* and MLD floor guidance stop where mapped walking geometry ends. On
  unsupported spans, the geographic card and 2D Map remain available. The Camera
  locator and AR maneuver card use a compatible applied route and presented
  camera frame. Current online MLD routes without walking-line evidence continue
  with geographic guidance.
- Network loss switches the controller label to `A-STAR · saved MLD path`,
  preserving the downloaded route and placement until a validated replacement.
  Saved geometry expires after five minutes; confirmed deviation/hazard can
  require an earlier replacement. Fresh position and normal safety checks still
  gate acceptance. Leaving Camera and reconnecting preserve the original expiry
  and provider ownership for the retained trip.
  Same-corridor A* replacement remaps progress while retaining registration
  uncertainty and support age. An unsupported transform holds AR instead of
  immediately reseeding from the same disputed fix. Qualified A* previews retain
  the existing eight-second ceiling and all ownership/position/hazard gates.
- Missing camera background blocks scene presentation. Brief conversion gaps
  must not reveal a skybox; sustained interruption shows camera recovery and
  eventually offers 2D Map. Camera acquisition tolerates brief missing frames,
  attempts one serialized restart per interruption, and exposes 2D Map on
  persistent failure. No route change intentionally restarts ARCore.
- After tracking recovers, AR overlays wait for a camera pose within the new
  tracking epoch and world frame. A Depth image needs its own matching camera
  pose before it can contribute to an overlay. Reuse is limited to 250 ms and
  the same tracking epoch, world frame and zoom.
- Diagnostic logging does not bypass Depth crash protections. SM-A546E/API 34
  and SM-A546E or SM-A156E/API 36+ retain the baseline quarantine. A controlled
  diagnostic experiment requires `rescuar.arcore.force_depth_on`; explicit
  `force_depth_off` takes precedence. A qualified AR route requests obstruction
  Depth where supported. A thermal pause can withhold it while geographic
  guidance remains available.

The [November 2 cadence recovery report](2026-11-02-samsung-honor-cadence-recovery.md)
records the prior cadence change and its local candidate evidence. The earlier
[device reliability](2026-11-02-device-reliability.md) and
[route regression](2026-11-02-ar-route-regression.md) reports describe superseded
startup candidates. Their field targets remain targets, not verified results.

## Focused host checks

From the repository root, run the shared release gate with PowerShell 7, a .NET
9 SDK, the .NET 8 runtime and the pinned Evergine Core add-on available to the
build user. The gate builds the normal Evergine regression project once with
`RescuAR.weproj`, then runs the focused AR suites.

```powershell
./build/Test-ARCoreRegression.ps1
```

For an already restored checkout, add `-NoRestore`. A host check or successful
APK build does not measure street alignment, device sensor cadence or crash freedom.
Before another physical walk, follow [exact capture and local replay](navigation-replay.md).
The existing November 5 logs support a synthetic relative reconstruction only;
their redacted absolute GPS cannot be recovered.

## Manual device matrix

On Honor X9B and Samsung Galaxy A54, record three A* and three MLD trips using
the same known route and walking direction, including a reverse journey. Retain
a matching screen recording and logs for each trial.

1. Confirm candidate identity and Precise location. Test A* offline and MLD online;
   record the actual route-provider label rather than infer it from connectivity.
2. Start with the ground visible, then walk, stop and turn the phone. Expect fresh
   measured position and geographic guidance to continue while any AR hold reason
   identifies the missing input. Check AR recovery once qualified inputs return.
3. Switch AR → 2D → AR and stop/restart guidance. Expect accepted-route continuity,
   visible measured/aged position and frame requalification. Also test background/
   resume and a brief tracking interruption. After a world correction, expect old
   geometry to stay hidden until heading/registration qualify in the corrected
   frame, then recover without a permanent heading-evidence reset loop. Record
   rotation-related corrections separately from horizontal anchor movement;
   turning the phone alone must not be interpreted as an anchor correction.
4. Make a safe permitted deviation. For MLD, distinguish a replacement request from
   accepted replacement geometry. Record origin/destination and observed detour in
   private field evidence rather than public issue text.
5. Approach the destination and wait for two distinct qualifying observations.
   Expect informational vicinity first and a single automatic cue when close
   arrival evidence qualifies. Walk around the marked entrance and check that the
   card stays visible with reliable fixes through 13 m after initial eligibility.
   Switch between AR and 2D and check that speech does not repeat. Repeat with
   voice muted and check that the card still appears. Record audio for the
   unmuted trial and compare it with the Android speech request, start and final
   outcome in the logs. At the entrance, walk beyond 13 m with an eligible
   confirmation fix and check that the card explains how to confirm at the entrance.
   Check that approximate 0 m with poor GPS or across a mapped barrier does not
   announce arrival. Where the trip has no reviewed entrance, check that **Keep
   guiding** retains the route and that manual confirmation is reachable above
   or within the navigation footer in AR and 2D. For an A* or MLD route with an unmapped final gap,
   inspect the endpoint and real entrance separately. Expect explicit walking
   access guidance at the mapped endpoint. For a reviewed entrance, approach
   via the verified walkway and pause at the entrance. Expect one automatic
   completion and a distinct `VERIFIED_ENTRANCE` log. Repeat with the alternate
   engine and switch to 2D before arrival. An opposite-side pass must keep
   guidance active.
6. Retest camera entry/exit, ground and flood features with baseline Depth policy.
   Record any separate Depth/occlusion experiment as a different configuration.
7. Start online MLD, then disable **all** internet transports while staying on the
   route. Expect `A-STAR · saved MLD path` promptly after Android reports the loss,
   unchanged saved geometry/progress, and no handoff-triggered camera restart.
   Continue beyond five minutes: expect background local refresh with fresh GPS,
   retained safe guidance if refresh fails, and qualified placement continuity.
   Separately test a safe deviation before expiry and reconnect during the trip;
   both must retain local controller ownership. Record actual placement, camera
   gaps and recovery messages; host checks do not establish these results.
8. Leave Camera after an offline handoff. Return once while still offline and
   once after reconnecting in a separate trial. Expect the same route and A*
   controller, with the five-minute timer measured from the original handoff.
9. In a controlled test, publish a route-blocking hazard while GPS is stalled.
   Expect the unsafe section and its turn instructions to be held promptly.
   Expect any detour request to wait for qualified GPS. While a route request is
   already running, change the applicable hazard and verify the old result
   cannot replace guidance through the affected section.
10. Trigger the emergency shelter flow with a full or unreachable nearest
    shelter. Expect a validated route to an eligible shelter or the shelter
    chooser. Select a shelter manually while automatic selection is pending and
    verify that the late result preserves the user's choice.
11. Run 20 Camera exit/re-entry cycles and test background/resume. Interrupt
    the camera if the device permits, then restore access. Expect recent camera
    frames after recovery or the 2D fallback if recovery is exhausted. During
    rapid exit/re-entry, verify one Vulkan cleanup acknowledgement per retired
    graphics generation and no frames from that generation afterwards.
    Check that the selected tab matches its contents during a rapid AR/2D switch.
    Open 2D with a slow or unavailable basemap and check that route instructions
    remain visible and the foreground route summary describes the missing detail.
12. On a Depth-capable device allowed by the baseline policy, pan quickly with
    flood and route overlays active and briefly interrupt tracking. During the
    interruption, expect old occlusion and placement to drop out until compatible
    camera, pose and Depth data return. Record mask misalignment, camera gaps or
    image exhaustion.
13. From a safe standing position, compare a clear mapped walking segment, an
    object beside the segment, and staged obstructions in the segment such as a
    parked vehicle and a thin post. Keep the Depth configuration the same. Record
    when the full chevron trail, character and locator disappear, whether adjacent
    objects cause false holds, and when the overlay returns. Turn the camera away
    during a confirmed hold to check that missing coverage does not clear it.
    Repeat on the baseline Depth-disabled device and record the unavailable state.
14. Repeat the MLD walk through the alignment hold while collecting exact logs.
    Track the elapsed time between withdrawal of the expired reference and a
    newly registered camera draw. Verify that the text and route distance keep
    updating during the hold and that any returning chevrons follow the sidewalk.

Before a disconnected walk, connect the recording phone over ADB and start the
field logger from the repository root. Start a short route, then verify that the
logger persisted a navigation event. Disconnect and reconnect USB briefly, then
run `-Verify` again before leaving:

```powershell
./RescuAR-FieldLog.ps1 -Start -AppOnly
./RescuAR-FieldLog.ps1 -Verify
```

After the walk, run `./RescuAR-FieldLog.ps1 -Collect`. An incomplete capture can
include separate Android ring-buffer recovery. The recovery can still have
missing events, and the primary capture remains marked incomplete.

For a connected trial, collect existing device evidence from the repository root:

```powershell
./build/Capture-NavigationFieldEvidence.ps1 -DeviceSerial DEVICE_SERIAL -TrialName honor-astar-outbound -OutputDirectory artifacts/field-trials/honor-astar-outbound
```

The collector reads existing logs/device/package information, attempts the
installed APK checksum, and exports exact navigation replay from diagnostic logs
without a separate capture prompt or switch. Production builds retain redaction.
It does not launch the app or change device settings. Use a new output directory
for each trial.
For a provider-controlled diagnostic trial, the retained device reliability report
lists the launch override; record that override explicitly.

## A* walking-line and camera guidance checks

Repeat the walking-line checks with A* and MLD. Use the same identified
diagnostic APK on the Honor X9B and Galaxy A54. Keep
the default Depth settings. Confirm the active provider and keep a matching
screen recording and private field capture. Choose a safe route with a mapped
footway or separate sidewalk, a corner, and a stretch of ordinary road or an
unverified entrance. Include a marked crossing if one can be observed safely.

For the Marikina positive check, the packaged central bundle and the production
MLD response both qualified a 116.7 m corner on the north side of Shoe Avenue
near Marikina City Hall in Sta. Elena. The tested public pins were
`14.633756,121.098660` and `14.634167,121.099386`. Check that the selected
evacuation route actually includes the two mapped footways before assessing AR.
The A* graph and the directed MLD matcher supplied a continuous walking line
for the public fixture. Physical placement and access still need the phone
walk. [First footway](https://www.openstreetmap.org/way/1123598401) ·
[Second footway](https://www.openstreetmap.org/way/1123598402)

1. Start on the mapped path. Once tracking and alignment qualify, expect a
   trail of glowing cyan chevrons on the mapped path and a character pointing
   along it where there is room. Measure the lateral placement against known
   sidewalk edges. Check a parallel sidewalk and a building corner for sideways
   jumps and misleading placement.
2. Approach the end of mapped walking geometry. Expect the ground chevrons
   and character to stop at the boundary. On a verified centerline-only road,
   expect hovering chevrons and a small pointing character labeled **Direction
   only**. Move laterally along a safely accessible sidewalk and pan the phone.
   Both cues should follow the camera while pointing along the route. Verify the trail
   shortens before the next bend. If the next span is unknown, expect the
   geographic instructions and complete 2D Map route. On the next mapped
   footway, expect the ground cue to return after alignment qualifies.
3. From a safe stationary point, pan left and right across the path and turn
   the phone back toward it. Expect the chevrons to stay fixed in the world and
   a locator only when the drawable route is off-screen. Walk slowly forward.
   Expect chevrons to disappear behind progress and appear ahead as the trail
   advances. At the corner, check that the trail and character turn with the
   path and that the maneuver card agrees.
4. Switch AR → 2D → AR and briefly interrupt tracking. Expect geographic
   guidance until the view has a current tracked frame. Check that a single
   weak GPS fix can retain a qualified cue briefly, that a conflicting turn
   confirms its new direction, and that the cue clears on a confirmed
   deviation, hazard or explicit obstruction hold. When it returns, check for
   old chevrons or contradictory prompts. Repeat with both providers.
   If the camera stalls, verify that the recovery cover hides the frozen frame,
   chevrons and character promptly while preserving the instruction and 2D Map
   action. A new completed camera frame clears the cover, then qualified
   tracking and route evidence restore the cue. Test both mapped ground and
   direction-only cues. During a manual obstruction hold, verify **Resume AR**
   stays available even while arrows are hidden.
   For an MLD trip with geographic guidance only, capture the app and server
   routing data identities and the reason walking-line evidence was unavailable.
5. At the destination, check that proximity leaves the route active until the
   verified-entrance policy or manual confirmation completes it. The completion
   screen should distinguish the two sources. Record the centerline character
   state in `NAV_RELATIVE_CHEVRONS` with `guideEnabled` and `drawCompleted`.
   In a qualified final straight approach with manual confirmation available,
   expect a single entrance card with approximate route distance. Check a last
   turn or mapped crossing separately to ensure its instruction stays visible.

Record clip times for the first useful chevron, boundary exit and re-entry,
corner, and any cue or overlay mismatch. Collect the log bundle immediately
after the trial with [the field collector](navigation-replay.md#collect-and-extract).

## Performance measurement

Use one verified diagnostic APK on both devices and compare the installed hash
against its package report. Record OS, ARCore version, route, provider, Depth
mode, movement, battery and starting thermal conditions. Use a fresh app process
for each trial and label AR guidance, flood visualization and 2D fallback trials
separately. Include Camera entry and a sustained route segment in the AR trials.
Capture the trial promptly so startup and timing records remain in Android's logs.

The field collector writes `ar-performance-profile.json` alongside replay evidence.
To reprocess saved logs from the repository root:

```powershell
./build/Export-ARPerformanceProfile.ps1 -LogPaths "<bundle>/navigation-logcat.txt" -TrialManifestPath "<bundle>/trial.json" -OutputDirectory "<bundle>"
```

Review sample counts and run boundaries before comparing frame intervals, camera
gaps, native image import, conversion and scene draw/present time. First-camera
timing starts when the image worker starts. Use the recording to measure the full
time from Camera entry. The first route overlay measures qualifying geometry in a
completed draw. Camera gaps are measured between distinct presented images, so
record any outage that lasts through the end of the trial separately. Conversion
timing includes time until the app observes GPU completion. Managed heap samples
and post-trial Android process memory snapshots describe different things. Report
growth only when the trial contains comparable samples over time. Compare a
clear-path walk and a blocked-path walk on the same route and device. Record
Depth availability, frame cadence, workload mode, battery temperature and
placement/obstruction outcomes together. During naturally occurring warm or
power-saving operation, confirm that decorative animation can stop while the
placement confidence requirements remain in force.

On diagnostic builds, align `ARCORE_CAMERA_FREEZE` with the clip and trace. Its
native frame IDs and monotonic ages mark the most recent acquisition, conversion
start, submission, completion and completed presentation. A value of `-1` means
that stage had no matching sample. Correlate `NAV_ROUTE_STARTUP` milestones for
intent, eligible location, provider result, route apply, first camera, maneuver
and cue. Compare camera and route timing before changing timeouts.

Use the individual slow samples and Android skipped-frame/render-stall events
in the performance report to compare logcat times and process IDs. Slow samples
carry monotonic completion times as well. Older bundles only timestamp timing
batches, so their batch timestamps can locate nearby work but cannot identify
which operation occupied an individual stalled frame.

For a recurrent stall on Android 12 or later, capture a 90-second Perfetto trace
with the diagnostic APK. From the repository root, pick a unique trial name and
replace `DEVICE_SERIAL` with the device under test:

```powershell
$trial = 'a54-return-stall-01'
$remote = "/data/misc/perfetto-traces/rescuar-$trial.perfetto-trace"
New-Item -ItemType Directory -Path artifacts/field-traces -Force | Out-Null
Get-Content -Raw build/RescuAR-StallTrace.pbtxt |
    adb -s DEVICE_SERIAL shell perfetto --background-wait --txt -c - -o $remote
# Walk the trial segment and let the 90-second capture finish.
adb -s DEVICE_SERIAL pull $remote "artifacts/field-traces/$trial.perfetto-trace"
```

Collect the matching field logs. Align the trace counter
`RescuAR.AR.ProfileMonotonicMs` with `slowTiming.monotonicMs`, then compare
app UI and AR sections, thread scheduling, camera conversion and the Android
frame timeline around the stall. Compare `PresentationSuspendRequested` and
`PresentationSuspendAcknowledged` during the 2D switch, and check GPU-idle,
swapchain, GPS fusion lock, and map viewport slices if a stall recurs. Repeat
with screen recording disabled and compare long frames and heat over comparable
walks. Use `NAV_REROUTE_ADMISSION`, the provider result and the first presented
cue or map render to measure confirmation time and time to visible guidance.

## Acceptance boundary

Record the build, device/OS/ARCore versions, provider, Depth flags, visible failure
time and relevant location/heading/registration/quality log messages. Measure
placement at known street/sidewalk references; GPS/compass consistency alone does
not establish surveyed alignment. Sustained useful AR, recovery-time/visibility
and placement targets remain unverified without those measurements.

Use the performance report to decide whether to investigate Vulkan import reuse
or multiple conversion targets. Compare equivalent trials and keep unmeasured
metrics open. Source operation-count checks establish bounded lookup work, not
device FPS, battery savings or a measured Vulkan bottleneck.

Report actual results and matching evidence before further behavior-dependent
fixes. The [finding matrix](../../ARCORE_FINAL_FINDING_VALIDATION_MATRIX.md)
requires device evidence independently of builds and host checks.
