using System.Net;
using System.Text.Json;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

/// <summary>D44: /sw.js carries a content hash of the PWA root, so any change to a served file makes it byte-different.</summary>
public sealed class PwaVersionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("squirrel-pwa-").FullName;

    public PwaVersionTests()
    {
        File.WriteAllText(Path.Combine(root, "sw.js"), $"const VERSION = '{PwaVersion.Placeholder}';\nself.addEventListener('fetch', () => {{}});\n");
        File.WriteAllText(Path.Combine(root, "index.html"), "<!doctype html><title>v1</title>");
        Directory.CreateDirectory(Path.Combine(root, "lib"));
        File.WriteAllText(Path.Combine(root, "lib", "a.js"), "export const a = 1;\n");
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static async Task<(string Version, string ServiceWorker, HttpResponseMessage Response)> Fetch(string webRoot)
    {
        using var factory = new WebHostFactory("Development", false, ("Web:Root", webRoot));
        var client = factory.Client();
        var versionResponse = await client.GetAsync("/version.json");
        Assert.Equal(HttpStatusCode.OK, versionResponse.StatusCode);
        Assert.Equal("no-cache", versionResponse.Headers.CacheControl!.ToString());
        var version = JsonDocument.Parse(await versionResponse.Content.ReadAsStringAsync()).RootElement.GetProperty("version").GetString()!;
        var response = await client.GetAsync("/sw.js");
        return (version, await response.Content.ReadAsStringAsync(), response);
    }

    [Fact]
    public async Task Sw_js_embeds_the_content_hash_and_is_not_cached()
    {
        var (version, serviceWorker, response) = await Fetch(root);

        Assert.Matches("^[0-9a-f]{12}$", version);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoCache);
        Assert.StartsWith($"const VERSION = '{version}';\n", serviceWorker);
        Assert.DoesNotContain(PwaVersion.Placeholder, serviceWorker);
    }

    [Fact]
    public async Task Static_files_are_revalidated_so_a_network_fetch_is_never_stale()
    {
        using var factory = new WebHostFactory("Development", false, ("Web:Root", root));
        var response = await factory.Client().GetAsync("/lib/a.js");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoCache);
    }

    [Fact]
    public async Task The_version_is_stable_and_changes_when_any_served_file_changes()
    {
        var first = await Fetch(root);
        var again = await Fetch(root);
        File.AppendAllText(Path.Combine(root, "lib", "a.js"), "export const b = 2;\n");
        var changed = await Fetch(root);

        Assert.Equal(first.Version, again.Version);
        Assert.NotEqual(first.Version, changed.Version);
        Assert.NotEqual(first.ServiceWorker, changed.ServiceWorker);
    }

    [Fact]
    public async Task A_renamed_file_changes_the_version()
    {
        var before = await Fetch(root);
        File.Move(Path.Combine(root, "lib", "a.js"), Path.Combine(root, "lib", "b.js"));

        Assert.NotEqual(before.Version, (await Fetch(root)).Version);
    }

    [Fact]
    public async Task The_repo_web_folder_serves_a_versioned_sw_js()
    {
        var (version, serviceWorker, _) = await Fetch("../../web");

        Assert.Contains($"const VERSION = '{version}';", serviceWorker);
    }
}
