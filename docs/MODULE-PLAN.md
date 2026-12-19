# Plan: move device code out of the main app (2026-12-16)

Goal: DeviceHub provides the GUI, the profiles and the slots. A module brings everything its device needs: protocol, libraries, texts, pictures and the names of competing programs. A PC with other hardware never loads or runs it.

Status: done on 2026-12-16, except for the open points below. Sections 1 to 6 are the original analysis and describe the state **before** the move.

## Result

**Chosen route.** The first draft wanted device access in ModuleHost, with one lane per module. Instead a module now has a driver (`ModuleDriver` in the SDK) that the app loads from the module's file and calls through fixed slots: find, open, allow, repair, same device. This keeps macro keys and the wheel free of an extra trip between processes, and a slow monitor cannot block the mouse. The price: driver code runs inside the app process, so a crash in a driver takes the app with it.

| Step | State |
|---|---|
| Names, pictures, imports, competing programs in the modules | Done |
| SystemHost and CodeShell only while a module needs them | Done. Stop one minute after the last such module was turned off, never while fans are watched |
| Sensors are read only while somebody asks | Done (rest after 10 s) |
| Device access of cooler, graphics card, monitor, headset, mouse, PC in the modules | Done. Cooler and graphics card not tried on the device, their modules were off |
| Elevated code only from signed packages | Done. Files next to DeviceHub are trusted because of their folder |
| Installed modules are found again after a restart, checked each time | Done |
| One program instead of four (App, ModuleHost, SystemHost, CodeShell) | Done: modules and the admin calls run inside DeviceHub. The DeviceHub Service (LocalSystem, in Program Files) starts DeviceHub with administrator rights, starts it again after a crash and gives the GPU fans back. Only the 32-bit cooler helper stays a separate process |
| Graphics card light without the Aura library of ASUS | Done (`LightChip.cs`): straight to the ENE chip through the NVIDIA driver, only on board 89D7 with chip AUMA0-E6K5-1107 |
| Test against new device names in App and Core | Done, allowed number is 0 (`ModuleLayoutTests`) |

**Open**
- `GpuFans.cs` and `FanGuard.cs` are still in SystemHost. They move once the new place has been proven with the graphics card module on.
- SystemHost still knows the headset script by its file name.
- `DeviceHub.UsbXpressHost` is still built with the app, only the cooler module starts it.
- Page elements (section 3, point 5): the app still draws special pages by role (mouse, headset, monitor), without naming a product.
- `MouseEnergy.cs` stays in Core as a general function for mice.
- Packages still hold one file (section 3, point 6), and there is no SDK version check yet (point 7).

## 1. Does the layout hold today?

Partly. The split exists and works, but the modules mostly contain the *decisions* (what to read and write). The *code that talks to the hardware* is still in the main app.

| Part | State |
|---|---|
| Modules have their own projects and know only the SDK | Holds |
| Module code runs in its own process (ModuleHost) | Holds for reading and applying. Page descriptions are also loaded into the app itself (`ModuleSurfaces`) |
| A module can bring elevated code (CodeShell, `ICodeShellWorker`) | Holds, but only `asus.monitor` uses it |
| Only installed modules are loaded | Holds for the module files. Not for the code below: it ships with the app on every PC |
| The app knows no specific device | Does not hold: 32 functions (about 1,400 of 4,200 lines) in `HubRuntime.cs` and 28 functions (about 2,100 of 9,800 lines) in `MainWindow.xaml.cs` contain device-specific parts |
| SystemHost runs only what a module needs | Does not hold: it always starts with all sensors, the GPU fan code and two headset scripts |

The line counts come from a search for device names and device terms. They show the size of the job, not exact numbers.

What this means for your example: a Corsair mouse module would already get its own protocol code. But the app would still treat it with Logitech rules in some places (onboard memory, wheel watch, DPI pages, reply checks), because those sit in the app and ask only "is this a mouse?".

## 2. What should move, and where

### To `logitech.g604`
- HID++ reply matching and request ids in `VendorHidSession.cs`, `HidppRejected` in `HubRuntime`
- Wheel and button watch (`NoteMacroWatch`), onboard slot handling (`CopyProfileToOnboardAsync`, `ProfileJsonForApply`)
- `MouseEnergy.cs` (185 lines, battery figures of this mouse)
- G HUB import from `ManufacturerImport.cs`, G HUB names in `ManufacturerWatch` and `DeviceNaming`

### To `corsair.void-pro`
- `CorsairAudio.cs` (140), `CorsairOutputEffects` in `AudioAndMacros.cs`, both PowerShell scripts
- Cable and receiver pairing (`TryAttachCorsairCable`, `ApplyCorsairCableLink`), microphone boom handling
- iCUE import and iCUE names, voice line editor texts

### To `asus.monitor`
- `MonitorSession.cs` (1,216), `MonitorDdc.cs` (98), the XG32 rules in `RememberAbsentDevices`, Widget Center checks
- Stays: `WindowsDisplay.cs` (resolution, HDR and layout are Windows functions, valid for every monitor)

### To `asus.tuf-gpu`
- `NvapiSession.cs` (651), `GpuFanHost.cs`, `GpuIdentity.cs`, twin-card rules (`FindGpuTwin`, `FoldGpuGhosts`)
- From SystemHost: `GpuFans.cs` (186) and `FanGuard.cs` (78), as a CodeShell worker

### To `evga.clc`
- `UsbXpressSession.cs` (482), the helper program `DeviceHub.UsbXpressHost` (215), `NormalizeCoolerPoll`

### To `common.system`
- `Inventory.cs` in SystemHost (1,305). `CpuThermal.cs` becomes a shared service, because the cooler needs it too

### To every module
- Its product names, pictures (`DeviceArt.cs`, `Assets`), default poll times and its own warnings

### Stays in DeviceHub
Window, tray, profiles, scenes, settings, log, updates, macro engine and recorder, Windows audio and equalizer, plain HID access, USB device list, package check.

## 3. What the SDK needs first

1. **Module opens its own device.** New `IModuleTransport` with open, execute, close. Today the app picks the code by name ("usbxpress", "nvapi", "monitor") in `EnsureSession`. Plain HID stays available as a service of the app.
2. **One lane per module in ModuleHost.** Today one loop serves all modules in turn. If device access moves there, a slow monitor would block mouse and headset. This has to come before any transport.
3. **Requested services.** A module lists what it needs, for example `cpu.temp`, `system.sensors`, `elevated`, `audio`, `macros`. DeviceHub starts SystemHost and CodeShell only when an enabled module asks for them, and stops them when the last one is switched off.
4. **Device rules as questions to the module** instead of `IsMouse()` and `IsHeadset()`: find belonging devices (cable and receiver), clean up stored records, what to do when the device leaves, import from the maker's software.
5. **Page elements.** The module describes its pages with general elements (slider, choice, curve, color, picture with hotspots, slot list). DPI stages, onboard slots and report rate become such elements. The app keeps drawing them, so the look stays the same.
6. **Packages with several files.** An installed package currently consists of one DLL. Pictures, helper programs and scripts need a file list, each file covered by the signature.
7. **SDK version** in the manifest, so an older module is refused with a clear message.

## 4. Order

Each step is complete on its own, ends with a working DeviceHub and can be undone. Old and new path never write to the same device at the same time.

| # | Step | Risk | Check before going on |
|---|---|---|---|
| 1 | Names, pictures, poll times, competing programs into the modules | Low | Remove a module: no trace of its device in the app |
| 2 | Requested services, start and stop of SystemHost and CodeShell | Medium | Only the keyboard module on: neither helper runs |
| 3 | Lanes in ModuleHost, `IModuleTransport`, packages with several files | Medium | Test module that answers slowly does not delay another one |
| 4 | `evga.clc` transport. Smallest one, already behind its own helper program | Medium | Pump and fans at start, after a pipe hiccup, on close |
| 5 | `asus.tuf-gpu` transport, fan code and fan guard | High | Fans automatic after close and after ending the process hard |
| 6 | `asus.monitor` transport | High | Both monitors, one off, input switch, HDR |
| 7 | `corsair.void-pro`: pairing, boom, effects, scripts | Medium | Cable, receiver, mute by boom, voice lines |
| 8 | `logitech.g604`: HID++, onboard, wheel watch, import | High | Macros, wheel, sleep and wake, back to onboard on close |
| 9 | Page elements, remove the remaining device checks from `MainWindow` | Medium | Pages look the same before and after (screenshots) |
| 10 | Clean up: `IsMouse()` and similar, empty folders `DeviceHub.CpuHost` and `DeviceHub.MonitorHost` | Low | A test fails when a device name appears in App or Core |

Steps 1 and 2 already bring most of what you want for other PCs: no foreign names, no unneeded elevated helpers. Steps 4 to 8 do not depend on each other, only on step 3.

## 5. What must not break

- **Fan safety.** The fan guard must keep running in a process that outlives DeviceHub. If it moves to CodeShell, CodeShell must not be stopped while fans are set by hand. The new guard has to be proven before the old one is removed.
- **Hand-back on close.** Mouse and fans are released through ModuleHost. With own transports the module has to release them itself within the 5 s limit, also when the app crashes.
- **Elevated code.** Today SystemHost accepts a fixed list of calls. A worker from a module runs with administrator rights, so only signed packages may bring one. At present CodeShell checks only the folder, and a user program can write to that folder. This check is a requirement for step 3.
- **Updates.** CodeShell keeps module files open. It needs an "unload" call or a restart, otherwise an update of a module fails.
- **Stored settings.** Keys and device ids stay the same, so profiles survive the move.
- **32-bit libraries** (USBXpress, the monitor light helper) stay in small helper programs, which then belong to the module.
- **Hot paths.** Macro keys and the wheel must not take an extra trip between processes. Reports stay in the app, the module only supplies the rules.

## 6. Tests per step

1. Before moving: a test that records the requests and answers of the current code (with a simulated device).
2. After moving: the same test against the module.
3. A test that fails when App or Core gains a new device name. Its allowed list shrinks with every step.
4. A short check on the real device, as listed in the table.
