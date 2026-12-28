using System.Globalization;

namespace Squirrel.Worker;

public sealed record ScoreRow(string Version, int Runs, int Found, int Expected, int Unexpected, int Calls, int Characters)
{
    private double Share => (double)Found / Expected;

    private double UnexpectedPerRun => (double)Unexpected / Runs;

    public string Text => string.Create(CultureInfo.InvariantCulture,
        $"{100L * Found / Math.Max(1, Expected)}% found ({Found} of {Expected}), {UnexpectedPerRun:0.#} not expected per run");

    public string Line => $"| {Version} | {Runs} | {Found} | {Expected} | {Unexpected} | {Calls} | {Characters} |";

    public string Against(ScoreRow last)
    {
        var found = Share.CompareTo(last.Share);
        var unexpected = last.UnexpectedPerRun.CompareTo(UnexpectedPerRun);
        return (found, unexpected) switch
        {
            (0, 0) => "the same",
            ( >= 0, >= 0) => "better",
            ( <= 0, <= 0) => "worse",
            _ => "mixed",
        };
    }

    public static ScoreRow? Last(string file) => File.Exists(file) ? File.ReadLines(file).Select(Parse).OfType<ScoreRow>().LastOrDefault() : null;

    private static ScoreRow? Parse(string line)
    {
        var cells = line.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var numbers = cells.Skip(1).Select(c => int.TryParse(c, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1).ToList();
        return numbers.Count == 6 && numbers.All(n => n >= 0) && numbers[0] > 0 && numbers[2] > 0
            ? new ScoreRow(cells[0], numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], numbers[5])
            : null;
    }
}
