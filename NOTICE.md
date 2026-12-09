# Notices

Copyright (C) 2026 Cody Coggle

This repository (`grainwave-gateway`) is licensed under `AGPL-3.0-or-later`. The full license text is in [LICENSE](LICENSE).

The gateway is an independent HTTP service that contains no Silo Media code and talks to Silo servers over HTTP only (`/api/v2`).

## ultra-tv (MIT)

- Source: <https://github.com/vantaflow/ultra-tv>, commit `837b94e7`.
- Used for: the sports matching, detection and placeholder logic in `src/Grainwave.Sports/` (`SportMatching.cs`, `SportDetector.cs`, `SportPlaceholders.cs`) and the matching tests in `tests/Grainwave.Sports.Tests/` (`SportMatchingTests.cs`, `SportDetectorTests.cs`, `SportPlaceholdersTests.cs`).
- Copyright line: taken from the ultra-tv `LICENSE` file at commit `837b94e7` (<https://github.com/vantaflow/ultra-tv/blob/837b94e7/LICENSE>).

```text
MIT License

Copyright (c) 2026 Ultra TV contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## headentclient (MIT)

- Source: <https://github.com/MikrotikExe/headentclient>, commit `2d3a1ccd`, file `androidApp/src/main/kotlin/sk/tvhclient/android/EpgGridScreen.kt`.
- Note: the group rail design ported from headentclient lives in the companion [Grainwave](https://github.com/ccoggle-ui/grainwave) client repository (`livetv-tv`), not in this gateway repository. This notice is retained here for parity with the client repository's notices.
- Copyright line: taken from the headentclient `LICENSE` file at commit `2d3a1ccd` (<https://github.com/MikrotikExe/headentclient/blob/2d3a1ccd/LICENSE>).

```text
MIT License

Copyright (c) 2026 Juraj Chudý

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## JellyLive and W-Live TV (owner code)

Several sports files in `src/Grainwave.Sports/` and `tests/Grainwave.Sports.Tests/` are ported from the author's own JellyLive app and W-Live TV Jellyfin plugin. The author, Cody Coggle, relicensed that code under `AGPL-3.0-or-later` for this project. Those files carry a header such as `Ported from JellyLive (owner-authored, relicensed by the author)` or `Ported from W-Live TV (owner-authored)`.

## Other dependencies

- NuGet packages (such as `Dapper`, `Microsoft.Data.Sqlite`, `Microsoft.Extensions.*`, and `xunit`, listed in the `.csproj` files under `src/` and `tests/`) keep their own licenses.
- Dispatcharr, Teamarr and Silo are separate servers. This repository does not include or redistribute their code.
