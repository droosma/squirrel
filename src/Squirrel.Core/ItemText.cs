using System.Security.Cryptography;
using System.Text;

namespace Squirrel.Core;

/// <summary>The stored reading version of an item and its entity tag. <see cref="Json"/> is null when the caller already has it (304).</summary>
public sealed record ItemText(string? Json, string ETag)
{
    public static ItemText Of(string reading, string? ifNoneMatch)
    {
        var etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(reading)))}\"";
        var known = (ifNoneMatch ?? "").Split(',', StringSplitOptions.TrimEntries)
            .Any(value => value == "*" || (value.StartsWith("W/", StringComparison.Ordinal) ? value[2..] : value) == etag);
        return new ItemText(known ? null : reading, etag);
    }

    /// <summary>The ids of the items that have a text for the caller: a <c>web</c> item with a stored reading version (contract v42).</summary>
    public static Task<IReadOnlySet<string>> ItemIdsAsync(IContentStore content, IEnumerable<(string Id, string SourceType)> items, CancellationToken cancellationToken) =>
        content.ItemIdsWithAsync(items.Where(i => i.SourceType == SourceTypes.Web).Select(i => i.Id).ToList(), Artifacts.Reading, cancellationToken);
}
