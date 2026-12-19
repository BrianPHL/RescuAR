# RescuAR routing

`IRoutingService` is the geographic routing contract. `HybridRoutingService`
prefers online OSRM/MLD and initializes offline A* only when required.
`MLDARIntegrationService` returns complete routes and publishes short AR windows
separately. The selected provider's result does not establish trustworthy AR placement.

## Inputs and policy

A* builds one cached `RoadGraph` from embedded road **and point** GeoJSON in
`Navigation/Data/Resources/`. Named regional files are supported; they are not
rejected because there is more than one file. Restriction points are required
for locked gates, walls and explicit pedestrian prohibitions.

When `CENTRAL_ROADS.geojson`, `CENTRAL_POINTS.geojson` and `routing-manifest.json`
are present, only that pair is active. Missing partners or mismatched data/policy
hashes fail validation. Otherwise primary and regional resources load together.
The exact embedded data/policy identity appears in startup diagnostics.

MLD reads original OSM PBF through `Navigation/Data/Dockerfile`, using
`profiles/evacuation-foot.lua` and the shared `evacuation-policy.json`.
A central PBF and manifest take precedence over historical regional inputs.
The server prints its dataset identity at startup. With a central bundle, OSRM
also returns the extraction's `data_version`. The Android app compares it with
its embedded bundle before using OSRM node annotations as walking-line evidence.
Map updates require a new extraction, image build and deployment.

See [QC_IMPORT.md](../Data/QC_IMPORT.md) for the common-source export and
activation procedure. A merged file cannot supply unmapped subdivision roads
or missing connecting corridors. Verified additions must reach both engines.

## Endpoint matching and routes

Both engines bound ordinary origin matching to 20 m and destination matching
to 50 m. A* uses a spatial segment index for both endpoints, temporary projected
endpoints, and multiple nearby candidates in one directed search. Weak components
prune candidates; directed traversal establishes reachability. Pedestrian one-way,
barrier, grade and hazard rules remain enforced. Same-segment endpoints can route
without detouring through stored vertices.
Central graphs use source OSM node IDs for junctions and point restrictions;
legacy resources retain coordinate matching. Colocated distinct source nodes
do not create a central routing connection.

Preference cost selects a route; physical geometry meters determine cumulative
progress and total distance in both adapters. No straight off-network connector
is added to the returned route. A checked road approach may retry from mapped
access within 50 m of the actual origin. Access lookup runs only after a direct
route fails, so offline graph construction does not delay valid online routing.

## Provider outcomes

| Outcome | Hybrid action |
|---|---|
| Internet unavailable | Use embedded A* immediately. |
| Transport failure or six-second online budget expires | Try A*. Caller cancellation propagates. |
| OSRM `NoSegment` | Report unmatched endpoint, then try bounded offline matching. |
| OSRM `NoRoute` | Return no route; do not override a disconnected online result. |
| Invalid server JSON/geometry | Report invalid response, then independently validate an offline route. |
| No safe online hazard alternative | Try hazard-aware A*, then validate the returned geometry. |

The primary Railway URL is the only default MLD endpoint. The historical
`FallbackBaseUrl` declaration does not enable a second server.

## Offline handoff during a trip

Network loss selects the local A* controller immediately when Android reports
the change. It preserves the downloaded route object, geometry provenance,
progress and established AR registration. The banner/map label reads
`A-STAR · saved MLD path` until validated A* geometry replaces the saved route;
the original route remains owned/rendered as MLD geometry. Accurate downloaded
geometry does not imply the API is still being contacted.

The saved path expires five minutes after the offline handoff. A confirmed
deviation, reverse walk, new hazard or changed destination can require a route
earlier. Expiry requests a background A* replacement only with a fresh qualified
measured position. The existing route stays active while calculation runs or a
candidate fails validation; expiry retries are at least 30 seconds apart.
Hazard restrictions still apply immediately. Leaving Camera or reconnecting
preserves the trip's offline selection and the original expiry and retry
deadlines. Re-entering Camera can request the overdue replacement once a
qualified position is available. Selecting another destination or ending the
trip clears the handoff. Explicit offline selection also controls hazard
replanning, regardless of the retained geometry's original algorithm.

## Camera navigation and AR

While Camera is visible, valid geographic routes are accepted before heading
acquisition finishes. GPS progress, confirmed deviation and arrival evaluation
continue during AR startup or pauses. Heading recovery reuses the active route
without restarting geographic progress. AR windows still require current session
heading, tracking, an anchor and independent road-entry evidence.

Floor chevrons require a contiguous mapped walkway or marked crossing ahead of
the user. A* carries walking access and source edge information with its route
segments. MLD can qualify segments when node annotations identify directed
walking edges in an identical central bundle. The accepted route is available
for geographic guidance while the app prepares the local evidence for AR. Once
ready, that evidence applies to the same route and the usual placement checks
can publish a window. The AR status and `NAV_QUALITY` distinguish mismatched
datasets, missing or unusable source nodes, and routes without an eligible
walking line. Legacy bundles, responses without matching identity and ambiguous
edges use the maneuver card and 2D Map. Sidewalk tags on a roadway centerline
supply no pavement geometry.

GPS paired with an AR pose must support the registered placement on the walking
line. Weak placement evidence holds the floor cues while geographic guidance
continues. Chevrons stay world-anchored and move through the window as the user
advances. A lightweight character points along the same route where the
qualified window has room for its footprint and a chevron. Under elevated
workload or power saver the decorative glow becomes static.

On a verified shared-road centerline, hovering chevrons follow the camera
position and a small character points along the same accepted route. These
direction-only chevrons shorten at bends, mapped-sidewalk boundaries and
unverified segments. The character yields to pavement guidance during handoff.
Verified sidewalks and crossings continue to use pavement placement. A* uses
its classified edges. MLD uses directed source nodes matched to the same
central dataset, including for centerline cues.

A strong relative-cue fix can show guidance immediately. Moderate evidence
and conflicting direction changes need two agreeing fixes. Up to 1.25 seconds
of retention helps bridge a short quality dip in the same tracking frame.
Off-route evidence, hazards, obstruction holds and invalid tracking suppress
the cue. The mapped-sidewalk path still requires two precise fixes and a
supported ground registration. It can bridge one weak fix within its existing
evidence lifetime. Geographic progress and arrival remain independent of the
two visual modes.
Near the end of an A* or MLD route with an unmapped gap to the selected destination,
Camera explains where mapped guidance ends and asks the user to verify marked
pedestrian access. It does not extend the walking route across the gap. Add an
entrance or walkway to the data only after its real location and access are verified.

The Camera banner, maneuver card and route locator use the window applied to a
compatible presented camera frame. Geographic maneuvers continue during recovery.
Returning to cyan maneuver cues requires distinct stable camera frames.
A screen-relative locator can help point
the phone toward the drawn route when it is outside the viewport. If the route
is held or unavailable, the card uses geographic guidance and does not ask the
user to follow invisible cyan geometry.

A validated MLD replacement can carry its existing geographic-to-AR transform only
with fresh paired GPS, the same session/tracking/world/heading frame, supported
registration and consistent position. It retains road-entry status only when
already following the road and both measured and tracked position meet the
existing five-metre entry limit on the new corridor.
Otherwise normal acquisition applies. Acceptance seeds the new route's own
position/progress and attempts publication immediately; it does not wait solely
for the next GPS callback. No synthetic GPS or arrival evidence is created.
On an active MLD route, an expired AR reference contradicted outside its
uncertainty is withdrawn. Fresh, accurate, high-confidence fixes and coherent
walking in the same tracking frame can seed a new display reference. Existing
publication gates still qualify the replacement draw, and geographic guidance
continues with the accepted route during recovery.

A* replacements use directed common-corridor matching to remap accepted progress
and GPS/PDR evidence. They retain existing registration uncertainty, support age
and pending corrections rather than reseed from the disputed replacement fix.
Missing registration requires two later independent observations. Geographic
acceptance can therefore succeed while AR remains held. Qualified A* previews
can bridge up to eight seconds, with trip/geometry/window/frame ownership and
position, heading, hazard and tracking checks still enforced. MLD generation and
projection do not use this replacement policy.

Ground-anchor refinement monitors both horizontal movement and sustained yaw
change in the same ground reference. A qualified correction invalidates the
old world registration and requests heading/registration requalification; it
does not infer geographic north from an anchor rotation. While a correction is
pending, current-frame tracked motion may collect recovery evidence, but route
publication stays held until the normal recovery requirements pass. Initial GPS
bias and absolute compass error still require physical field measurements.

The Android draw loop skips presentation when the camera background is absent,
stale or from a different render generation. It never samples the single camera
target during an unfinished conversion. Camera health requires a distinct
completed frame and measures freshness from the original acquisition time.
When that receipt expires or Android starts recovery, the opaque overlay masks
the frozen image while geographic directions and the 2D Map remain available.
A prolonged interruption prompts the user to switch to the 2D Map. The separate
worker watchdog and presentation checks use the same serialized camera restart.
Recovery and normal pauses retire queued frames before resuming, including when
the graphics generation stays the same. A new completed camera frame clears the
cover. Floor and direction-only cues still need their own post-recovery pose
and route evidence. Direction-only and ordinary obstacle status use completed
cue presentation. A manual obstruction hold leaves **Resume AR** available.
Route changes do not restart ARCore. After tracking recovery or a world-frame
change, spatial overlays wait for a pose from the new tracking frame.

Depth uses the native image timestamp and projection from the matching camera
pose. The route obstruction check looks for raised geometry within the mapped
walking corridor. It can hide the full world guidance when the corridor appears
blocked. Missing or stale evidence cannot clear a confirmed hold. The geographic
guidance and 2D Map remain available. A compatible Depth frame can be reused by
the renderers for up to 250 ms while its tracking epoch, world frame and zoom
still match. Permanent surface detach
stops draws and hands off Vulkan cleanup before a replacement graphics context
can start. During an app-controlled switch to 2D, the map opens while the AR
surface finishes its in-flight frame. The handler stops admitting new frames
and the page hides the surface after the acknowledgement. Temporary surface
recreation retains the graphics context and Android-driven detach still drains
its active native work.

Both engines use the same native location subscription. Navigation acquisition
wakes on candidates and on the existing collection/request deadlines. Precise
fixes clearly outside the full route can vote between scheduled assessments.
This path still requires three distinct, spaced fixes spanning at least three
seconds, a fresh geographic observation and a clear route-wide separation
beyond the match corridor and reported uncertainty. Ambiguous deviations use
the scheduled assessments. Near-destination holds, cooldowns and route
replacement checks still apply.

Online routing can continue if the offline graph fails. Arrival and mapped road
access are held until the restriction graph is available; missing barrier data
never authorizes check-in. GPS vicinity requires fresh, accurate independent
observations within the configured boundary and remains informational. A new held
or conflicting location observation revokes arrival eligibility, including for
a dialog already open. Close, independently qualified fixes can show a destination
cue in AR and 2D and speak it once per trip when voice is enabled. The cue is based
on measured geographic evidence. The visual card first qualifies within 10 m and
can remain through 13 m with fresh, eligible observations. Speech still requires
close evidence within 10 m. If the close card exits while a fresh fix still
qualifies for confirmation, the maneuver card asks the user to check the
entrance. Rounded remaining route distance is for display.

Automatic completion is shared by A* and MLD in Camera AR and 2D Map. The
accepted route must finish at a reviewed pedestrian entrance with the correct
directed approach. A series of precise measured fixes must show the approach
and a short dwell at the entrance, with corroborating route progress and clear
road and hazard access. Completion ends navigation and announces arrival once
if voice is enabled. The manual confirmation remains reachable in both views
when its measured-location requirements qualify.

Ship reviewed entries in the packaged
[verified entrance list](../../../RescuAR.MAUI/Resources/Raw/verified-arrival-entrances.json).
Schema version `1` uses an `entrances` array.

| Field | Reviewed input |
| --- | --- |
| `facilityId` | Stable ID from the evacuation center directory |
| `datasetId` | Exact shared routing dataset ID used by the build and MLD |
| `entrance` | Entrance `latitude` and `longitude` in WGS84 |
| `approachStart` | Reviewed start of the direct pedestrian approach, 12–35 m from the entrance |
| `clearHalfWidthMeters` | Clear distance on each side of the approach center, 3–8 m |
| `verificationReference` | Reference to the site survey or access review |

Record one entrance per facility and dataset. Check that the A* and MLD route
geometry actually follows the reviewed approach and ends at the entrance. An
empty list or an unmatched entry leaves the manual flow available. Facility pins
and route endpoints alone are insufficient to add a reviewed entry.

Camera currently owns this navigation state. Leaving Camera stops its progress
loop. Shared background/map navigation is a separate change.

## Hazard updates and emergency shelters

Hazard snapshot changes reassess the active route independently of GPS polling.
Known unsafe guidance is held promptly. A replacement still needs a fresh,
qualified measured origin, and the final route is checked against the latest
known exclusions before acceptance. An expired feed is shown as expired. Its
last known exclusions stay in effect until a complete newer snapshot replaces
them.

With no user-selected destination, emergency guidance can choose a shelter from
a live directory updated within two minutes. Automatic selection requires an
open or operational shelter with reported free capacity and a validated walking
route. A user's choice takes precedence during lookup. If automatic selection
cannot verify an eligible route, Camera opens the existing 2D shelter chooser.

## Validation

Use the [current field procedure](../../../docs/field-testing/README.md) for
candidate packaging, current registration/Depth policy and the two-device walk
matrix. Earlier batch reports describe their own revisions. Select relevant host
checks rather than treating a full regression run as required for every edit.

From the repository root:

```powershell
dotnet run --project tests/RescuAR.RegressionChecks/RescuAR.RegressionChecks.csproj -- --field-cadence
dotnet run --project tests/RescuAR.RegressionChecks/RescuAR.RegressionChecks.csproj -- --offline-handoff
dotnet run --project tests/RescuAR.RegressionChecks/RescuAR.RegressionChecks.csproj -- --ar-audit
dotnet run --project tests/RescuAR.RegressionChecks/RescuAR.RegressionChecks.csproj -- --ar-chevron-guidance
dotnet run --project tests/RescuAR.RegressionChecks/RescuAR.RegressionChecks.csproj -- --field-replay
python tests/routing-bundle-checks.py
./build/Verify-ARCoreReleaseReadiness.ps1
```

For routing-bundle changes, run the Python check with Python 3.11+ available.
Repeat the relevant field walks with full-session logs after installing the rebuilt
app. Record app and server data identities, route result, GPS match, AR hold reason
and arrival decision. Host checks do not verify device placement, mapped coverage
or the deployed server.

Diagnostic builds automatically include exact GPS and policy-stage inputs in
ordinary logs. See [local replay](../../../docs/field-testing/navigation-replay.md)
for extraction, quality checks and machine reproduction before another walk.
Production-profile redaction remains enabled.
