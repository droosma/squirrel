using System.Text.Json;
using System.Text.Json.Serialization;

namespace Squirrel.Worker;

public sealed record ExtractionCase(string Url, string? Why = null, string? Article = null, IReadOnlyList<string>? Learnings = null,
    IReadOnlyList<IReadOnlyList<string>>? Together = null, IReadOnlyList<IReadOnlyList<string>>? Apart = null, IReadOnlyList<string>? Tools = null,
    IReadOnlyList<string>? Repositories = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? Extracts = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Things = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? Same = null)
{
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    [JsonIgnore]
    public string Name { get; init; } = "";

    public static IReadOnlyList<ExtractionCase> Load(string folder)
    {
        var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json").Order(StringComparer.Ordinal).ToList() : [];
        return files.Count > 0 ? files.Select(Read).ToList() : throw new TryCommand.Refused($"There is no case in {folder}.");
    }

    private static ExtractionCase Read(string file)
    {
        var name = Path.GetFileName(file);
        ExtractionCase? read;
        try
        {
            read = JsonSerializer.Deserialize<ExtractionCase>(File.ReadAllText(file), Strict);
        }
        catch (JsonException ex)
        {
            throw new TryCommand.Refused($"The case file {name} is not right: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(read?.Url))
        {
            throw new TryCommand.Refused($"The case file {name} has no url.");
        }

        if ((read.Together ?? []).Concat(read.Apart ?? []).Any(pair => pair is not { Count: 2 }))
        {
            throw new TryCommand.Refused($"The case file {name} is not right: each entry of together and apart has two texts.");
        }

        if (read.Extracts?.Values.Any(entries => entries is null) == true)
        {
            throw new TryCommand.Refused($"The case file {name} is not right: each kind of extracts has a list.");
        }

        if (read.Things?.Values.Any(names => names is null) == true)
        {
            throw new TryCommand.Refused($"The case file {name} is not right: each kind of things has a list.");
        }

        var names = (read.Tools ?? []).Concat((read.Things?.Values ?? []).SelectMany(n => n)).ToHashSet(StringComparer.Ordinal);
        if (read.Same?.Any(s => !names.Contains(s.Key) || s.Value is null) == true)
        {
            throw new TryCommand.Refused($"The case file {name} is not right: each entry of same is a name of tools or things, with a list of other names.");
        }

        return read with { Name = Path.GetFileNameWithoutExtension(file) };
    }
}
