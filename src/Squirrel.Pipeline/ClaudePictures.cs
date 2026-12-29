using System.Text.Json;
using System.Text.Json.Nodes;

namespace Squirrel.Pipeline;

/// <summary>A call of Claude Code with pictures in the message (docs/pipeline-contract.md "Claude Code call"): stream-json in and out, no tools.</summary>
public static class ClaudePictures
{
    public static IReadOnlyList<string> Arguments(string model, string schema, string systemPrompt)
    {
        var arguments = new List<string>
        {
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--json-schema", schema,
            "--system-prompt", systemPrompt,
            "--tools", "",
            "--permission-mode", "dontAsk",
            "--permission-prompts", "none",
            "--setting-sources", "",
            "--strict-mcp-config",
            "--disable-slash-commands",
            "--no-session-persistence",
        };
        if (model.Length > 0)
        {
            arguments.AddRange(["--model", model]);
        }

        return arguments;
    }

    /// <summary>The one line of standard input: a user message with the text and then the JPEG pictures.</summary>
    public static string Message(string text, IReadOnlyList<byte[]> pictures)
    {
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        foreach (var picture in pictures)
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "image/jpeg", ["data"] = Convert.ToBase64String(picture) },
            });
        }

        return new JsonObject { ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = content } }.ToJsonString() + "\n";
    }

    /// <summary>The <c>result</c> line of the stream as the output of a plain JSON call. Without one, only what is no event of the stream stays, for the error.</summary>
    public static ClaudeCliResult Result(ClaudeCliResult output)
    {
        var rest = new List<string>();
        foreach (var line in output.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String && type.GetString() == "result")
                {
                    return output with { Stdout = line };
                }
            }
            catch (JsonException)
            {
                rest.Add(line);
            }
        }

        return output with { Stdout = string.Join('\n', rest) };
    }
}
