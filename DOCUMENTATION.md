# DwmLut Is Back Documentation

## Architecture Overview

DwmLut is composed of a C++ core (`lutdwm`) and a C# management interface (`DwmLutGUI`).

> **Build target:** this build is tuned for and verified against the **`dwmcore.dll`** builds listed in [SUPPORTED_VERSIONS.txt](SUPPORTED_VERSIONS.txt). 
> The per-monitor identification and DWM offsets below are specific to those binaries. Legacy Windows-version detection remains in the code, but correct per-monitor mapping is **not** guaranteed on older Windows versions, see **Known Limitations** for more details.

### 1. The Core Engine (`lutdwm`)
The core engine is a dynamic link library (`dwm_lut.dll`) designed for injection into `dwm.exe` (Desktop Window Manager).

#### Key Responsibilities:
- **Direct3D Hooking**: Locates unexported DWM functions by **AOB (array-of-bytes) signature scanning** and installs inline hooks via MinHook; reaches the composed backbuffer through **vtable traversal** of the overlay swapchain object.
- **LUT Application**: Uses a custom pixel shader to apply 3D LUT data via tetrahedral interpolation.
- **Dithering**: Implements blue-noise dithering for SDR display modes to maintain bit-depth integrity.
- **Multi-GPU / Multi-Monitor**: Isolates rendering resources per graphics adapter and per output, and validates every bound resource against the presenting device to keep hybrid iGPU/dGPU setups stable.
- **Windows Version Handling**: Contains version-detection scaffolding for Windows 10 / Windows 11 (21H2 / 22H2 / 23H2 / 24H2 / 25H2 / 26H2); the active per-monitor coordinate logic is tuned to the 25H2 and 26H2 layouts of the builds listed in [SUPPORTED_VERSIONS.txt](SUPPORTED_VERSIONS.txt). The 21H2 tier is hardware-validated.

#### Core Files:
- `lutdwm/dllmain.cpp`: Main entry point, hooking logic, resource management, and shaders.
- `lutdwm/framework.h`: Framework/library includes (explicitly includes the C++ runtime headers the core relies on — `<map> <mutex> <atomic> <sstream> <iomanip> <stdexcept> <wrl/client.h>`).
- `lutdwm/noise.h`: Blue noise texture data for dithering.
- `lutdwm/pch.h`: Precompiled headers.
- `lutdwm/OverlaysEnabledThunk.asm`: Register-preserving thunk for the 25H2 `OverlaysEnabled` hook.

### 2. The GUI Manager (`DwmLutGUI`)
A WPF application used to configure and monitor the LUT and HDR gamma correction application status.

#### Key Features:
- **Per-Monitor Calibration**: Detects all connected monitors and allows assigning a different `.cube` file to each. LUTs are keyed by the monitor's **desktop position** (e.g. `-1280_0.cube`); the "#" row shows a stable, globally-unique display index (independent of per-adapter source IDs).
- **Comprehensive monitor table**: Properties are rows and each monitor is a column, so the labels read in full and a machine's handful of displays sit side by side. Every column is self-contained — its own SDR and HDR LUT pickers with **Browse / Next / Clear** — so there is no "selected monitor" mode.
- **Display naming**: Monitor names come from each display's EDID. Internal laptop panels commonly ship an EDID with no product-name descriptor, so they are labelled **"Internal Display"** (detected from the connection type) rather than shown blank; other displays with no EDID name fall back to `???`.
- **Windows sign-in:** **LUT apply on startup** and **HDR gamma fix on startup** share one scheduled task for the current Windows account. The GUI reads both settings from Task Scheduler. With a fresh configuration, the GUI offers LUT startup the first time you open the window, even if no LUT is selected.
- **Appearance:** the GUI can follow the Windows app color setting or use a fixed dark or light theme.
- **Updates check:** lets you choose how often the GUI checks GitHub for a new release. The selector defaults to **Never**.
- **DLL Injection**: Automates the `CreateRemoteThread` injection process into `dwm.exe`.
- **System tray:** Right-click the icon to check both corrections, control LUTs and HDR gamma separately, or turn off either or both before exiting.
- **Advanced-colour awareness**: Detects each display's current advanced-colour mode — **SDR**, **WCG** or **HDR** — shows it in the monitor list's **Mode** row, and warns if you assign a LUT that can't apply in that mode (e.g. an SDR LUT to an HDR display). A LUT is applied only when its type matches the display's mode (see *HDR / SDR LUT selection*). WCG appears when Windows' Auto Color Management puts an ordinary SDR display into advanced colour; it is not HDR, though it uses the same FP16 composition path and therefore the same LUT slot.
- **SDR-in-HDR gamma fix**: Optional **On / Off** control, with a target-gamma dropdown (2.2 / 2.4 / 2.6, default 2.4), that patches DWM's SDR→scRGB conversion shaders so SDR content is mapped into the HDR space with a pure power curve instead of the piecewise sRGB curve Windows uses, which otherwise lifts near-blacks and washes SDR content out in HDR mode. Native HDR content is unaffected, and the fix is independent of the LUT (see *SDR-in-HDR gamma fix* below).

#### Project Layout:
- `DwmLutGUI/MainWindow.xaml`: Main user interface.
- `DwmLutGUI/MonitorData.cs`: Per-monitor model (identity, LUT paths, display index).
- `DwmLutGUI/Injector.cs`: Handles process discovery and DLL injection.
- `DwmLutGUI/MainViewModel.cs`: Core application logic, monitor enumeration, and config persistence.
- `DwmLutGUI/HdrInfo.cs`: Queries Windows for each display's advanced-colour mode (SDR / WCG / HDR).
- `DwmLutGUI/App.xaml.cs`: Starts the window and hotkey listener only for the primary instance in the session.
- `DwmLutGUI/SingleInstance.cs`: Manages the session-local mutex and named pipe, verifies the sender and forwards arguments.
- `DwmLutGUI/MainWindow.xaml.cs`: Handles the tray menu, queues incoming commands and processes both initial and forwarded arguments.
- `DwmLutGUI/SharedFileLock.cs`: Coordinates configuration access and LUT staging across Windows sessions.
- `DwmLutGUI/EotfPatcher.cs`: Applies the SDR-in-HDR gamma fix by patching DWM's shader bytecode in memory.
- `DwmLutGUI/GuiDiag.cs`: Optional GUI-side diagnostic log (default off).
- `DwmLutGUI/StartupTask.cs`: Reads and updates the account’s scheduled sign-in actions.
- `DwmLutGUI/DesktopReadyDelay.cs`: Waits for a continuous interval on the unlocked, input-ready local desktop.
- `DwmLutGUI/GuiConfig.cs`: Reads and updates the shared `config.xml` file.
- `DwmLutGUI/ThemeSettings.cs`: Selects the palette and updates open windows. The palettes are in `DwmLutGUI/Themes/Dark.xaml` and `DwmLutGUI/Themes/Light.xaml`.
- `DwmLutGUI/UpdateChecks.cs` manages the update schedule, checks the latest GitHub release and prompts the user when a newer version is available.

---

## Technical Deep Dive: Windows 11 25H2 Support

Windows 11 build 26200 (25H2) significantly refactored DWM's internal structures. This build addresses those changes.

### Per-Monitor Identification
Each overlay composition context reports **local, origin-`(0,0)` coordinates at native resolution** — not its global desktop position — so monitors cannot be told apart by the context's clip rectangle directly. 
This build reads each monitor's true **desktop origin from `self + g_activeDwmProfile->clipBoxOffset`**. Verified behavior: the primary monitor reads `(0, 0)`; a monitor positioned at desktop `x = -1280` reads `left = -1280`. That origin is matched against the position-named `.cube` files, so each context applies its own LUT. A strict 1:1 `context ↔ origin` ownership guard prevents any residual cross-assignment. (In build 8246 the monitor's native resolution is also available at `self + 0x4A24` as an alternate identifier.)

On **24H2 / 23H2 / 22H2 / 21H2 / Windows 10**, the origin is read from that version's own clip-box offset instead — `*(void**)self + 0x53E8` (24H2), `*(void**)self + 0x466C` (23H2 / 22H2 / Windows 11), `self + 0x462C` read **directly** (21H2, with an additional `+8` when UBR ≥ 706, no extra dereference), or `self - 0x120` read **directly** as an int RECT (Windows 10 — also ledoge's scheme, no extra dereference) — all through the same SEH-guarded read. The 24H2 offsets are ed1ii's, the 22H2/23H2 offsets are lauralex's, and the 21H2 and Windows 10 offsets (with their direct-read addressing) are ledoge's; the 21H2 path is hardware-validated (22000.1880, including a three-display layout with negative coordinates); the remaining legacy paths are supported but unverified on current hardware.

### Backbuffer Acquisition
DWM no longer exposes an `IDXGISwapChain` through standard patterns. The engine obtains each monitor's composed surface from the **`IOverlaySwapChain`** object by calling `vt[24]`, then `vt[19]` on the returned object, then `QueryInterface(ID3D11Texture2D)` to reach the backbuffer texture. If this cannot resolve a surface, that monitor's frame is skipped. (An earlier brute-force scan that probed arbitrary offsets for a swapchain pointer was removed — it could invoke unintended methods on non-swapchain pointers and destabilize composition.)

### MPO / DirectFlip Suppression
To ensure the LUT is applied even during DirectFlip or MPO (Multi-Plane Overlays), the engine forces the `OverlayTestMode` global to `5`. The global is resolved via the `COverlayContext::OverlaysEnabled` signature. `COverlayContext::IsCandidateDirectFlipCompatible` is also hooked; note its function prologue is ambiguous on 8246 build (two matches), so the correct instance is disambiguated by its member offset.
Several finer-grained suppression functions (`CWindowContext`/`CCompSwapChain`/`CCompVisual` candidates) are **inlined** on this build and therefore not hookable as standalone functions; forcing `OverlayTestMode = 5` covers MPO suppression globally in their place.
On 25H2, `COverlayContext::OverlaysEnabled` is hooked through a small **register-preserving assembly thunk** rather than a direct C++ detour. DWM's `COverlayContext::OverlayPlaneInfo::IsDFlipOnMPO` dereferences `r8` after calling `OverlaysEnabled` and relies on it surviving the call (interprocedural register allocation, since the real callee only touches `rcx`/`al`); a plain detour clobbers `r8` and crashes DWM during fullscreen-overlay evaluation. The thunk (`OverlaysEnabled_thunk`) saves/restores `rcx`/`rdx`/`r8`–`r11` around the hook. Its use is selected per build by the `overlaysEnabledThunk` `DwmProfile` flag; older Windows versions use the C++ hook directly.

### Fullscreen LUT via a composition-blocker overlay
DwmLut applies the LUT while Desktop Window Manager (DWM) composites the output. Fullscreen/borderless apps are often promoted to IndependentFlip (direct scanout) or a hardware overlay plane, bypassing composition. To keep fullscreen and borderless content in composition, the GUI places a nearly transparent, click-through overlay (1/255 alpha) over each fullscreen monitor with a LUT assigned for its current display mode.
Every 400 ms, the GUI checks each eligible monitor for a fullscreen window. It uses DWM’s visible frame bounds (`DWMWA_EXTENDED_FRAME_BOUNDS`) to exclude invisible resize borders that can extend onto an adjacent display. If the GUI cannot obtain a per-monitor DPI context or valid frame bounds, it falls back to `GetWindowRect`.
The GUI skips windows that overlap less than 1% of the monitor’s area. The first remaining eligible window must cover all four edges of the monitor to qualify as fullscreen. The GUI removes the overlay when the monitor no longer qualifies.
The GUI tracks the fullscreen window handle (`HWND`) for each monitor. On every scan it checks the overlay’s visibility, physical bounds, topmost state and position in the window stacking order (Z-order) relative to that window. An overlay can still be marked topmost while sitting behind the fullscreen window.
If the overlay falls behind the fullscreen window or covers the wrong area, the GUI uses `SetWindowPos` to restore its position and size without taking focus or reloading the LUT. A brief loss of correction may be visible until the next scan.
The GUI can recreate the overlay if the fullscreen window changes, the overlay is missing or cloaked, or repositioning fails to hold. For a persistent fault on the same window, it limits recovery to two attempts at least 1.2 seconds apart. If the previous overlay is still open after a failed close, the GUI avoids creating a duplicate.
**Active, fullscreen mode** indicates that the GUI detected a fullscreen window and a matching LUT assignment. The GUI cannot verify the colors of individual frames.
Costs and limits: forcing composition disables IndependentFlip's efficiency for that surface (some added latency/power); the ~1/255-alpha overlay tints the covered monitor by ~0.4% (sub-perceptible but non-zero, before the LUT); a topmost overlay over a game may be flagged by anti-cheat; and **exclusive-fullscreen** apps bypass DWM (and the overlay) entirely and cannot be reached, use an in-game overlay (e.g. ImGui) for those.

### Multi-GPU Resource Model
Rendering resources are split into two levels:
- **Per adapter (`ID3D11Device`)** — immutable assets (shaders, samplers, blue-noise texture, the 3D LUT textures), each allocated on that adapter's device.
- **Per output** — mutable scratch (backbuffer-copy texture, render-target-view cache, constant buffer, last-applied state).

Before any draw, both the backbuffer and the LUT shader-resource-view are validated to belong to the **presenting** device; a mismatch skips the frame, so a resource created on the iGPU can never be bound into the dGPU's context (or vice-versa). Each adapter's immediate context is serialized so concurrent presents from multiple outputs cannot corrupt shared device state. Assets are created synchronously and cached on first use; a device whose assets fail to build is skipped rather than crashing.
Multiple adapter devices are held **simultaneously** — a hybrid laptop composites on more than one GPU at once — so the engine never treats the appearance of a second device as a reason to evict the first. (Doing so previously caused a per-frame evict/rebuild thrash whenever an external monitor was attached, seen as reduced animation smoothness.)

### Version Profiles

Each profiled `dwmcore.dll` build has one self-contained **`DwmProfile`** row in `g_dwmProfiles[]`. It contains five AOB signatures — `Present`, `OverlaysEnabled`, `IsCandidateDirectFlipCompatible`, `ProcessDeviceLost`, and `DeleteUnusedDevices` — plus the clip-box offset, diagnostic device-vector values, removal-call offset, device-lock instruction offset, teardown description, and `overlaysEnabledThunk` flag. Signatures are embedded as byte arrays, with `'?'` marking wildcard bytes. `ProcessDeviceLost` remains an identification aid; it is not hooked in production.
At load, `SelectDwmProfile()` selects the newest row whose `minVersion` is less than or equal to the loaded DLL's version. A version-read failure selects the newest row; a known version below the oldest row returns no profile. An unlisted newer version therefore uses an existing profile as a compatibility attempt, which does not establish that its signatures and offsets are still correct. The profiled builds are listed in [SUPPORTED_VERSIONS.txt](SUPPORTED_VERSIONS.txt).
Profiles do not necessarily share signatures, device-vector addresses, clip-box offset or device-lock offset. When the existing hook interfaces remain compatible, supporting a future build is a single new row (the 24H2 / 23H2 / legacy paths are not part of this table and are unchanged).

### HDR / SDR LUT selection
DWM composites an HDR display into an FP16 (scRGB) backbuffer and an SDR display into an 8/10-bit backbuffer, and the shader applies the LUT through an HDR (PQ/BT.2100) or SDR path accordingly — so a LUT is only valid for the mode it was calibrated in. The engine matches **exactly**: an HDR context takes the HDR LUT, an SDR context takes the SDR LUT. If the only LUT assigned to a display is the wrong type for its current mode, **no LUT is applied** rather than a mismatched one (which, run through the other path, would produce wrong colors). Use an HDR LUT (a LUT calibrated for HDR and assigned in the **HDR LUT** selector) for a display in HDR mode, and an SDR LUT for SDR mode. A display in **WCG** mode (Auto Color Management on an SDR display) composites in FP16 like an HDR one, so it takes the **HDR** LUT slot — but the surface is not PQ-encoded the way true HDR10 is, so a LUT authored for an HDR10 display will not be correct there. 
SDR and HDR draws for one output share a shader constant buffer. The renderer tracks the LUT size and SDR/HDR flag last written to that buffer and resets the cached values when rebuilding the output resources. Switching modes therefore refreshes the shader constants even when both LUTs have the same dimensions. This fixes the overexposed image that could appear on returning to HDR.

### Device teardown (fullscreen mode changes and monitor hot-plug)
Recent DWM builds run a **resource-leak checker** on every internal D3D device they destroy: it performs the device's final `Release` and deliberately breaks (`int 3`, crashing DWM) if the refcount does not come back zero.
Because the engine's LUT resources live on DWM's device — and in D3D11 every child object keeps its device alive — anything of ours still outstanding when DWM destroys a device turns a routine event into a `dwm.exe` crash.

DWM removes a device inside `CDeviceManager::DeleteUnusedDevices`, which erases on **either** of two tests: a per-device "lost" flag, or an idle path (the device's own refcount back to 1, no outstanding work, and past a grace deadline). The idle path is by far the common one, and it is not predictable from outside: its deadline is expressed in DWM's own composition units, so a wall-clock or frame-count estimate of "about to be erased" drifts against it whenever the compositing rate changes.

The production hook runs at a removal operation, before DWM releases the affected device. Its target is decoded from the `call rel32` at the selected profile's `eraseCallOffset` inside `CDeviceManager::DeleteUnusedDevices`.

The function being hooked depends on the binary:

| `dwmcore.dll` revision           | `teardownPath`             | Hook target                                                      | `eraseCallOffset` | `deviceLockLeaOffset` |
| -------------------------------- | -------------------------- | ---------------------------------------------------------------- | ----------------- | --------------------- |
| 8246 / 8655 / 8875 / 8935 / 9168 | `EraseHook`                | Standalone `vector<DeviceInfo>::erase`                           | `0x47`            | `0x0A`                |
| 9278 / 9549                      | `DeleteUnusedDevicesEntry` | Per-`DeviceInfo` destroy helper called by the inlined erase loop | `0x9E`            | `0x18`                |
| 9818 / 10248                     | `EraseHook`                | Standalone `vector<DeviceInfo>::erase`                           | `0x46`            | `0x09`                |

Both shapes use the same three-argument removal hook and trampoline. In the current implementation, `TeardownPath` describes the shape; the actual target is determined by the call at `eraseCallOffset`. 

Despite its historical name, `DeleteUnusedDevicesEntry` does not install the production release hook at the entry of `DeleteUnusedDevices`. That outer function also runs when no device is removed, so unconditional asset eviction there would cause repeated destruction and rebuilding. An entry hook is installed only in diagnostic builds to report device state.

The return to standalone erase in 9818 also shows that removal shapes can change in either direction between updates. Future profiles must be checked against their binaries.

The release drops every LUT asset and also **resets the 1:1 context-to-origin ownership map**: DWM destroys and recreates its overlay contexts across a topology change, and a recreated context resolving to an origin still "owned" by a destroyed one would otherwise be skipped and left without its LUT. Assets rebuild on the next frame, so the LUT returns automatically once the new configuration settles.

Three supporting measures close the remaining ways a reference could survive:
- **Render state is unbound after every draw.** D3D's immediate context holds references to whatever is bound to it, so releasing our own handles is not enough while our render target, shaders, samplers and SRVs are still bound.
- **Adapters with no applicable LUT are never touched.** Building assets takes a strong reference to that adapter's device; a display with no LUT must leave no footprint on its adapter, or unplugging it destroys a device we had no reason to hold.
- **Detach releases before unhooking.** The DLL sets its kill switch, drains in-flight hook bodies, releases every D3D reference, and only then removes its hooks — so there is no window in which a reference is held with no hook able to evict it.

(The LUT is still not *guaranteed* while an exclusive/mode-changed fullscreen is up — only the crash is prevented and the recovery afterward is clean.)

### Fail-Safe Design
- A process-wide **kill-switch** makes every hook return immediately once tripped, so DWM composites normally instead of crash-looping (tripped by the render-path exception boundary and on DLL detach).
- The render path runs behind a structured-exception boundary; any access violation is contained and latches the kill-switch rather than propagating into DWM.
- Assets are validated per device before every bind, and any adapter/output whose resources fail to build is skipped rather than crashing.

### SDR-in-HDR gamma fix
Windows maps SDR content into the HDR (scRGB) composition space using the **piecewise sRGB** transfer function. Virtually all SDR content is authored on gamma-2.2 displays, so the mismatch lifts near-blacks and flattens shadows in HDR mode, and Windows exposes no control over it.

sRGB is a **piecewise** transfer function: a short linear segment below `V = 0.04045` (there so the inverse curve doesn't need unbounded precision near black) and a power segment `((V + 0.055)/1.055)^2.4` above it. That toe is what makes its effective gamma flatter than 2.2 in the shadows, which is precisely where content graded on a pure-gamma display looks lifted.

This is corrected by rewriting the four sRGB constants inside DWM's own SDR→scRGB conversion shaders, collapsing the two pieces into one: breakpoint `0.04045` → `0` (for positive inputs, a zero breakpoint selects the power branch), offset `0.055` → `0` and `1/1.055` → `1` (the power segment becomes plain `V^n`), and exponent `2.4` → the selected gamma. The target is chosen in the GUI from **2.2 / 2.4 / 2.6**, defaulting to **2.4** (BT.1886, the dark-room viewing standard, and ledoge's own default; 2.2 is the nominal sRGB authoring target and 2.6 is DCI); note that at 2.4 the exponent constant is left unchanged, because sRGB's own exponent is already 2.4 — the correction there comes entirely from removing the toe. The shaders are identified by their **DXBC checksum** rather than by offset — the same four hashes match unchanged from 21H2 (22000) through the 26H2 preview (26100.8935) — and every copy is patched, since dwmcore ships duplicates of some of them (4 sites on 26100.8246, 6 on 22000.1880).

**Why this cannot be done in the LUT shader.** The LUT runs in `COverlayContext::Present`, after composition, where SDR- and HDR-originated pixels are already blended into one surface; any transform there necessarily hits native HDR content too. These conversion shaders run before composition and only on SDR content, so patching them leaves HDR alone. The two are orthogonal — a **content-domain** correction and a **display-domain** correction — and compose cleanly.

**Timing.** DWM creates its pixel shader objects from these blobs at startup; patching the bytecode afterwards has no effect on shaders that already exist. Enabling or disabling the fix therefore restarts DWM, and the patch is applied from the GUI with the fresh process **suspended**, before it can build its shaders. For the same reason, changing the target gamma while the fix is already on does nothing until it is switched off and on again.

**Guards.** The checksum implementation is verified against unmodified blobs in the loaded image before anything is written; a mismatch aborts the patch. Shader and container checksums are both recomputed. Live state is read back out of DWM rather than remembered. Consecutive DWM restarts are rate-limited, because repeatedly rebuilding the display pipeline in quick succession can leave a multi-monitor configuration in a bad state.

---

## Reverse-engineering reference (verified against 26100.8246)

| Symbol                                             | Location                                                                                                                                                                 |
| -------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `COverlayContext::Present`                         | RVA `0x232A20` (unique)                                                                                                                                                  |
| `COverlayContext::OverlaysEnabled`                 | RVA `0x18893C` (unique)                                                                                                                                                  |
| `OverlayTestMode` global                           | RVA `0x3FE1C4` (`.data`), forced to `5`                                                                                                                                  |
| `COverlayContext::IsCandidateDirectFlipCompatible` | RVA `0x5E7D4` (member `0x4BF8`) — not `0x14818`                                                                                                                          |
| `IOverlaySwapChain` vtable                         | `.rdata` RVA `0x30CB48` (slot 24 = backbuffer-array accessor)                                                                                                            |
| Per-monitor desktop origin                         | `self + 0x7658` (float `left, top`)                                                                                                                                      |
| Per-monitor native resolution                      | `self + 0x4A24` (`0,0,W,H`) — alternate identifier                                                                                                                       |
| `CDeviceManager::ProcessDeviceLost`                | RVA `0x0EF370` (unique 33-byte prologue; no longer hooked)                                                                                                               |
| `CDeviceManager::DeleteUnusedDevices`              | RVA `0x0EF470` (unique 38-byte prologue; erases on lost-flag **or** idle test)                                                                                           |
| `std::vector<DeviceInfo>::erase`                   | On 26100.8246: RVA `0x0EFD14`, resolved from `DeleteUnusedDevices+0x47` and hooked for device removal. Later profiles have their own offsets and targets                 |
| `DeleteUnusedDevices` device-lock `lea`            | On 26100.8246: `+0x0A`. The instruction offset is stored per profile as `deviceLockLeaOffset`; see the device-teardown table for later builds                            |
| per-`DeviceInfo` destroy helper (26100.9278)       | RVA `0x243CF4` — **hooked** on `DeleteUnusedDevicesEntry` builds; reached from `DeleteUnusedDevices+0x9E` (the inlined erase loop). Every call site is a device teardown |
| Device-manager `CRITICAL_SECTION`                  | `.data` RVA `0x3FDA60`, entered by `DeleteUnusedDevices+0x11`; guards the device vector                                                                                  |
| DWM device vector (`CDeviceManager`)               | `.data` `_Myfirst`/`_Mylast` RVA `0x3FDA88`/`0x3FDA90`; `DeviceInfo` stride `0x10`; lost-flag `device+0x458`                                                             |

***26100.8655 delta:** same structure, shifted RVAs — `Present` `0x231800`, `OverlaysEnabled` `0x1A2BE8`, `IsCandidateDirectFlipCompatible` `0xB1414` (member `0x4BF8`), `ProcessDeviceLost` `0xDCF80`, and device vector `_Myfirst`/`_Mylast` `0x3FAB78`/`0x3FAB80`. Signature bytes, clip-box `0x7658`, stride `0x10`, and lost-flag `0x458` are unchanged.*
***26100.8875 delta:** signature bytes unchanged (all four match uniquely) — `Present` `0x231530`, `OverlaysEnabled` `0xA048`, `IsCandidateDirectFlipCompatible` `0x6E1F4`, `ProcessDeviceLost` `0xB3780`. Device vector `_Myfirst`/`_Mylast` moved to `0x3FCC98`/`0x3FCCA0`; clip-box `0x7658`, stride `0x10`, and lost-flag `0x458` unchanged.*
***26100.8935 delta (26H2 preview, OS build 26300):** signature bytes unchanged (all four match uniquely) — `Present` `0x22F5B0`, `OverlaysEnabled` `0x1CDF08`, `IsCandidateDirectFlipCompatible` `0x15C094`, `ProcessDeviceLost` `0xB92D0`. Device vector `_Myfirst`/`_Mylast` moved to `0x3FAD38`/`0x3FAD40`, and the `DeviceClipBox` moved for the first time since 8246: **`self + 0x7648`**. `0x7658` still exists but now holds an int monitor-**local** box that always starts at `(0,0)`, so reading the old offset makes every context report the same origin and only the primary display receives a LUT. Stride `0x10` and lost-flag `0x458` unchanged. Verified on a live 3-monitor 26H2-preview VM. Preview build — these offsets may shift before 26H2 ships.*
***26100.9818 delta (26H2, OS build 26300):** the `Present` signature changed (`sub rsp,0x98`, r13/rdi) and `DeleteUnusedDevices` has a new prologue — `Present` `0x11E7F4`, `OverlaysEnabled` `0x1F49B0`, `IsCandidateDirectFlipCompatible` `0xF637C` (member `0x4BE8`), `ProcessDeviceLost` `0x19EF50`, `DeleteUnusedDevices` `0x19F084`. Device lock `0x44CFA0` (`lea` at `+0x09`), device vector `_Myfirst`/`_Mylast` `0x44CFC8`/`0x44CFD0`, `vector<DeviceInfo>::erase` `0x1A03C0` (call at `+0x46`). Clip-box `0x7648`, stride `0x10`, and lost-flag `0x458` unchanged.*
***26100.10248 delta (26H2, OS build 26300.10248):** all five AOB signatures from 9818 still match uniquely. Device-vector `_Myfirst`/`_Mylast` moved to `0x44FFB8`/`0x44FFC0`. The desktop clip-box offset `0x7648`, device stride `0x10`, lost-flag offset `0x458`, refcount offset `0x08`, standalone erase call offset `+0x46` and device-lock `lea` offset `+0x09` are unchanged. The backbuffer getter sequence remains `vt[24] → vt[19]`. Statically verified against the supplied x64 binary.*

## Verified dwmcore values

| Field                                      | 8246                          | 8655                          | 8875                   | 8935 (26H2 preview)    | changed?   |
| ------------------------------------------ | ----------------------------- | ----------------------------- | ---------------------- | ---------------------- | ---------- |
| `minVersion`                               | `DWM_VER(26100, 8246)`        | `DWM_VER(26100, 8655)`        | `DWM_VER(26100, 8875)` | `DWM_VER(26100, 8935)` | **yes**    |
| `Present` sig                              | @ RVA 0x232A20                | @ RVA 0x231800                | @ RVA 0x231530         | @ RVA 0x22F5B0         | same bytes |
| `OverlaysEnabled` sig                      | @ RVA 0x18893C                | @ RVA 0x1A2BE8                | @ RVA 0xA048           | @ RVA 0x1CDF08         | same bytes |
| `IsCandidateDF` sig                        | @ RVA 0x5E7D4 (member 0x4BF8) | @ RVA 0xB1414 (member 0x4BF8) | @ RVA 0x6E1F4          | @ RVA 0x15C094         | same bytes |
| `ProcessDeviceLost` sig                    | @ RVA 0xEF370                 | @ RVA 0xDCF80                 | @ RVA 0xB3780          | @ RVA 0xB92D0          | same bytes |
| `clipBoxOffset`                            | `0x7658`                      | `0x7658`                      | `0x7658`               | **`0x7648`**           | **yes**    |
| `deviceVecFirstRva` (_Myfirst)             | `0x3FDA88`                    | `0x3FAB78`                    | `0x3FCC98`             | **`0x3FAD38`**         | **yes**    |
| `deviceVecLastRva` (_Mylast)               | `0x3FDA90`                    | `0x3FAB80`                    | `0x3FCCA0`             | **`0x3FAD40`**         | **yes**    |
| `deviceInfoStride`                         | `0x10`                        | `0x10`                        | `0x10`                 | `0x10`                 | same       |
| `deviceLostFlagOffset`                     | `0x458`                       | `0x458`                       | `0x458`                | `0x458`                | same       |
| `DeleteUnusedDevices` sig                  | @ RVA 0xEF470                 | @ RVA 0xDD080                 | @ RVA 0xB3880          | @ RVA 0xB93D0          | same bytes |
| `vector<DeviceInfo>::erase`                | @ RVA 0xEFD14                 | @ RVA 0xDD924                 | @ RVA 0xB4124          | @ RVA 0xB9C74          | derived    |
| device `CRITICAL_SECTION`                  | `0x3FDA60`                    | `0x3FAB50`                    | `0x3FCC70`             | `0x3FAD10`             | derived    |
| `eraseCallOffset` / `deviceRefCountOffset` | `0x47` / `0x08`               | `0x47` / `0x08`               | `0x47` / `0x08`        | `0x47` / `0x08`        | same       |

### 26100.9168 / 26100.9278

Additional 25H2 profiles (only the fields that differ from 8935 are interesting):

| Field                          | 9168                       | 9278                                |
| ------------------------------ | -------------------------- | ----------------------------------- |
| `minVersion`                   | `DWM_VER(26100, 9168)`     | `DWM_VER(26100, 9278)`              |
| `clipBoxOffset`                | `0x7648`                   | `0x7648` (verified 2-monitor)       |
| `deviceVecFirstRva` (_Myfirst) | `0x3FAD58`                 | `0x40EDC8`                          |
| `deviceVecLastRva` (_Mylast)   | `0x3FAD60`                 | `0x40EDD0`                          |
| `deviceInfoStride`             | `0x10`                     | `0x10`                              |
| `deviceLostFlagOffset`         | `0x458`                    | `0x458`                             |
| `deviceRefCountOffset`         | `0x08`                     | `0x08`                              |
| `teardownPath`                 | `EraseHook`                | `DeleteUnusedDevicesEntry`          |
| `deviceLockLeaOffset`          | `0x0A`                     | `0x18`                              |
| `eraseCallOffset`              | `0x47` (→ `vector::erase`) | `0x9E` (→ per-`DeviceInfo` destroy) |

Device-vector addresses are calculated from the loaded module base plus the profile's stored RVAs. The removal-function target and device-manager `CRITICAL_SECTION` address are decoded from instructions inside `DeleteUnusedDevices`.

### 26100.9549 / 26100.9818

Both profiles below are statically verified against the supplied x64 binaries.

| Field                           | 9549                         | 9818                   |
| ------------------------------- | ---------------------------- | ---------------------- |
| Windows OS build                | `26200.9549`                 | `26300.9818`           |
| `minVersion`                    | `DWM_VER(26100, 9549)`       | `DWM_VER(26100, 9818)` |
| `Present` signature             | Same 46-byte pattern as 9278 | New 46-byte pattern    |
| `DeleteUnusedDevices` signature | Same 27-byte pattern as 9278 | New 37-byte pattern    |
| `clipBoxOffset`                 | `0x7648`                     | `0x7648`               |
| `deviceVecFirstRva`             | `0x411E68`                   | `0x44CFC8`             |
| `deviceVecLastRva`              | `0x411E70`                   | `0x44CFD0`             |
| `deviceInfoStride`              | `0x10`                       | `0x10`                 |
| `deviceLostFlagOffset`          | `0x458`                      | `0x458`                |
| `deviceRefCountOffset`          | `0x08`                       | `0x08`                 |
| `eraseCallOffset`               | `0x9E`                       | `0x46`                 |
| `deviceLockLeaOffset`           | `0x18`                       | `0x09`                 |
| `teardownPath`                  | `DeleteUnusedDevicesEntry`   | `EraseHook`            |
| `overlaysEnabledThunk`          | `true`                       | `true`                 |

All five patterns match uniquely in their respective binaries. On 9818, the previous `Present` and `DeleteUnusedDevices` patterns return no matches, so falling back to the 9549 profile does not locate those functions.

The resolved addresses below are reference RVAs relative to the loaded `dwmcore.dll` base. Function addresses are discovered at runtime rather than stored directly in the profile.

| Symbol | 9549 RVA | 9818 RVA |
| --- | --- | --- |
| `COverlayContext::Present` | `0x22C490` | `0x11E7F4` |
| `COverlayContext::OverlaysEnabled` | `0x198208` | `0x1F49B0` |
| `COverlayContext::IsCandidateDirectFlipCompatible` | `0x18557C` | `0x0F637C` |
| `CDeviceManager::ProcessDeviceLost` | `0x0CAAA0` | `0x19EF50` |
| `CDeviceManager::DeleteUnusedDevices` | `0x0CABA0` | `0x19F084` |
| Hooked removal function | `0x244184` — destroy helper | `0x1A03C0` — standalone erase |
| Device-manager `CRITICAL_SECTION` | `0x411E40` | `0x44CFA0` |
| `OverlayTestMode` | `0x412588` | `0x44D858` |

Both builds retain the backbuffer getter sequence `vt[24] → vt[19]` and the register-preserving `OverlaysEnabled` thunk. Device-vector inspection remains diagnostic-only; production asset eviction is triggered by the removal hook.

### 26100.10248

Windows 11 26H2 build `26300.10248` ships with the analyzed `dwmcore.dll` version `10.0.26100.10248`. Profile selection uses the embedded DLL version.

| Field | 10248 |
| --- | --- |
| Windows OS build | `26300.10248` |
| `minVersion` | `DWM_VER(26100, 10248)` |
| `clipBoxOffset` | `0x7648` |
| `deviceVecFirstRva` | `0x44FFB8` |
| `deviceVecLastRva` | `0x44FFC0` |
| `deviceInfoStride` | `0x10` |
| `deviceLostFlagOffset` | `0x458` |
| `deviceRefCountOffset` | `0x08` |
| `eraseCallOffset` | `0x46` |
| `teardownPath` | `TeardownPath::EraseHook` |
| `deviceLockLeaOffset` | `0x09` |
| `overlaysEnabledThunk` | `true` |

All five AOB signatures are identical to those of the 9818 profile and match uniquely in the analyzed binary. Only the device-vector RVAs and the profile version required updating.

The following addresses are reference RVAs relative to the loaded `dwmcore.dll` base.

| Symbol | 10248 RVA |
| --- | --- |
| `COverlayContext::Present` | `0x185890` |
| `COverlayContext::OverlaysEnabled` | `0x1E5030` |
| `COverlayContext::IsCandidateDirectFlipCompatible` | `0x101B90` |
| `CDeviceManager::ProcessDeviceLost` | `0x0F1670` |
| `CDeviceManager::DeleteUnusedDevices` | `0x0F17A4` |
| Hooked removal function | `0x248738` — standalone erase |
| Device-manager `CRITICAL_SECTION` | `0x44FF90` |
| `OverlayTestMode` | `0x450918` |

The existing backbuffer retrieval path, register-preserving `OverlaysEnabled` thunk and standalone device-removal hook are retained. No changes to the rendering logic were required.

---

## Windows sign-in

**LUT apply on startup** and **HDR gamma fix on startup** control one Task Scheduler task for the current Windows account. The GUI can reuse an existing LUT startup task owned by that account. The first time the window is shown, it offers LUT startup even if no LUT is selected. A minimized first launch defers the question until the window is opened.

| LUT startup | HDR gamma startup | What happens at sign-in                                                                                                                                                  |
| ----------- | ----------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Off         | Off               | The app has no scheduled sign-in action.                                                                                                                                 |
| On          | Off               | Windows starts the GUI with the existing 15-second logon delay to apply the assigned LUTs.                                                                               |
| Off         | On                | After 30 continuous seconds on the unlocked, input-ready local desktop, the GUI checks the live gamma state and applies the saved target if eligible.                    |
| On          | On                | The GUI waits for the same 30-second interval, handles HDR gamma first and applies a configured LUT only if gamma is confirmed active and the desktop is still unlocked. |

The GUI checks the local session when Windows reports a desktop change and throughout the wait. The 30-second interval starts when the session is active, unlocked and its desktop can receive input. An application may be in the foreground. Time spent at the sign-in or lock screen does not count. A lock, user switch or suspend/resume starts a fresh interval. The 15-second LUT-only delay is separate.

Enabling HDR startup displays a **Yes / No** warning about the DWM restart, possible display instability and the 30-second wait. The GUI checks the live LUT and gamma states before acting. An already-active gamma correction satisfies the gamma step. If a LUT is already active and gamma is off, the GUI skips the restart to preserve the LUT. Unknown state or a failed gamma change stops the combined sequence. The status bar shows the requested sign-in target and the outcome.

## GUI preferences and release updates

| Setting | Storage | Behavior |
| --- | --- | --- |
| Theme | `theme_mode` on the `<monitors>` root of `config.xml`, beside `DwmLutGUI.exe` | `Reflect OS` follows Windows’ app color setting live. `Dark` and `Light` select fixed palettes. A missing file or attribute selects `Reflect OS` and saves that default when possible. |
| LUT toggle hotkey | `lut_toggle` on the same XML root | Defaults to `None`. A valid saved key is restored. |
| First-run LUT question | `autostart_asked` on the same XML root | Records whether the user has answered. Task Scheduler supplies the actual enabled/disabled states. |
| HDR gamma target | `HKCU\Software\DwmLutGUI\TargetGamma` | Remembers the selected `2.2`, `2.4` or `2.6` for the account. The default is `2.4`. |
| Updates check | `updates_check` on the same XML root | Accepts `Never`, `At launch`, `Once a day` or `Once a week`. A missing or unrecognized value defaults to `Never`, including on upgrades. |
| Last update check | `last_update_check_utc` on the same XML root | Records the time of the last attempt in UTC. Daily and weekly checks use this timestamp across restarts. |

Users running `DwmLutGUI.exe` from the same directory share `config.xml`, including LUT assignments, the theme, the hotkey, the answer to the first-run question, the update frequency and the last check time. The gamma target and sign-in options are per Windows account.

Two locks coordinate file access across sessions. One protects `config.xml`. The other protects temporary files while the GUI applies, disables or restores LUTs. Each lock has a 30-second timeout.

If two sessions edit the same configuration, saving older monitor settings in one session can overwrite a newer LUT assignment from the other.

Changing the theme updates the main and About windows immediately and preserves the monitor assignments in the XML. Theme changes do not mark a LUT as changed. The bottom status bar reports each correction as `active`, `inactive` or `unknown`, for example `LUT inactive | HDR gamma fix active`. A `(changed)` marker beside an active LUT means its settings can be reapplied.

The GUI saves the selection immediately. If saving fails, the GUI warns you and uses the selection for the current session. Changing the frequency or recording a check does not trigger the LUT’s `(changed)` marker.

**Never** disables automatic checks and cancels any request in progress. **At launch** checks once each time the GUI starts, including when it starts minimized. Restoring the window from the tray does not trigger another check.

**Once a day** checks every 24 hours and **Once a week** every 7 days. Both continue while the GUI runs in the tray. If the GUI was closed when a check became due, it checks once at the next launch. A missing, invalid or future timestamp makes a periodic check due immediately.

The GUI uses the configuration lock to read and update the timestamp before contacting GitHub. This prevents duplicate periodic checks across Windows sessions sharing the same file. Failed requests count toward the interval.

When a check is due, the GUI requests GitHub’s `/repos/GianSegugio/dwm_lut_is_back/releases/latest` endpoint. It compares the numeric part of `tag_name` with the executable’s assembly version. Tags may start with `v` or `V` and may have an underscore suffix. Only a higher, parseable version triggers the update prompt. **Yes** opens the [releases page](https://github.com/GianSegugio/dwm_lut_is_back/releases) for manual download.

## System tray

Right-click the tray icon to see the current **Status** and available commands. Double-click the icon to reopen the main window.

| Tray command                              | What it does                                                                                                                                                                                                   |
| ----------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Apply LUT**                             | Applies or reapplies the assigned LUTs.                                                                                                                                                                        |
| **Disable LUT**                           | Disables LUTs and leaves HDR gamma unchanged.                                                                                                                                                                  |
| **Fix HDR gamma**                         | Turns on the fix using the target selected in the main window.                                                                                                                                                 |
| **Unfix HDR gamma**                       | Turns off the fix. If a LUT is active, DwmLut tries to restore it after DWM restarts.                                                                                                                          |
| **Disable LUT and exit**                  | Disables LUTs and exits once they are confirmed off. Leaves HDR gamma unchanged.                                                                                                                               |
| **Unfix HDR gamma and exit**              | Turns off the fix and exits once it is confirmed off. If a LUT was active, DwmLut also checks that it was restored.                                                                                            |
| **Disable LUT, unfix HDR gamma and exit** | Available only when both corrections are active. Pending startup actions do not count. Disables LUTs first so the gamma change cannot restore them. Exits only after confirming that both corrections are off. |
| **Exit**                                  | Closes the GUI in this Windows session without turning off either correction.                                                                                                                                  |

The three commands ending in **and exit** check the live state before closing. If an operation fails or a requested correction is still active or `unknown`, DwmLut shows an error and stays open. Check **Status** before retrying.

**Disable LUT, unfix HDR gamma and exit** checks both states when the menu opens and again when you click. If either correction is no longer active, the command stops before making changes. It also stops if it cannot confirm LUT removal. If LUT removal succeeds but the gamma fix remains active, use **Unfix HDR gamma and exit** once the cooldown ends.

### During sign-in

During the HDR sign-in countdown, choosing **Fix HDR gamma** requests the change immediately, just like **On** in the main window. A command-line `-fix` sent while the HDR step is pending waits for the countdown. The tray disables gamma commands while either status is unknown or the six-second DWM restart cooldown is in effect.

**Disable LUT** cancels pending LUT applications even when no LUT is active. **Unfix HDR gamma** cancels the pending HDR step and any extra LUT request from `-fix -apply`. A separately scheduled LUT keeps its countdown. Closing the GUI cancels the remaining countdown. These actions leave the saved startup options unchanged. See Combining HDR gamma and LUT commands.

### Tray and command-line exits

The tray command **Disable LUT, unfix HDR gamma and exit** checks both results before closing. The command line `DwmLutGUI.exe -unfix -disable -exit` handles gamma first and closes the GUI even if a change was skipped or failed.

## Command line and single instance

Flags are exact and case-sensitive. The GUI handles the HDR gamma request first, then the LUT request, then the window action. The same rules apply to a new launch and to commands forwarded to the running GUI. The order of the flags on the command line makes no difference.

| Flag | What it does |
| --- | --- |
| `-unfix` | Turns off the HDR gamma fix. Takes precedence over `-fix`. |
| `-fix` | Turns on the HDR gamma fix using the target selected in the GUI. |
| `-apply` | Applies or reapplies the configured LUTs. Takes precedence over `-disable`. |
| `-disable` | Disables LUTs and cancels pending LUT application for this sign-in. Leaves HDR gamma alone. |
| `-exit` | Closes the GUI in this session after any immediate actions. Cancels pending sign-in work and takes precedence over `-minimize`. |
| `-minimize` | Sends the GUI to the system tray. |

`-fix` and `-unfix` use the same checks as **On** and **Off**. If the requested state already matches the live state, DWM keeps running. The GUI skips an immediate gamma change while busy or during the six-second cooldown. It does not queue a retry.

Before changing gamma, the GUI refreshes the live gamma and LUT states. If either is `unknown`, both gamma buttons are disabled and the change is skipped. For a manual or command-line change with an active LUT, the GUI checks the LUT again after acquiring the shared file lock. If that check fails, the GUI stops before restarting DWM. Otherwise, it tries to restore the LUT after the restart and warns if it cannot confirm the result.

### Combining HDR gamma and LUT commands

For an immediate request, `DwmLutGUI.exe -fix -apply` tries the gamma fix first. The GUI can still apply the LUT if the gamma change is skipped or fails. Use `DwmLutGUI.exe -unfix -disable` to switch both corrections off. If the GUI skips the gamma change, it still processes the LUT request. Check **Status** for the result of each action.

During the 30-second HDR sign-in countdown, you can cancel work that the GUI has already scheduled for this sign-in. These commands leave the saved startup options unchanged.

| Command | Effect on pending work |
| --- | --- |
| `-fix` | Keeps the existing countdown. |
| `-fix -apply` | Queues one LUT application, even if **LUT apply on startup** is off. It runs only if gamma is confirmed active and the desktop is still unlocked. |
| `-unfix` | Requests **Off** immediately and cancels the pending HDR step and any extra LUT request from `-fix -apply`. A LUT scheduled through **LUT apply on startup** keeps its original countdown. |
| `-disable` | Cancels both the scheduled LUT and any extra LUT request from `-fix -apply`. The HDR step stays pending. The **Disable** button has the same effect. |
| `-unfix -disable` | Cancels both steps. Neither correction will be turned back on by this countdown. |

Cancellation still takes effect if gamma is already off or the GUI skips the immediate gamma change. The separate 15-second LUT-only delay is managed by Task Scheduler.

### One GUI per Windows session

Users signed in to different Windows sessions can each keep DwmLut open. Within one session, a local mutex determines which launch creates the window, tray icon and hotkey listener. A second launch without arguments shows the **Single instance guard** notice.
A second launch with arguments forwards them through a named pipe for that session and exits. The GUI queues commands while loading, then processes them in the order received. A forwarded `-apply` preserves the current window state.
The listener checks that the sender is running under the same Windows account in the same session, with an interactive logon and administrator rights enabled. It rejects the entire command line if verification fails or the message exceeds 128 KiB.
The launcher allows up to 60 seconds for forwarding. If the first process exits before the pipe connection is established, a waiting launch can take over. To avoid duplicate commands, the launcher retries only before sending begins.

**Exit codes for forwarding:** the second process returns `0` when it finishes sending the arguments or `1` if forwarding fails or times out. The running GUI may still be processing the request when the launcher exits. Check **Status** in the GUI for the actual LUT and HDR gamma states.

## Known Limitations

- **Binary-version lock:** Signatures and offsets are valid for `dwmcore.dll` 10.0.26100.8246 and some later versions (see [SUPPORTED_VERSIONS.txt](SUPPORTED_VERSIONS.txt) for the full list of supported binaries), ImageBase `0x180000000`, thus the tool is not guaranteed to work on older 25H2 builds for which LUT application is skipped entirely as a safety measure. 
  Support for older Windows versions (20H2, 21H1, 22H2, 23H2, 24H2) has been kept but not evaluated; 21H2 (22000) is hardware-validated.
- **Static C++ runtime (build requirement):** the injector links the C++ runtime statically (`/MT`), so `dwm_lut.dll` carries no dependency on the target's `msvcp140.dll` / VC++ redistributable. A dynamic-CRT (`/MD`) build made with the VS2022 17.10+ toolset crashes in `msvcp140!mtx_do_lock` — a null dereference inside `std::mutex::lock`, on the first mutex taken in the LUT path — on any machine whose VC++ runtime predates 14.40, because that toolset's `constexpr` `std::mutex` layout is incompatible with the older runtime. This is unrelated to the dwmcore version; static linking removes it outright.
- **HDR gamma changes restart DWM in the current Windows session.** The screen can briefly go blank. Repeated restarts can disrupt multi-monitor layouts, so the GUI enforces a six-second cooldown. When the GUI opens, it estimates the time remaining from the start time of the newest DWM process it can verify in this session. If the time is unavailable or appears to be in the future, the GUI waits the full six seconds. The label beside the gamma buttons shows the remaining time. The correction runs in memory and leaves `dwmcore.dll` on disk unchanged. An independent DWM restart or a reboot clears the correction. Applying or disabling LUTs alone leaves the current gamma state unchanged.
- **A WCG display needs its own LUT, not an HDR10 one:** when Auto Color Management puts an SDR display into WCG (advanced color), Windows composites it into the same FP16 (scRGB) surface as HDR, so the LUT is taken from the **HDR** slot and the shader applies it in the PQ / BT.2100 domain. The panel is still a wide-gamut display at SDR luminance, though, not an HDR10 one — its peak luminance and response are different — so a LUT authored for, or measured on, a genuine HDR10 display will not be correct there. A LUT for a WCG display has to be measured on that display while it is in WCG mode. Turning "Automatically manage color for apps" off returns the display to plain SDR and to the SDR LUT slot.
- **Startup settings require access to Task Scheduler.** The GUI reads the current task before changing either option. If it cannot read the task, the controls show **unavailable** and offer **Retry**. A failed change displays an error and refreshes the displayed state. The startup table above gives the timing for each combination.
- **Device-teardown safety depends on the correct removal target:** The hook target is decoded from the `call rel32` at `eraseCallOffset` inside `DeleteUnusedDevices`; the offsets for each known removal shape are listed under **Device teardown**. The AOB signature does not cover that call site. The loader checks that its opcode is `0xE8`, but that check alone cannot prove that the target is still the correct removal function after a Windows update. If resolution fails, teardown protection is unavailable. With `DIAG_MONITOR_MATCH=1`, the diagnostic log reports `FAILED to resolve device-removal function - device teardown is UNPROTECTED`. Updating a profile requires verifying both the call location and its target.
- **Troubleshooting after Windows updates:** When a Windows update breaks the tool, the symptom points to the cause:
  - *Nothing happens at all* → a `COverlayContext` **signature** moved (most likely `Present`), or the running dwmcore has **no matching profile**.
  - *Wrong monitor / wrong colors, or only the primary display gets its LUT* → the clip-box **offset** moved, or `GetBackBuffer_25H2`'s `vt[24]`/`vt2[19]` indices moved. Note that dwmcore also carries a monitor-**local** clip box a few fields away that always reads `(0,0)`; picking that one by mistake makes every display collide on one origin, so only the primary is color-managed. The `DIAG_MONITOR_MATCH` build switch dumps every clip-box-shaped RECT per context and is the reliable way to tell them apart on a multi-monitor layout.
  - *Flicker / LUT dropping out on a surface* → `OverlayTestMode` / the overlay hooks moved.
  - *DWM crashes on a monitor being connected/disconnected, or on a fullscreen mode change* → the device-teardown release is not firing. Check the diagnostic log for `FAILED to resolve device-removal function - device teardown is UNPROTECTED`: that means the `CDeviceManager::DeleteUnusedDevices` signature still matched but the `call rel32` at `eraseCallOffset` moved, so `eraseCallOffset` needs updating. If instead the log shows `FAILED to find CDeviceManager::DeleteUnusedDevices (signature miss)`, the signature itself moved. Diagnosed teardown failure produces `CD3DResourceLeakChecker` `int 3` in `dwmcore`, reached via `DeleteUnusedDevices` → the removal function → `CD3DDevice::Release`. (The device-vector offsets and `deviceLostFlagOffset` are read only by the `DIAG_MONITOR_MATCH` build and cannot cause this.)
  - *DWM crashes when a video/app goes fullscreen (overlay path)* → a hooked overlay function is being relied upon by DWM to preserve a volatile register across the call. On the currently profiled 25H2 and 26H2 binaries, `OverlaysEnabled` is hooked through `OverlaysEnabled_thunk` to preserve the registers its callers rely on.
  When the existing hook interfaces remain compatible, adding support for a new build is a **single prepended `g_dwmProfiles[]` entry**, but obtaining the values is a reverse-engineering pass (disassembly + live capture).
- **Exclusive / mode-changed fullscreen is not *guaranteed* to be color-managed:** (e.g. old DirectDraw games switching to a native-resolution fullscreen): such surfaces bypass DWM composition, so the LUT is not reliably reachable (matches ledoge's original limitation). This **no longer crashes DWM** and **recovers its LUTs cleanly on exit**, even on a multi-GPU / multi-monitor setup. Some tests have shown that the LUT may remain applied through such a fullscreen DWM bypass, now that resources stay stable across the transition, but that is not guaranteed. A LUT is applied only while DWM **composites** a surface. When a fullscreen or borderless game presents a flip-model swapchain that DWM promotes to **IndependentFlip** (direct scanout), the frames bypass composition entirely, so no LUT can be applied. This is a DWM decision, made per frame from swapchain state, occlusion, the mouse cursor, and MPO capability, with **no hookable entry point on 25H2** — the relevant `CCompSwapChain` / `CWindowContext` flip-candidate checks are unreachable there. Exclusive-fullscreen apps bypass DWM outright and likewise cannot be reached. Windowed and *composited* fullscreen surfaces (most fullscreen browser video, and legacy fullscreen games that DWM still composites) do get the LUT.
- **Occasional partial repaint right after Apply:** On multi-monitor (especially mixed-DPI/rotated) setups, a region of a display may briefly keep its pre-LUT pixels immediately after Apply, until something redraws that area (moving the mouse or a window over it refreshes it instantly). This is cosmetic and self-healing, the LUT is applied; DWM just hasn't re-composited that region yet. It does not affect color correctness once the surface refreshes.

---

*Last updated: 21 December 2026*
