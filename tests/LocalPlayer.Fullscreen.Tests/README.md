# Fullscreen layout checks

The responsive overlay case measures the actual transport controls at ten widths from 640 to 1920 DIPs. The optional `--drawer` check uses transparent, offscreen, non-activating owned windows to verify right-edge docking and modeless selection. The `--window-playback` run includes native OSD screenshots, single-press three-second seeks, navigating across an offline row, shuffle history, the first subtitle cue at double speed, independent subtitle rendering, restoration and fallback.

This Windows/STA console harness references the already-built application DLL. It constructs detached WPF trees, exercises the pure fullscreen layout and focus guard, and writes results/previews to `artifacts/fullscreen-tests`.

The default suite uses detached WPF controls and runs without a native video window. It verifies video bounds at 1920×1080 and 960×540, transient controls without video resizing, repeated enter/exit, original parent/layout restoration, and focus classification. The separate `--window-playback` mode uses real libmpv in an offscreen HWND and the application's window callbacks to verify automatic subtitles and handling an unavailable file during playback. Generate the local sample using `scripts/Create-SmokeSample.ps1` before running this mode.

Overlay checks cover the pure visibility policy (manual hide, deliberate bottom-edge reentry, H toggle, suspension, dragging and idle timeouts) and its WPF integration. They also verify drag/hide/reset header controls, held-H repeat suppression, custom placement across fullscreen cycles, default position reset and canceled-drag restoration. `fullscreen-overlay.png` is a detached rendering of the actual floating control surface; `overlay-position-diagnostics.json` records geometry during a position roundtrip.

Queue/resume regressions use independent preference directories under the test artifacts. They preserve offline queue rows across saves and playlist imports, identify unavailable files, refresh availability after reconnecting, and distinguish explicit removal from automatic restoration. They also verify a shared unknown-duration/near-end/EOF resume rule, stable paused-save timestamps and recent ordering, and one recency update per newly loaded session. Compact controls are checked against 564×286 and 548×270 client areas (smaller than the outer-window minimum), including a fullscreen roundtrip and restoration to normal layout. These are detached client-area checks, not measurements of real desktop window frames. Directory scans use the real natural-order reader or controllable delayed readers; a bounded local Dispatcher frame runs their UI callbacks without displaying any window. Regressions cover immediate queue availability, stale scans, ignored cancellation, later queue edits and closed sessions.

The compact idle check also verifies that the entire enabled "选择本地视频" button stays inside the clipped video area at narrow client sizes. Compact decorations and spacing restore to their original normal/fullscreen values; `compact-idle-client-564.png` previews this state.

Build the main application in Release first, then run with the repository's isolated build environment:

```powershell
. .\scripts\ProjectEnvironment.ps1
Invoke-InProjectBuildEnvironment {
    & .\.tools\dotnet\dotnet.exe run --project tests/LocalPlayer.Fullscreen.Tests/LocalPlayer.Fullscreen.Tests.csproj --configuration Release "-p:RestoreConfigFile=$PWD\NuGet.Config" -p:UseSharedCompilation=false
}
```
