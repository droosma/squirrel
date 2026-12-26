namespace Squirrel.Api.Web;

/// <summary>
/// D121: the web host has no root. It asks the root unit of the self-hosted server for a fixed action with an empty file of
/// that name in <c>Requests:Folder</c>.
/// </summary>
public static class RootRequest
{
    private const string DefaultFolder = "/var/lib/squirrel/requests";

    public static string Folder(IConfiguration config) => config["Requests:Folder"] is { Length: > 0 } path ? path : DefaultFolder;

    /// <summary>Leaves the file <paramref name="name"/>. Without the folder (no such server) it does nothing and returns false.</summary>
    public static bool Leave(IConfiguration config, string name, ILogger logger)
    {
        var folder = Folder(config);
        if (!Directory.Exists(folder))
        {
            return false;
        }

        try
        {
            File.Create(Path.Combine(folder, name)).Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Cannot leave the request {Name} in {Folder}.", name, folder);
            return false;
        }
    }
}
