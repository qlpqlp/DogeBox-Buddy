using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace DogeBoxInstaller.Services;

/// <summary>Detects winget and installs VirtualBox on Windows (elevated steps may prompt UAC).</summary>
public static class PrerequisiteService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    static PrerequisiteService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("DogeBoxInstall/1.0 (Windows)");
    }

    public static bool IsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string? FindWinget()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var winget = Path.Combine(pf, "WindowsApps", "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", "winget.exe");
        if (File.Exists(winget))
            return winget;

        winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        if (File.Exists(winget))
            return winget;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir.Trim('"'), "winget.exe");
            if (File.Exists(p))
                return p;
        }

        return null;
    }

    public static bool IsWslInstalled()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wsl.exe",
                Arguments = "-l -v",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null)
                return false;
            p.WaitForExit(15000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsDockerAvailable()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "docker.exe",
                Arguments = "version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null)
                return false;
            p.WaitForExit(20000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Starts an elevated process; returns immediately after UAC (does not wait for child).</summary>
    public static bool TryStartElevated(string fileName, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryInstallVirtualBoxWithWinget()
    {
        var winget = FindWinget();
        if (winget is null)
            return false;

        var args = $"install -e --id Oracle.VirtualBox --accept-package-agreements --accept-source-agreements --silent";
        return TryStartElevated(winget, args);
    }

    public static bool TryInstallWsl()
    {
        return TryStartElevated("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"wsl --install --no-distribution\"");
    }

    public static bool TryInstallDockerDesktopWithWinget()
    {
        var winget = FindWinget();
        if (winget is null)
            return false;

        var args = "install -e --id Docker.DockerDesktop --accept-package-agreements --accept-source-agreements --silent";
        return TryStartElevated(winget, args);
    }

    public static async Task<string?> DownloadLatestVirtualBoxInstallerAsync(string destinationPath, Action<string>? status, CancellationToken ct)
    {
        var ver = (await Http.GetStringAsync("https://download.virtualbox.org/virtualbox/LATEST.TXT", ct).ConfigureAwait(false)).Trim();
        if (string.IsNullOrEmpty(ver))
            return null;

        var indexUrl = $"https://download.virtualbox.org/virtualbox/{ver}/";
        status?.Invoke($"Finding VirtualBox {ver} Windows installer...");
        var html = await Http.GetStringAsync(indexUrl, ct).ConfigureAwait(false);
        var m = Regex.Match(html, @"href=""(VirtualBox-[^""]+-Win\.exe)""", RegexOptions.IgnoreCase);
        if (!m.Success)
            return null;

        var file = m.Groups[1].Value;
        var url = indexUrl + file;
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        status?.Invoke($"Downloading {file}...");
        await using (var input = await Http.GetStreamAsync(url, ct).ConfigureAwait(false))
        await using (var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        }

        return destinationPath;
    }

    public static bool TryRunVirtualBoxInstallerSilent(string installerPath)
    {
        if (!File.Exists(installerPath))
            return false;
        // --ignore-reboot lets Buddy continue without forcing a restart; COM registration may only finish after reboot (REGDB_E_CLASSNOTREG).
        return TryStartElevated(installerPath, "--silent --ignore-reboot");
    }

    /// <summary>Polls until VBoxManage appears or timeout.</summary>
    public static async Task<bool> WaitForVirtualBoxAsync(TimeSpan timeout, Action<string>? status, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (VirtualBoxProvisioner.FindVBoxManage() is not null)
                return true;
            status?.Invoke($"Waiting for VirtualBox... ({(int)(timeout.TotalSeconds - sw.Elapsed.TotalSeconds)}s max)");
            await Task.Delay(3000, ct).ConfigureAwait(false);
        }

        return VirtualBoxProvisioner.FindVBoxManage() is not null;
    }
}
