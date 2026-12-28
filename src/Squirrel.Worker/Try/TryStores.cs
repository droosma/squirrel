using System.Reflection;
using Squirrel.Core;

namespace Squirrel.Worker;

public class ReadOnlyStore : DispatchProxy
{
    private static readonly HashSet<string> Reads = new(StringComparer.Ordinal)
    {
        nameof(ICaptureStore.GetAsync), nameof(ICaptureStore.ListAsync), nameof(ICaptureStore.ListTagsAsync), nameof(ICaptureStore.CountAsync),
        nameof(IContentStore.ReadAsync), nameof(IStepStore.LatestStepsAsync), nameof(IKnowledgeStore.ListTopicsAsync),
        nameof(IKnowledgeStore.ListItemsAfterAsync), nameof(IKnowledgeStore.FindEntityCandidatesAsync), nameof(IKnowledgeStore.ListClaimsAsync),
        nameof(ILearningStore.CandidatesAsync), nameof(ILearningStore.ListForItemAsync), nameof(ILearningStore.GetAsync),
        nameof(IProcessingQueue.IsEmptyAsync),
    };

    private object inner = null!;
    private IReadOnlyDictionary<string, Func<object?[], object?>> replaced = null!;

    public static T Over<T>(T inner, params (string Name, Func<object?[], object?> Answer)[] replaced) where T : class
    {
        var proxy = Create<T, ReadOnlyStore>();
        var store = (ReadOnlyStore)(object)proxy;
        store.inner = inner;
        store.replaced = replaced.ToDictionary(r => r.Name, r => r.Answer);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (replaced.TryGetValue(targetMethod.Name, out var answer))
        {
            return answer(args ?? []);
        }

        return Reads.Contains(targetMethod.Name)
            ? targetMethod.Invoke(inner, BindingFlags.DoNotWrapExceptions, null, args, null)
            : throw new NotSupportedException($"squirrel-try writes nothing: {targetMethod.DeclaringType?.Name}.{targetMethod.Name} was called.");
    }
}
