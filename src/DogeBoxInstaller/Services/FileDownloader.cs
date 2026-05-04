using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace DogeBoxInstaller.Services;

public sealed class FileDownloader : IDisposable
{
    private readonly HttpClient _http;

    public FileDownloader()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromHours(4) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DogeBoxInstaller/1.0");
    }

    public async Task DownloadToFileAsync(
        Uri url,
        string destinationPath,
        IProgress<(long read, long? total)>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long read = 0;
        int n;
        while ((n = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            read += n;
            progress?.Report((read, total));
        }
    }

    /// <summary>Verifies sha256:... from GitHub asset digest, or raw hex string.</summary>
    public static bool TryVerifySha256(string filePath, string? digestHeader, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(digestHeader))
            return true;

        var hex = digestHeader.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? digestHeader["sha256:".Length..]
            : digestHeader;

        if (hex.Length != 64)
            return true;

        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        var hash = sha.ComputeHash(fs);
        var actual = Convert.ToHexString(hash);
        if (!string.Equals(actual, hex, StringComparison.OrdinalIgnoreCase))
        {
            error = $"SHA256 mismatch. Expected {hex}, got {actual}";
            return false;
        }

        return true;
    }

    public void Dispose() => _http.Dispose();
}
