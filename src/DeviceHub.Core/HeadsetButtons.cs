namespace DeviceHub.Core;

public enum HeadsetPress
{
    Mute,
    Action,
    ActionHold,
}

// Turns the button states a headset reports as media keys into presses.
public sealed class HeadsetButtons
{
    private const byte MuteBit = 0x08;
    private const byte ActionBit = 0x04;
    private static readonly TimeSpan Bounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(700);

    private readonly object _gate = new();
    private byte _mask;
    private bool _holdSent;
    private DateTime _actionDown;
    private DateTime _lastMute;
    private DateTime _lastAction;

    public HeadsetPress? Note(byte mask, DateTime now)
    {
        lock (_gate)
        {
            var before = _mask;
            _mask = mask;
            if ((mask & ActionBit) != 0 && (before & ActionBit) == 0)
            {
                _actionDown = now;
                _holdSent = false;
            }

            if ((mask & MuteBit) != 0 && (before & MuteBit) == 0 && now - _lastMute > Bounce)
            {
                _lastMute = now;
                return HeadsetPress.Mute;
            }

            // A headset may stay silent until the button is released.
            if (((mask | before) & ActionBit) == 0 || _holdSent)
                return null;
            var held = now - _actionDown >= Hold;
            var released = (mask & ActionBit) == 0;
            if (!held && (!released || now - _lastAction <= Bounce))
                return null;
            _holdSent = held;
            _lastAction = now;
            return held ? HeadsetPress.ActionHold : HeadsetPress.Action;
        }
    }
}
