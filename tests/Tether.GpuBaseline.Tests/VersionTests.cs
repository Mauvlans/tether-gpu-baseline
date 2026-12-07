using System.Reflection;
using Tether.GpuBaseline.Core;
using Xunit;

public class VersionTests
{
    [Fact]
    public void Core_reports_product_version_not_1_0_0_0()
    {
        var v = typeof(BaselineRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];
        Assert.Equal("0.2.10", v);
    }
}

public class RegionTests
{
    [Fact]
    public void Region_is_compared_and_round_trips_in_json()
    {
        var a = new BaselineResult(); a.Inventory.AzureRegion = "westus3";
        var b = new BaselineResult(); b.Inventory.AzureRegion = "westeurope";
        Assert.Contains(Comparer.ConfigChanges(a, b), c => c.Contains("Azure region") && c.Contains("westus3") && c.Contains("westeurope"));
        var json = System.Text.Json.JsonSerializer.Serialize(a, ResultJson.Options);
        Assert.Contains("\"azureRegion\": \"westus3\"", json);
    }
}
