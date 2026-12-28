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

        for (var start = 0; start < current.Length;)
        {
            var end = current.IndexOf('\n', start);
            var next = end < 0 ? current.Length : end + 1;
            if (current.AsSpan(start, (end < 0 ? current.Length : end) - start).Trim(" \t\r").SequenceEqual(Line))
            {
                return new MergeResult(ownPart + current[start..]);
            }

            start = next;
        }

        return new MergeResult((string?)null);
    }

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
