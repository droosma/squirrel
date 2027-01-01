using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

/// <summary>D129: the web host asks for the speech model only when media is on, needs it and lacks it.</summary>
public sealed class SpeechModelRequestTests : IDisposable
{
    private readonly TempFolder folderFolder = new("speech");
    private string folder => folderFolder.FullName;

    public void Dispose() => folderFolder.Dispose();

    [Theory]
    [InlineData("true", null, false, true)]
    [InlineData("true", "whisper", false, true)]
    [InlineData("true", null, true, false)]
    [InlineData("true", "azure-speech", false, false)]
    [InlineData("false", null, false, false)]
    [InlineData(null, null, false, false)]
    public void Leaves_the_request(string? enabled, string? transcriber, bool model, bool asked)
    {
        var path = Path.Combine(folder, "model.bin");
        if (model)
        {
            File.WriteAllText(path, "model");
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Media:Enabled"] = enabled,
            ["Media:Transcriber"] = transcriber,
            ["Media:WhisperModelPath"] = path,
            ["Requests:Folder"] = folder,
        }).Build();

        SpeechModelRequest.Leave(config, NullLogger.Instance);

        Assert.Equal(asked, File.Exists(Path.Combine(folder, "whisper-model")));
    }
}
