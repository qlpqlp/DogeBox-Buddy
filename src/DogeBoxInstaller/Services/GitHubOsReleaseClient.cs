using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using DogeBoxInstaller.Models;

namespace DogeBoxInstaller.Services;

public sealed class GitHubOsReleaseClient : IDisposable
{
    private const string ApiBase = "https://api.github.com/repos/Dogebox-WG/os/releases";
    private readonly HttpClient _http;

    public GitHubOsReleaseClient()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DogeBoxInstaller/1.0 (Windows; +https://github.com/Dogebox-WG/os)");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public async Task<IReadOnlyList<GitHubRelease>> GetReleasesAsync(bool includeDrafts, CancellationToken ct)
    {
        var list = new List<GitHubRelease>();
        var page = 1;
        const int perPage = 30;

        while (true)
        {
            var url = $"{ApiBase}?per_page={perPage}&page={page}";
            await using var stream = await _http.GetStreamAsync(url, ct).ConfigureAwait(false);
            var batch = await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(stream, cancellationToken: ct)
                        .ConfigureAwait(false);
            if (batch is null || batch.Count == 0)
                break;

            foreach (var r in batch)
            {
                if (!includeDrafts && r.Draft)
                    continue;
                list.Add(r);
            }

            if (batch.Count < perPage)
                break;
            page++;
            if (page > 20)
                break;
        }

        return list;
    }

    public void Dispose() => _http.Dispose();
}
