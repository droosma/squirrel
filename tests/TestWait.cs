/// <summary>The one time after which a wait of a test counts as a hang. A test in which the length of a time is the subject keeps its own.</summary>
internal static class TestWait
{
    public static readonly TimeSpan Hang = TimeSpan.FromSeconds(60);

    public static CancellationTokenSource Limit() => new(Hang);

    public static Task UntilAsync(Func<bool> done) => UntilAsync(() => Task.FromResult(done()));

    public static async Task UntilAsync(Func<Task<bool>> done)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!await done())
        {
            if (waited.Elapsed > Hang)
            {
                throw new TimeoutException($"The wait did not end in {Hang}.");
            }

            await Task.Delay(10);
        }
    }
}
