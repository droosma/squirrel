using Squirrel.Pipeline;

namespace Squirrel.Tests;

internal static class TestKinds
{
    public static readonly IReadOnlyList<ThingKind> All = ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]);
}
