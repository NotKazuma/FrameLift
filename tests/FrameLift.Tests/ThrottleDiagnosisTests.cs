using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class ThrottleDiagnosisTests
{
    private static ThrottleSample Gpu(GpuThrottle r, int temp = 80) => new((long)r, temp, 120, 80);
    private static string? Run(ThrottleDiagnosis d, ThrottleSample s, int times, bool cpuCap = false, bool gpuCap = false)
    {
        string? last = null;
        for (int i = 0; i < times; i++) last = d.Observe(s, cpuCap, gpuCap);
        return last;
    }

    [Fact]
    public void Idle_and_app_clock_bits_are_normal_not_throttling()
    {
        var d = new ThrottleDiagnosis();
        Assert.Null(Run(d, Gpu(GpuThrottle.Idle | GpuThrottle.AppClocks), 20));
    }

    [Fact]
    public void Heat_and_power_are_told_apart_because_the_fixes_differ()
    {
        var heat = Run(new ThrottleDiagnosis(), Gpu(GpuThrottle.HwThermal | GpuThrottle.SwPowerCap), ThrottleDiagnosis.Samples);
        Assert.Contains("because of heat", heat);
        Assert.Contains("80", heat);

        var power = Run(new ThrottleDiagnosis(), Gpu(GpuThrottle.SwPowerCap), ThrottleDiagnosis.Samples);
        Assert.Contains("power limit", power);
        Assert.Contains("charger", power);

        Assert.Contains("power brake", Run(new ThrottleDiagnosis(), Gpu(GpuThrottle.HwPowerBrake), ThrottleDiagnosis.Samples));
    }

    [Fact]
    public void A_short_dip_never_triggers_and_a_good_reading_resets_the_streak()
    {
        var d = new ThrottleDiagnosis();
        Assert.Null(Run(d, Gpu(GpuThrottle.SwThermal), ThrottleDiagnosis.Samples - 1));
        Assert.Null(d.Observe(Gpu(GpuThrottle.None), false, false));
        Assert.Null(Run(d, Gpu(GpuThrottle.SwThermal), ThrottleDiagnosis.Samples - 1));
    }

    [Fact]
    public void A_power_cap_FrameLift_set_itself_is_not_blamed_on_the_laptop()
    {
        Assert.Null(Run(new ThrottleDiagnosis(), Gpu(GpuThrottle.SwPowerCap), 30, gpuCap: true));
    }

    [Fact]
    public void Cpu_below_base_clock_while_busy_is_flagged_but_not_when_FrameLift_capped_it()
    {
        var slow = new ThrottleSample(null, null, 60, 90);
        Assert.Contains("60% of its base speed", Run(new ThrottleDiagnosis(), slow, ThrottleDiagnosis.Samples));
        Assert.Null(Run(new ThrottleDiagnosis(), slow, 30, cpuCap: true));
        Assert.Null(Run(new ThrottleDiagnosis(), new ThrottleSample(null, null, 60, 10), 30)); // idle CPU clocks down on purpose
        Assert.Null(Run(new ThrottleDiagnosis(), new ThrottleSample(null, null, 121, 95), 30)); // turbo
    }

    [Fact]
    public void Nvidia_smi_output_is_parsed_and_garbage_is_ignored()
    {
        Assert.Equal((4L, 83), SystemThrottleProbe.Parse("0x0000000000000004, 83\r\n"));
        Assert.Equal((0x41L, 70), SystemThrottleProbe.Parse("0x0000000000000041, 70"));
        Assert.Equal((null, null), SystemThrottleProbe.Parse("[N/A], [N/A]"));
        Assert.Equal((null, null), SystemThrottleProbe.Parse(null));
    }
}
