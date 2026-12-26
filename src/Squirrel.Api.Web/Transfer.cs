using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>The free space of the file system of a folder.</summary>
public class TransferDisk
{
    public virtual long FreeBytes(string folder) => new DriveInfo(folder).AvailableFreeSpace;
}

/// <summary>What root wrote about the last export or import.</summary>
public sealed record TransferState(string State, string? Message, int? Items, int? Users, int Pid, long Start);

/// <summary>
/// The files of export and import in the browser (D882): the folder of the web host, in which the password and the files wait,
/// and the state files that root writes outside it.
/// </summary>
public sealed class Transfer(IConfiguration config, TimeProvider time, ILogger<Transfer> logger)
{
    public const string Export = "export";
    public const string Import = "import";
    public const int MaxPasswordLength = 1024;
    public static readonly TimeSpan ExportLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan UploadLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan PasswordLifetime = TimeSpan.FromMinutes(5);

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public string Folder => config["Transfer:Folder"] is { Length: > 0 } path ? path : "/var/lib/squirrel/transfer";

    private string StateFolder => config["Transfer:StateFolder"] is { Length: > 0 } path ? path : "/var/lib/squirrel";

    public bool Supported => Directory.Exists(Folder) && Directory.Exists(RootRequest.Folder(config));

    public string FileOf(string kind) => Path.Combine(Folder, $"{kind}.squirrel");

    public string PasswordFile(string kind) => Path.Combine(Folder, $"{kind}-password");

    private bool Requested(string kind) => File.Exists(Path.Combine(RootRequest.Folder(config), kind));

    /// <summary>
    /// The state of the last action, or null when there was none. A request that root did not take yet is <c>running</c>, and a
    /// <c>running</c> state whose process is gone is <c>failed</c>.
    /// </summary>
    public TransferState? State(string kind)
    {
        if (Requested(kind))
        {
            return new TransferState("running", null, null, null, 0, 0);
        }

        var state = RootState.Read<TransferState>(Path.Combine(StateFolder, $"{kind}-state.json"), logger);
        return state?.State == "running" && !RootState.IsAlive(config, state.Pid, state.Start)
            ? state with { State = "failed", Message = $"The {kind} stopped before its end." }
            : state;
    }

    public bool IsRunning(string kind) => State(kind)?.State == "running";

    public bool IsOlderThan(string file, TimeSpan lifetime) => time.GetUtcNow() - File.GetLastWriteTimeUtc(file) >= lifetime;

    public static FileStream CreatePrivate(string file)
    {
        File.Delete(file);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnly;
        }

        return new FileStream(file, options);
    }

    /// <summary>Leaves the password for root and asks for the action. False when the server cannot be asked; no password stays then.</summary>
    public async Task<bool> RequestAsync(string kind, string password)
    {
        await using (var stream = CreatePrivate(PasswordFile(kind)))
        await using (var writer = new StreamWriter(stream))
        {
            await writer.WriteAsync(password + "\n");
        }

        if (RootRequest.Leave(config, kind, logger))
        {
            return true;
        }

        File.Delete(PasswordFile(kind));
        return false;
    }

    /// <summary>Deletes what waited too long: the export after an hour, an upload after a day, a password that root did not take.</summary>
    public void Sweep()
    {
        Expire(FileOf(Export), ExportLifetime);
        if (!IsRunning(Import))
        {
            Expire(FileOf(Import), UploadLifetime);
        }

        Expire(PasswordFile(Export), PasswordLifetime);
        Expire(PasswordFile(Import), PasswordLifetime);
    }

    /// <summary>The parts of uploads that a stopped web host left behind.</summary>
    public void DeleteParts()
    {
        foreach (var part in Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.part") : [])
        {
            Delete(part);
        }
    }

    private void Expire(string file, TimeSpan lifetime)
    {
        if (File.Exists(file) && IsOlderThan(file, lifetime))
        {
            Delete(file);
        }
    }

    public void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Cannot delete {File}.", file);
        }
    }

    public static bool IsPassword(string password, int minimumCharacters) =>
        password.Length <= MaxPasswordLength && password.EnumerateRunes().Count() >= minimumCharacters && !password.Any(char.IsControl);

    public static EndpointResult Error(int status, string code, string message) => new(status, new ErrorResponse(code, message));
}

/// <summary>Runs <see cref="Transfer.Sweep"/> at the start of the web host and every minute after it.</summary>
public sealed class TransferSweep(Transfer transfer, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        transfer.DeleteParts();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        do
        {
            transfer.Sweep();
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
