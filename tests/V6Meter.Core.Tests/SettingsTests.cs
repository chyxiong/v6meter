using System.Text.Json;
using V6Meter.Core.Config;

namespace V6Meter.Core.Tests;

public class SettingsTests
{
    [Fact]
    public void ExistingConfigKeepsProtocolLayoutAndDisablesOptInFeatures()
    {
        var config = AppConfig.Parse("""{ "monthly_v4_quota_gb": 120 }""");
        Assert.Equal(WidgetLayout.Protocols, config.WidgetLayout);
        Assert.True(config.GameMode);
        Assert.False(config.PortableMode);
        Assert.Equal(0, config.HotspotBudgetMb);
    }

    [Theory]
    [InlineData("protocols", WidgetLayout.Protocols)]
    [InlineData("transfer", WidgetLayout.Transfer)]
    [InlineData("total", WidgetLayout.Total)]
    public void SavesCommonOptionsAndPreservesAdvancedFields(string name, WidgetLayout layout)
    {
        const string initial = """
            {
              "exempt_v4_cidrs": ["192.0.2.0/24"],
              "nat64_prefixes": ["2001:db8::/96"],
              "future": {"name": "保留", "enabled": true},
            }
            """;
        WithFile(initial, path =>
        {
            var original = AppConfig.Parse(initial);
            var edited = original with { WidgetLayout = layout, GameMode = false, PortableMode = true, HotspotBudgetMb = 1024 };
            edited.SaveSettings(path, original);
            string saved = File.ReadAllText(path);
            Assert.Contains($@"""widget_layout"": ""{name}""", saved);
            var config = AppConfig.Parse(saved);
            Assert.Equal(layout, config.WidgetLayout);
            Assert.False(config.GameMode);
            Assert.True(config.PortableMode);
            Assert.Equal(1024, config.HotspotBudgetMb);
            Assert.Equal(original.ExemptV4Cidrs, config.ExemptV4Cidrs);
            Assert.Equal(original.Nat64Prefixes, config.Nat64Prefixes);
            Assert.Equal("保留", config.Extra!["future"].GetProperty("name").GetString());
            Assert.True(config.Extra["future"].GetProperty("enabled").GetBoolean());
        });
    }

    [Theory]
    [InlineData("""{"widget_layout": 2}""")]
    [InlineData("""{"widget_layout": "other"}""")]
    [InlineData("""{"hotspot_budget_mb": -1}""")]
    [InlineData("""{"hotspot_budget_mb": 0.1}""")]
    [InlineData("""{"alert_sustain_seconds": 0}""")]
    [InlineData("""{"alert_cooldown_minutes": -1}""")]
    [InlineData("""{"alert_threshold_mb_per_sec": 1e400}""")]
    [InlineData("""{"monthly_v4_quota_gb": 8589934592}""")]
    public void RejectsUnusableValues(string input) =>
        Assert.Throws<JsonException>(() => AppConfig.Parse(input));

    [Fact]
    public void ZeroThresholdAndQuotaStillMeanDisabled()
    {
        var config = AppConfig.Parse("""{"alert_threshold_mb_per_sec":0,"monthly_v4_quota_gb":0}""");
        Assert.Equal(0, config.AlertThresholdMbPerSec);
        Assert.Equal(0, config.MonthlyV4QuotaGb);
    }

    [Fact]
    public void DialogCannotOverwriteAnExternalEditOrAnInvalidFile()
    {
        const string change = """{"another_option":123}""";
        var original = new AppConfig();
        var updated = original with { PortableMode = true };
        WithFile(change, path =>
        {
            Assert.Throws<IOException>(() => updated.SaveSettings(path, original));
            Assert.Equal(change, File.ReadAllText(path));
            File.WriteAllText(path, "{");
            Assert.Throws<JsonException>(() => updated.SaveSettings(path, original));
            Assert.Equal("{", File.ReadAllText(path));
        });
    }

    [Fact]
    public void SavingUnchangedSettingsDoesNotReformatTheFile()
    {
        const string initial = "{/* campus */ \"game_mode\":false }";
        WithFile(initial, path =>
        {
            var original = AppConfig.Parse(initial);
            (original with { }).SaveSettings(path, original);
            Assert.Equal(initial, File.ReadAllText(path));
        });
    }

    [Fact]
    public void InvalidEditCannotReplaceAValidFile()
    {
        WithFile("{}", path =>
        {
            var original = new AppConfig();
            var updated = original with { HotspotBudgetMb = -1 };
            Assert.Throws<JsonException>(() => updated.SaveSettings(path, original));
            Assert.Equal("{}", File.ReadAllText(path));
        });
    }

    private static void WithFile(string initial, Action<string> check)
    {
        string path = Path.Combine(Path.GetTempPath(), $"v6meter-config-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, initial);
            check(path);
        }
        finally { File.Delete(path); }
    }
}
