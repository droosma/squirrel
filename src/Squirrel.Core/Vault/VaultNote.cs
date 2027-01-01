using System.Text;

namespace Squirrel.Core;

public sealed record VaultName(VaultNode Node, string Folder, string Name);

public sealed record VaultNote(string NodeType, string NodeId, string Folder, string Name, string OwnPart)
{
    public const string Line = "%% Squirrel writes everything above this line. What you write below it stays. %%";
    private const string NewUserPart = Line + "\n\n## My notes\n\n";

    public static string New(string ownPart) => ownPart + NewUserPart;

    public static byte[]? Merge(ReadOnlySpan<byte> current, string ownPart)
    {
        var start = LineStart(current);
        return start < 0 ? null : [.. Encoding.UTF8.GetBytes(ownPart), .. current[start..]];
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

    public static (string? Kind, string? Id) Identity(ReadOnlySpan<byte> file)
    {
        var lines = Encoding.UTF8.GetString(file).Split('\n').Select(l => l.Trim(' ', '\t', '\r', '\uFEFF')).ToList();
        var close = lines.Count > 0 && lines[0] == "---" ? lines.IndexOf("---", 1) : -1;
        string? Property(string name) => lines.Take(Math.Max(close, 0)).FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.Ordinal))
            is { } line ? line[(name.Length + 1)..].Trim(' ', '\t', '"', '\'') : null;

        return (Property("squirrel"), Property("squirrel_id"));
    }

    public static bool UserWrote(ReadOnlySpan<byte> fromLine) =>
        Encoding.UTF8.GetString(fromLine).Split('\n').Skip(1).Select(l => l.Trim(' ', '\t', '\r')).Any(l => l.Length > 0 && l != "## My notes");

    public static string MarkGone(string ownPart, string nodeType)
    {
        var word = nodeType switch
        {
            VaultNodes.Entity => "name",
            VaultNodes.Home => "start page",
            _ => nodeType,
        };
        var sentence = $"> Squirrel no longer has this {word}. It keeps this note because you wrote in it.\n";
        var part = ownPart.Replace("\r\n", "\n");
        var close = part.StartsWith("---\n", StringComparison.Ordinal) ? part.IndexOf("\n---\n", 3, StringComparison.Ordinal) : -1;
        var text = close < 0 ? 0 : close + "\n---\n".Length;
        return part.AsSpan(text).StartsWith(sentence) ? part : part.Insert(text, sentence + "\n");
    }
}
