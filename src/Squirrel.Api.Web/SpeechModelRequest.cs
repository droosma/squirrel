using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>D121, D129: when media is on and the speech model is missing, asks the root unit of the self-hosted server to download it.</summary>
public static class SpeechModelRequest
{
    /// <summary>Leaves the empty file <c>whisper-model</c> in <c>Requests:Folder</c>. Without that folder (no such server) it does nothing.</summary>
    public static void Leave(IConfiguration config, ILogger logger)
    {
        var transcriber = config["Media:Transcriber"] is { Length: > 0 } name ? name : "whisper";
        if (bool.TryParse(config["Media:Enabled"], out var enabled)
            && SpeechModel.IsMissing(enabled, transcriber, config["Media:WhisperModelPath"] ?? "")
            && RootRequest.Leave(config, "whisper-model", logger))
        {
            logger.LogInformation("Media is on and the speech model is missing: asked for the download.");
        }
    }
}
