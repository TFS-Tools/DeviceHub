namespace DeviceHub.Core;

public sealed class PeakEqualizer
{
    private readonly Biquad[] _left;
    private readonly Biquad[] _right;
    private float _preamp = 1;

    public PeakEqualizer()
    {
        _left = new Biquad[EqualizerPresets.Frequencies.Length];
        _right = new Biquad[EqualizerPresets.Frequencies.Length];
        for (var i = 0; i < _left.Length; i++)
        {
            _left[i] = new Biquad();
            _right[i] = new Biquad();
        }
    }

    public void Configure(int sampleRate, IReadOnlyList<int> bands)
    {
        var rate = Math.Clamp(sampleRate, 2000, 384000);
        var peak = 0;
        for (var i = 0; i < _left.Length; i++)
        {
            var gain = i < bands.Count ? Math.Clamp(bands[i], -12, 12) : 0;
            peak = Math.Max(peak, gain);
            _left[i].Peaking(rate, EqualizerPresets.Frequencies[i], gain, 1.41);
            _right[i].Peaking(rate, EqualizerPresets.Frequencies[i], gain, 1.41);
        }

        _preamp = peak > 0 ? (float)Math.Pow(10, -peak / 20.0) : 1;
    }

    public (float Left, float Right) Process(float left, float right)
    {
        left *= _preamp;
        right *= _preamp;
        for (var i = 0; i < _left.Length; i++)
        {
            left = _left[i].Process(left);
            right = _right[i].Process(right);
        }

        return (left, right);
    }

    private sealed class Biquad
    {
        private float _b0 = 1, _b1, _b2, _a1, _a2, _z1, _z2;

        public void Peaking(int rate, int hz, int gainDb, double q)
        {
            _z1 = _z2 = 0;
            if (gainDb == 0)
            {
                _b0 = 1;
                _b1 = _b2 = _a1 = _a2 = 0;
                return;
            }

            var a = Math.Pow(10, gainDb / 40.0);
            var w0 = 2 * Math.PI * hz / rate;
            var alpha = Math.Sin(w0) / (2 * q);
            var cos = Math.Cos(w0);
            var b0 = 1 + alpha * a;
            var b1 = -2 * cos;
            var b2 = 1 - alpha * a;
            var a0 = 1 + alpha / a;
            var a1 = -2 * cos;
            var a2 = 1 - alpha / a;
            _b0 = (float)(b0 / a0);
            _b1 = (float)(b1 / a0);
            _b2 = (float)(b2 / a0);
            _a1 = (float)(a1 / a0);
            _a2 = (float)(a2 / a0);
        }

        public float Process(float sample)
        {
            var y = _b0 * sample + _z1;
            _z1 = _b1 * sample - _a1 * y + _z2;
            _z2 = _b2 * sample - _a2 * y;
            return y;
        }
    }
}
