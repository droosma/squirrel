using System.Security.Cryptography;
using Squirrel.Core;

namespace Squirrel.Tests;

public class SettingsCatalogueTests
{
    private static SettingDefinition Definition(string name) => SettingsCatalogue.All.Single(s => s.Name == name);

    [Fact]
    public void The_catalogue_holds_the_names_of_the_contract()
    {
        Assert.Equal(
            [
                "proxyAddress ProxyAddress False",
                "publicAddress PublicAddress False",
                "microsoft.clientId Auth:Microsoft:ClientId False",
                "microsoft.clientSecret Auth:Microsoft:ClientSecret True",
                "microsoft.accounts Auth:Microsoft:Accounts False",
                "github.clientId Auth:GitHub:ClientId False",
                "github.clientSecret Auth:GitHub:ClientSecret True",
                "claude.token CLAUDE_CODE_OAUTH_TOKEN True",
                "media.enabled Media:Enabled False",
                "media.screen Media:Screen False",
                "speech.endpoint Media:AzureSpeech:Endpoint False",
                "speech.key Media:AzureSpeech:Key True",
                "instanceOwner Auth:Owner False",
            ],
            SettingsCatalogue.All.Select(s => $"{s.Name} {s.ConfigurationKey} {s.Secret}"));
    }

    [Theory]
    [InlineData("publicAddress", "https://a.example")]
    [InlineData("publicAddress", "https://a.example/")]
    [InlineData("publicAddress", "HTTPS://a.example:8443")]
    [InlineData("publicAddress", "https://192.168.1.2")]
    [InlineData("publicAddress", "https://[::1]:8443")]
    [InlineData("microsoft.clientId", "0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("microsoft.clientSecret", "x")]
    [InlineData("microsoft.accounts", "all")]
    [InlineData("microsoft.accounts", "personal")]
    [InlineData("github.clientId", "Iv1.a_b-9")]
    [InlineData("github.clientSecret", "abc~123")]
    [InlineData("claude.token", "sk-ant-0123456789abc")]
    [InlineData("media.enabled", "true")]
    [InlineData("media.enabled", "false")]
    [InlineData("media.screen", "false")]
    [InlineData("speech.endpoint", "https://a.example/speech?v=1")]
    [InlineData("speech.key", "0123abc")]
    [InlineData("instanceOwner", "github:12345678")]
    [InlineData("instanceOwner", "aad:tid:oid")]
    public void A_valid_value_passes(string name, string value) => Assert.Null(Definition(name).Check(value));

    [Theory]
    [InlineData("publicAddress", "")]
    [InlineData("publicAddress", "http://a.example")]
    [InlineData("publicAddress", "a.example")]
    [InlineData("publicAddress", "https://")]
    [InlineData("publicAddress", "https:///a.example")]
    [InlineData("publicAddress", "https://a.example/path")]
    [InlineData("publicAddress", "https://a.example//")]
    [InlineData("publicAddress", "https://user@a.example")]
    [InlineData("publicAddress", "https://@a.example")]
    [InlineData("publicAddress", "https://a.example?")]
    [InlineData("publicAddress", "https://a.example#x")]
    [InlineData("publicAddress", "https://a.example:")]
    [InlineData("publicAddress", "https://a.example:99999")]
    [InlineData("publicAddress", "https://a.example;b.example")]
    [InlineData("publicAddress", "https://*")]
    [InlineData("publicAddress", " https://a.example")]
    [InlineData("publicAddress", "https://a.example ")]
    [InlineData("microsoft.clientId", "not-a-guid")]
    [InlineData("microsoft.clientId", "{0f8fad5b-d9cb-469f-a165-70867728950e}")]
    [InlineData("microsoft.clientSecret", "")]
    [InlineData("microsoft.accounts", "")]
    [InlineData("microsoft.accounts", "Personal")]
    [InlineData("microsoft.accounts", "work")]
    [InlineData("microsoft.clientSecret", "a b")]
    [InlineData("github.clientId", "")]
    [InlineData("github.clientId", "a/b")]
    [InlineData("github.clientSecret", "a\nb")]
    [InlineData("claude.token", "sk-ant-012345678901 ")]
    [InlineData("claude.token", "sk-ant-012345678")]
    [InlineData("claude.token", "sk-xyz-0123456789abc")]
    [InlineData("media.enabled", "True")]
    [InlineData("media.screen", "off")]
    [InlineData("speech.endpoint", "http://a.example")]
    [InlineData("speech.endpoint", "https://")]
    [InlineData("speech.key", "a\0b")]
    [InlineData("instanceOwner", "github")]
    [InlineData("instanceOwner", ":1")]
    [InlineData("instanceOwner", "github:")]
    [InlineData("instanceOwner", "github:1,github:2")]
    public void An_invalid_value_fails_with_a_reason(string name, string value) => Assert.False(string.IsNullOrEmpty(Definition(name).Check(value)));

    [Theory]
    [InlineData("microsoft.clientSecret", 500, true)]
    [InlineData("microsoft.clientSecret", 501, false)]
    [InlineData("github.clientId", 100, true)]
    [InlineData("github.clientId", 101, false)]
    [InlineData("claude.token", 500, true)]
    [InlineData("claude.token", 501, false)]
    [InlineData("speech.endpoint", 500, true)]
    [InlineData("speech.endpoint", 501, false)]
    public void A_value_has_a_longest_length(string name, int length, bool valid)
    {
        var start = name switch
        {
            "claude.token" => "sk-ant-",
            "speech.endpoint" => "https://a.example/",
            _ => "",
        };

        Assert.Equal(valid, Definition(name).Check(start.PadRight(length, 'a')) is null);
    }

    [Theory]
    [InlineData("claude.token", "sk-ant-01239f3a", "9f3a")]
    [InlineData("speech.key", "0123456789ab", "89ab")]
    [InlineData("speech.key", "0123456789a", null)]
    [InlineData("github.clientId", "0123456789ab", null)]
    public void Only_a_long_secret_shows_its_last_four_characters(string name, string value, string? last4) =>
        Assert.Equal(last4, Definition(name).Last4(value));

    [Fact]
    public void The_text_of_a_record_shows_no_value()
    {
        var stored = new StoredSetting("claude.token", [1, 2, 3], "9f3a", new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal("StoredSetting { Name = claude.token, UpdatedAt = 2026-12-23T12:00:00.0000000+00:00 }", stored.ToString());
    }
}

public class SettingsCipherTests
{
    private readonly SettingsCipher cipher = new(RandomNumberGenerator.GetBytes(32));

    [Theory]
    [InlineData("")]
    [InlineData("sk-ant-secret")]
    [InlineData("héllo 🐿")]
    public void Unprotect_gives_the_protected_text(string value) =>
        Assert.Equal(value, cipher.TryUnprotect("claude.token", cipher.Protect("claude.token", value)));

    [Fact]
    public void Another_name_or_another_key_gives_null()
    {
        var data = cipher.Protect("claude.token", "secret");

        Assert.Null(cipher.TryUnprotect("speech.key", data));
        Assert.Null(new SettingsCipher(RandomNumberGenerator.GetBytes(32)).TryUnprotect("claude.token", data));
    }

    [Fact]
    public void One_changed_byte_gives_null()
    {
        var data = cipher.Protect("claude.token", "secret");

        for (var i = 0; i < data.Length; i++)
        {
            byte[] damaged = [.. data];
            damaged[i] ^= 1;
            Assert.Null(cipher.TryUnprotect("claude.token", damaged));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(28)]
    public void Data_that_is_too_short_gives_null(int length)
    {
        var data = cipher.Protect("claude.token", "secret");

        Assert.Null(cipher.TryUnprotect("claude.token", data[..length]));
    }

    [Fact]
    public void The_same_value_gives_different_bytes()
    {
        var first = cipher.Protect("claude.token", "secret");
        var second = cipher.Protect("claude.token", "secret");

        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    public void A_key_that_is_not_32_bytes_is_refused(int length) => Assert.Throws<ArgumentException>(() => new SettingsCipher(new byte[length]));
}
