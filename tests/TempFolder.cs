/// <summary>A folder <c>squirrel-&lt;name&gt;-*</c> in the temporary folder. Dispose removes it with everything in it (#1283).</summary>
internal sealed class TempFolder(string name) : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    public string FullName { get; } = Directory.CreateTempSubdirectory($"squirrel-{name}-").FullName;

    public DirectoryInfo Info => new(FullName);

    public string At(string entry) => Path.Combine(FullName, entry);

    public void Dispose()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.Delete(FullName, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (waited.Elapsed >= Patience)
                {
                    throw new IOException($"The temporary folder {FullName} could not be removed: {error.Message}", error);
                }

                Thread.Sleep(50);
            }
        }
    }
}
