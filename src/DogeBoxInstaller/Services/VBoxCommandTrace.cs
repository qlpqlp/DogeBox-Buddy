using System.Threading;

namespace DogeBoxInstaller.Services;

/// <summary>Optional sink for VBoxManage command lines and results (one install flow at a time).</summary>
public static class VBoxCommandTrace
{
    private static readonly AsyncLocal<Action<string, int, string>?> Current = new();

    public static void Set(Action<string, int, string>? sink) => Current.Value = sink;

    public static void Report(string commandLine, int exitCode, string output) =>
        Current.Value?.Invoke(commandLine, exitCode, output);

    /// <summary>Same sink as <see cref="Report"/>, for VirtualBox prerequisite steps (winget, download, wait) so the Buddy log shows them like other lines.</summary>
    public static void InstallLog(string line) =>
        Current.Value?.Invoke("[VirtualBox install] " + line.Trim(), 0, "");
}
