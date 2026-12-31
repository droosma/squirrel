namespace Squirrel.Tests;

public class EventOrdersTests
{
    private sealed class Counter : IAsyncDisposable
    {
        public int Value;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static readonly OrderEvent<Counter>[] Events =
    [
        new("add", c => Task.FromResult(++c.Value > 0)),
        new("clear", c =>
        {
            c.Value = 0;
            return Task.FromResult(true);
        }),
        new("idle", _ => Task.FromResult(true)),
        new("never", _ => Task.FromResult(false)),
    ];

    private static Task CheckAsync(IEnumerable<int> numbers, Func<Counter, Task>? atEnd = null) =>
        EventOrders.CheckAsync(() => Task.FromResult(new Counter()), Events, 30, c =>
        {
            RuleBrokenException.Unless(c.Value < 3, "BelowThree");
            return Task.CompletedTask;
        }, atEnd, numbers);

    [Fact]
    public async Task A_failure_is_cut_to_the_events_that_it_needs_and_its_number_gives_it_again()
    {
        var first = await Assert.ThrowsAsync<OrderFailedException>(() => CheckAsync(Enumerable.Range(1, 100)));

        Assert.Equal(["add", "add", "add"], first.Order);
        Assert.Contains($"SQUIRREL_ORDER={first.Number}.", first.Message);
        var again = await Assert.ThrowsAsync<OrderFailedException>(() => CheckAsync([first.Number]));
        Assert.Equal(first.Message, again.Message);
    }

    private static Task CheckFixedAsync(string[] order, Func<Counter, Task>? atEnd = null) =>
        EventOrders.CheckFixedAsync(() => Task.FromResult(new Counter()), Events, order, c =>
        {
            RuleBrokenException.Unless(c.Value < 3, "BelowThree");
            return Task.CompletedTask;
        }, atEnd);

    [Fact]
    public async Task A_fixed_order_checks_the_rules_after_each_event_and_at_the_end()
    {
        await CheckFixedAsync(["add", "add", "clear", "add"]);

        var after = await Assert.ThrowsAsync<RuleBrokenException>(() => CheckFixedAsync(["add", "add", "add", "clear"]));
        Assert.Equal("BelowThree", after.Rule);
        var end = await Assert.ThrowsAsync<RuleBrokenException>(
            () => CheckFixedAsync(["add"], _ => throw new RuleBrokenException("EndsAtZero")));
        Assert.Equal("EndsAtZero", end.Rule);
    }

    [Fact]
    public async Task A_fixed_order_fails_for_an_event_that_cannot_happen_or_has_no_event()
    {
        var never = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => CheckFixedAsync(["never"]));
        Assert.Contains("'never' cannot happen now", never.Message);
        var unknown = await Assert.ThrowsAsync<ArgumentException>(() => CheckFixedAsync(["jump"]));
        Assert.Contains("'jump'", unknown.Message);
    }

    [Fact]
    public async Task A_rule_at_the_end_fails_the_order_too()
    {
        var failure = await Assert.ThrowsAsync<OrderFailedException>(() => EventOrders.CheckAsync(
            () => Task.FromResult(new Counter()), Events, 30, _ => Task.CompletedTask,
            c => c.Value == 0 ? Task.CompletedTask : throw new RuleBrokenException("EndsAtZero"), [1, 2, 3]));

        Assert.Equal(["add"], failure.Order);
    }

    [Fact]
    public async Task Orders_side_by_side_report_the_lowest_number_that_fails()
    {
        var higherFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var made = 0;
        OrderEvent<Counter>[] events =
        [
            new("fail", async c =>
            {
                // The world of the first order fails only after the second one did.
                if (c.Value == 1)
                {
                    await higherFailed.Task;
                }
                else
                {
                    higherFailed.TrySetResult();
                }

                throw new RuleBrokenException("Never");
            }),
        ];

        var failure = await Assert.ThrowsAsync<OrderFailedException>(() => EventOrders.CheckAsync(
            () => Task.FromResult(new Counter { Value = Interlocked.Increment(ref made) }), events, 1, _ => Task.CompletedTask,
            numbers: [1, 2], atOnce: 2));

        Assert.Equal(1, failure.Number);
    }

    private sealed class BrokenWorld : IAsyncDisposable
    {
        public bool Broke;

        public ValueTask DisposeAsync() =>
            Broke ? throw new InvalidOperationException("The world does not close.") : ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_world_that_cannot_close_keeps_the_first_failure()
    {
        OrderEvent<BrokenWorld>[] events =
        [
            new("fail", w =>
            {
                w.Broke = true;
                throw new HttpRequestException("The queue is gone.");
            }),
        ];

        var failure = await Assert.ThrowsAsync<OrderFailedException>(() => EventOrders.CheckAsync(
            () => Task.FromResult(new BrokenWorld()), events, 3, _ => Task.CompletedTask, numbers: [7]));

        Assert.Equal(7, failure.Number);
        Assert.Equal(["fail"], failure.Order);
        Assert.IsType<HttpRequestException>(failure.InnerException);
    }

    [Fact]
    public async Task A_world_that_cannot_close_fails_the_order_with_its_number()
    {
        OrderEvent<BrokenWorld>[] events = [new("pass", w => Task.FromResult(w.Broke = true))];

        var failure = await Assert.ThrowsAsync<OrderFailedException>(() => EventOrders.CheckAsync(
            () => Task.FromResult(new BrokenWorld()), events, 3, _ => Task.CompletedTask, numbers: [7]));

        Assert.Equal(7, failure.Number);
        Assert.Equal(["pass"], failure.Order);
        Assert.IsType<InvalidOperationException>(failure.InnerException);
    }
}
