using System.Text.RegularExpressions;

namespace Squirrel.Core;

public static partial class SearchWords
{
    private static readonly HashSet<string> StopWords = new(
        ("a about am an and any are as at be been but by can could did do does for from had has have how i if in into is it its know me my "
        + "no not of on or our s saved should so some t tell than that the their them then there these they this those to was we were what when where "
        + "which who why will with would you your "
        + "aan al als bij dan dat de deze die dit doen door een en er had hadden heb hebben hebt heeft het hij hoe ik in is je jij kan kun kunnen maar "
        + "me meer met mij mijn na naar niet nog nu of om omdat ons onze ook op over te tot uit van veel voor waar waarom wanneer was wat we welke wel "
        + "werd wie wij wil worden wordt zal ze zich zij zijn zo zou").Split(' ', StringSplitOptions.RemoveEmptyEntries),
        StringComparer.Ordinal);

    public static IEnumerable<string> Of(string text) =>
        Word().Matches(text).Select(m => m.Value.ToLowerInvariant()).Where(w => !StopWords.Contains(w)).Distinct();

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex Word();
}
