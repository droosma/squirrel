using System.Globalization;
using Squirrel.Core;

namespace Squirrel.Adapters;

internal static class PostOrderPage
{
    public static CapturePage Of(CaptureQuery query, List<string> order, IReadOnlyList<CaptureListItem> matches)
    {
        var byId = matches.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var rest = order.Skip(Start(query, order)).Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var page = rest.Take(query.PageSize).ToList();
        var next = rest.Count > page.Count
            ? KeysetToken.Encode(query, page[^1].CapturedAt, string.Create(CultureInfo.InvariantCulture, $"{order.IndexOf(page[^1].Id)},{page[^1].Id}"))
            : null;
        return new CapturePage(page, next);
    }

    public static CaptureQuery Whole(CaptureQuery query, List<string> order) =>
        query with { ContinuationToken = null, PageSize = Math.Max(1, order.Count) };

    private static int Start(CaptureQuery query, List<string> order)
    {
        if (query.ContinuationToken is null)
        {
            return 0;
        }

        var parts = KeysetToken.Decode(query, query.ContinuationToken).Id.Split(',', 2);
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var place))
        {
            throw new InvalidContinuationTokenException();
        }

        var at = order.IndexOf(parts[1]);
        return at < 0 ? place : at + 1;
    }
}
