using Squirrel.Core;

namespace Squirrel.Tests;

public class CapturePatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, 500, TimeSpan.Zero);
    private const string NowText = "2026-11-29T10:00:00.500Z";

    private static readonly CaptureItem Stored = new(
        "a", 2, "https://example.com/a", "title", "text", "old note", "web", "summarised", "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:01.000Z",
        "pwa/1", "summary", [], ["rust", "go"], null, "2026-11-01T00:00:01.000Z");

    private static CapturePatch Parse(string body)
    {
        Assert.True(CapturePatch.TryParse(body, out var patch, out var error), error?.Message);
        return patch;
    }

    private static ErrorResponse Fail(string body)
    {
        Assert.False(CapturePatch.TryParse(body, out var patch, out var error));
        Assert.Null(patch);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        return error;
    }

    [Fact]
    public void Empty_object_changes_nothing()
    {
        Assert.Equal(new CapturePatch(false, null, null, null), Parse("{}"));
        Assert.Same(Stored, Parse("{}").Apply(Stored, Now));
    }

    [Fact]
    public void Reads_every_field()
    {
        var patch = Parse("""{"note":"n","tags":["A","a","#B"],"archived":true}""");

        Assert.True(patch.HasNote);
        Assert.Equal("n", patch.Note);
        Assert.Equal(["a", "b"], patch.Tags);
        Assert.True(patch.Archived);
    }

    [Fact]
    public void Nul_characters_are_removed_from_the_note()
    {
        Assert.Equal("a note", Parse("""{"note":"a\u0000 note"}""").Note);
    }

    [Fact]
    public void Null_note_clears_the_note()
    {
        var patch = Parse("""{"note":null}""");

        Assert.True(patch.HasNote);
        var changed = patch.Apply(Stored, Now);
        Assert.Null(changed.Note);
        Assert.Equal(NowText, changed.UpdatedAt);
    }

    [Fact]
    public void Ignores_unknown_fields_and_server_fields()
    {
        var patch = Parse("""{"url":"https://evil.example","status":"failed","summary":"x","Note":"case matters","extra":{"a":1}}""");

        Assert.Equal(new CapturePatch(false, null, null, null), patch);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"note\"")]
    [InlineData("1")]
    [InlineData("{\"note\":1}")]
    [InlineData("{\"note\":true}")]
    [InlineData("{\"note\":[\"a\"]}")]
    [InlineData("{\"archived\":\"true\"}")]
    [InlineData("{\"archived\":null}")]
    [InlineData("{\"archived\":1}")]
    [InlineData("{} {}")]
    public void Malformed_body_is_invalid_body(string body)
    {
        Assert.Equal("invalid-body", Fail(body).Error);
    }

    [Theory]
    [InlineData("{\"tags\":null}")]
    [InlineData("{\"tags\":\"rust\"}")]
    [InlineData("{\"tags\":{}}")]
    [InlineData("{\"tags\":[1]}")]
    [InlineData("{\"tags\":[\"a\",null]}")]
    public void Malformed_tags_are_invalid_tags(string body)
    {
        Assert.Equal("invalid-tags", Fail(body).Error);
    }

    [Fact]
    public void Fifty_tags_are_valid_and_fifty_one_are_invalid_tags()
    {
        static string Body(int count) => "{\"tags\":[" + string.Join(",", Enumerable.Range(0, count).Select(i => $"\"t{i}\"")) + "]}";

        Assert.Equal(10, Parse(Body(50)).Tags!.Count);
        Assert.Equal("invalid-tags", Fail(Body(51)).Error);
    }

    [Fact]
    public void Note_of_2000_characters_is_valid_and_2001_is_note_too_long()
    {
        Assert.Equal(2000, Parse("{\"note\":\"" + new string('n', 2000) + "\"}").Note!.Length);
        Assert.Equal("note-too-long", Fail("{\"note\":\"" + new string('n', 2001) + "\"}").Error);
    }

    [Fact]
    public void Apply_replaces_note_and_tags_and_sets_updated_at()
    {
        var changed = Parse("""{"note":"new","tags":["Python"]}""").Apply(Stored, Now);

        Assert.Equal(Stored with { Note = "new", Tags = changed.Tags, UpdatedAt = NowText }, changed);
        Assert.Equal(["python"], changed.Tags);
    }

    [Fact]
    public void Empty_tags_remove_all_tags()
    {
        Assert.Empty(Parse("""{"tags":[]}""").Apply(Stored, Now).Tags);
    }

    [Fact]
    public void Archive_sets_archived_at_and_keeps_an_existing_one()
    {
        var archived = Parse("""{"archived":true}""").Apply(Stored, Now);
        var again = Parse("""{"archived":true}""").Apply(archived, Now.AddHours(1));

        Assert.Equal(NowText, archived.ArchivedAt);
        Assert.Equal(NowText, archived.UpdatedAt);
        Assert.Same(archived, again);
    }

    [Fact]
    public void Unarchive_clears_archived_at()
    {
        var archived = Stored with { ArchivedAt = "2026-11-02T00:00:00.000Z" };

        var changed = Parse("""{"archived":false}""").Apply(archived, Now);

        Assert.Null(changed.ArchivedAt);
        Assert.Equal(NowText, changed.UpdatedAt);
        Assert.Same(Stored, Parse("""{"archived":false}""").Apply(Stored, Now));
    }

    [Theory]
    [InlineData("""{"note":"old note"}""")]
    [InlineData("""{"tags":["Rust","go"]}""")]
    [InlineData("""{"tags":["rust","go","RUST"]}""")]
    [InlineData("""{"note":"old note","tags":["rust","go"],"archived":false}""")]
    public void A_patch_without_a_change_keeps_updated_at(string body)
    {
        Assert.Same(Stored, Parse(body).Apply(Stored, Now));
    }

    [Fact]
    public void Tag_order_is_a_change()
    {
        Assert.Equal(["go", "rust"], Parse("""{"tags":["go","rust"]}""").Apply(Stored, Now).Tags);
        Assert.Equal(NowText, Parse("""{"tags":["go","rust"]}""").Apply(Stored, Now).UpdatedAt);
    }

    [Fact]
    public void A_repeated_patch_is_idempotent()
    {
        var patch = Parse("""{"note":"x","tags":["a"],"archived":true}""");
        var once = patch.Apply(Stored, Now);

        Assert.Same(once, patch.Apply(once, Now.AddMinutes(5)));
    }

    [Fact]
    public void Apply_does_not_touch_pipeline_fields()
    {
        var changed = Parse("""{"note":"x","tags":["a"],"archived":true}""").Apply(Stored, Now);

        Assert.Equal(
            (Stored.Status, Stored.Summary, Stored.Steps, Stored.Url, Stored.ReceivedAt),
            (changed.Status, changed.Summary, changed.Steps, changed.Url, changed.ReceivedAt));
    }
}
