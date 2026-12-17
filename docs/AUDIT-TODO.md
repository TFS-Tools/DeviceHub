# DeviceHub audit to-do list (2026-12-15)

Scope: the past DeviceHub chats, the code in `src`, the tests, the live log (12-11 to 12-15) and the uncommitted changes. The audit itself changed nothing in `src`; items marked as fixed were changed afterwards.

How sure each item is:

- **Test**: reproduced with a small test in a separate copy of the project.
- **Log**: seen in the live log.
- **Code**: follows from the code path and its callers. Not tried on the hardware.
- **Suspected**: plausible, needs a check before fixing.

The existing 95 tests all pass, so none of these items was covered by a test at the time of the audit.

The plan for moving device code into the modules is in [MODULE-PLAN.md](MODULE-PLAN.md).

## Suggested order

1. Items 1 to 5: mouse link, dead buttons, report rate. They affect each other, and most "still not working" mouse complaints lead here.
2. Items 6 to 8: fan safety and the elevated helpers.
3. Items 9 to 15: macros and headset buttons. Small fixes with a visible effect.
4. Items 16 to 22: monitors, identical devices, data safety.
5. Everything else.

---

## A. Critical

### Mouse (G604)

- [x] **1. A late reply is accepted as the answer to the next request.** Test, Log
  - Where: [VendorHidSession.cs:236](../src/DeviceHub.Core/VendorHidSession.cs#L236) `Matches` / `IsHidppReply`, `Transact`, `Requeue`; [Hidpp.cs](../src/modules/logitech.g604/Hidpp.cs) always sends software id 8.
  - What happens: only device, feature and function are compared. After one timeout, every following reply is off by one. In the test, feature slots 1-6 were read as `1,2,3,3,4,5`, so later writes go to the wrong feature. The log has more than 200 timeouts in exactly this step. Battery, wheel, firmware and onboard-memory reads use the same path.
  - Fix: use a new software id (1-15) per request and compare the whole byte. Throw away old replies carrying our id before sending. Apply the same check to error replies. Add the test.
  - **Fixed 2026-12-15, tested in code, not yet on the mouse.** Every request gets its own id, replies and errors must match it exactly, and old replies are dropped.

- [x] **2. Buttons can stay dead after closing DeviceHub.** Code
  - Where: [MainWindow.xaml.cs:134](../src/DeviceHub.App/MainWindow.xaml.cs#L134) `ShutdownHub`, [App.xaml.cs](../src/DeviceHub.App/App.xaml.cs) `OnExit`, [HubRuntime.cs:3640](../src/DeviceHub.Core/HubRuntime.cs#L3640) `DisposeAsync`.
  - What happens: the step that gives buttons and wheel back to the mouse runs in `DisposeAsync`, but exit does not wait for it. The last log lines (up to 60 s) can be lost the same way. Windows shutdown is not handled either.
  - Fix: wait for `DisposeAsync` with a limit of about 5 s before exiting, and do the same on `SessionEnding`.
  - **Fixed 2026-12-15, tested in code, not yet on the mouse.** Exit and Windows shutdown now wait up to 5 s. Also fixed: cancelling a poll on exit broke the connection to the module process, so the hand-back could not run.

- [x] **3. Handing the buttons back is marked as done before the mouse confirms it.** Code
  - Where: [G604 Module.cs:1094](../src/modules/logitech.g604/Module.cs#L1094) `QueueHandBack`, used by `EnterOnboard`, `ApplyMode` and `listener-stop`; [HubRuntime.cs:400](../src/DeviceHub.Core/HubRuntime.cs#L400) ignores the replies.
  - What happens: if that one write times out, the "silence the buttons" table stays active in onboard mode. This fits the reports of lost clicks and macros in OB mode.
  - Fix: set `MapRestored` and `SpyStopped` only after a good reply, read the table back, and retry.
  - **Fixed 2026-12-15, tested in code, not yet on the mouse.** Only a confirmed reply counts. Lost writes are repeated and the button table is read back. Turning the module off uses the same steps.

- [x] **4. Error replies from the mouse are never handled.** Code, Log
  - Where: [HubRuntime.cs:2281](../src/DeviceHub.Core/HubRuntime.cs#L2281) marks a rejected request as failed; [G604 Module.cs:340](../src/modules/logitech.g604/Module.cs#L340) only reads error codes from successful ones, so that block never runs.
  - What happens: a rejected report rate is retried on every poll. Rejections also count as "mouse stopped answering" and restart the listener. No error code is ever logged (0 lines in the log), and a rejection is logged as a timeout.
  - Fix: pass rejections on as their own state with the error code. Back off on a rejected rate and don't count rejections as a lost link.
  - **Fixed 2026-12-15, tested in code, not yet on the mouse.** Error replies are read and their code is logged. A rejected rate pauses for 30 s and no longer restarts the listener.

- [x] **5. The displayed report rate can be wrong after a mode switch.** Suspected
  - Where: [G604 Module.cs:302](../src/modules/logitech.g604/Module.cs#L302) `QueueHostRate`, `VerifySoftware`; [HubRuntime.cs:175](../src/DeviceHub.Core/HubRuntime.cs#L175).
  - What happens: the remembered rate is not cleared when the mouse changes mode or sleeps, so the hub may believe 500 Hz is already set. The log shows 5 failed rate writes.
  - Fix: clear it on every mode change and reconnect, read it back in `VerifySoftware`, and show the rate the mouse reports. Test desktop, game, idle and wake on the real mouse.
  - **Fixed 2026-12-15, tested in code, not yet on the mouse.** The rate is forgotten on every mode change, reconnect and button-map reset, and read back with the regular software check.

### Fans and elevated helpers

- [x] **6. GPU fan control has no safe fallback.** Code (the GPU module is currently off)
  - Where: [HubRuntime.cs:2564](../src/DeviceHub.Core/HubRuntime.cs#L2564) `NoteGpuZeroDb`, [tuf-gpu Module.cs:92](../src/modules/asus.tuf-gpu/Module.cs#L92), [Protocol.cs:104](../src/modules/asus.tuf-gpu/Protocol.cs#L104), [GpuFans.cs](../src/DeviceHub.SystemHost/GpuFans.cs).
  - What happens: in 0 dB mode the 70 °C trip does nothing if the temperature can't be read, and an old value is kept after a failed read. The duty is remembered before the write succeeds (line 105), so a failed write is not repeated. Nothing ever sets the fans back to automatic on exit, crash, sleep or module off.
  - Fix: no fresh temperature for 5 s means automatic. Store the duty only after success. Restore automatic on exit and module off, and add a watchdog in SystemHost for when DeviceHub disappears.
  - **Fixed 2026-12-16, tested with a simulated GPU, not on the card (the module is off).** Closing DeviceHub, turning the module off or a crash of the app sets the fans to automatic. The stored settings are written from the first poll on, in every mode, and again after sleep. No temperature for 10 s means automatic, 70 °C ends fanless without touching the profile, 85 °C means 100%. A duty counts only once it was written.
  - **Fixed 2026-12-16, confirmed on the card with a stand-in program that was killed, not with DeviceHub itself.** The elevated helper watches the process that set the fans ([FanGuard.cs](../src/DeviceHub.SystemHost/FanGuard.cs)). When it ends, or does not renew its setting for 3 minutes, the fans go back to automatic. On the card this took less than 3 s. The 3-minute limit is only tested in simulation. Not covered: helper and DeviceHub killed together.
  - **Found 2026-12-16:** GPU Tweak III (`GPU Tweak III.exe`, `ASUSGPUFanService.exe`) runs on this PC. With DeviceHub closed, something still resets the fans to 30% manual within about 3 s, even after 100%, most likely its fan service. DeviceHub did not warn, because the module listed `GPUTweak3.exe`, `GPUTweakIII.exe` and `ASUSGPUTweakService.exe` ([Module.cs](../src/modules/asus.tuf-gpu/Module.cs)). Fix: add the real names, and show the warning only for the GPU, not for the ASUS monitors (conflicts are matched by manufacturer).
  - **Warning added 2026-12-16, tested in code.** The GPU module now lists the real names, and a warning belongs to the module it comes from, so the ASUS monitors are not affected. GPU Tweak III itself still overrides the fans while its service runs.

- [x] **7. One missed connection disables the elevated helper for 10 seconds.** Code
  - Where: [HostService.cs:115](../src/DeviceHub.Core/HostService.cs#L115) `_pipeMissingUntil`, `Invoke`, `_started`; [HubRuntime.cs:145](../src/DeviceHub.Core/HubRuntime.cs#L145).
  - What happens: after a 300 ms miss, fan writes, CPU temperature and scrolling in elevated windows stop for 10 s. `Invoke` then waits 8 s on a file inbox the current helper no longer reads. A crashed helper is never restarted. If the code shell restarts, the monitor worker is not loaded again, so monitor control is dead until DeviceHub restarts.
  - Fix: retry briefly, remove the file fallback, restart with back-off, and reload workers on "not loaded".
  - **Fixed 2026-12-16, tested with a simulated helper.** Writes wait up to 3 s for a connection, readings retry after 1 s. The dead file fallback is gone. A crashed helper is started again at most 3 times, 1 minute apart. A lost monitor worker is loaded again.

- [ ] **8. Any program running as you can get administrator rights through DeviceHub.** Code
  - Where: [CodeShell Program.cs:75](../src/DeviceHub.CodeShell/Program.cs#L75) `Load` / `Allowed`; [Dispatcher.cs:124](../src/DeviceHub.SystemHost/Dispatcher.cs#L124) `script.run`, `file.write`, `codeshell.start`.
  - What happens: the elevated code shell loads DLLs from a folder any program can write to, without checking a signature. SystemHost runs scripts from the app folder, which is currently `bin\Debug` in your Documents.
  - Fix: install to Program Files, check signature or hash before loading or running, verify the calling program, and drop the `%LocalAppData%` folder for elevated code.

---

## B. High

### Macros and buttons

- [x] **9. The headset's mute and action buttons are ignored.** Code
  - Where: [HubRuntime.cs:2881](../src/DeviceHub.Core/HubRuntime.cs#L2881) `NoteHeadsetButtons`, then `HeadsetMicButtonAsync` (2953) and `HeadsetActionButtonAsync` (3088).
  - What happens: the first method stores the press time, the second sees "less than 300 ms ago" and returns. So mute, EQ cycle, the surround long press and any binding on those buttons never run on this path. The long press is also only noticed when another report arrives.
  - Fix: keep the 300 ms check in one place, and use a timer for the long press.
  - **Fixed 2026-12-16, tested.** One place decides what is a press. In the log your VOID ELITE only ever sent its volume keys on this path; mute and wheel press arrive in the status report, which always worked.

- [ ] **10. Keyboard macros misbehave while the key is held.** Code
  - Where: [MainWindow.xaml.cs:9433](../src/DeviceHub.App/MainWindow.xaml.cs#L9433) `TryPlayKeyboardBinding`, `LowLevelKeyboard`, `PlayAssigned`.
  - What happens: Windows key repeat counts as new presses. "Once" plays again and again, "Toggle" switches itself off and on, and while a macro runs the original key leaks into the app.
  - Fix: remember held keys, act on the first press only, and swallow repeats and the release.

- [ ] **11. A running macro silently blocks all "once" macros.** Code
  - Where: [MainWindow.xaml.cs:6025](../src/DeviceHub.App/MainWindow.xaml.cs#L6025); one shared `_macroPlaying` flag.
  - What happens: with a toggle macro running, other macros do nothing, yet the log says "playing". When two repeats overlap, the first to end clears the flag.
  - Fix: track running macros per button.

- [ ] **12. A repeating macro can get stuck when the profile changes.** Code
  - Where: [MainWindow.xaml.cs:6101](../src/DeviceHub.App/MainWindow.xaml.cs#L6101) `ReleaseControl`.
  - What happens: on release, the new profile decides whether to stop. If it has no hold macro there, the old one keeps running. Nothing releases held keys when the mouse disconnects either, and `MouseSpyMask` is not cleared, so the next press can be missed.
  - Fix: always stop what was started by that button. Release everything on profile switch, disconnect and exit.

- [ ] **13. Pause releases held mouse buttons.** Code
  - Where: [MainWindow.xaml.cs:337](../src/DeviceHub.App/MainWindow.xaml.cs#L337), [AudioAndMacros.cs:628](../src/DeviceHub.Core/AudioAndMacros.cs#L628).
  - What happens: while paused, every refresh (about twice a second) releases held middle, back and forward buttons, so dragging breaks. A running "once" macro is not stopped by pause.
  - Fix: release once when pause starts, only for macros, and give "once" macros a stop signal.

- [ ] **14. Editing the macro of an assigned key has no effect.** Test
  - Where: [AudioAndMacros.cs:271](../src/DeviceHub.Core/AudioAndMacros.cs#L271) `StepsForControl`, [MainWindow.xaml.cs:7928](../src/DeviceHub.App/MainWindow.xaml.cs#L7928) `AssignKeyMacro`.
  - What happens: assigning a key also creates a "macro" in the library. Changes to its steps or repeat mode are saved, but the button still sends the plain key. Clearing the button leaves that macro behind.
  - Fix: switch the button to the macro when it is edited, or don't list plain keys as macros. Remove the leftover on clear.

- [ ] **15. A macro with a missing key release leaves the key pressed.** Code
  - Where: [AudioAndMacros.cs:317](../src/DeviceHub.Core/AudioAndMacros.cs#L317) `Play`. Keys are only released on cancel. Stopping a recording mid-press or removing one step creates such a macro.
  - Fix: release leftover keys in a `finally`, and warn in the editor.

### Onboard memory

- [ ] **16. Damaged onboard memory reads are accepted.** Test
  - Where: [G604 Module.cs:676](../src/modules/logitech.g604/Module.cs#L676) `ConsumeSector`, `DumpStep` (870), `TryPlanCopy` (252).
  - What happens: the checksum result is overwritten with "OK" after the last sector, so the existing 3 retries never start. The bad data can then be used as the base when a profile is copied to the mouse.
  - Fix: keep a checksum result per sector, re-read only bad ones, and refuse the copy while the target sector or the directory is bad. Check whether the copied slot is also enabled in the directory (suspected gap).

### Applying settings

- [x] **17. Follow-up steps are checked against the wrong answer.** Code
  - Where: [HubRuntime.cs:737](../src/DeviceHub.Core/HubRuntime.cs#L737) `ApplyActiveCore`.
  - What happens: answers are collected over all rounds, but each round is compared with the first one. A failed read-back on a monitor isn't noticed, repeats up to 12 times and ends in "Apply did not finish." Mode switch and onboard copy use the same loop.
  - Fix: use `next[i]`.
  - **Fixed 2026-12-16** (`next[i]`). No test of its own.

- [ ] **18. Monitor: picture values are sent before the picture mode.** Test (order), Suspected (effect)
  - Where: [asus.monitor Module.cs:126](../src/modules/asus.monitor/Module.cs#L126) `BuildApply`, [MonitorSession.cs:265](../src/DeviceHub.Core/MonitorSession.cs#L265).
  - What happens: brightness, contrast and colours go out first, then the mode, and the panel loads that mode's own values. Switching profile also skips VRR, OLED protection, KVM, crosshair and power LED although they are saved per profile.
  - Fix: send the mode first, wait, then the values. Send the remaining profile keys, or show them as "not part of a profile".

- [ ] **19. Monitor: failed writes are shown as applied.** Code
  - Where: [MonitorSession.cs:111](../src/DeviceHub.Core/MonitorSession.cs#L111) `HadWork` ignores the `fc` group (power LED, automatic input). One success out of many counts as full success. Line 220 marks pixel cleaning before the write, so a failed start blocks all monitor writes for 7 minutes.
  - Fix: return the list of failed keys and show it. Mark cleaning after success only.

### Devices and data

- [ ] **20. Two identical devices become one.** Code
  - Where: [HubRuntime.cs:1450](../src/DeviceHub.Core/HubRuntime.cs#L1450) `SameReportedDevice`, `FindReportedRecord`, `RememberAbsentDevices`, [HidEnumerator.cs:238](../src/DeviceHub.Core/HidEnumerator.cs#L238).
  - What happens: same model means same device. That was added so a device keeps its settings on another USB port, but it conflicts with your wish for several devices of the same kind. Media buttons are also shared between headsets.
  - Fix: match the exact id first. Fall back to the model only if the saved device isn't connected and exactly one candidate exists.

- [ ] **21. Unreadable settings are replaced by defaults.** Code
  - Where: [Foundation.cs:339](../src/DeviceHub.Core/Foundation.cs#L339) `SettingsStore.Load`.
  - Fix: save the old text to a backup row or file first and tell the user.

- [ ] **22. Shared lists are changed from several threads.** Code
  - Where: `_live`, `Settings.Devices`, `Conflicts`, `_energyWanted` in [HubRuntime.cs](../src/DeviceHub.Core/HubRuntime.cs); `InterfaceCache` in [HidEnumerator.cs:259](../src/DeviceHub.Core/HidEnumerator.cs#L259). `WriteOutputsAsync` and `IdentifyAsync` also skip the per-device lock.
  - What happens: rare crashes or "collection was modified", and lamp frames mixing with other writes.
  - Fix: change them on one thread, hand out copies to the UI, and always take the device lock.
  - **Partly fixed 2026-12-16, tested.** The device list can now change while others walk through it. That was the crash in the log ("Headset lamp frame was not sent", 2 times). `Settings.Devices`, `Conflicts` and the missing device locks are still open.

- [ ] **23. Equalizer APO: your own configuration is removed.** Test
  - Where: [AudioAndMacros.cs:1414](../src/DeviceHub.Core/AudioAndMacros.cs#L1414) `WrapUserConfig`; `ExtractUserConfig` is never called.
  - What happens: `config.txt` is reduced to DeviceHub's include. One backup is made the first time, none when the file is written with administrator rights.
  - Fix: keep the user's lines, replace only the DeviceHub block, and back up in both paths.

### Uncommitted changes in your working copy

- [ ] **24. Check these before committing.** Code
  - [DdcWorker.cs:104](../src/modules/asus.monitor/DdcWorker.cs#L104): the first code that doesn't answer ends the whole group of 6, with one attempt. One unsupported code hides power LED, OLED settings or firmware, and the page may keep re-reading. Use `continue`, 2 attempts, and remember unsupported codes.
  - [MonitorSession.cs:916](../src/DeviceHub.Core/MonitorSession.cs#L916): only names with "XG32" count as a monitor, and saved records of other ASUS monitors can be deleted. Never delete a record because it isn't recognised.
  - [HubRuntime.cs:1184](../src/DeviceHub.Core/HubRuntime.cs#L1184): the new 60 s rule for monitors is never reached, because monitors leave the loop a few lines earlier.
  - Fixed 2026-12-16, confirmed in the running app: serial fallback (`unused[0]`, `DISPLAYn`) could swap the profiles of two equal monitors. The monitor is now matched by its output, and a serial is never guessed between two monitors.
  - [MainWindow.xaml.cs:5691](../src/DeviceHub.App/MainWindow.xaml.cs#L5691) is fine: it makes the pre-ticked boxes in the link dialog count. With exactly one candidate, devices are still linked without asking.

### Reported 2026-12-16

- [x] **Mouse: macros and wheel dead after a DeviceHub start, SW shown although the mouse was in OB.** Log: the takeover ran one request at a time (52 s until the wheel), a restart of the mouse was announced but ignored, and the check for it waited behind the memory dump. SW was shown from assumptions. Reworked: the takeover goes out in one batch, a restart triggers it again, the label shows only what the mouse reported, and closing DeviceHub switches to OB. Tests in `MouseTakeoverTests.cs`.
- [x] **Cooler: settings were not sent at start and after sleep, and fans did not have to reach 100% at 60 °C liquid.** Fixed, tested with a simulated cooler (`FanSafetyTests.cs`), not on the cooler (the module is off). Closing leaves it on its standard curve with at least 60% pump.
- [x] **Slider: a click jumps too far.** A click now moves the lever a quarter of the way, at least one step.
- [x] **Both ROG monitors offline when only one is on.** Reproduced with one ROG on. Windows also lists monitors that are off, and DeviceHub took the first one instead of the active one. Fixed in `MonitorSession.cs` (`ReadActiveMonitor`, `Pick`, `SerialFor`), tests in `MonitorLookupTests.cs`. Confirmed in the running app: the one ROG that was on stayed connected and took brightness changes, and the second one came back with its own serial.
- [x] **Slider: a click beside the lever moved too little and was not applied; values must go out on release only.** Fixed for every slider in `SliderRelease.cs`, checked with simulated events on a real WPF slider. Not yet tried in the app.

---

## C. Medium

### Mouse and keyboard

- [ ] 25. The G604 never shows as disconnected once its features were read ([Module.cs:1279](../src/modules/logitech.g604/Module.cs#L1279), [HubRuntime.cs:2198](../src/DeviceHub.Core/HubRuntime.cs#L2198)). Keep the battery row, but show "asleep" or "away". Code
- [ ] 26. The "reconnected" notice is used without checking its "link lost" flag ([Module.cs:323](../src/modules/logitech.g604/Module.cs#L323)). Code
- [ ] 27. DPI shift can't work: no button offers it, it is a fixed 2 s instead of "while held", and the module asks for the same write again until the hub gives up ([Module.cs:159](../src/modules/logitech.g604/Module.cs#L159), [MainWindow.xaml.cs:6118](../src/DeviceHub.App/MainWindow.xaml.cs#L6118)). Test (never finishes)
- [ ] 28. G HUB import maps the numpad wrongly: Enter becomes ".", 1 becomes 0, 5 becomes 4; 6-9, 0 and "." are dropped; the Menu key becomes Help ([ManufacturerImport.cs:632](../src/DeviceHub.Core/ManufacturerImport.cs#L632)). It also leaves a copy of the G HUB settings in the temp folder. Test
- [ ] 29. iCUE profile import creates empty profiles ([ManufacturerImport.cs:463](../src/DeviceHub.Core/ManufacturerImport.cs#L463)). Import the values or don't offer them. Code
- [ ] 30. Keyboard macros react to every keyboard, not just the selected one, because the Windows hook doesn't report the device. Combine it with raw input or say so in the UI. Code
- [ ] 31. Fullscreen browser video counts as a game, because the fullscreen check runs before the desktop-app check ([HubRuntime.cs:3795](../src/DeviceHub.Core/HubRuntime.cs#L3795)). This keeps the high report rate. Code
- [ ] 32. Automatic profile switch runs every 50 ms, retries a failed switch every 2 s, and does not check whether the device is present ([HubRuntime.cs:3563](../src/DeviceHub.Core/HubRuntime.cs#L3563)). Code
- [ ] 33. A hotkey already used by another program is skipped without a message ([MainWindow.xaml.cs:8985](../src/DeviceHub.App/MainWindow.xaml.cs#L8985)). Code

### Monitors

- [ ] 34. A setting waiting in the queue is written into whichever profile is active when it runs ([ApplyQueue.cs:180](../src/DeviceHub.Core/HubRuntime.ApplyQueue.cs#L180)). Store the profile id with the entry. Code
- [ ] 35. Aura effects go to all ASUS light devices, not only the chosen monitor, and an empty monitor write follows, which logs "apply produced no writes" ([AuraLight.cs](../src/modules/asus.monitor/AuraLight.cs), [Module.cs:96](../src/modules/asus.monitor/Module.cs#L96)). Code, Log
- [ ] 36. Sniper offers 6 zoom levels but only on/off is sent. Find the register or offer on/off. Code
- [ ] 37. Damaged or locked Display Widget Center data can make all monitors disappear, and DeviceHub edits that program's file ([MonitorSession.cs:411](../src/DeviceHub.Core/MonitorSession.cs#L411), [1017](../src/DeviceHub.Core/MonitorSession.cs#L1017)). Catch the error and don't write to it. Code
- [ ] 38. "That display is not attached" appeared 13 times for a brightness change. Re-detect once before failing. Log

### Headset and sound

- [ ] 39. Every headset write, even lights, forces the stored microphone mute again ([HubRuntime.cs:3080](../src/DeviceHub.Core/HubRuntime.cs#L3080)). The log has 889 mute writes and 790 "mic-mute" applies in four days. Only write on change. Code, Log
- [x] 40. Boom mute can lag, because it waits for a second report while polling is slow. Log: about 30 s after most starts. Fixed 2026-12-16: the arm is checked again after 2 s.
- [ ] 41. One of three Windows errors pauses all headset writes for 60 s ([HubRuntime.cs:2293](../src/DeviceHub.Core/HubRuntime.cs#L2293)). Start with 2-5 s and grow. Code
- [ ] 42. "Headset disconnected" can be announced repeatedly, because it isn't compared with the previous state ([MainWindow.xaml.cs:9184](../src/DeviceHub.App/MainWindow.xaml.cs#L9184)). Code
- [ ] 43. The APO setup script changes every playback device if the id can't be read, doesn't save the old effects, and can report failure after succeeding on the second try ([Enable-HeadsetEqualizer.ps1](../src/DeviceHub.App/scripts/Enable-HeadsetEqualizer.ps1)). Code
- [ ] 44. The lamp timer wakes the app about 60 times a second even with no animation ([MainWindow.xaml.cs:8484](../src/DeviceHub.App/MainWindow.xaml.cs#L8484)). Start it only when needed. Code

### Core, cooler, updates

- [ ] 45. (The cooler part is fixed 2026-12-16 and tested: a helper that hangs is replaced, and after 3 failed requests the connection is opened again.) Module calls have no timeout, and a dead module host is never restarted, so one hanging module stops all devices ([ModuleSupervisor.cs:129](../src/DeviceHub.Core/ModuleSupervisor.cs#L129)). The cooler's helper has the same endless wait ([UsbXpressSession.cs:222](../src/DeviceHub.Core/UsbXpressSession.cs#L222)). Code
- [ ] 46. Devices are polled one after another, so one timeout delays the rest. Poll per device. Code
- [ ] 47. The sensor helper reads all sensors, including drives and GPU, every 500 ms ([SystemHost Program.cs:47](../src/DeviceHub.SystemHost/Program.cs#L47)). DeviceHub and the helper each use about 3% of a core. Read slow sensors every 30-60 s or only while visible. Code
- [ ] 48. Deleting the active profile, linking devices and copying settings don't write to the hardware. "Restore backup" after a failure only logs a path, and old backups are never removed (205 stored). Code
- [ ] 49. The cooler reports success even if there was no confirmation, and shows 0 °C and 0 rpm before the first reading. Code
- [ ] 50. Updates: a normal GitHub page address fails, any different version counts as "new", the package is downloaded and thrown away, a missing hash is accepted, and nothing is installed ([Updates.cs](../src/DeviceHub.Core/Updates.cs)). No repository is set. Code
- [ ] 51. Added module packages are not loaded after a restart, and their file names from the package are used without a path check ([ModuleSupervisor.cs:100](../src/DeviceHub.Core/ModuleSupervisor.cs#L100), [114](../src/DeviceHub.Core/ModuleSupervisor.cs#L114)). Code
- [ ] 52. The SQLite package has a known high-severity vulnerability (`SQLitePCLRaw.lib.e_sqlite3` 2.1.11, GHSA-2m69-gcr7-jv3). Update it. Build warning
- [ ] 53. The log is flooded: 20,000 rows cover four days, and one mouse message appears 3,782 times. Each button press is stored with the name of the app in front. Move these to a debug level that is off by default, and keep a batch if saving fails ([Foundation.cs:88](../src/DeviceHub.Core/Foundation.cs#L88)). Log
- [ ] 54. Unit tests write into your real database: about 71 leftover profiles named `instance-...`. Make the path configurable, use a temp database in tests, and clean up the rows. Log

---

## D. Low and cleanup

- [ ] 55. Graphics cards over 4 GB show 4 GB under Board, because Windows reports that field in 32 bits ([Inventory.cs:418](../src/DeviceHub.SystemHost/Inventory.cs#L418)). "Kernel DMA protection: On" means "available", not "active". Code
- [ ] 56. G604 firmware build is shown as decimal instead of hex ([Module.cs:1176](../src/modules/logitech.g604/Module.cs#L1176)). Suspected
- [ ] 57. Unused code: `CrossfeedEngine` and `PeakEqualizer`, scenes (you wanted them removed), `TraceOne`, `_heldKeys`, `OverflowWidth`, `GpuFans.LastSeq`, `ExtractUserConfig`.
- [ ] 58. Device-specific code is still in Core (`NoteMacroWatch`, `HidppRejected`, `CorsairAudio`, boom mute). You asked for it to live in the modules only.
- [ ] 59. Duplicate VOID ELITE and K200 records in the saved settings, probably left from earlier id formats.
- [ ] 60. Leftovers: `src/DeviceHub.CpuHost`, `src/DeviceHub.MonitorHost`, `Saved`, `tmp`, `launch_ts.txt`, empty `tools`, and an 84 MB G HUB tray copy in `%LocalAppData%\DeviceHub\lghub-tray`. I found nothing in the code or Windows autostart that uses the copy; confirm before deleting.
- [ ] 61. Docs are out of date (README, bringup.md, modules README).
- [ ] 62. Windows starts DeviceHub from `bin\Debug`, and G HUB's tray also starts with Windows and can compete for the mouse.

---

## E. From the chats: claimed done, never confirmed

Try these on the hardware after the fixes above:

- [ ] Energy saving: desktop 125 Hz, game 500 Hz, idle after 1 minute, and back (items 4, 5, 31).
- [ ] Onboard mode: clicks and macros after idle, after switching, and after closing DeviceHub (items 2, 3).
- [ ] Copying a profile to an onboard slot and selecting it on the mouse (item 16).
- [ ] Macro changes from 12-01: set all delays, click steps, repeat modes, removing a single button (items 10-15).
- [ ] Boom mute without the headset dropping out, and lights returning after a reconnect (items 39-41).
- [ ] Monitor HDR picture no longer getting stuck (items 18, 34).

Already fixed, although older notes list them as open: the second start now shows the window; the raw input, keyboard hook and lamp errors are caught; dragging the window no longer crashes.
