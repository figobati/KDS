namespace Kds.Infrastructure.Tests.Voice;

using System.Text.Json;
using Kds.Infrastructure.Voice;
using Xunit;

/// <summary>
/// <see cref="MeituanTtsOptions"/>（<c>Kds:Voice:Meituan</c> 节 + <c>KDS_VOICE_MEITUAN_SECRET</c> 环境变量；D15 密钥不进 DB/appsettings/日志）。
/// </summary>
public sealed class MeituanTtsOptionsTests
{
    [Fact]
    public void Defaults_match_debug_card_values()
    {
        var options = new MeituanTtsOptions();

        Assert.Equal("Kds:Voice:Meituan", MeituanTtsOptions.SectionName);
        Assert.Equal("KDS_VOICE_MEITUAN_SECRET", MeituanTtsOptions.SecretEnvironmentVariable);
        Assert.Equal("105309", options.DeveloperId);
        Assert.Equal("29", options.BusinessId);
        Assert.Equal("meifanyu", options.VoiceName);
        Assert.Equal("https://api-open-cater.meituan.com", options.BaseUrl);
        Assert.Equal(10, options.TimeoutSeconds);
        Assert.Null(options.Secret);
    }

    [Fact]
    public void FromConfiguration_null_keeps_defaults_and_reads_secret_from_environment_reader()
    {
        string? requestedName = null;
        var options = MeituanTtsOptions.FromConfiguration(null, name =>
        {
            requestedName = name;
            return "  env-secret  ";
        });

        Assert.Equal("KDS_VOICE_MEITUAN_SECRET", requestedName);
        Assert.Equal("env-secret", options.Secret);
        Assert.Equal("105309", options.DeveloperId);
        Assert.Equal("29", options.BusinessId);
        Assert.Equal("meifanyu", options.VoiceName);
        Assert.Equal("https://api-open-cater.meituan.com", options.BaseUrl);
        Assert.Equal(10, options.TimeoutSeconds);
    }

    [Fact]
    public void FromConfiguration_reads_section_values_and_blank_secret_becomes_null()
    {
        var configuration = new DictionaryConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Voice:Meituan:DeveloperId"] = "100107",
            ["Kds:Voice:Meituan:BusinessId"] = "31",
            ["Kds:Voice:Meituan:VoiceName"] = "vivian",
            ["Kds:Voice:Meituan:BaseUrl"] = "https://api-open-cater.meituan.com",
            ["Kds:Voice:Meituan:TimeoutSeconds"] = "7",
        });

        var options = MeituanTtsOptions.FromConfiguration(configuration, _ => "   ");

        Assert.Equal("100107", options.DeveloperId);
        Assert.Equal("31", options.BusinessId);
        Assert.Equal("vivian", options.VoiceName);
        Assert.Equal("https://api-open-cater.meituan.com", options.BaseUrl);
        Assert.Equal(7, options.TimeoutSeconds);
        Assert.Null(options.Secret);
    }

    [Fact]
    public void FromConfiguration_blank_or_invalid_values_fall_back_to_defaults()
    {
        var configuration = new DictionaryConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Voice:Meituan:DeveloperId"] = "   ",
            ["Kds:Voice:Meituan:BusinessId"] = "",
            ["Kds:Voice:Meituan:VoiceName"] = null,
            ["Kds:Voice:Meituan:BaseUrl"] = " ",
            ["Kds:Voice:Meituan:TimeoutSeconds"] = "abc",
        });

        var options = MeituanTtsOptions.FromConfiguration(configuration, _ => null);

        Assert.Equal("105309", options.DeveloperId);
        Assert.Equal("29", options.BusinessId);
        Assert.Equal("meifanyu", options.VoiceName);
        Assert.Equal("https://api-open-cater.meituan.com", options.BaseUrl);
        Assert.Equal(10, options.TimeoutSeconds);
        Assert.Null(options.Secret);
    }

    [Fact]
    public void FromConfiguration_does_not_read_secret_from_configuration_section()
    {
        var configuration = new DictionaryConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Voice:Meituan:Secret"] = "should-not-be-used",
            ["Kds:Voice:Meituan:DeveloperId"] = "105309",
        });

        var options = MeituanTtsOptions.FromConfiguration(configuration, _ => null);

        Assert.Null(options.Secret); // D15：密钥只走环境变量，不进 appsettings/DB
    }

    [Fact]
    public void Api_appsettings_has_Meituan_section_with_defaults_and_no_secret()
    {
        var path = FindRepoFile(Path.Combine("src", "Kds.Api", "appsettings.json"));
        var raw = File.ReadAllText(path);
        using var document = JsonDocument.Parse(raw);
        var meituan = document.RootElement
            .GetProperty("Kds")
            .GetProperty("Voice")
            .GetProperty("Meituan");

        Assert.Equal("105309", meituan.GetProperty("DeveloperId").GetString());
        Assert.Equal("29", meituan.GetProperty("BusinessId").GetString());
        Assert.Equal("meifanyu", meituan.GetProperty("VoiceName").GetString());
        Assert.Equal("https://api-open-cater.meituan.com", meituan.GetProperty("BaseUrl").GetString());
        Assert.Equal(10, meituan.GetProperty("TimeoutSeconds").GetInt32());
        Assert.False(meituan.TryGetProperty("Secret", out _));
        Assert.DoesNotContain("\"Secret\"", raw, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("未找到仓库文件：" + relativePath);
    }
}
