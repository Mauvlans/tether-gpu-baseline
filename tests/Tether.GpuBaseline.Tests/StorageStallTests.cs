using Tether.GpuBaseline.Core;
using Xunit;

public class StorageStallTests
{
    static StorageResult Load(string f) => DiskSpdParser.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", f)));

    [Fact]
    public void Real_max_random4k_parses_tail_and_warns()
    {
        var r = Load("real-max-diskspd-random4k-stall.xml");
        Assert.Equal(1795.71, r.P9999LatencyMs);
        Assert.Equal(5900.84, r.MaxLatencyMs);
        var o = new Observations(); o.Benchmarks.Storage = new();
        o.Benchmarks.Storage["Random 4K 70/30 R/W"] = r;
        o.Benchmarks.Storage["Sequential 1M read"] = Load("real-max-diskspd-seq1m.xml");
        var f = Rules.Evaluate(o).Where(x => x.RuleId == "STO-001").ToList();
        Assert.Contains(f, x => x.Status == Status.WARN && x.Message.StartsWith("Random 4K"));
        Assert.Contains(f, x => x.Status == Status.PASS && x.Message.StartsWith("Sequential"));
    }
}
