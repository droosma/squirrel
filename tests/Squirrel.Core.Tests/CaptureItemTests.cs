using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Tests;

public class CaptureItemTests
{
    private static readonly CaptureItem V2 = new(
        "a", 2, "https://example.com/a", "t", "x", "n", "web", "summarised", "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:01.000Z", "pwa/1", "s", [],
        ["rust"], "2026-11-02T00:00:00.000Z", "2026-11-03T00:00:00.000Z");

    [Fact]
    public void Links_go_into_the_list_item_and_are_a_pipeline_field()
    {
        ItemLink[] links = [new("https://github.com/a/b", "guess", "a/b")];
        var withLinks = V2 with { Links = links };

        Assert.Equal(links, CaptureListItem.From(withLinks).Links);
        Assert.Null(CaptureListItem.From(V2).Links);
        Assert.Equal(links, V2.WithPipelineFields(withLinks).Links);
        Assert.Null(withLinks.WithPipelineFields(V2).Links);
        Assert.Equal(links, withLinks.WithUserFields(V2).Links);
    }

    [Fact]
    public void A_v2_item_keeps_its_values()
    {
        Assert.Same(V2, V2.WithV2Defaults());
    }

    [Fact]
    public void An_item_stored_before_v2_gets_no_tags_and_updated_at_equal_to_received_at()
    {
        var v1 = JsonSerializer.Deserialize<CaptureItem>(
            """{"id":"a","schemaVersion":1,"url":"https://example.com/a","sourceType":"web","status":"captured","capturedAt":"2026-11-01T00:00:00.000Z","receivedAt":"2026-11-01T00:00:01.000Z","client":"pwa/1","steps":[]}""",
            SquirrelJson.Options)!;

        var item = v1.WithV2Defaults();

        Assert.Empty(item.Tags);
        Assert.Null(item.ArchivedAt);
        Assert.Equal("2026-11-01T00:00:01.000Z", item.UpdatedAt);
        Assert.Equal(1, item.SchemaVersion);
    }

    [Fact]
    public void Missing_tags_or_missing_updated_at_alone_get_their_default_and_keep_the_other_value()
    {
        Assert.Empty((V2 with { Tags = null! }).WithV2Defaults().Tags);
        Assert.Equal("2026-11-03T00:00:00.000Z", (V2 with { Tags = null! }).WithV2Defaults().UpdatedAt);
        Assert.Equal(["rust"], (V2 with { UpdatedAt = null! }).WithV2Defaults().Tags);
        Assert.Equal("2026-11-01T00:00:01.000Z", (V2 with { UpdatedAt = null! }).WithV2Defaults().UpdatedAt);
    }

    [Fact]
    public void With_user_fields_takes_only_note_tags_archived_at_and_updated_at()
    {
        var other = new CaptureItem(
            "b", 1, "https://other.example/", "t2", "x2", "n2", "github", "failed", "2026-10-01T00:00:00.000Z", "2026-10-01T00:00:00.000Z", "x/1", "s2", [],
            ["go"], null, "2026-11-09T00:00:00.000Z");

        var result = V2.WithUserFields(other);

        Assert.Equal(V2 with { Note = "n2", Tags = other.Tags, ArchivedAt = null, UpdatedAt = "2026-11-09T00:00:00.000Z" }, result);
    }

    private static IReadOnlyList<SuggestedTag>? Tags(string json) => SuggestedTag.FromResult(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Suggested_tags_with_a_bad_kind_or_a_non_string_field_count_as_existing_or_are_dropped()
    {
        Assert.Equal(
            [new SuggestedTag("a", "existing"), new SuggestedTag("b", "existing"), new SuggestedTag("c", "existing")],
            Tags("""{"suggestedTags":[{"tag":"a","kind":"bogus"},{"tag":"b"},{"tag":"c","kind":5},{"tag":5,"kind":"new"},{"kind":"new"},[1],null]}"""));
    }

    [Fact]
    public void Suggested_tags_without_a_usable_tag_give_null()
    {
        Assert.Null(Tags("""{"suggestedTags":[{"tag":5},[1],null,"###"]}"""));
    }
}
