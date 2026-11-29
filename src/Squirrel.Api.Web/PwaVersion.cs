using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.FileProviders;

namespace Squirrel.Api.Web;

/// <summary>
/// The PWA version (D44): a SHA-256 over every file in the PWA root (path and content, ordinal path order), first 12 hex characters.
/// GET /sw.js serves web/sw.js with the version in place of <see cref="Placeholder"/>, so a change to any served file
/// makes sw.js byte-different and the browser installs the new service worker. Computed once at startup: restart the host after a change.
/// </summary>
public static class PwaVersion
{
    public const string Placeholder = "__SQUIRREL_VERSION__";
    private const string ServiceWorker = "sw.js";

    public static string Compute(IFileProvider files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, file) in Files(files, "").OrderBy(entry => entry.Path, StringComparer.Ordinal))
        {
            using var stream = file.CreateReadStream();
            using var content = new MemoryStream();
            stream.CopyTo(content);
            // Path and length first, so the boundary between two files is unambiguous.
            hash.AppendData(Encoding.UTF8.GetBytes($"{path}\n{content.Length}\n"));
            hash.AppendData(content.GetBuffer(), 0, (int)content.Length);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    /// <summary>GET /sw.js (version embedded, Cache-Control: no-cache) and GET /version.json ({"version":"..."}).</summary>
    public static void MapSquirrelPwa(this WebApplication app, IFileProvider files)
    {
        var version = Compute(files);
        app.MapGet("/version.json", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Json(new { version });
        });

        var serviceWorker = files.GetFileInfo(ServiceWorker);
        if (!serviceWorker.Exists)
        {
            return;
        }

        using var reader = new StreamReader(serviceWorker.CreateReadStream());
        var body = Encoding.UTF8.GetBytes(reader.ReadToEnd().Replace(Placeholder, version, StringComparison.Ordinal));
        app.MapGet("/" + ServiceWorker, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Bytes(body, "text/javascript");
        });
    }

    private static IEnumerable<(string Path, IFileInfo File)> Files(IFileProvider files, string directory)
    {
        foreach (var entry in files.GetDirectoryContents(directory))
        {
            var path = directory.Length == 0 ? entry.Name : $"{directory}/{entry.Name}";
            if (entry.IsDirectory)
            {
                foreach (var nested in Files(files, path))
                {
                    yield return nested;
                }
            }
            else
            {
                yield return (path, entry);
            }
        }
    }
}
