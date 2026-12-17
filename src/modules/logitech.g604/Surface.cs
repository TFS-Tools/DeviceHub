using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

public sealed class G604Surface : ModuleSurface
{
    private static string? _installedFolder;

    public override IReadOnlyList<string> Pictures(string? viewId, string product) => viewId switch
    {
        "side" => ["g604-side.png"],
        "top" or "front" => ["g604-top.png"],
        _ => [.. Installed("g604.png"), "g604-top.png"],
    };

    // The picture that G HUB brought along. The folder is searched once.
    private static IEnumerable<string> Installed(string name)
    {
        if (_installedFolder is null)
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LGHUB");
            try
            {
                _installedFolder = Directory.Exists(root)
                    ? Path.GetDirectoryName(Directory.EnumerateFiles(root, name, SearchOption.AllDirectories).FirstOrDefault()) ?? ""
                    : "";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _installedFolder = "";
            }
        }

        return _installedFolder.Length == 0 ? [] : [Path.Combine(_installedFolder, name)];
    }

    // HID++ 1.0 and 2.0 error messages.
    public override bool Refused(byte[] response) =>
        response.Length > 2 && response[0] is 0x10 or 0x11 or 0x12 && response[2] is 0x8F or 0xFF;

    public override IEnumerable<string> Handshake(PhysicalHidDevice device, Func<HidCollectionInfo, IProtocolSession> open) =>
        device.ProductId == 0xC539 ? G604.Handshake.Receiver(device, open) : [];

    public override string? ControlLabel(string controlId) => controlId switch
    {
        "left" => "Left click",
        "right" => "Right click",
        "middle" => "Middle click",
        "scroll-up" => "Scroll up",
        "scroll-down" => "Scroll down",
        "g12" or "scroll-left" => "Back",
        "g13" or "scroll-right" => "Forward",
        "dpi-up" => "DPI up",
        "dpi-down" => "DPI down",
        "g4" or "g5" or "g6" or "g7" or "g8" or "g9" => "None",
        "g-shift" => "G-shift",
        "wheel-mode" => "Wheel mode",
        "profile" => "Profile",
        _ => null,
    };

    public override bool TrySpy(byte[] report, int spyIndex, ref int previousMask, out IReadOnlyList<string> pressed, out IReadOnlyList<string> released)
    {
        pressed = [];
        released = [];
        if (spyIndex is < 0 or > 255 || !G604Controls.IsSpy(report, (byte)spyIndex))
            return false;

        var mask = G604Controls.ReadMask(report);
        var rising = mask & ~previousMask;
        var falling = previousMask & ~mask;
        previousMask = mask;
        pressed = G604Controls.FromMask(rising);
        released = G604Controls.FromMask(falling);
        return true;
    }

    // 0x2121 wheelMovement event (function 0, software id 0):
    // [report id, device, feature, 0x00, flags, deltaV hi, deltaV lo, ...].
    // flags bit4 = high-resolution units (8 per notch on this wheel).
    public override bool TryWheel(byte[] report, int wheelIndex, out int wheelDelta)
    {
        wheelDelta = 0;
        if (wheelIndex is <= 0 or > 255 || report.Length < 7 || report[0] is not (0x10 or 0x11)
            || report[2] != wheelIndex || report[3] != 0x00)
            return false;
        var deltaV = (short)((report[5] << 8) | report[6]);
        wheelDelta = (report[4] & 0x10) != 0 ? deltaV * 15 : deltaV * 120;
        return true;
    }
}
