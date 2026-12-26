using System.Globalization;
using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>A state file that a root action writes (D121, D878): the web host only reads it.</summary>
public static class RootState
{
    /// <summary>The content of <paramref name="file"/>, or null when there is none or it cannot be read.</summary>
    public static T? Read<T>(string file, ILogger logger)
        where T : class
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file), SquirrelJson.Options) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(e, "Cannot read the state file {File}.", file);
            return null;
        }
    }

    /// <summary>True while the process that wrote a <c>running</c> state still exists: the pid and its start time.</summary>
    public static bool IsAlive(IConfiguration config, int pid, long start)
    {
        var proc = config["Update:ProcFolder"] is { Length: > 0 } path ? path : "/proc";
        try
        {
            var stat = File.ReadAllText(Path.Combine(proc, pid.ToString(CultureInfo.InvariantCulture), "stat"));
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 19 && fields[19] == start.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
