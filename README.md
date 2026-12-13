# DeviceHub

DeviceHub is a user-mode Windows control panel for the Logitech G604, the Corsair Void family, and an opt-in standard keyboard. It talks to vendor HID collections through the existing Windows HID driver. Secure Boot and memory integrity stay on. There is no kernel driver, no firmware flashing, and no pairing.

## Build

The solution targets .NET 10. `build.ps1` uses the user-local SDK when it is installed under `%LOCALAPPDATA%\Microsoft\dotnet`.

```powershell
./build.ps1
```

The app is `src/DeviceHub.App/bin/Debug/net10.0-windows10.0.19041.0/DeviceHub.exe`. `DeviceHub.exe --probe` rewrites `docs/bringup.md` from the HID devices that are plugged in.

## Modules

Built-in modules live under `src/modules`. Folder names match each `ModuleId` (`standard.keyboard`, `logitech.g604`, `corsair.void-pro`). See [src/modules/README.md](src/modules/README.md) for the file layout and how to add a module.

Built-in assemblies load from the application `modules` folder. An extra module is a `.dhub` zip with `manifest.json`, `manifest.sig`, and the assembly. The hub checks the Ed25519 signature and the assembly hash, then copies it under `%LocalAppData%\DeviceHub\modules`. Unsigned packages stay unloaded unless Developer mode is on.

## Updates

The Updates page stays local-only until `settings.json` has an `updates.repository` value. That value is the base URL whose `/releases/latest` returns a GitHub-style release with `manifest.json` and `manifest.sig`. The hub verifies the signature against the pinned first-party key and checks the package hash. It does not run `git pull`.
