using System.Text.Json;

namespace SheepAssistant.Client;

// Distinct asset names prevent the WPF updater and the new client from
// installing each other. Do not trust a download URL from the response.
public abstract class ReleaseChannel(params string[] assets) : IUpdates
{
    protected const string Repo = "YuanYuan-Demon/sheep-village-assistant";
    public async Task<Version?> CheckAsync(CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 2_000_000 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SheepAssistant-Avalonia/1.0");
        using var reply = await client.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", token);
        if (reply.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        reply.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(token));
        return Parse(doc.RootElement, GetType().Assembly.GetName().Version ?? new(1, 0, 0));
    }
    internal Version? Parse(JsonElement r, Version current)
    {
        string? tag = r.GetProperty("tag_name").GetString();
        if (r.GetProperty("draft").GetBoolean() || r.GetProperty("prerelease").GetBoolean() || tag == null || tag.Length < 2 ||
            !Version.TryParse(tag[1..], out var v) || v.Build < 0 || v.Revision >= 0 || tag != "v" + v ||
            v <= new Version(current.Major, current.Minor, Math.Max(0, current.Build))) return null;
        var available = r.GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToHashSet();
        return assets.All(available.Contains) ? v : null;
    }
    public abstract Task InstallAsync(Version version, CancellationToken token);
}
