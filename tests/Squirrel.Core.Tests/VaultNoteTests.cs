namespace Squirrel.Core.Tests;

public sealed class VaultNoteTests
{
    private const string Own = "---\nsquirrel: link\n---\nnew\n\n";

    [Fact]
    public void A_new_note_has_the_own_part_the_line_and_an_empty_My_notes()
    {
        var result = VaultNote.Merge(null, Own);

        Assert.False(result.Yours);
        Assert.Equal(Own + VaultNote.Line + "\n\n## My notes\n\n", result.Content);
    }

    [Theory]
    [InlineData(VaultNote.Line + "\n\n## My notes\n\nmine\n")]
    [InlineData(VaultNote.Line + "\r\n\r\nfrom an editor on Windows\r\n")]
    [InlineData("  \t" + VaultNote.Line + "  \r\n\ttrailing \t\r\n\r\n")]
    [InlineData(VaultNote.Line)]
    [InlineData(VaultNote.Line + "\nfirst\n" + VaultNote.Line + "\nsecond")]
    public void Everything_from_the_first_line_on_stays_byte_for_byte_and_all_above_it_is_replaced(string below)
    {
        var result = VaultNote.Merge("old\r\nthe user changed this\n" + below, Own);

        Assert.Equal(Own + below, result.Content);
    }

    [Theory]
    [InlineData("")]
    [InlineData("---\nsquirrel: link\n---\nall mine\n")]
    [InlineData("quoting " + VaultNote.Line + "\n")]
    public void A_file_without_the_line_is_yours_and_nothing_is_written(string current)
    {
        var result = VaultNote.Merge(current, Own);

        Assert.True(result.Yours);
        Assert.Null(result.Content);
    }
}
