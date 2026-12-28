using System.Text;

namespace Squirrel.Core;

public sealed record MergeResult(string? Content)
{
    public bool Yours => Content is null;
}

public sealed record VaultNote(string NodeType, string NodeId, string Folder, string Name, string OwnPart)
{
    public const string Line = "%% Squirrel writes everything above this line. What you write below it stays. %%";
    private const string NewUserPart = Line + "\n\n## My notes\n\n";

    public static MergeResult Merge(string? current, string ownPart)
    {
        if (current is null)
        {
            return new MergeResult(ownPart + NewUserPart);
        }

        var bytes = Encoding.UTF8.GetBytes(current);
        var start = LineStart(bytes);
        return new MergeResult(start < 0 ? null : ownPart + Encoding.UTF8.GetString(bytes.AsSpan(start)));
    }

    public static int LineStart(ReadOnlySpan<byte> file)
    {
        var line = Encoding.UTF8.GetBytes(Line);
        for (var start = 0; start < file.Length;)
        {
            var length = file[start..].IndexOf((byte)'\n');
            var end = length < 0 ? file.Length : start + length;
            if (file[start..end].Trim(" \t\r"u8).SequenceEqual(line))
            {
                return start;
            }

            start = end + 1;
        }

        return -1;
    }

    public static bool UserWrote(ReadOnlySpan<byte> fromLine) =>
        Encoding.UTF8.GetString(fromLine).Split('\n').Skip(1).Select(l => l.Trim(' ', '\t', '\r')).Any(l => l.Length > 0 && l != "## My notes");

    public static string MarkGone(string ownPart, string nodeType)
    {
        var word = nodeType == VaultNodes.Entity ? "name" : nodeType;
        var sentence = $"> Squirrel no longer has this {word}. It keeps this note because you wrote in it.\n";
        var part = ownPart.Replace("\r\n", "\n");
        var close = part.StartsWith("---\n", StringComparison.Ordinal) ? part.IndexOf("\n---\n", 3, StringComparison.Ordinal) : -1;
        var text = close < 0 ? 0 : close + "\n---\n".Length;
        return part.AsSpan(text).StartsWith(sentence) ? part : part.Insert(text, sentence + "\n");
    }
}
