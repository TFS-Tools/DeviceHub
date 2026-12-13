# Hardware bring-up

Generated 2026-10-24 16:15:28Z

Secure Boot and memory integrity were not changed.

## HID collections

- 046D:C539 Logitech USB Receiver vendor=True collections=8
  collections: 0001:0006 in 9 out 2, 0001:0002 in 9 out 0, 000C:0001 in 5 out 0, 0001:0080 in 2 out 0, FF00:0001 in 7 out 7, FF00:0002 in 20 out 20, FF00:0004 in 32 out 32, FFBC:0088 in 2 out 0
- 0B05:19AF AsusTek Computer Inc. AURA LED Controller vendor=True collections=1
- 0B05:1C8A AsusTek Computer Inc. ROG Gaming Display Aura Device vendor=True collections=1
- 0BDA:1100 Realtek HID Device vendor=True collections=2
- 046D:C31C Logitech USB Keyboard vendor=False collections=2
  collections: 000C:0001 in 3 out 0, 0001:0006 in 9 out 2
- 0B05:1C8A AsusTek Computer Inc. ROG Gaming Display Aura Device vendor=True collections=1
- 1B1C:0A51 Corsair Hid Interface vendor=True collections=3
  collections: 000C:0001 in 3 out 0, FFC5:0001 in 5 out 20, FF00:0001 in 64 out 64

## Read-only handshake

- HID++ ping FF00:0002 report 10 index FF: HID write failed with Win32 1
- HID++ ping FF00:0002 report 11 index FF: The device did not answer in time.
- HID++ ping FF00:0002 report 10 index 01: HID write failed with Win32 1
- HID++ ping FF00:0002 report 11 index 01 answered 1101001804020000
- Paired device name: G604 Wireless Ga
- Void status on FFC5:0001: battery 63%, link connected, micUp True.

## Targets

- G604 or Lightspeed receiver interfaces seen: 1. A C539 receiver is claimed only after its HID++ name contains G604. Duplicate mice need two receivers or one receiver and one Bluetooth radio.
- Corsair Void-family interfaces seen: 1.
- K200 interfaces seen: 0. Other Logitech keyboards stay on the opt-in generic module.

## Not confirmed on hardware in this pass

- G604 onboard button-table offsets. Slot sync stays refused until a sector CRC and a known button map are both present.
- Void auto-shutdown. No command is sent.
- Wired Void sidetone when the wireless feature report is rejected.
- Equalizer APO convolution. No commercial impulse response is bundled.
- No K200 was connected. Software macros were not exercised on that keyboard.
- No update repository is configured. Signed Release checks run only after the Updates repository is set. Extra modules install from a .dhub file.
