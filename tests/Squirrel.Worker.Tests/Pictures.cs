using System.Diagnostics;
using System.Text.Json;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>The ffmpeg of the tests of the screen reader: <c>SQUIRREL_TEST_FFMPEG</c>, else <c>ffmpeg</c> on the path. CI has it and never skips.</summary>
internal static class Ffmpeg
{
    public static string? Path { get; } = Find();

    private static string? Find()
    {
        var path = Environment.GetEnvironmentVariable("SQUIRREL_TEST_FFMPEG") is { Length: > 0 } set ? set : "ffmpeg";
        try
        {
            Run(path, "-version");
            return path;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    public static void Make(params string[] arguments) => Run(Path!, ["-hide_banner", "-loglevel", "error", "-y", .. arguments]);

    /// <summary>The pixels of a picture as RGB, and its size.</summary>
    public static (int Width, int Height, byte[] Rgb) Decode(byte[] jpeg)
    {
        var file = System.IO.Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, jpeg);
            var ppm = Run(Path!, "-hide_banner", "-loglevel", "error", "-f", "image2", "-i", file, "-f", "image2pipe", "-c:v", "ppm", "-");
            var at = 0;
            string Token()
            {
                while (char.IsWhiteSpace((char)ppm[at]))
                {
                    at++;
                }

                var start = at;
                while (!char.IsWhiteSpace((char)ppm[at]))
                {
                    at++;
                }

                return System.Text.Encoding.ASCII.GetString(ppm, start, at - start);
            }

            Token();
            var (width, height) = (int.Parse(Token()), int.Parse(Token()));
            Token();
            return (width, height, ppm[(at + 1)..]);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>The colours of the tiles of a contact sheet of 3 by 3, in reading order: "red", "green", "blue" or nothing for an empty tile.</summary>
    public static IEnumerable<string> Tiles(byte[] sheet)
    {
        var (width, height, rgb) = Decode(sheet);
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
            {
                var at = ((height * (2 * row + 1) / 6 * width) + (width * (2 * column + 1) / 6)) * 3;
                var (r, g, b) = (rgb[at], rgb[at + 1], rgb[at + 2]);
                if (Math.Max(r, Math.Max(g, b)) > 100)
                {
                    yield return r > g && r > b ? "red" : g > b ? "green" : "blue";
                }
            }
        }
    }

    private static byte[] Run(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        return process.ExitCode == 0 ? output.ToArray() : throw new InvalidOperationException($"{file}: {error.Result}");
    }
}

internal sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (Ffmpeg.Path is null && Environment.GetEnvironmentVariable("CI") != "true")
        {
            Skip = "ffmpeg is not installed.";
        }
    }
}

/// <summary>Runs only with <c>SQUIRREL_REAL_CLAUDE=1</c>: it calls the logged-in Claude Code and uses the plan.</summary>
internal sealed class RealClaudeFactAttribute : FactAttribute
{
    public RealClaudeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SQUIRREL_REAL_CLAUDE") != "1")
        {
            Skip = "Set SQUIRREL_REAL_CLAUDE=1 to call the real Claude Code.";
        }
    }
}

/// <summary>A Claude Code that reads the message with the pictures and answers from them.</summary>
internal sealed class PictureClaude(Func<IReadOnlyList<byte[]>, ClaudeCliResult> answer) : IClaudeCli
{
    public List<(IReadOnlyList<string> Arguments, string Text, IReadOnlyList<byte[]> Pictures)> Calls { get; } = [];

    public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var message = JsonDocument.Parse(stdin);
        var content = message.RootElement.GetProperty("message").GetProperty("content").EnumerateArray().ToList();
        var pictures = content.Skip(1).Select(c => c.GetProperty("source").GetProperty("data").GetBytesFromBase64()).ToList();
        Calls.Add((arguments, content[0].GetProperty("text").GetString()!, pictures));
        return Task.FromResult(answer(pictures));
    }

    public static ClaudeCliResult Answer(string headline, params (string Name, string Maker, string Said, string Rating)[] things) =>
        new(0, """{"type":"system","subtype":"init"}""" + "\n" + JsonSerializer.Serialize(new
        {
            type = "result",
            is_error = false,
            result = "",
            structured_output = new { headline, things = things.Select(t => new { name = t.Name, maker = t.Maker, said = t.Said, rating = t.Rating }) },
        }), "");
}
