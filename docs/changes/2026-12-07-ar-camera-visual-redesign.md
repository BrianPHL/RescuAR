# AR camera visual redesign

Date: 2026-12-07 (Asia/Manila)

Starting source: `dev` at `2e12a96`

## Changes and purpose

- Restyled the live AR Route and Flood Depth interface in [CameraPage.xaml](../../RescuAR.MAUI/Views/Camera/CameraPage.xaml) and [CameraPage.Layout.cs](../../RescuAR.MAUI/Views/Camera/CameraPage.Layout.cs). Centered status notices, narrowed the guidance stack, compacted the turn card, and aligned the bottom controls. The startup cover stays opaque while the camera prepares.
- Flood notices stack when both the depth and floor calibration messages are visible. Amber distinguishes simulated heights from flood information. The existing Flood Depth action and route action have separate positions to prevent one covering the other.
- Restyled the [flood simulation sheet](../../RescuAR.MAUI/Views/Camera/CameraPage.FloodSimulation.cs) with a rounded inset surface, a teal slider and primary action, and outlined secondary actions. Scrollable content accommodates a short viewport. The slider range, values, and action handlers retain their existing behavior.

## Decisions and scope

- Used the AR Route idle, active, and advisory screens and the Flood Depth preview and adjustment screens in the [Figma redesign](https://www.figma.com/design/aCsNAkYuSIsNHeINIzvfpM/RescuAR?node-id=2971-2431), alongside the AR guidance and flood screens in the [repository appearance reference](../design/README.md). Reused the mobile Open Sans typography, Lucide controls, and existing teal action color. The Figma styling is suggestive. The live feed, navigation and status data come from the existing app.
- Shared UI restores its previous layout in 2D Map. Camera startup, zoom, flashlight, tracking, alerts, routing, arrival, flood depth, and the underlying renderer retain their existing rules and handlers. This visual change does not revise the operating contracts in the owning guides.

## Verification

- Android Release build passed with `dotnet build RescuAR.MAUI/RescuAR.MAUI.csproj -c Release --no-restore -p:RescuArDiagnosticBuild=false` from the repository root. It reported one existing nullable warning in `SafetyCircleService.cs:274` and zero errors. The restricted run failed in the Evergine add-on resolver before compilation. The retry with access to installed dependencies passed.
- Parsed the XAML and compared named control types, visibility defaults, handlers, and bindings against the starting revision. Verified that 17 protected subtrees, including the 2D map views and shared modal content, match the original markup.
- Regenerated the documentation catalog. The link checker reported 25 missing targets in the archived hotline backup and October field validation reports. It reported no missing links in this change record.
- Device appearance is pending. Check AR Route and Flood Depth on narrow portrait and short landscape screens, including larger system text. Confirm centered notices and tappable controls, then switch between the camera modes and 2D Map to compare the existing 2D layout. In Flood Depth, confirm the simulation sheet scrolls when necessary and its Apply, Close, and Clear actions remain reachable.
