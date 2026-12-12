# Third-party dependencies

The application source is maintained separately from the downloaded development
tools and native playback binary. Setup does not install or modify system-wide
software. Generated sample media is original test content from
`scripts/Create-SmokeSample.ps1`.

## .NET SDK 10.0.402

- Publisher: Microsoft / .NET Foundation and contributors.
- Official metadata: https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json
- Download: https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.402/dotnet-sdk-10.0.402-win-x64.zip
- Archive SHA-512: `ae4fd528cb7e9f6af6aaf7de36715a69f761f183744f1bb3025d19f5a92447090ec561410e46266c1d10a63781ed6f3de771760bc76c876d87daabc367b898cd`
- Local path: `.tools/dotnet`; development tooling, not application source.
- The archive includes Microsoft's `LICENSE.txt` and
  `ThirdPartyNotices.txt`. Preserve those notices if redistributing it.

## libmpv Windows x64

- mpv project: https://github.com/mpv-player/mpv
- Upstream binary-provider listing: https://mpv.io/installation/
- Build provider: shinchiro, https://github.com/shinchiro/mpv-winbuild-cmake
- Pinned release: https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261021
- Archive: `mpv-dev-x86_64-20261021-git-e471496c56.7z`
- Archive SHA-256 from GitHub's release asset metadata:
  `efc719eff3dc5954b4a5efc800632808bcec01cc9034940dd14e5eb7fe9ea633`
- Local binary: `runtimes/win-x64/native/libmpv-2.dll`.
- Architecture: baseline x86_64, avoiding the additional CPU requirements of
  x86_64-v3. This is a pinned upstream git build, not a stable mpv release.
- Native binary provenance and extracted DLL SHA-256 are also written to
  `runtimes/win-x64/native/libmpv-source.json` by Setup.

mpv defaults to GPL v2 or later. An LGPL build is possible only with appropriate
build options and compatible dependencies; this prebuilt artifact is treated
as a **GPL build**. Do not assume the common LGPL libmpv configuration applies
to this download. Its statically linked dependencies can impose additional or
more restrictive requirements. The build provider's source and build recipe
are available at the URLs above. For a distributed release, preserve all
applicable notices and provide the corresponding source for the exact native
binary and linked dependencies under their respective terms.

Upstream licensing references:

- https://github.com/mpv-player/mpv/blob/e471496c56/Copyright
- https://github.com/mpv-player/mpv/blob/e471496c56/LICENSE.GPL
- https://github.com/shinchiro/mpv-winbuild-cmake/blob/master/packages/mpv.cmake

Copies of mpv's upstream Copyright and GPL text are stored alongside the native
binary under `runtimes/win-x64/native/licenses/`.
