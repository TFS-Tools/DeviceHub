namespace DeviceHub.Core;

public sealed class Bs2bCrossfeed
{
    private double _a0Lo;
    private double _b1Lo;
    private double _a0Hi;
    private double _a1Hi;
    private double _b1Hi;
    private double _gain = 1;
    private double _loL;
    private double _loR;
    private double _hiL;
    private double _hiR;
    private double _prevL;
    private double _prevR;

    public Bs2bCrossfeed(int sampleRate) => Configure(sampleRate);

    public void Configure(int sampleRate)
    {
        var rate = Math.Clamp(sampleRate, 2000, 384000);
        const double cut = 700;
        const double feedDb = 4.5;
        var lowGainDb = feedDb * -5.0 / 6.0 - 3.0;
        var highGainDb = feedDb / 6.0 - 3.0;
        var lowGain = Math.Pow(10, lowGainDb / 20);
        var highGain = 1 - Math.Pow(10, highGainDb / 20);
        var highCut = cut * Math.Pow(2, (lowGainDb - 20 * Math.Log10(highGain)) / 12);
        var lowPole = Math.Exp(-2 * Math.PI * cut / rate);
        var highPole = Math.Exp(-2 * Math.PI * highCut / rate);
        _b1Lo = lowPole;
        _a0Lo = lowGain * (1 - lowPole);
        _b1Hi = highPole;
        _a0Hi = 1 - highGain * (1 - highPole);
        _a1Hi = -highPole;
        _gain = 1 / (1 - highGain + lowGain);
        _loL = _loR = _hiL = _hiR = _prevL = _prevR = 0;
    }

    public (float Left, float Right) Process(float left, float right)
    {
        var lowL = _a0Lo * left + _b1Lo * _loL;
        var lowR = _a0Lo * right + _b1Lo * _loR;
        var highL = _a0Hi * left + _a1Hi * _prevL + _b1Hi * _hiL;
        var highR = _a0Hi * right + _a1Hi * _prevR + _b1Hi * _hiR;
        _prevL = left;
        _prevR = right;
        _loL = lowL;
        _loR = lowR;
        _hiL = highL;
        _hiR = highR;
        return ((float)((highL + lowR) * _gain), (float)((highR + lowL) * _gain));
    }

    public (float Left, float Right) Difference(float left, float right)
    {
        var (wetL, wetR) = Process(left, right);
        return (wetL - left, wetR - right);
    }

    public static IReadOnlyList<string> ApoCommands() =>
    [
        "Copy: CL=L CR=R",
        "Channel: CL CR",
        "Filter: ON LP Fc 700 Hz",
        "Copy: L=0.8*L+0.4*CR R=0.8*R+0.4*CL",
        "Channel: all",
    ];
}
