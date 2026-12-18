using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// Unit tests of the keyset continuation token (docs/capture-contract.md, GET /api/captures): the token binds the
/// filter set it came from, and every token the store cannot read throws <see cref="InvalidContinuationTokenException"/>,
/// so the endpoint answers 400 invalid-continuation-token, never a 500.
/// </summary>
public class KeysetTokenTests
{
    private const string At = "2026-11-28T00:00:00.000Z";
    private const string Id = "00000000-0000-0000-0000-000000000001";

    private static readonly CaptureQuery Query = new(["captured"], ["web"], null, 50) { Terms = ["rust"], Tags = ["cli"] };

    [Fact]
    public static void A_token_decodes_back_to_the_position_it_came_from()
    {
        var position = KeysetToken.Decode(Query, KeysetToken.Encode(Query, At, Id));

        Assert.Equal(new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero), position.CapturedAt);
        Assert.Equal(Id, position.Id);
    }

    [Fact]
    public static void A_timestamp_with_a_non_zero_offset_decodes_to_the_same_instant_in_utc()
    {
        // 2026-11-28T02:00:00+02:00 is 2026-11-28T00:00:00Z: the position keeps the instant, normalised to UTC, so a
        // crafted token with an offset never reaches a store query as a value the store would reject (#450, finding 1).
        var position = KeysetToken.Decode(Query, KeysetToken.Encode(Query, "2026-11-28T02:00:00+02:00", Id));

        Assert.Equal(new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero), position.CapturedAt);
        Assert.Equal(Id, position.Id);
    }

    [Fact]
    public static void The_page_size_and_the_order_or_repeats_of_the_filter_values_do_not_change_the_token()
    {
        var reordered = new CaptureQuery(["captured", "captured"], ["web", "web"], null, 2) { Terms = ["rust", "rust"], Tags = ["cli"] };

        var token = KeysetToken.Encode(Query, At, Id);

        Assert.Equal(token, KeysetToken.Encode(reordered, At, Id));
        Assert.Equal(Id, KeysetToken.Decode(reordered, token).Id);
    }

    [Fact]
    public static void A_token_from_another_filter_set_throws()
    {
        var token = KeysetToken.Encode(Query, At, Id);

        foreach (var other in new[]
        {
            Query with { Statuses = [] }, // one value dropped
            Query with { Statuses = ["failed"] }, // one value changed
            Query with { SourceTypes = [] },
            Query with { Terms = [] },
            Query with { Tags = [] },
            Query with { Untagged = true },
            Query with { Archived = ArchivedFilter.All },
        })
        {
            Assert.Throws<InvalidContinuationTokenException>(() => KeysetToken.Decode(other, token));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("bm90LWEtdG9rZW4")] // base64url of "not-a-token"
    [InlineData("MjAyNi0xMS0yOFQwMDowMDowMC4wMDBafGE")] // base64url of "2026-11-28T00:00:00.000Z|a": a position without the filter binding
    public static void A_malformed_token_throws(string token) => Assert.Throws<InvalidContinuationTokenException>(() => KeysetToken.Decode(Query, token));

    [Fact]
    public static void A_token_with_an_empty_id_a_bad_timestamp_or_a_control_character_throws()
    {
        Assert.Throws<InvalidContinuationTokenException>(() => KeysetToken.Decode(Query, KeysetToken.Encode(Query, At, "")));
        Assert.Throws<InvalidContinuationTokenException>(() => KeysetToken.Decode(Query, KeysetToken.Encode(Query, "not-a-time", Id)));
        Assert.Throws<InvalidContinuationTokenException>(() => KeysetToken.Decode(Query, KeysetToken.Encode(Query, At, "a\u0000b"))); // NUL: PostgreSQL cannot hold it
        Assert.Throws<InvalidContinuationTokenException>(() => KeysetToken.Decode(Query, KeysetToken.Encode(Query, At, "a\nb")));
    }
}