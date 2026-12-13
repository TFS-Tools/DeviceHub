# Device modules

Each folder under `src/modules` is one device module. The folder name is the `ModuleId` the hub loads.

```
src/modules/
  README.md
  standard.keyboard/     generic keyboard
  logitech.g604/         Logitech G604
  corsair.void-pro/      Corsair Void / HS / Virtuoso
  evga.clc/              EVGA CLC / Asetek 690LC
  asus.tuf-gpu/          ASUS TUF RTX 5080
```

A module is a class library that references `DeviceHub.ModuleSdk` and implements `IDeviceModule`. The hub copies the built DLL into `DeviceHub.exe`'s `modules` folder. Only that folder is loaded.

## Files in a module folder

Copy `standard.keyboard` when you start a new device. Keep these names so a folder listing reads as a template:

| File | What it is |
| --- | --- |
| `Module.cs` | Identity, match rules, vendor processes, `Poll`, and `Apply` |
| `Catalog.cs` | Tabs and fields the hub draws |
| `Layout.cs` | Photo views and click targets on the Device tab |
| `*.csproj` | `net10.0` library, `AssemblyName` `DeviceHub.Modules.<Name>` |

Device-specific protocol helpers sit next to those files (`Hidpp.cs`, `OnboardFormat3.cs`). Keep protocol code out of the hub.

## `IDeviceModule`

- `ModuleId` — same as the folder name (`vendor.product`).
- `MatchRules` — VID/PID, product name, keyboard usage, and a priority. Higher priority wins when two modules match.
- `VendorProcesses` — vendor apps (G HUB, iCUE). While they run, the hub turns off that manufacturer's modules and shows a warning. It does not close the vendor software.
- `HasBattery` — false for mains-powered devices. The hub then shows a lightning mark instead of a tray-pinnable battery.
- `Capabilities` — device facts the hub needs without hardcoding VID/PID or module id. Role (`mouse` / `headset` / `keyboard` / `cooler` / `gpu`), transport (`hid` / `usbxpress` / `nvapi`), cable/receiver ids, boom-mute parse, lamp presets, host energy, keyboard hook, default profile settings, and host actions all live here. Two modules may declare the same kind of fact; the hub uses the module attached to that device, so they do not overwrite each other.
- `Catalog` — pages. Use page id `details` and title `Details` for identity, battery, and link facts. The hub adds the facts view on that page.
- `Layout` — one or more views. `Photo = true` uses a product image from `DeviceHub.App/Assets`.
- `Poll` / `Apply` — return protocol requests (HID, USBXpress, or NVAPI). The hub sends them. Do not open devices from the module.
- `EmptySnapshot` — the disconnected or first-seen state.

Hub-wide features stay in the hub: equalizer, battery chip, tray pin, profile store. A module only declares fields and handles reports for that device.

## Wire it into the app

1. Add the project to `DeviceHub.slnx`.
2. Add a `ProjectReference` (output assembly off) in `src/DeviceHub.App/DeviceHub.App.csproj`.
3. Add the built DLL path to `CopyExclusiveModules` in that same project.
4. Add the DLL name to the first-party list in `src/DeviceHub.Core/Security.cs` if the module ships with DeviceHub.

## Extra modules

A third-party package is a `.dhub` zip (`manifest.json`, `manifest.sig`, assembly). The hub verifies the Ed25519 signature and the assembly hash, then copies it under `%LocalAppData%\DeviceHub\modules`. Unsigned packages stay unloaded unless Developer mode is on.
