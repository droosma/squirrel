using System.Globalization;
using System.Text;

namespace Squirrel.Tests;

/// <summary>One event of a model and its action on the real code. The action gives false when the event cannot happen now.</summary>
public sealed record OrderEvent<TWorld>(string Name, Func<TWorld, Task<bool>> Run);

/// <summary>A rule of a model that the real code broke.</summary>
public sealed class RuleBrokenException(string rule, string detail = "") : Exception($"Rule {rule} is broken. {detail}".TrimEnd())
{
    public string Rule { get; } = rule;

    public static void Unless(bool holds, string rule, string detail = "")
    {
        if (!holds)
        {
            throw new RuleBrokenException(rule, detail);
        }
    }
}

public sealed class OrderFailedException(int number, IReadOnlyList<string> order, Exception cause)
    : Exception(Describe(number, order, cause), cause)
{
    public int Number { get; } = number;

    public IReadOnlyList<string> Order { get; } = order;

    private static string Describe(int number, IReadOnlyList<string> order, Exception cause)
    {
        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"Order {number} fails: {cause.Message}")
            .AppendLine(CultureInfo.InvariantCulture, $"Run it again with {EventOrders.OnlyVariable}={number}.")
            .AppendLine(CultureInfo.InvariantCulture, $"The shortest order has {order.Count} events:");
        for (var i = 0; i < order.Count; i++)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {i + 1}. {order[i]}");
        }

        return text.ToString();
    }
}

/// <summary>
/// Runs random orders of the events of a model against the real code and checks the rules of the model after each event.
/// An order comes from its number only, so a failure can be run again. SQUIRREL_ORDERS sets how many numbers run,
/// SQUIRREL_ORDER runs one number.
/// </summary>
public static class EventOrders
{
    public const string CountVariable = "SQUIRREL_ORDERS";
    public const string OnlyVariable = "SQUIRREL_ORDER";

    private static readonly TimeSpan LongestEvent = TimeSpan.FromSeconds(60);

    private static IEnumerable<int> Numbers =>
        Read(OnlyVariable) is { } only ? [only] : Enumerable.Range(1, Read(CountVariable) ?? 200);

    private static int? Read(string variable) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), CultureInfo.InvariantCulture, out var value) ? value : null;

    public static async Task CheckAsync<TWorld>(Func<Task<TWorld>> create, IReadOnlyList<OrderEvent<TWorld>> events, int length,
        Func<TWorld, Task> rules, Func<TWorld, Task>? atEnd = null, IEnumerable<int>? numbers = null)
        where TWorld : IAsyncDisposable
    {
        foreach (var number in numbers ?? Numbers)
        {
            var random = new Random(number);
            var order = Enumerable.Range(0, length).Select(_ => events[random.Next(events.Count)]).ToList();
            if (await FailureAsync(order) is not { } failure)
            {
                continue;
            }

            var shortest = await ShortenAsync(failure);
            throw new OrderFailedException(number, [.. shortest.Order.Select(e => e.Name)], shortest.Cause);
        }

        async Task<(List<OrderEvent<TWorld>> Order, Exception Cause)?> FailureAsync(List<OrderEvent<TWorld>> order)
        {
            var world = await create();
            var done = new List<OrderEvent<TWorld>>();
            (List<OrderEvent<TWorld>> Order, Exception Cause)? failure = null;
            try
            {
                foreach (var next in order)
                {
                    done.Add(next);
                    if (await next.Run(world).WaitAsync(LongestEvent))
                    {
                        await rules(world);
                    }
                    else
                    {
                        done.RemoveAt(done.Count - 1);
                    }
                }

                if (atEnd is not null)
                {
                    await atEnd(world).WaitAsync(LongestEvent);
                }
            }
            catch (Exception e)
            {
                failure = (done, e);
            }

            try
            {
                await world.DisposeAsync();
            }
            catch when (failure is not null)
            {
                // The first failure is the one to report: a world that broke can also fail to close.
            }

            return failure;
        }

        // Takes out blocks of events, then single ones, until no single event can go without losing the failure.
        async Task<(List<OrderEvent<TWorld>> Order, Exception Cause)> ShortenAsync((List<OrderEvent<TWorld>> Order, Exception Cause) failure)
        {
            var size = Math.Max(failure.Order.Count / 2, 1);
            while (true)
            {
                var shorter = false;
                for (var at = 0; at < failure.Order.Count;)
                {
                    List<OrderEvent<TWorld>> without = [.. failure.Order.Take(at), .. failure.Order.Skip(at + size)];
                    if (await FailureAsync(without) is { } smaller && Same(smaller.Cause, failure.Cause)
                        && smaller.Order.Count < failure.Order.Count)
                    {
                        failure = smaller;
                        shorter = true;
                    }
                    else
                    {
                        at += size;
                    }
                }

                if (size == 1 && !shorter)
                {
                    return failure;
                }

                size = Math.Max(size / 2, 1);
            }
        }

        static bool Same(Exception a, Exception b) =>
            a is RuleBrokenException x ? b is RuleBrokenException y && x.Rule == y.Rule : a.GetType() == b.GetType();
    }
}
