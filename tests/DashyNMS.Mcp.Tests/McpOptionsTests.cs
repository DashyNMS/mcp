namespace DashyNMS.Mcp.Tests;

public sealed class McpOptionsTests
{
    private const string Fingerprint = "AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89";

    private static McpOptions? Load(Dictionary<string, string?> values, out IReadOnlyList<string> errors)
        => McpOptions.TryLoad(key => values.GetValueOrDefault(key), out errors);

    private static Dictionary<string, string?> Minimal() => new()
    {
        [McpOptions.LibreNmsUrl] = "librenms.example.com",
        [McpOptions.LibreNmsToken] = "secret-token",
    };

    [Theory]
    [InlineData("TEMPERATURE")]
    [InlineData("FAN_SPEED")]
    public void Equal_warning_bounds_are_valid_as_in_Core(string category)
    {
        var values = new Dictionary<string, string?>
        {
            [McpOptions.LibreNmsUrl] = "https://librenms.example.net",
            [McpOptions.LibreNmsToken] = "synthetic-token",
            [$"MCP_{category}_LOW_WARNING"] = "1000",
            [$"MCP_{category}_HIGH_WARNING"] = "1000",
            [$"MCP_{category}_HIGH_CRITICAL"] = "2000",
        };
        Assert.NotNull(Load(values, out var errors));
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("MCP_TEMPERATURE_HIGH_WARNING", "NaN")]
    [InlineData("MCP_TEMPERATURE_HIGH_CRITICAL", "30")]
    [InlineData("MCP_DBM_IGNORE_AT_OR_BELOW", "0")]
    [InlineData("MCP_OVERRIDE_SENSOR_LIMITS", "sometimes")]
    public void Invalid_sensor_settings_are_refused(string key, string value)
    {
        var values = new Dictionary<string, string?>
        {
            [McpOptions.LibreNmsUrl] = "https://librenms.example.net",
            [McpOptions.LibreNmsToken] = "synthetic-token",
            [key] = value,
        };
        Assert.Null(Load(values, out var errors));
        Assert.NotEmpty(errors);
    }

    [Theory]
    [InlineData(null, null, false, null)]
    [InlineData("off", null, false, null)]
    [InlineData("ACK", "write-token", true, null)]
    [InlineData("ack", null, false, "LIBRENMS_WRITE_TOKEN is not set")]
    [InlineData("ack", "secret-token", false, "the same as LIBRENMS_TOKEN")]
    [InlineData("true", "write-token", false, "MCP_ENABLE_WRITES should be off or ack")]
    public void Nothing_can_be_changed_without_the_setting_and_a_token_of_its_own(string? writes, string? token, bool on, string? problem)
    {
        var options = Load(new(Minimal()) { [McpOptions.EnableWritesKey] = writes, [McpOptions.LibreNmsWriteToken] = token }, out var errors);

        Assert.Equal(problem is null, options is not null);
        Assert.Equal(on, options?.WriteConnection is not null);
        Assert.Equal(on, options?.Tools.IsOn("acknowledge_alert") == true);
        if (problem is not null)
        {
            Assert.Contains(problem, Assert.Single(errors), StringComparison.Ordinal);
        }
        else if (on)
        {
            Assert.Equal("write-token", options!.WriteConnection!.ApiToken);
            Assert.Contains("write-token", options.Secrets);
        }
    }

    [Theory]
    [InlineData(null, null, "isn't used")]
    [InlineData("ack", "acknowledge_alert", "nothing can be acknowledged")]
    public void Write_settings_that_do_nothing_are_warned_about(string? writes, string? deny, string warning)
    {
        var options = Load(new(Minimal()) { [McpOptions.EnableWritesKey] = writes, [McpOptions.LibreNmsWriteToken] = "write-token", [McpOptions.ToolsDeny] = deny }, out _);

        Assert.Null(options!.WriteConnection);
        Assert.Contains(options.Warnings, w => w.Contains(warning, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, null, 24)]
    [InlineData("true", "1", 1)]
    [InlineData("on", "168", 168)]
    [InlineData("off", null, null)]
    [InlineData("off", "12", null)]
    public void Last_known_good_answers_are_on_for_a_day_unless_told_otherwise(string? on, string? hours, int? expected)
    {
        var options = Load(new(Minimal()) { [McpOptions.LastKnownGoodKey] = on, [McpOptions.LastKnownGoodHoursKey] = hours }, out var errors);

        Assert.Empty(errors);
        Assert.Equal(expected, options!.LastKnownGood?.TotalHours);
        Assert.Null(options.LastKnownGoodDirectory);
    }

    [Theory]
    [InlineData(McpOptions.LastKnownGoodKey, "sometimes")]
    [InlineData(McpOptions.LastKnownGoodHoursKey, "0")]
    [InlineData(McpOptions.LastKnownGoodHoursKey, "169")]
    [InlineData(McpOptions.LastKnownGoodDirectoryKey, "answers")]
    public void Bad_last_known_good_settings_are_refused(string key, string value)
    {
        Assert.Null(Load(new(Minimal()) { [key] = value }, out var errors));
        Assert.StartsWith(key, Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public void Answers_belong_to_an_account_and_the_settings_that_shape_them()
    {
        string Identity(string key, string value) => Load(new(Minimal()) { [key] = value }, out _)!.AnswerIdentity;
        var usual = Load(Minimal(), out _)!.AnswerIdentity;

        Assert.Equal(usual, Load(Minimal(), out _)!.AnswerIdentity);
        foreach (var (key, value) in new[]
        {
            (McpOptions.LibreNmsUrl, "other.example.com"),
            (McpOptions.LibreNmsToken, "another-token"),
            (McpOptions.LibreNmsTimestampsUtc, "false"),
            (McpOptions.MaxResultBytesKey, "2048"),
            ("MCP_TEMPERATURE_HIGH_WARNING", "51"),
            ("MCP_OVERRIDE_SENSOR_LIMITS", "true"),
        })
        {
            Assert.NotEqual(usual, Identity(key, value));
        }
    }

    [Theory]
    [InlineData(null, 8)]
    [InlineData("1", 1)]
    [InlineData("256", 256)]
    public void Concurrent_requests_are_capped(string? value, int expected)
    {
        var options = Load(new(Minimal()) { [McpOptions.MaxConcurrentRequestsKey] = value }, out var errors);

        Assert.Empty(errors);
        Assert.Equal(expected, options!.MaxConcurrentRequests);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("257")]
    [InlineData("-1")]
    [InlineData("lots")]
    public void A_cap_that_is_not_one_is_refused(string value)
    {
        Assert.Null(Load(new(Minimal()) { [McpOptions.MaxConcurrentRequestsKey] = value }, out var errors));
        Assert.Contains("is not a whole number from 1 to 256", Assert.Single(errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("0", null)]
    [InlineData("60", 60)]
    public void Tool_calls_are_unlimited_until_a_rate_is_set(string? value, int? expected)
    {
        var options = Load(new(Minimal()) { [McpOptions.RateLimitPerMinuteKey] = value }, out var errors);

        Assert.Empty(errors);
        Assert.Equal(expected, options!.RateLimitPerMinute);
    }

    [Fact]
    public void A_rate_that_is_not_one_is_refused()
    {
        Assert.Null(Load(new(Minimal()) { [McpOptions.RateLimitPerMinuteKey] = "10001" }, out var errors));
        Assert.Contains("is not a whole number from 0 to 10000", Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public void Help_alone_needs_neither_address_nor_token_and_half_of_them_is_still_a_mistake()
    {
        var options = Load(new() { [McpOptions.ToolsAllow] = "dashynms_help", [McpOptions.LastKnownGoodKey] = "true" }, out var errors);

        Assert.Empty(errors);
        Assert.False(options!.HasConnection);
        Assert.Null(options.LastKnownGood);
        Assert.Empty(options.Secrets);
        Assert.Empty(options.Warnings);

        Assert.Null(Load(new() { [McpOptions.ToolsAllow] = "dashynms_help", [McpOptions.LibreNmsUrl] = "https://librenms.example.net" }, out errors));
        Assert.Contains("LIBRENMS_TOKEN is not set", Assert.Single(errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    public void Guides_are_refreshed_only_when_asked(string? value, bool expected)
    {
        var options = Load(new(Minimal()) { [McpOptions.HelpRefreshKey] = value }, out var errors);

        Assert.Empty(errors);
        Assert.Equal(expected, options!.HelpRefresh);
    }

    [Fact]
    public void Minimal_settings_use_defaults()
    {
        var options = Load(Minimal(), out var errors);

        Assert.Empty(errors);
        Assert.NotNull(options);
        Assert.Equal(new Uri("https://librenms.example.com/"), options.Connection.WebRoot);
        Assert.Equal("secret-token", options.Connection.ApiToken);
        Assert.Equal(McpOptions.DefaultTimeoutSeconds, options.Connection.TimeoutSeconds);
        Assert.Equal(McpOptions.DefaultMaxResultBytes, options.MaxResultBytes);
        Assert.Null(options.Connection.BackupWebRoot);
        Assert.Empty(options.Connection.TrustedCertificates);
    }

    [Fact]
    public void Pinning_is_always_on_so_rejections_carry_a_fingerprint()
    {
        var options = Load(Minimal(), out _);

        Assert.True(options!.Connection.AllowUntrustedCertificate);
    }

    [Fact]
    public void Api_url_is_accepted_as_the_site_root()
    {
        var values = Minimal();
        values[McpOptions.LibreNmsUrl] = "https://nms.example.com/librenms/api/v0";

        var options = Load(values, out _);

        Assert.Equal(new Uri("https://nms.example.com/librenms/"), options!.Connection.WebRoot);
    }

    [Fact]
    public void Optional_settings_are_read()
    {
        var values = Minimal();
        values[McpOptions.LibreNmsBackupUrl] = "https://192.0.2.20";
        values[McpOptions.LibreNmsTrustedCerts] = $" {Fingerprint} , {Fingerprint.Replace(":", "", StringComparison.Ordinal).ToLowerInvariant()}";
        values[McpOptions.LibreNmsTimeout] = "45";
        values[McpOptions.MaxResultBytesKey] = "32768";

        var options = Load(values, out var errors);

        Assert.Empty(errors);
        Assert.Equal(new Uri("https://192.0.2.20/"), options!.Connection.BackupWebRoot);
        Assert.Equal(2, options.Connection.TrustedCertificates.Count);
        Assert.Equal(45, options.Connection.TimeoutSeconds);
        Assert.Equal(32768, options.MaxResultBytes);
    }

    [Fact]
    public void Blank_values_count_as_unset()
    {
        var values = Minimal();
        values[McpOptions.LibreNmsBackupUrl] = "  ";
        values[McpOptions.LibreNmsTimeout] = "";

        var options = Load(values, out var errors);

        Assert.Empty(errors);
        Assert.Null(options!.Connection.BackupWebRoot);
    }

    [Fact]
    public void Every_problem_is_reported_at_once()
    {
        var values = new Dictionary<string, string?>
        {
            [McpOptions.LibreNmsTrustedCerts] = "not-a-fingerprint",
            [McpOptions.LibreNmsTimeout] = "soon",
            [McpOptions.MaxResultBytesKey] = "10",
        };

        var options = Load(values, out var errors);

        Assert.Null(options);
        Assert.Equal(5, errors.Count);
        Assert.Contains(errors, e => e.StartsWith(McpOptions.LibreNmsUrl, StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith(McpOptions.LibreNmsToken, StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith(McpOptions.LibreNmsTrustedCerts, StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith(McpOptions.LibreNmsTimeout, StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith(McpOptions.MaxResultBytesKey, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, DashyNMS.Agent.ConfigText.Full)]
    [InlineData("full", DashyNMS.Agent.ConfigText.Full)]
    [InlineData("Summary", DashyNMS.Agent.ConfigText.Summary)]
    [InlineData("off", DashyNMS.Agent.ConfigText.Off)]
    public void Config_text_setting(string? value, DashyNMS.Agent.ConfigText expected)
    {
        var values = Minimal();
        values[McpOptions.ConfigTextKey] = value;

        Assert.Equal(expected, Load(values, out _)!.ConfigText);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Graylog_match_any_address_setting(string? value, bool expected)
    {
        var values = Minimal();
        values[McpOptions.GraylogMatchAnyAddressKey] = value;

        Assert.Equal(expected, Load(values, out _)!.GraylogMatchAnyAddress);
    }

    [Fact]
    public void Unreadable_match_any_address_setting_is_an_error()
    {
        var values = Minimal();
        values[McpOptions.GraylogMatchAnyAddressKey] = "sometimes";

        Assert.Null(Load(values, out var errors));
        Assert.StartsWith(McpOptions.GraylogMatchAnyAddressKey, Assert.Single(errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("example.net", "example.net")]
    [InlineData(" corp.example.net ", "corp.example.net")]
    [InlineData("lan", "lan")]
    [InlineData("site-1.example.net", "site-1.example.net")]
    [InlineData("_internal.example.net", "_internal.example.net")]
    [InlineData(".example.net", "example.net")]
    [InlineData("example.net.", "example.net")]
    [InlineData(" .corp.example.net. ", "corp.example.net")]
    public void Discovery_domain_setting(string? value, string? expected)
    {
        var values = Minimal();
        values[McpOptions.UnimusMyDomainKey] = value;

        var options = Load(values, out var errors);

        Assert.Empty(errors);
        Assert.Equal(expected, options!.UnimusMyDomain);
    }

    [Fact]
    public void Discovery_domain_is_accepted_without_Unimus_so_a_host_can_always_pass_it()
    {
        var values = Minimal();
        values[McpOptions.UnimusMyDomainKey] = "example.net";

        var options = Load(values, out var errors);

        Assert.Empty(errors);
        Assert.Null(options!.Unimus);
        Assert.Equal("example.net", options.UnimusMyDomain);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("example.org..")]
    [InlineData("example..org")]
    [InlineData("-example.org")]
    [InlineData("example-.org")]
    [InlineData("example org")]
    [InlineData("https://example.org")]
    [InlineData("example.org/path")]
    [InlineData("exämple.org")]
    [InlineData("synthetic-secret-token=abc")]
    public void Malformed_discovery_domain_is_a_fixed_problem_that_doesnt_echo_the_value(string value)
    {
        var values = Minimal();
        values[McpOptions.UnimusMyDomainKey] = value;

        Assert.Null(Load(values, out var errors));
        var error = Assert.Single(errors);
        Assert.StartsWith(McpOptions.UnimusMyDomainKey + " ", error, StringComparison.Ordinal);
        Assert.DoesNotContain(value.Trim(), error, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Overlong_discovery_domains_and_labels_are_refused()
    {
        Assert.True(McpOptions.IsDiscoveryDomain(new string('a', 63) + ".example.net"));
        Assert.False(McpOptions.IsDiscoveryDomain(new string('a', 64) + ".example.net"));
        var longest = string.Join('.', Enumerable.Repeat(new string('a', 63), 3)) + "." + new string('b', 61);
        Assert.Equal(253, longest.Length);
        Assert.True(McpOptions.IsDiscoveryDomain(longest));
        Assert.False(McpOptions.IsDiscoveryDomain(longest + "b"));
    }

    [Fact]
    public void Unknown_config_text_setting_is_an_error()
    {
        var values = Minimal();
        values[McpOptions.ConfigTextKey] = "some";

        Assert.Null(Load(values, out var errors));
        Assert.StartsWith(McpOptions.ConfigTextKey, Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public void Plain_http_services_are_warned_about_but_still_work()
    {
        var values = Minimal();
        values[McpOptions.LibreNmsUrl] = "http://librenms.example.com";
        values[McpOptions.UnimusUrl] = "http://unimus.example.com";
        values[McpOptions.UnimusToken] = "unimus-token";

        var options = Load(values, out var errors);

        Assert.Empty(errors);
        Assert.Equal(2, options!.Warnings.Count);
        Assert.StartsWith(McpOptions.LibreNmsUrl + " uses http://", options.Warnings[0], StringComparison.Ordinal);
        Assert.StartsWith(McpOptions.UnimusUrl + " uses http://", options.Warnings[1], StringComparison.Ordinal);
        Assert.DoesNotContain(options.Warnings, w => w.Contains("unimus-token", StringComparison.Ordinal));
    }

    [Fact]
    public void Https_everywhere_gives_no_warnings()
        => Assert.Empty(Load(Minimal(), out _)!.Warnings);

    [Fact]
    public void Bad_url_scheme_is_rejected()
    {
        var values = Minimal();
        values[McpOptions.LibreNmsUrl] = "ftp://librenms.example.com";

        Assert.Null(Load(values, out var errors));
        Assert.Single(errors);
    }

    [Fact]
    public void Errors_never_echo_the_token()
    {
        var values = Minimal();
        values[McpOptions.LibreNmsUrl] = "ftp://bad";
        values[McpOptions.LibreNmsTimeout] = "x";

        Load(values, out var errors);

        Assert.DoesNotContain(errors, e => e.Contains("secret-token", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Fingerprint, true)]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", true)]
    [InlineData("AB CD EF 01 23 45 67 89 AB CD EF 01 23 45 67 89 AB CD EF 01 23 45 67 89 AB CD EF 01 23 45 67 89", true)]
    [InlineData("AB:CD", false)]
    [InlineData("zz:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89", false)]
    public void Fingerprint_forms(string text, bool expected)
        => Assert.Equal(expected, McpOptions.IsSha256Fingerprint(text));
}
