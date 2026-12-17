using System.Text;
using System.Text.Json;

namespace DeviceHub.Modules.AsusTufGpu;

public interface ILightBus
{
    bool Read(byte command, byte[] data);
    bool Write(byte command, byte[] data);
}

// Colors holds RRGGBB for every LED.
public sealed record LightState(int Direct, int Effect, int Speed, int Direction, string Colors);

public sealed record LightReply(LightState? Light, int Leds, string Problem);

// The light chip on the graphics card (ENE). A value is reached by first pointing to its
// register. Changes show after "apply" and are gone after a full power-off: the command
// that stores them in the chip is deliberately not here.
public sealed class LightChip(ILightBus bus)
{
    private const string KnownChip = "AUMA0-E6K5-1107";
    private const int NameAt = 0x1000;
    private const int LedCountAt = 0x1C03;
    private const int DirectAt = 0x8020;
    private const int EffectAt = 0x8021;
    private const int SpeedAt = 0x8022;
    private const int DirectionAt = 0x8023;
    private const int ApplyAt = 0x80A0;
    private const int ColorsAt = 0x8160;
    private const int MaxLeds = 10;
    private const int LastEffect = 14;
    private const byte Point = 0x00;
    private const byte Put = 0x01;
    private const byte Get = 0x81;

    // The pointer is shared, so two callers must not mix.
    private static readonly object Gate = new();
    private int _leds;

    public LightReply Read() => Guarded(() => new LightReply(Current(), _leds, ""));

    public LightReply Set(LightState wanted) => Guarded(() =>
    {
        if (!Valid(wanted))
            return new LightReply(null, _leds, "The light chip does not know these values.");
        Write(wanted);
        var now = Current();
        if (now != wanted)
        {
            Write(wanted);
            now = Current();
        }

        return new LightReply(now, _leds, "");
    });

    private LightReply Guarded(Func<LightReply> work)
    {
        lock (Gate)
        {
            try
            {
                return Identify() is { } problem ? new LightReply(null, 0, problem) : work();
            }
            catch (IOException ex)
            {
                return new LightReply(null, 0, ex.Message);
            }
        }
    }

    private string? Identify()
    {
        // Chips of this family answer 0 to 15 here, without the pointer.
        for (var i = 0; i < 16; i++)
        {
            if (ReadByte((byte)(0xA0 + i)) != i)
                return "The light chip does not answer as expected.";
        }

        if (_leds > 0)
            return null;
        var name = Encoding.ASCII.GetString(Enumerable.Range(NameAt, 16).Select(Value).TakeWhile(item => item != 0).ToArray());
        if (name != KnownChip)
            return "Unknown light chip " + new string(name.Where(char.IsAsciiLetterOrDigit).ToArray()) + ".";
        var leds = Value(LedCountAt);
        if (leds is 0 or > MaxLeds)
            return "The light chip reports " + leds + " LEDs.";
        _leds = leds;
        return null;
    }

    private bool Valid(LightState wanted) =>
        wanted.Direct is 0 or 1
        && wanted.Effect is >= 0 and <= LastEffect
        && wanted.Speed is >= 0 and <= 255
        && wanted.Direction is 0 or 1
        && wanted.Colors.Length == _leds * 6
        && wanted.Colors.All(char.IsAsciiHexDigit);

    private LightState Current()
    {
        // The chip keeps red, blue, green.
        var raw = Enumerable.Range(ColorsAt, _leds * 3).Select(Value).ToArray();
        var rgb = raw.Chunk(3).SelectMany(item => new[] { item[0], item[2], item[1] }).ToArray();
        return new LightState(Value(DirectAt), Value(EffectAt), Value(SpeedAt), Value(DirectionAt), Convert.ToHexString(rgb));
    }

    private void Write(LightState wanted)
    {
        var rgb = Convert.FromHexString(wanted.Colors);
        for (var i = 0; i < rgb.Length; i += 3)
        {
            Store(ColorsAt + i, rgb[i]);
            Store(ColorsAt + i + 1, rgb[i + 2]);
            Store(ColorsAt + i + 2, rgb[i + 1]);
        }

        Store(DirectAt, (byte)wanted.Direct);
        Store(EffectAt, (byte)wanted.Effect);
        Store(SpeedAt, (byte)wanted.Speed);
        Store(DirectionAt, (byte)wanted.Direction);
        Store(ApplyAt, 1);
    }

    private byte Value(int register)
    {
        Select(register);
        return ReadByte(Get);
    }

    private void Store(int register, byte value)
    {
        Select(register);
        Check(bus.Write(Put, [value]));
    }

    private void Select(int register) => Check(bus.Write(Point, [(byte)(register >> 8), (byte)register]));

    private byte ReadByte(byte command)
    {
        var data = new byte[1];
        Check(bus.Read(command, data));
        return data[0];
    }

    private static void Check(bool ok)
    {
        if (!ok)
            throw new IOException("The light chip does not answer.");
    }
}

// Problems are part of the answer and never a failed request: that would end the round and
// keep the fans from being set.
public static class LightCalls
{
    public static string Answer(LightChip? chip, string call, byte[] arguments)
    {
        LightReply reply;
        if (chip is null)
            reply = new LightReply(null, 0, "DeviceHub does not know the light of this card.");
        else if (!call.Equals("light.set", StringComparison.OrdinalIgnoreCase))
            reply = chip.Read();
        else
        {
            LightState? wanted;
            try { wanted = JsonSerializer.Deserialize<LightState>(arguments); }
            catch (JsonException) { wanted = null; }
            reply = wanted?.Colors is null ? new LightReply(null, 0, "The light request is incomplete.") : chip.Set(wanted);
        }

        return JsonSerializer.Serialize(new { light = reply });
    }
}
