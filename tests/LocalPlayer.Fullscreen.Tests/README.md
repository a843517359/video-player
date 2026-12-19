# Fullscreen layout checks

This Windows/STA console harness references the already-built application DLL. It constructs detached WPF trees, exercises the pure fullscreen layout and focus guard, and writes results/previews to `artifacts/fullscreen-tests`.

The default suite verifies the full-width bottom dock at 16 widths from 640 to 1920 DIPs. The video container and native host layout must fill the area above the dock, including when subtitle details expand. Hiding the dock must restore the entire viewport. The tests check for clipped and overlapping controls and restore the original layout across repeated fullscreen transitions. The detached WPF previews include `fullscreen-docked.png`, `fullscreen-idle.png`, `dock-640.png`, `dock-800.png`, `dock-1920.png` and expanded `dock-details-*.png` views.

Dark theme checks verify the speed and subtitle fields' click areas, label contrast, transport icons, progress fills and quality choices. The previews include `cinema-minimum.png` and `cinema-quality.png`.

After running the playback smoke suite, pass `--realvideo artifacts/smoke/rv20.rmvb` to check the live format warning and manual software decoding with its generated RealVideo fixture. This writes `realvideo-quality.png` in the fullscreen test output directory.

The opt-in `--video-drop` check uses the AVI from `scripts/Create-SmokeSample.ps1` and an independent process as the Windows OLE file source. Keep the pointer still while the test briefly positions its nearly transparent, non-activating window under it. The check covers the idle surface, black bars, fullscreen layout, multi-file order, matching subtitles and a separate subtitle drop. It cancels when the pointer leaves the test window.

The `--window-playback` suite also calls the registered video host's OLE target directly with a Windows file list. It verifies the copy effect, session replacement, queue ordering and a subtitle-only drop without moving a window under the pointer. Desktop hit testing and cross-process routing remain specific to `--video-drop`.

Visibility tests cover manual hide, deliberate bottom-edge reentry, H toggle, suppression of repeated toggles, suspension and idle timeouts. On wide screens the controls can move horizontally within the dock. The tests verify that the saved horizontal position survives resizing and fullscreen transitions, canceled drags restore the starting position, reset centers the controls and the old floating toolbar's vertical offset cannot move the dock over the video.

Sidebar checks exercise the header toggle, saved visibility, queue selection and video width. Slider tests cover the first click without keyboard focus, hit targets near both edges, rapid clicks before layout, drag clamping and capture loss. The optional playback checks verify live volume, seeking on release, three-second taps and held-key seeking in both directions. The separate playback smoke suite checks libmpv keydown and keyup events.

The optional `--drawer` check uses transparent, offscreen, non-activating owned windows to verify right-edge docking and modeless selection. Generate the local sample using `scripts/Create-SmokeSample.ps1` before running `--window-playback`. This mode plays video through libmpv in an offscreen HWND and compares the rendered frame size to the dock boundary with subtitles active. It also checks native OSD screenshots, single-press three-second seeks, navigation across an offline row, shuffle history, the first subtitle cue at double speed, independent subtitle rendering, restoration and fallback.

The same sample powers two launch checks. The `--window-playback` suite opens identically named videos from different folders and checks saved progress, active subtitles and queue replacement. The optional `--single-instance` test briefly starts the built player with an isolated profile. It minimizes the window, opens a relative path from a different working directory, then sends empty, multi-file and folder requests. It verifies that the original process and window handle remain active and each additional process exits.

Queue/resume regressions use independent preference directories under the test artifacts. They preserve offline queue rows across saves and playlist imports, identify unavailable files, refresh availability after reconnecting, and distinguish explicit removal from automatic restoration. They also verify a shared unknown-duration/near-end/EOF resume rule, stable paused-save timestamps and recent ordering, and one recency update per newly loaded session. Compact controls are checked against 564×286 and 548×270 client areas (smaller than the outer-window minimum), including a fullscreen roundtrip and restoration to normal layout. These are detached client-area checks, not measurements of real desktop window frames. Directory scans use the real natural-order reader or controllable delayed readers; a bounded local Dispatcher frame runs their UI callbacks without displaying any window. Regressions cover immediate queue availability, stale scans, ignored cancellation, later queue edits and closed sessions.

The compact idle check also verifies that the entire enabled "选择本地视频" button stays inside the clipped video area at narrow client sizes. Compact decorations and spacing restore to their original normal/fullscreen values; `compact-idle-client-564.png` previews this state.

Build the main application in Release first, then run the suite from the repository root in the isolated build environment.

```powershell
. .\scripts\ProjectEnvironment.ps1
Invoke-InProjectBuildEnvironment {
    & .\.tools\dotnet\dotnet.exe run --project tests/LocalPlayer.Fullscreen.Tests/LocalPlayer.Fullscreen.Tests.csproj --configuration Release "-p:RestoreConfigFile=$PWD\NuGet.Config" -p:UseSharedCompilation=false
}
```
