using DeviceHub.Core;

namespace DeviceHub.Core.Tests;

public class HeadsetTests
{
    private static List<HeadsetPress> Play(params (int Ms, byte Mask)[] reports)
    {
        var buttons = new HeadsetButtons();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return reports.Select(item => buttons.Note(item.Mask, start.AddMilliseconds(item.Ms))).OfType<HeadsetPress>().ToList();
    }

    [Fact]
    public void AMutePressCountsOnceAndBouncesDoNot()
    {
        Assert.Equal([HeadsetPress.Mute], Play((0, 8), (20, 0), (60, 8), (90, 0)));
        Assert.Equal([HeadsetPress.Mute, HeadsetPress.Mute], Play((0, 8), (50, 0), (900, 8), (950, 0)));
    }

    [Fact]
    public void TheActionButtonTellsATapFromAHold()
    {
        Assert.Equal([HeadsetPress.Action], Play((0, 4), (120, 0)));
        Assert.Equal([HeadsetPress.ActionHold], Play((0, 4), (800, 4), (900, 0)));
        Assert.Equal([HeadsetPress.ActionHold], Play((0, 4), (900, 0)));
    }

    [Fact]
    public void VolumeKeysAreNotButtons() => Assert.Empty(Play((0, 1), (40, 0), (80, 2), (120, 0)));

    [Fact]
    public void TheDeviceListCanChangeWhileItIsWalkedThrough()
    {
        var list = new SnapshotList<string>();
        list.Add("a");
        list.Add("b");
        var seen = new List<string>();
        foreach (var item in list.Where(item => item.Length > 0))
        {
            seen.Add(item);
            list.Add(item + "2");
            list.Remove("b");
        }

        Assert.Equal(["a", "b"], seen);
        Assert.Equal(["a", "a2", "b2"], list);
    }
}
