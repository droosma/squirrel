using System.Globalization;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>The kind <c>warnings</c>, which exists only in the tests, next to the shipped kinds that have no call of their own.</summary>
internal static class Warnings
{
    public const string Step = "extracts.warnings";

    public static ExtractKinds WithoutCall { get; } = new(
        [.. ExtractKinds.Default.All.Where(k => ItemExtracts.OwnKinds(ExtractKinds.Default, PromptFile.LoadAll()).All(own => own.Kind != k))]);

    public static ExtractKinds Kinds(bool inResearch = false) =>
        new([.. WithoutCall.All, new ExtractKind("warnings", "Warnings", "warnings", 2, inResearch)]);

    public static string Prompt(int version = 1) =>
        """
        ---
        version: VERSION
        older: none
        model: default
        kind: warnings
        ---
        # System
        List at most {limit} warnings of the page.
        # Request
        List them.
        # Schema
        {"type":"object","properties":{"entries":{"type":"array"}},"required":["entries"]}
        """.Replace("VERSION", version.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    public static IReadOnlyDictionary<string, PromptFile> Prompts(int version = 1)
    {
        var contents = PromptFileTests.Contents();
        contents[Step] = Prompt(version);
        return PromptFile.Read(contents);
    }
}
