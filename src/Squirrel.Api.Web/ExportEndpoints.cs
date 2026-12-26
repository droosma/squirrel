using Squirrel.Core;

namespace Squirrel.Api.Web;

public sealed record ExportView(string Id, string State, long? Size, string? Message);

/// <summary>/api/export (docs/capture-contract.md, v21; D882). The host maps the routes behind the admin guard.</summary>
public sealed class ExportEndpoints(Transfer transfer, TimeProvider time, ILogger<ExportEndpoints> logger)
{
    public const int MinPasswordCharacters = 12;

    private readonly SemaphoreSlim gate = new(1, 1);

    private string IdFile => Path.Combine(transfer.Folder, "export-id");

    public async Task<EndpointResult> PostAsync(CallerIdentity caller, string body)
    {
        if (SetupUnlock.TextProperty(body, "password") is not { } password)
        {
            return Transfer.Error(400, "invalid-body", "The body must be a JSON object with a text \"password\".");
        }

        if (!Transfer.IsPassword(password, MinPasswordCharacters))
        {
            return Transfer.Error(400, "invalid-password",
                $"The password must have {MinPasswordCharacters} to {Transfer.MaxPasswordLength} characters and no line break or other control character.");
        }

        await gate.WaitAsync();
        try
        {
            if (!transfer.Supported)
            {
                return NotSupported();
            }

            if (transfer.IsRunning(Transfer.Export))
            {
                return Transfer.Error(409, "export-running", "An export already runs.");
            }

            var id = Guid.NewGuid().ToString("N");
            transfer.Delete(transfer.FileOf(Transfer.Export));
            await File.WriteAllTextAsync(IdFile, id);
            if (!await transfer.RequestAsync(Transfer.Export, password))
            {
                return NotSupported();
            }

            logger.LogInformation("{Provider}:{UserId} asked for an export.", caller.Provider, caller.UserId);
            return new EndpointResult(202, new { id, state = "running" });
        }
        finally
        {
            gate.Release();
        }
    }

    public EndpointResult Get() => View() is { } view ? new EndpointResult(200, view) : NoExport();

    private ExportView? View()
    {
        if (!File.Exists(IdFile) || transfer.State(Transfer.Export) is not { } state)
        {
            return null;
        }

        var id = File.ReadAllText(IdFile);
        return state.State switch
        {
            "running" => new ExportView(id, "running", null, null),
            "failed" => new ExportView(id, "failed", null, state.Message),
            "ready" when Ready() is { } file => new ExportView(id, "ready", file.Length, null),
            _ => null,
        };
    }

    private FileInfo? Ready()
    {
        var file = new FileInfo(transfer.FileOf(Transfer.Export));
        if (!file.Exists)
        {
            return null;
        }

        if (!transfer.IsOlderThan(file.FullName, Transfer.ExportLifetime))
        {
            return file;
        }

        transfer.Delete(file.FullName);
        return null;
    }

    /// <summary>GET /api/export/file. The file is deleted once all of it is written to the response.</summary>
    public async Task DownloadAsync(HttpContext context)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        // A link on another site must not use up the export.
        if (context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
        {
            await WriteAsync(context, Transfer.Error(403, "forbidden-origin", "The download must start on this site."));
            return;
        }

        var (id, file) = await OpenAsync();
        if (file is null)
        {
            await WriteAsync(context, NoExport());
            return;
        }

        var name = $"squirrel-{time.GetUtcNow():yyyyMMdd-HHmmss}.squirrel";
        await using (file)
        {
            response.ContentType = "application/octet-stream";
            response.ContentLength = file.Length;
            response.Headers.ContentDisposition = $"attachment; filename=\"{name}\"";
            // nginx would take the whole file at once, and the server would delete it before the browser has it.
            response.Headers["X-Accel-Buffering"] = "no";
            await file.CopyToAsync(response.Body, context.RequestAborted);
            await response.Body.FlushAsync(context.RequestAborted);
        }

        if (!context.RequestAborted.IsCancellationRequested)
        {
            await DeleteAsync(id);
        }
    }

    private async Task<(string Id, FileStream? File)> OpenAsync()
    {
        await gate.WaitAsync();
        try
        {
            return View() is { State: "ready" } view
                ? (view.Id, new FileStream(transfer.FileOf(Transfer.Export), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                : ("", null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Deletes the export <paramref name="id"/>. A newer export has the same path and stays.</summary>
    private async Task DeleteAsync(string id)
    {
        await gate.WaitAsync();
        try
        {
            if (File.ReadAllText(IdFile) == id)
            {
                transfer.Delete(transfer.FileOf(Transfer.Export));
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static Task WriteAsync(HttpContext context, EndpointResult result)
    {
        context.Response.StatusCode = result.StatusCode;
        return context.Response.WriteAsJsonAsync(result.Body, result.Body!.GetType(), SquirrelJson.Options);
    }

    private static EndpointResult NoExport() => Transfer.Error(404, "no-export", "There is no export.");

    private static EndpointResult NotSupported() => Transfer.Error(503, "not-supported", "This server cannot make an export from the app.");
}
