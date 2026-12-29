namespace Squirrel.Core.Tests;

public sealed class VaultNamesTests
{
    public static TheoryData<string, string> Names => new()
    {
        { "a/b", "a-b" },
        { "a\\b:c*d?e\"f<g>h|i#j^k[l]m`n", "a-b-c-d-e-f-g-h-i-j-k-l-m-n" },
        { "100%% of 100%", "100-- of 100%" },
        { "  two\r\n\tlines\u0001 here ", "two lines here" },
        { "broken \ud800 half", "broken half" },
        { "not a character \uffff here", "not a character here" },
        { "e\u0301", "é" },
        { "My _VTI_ page", "My -vti- page" },
        { "~~ .hidden. ", "hidden" },
        { "C#", "C" },
        { "CLAUDE.md", "CLAUDE-md" },
        { "Node.js", "Node-js" },
        { "file.mp4", "file-mp4" },
        { "version 1.2", "version 1.2" },
        { "a.abcdefghi", "a.abcdefghi" },
        { "CON", "CON-" },
        { "lpt9", "lpt9-" },
        { "com1.backup of 2026", "com1-.backup of 2026" },
        { "CONSOLE", "CONSOLE" },
        { " . ", "Untitled" },
        { "", "Untitled" },
        { "a 🐿️ note", "a 🐿️ note" },
        { "a: b", "a - b" },
        { "a:b", "a-b" },
        { "a : b", "a - b" },
        { "10:30", "10-30" },
        { "ends with:", "ends with" },
        { "Hello,", "Hello" },
        { Words(28), Words(20) },
        { new string('x', 150), new string('x', 100) },
        { new string('x', 100) + " more", new string('x', 100) },
        { new string('x', 60) + " " + new string('y', 60), new string('x', 60) },
        { new string('x', 59) + " " + new string('y', 60), new string('x', 59) },
        { "a " + new string('x', 100), "a" },
        { "a " + new string('x', 101), "a " + new string('x', 98) },
        { "a " + new string('x', 100) + " more", "a" },
        { "short " + new string('漢', 66), "short" },
        { "short " + new string('漢', 67), "short " + new string('漢', 64) },
        { "( " + new string('x', 99), new string('x', 99) },
        { "( " + new string('x', 100) + ",", new string('x', 100) },
        { "( " + new string('x', 101), "( " + new string('x', 98) },
        { "a " + new string('x', 100) + ",", "a" },
        { "( ~" + new string('x', 98), new string('x', 98) },
        { new string('(', 100) + " word", "word" },
        { new string('x', 93) + ", bbbbb ccccc", new string('x', 93) + ", bbbbb" },
        { new string('x', 98) + ", more", new string('x', 98) },
        { new string('x', 97) + " - more", new string('x', 97) },
        { new string('x', 97) + " (more)", new string('x', 97) },
        { new string('x', 99) + "🐿", new string('x', 99) },
        { new string('漢', 100), new string('漢', 66) },
    };

    private static string Words(int count) => string.Join(' ', Enumerable.Repeat("word", count));

    [Theory]
    [MemberData(nameof(Names), DisableDiscoveryEnumeration = true)]
    public void A_title_becomes_a_name_that_OneDrive_and_Obsidian_take(string title, string name) => Assert.Equal(name, VaultNames.Clean(title));

    [Theory]
    [InlineData("CLAUDE-md", true)]
    [InlineData("CLAUDE.md", false)]
    [InlineData("a # b", false)]
    [InlineData("a (2)", true)]
    public void Only_a_name_that_a_link_can_hold_is_linkable(string name, bool linkable) => Assert.Equal(linkable, VaultNames.IsLinkable(name));
}
