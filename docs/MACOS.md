# OpenMix on macOS

OpenMix now builds and runs on macOS (12 Monterey or later, Apple Silicon or Intel). Windows keeps its original
WinRT/NAudio/Inno Setup build; on macOS the parts that were Windows-only have native replacements, and the rest of the
code (game rules, mix engine, card database, importer, phone web app) is shared unchanged.

| Piece | Windows | macOS |
| --- | --- | --- |
| Board link (Bluetooth LE) | WinRT GATT (`DropMixBoard.cs`) | CoreBluetooth helper app (`DropMixBoard.Mac.cs` + `Mac/ble-helper.swift`) |
| Audio output | NAudio `WaveOutEvent` (`Playback.cs`) | CoreAudio default-output AudioUnit (`Playback.Mac.cs` + `CoreAudioOut.cs`) |
| Window | Photino + WebView2 on an STA thread | Photino + WKWebView on the main thread |
| Importer images | `System.Drawing` | SkiaSharp (same code on both platforms) |
| Import tools | `AssetStudioModCLI.exe`, `Il2CppDumper.exe` | the portable `AssetStudioModCLI.dll` and `Il2CppDumper.dll` run on a private .NET 9 runtime |
| Copy from phone (adb) | Android platform-tools zip for Windows | Android platform-tools zip for macOS (`platform-tools_r35.0.0-darwin.zip`) |
| App packaging | Inno Setup installer | `OpenMix.app` built by `installer/mac/build.sh` |

Everything else — `OpenMix.Cards`, `OpenMix.Game`, the mix engine in `OpenMix.Audio` (MIDI, sampler, NVorbis, DSP), the
importer's data parsing, the ASP.NET host and the phone web app — is plain .NET and shared by both builds.

## Running from source (development)

Requirements: the .NET 9 SDK (`https://dot.net`) and the Xcode command line tools (`xcode-select --install`, for
`swiftc` and `codesign`).

```sh
dotnet build OpenMix.sln -c Release
dotnet run -c Release --project src/OpenMix.Board.TestConsole -- --selftest

# first run opens the setup window; import your DropMix 1.9.0 APK + OBB there, or headless:
dotnet run -c Release --project src/OpenMix.Host -- --no-window --port 5080
```

The command line options are the same as on Windows (`--board`, `--no-board`, `--board-trace`, `--no-audio`,
`--no-window`, `--port`, `--content`, `--import ...`). `OPENMIX_ADB=adb` picks a specific adb binary, and
`OPENMIX_ADB_ZIP=<zip>` lets setup install adb from a local copy of Google's platform-tools zip.

Where things live on macOS:

- Imported game content, settings, collection and logs: `~/Library/Application Support/OpenMix/content`
  (override with `--content <dir>` or `OPENMIX_CONTENT=<dir>`).
- First-run APK/OBB uploads: `~/Library/Application Support/OpenMix/import`.
- adb installed by setup: `~/Library/Application Support/OpenMix/platform-tools`.
- Mix exports: `~/Documents/OpenMix Exports` (same as other platforms).

### Permissions

- **Bluetooth**: the board driver is a small helper app, `ble-helper.app`, bundled next to OpenMix. macOS asks
  *"OpenMix Bluetooth Helper would like to use Bluetooth"* the first time it scans (once per signature; ad-hoc
  rebuilds count as a new app). The helper is launched through LaunchServices so this prompt appears even when
  OpenMix itself was started from a terminal.
- **Local network**: the first time a phone or the setup page connects, macOS may ask to allow incoming connections
  (and, on macOS 15+, for local-network access). Allow it, or phones won't reach the table. If the firewall is on and
  blocks it, add OpenMix under System Settings → Network → Firewall → Options.
- No administrator rights, kernel extensions or drivers are needed.

## Building OpenMix.app

```sh
bash installer/mac/build.sh                 # this Mac's architecture (arm64 or x64)
bash installer/mac/build.sh --arch x64      # cross-build for Intel
bash installer/mac/build.sh --with-adb      # also bundle Android platform-tools (adb) in the app
```

The script:

1. Downloads the pinned import tools into `build/mac/tools` (hashes verified) unless `--tools-dir` supplies them:
   - AssetStudioModCLI 0.20.0, portable net9 build (`AssetStudioModCLI_net9_portable.zip`)
   - Il2CppDumper 6.7.46, net7 framework-dependent build (`Il2CppDumper-net7-v6.7.46.zip`)
   - a private .NET 9 runtime (`tools/dotnet`, installed with Microsoft's `dotnet-install.sh`)
2. Publishes `OpenMix.Host` self-contained for `osx-arm64` or `osx-x64`.
3. Assembles `build/mac/OpenMix.app`:
   - `Contents/MacOS/` — the self-contained host, `wwwroot/`, `ble-helper.app`
   - `Contents/Resources/` — `AppIcon.icns` (converted from `app.ico`), `tools/` (AssetStudio, Il2CppDumper,
     private .NET runtime, optional adb), `LICENSE`, `THIRD_PARTY.md`, `licenses/`
   - `Contents/Info.plist` — bundle id `io.github.allencook.openmix`, usage descriptions for Bluetooth and local
     network, `NSAllowsLocalNetworking` for the `http://localhost` table page
4. Signs the app ad-hoc (or with `--sign "Developer ID Application: ..."`) and verifies it with `codesign`.
5. Zips it to `build/mac/OpenMix-0.1.0-macOS-<arch>.zip`.

Tools live in `Contents/Resources/tools` because `codesign` requires `Contents/MacOS` to hold only signed code
(and its `--deep` mode trips over the .NET runtime's `Microsoft.NETCore.App` folder, which looks like a bundle). The
app finds them through `ToolPaths` (`src/OpenMix.Importer/ToolPaths.cs`), which checks `tools/` next to the binary and
`../Resources/tools`.

### Signing and notarization

The default ad-hoc signature is enough to run OpenMix on the Mac that built it (Terminal/Gatekeeper will still warn
for copies downloaded from the internet). To distribute a build outside your Mac you need an Apple Developer ID:

```sh
bash installer/mac/build.sh --sign "Developer ID Application: Your Name (TEAMID)"
xcrun notarytool submit build/mac/OpenMix-0.1.0-macOS-arm64.zip --keychain-profile <profile> --wait
xcrun stapler staple build/mac/OpenMix.app
```

`--sign` switches on the hardened runtime and signs the nested .NET hosts with the JIT entitlements in
`installer/mac/entitlements.plist`. This path has not been exercised in this fork (it needs a Developer ID
certificate); the ad-hoc build is tested.

The bundle identifier is `io.github.allencook.openmix` (helper: `io.github.allencook.openmix.ble-helper`). Change both
in `installer/mac/Info.plist` and `src/OpenMix.Board/Mac/ble-helper-Info.plist` if you fork under another name.
Because macOS keys Bluetooth/local-network permissions to the bundle id and signature, changing either makes macOS
ask again.

## How the macOS pieces work

### Board link: `ble-helper.app`

`OpenMix.Board` keeps the reverse-engineered protocol layer (`BoardProtocol`, `SlotTracker`, `BoardLeds`,
`CardSignature`) untouched. On Windows, `DropMixBoard.cs` talks WinRT GATT; on macOS, `DropMixBoard.Mac.cs` exposes
the same public surface and drives `ble-helper.app`:

- The helper (`src/OpenMix.Board/Mac/ble-helper.swift`) is a ~500-line Swift program using CoreBluetooth. It is
  compiled during `dotnet build` by the `BuildBleHelper` target in `OpenMix.Board.csproj` and copied to the output as
  `ble-helper.app` with `Mac/ble-helper-Info.plist`.
- `DropMixBoard.Mac.cs` listens on a private Unix domain socket (`/tmp/om-ble-<pid>-<rand>.sock`) and launches the
  helper with `open -n -g ble-helper.app --args <socket>`. Commands and events are newline-delimited JSON:
  `scan`, `connect`, `write`, `read`, `disconnect`, `scan_all`, `quit` in; `found`, `scan_out_of_range`,
  `connected`, `notify`, `disconnected`, `write_done`, `read_done`, `log` out.
- The helper scans with `CBCentralManager` (matching the board's card-service UUID or the `DropMix` name prefix,
  reporting weak boards as out-of-range, with the same automatic read-size logic in C#), connects, discovers the card
  service, device-info service and battery service, subscribes to `DATA_TX`/`OP_STS`/`BTN_STS`, reads the firmware
  string, and then reports `connected`. Writes are queued per characteristic; `withResponse` writes await
  CoreBluetooth's completion, `withoutResponse` writes complete when handed to the stack.
- Pairing: CoreBluetooth bonds automatically the first time an encrypted characteristic is accessed, so there is no
  equivalent of the Windows code's `EnsurePairedAsync`; the board uses Just Works / ConfirmOnly.
- The Windows-only `RequestPreferredConnectionParameters` call has no CoreBluetooth equivalent and isn't needed.
- `dotnet run --project src/OpenMix.Board.TestConsole -- --scan` lists BLE advertisers on macOS through the same
  helper (`DropMixBoard.ScanAllAsync`).

### Audio: CoreAudio output

`Playback.Mac.cs` replaces NAudio's `WaveOutEvent` with `CoreAudioOut.cs`, a small P/Invoke wrapper around
AudioToolbox's default-output AudioUnit (`kAudioUnitSubType_DefaultOutput`). The unit is configured for interleaved
float32 stereo at `MixEngine.SampleRate` (24 kHz) and its render callback calls `MixEngine.Read` — the same method
NAudio calls on Windows. The `DM_MUTE=1` test switch still renders silently.

The mix engine's `OutputLatency` stays at 0.15 s (the WaveOut latency the Windows lights were tuned against). CoreAudio's
buffer is shorter, so the board lights may lead the music slightly on a real board; use `POST /api/board/lights
{"offset": <seconds>}` (or the light calibration in Settings) to adjust, exactly as on Windows.

### Window

Photino.NET is cross-platform (WKWebView on macOS), but its window loop must run on the process main thread there.
`Program.cs` and `SetupMode.cs` now start Kestrel with blocking waits so control never leaves the main thread, and
`RunTableWindow` runs the window directly on macOS (Windows still uses its own STA thread). The setup → restart flow
relaunches `OpenMix.app` through LaunchServices (`open -n -a ... --args ...`) so the new process keeps the app
bundle's identity.

### Importer

- Image work that used `System.Drawing` (cropping FX pictograms, tinting the wheel pointer, cutting the spinner's
  cancel button, card thumbnails, reading font atlas alpha) now uses SkiaSharp, which works on both platforms.
- `AssetExport.RunTool` runs `.dll` tools through the dotnet muxer and sets `DOTNET_ROLL_FORWARD=LatestMajor` so
  Il2CppDumper's net7 build runs on the bundled net9 runtime; `AssetStudioModCLI` uses the portable net9 build.
- The Arial fallback font comes from `/System/Library/Fonts/Supplemental/arial.ttf` on macOS.
- Hard links use libc's `link(2)` (Windows keeps `CreateHardLink`).

### Setup: adb

`SetupMode` downloads `platform-tools_r35.0.0-darwin.zip` (SHA-256 pinned) when the user clicks "Install adb", extracts
`adb`, `NOTICE.txt` and `source.properties`, marks `adb` executable and checks `adb version`. Bundling adb in the app
is optional (`--with-adb`); if `adb` is already on `PATH` it is used as-is.

## Status and what still needs hardware testing

Verified on an Apple Silicon Mac (macOS 26):

- Solution builds for macOS (`net9.0`) and still cross-compiles for the Windows TFMs (`-p:OS=Windows_NT
  -p:EnableWindowsTargeting=true`).
- `OpenMix.Board.TestConsole --selftest`: 34/34 protocol checks pass.
- CoreBluetooth helper: compiles, launches through LaunchServices, scans and lists nearby BLE advertisers
  (`TestConsole --scan`).
- CoreAudio output: starts, renders real-time frames from `MixEngine.Read`, stops and disposes cleanly.
- Photino window opens on the main thread (setup screen served from the host), bundled tools are found in
  `Contents/Resources/tools`, adb install from a local platform-tools zip works, SkiaSharp image helpers pass
  synthetic tests, `OpenMix.app` builds, signs ad-hoc and passes `codesign --verify --deep --strict`.

Not yet verified (needs a physical DropMix board, cards, and the user's game files):

- Full board session on macOS: bonding prompt, polling cadence, card add/remove events, LED writes, battery reads,
  link-loss/reconnect behaviour. The wire protocol and tracker are the shared, self-tested code; the CoreBluetooth
  transport is what is new and untested against hardware.
- A complete import from a real DropMix 1.9.0 APK + OBB on macOS (the tools run and are wired up, but the full
  pipeline needs the game files).
- Board-light latency tuning against CoreAudio's output latency.
- Developer ID signing and notarization (no Apple Developer certificate was available here).

If the board misbehaves on macOS, run with `--board-trace` (or the test console's `--trace`) and compare the
`tx`/`rx` lines with `docs/BOARD.md`; the helper forwards every raw indication byte-for-byte.

## Linux?

Not supported by this fork. The non-Windows build uses the macOS CoreBluetooth helper and CoreAudio; on Linux it
compiles but the board driver and audio output won't start.
