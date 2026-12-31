// RECORDING DURATION LIMIT: THE RULES
//
// The boundaries of the live-recording cap (20 minutes, 1 hour, 2 hours or Off), without a clock:
// when the guard trips, that it trips once, what an unusable stored value becomes and
// which rows the picker shows. Uses only RecordingDurationLimit.cs, which has no
// dependencies, so this pair of files also compiles outside the WPF app.

using HyperWhisper.Services;

namespace HyperWhisper.SmokeTests;

internal static class RecordingDurationLimitChecks
{
    public static void RunAll(Action<string, Action> run)
    {
        run("recording limit: the default is 20 minutes, and the choices are 20 minutes, 1 hour, 2 hours and Off", () =>
        {
            Equal(1200, RecordingDurationLimit.DefaultSeconds, "default");
            Equal(7200, RecordingDurationLimit.CeilingSeconds, "ceiling");
            Assert(RecordingDurationLimit.Presets.SequenceEqual([1200, 3600, 7200, 0]),
                $"the presets are [{string.Join(", ", RecordingDurationLimit.Presets)}], not 20 minutes, 1 hour, 2 hours and Off");

            // Unusable is the DEFAULT, too long is the CEILING: one constant used to be both.
            foreach (var (stored, expected) in new[]
            {
                (int.MinValue, 1200), (-1, 1200), (0, 0),
                (1, 1), (600, 600), (1199, 1199), (1200, 1200), (1201, 1201),
                (3600, 3600), (3601, 3601), (7199, 7199), (7200, 7200), (7201, 7200), (int.MaxValue, 7200),
            })
            {
                Equal(expected, RecordingDurationLimit.Clamp(stored), $"Clamp({stored})");
                Equal(expected, new RecordingDurationGuard(stored).LimitSeconds, $"a guard built from {stored}");
            }
        });

        run("recording limit: the guard trips at the limit, not before, and only once", () =>
        {
            foreach (var limit in new[] { 600, 1200, 3600, 7200 })
            {
                var guard = new RecordingDurationGuard(limit);
                var at = TimeSpan.FromSeconds(limit);
                var tick = TimeSpan.FromMilliseconds(100);
                Assert(!guard.TryTrip(TimeSpan.Zero, guard), $"{limit}s: tripped at the start");
                Assert(!guard.TryTrip(at - tick, guard), $"{limit}s: tripped 0.1 s early");
                Assert(guard.TryTrip(at, guard), $"{limit}s: did not trip exactly at the limit");
                Assert(!guard.TryTrip(at + tick, guard), $"{limit}s: tripped a second time");

                var late = new RecordingDurationGuard(limit);
                Assert(late.TryTrip(at + tick, late),
                    $"{limit}s: a tick that lands just past the limit did not trip");
            }

            // A 1-hour recording runs straight through the 20-minute mark.
            var hour = new RecordingDurationGuard(3600);
            Assert(!hour.TryTrip(TimeSpan.FromMinutes(20), hour) && !hour.TryTrip(new TimeSpan(0, 20, 0).Add(TimeSpan.FromMilliseconds(100)), hour),
                "a 1-hour recording stopped at 20 minutes");
        });

        run("recording limit: only a recording under one second is a slip", () =>
        {
            Assert(RecordingDurationLimit.IsTooShort(TimeSpan.Zero), "an empty recording was kept");
            Assert(RecordingDurationLimit.IsTooShort(TimeSpan.FromMilliseconds(999)), "0.999 s was kept");
            Assert(!RecordingDurationLimit.IsTooShort(TimeSpan.FromSeconds(1)), "1 s was dropped");
        });

        run("recording limit: Off never stops a recording", () =>
        {
            var off = new RecordingDurationGuard(RecordingDurationLimit.Off);
            Assert(!off.TryTrip(TimeSpan.Zero, off), "Off tripped at the start");
            Assert(!off.TryTrip(TimeSpan.FromHours(12), off), "Off stopped a 12-hour recording");
        });

        run("recording limit: a finished recording's guard never stops the next one", () =>
        {
            var old = new RecordingDurationGuard(600);
            var next = new RecordingDurationGuard(3600);
            var pastOld = TimeSpan.FromSeconds(601);

            Assert(!old.TryTrip(pastOld, null), "a late tick tripped after its recording stopped");
            Assert(!old.TryTrip(pastOld, next), "the old 600 s cap stopped the next recording");
            // Same cap, different recording: identity decides, not the number.
            Assert(!old.TryTrip(pastOld, new RecordingDurationGuard(600)), "an equal cap passed for the same recording");
            Assert(!next.TryTrip(pastOld, next), "the next recording stopped at the old cap");
            Assert(next.TryTrip(TimeSpan.FromSeconds(3600), next), "the next recording lost its own cap");
        });

        run("recording limit: the picker lists the presets, and a restored cap in front", () =>
        {
            Assert(RecordingDurationLimit.OptionsFor(1200).SequenceEqual([1200, 3600, 7200, 0]), "20 minutes added a row");
            Assert(RecordingDurationLimit.OptionsFor(3600).SequenceEqual([1200, 3600, 7200, 0]), "1 hour added a row");
            Assert(RecordingDurationLimit.OptionsFor(600).SequenceEqual([600, 1200, 3600, 7200, 0]), "a 600 s cap has no row, so the picker is blank");

            Equal(20, RecordingDurationLimit.WholeMinutes(1200), "minutes of 1200 s");
            Equal(60, RecordingDurationLimit.WholeMinutes(3600), "minutes of 3600 s");
            Equal(10, RecordingDurationLimit.WholeMinutes(600), "minutes of 600 s");
            Equal(1, RecordingDurationLimit.WholeMinutes(30), "minutes of 30 s");
        });
    }

    private static void Equal(int expected, int actual, string what) =>
        Assert(expected == actual, $"{what}: expected {expected}, got {actual}");

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
