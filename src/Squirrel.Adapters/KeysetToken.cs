using System.Buffers.Text;
using System.Text;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// Opaque continuation token for keyset paging on (capturedAt, id), newest first: base64url of "capturedAt|id" of the last item on the page.
/// Used by the in-memory and Postgres stores.
/// </summary>
internal static class KeysetToken
{
    public sealed record Position(DateTimeOffset CapturedAt, string Id);

    /// <summary>The token after the item with <paramref name="capturedAt"/> (contract format) and <paramref name="id"/>.</summary>
    public static string Encode(string capturedAt, string id) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(capturedAt + "|" + id));

    /// <summary>Throws <see cref="InvalidContinuationTokenException"/> when <paramref name="token"/> is not a value from <see cref="Encode"/>.</summary>
    public static Position Decode(string token)
    {
        string text;
        try
        {
            text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token));
        }
        catch (FormatException ex)
        {
            throw new InvalidContinuationTokenException(ex);
        }

        return text.Split('|', 2) is [var capturedAt, { Length: > 0 } id] && CaptureValidator.ParseTimestamp(capturedAt) is { } at
            ? new Position(at, id)
            : throw new InvalidContinuationTokenException();
    }
}
