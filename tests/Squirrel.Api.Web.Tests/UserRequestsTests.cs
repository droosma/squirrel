using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

public sealed class UserRequestsTests
{
    private static readonly ItemOwner First = new("github", "1");
    private static readonly ItemOwner Second = new("github", "2");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_second_close_waits_until_the_first_one_is_disposed()
    {
        var requests = new UserRequests();
        var first = await requests.CloseAsync(First, default);

        var second = requests.CloseAsync(Second, default);

        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(200)));
        Assert.Null(requests.Enter(First));
        first.Dispose();
        using var closed = await second.WaitAsync(Limit);
        Assert.Null(requests.Enter(Second));
        Assert.NotNull(requests.Enter(First));
    }

    [Fact]
    public async Task A_cancelled_wait_lets_the_user_in_again_and_gives_up_the_turn()
    {
        var requests = new UserRequests();
        using var running = requests.Enter(First);
        using var cancel = new CancellationTokenSource();
        var waiting = requests.CloseAsync(First, cancel.Token);
        Assert.False(waiting.IsCompleted);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        using var entry = requests.Enter(First);
        Assert.NotNull(entry);
        using var closed = await requests.CloseAsync(Second, default).WaitAsync(Limit);
    }
}
