using Squirrel.Core;

namespace Squirrel.Tests;

public class CaptureValidatorTests
{
    public const string Id = "3f2b8c1e-7d4a-4e5b-9c6d-0a1b2c3d4e5f";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 21, 0, 0, 123, TimeSpan.Zero);

    public static CaptureRequest Valid() => new(
        SchemaVersion: 1,
        Id: Id,
        Url: null,
        Title: "A title",
        Text: "Look at https://github.com/owner/repo please",
        Note: "my note",
        CapturedAt: "2026-11-27T20:15:30.456Z",
        Client: "pwa/1");

    private static ErrorResponse Fail(CaptureRequest? request)
    {
        Assert.False(CaptureValidator.TryBuildItem(request, Now, out var item, out var error));
        Assert.Null(item);
        return error;
    }

    [Fact]
    public void Valid_request_builds_a_captured_item()
    {
        Assert.True(CaptureValidator.TryBuildItem(Valid(), Now, out var item, out var error));
        Assert.Null(error);
        Assert.Equal(Id, item.Id);
        Assert.Equal(1, item.SchemaVersion);
        Assert.Equal("https://github.com/owner/repo", item.Url);
        Assert.Equal("A title", item.Title);
        Assert.Equal("Look at https://github.com/owner/repo please", item.Text);
        Assert.Equal("my note", item.Note);
        Assert.Equal("github", item.SourceType);
        Assert.Equal("captured", item.Status);
        Assert.Equal("2026-11-27T20:15:30.456Z", item.CapturedAt);
        Assert.Equal("2026-11-27T21:00:00.123Z", item.ReceivedAt);
        Assert.Equal("pwa/1", item.Client);
        Assert.Null(item.Summary);
        Assert.Empty(item.Steps);
    }

    [Fact]
    public void Null_body_is_invalid()
    {
        Assert.Equal("invalid-body", Fail(null).Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(2)]
    public void SchemaVersion_must_be_1(int? version)
    {
        Assert.Equal("unsupported-schema-version", Fail(Valid() with { SchemaVersion = version }).Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-uuid")]
    [InlineData("3f2b8c1e7d4a4e5b9c6d0a1b2c3d4e5f")]
    [InlineData("{3f2b8c1e-7d4a-4e5b-9c6d-0a1b2c3d4e5f}")]
    [InlineData("3f2b8c1e-7d4a-4e5b-9c6d-0a1b2c3d4e5")]
    public void Id_must_be_a_hyphenated_uuid(string? id)
    {
        Assert.Equal("invalid-id", Fail(Valid() with { Id = id }).Error);
    }

    [Fact]
    public void Uppercase_uuid_is_accepted()
    {
        Assert.True(CaptureValidator.TryBuildItem(Valid() with { Id = Id.ToUpperInvariant() }, Now, out _, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2026-11-27")]
    [InlineData("2026-11-27T20:15:30")]
    [InlineData("11/27/2026 20:15:30")]
    [InlineData("2026-11-27 20:15:30Z")]
    [InlineData("2026-13-27T20:15:30Z")]
    [InlineData("2026-11-27T20:15:30.12345678Z")]
    [InlineData("x2026-11-27T20:15:30Z")]
    [InlineData("2026-11-27T20:15:30Zx")]
    public void CapturedAt_must_be_iso_8601_with_a_time_zone(string? capturedAt)
    {
        Assert.Equal("invalid-captured-at", Fail(Valid() with { CapturedAt = capturedAt }).Error);
    }

    [Theory]
    [InlineData("2026-11-27T20:15:30Z", "2026-11-27T20:15:30.000Z")]
    [InlineData("2026-11-27T20:15:30.4567891Z", "2026-11-27T20:15:30.456Z")]
    [InlineData("2026-11-27T20:15:30+00:00", "2026-11-27T20:15:30.000Z")]
    [InlineData("2026-11-27T21:15:30.5+01:00", "2026-11-27T20:15:30.500Z")]
    [InlineData("2026-11-27T15:15:30-05:00", "2026-11-27T20:15:30.000Z")]
    public void CapturedAt_is_stored_as_fixed_width_utc(string capturedAt, string expected)
    {
        Assert.True(CaptureValidator.TryBuildItem(Valid() with { CapturedAt = capturedAt }, Now, out var item, out _));
        Assert.Equal(expected, item.CapturedAt);
    }

    [Fact]
    public void ReceivedAt_is_converted_to_utc()
    {
        var local = new DateTimeOffset(2026, 11, 27, 22, 0, 0, TimeSpan.FromHours(1));
        Assert.True(CaptureValidator.TryBuildItem(Valid(), local, out var item, out _));
        Assert.Equal("2026-11-27T21:00:00.000Z", item.ReceivedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Client_is_required(string? client)
    {
        Assert.Equal("invalid-client", Fail(Valid() with { Client = client }).Error);
    }

    [Fact]
    public void Note_of_2000_characters_is_accepted()
    {
        Assert.True(CaptureValidator.TryBuildItem(Valid() with { Note = new string('n', 2000) }, Now, out var item, out _));
        Assert.Equal(2000, item.Note!.Length);
    }

    [Fact]
    public void Note_of_2001_characters_is_rejected()
    {
        Assert.Equal("note-too-long", Fail(Valid() with { Note = new string('n', 2001) }).Error);
    }

    [Fact]
    public void Null_note_title_and_text_are_kept_as_null()
    {
        Assert.True(CaptureValidator.TryBuildItem(
            Valid() with { Url = "https://example.com/x", Title = null, Text = null, Note = null }, Now, out var item, out _));
        Assert.Null(item.Title);
        Assert.Null(item.Text);
        Assert.Null(item.Note);
        Assert.Equal("web", item.SourceType);
    }

    [Fact]
    public void Title_and_text_at_the_limit_are_kept_whole()
    {
        var title = new string('t', 1000);
        var text = "https://example.com/x " + new string('x', 20000 - 22);
        Assert.True(CaptureValidator.TryBuildItem(Valid() with { Title = title, Text = text }, Now, out var item, out _));
        Assert.Equal(title, item.Title);
        Assert.Equal(text, item.Text);
    }

    [Fact]
    public void Long_title_and_text_are_truncated_not_rejected()
    {
        Assert.True(CaptureValidator.TryBuildItem(
            Valid() with { Title = new string('t', 1001), Text = "https://example.com/x " + new string('x', 30000) }, Now, out var item, out _));
        Assert.Equal(new string('t', 1000), item.Title);
        Assert.Equal(20000, item.Text!.Length);
        Assert.StartsWith("https://example.com/x ", item.Text);
    }

    [Fact]
    public void Url_is_resolved_before_truncation()
    {
        var text = new string('x', 20000) + " https://github.com/owner/late";
        var title = new string('t', 1000) + " https://example.com/title";
        Assert.True(CaptureValidator.TryBuildItem(Valid() with { Text = text }, Now, out var fromText, out _));
        Assert.Equal("https://github.com/owner/late", fromText.Url);
        Assert.Equal("github", fromText.SourceType);
        Assert.Equal(new string('x', 20000), fromText.Text);

        Assert.True(CaptureValidator.TryBuildItem(Valid() with { Text = null, Title = title }, Now, out var fromTitle, out _));
        Assert.Equal("https://example.com/title", fromTitle.Url);
        Assert.Equal(new string('t', 1000), fromTitle.Title);
    }

    [Theory]
    [InlineData(null, 3, null)]
    [InlineData("abc", 3, "abc")]
    [InlineData("abcd", 3, "abc")]
    [InlineData("ab\U0001F600", 3, "ab")]
    [InlineData("a\U0001F600b", 3, "a\U0001F600")]
    public void Truncate_does_not_split_a_surrogate_pair(string? value, int max, string? expected)
    {
        Assert.Equal(expected, CaptureValidator.Truncate(value, max));
    }

    [Fact]
    public void No_resolvable_url_is_rejected()
    {
        var error = Fail(Valid() with { Url = "", Text = "no link", Title = "none" });
        Assert.Equal("no-url", error.Error);
        Assert.False(string.IsNullOrEmpty(error.Message));
    }

    [Fact]
    public void Every_error_has_a_message()
    {
        Assert.All(
            new[] { Fail(null), Fail(Valid() with { SchemaVersion = 2 }), Fail(Valid() with { Id = "x" }), Fail(Valid() with { CapturedAt = "x" }), Fail(Valid() with { Client = "" }), Fail(Valid() with { Note = new string('n', 2001) }) },
            e => Assert.False(string.IsNullOrWhiteSpace(e.Message)));
    }
}
