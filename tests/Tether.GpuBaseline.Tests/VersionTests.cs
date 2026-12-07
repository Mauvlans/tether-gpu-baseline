using System.Reflection;
using Tether.GpuBaseline.Core;
using Xunit;

public class VersionTests
{
    [Fact]
    public void Core_reports_product_version_not_1_0_0_0()
    {
        var v = typeof(BaselineRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];
        Assert.Equal("0.2.9", v);
    }
}
