using System.Text.Json;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

public sealed class InstagramScreenText(IHandler inner, InstagramCaptionExtract caption, ScreenReader reader, PostMediaFolder media, IContentStore content) : IHandler
{
    public const string Tried = "screen";

    private const int MaxTitle = 80;

    public string Step => inner.Step;

    public string Name => inner.Name;

    public string Version => inner.Version;

    public string Configuration => $"{inner.Configuration}\nscreen={ScreenReader.Prompt.Version}\n{ScreenReader.Prompt.SystemText()}\nscreenSchema={ScreenReader.Prompt.Schema}{PromptFile.ModelOverrides(ScreenReader.Prompt)}";

    public IReadOnlyList<string> Inputs => inner.Inputs;

    public IReadOnlyList<string> Outputs => [.. inner.Outputs, Artifacts.Screen];

    public bool CanHandle(CaptureItem item) => inner.CanHandle(item);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var outcome = await inner.RunAsync(context, cancellationToken);
        if (outcome.Status != StepStatus.NeedsExtractor || outcome.Result is not { } result)
        {
            return outcome;
        }

        var version = ScreenReader.Prompt.Version;
        var stored = await ScreenBlocks.ReadAsync(content, context.Item.Id, cancellationToken);
        IReadOnlyList<PostBlock> blocks;
        if (stored?.Version == version)
        {
            blocks = stored.Blocks;
        }
        else
        {
            var folder = media.Create();
            try
            {
                blocks = await reader.ReadAsync(new PostSource(context.Item, token => media.DownloadAsync(context.Item, folder, token)), cancellationToken);
            }
            catch (ReaderStoppedException ex)
            {
                return StepOutcome.Stop(ex.Status, ex.Message);
            }
            catch (InvalidOperationException ex) when (ScreenReader.IsDayLimit(ex))
            {
                return StepOutcome.Stop(StepStatus.BlockedQuota, $"screen: {ex.Message}") with { StepLimit = true };
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                result["screenError"] = ex.Message;
                blocks = [];
            }
            finally
            {
                PostMediaFolder.Delete(folder);
            }
        }

        var screen = string.Join("\n\n", blocks.Select(b => b.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        result[Tried] = screen.Length > 0;
        if (screen.Length == 0)
        {
            return outcome;
        }

        var page = context.Page ?? throw new InvalidOperationException("The extract step needs a fetched page.");
        var (account, description) = caption.Read(page);
        var written = account is null ? "" : description;
        var header = $"Instagram {(InstagramReel.Url(page) is null ? "post" : "reel")}{(account is null ? "" : $" by {account}")}";
        var heading = CaptureValidator.Truncate(written.Length > 0 ? written : screen.Split('\n')[0].Split('|')[0].Trim(), MaxTitle);
        var title = account is null ? heading : $"{account}: {heading}";
        var text = $"{header}\n\n{written}{StoredText.OnScreen}{screen}";
        context.Title = title;
        context.Text = text;
        context.Set(Artifacts.Screen, JsonSerializer.Serialize(new ScreenBlocks(version, blocks), SquirrelJson.Options));
        result["title"] = title;
        result["textLength"] = text.Length;
        result["contentRef"] = Artifacts.Text;
        result["contentLength"] = text.Length;
        return StepOutcome.Done(result);
    }
}
