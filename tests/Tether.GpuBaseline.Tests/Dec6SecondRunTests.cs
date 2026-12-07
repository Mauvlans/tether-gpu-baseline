namespace Tether.GpuBaseline.Tests;
using Tether.GpuBaseline.Core;
using Xunit;

public class Dec6SecondRunTests
{
    static Sample S(long t, string inst, string c, double v) => new(t, $@"\RemoteFX Graphics(session#{inst})\{c}", v);

    [Fact] public void StaleSessionNotSummedIntoEncodeTime()
    {
        var raw = new List<Sample>();
        for (int t = 0; t < 10; t++) {
            raw.Add(S(t, "RDP-Tcp 1", "Output Frames/Second", 0)); raw.Add(S(t, "RDP-Tcp 1", "Average Encoding Time", 66));
            raw.Add(S(t, "RDP-Tcp 2", "Output Frames/Second", 40)); raw.Add(S(t, "RDP-Tcp 2", "Average Encoding Time", 15)); }
        var st = Stats.SummariseSamples(RdpSessionInstance.SelectActive(raw, 2));
        Assert.Equal(15, st[@"\RemoteFX Graphics(session)\Average Encoding Time"].Max);
        Assert.Equal(40, st[@"\RemoteFX Graphics(session)\Output Frames/Second"].Avg);
    }

    [Fact] public void SingleUnmatchedInstanceStillKept()   // v0.2.3 regression: counters dropped when name didn't match session id
    {
        var raw = new List<Sample> { S(0, "whatever", "Output Frames/Second", 30) };
        Assert.Single(Stats.SummariseSamples(RdpSessionInstance.SelectActive(raw, 7)));
    }

    [Fact] public void LiveSessionIdentifiedByNetworkCounters()   // v0.2.4 run: both gfx instances 0 fps, only "... 1" had network counters
    {
        var raw = new List<Sample>();
        for (int t = 0; t < 5; t++) {
            raw.Add(S(t, "rdp-sxs260828660 0", "Output Frames/Second", 0)); raw.Add(S(t, "rdp-sxs260828660 0", "Average Encoding Time", 66));
            raw.Add(S(t, "rdp-sxs260828660 1", "Output Frames/Second", 0)); raw.Add(S(t, "rdp-sxs260828660 1", "Average Encoding Time", 32));
            raw.Add(new Sample(t, @"\RemoteFX Network(session#rdp-sxs260828660 1)\Current UDP RTT", 30)); }
        var st = Stats.SummariseSamples(RdpSessionInstance.SelectActive(raw, 99));
        Assert.Equal(32, st[@"\RemoteFX Graphics(session)\Average Encoding Time"].Max);
    }

    [Fact] public void StalledGpuSceneFlagged()   // Dec 7 Super run: junkshop 0.04 spm, 24 min, ~7.5 of 8 GB VRAM
    {
        var o = new Observations();
        o.Benchmarks.Blender = new() {
            ["OPTIX/junkshop"] = new() { SamplesPerMinute = 0.04 }, ["CPU/junkshop"] = new() { SamplesPerMinute = 43.84 },
            ["OPTIX/monster"] = new() { SamplesPerMinute = 391.5 }, ["CPU/monster"] = new() { SamplesPerMinute = 57.91 } };
        var f = Rules.Evaluate(o).Where(x => x.RuleId == "GPU-010").ToList();
        Assert.Single(f); Assert.Contains("junkshop", f[0].Message);
    }

    [Fact] public void GraphicsInstanceThatSentFramesBeatsNetworkMatch()   // Dec 7: encoder 20-31% busy but report said 0 fps
    {
        var raw = new List<Sample>();
        for (int t = 0; t < 5; t++) {
            raw.Add(S(t, "s 0", "Output Frames/Second", 38)); raw.Add(S(t, "s 0", "Average Encoding Time", 12));
            raw.Add(S(t, "s 1", "Output Frames/Second", 0)); raw.Add(S(t, "s 1", "Average Encoding Time", 66));
            raw.Add(new Sample(t, @"\RemoteFX Network(session#s 1)\Current UDP RTT", 10)); }
        var st = Stats.SummariseSamples(RdpSessionInstance.SelectActive(raw, 99));
        Assert.Equal(38, st[@"\RemoteFX Graphics(session)\Output Frames/Second"].Avg);
    }

    [Theory, InlineData("17592181857729", false), InlineData(" 6513", true), InlineData("[N/A]", false)]
    public void NvidiaSmiSentinelRejected(string raw, bool ok) => Assert.Equal(ok, NvidiaSmi.TryMemMiB(raw, out _));
}
