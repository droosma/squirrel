using System.Security.Cryptography;
using System.Text;

namespace Squirrel.Core;

/// <summary>The items that the server makes from an address: a found item (D134) and a kept source (D824).</summary>
public static class AddressItems
{
    public static CaptureItem New(ItemOwner owner, PageAddress.Address address, string client, DateTimeOffset at)
    {
        var now = CaptureValidator.FormatTimestamp(at);
        return new CaptureItem(IdFor(owner, address), CaptureValidator.ItemSchemaVersion, address.Url, null, null, null, SourceTypes.FromUrl(address.Url),
            CaptureStatus.Captured, now, now, client, null, [], [], null, now)
        {
            Owner = owner,
        };
    }

    /// <summary>The id of the item of the scope with this address, archived items too, or null.</summary>
    public static async Task<string?> FindAsync(ICaptureStore items, OwnerScope scope, PageAddress.Address address, string? exceptId, CancellationToken ct)
    {
        var query = new CaptureQuery([], [], null, CaptureQuery.MaxPageSize) { Terms = [address.Term], Archived = ArchivedFilter.All };
        do
        {
            var page = await items.ListAsync(scope, query, ct);
            if (page.Items.FirstOrDefault(i => i.Id != exceptId && KeyOf(i.Url, address) == address.Key) is { } match)
            {
                return match.Id;
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);

        return null;
    }

    /// <summary>The key of a stored URL, in the form of the wanted address.</summary>
    private static string KeyOf(string url, PageAddress.Address wanted) =>
        (wanted.Key.StartsWith(PageAddress.PageKey, StringComparison.Ordinal) ? PageAddress.Page(url) ?? PageAddress.Of(url) : PageAddress.Of(url)).Key;

    /// <summary>The id of the item of a thing with a maker: one for all addresses of the thing (docs/pipeline-contract.md "Items of things").</summary>
    public static string IdForThing(ItemOwner owner, string kind, string name, string maker) =>
        IdFrom($"thing\n{owner.Provider}\n{owner.UserId}\n{kind}\n{StoredThing.Key(name)}\n{StoredThing.Key(maker)}");

    /// <summary>A UUID from owner and address, so a second run or a parallel one makes no double.</summary>
    private static string IdFor(ItemOwner owner, PageAddress.Address address) => IdFrom($"found\n{owner.Provider}\n{owner.UserId}\n{address.Key}");

    private static string IdFrom(string key) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)).ToString("D");
}
