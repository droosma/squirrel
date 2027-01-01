using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;

namespace Squirrel.Core.Tests;

/// <summary>The routes of a topic in parts (capture contract v44) check the caller themselves, also behind a host that did not.</summary>
public class TopicEndpointsTests
{
    [Fact]
    public async Task The_parts_routes_refuse_a_caller_without_a_login_or_outside_the_allow_list()
    {
        var topics = new TopicEndpoints(new InMemoryKnowledgeStore(new InMemoryCaptureStore()), AllowList.Parse("github:1"), NullLogger<TopicEndpoints>.Instance);
        Func<string, IReadOnlyList<string>> limit = name => name == "limit" ? ["5"] : [];
        var stranger = new CallerIdentity("github", "2", null);

        Assert.Equal(401, (await topics.GetAsync(null, "t", limit, default)).StatusCode);
        Assert.Equal(401, (await topics.EntitiesAsync(null, "t", limit, default)).StatusCode);
        Assert.Equal(403, (await topics.GetAsync(stranger, "t", limit, default)).StatusCode);
        Assert.Equal(403, (await topics.EntitiesAsync(stranger, "t", limit, default)).StatusCode);
        Assert.Equal(401, (await topics.EntityItemsAsync(null, "t", "e", limit, default)).StatusCode);
        Assert.Equal(403, (await topics.EntityItemsAsync(stranger, "t", "e", limit, default)).StatusCode);
    }
}
