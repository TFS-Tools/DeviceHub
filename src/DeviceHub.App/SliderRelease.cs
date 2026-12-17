using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DeviceHub.App;

// A slider that shows its value while it moves and applies it once, when the
// mouse button is released. A click beside the lever moves the lever a quarter of
// the way towards the mouse, and it can be dragged on from there.
public static class SliderRelease
{
    private const double ClickShare = 0.25;

    public static void Attach(Slider slider, Action<bool> holding, Action commit)
    {
        var tracking = false;
        var offset = 0.0;
        double? keyStart = null;

        void Finish()
        {
            if (!tracking)
                return;
            tracking = false;
            holding(false);
            commit();
        }

        void FinishKeys()
        {
            var changed = keyStart is { } start && start != slider.Value;
            keyStart = null;
            if (changed)
                commit();
        }

        // On the lever itself.
        slider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => holding(true)));
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            holding(false);
            commit();
        }));

        // Beside the lever. The lever keeps its distance to the mouse while the
        // button is down, so it does not jump again when the mouse moves.
        slider.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (tracking || slider.Template?.FindName("PART_Track", slider) is not Track track || OnLever(track, e.OriginalSource))
                return;
            var clicked = track.ValueFromPoint(e.GetPosition(track));
            if (!double.IsFinite(clicked))
                return;
            e.Handled = true;
            tracking = true;
            holding(true);
            var before = slider.Value;
            slider.Value = AfterClick(slider, clicked);
            // Some sliders skip a range (GPU fans: off or 30% and up) and go back.
            if (slider.Value == before)
                slider.Value = Snap(slider, clicked);
            offset = slider.Value - clicked;
            slider.Focus();
            if (!slider.CaptureMouse())
                Finish();
        };
        slider.PreviewMouseMove += (_, e) =>
        {
            if (!tracking || slider.Template?.FindName("PART_Track", slider) is not Track track)
                return;
            var value = track.ValueFromPoint(e.GetPosition(track));
            if (double.IsFinite(value))
                slider.Value = Snap(slider, value + offset);
        };
        slider.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (tracking)
                slider.ReleaseMouseCapture();
            Finish();
        };
        slider.LostMouseCapture += (_, _) => Finish();

        // Arrow keys: once, when the key comes up.
        slider.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
                keyStart ??= slider.Value;
        };
        slider.PreviewKeyUp += (_, _) => FinishKeys();
        slider.LostKeyboardFocus += (_, _) => FinishKeys();
    }

    private static bool OnLever(Track track, object source) =>
        track.Thumb is { } lever && source is Visual visual && (ReferenceEquals(visual, lever) || lever.IsAncestorOf(visual));

    // A quarter of the way to the clicked value, but always at least one step.
    public static double AfterClick(Slider slider, double clicked)
    {
        var value = Snap(slider, slider.Value + (clicked - slider.Value) * ClickShare);
        var step = slider.IsSnapToTickEnabled && slider.TickFrequency > 0 ? slider.TickFrequency : slider.SmallChange;
        if (Math.Abs(value - slider.Value) >= step / 2 || Math.Abs(clicked - slider.Value) < step / 2)
            return value;
        return Snap(slider, slider.Value + Math.Sign(clicked - slider.Value) * step);
    }

    public static double Snap(Slider slider, double value)
    {
        if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0)
            value = slider.Minimum + Math.Round((value - slider.Minimum) / slider.TickFrequency) * slider.TickFrequency;
        return Math.Clamp(value, slider.Minimum, slider.Maximum);
    }
}
