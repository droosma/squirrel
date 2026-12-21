using System.Text.Json;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>#458: the owner types, the instance-owner rule (DESIGN.md D97 to D99) and the stored owner fields (contract v8).</summary>
public class OwnershipTests
{
    [Fact]
    public void The_instance_owner_notice_warns_only_when_no_instance_owner_is_set()
    {
        // D98, contract v8 "Items stored before v8": both hosts log a warning at startup when neither setting is set.
        var unset = new ListLogger<object>();
        InstanceOwnerNotice.WarnIfNoInstanceOwner(OwnerPolicy.FromConfiguration(null, null), unset);
        Assert.Contains(unset.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("instance owner", StringComparison.Ordinal));

        var set = new ListLogger<object>();
        InstanceOwnerNotice.WarnIfNoInstanceOwner(OwnerPolicy.FromConfiguration("github:1", null), set);
        Assert.DoesNotContain(set.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("instance owner", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_reads_the_provider_and_the_user_id_after_the_first_colon()
    {
        Assert.Equal(new ItemOwner("github", "12"), ItemOwner.Parse("github:12"));
        // The allow-list format: the user id is the text after the first colon.
        Assert.Equal(new ItemOwner("github", "b:c"), ItemOwner.Parse("github:b:c"));
    }

    [Theory]
    [InlineData("github")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("github:")]
    [InlineData(":12")]
    public void Parse_returns_null_when_the_provider_or_the_user_id_is_missing(string? value) => Assert.Null(ItemOwner.Parse(value));

    [Fact]
    public void From_configuration_auth_owner_wins_and_knowledge_owner_is_the_fallback()
    {
        Assert.Equal(new ItemOwner("github", "1"), OwnerPolicy.FromConfiguration("github:1", "github:2").InstanceOwner);
        Assert.Equal(new ItemOwner("github", "2"), OwnerPolicy.FromConfiguration(null, "github:2").InstanceOwner);
        Assert.Null(OwnerPolicy.FromConfiguration(null, null).InstanceOwner);
    }

    [Fact]
    public void Only_the_instance_owner_scope_includes_unowned_items()
    {
        var policy = OwnerPolicy.FromConfiguration("github:1", null);
        Assert.False(policy.ScopeFor(new CallerIdentity("github", "2", null)).IncludeUnowned);
        Assert.True(policy.ScopeFor(new CallerIdentity("github", "1", null)).IncludeUnowned);
        // With neither setting set, items with no owner are visible to nobody (D98).
        Assert.False(OwnerPolicy.FromConfiguration(null, null).ScopeFor(new CallerIdentity("github", "1", null)).IncludeUnowned);
    }

    [Fact]
    public void The_owner_round_trips_through_json_and_a_null_owner_writes_no_fields()
    {
        var owned = Item() with { Owner = new ItemOwner("github", "12") };

        var json = JsonSerializer.Serialize(owned, SquirrelJson.Options);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("github", doc.RootElement.GetProperty("ownerProvider").GetString());
        Assert.Equal("12", doc.RootElement.GetProperty("ownerUserId").GetString());
        Assert.Equal(new ItemOwner("github", "12"), JsonSerializer.Deserialize<CaptureItem>(json, SquirrelJson.Options)!.Owner);

        using var unownedDoc = JsonDocument.Parse(JsonSerializer.Serialize(Item(), SquirrelJson.Options));
        Assert.False(unownedDoc.RootElement.TryGetProperty("ownerProvider", out _));
        Assert.False(unownedDoc.RootElement.TryGetProperty("ownerUserId", out _));
        Assert.False(unownedDoc.RootElement.TryGetProperty("owner", out _));
    }

    [Fact]
    public void Try_build_item_takes_an_optional_owner()
    {
        var request = new CaptureRequest(2, Guid.NewGuid().ToString(), "https://example.com/a", "t", null, null, "2026-11-01T00:00:00.000Z", "pwa/1");

        Assert.True(CaptureValidator.TryBuildItem(request, DateTimeOffset.UnixEpoch, out var owned, out _, new ItemOwner("github", "12")));
        Assert.Equal(new ItemOwner("github", "12"), owned!.Owner);

        Assert.True(CaptureValidator.TryBuildItem(request, DateTimeOffset.UnixEpoch, out var unowned, out _));
        Assert.Null(unowned!.Owner);
    }

    private static CaptureItem Item() => new(
        "a", 2, "https://example.com/a", "t", "x", "n", "web", "captured", "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:01.000Z", "pwa/1", null, [],
        [], null, "2026-11-01T00:00:01.000Z");
}
