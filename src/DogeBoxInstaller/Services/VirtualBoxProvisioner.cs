using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace DogeBoxInstaller.Services;

public static class VirtualBoxProvisioner
{
    /// <summary>Oracle GUI / COM issues Buddy cannot fix automatically; shown when <see cref="WaitUntilVBoxManageReadyAsync"/> times out.</summary>
    public const string UserHintWhenVBoxManageNotReady =
        "If Oracle shows REGDB_E_CLASSNOTREG, VirtualBoxClientWrap, or failed to acquire the VirtualBox COM object / CLSID_VirtualBox: reboot Windows, repair VirtualBox in Settings → Apps → Advanced, then open Oracle VirtualBox once as Administrator. " +
        "If Oracle shows Failed to set global VirtualBox extra data or GUI/LastWindowPosition: quit VirtualBox, open %USERPROFILE%\\.VirtualBox\\ in File Explorer, clear Read-only on VirtualBox.xml or rename that file while VirtualBox is closed (resets GUI prefs).";

    /// <summary>Rule name and full NAT PF spec for modifyvm --natpf1 and controlvm natpf1 (host 127.0.0.1). Used only when NIC1 is NAT (fallback).</summary>
    private static readonly (string RuleName, string PfSpec)[] NatForwardRules = CreateNatForwardRules();

    private static readonly Regex MachineSettingsFilePathInErrorRegex = new(
        @"Machine settings file\s+'([^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static (string RuleName, string PfSpec)[] CreateNatForwardRules()
    {
        var rules = new List<(string RuleName, string PfSpec)>
        {
            ("dogepanel-http", $"dogepanel-http,tcp,127.0.0.1,{DogeboxWebHelper.DefaultHostHttpPort},,80"),
            ("dogepanel-https", $"dogepanel-https,tcp,127.0.0.1,{DogeboxWebHelper.DefaultHostHttpsPort},,443"),
            ("doge-dev-8080", $"doge-dev-8080,tcp,127.0.0.1,{DogeboxWebHelper.ForwardHostPort8080},,{DogeboxWebHelper.ForwardGuestPort8080}"),
            ("doge-dev-3000", $"doge-dev-3000,tcp,127.0.0.1,{DogeboxWebHelper.ForwardHostPort3000},,{DogeboxWebHelper.ForwardGuestPort3000}"),
        };
        // NAT cannot forward every port; add common Pup / app ports. Bridged NIC1 (preferred) exposes all guest TCP ports via the guest LAN IP.
        var extraGuestTcp = new[]
        {
            22, 3333, 4000, 4001, 5000, 5001, 5173, 8000, 8081, 8082, 8443, 8888, 9000, 9090, 9332, 10000, 11434, 18332,
            22555, 42069, 50051,
        };
        foreach (var p in extraGuestTcp.Distinct().OrderBy(x => x))
            rules.Add(($"doge-tcp{p}", $"doge-tcp{p},tcp,127.0.0.1,{p},,{p}"));

        return rules.ToArray();
    }

    /// <summary>First physical-looking adapter from <c>VBoxManage list bridgedifs</c> (skips Host-Only / VBox internal).</summary>
    public static string? TryPickBridgeAdapterName(string listBridgedIfsOutput)
    {
        if (string.IsNullOrWhiteSpace(listBridgedIfsOutput))
            return null;
        foreach (Match m in Regex.Matches(listBridgedIfsOutput, @"^\s*Name:\s*(.+)\s*$", RegexOptions.Multiline))
        {
            var name = m.Groups[1].Value.Trim();
            if (name.Length == 0)
                continue;
            if (name.Contains("Host-Only", StringComparison.OrdinalIgnoreCase))
                continue;
            if (name.Contains("VBoxNetAdp", StringComparison.OrdinalIgnoreCase))
                continue;
            if (name.Contains("VirtualBox Host", StringComparison.OrdinalIgnoreCase))
                continue;
            return name;
        }

        return null;
    }

    public static async Task<string?> ListBridgedIfsAsync(string vboxManage, CancellationToken ct)
    {
        var (c, o) = await RunVBoxAsync(vboxManage, new[] { "list", "bridgedifs" }, ct, reportToCommandLog: false).ConfigureAwait(false);
        return c == 0 ? o : null;
    }

    /// <summary>
    /// Prefer bridged NIC1 so every guest TCP port is reachable at the guest LAN IP from this PC.
    /// Falls back to NAT + Buddy's explicit <see cref="NatForwardRules"/> (cannot cover every port).
    /// </summary>
    public static async Task<(bool ok, string message, bool usesBridgedNic)> ConfigureBridgedOrNatNic1Async(string vboxManage, string vmName, CancellationToken ct)
    {
        var listed = await ListBridgedIfsAsync(vboxManage, ct).ConfigureAwait(false);
        var bridge = TryPickBridgeAdapterName(listed ?? "");

        if (string.IsNullOrEmpty(bridge))
        {
            var (n1, m1) = await RunVBoxAsync(vboxManage, new[] { "modifyvm", vmName, "--nic1", "nat" }, ct).ConfigureAwait(false);
            if (n1 != 0)
                return (false, $"Could not set NIC1 to NAT: {m1}", false);
            return await ApplyNatForwardingWithBridgedFlagAsync(vboxManage, vmName, ct).ConfigureAwait(false);
        }

        var (cb, ob) = await RunVBoxAsync(vboxManage, new List<string> { "modifyvm", vmName, "--nic1", "bridged", "--bridgeadapter1", bridge }, ct).ConfigureAwait(false);
        if (cb != 0)
        {
            var (n2, m2) = await RunVBoxAsync(vboxManage, new[] { "modifyvm", vmName, "--nic1", "nat" }, ct).ConfigureAwait(false);
            if (n2 != 0)
                return (false, $"Bridged NIC failed ({ob.Trim()}), then NAT failed: {m2}", false);
            var nat = await ApplyNatForwardingWithBridgedFlagAsync(vboxManage, vmName, ct).ConfigureAwait(false);
            if (!nat.ok)
                return nat;
            return (true, $"{nat.message} Bridged on \"{bridge}\" failed; NAT fallback is active.", false);
        }

        return (true, $"NIC1 is bridged to \"{bridge}\". From this PC use the guest LAN IPv4 and any TCP port the guest listens on (example: http://192.168.x.x:{DogeboxWebHelper.ForwardGuestPort8080}).", true);
    }

    private static async Task<(bool ok, string message, bool usesBridgedNic)> ApplyNatForwardingWithBridgedFlagAsync(string vboxManage, string vmName, CancellationToken ct)
    {
        var (natOk, natMsg) = await ApplyNatForwardingAsync(vboxManage, vmName, ct).ConfigureAwait(false);
        return natOk
            ? (true, "NIC1 uses NAT with Buddy port forwards on 127.0.0.1 (only listed ports; not every guest port).", false)
            : (false, natMsg, false);
    }

    public static string? FindVBoxManage()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Oracle", "VirtualBox", "VBoxManage.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Oracle", "VirtualBox", "VBoxManage.exe"),
        };

        foreach (var p in candidates)
        {
            if (File.Exists(p))
                return p;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var v = Path.Combine(dir.Trim('"'), "VBoxManage.exe");
            if (File.Exists(v))
                return v;
        }

        return null;
    }

    /// <summary>VirtualBox Manager (no VM args). Do not pass <c>--startvm</c> here; modern VirtualBox rejects it.</summary>
    public static string? FindVirtualBoxExe(string? vboxManagePath)
    {
        if (string.IsNullOrEmpty(vboxManagePath))
            return null;
        var dir = Path.GetDirectoryName(vboxManagePath);
        if (string.IsNullOrEmpty(dir))
            return null;
        var vb = Path.Combine(dir, "VirtualBox.exe");
        return File.Exists(vb) ? vb : null;
    }

    /// <summary>VM runner next to VBoxManage.exe. <c>--startvm</c> is valid here, not on VirtualBox.exe.</summary>
    public static string? FindVirtualBoxVmExe(string? vboxManagePath)
    {
        if (string.IsNullOrEmpty(vboxManagePath))
            return null;
        var dir = Path.GetDirectoryName(vboxManagePath);
        if (string.IsNullOrEmpty(dir))
            return null;
        var exe = Path.Combine(dir, "VirtualBoxVM.exe");
        return File.Exists(exe) ? exe : null;
    }

    /// <summary>Opens the VirtualBox Manager window (no <c>--startvm</c>).</summary>
    public static bool TryOpenVirtualBoxManager(string? virtualBoxExe)
    {
        if (string.IsNullOrEmpty(virtualBoxExe) || !File.Exists(virtualBoxExe))
            return false;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = virtualBoxExe,
                WorkingDirectory = Path.GetDirectoryName(virtualBoxExe)!,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Starts the VM GUI via the VM runner (same as older <c>VirtualBox.exe --startvm</c> behavior).</summary>
    public static bool TryStartVmViaRunner(string? virtualBoxVmExe, string vmName)
    {
        if (string.IsNullOrEmpty(virtualBoxVmExe) || !File.Exists(virtualBoxVmExe))
            return false;
        try
        {
            var wd = Path.GetDirectoryName(virtualBoxVmExe)!;
            var safeName = vmName.Replace("\"", "", StringComparison.Ordinal);
            var psi = new ProcessStartInfo
            {
                FileName = virtualBoxVmExe,
                WorkingDirectory = wd,
                UseShellExecute = true,
            };
            psi.ArgumentList.Add("--startvm");
            psi.ArgumentList.Add(safeName);
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string FormatVBoxCommandLine(string vboxManage, IReadOnlyList<string> args)
    {
        static string Q(string a)
        {
            if (a.Length == 0)
                return "\"\"";
            if (a.Contains(' ', StringComparison.Ordinal) || a.Contains('"', StringComparison.Ordinal))
                return "\"" + a.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
            return a;
        }

        var sb = new StringBuilder();
        sb.Append('"').Append(vboxManage).Append("\" ");
        for (var i = 0; i < args.Count; i++)
        {
            if (i > 0)
                sb.Append(' ');
            sb.Append(Q(args[i]));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Runs VBoxManage without pipe deadlocks: stdout/stderr are read concurrently with process exit
    /// (waiting for exit before ReadToEnd can hang forever if the child fills stderr).
    /// </summary>
    /// <param name="reportToCommandLog">When false, skips the Buddy command log (for high-frequency or noisy calls).</param>
    public static async Task<(int code, string output)> RunVBoxAsync(string vboxManage, IEnumerable<string> args, CancellationToken ct, bool reportToCommandLog = true)
    {
        var psi = new ProcessStartInfo
        {
            FileName = vboxManage,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var vboxDir = Path.GetDirectoryName(vboxManage);
        if (!string.IsNullOrEmpty(vboxDir))
            psi.WorkingDirectory = vboxDir;
        var argList = args.ToList();
        foreach (var a in argList)
            psi.ArgumentList.Add(a);

        using var p = Process.Start(psi);
        if (p is null)
            return (-1, "Could not start VBoxManage.");

        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        var exitTask = p.WaitForExitAsync(ct);
        await Task.WhenAll(exitTask, outTask, errTask).ConfigureAwait(false);
        var stdout = await outTask.ConfigureAwait(false);
        var stderr = await errTask.ConfigureAwait(false);
        var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stdout + Environment.NewLine + stderr;
        var trimmed = combined.Trim();
        if (reportToCommandLog)
            VBoxCommandTrace.Report(FormatVBoxCommandLine(vboxManage, argList), p.ExitCode, trimmed);
        return (p.ExitCode, trimmed);
    }

    /// <summary>
    /// After a fresh install, <c>VBoxManage.exe</c> may exist while COM registration and the VBoxSDS service are not ready yet
    /// (errors like REGDB_E_CLASSNOTREG / "VBoxSDS windows service was not found"). Polls <c>list vms</c> until it succeeds.
    /// </summary>
    public static async Task<bool> WaitUntilVBoxManageReadyAsync(
        string vboxManage,
        TimeSpan timeout,
        Action<string>? status,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(vboxManage);
        var vboxSds = string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "VBoxSDS.exe");
        var virtualBoxExe = FindVirtualBoxExe(vboxManage);
        var triedRegservice = false;
        var triedOpenManager = false;
        var sw = Stopwatch.StartNew();

        static bool LooksLikeComNotReady(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return false;
            return output.Contains("VBoxSDS", StringComparison.OrdinalIgnoreCase)
                   || output.Contains("REGDB_E_CLASSNOTREG", StringComparison.OrdinalIgnoreCase)
                   || output.Contains("80040154", StringComparison.OrdinalIgnoreCase)
                   || output.Contains("Class not registered", StringComparison.OrdinalIgnoreCase)
                   || output.Contains("VirtualBoxClient", StringComparison.OrdinalIgnoreCase)
                   || output.Contains("VirtualBoxClientWrap", StringComparison.OrdinalIgnoreCase)
                   || output.Contains("CLSID_VirtualBox", StringComparison.OrdinalIgnoreCase)
                   || output.Contains("Failed to acquire the VirtualBox COM object", StringComparison.OrdinalIgnoreCase)
                   || output.Contains("Failed to create the VirtualBox object", StringComparison.OrdinalIgnoreCase)
                   || output.Contains("instantiate CLSID", StringComparison.OrdinalIgnoreCase);
        }

        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var (code, output) = await RunVBoxAsync(vboxManage, new[] { "list", "vms" }, ct, reportToCommandLog: false).ConfigureAwait(false);
            if (code == 0)
                return true;

            if (!triedOpenManager && virtualBoxExe is not null && LooksLikeComNotReady(output) && sw.Elapsed >= TimeSpan.FromSeconds(6))
            {
                triedOpenManager = true;
                status?.Invoke("Starting VirtualBox Manager briefly so Windows can finish registering components...");
                TryOpenVirtualBoxManager(virtualBoxExe);
                await Task.Delay(8000, ct).ConfigureAwait(false);
                continue;
            }

            if (!triedRegservice && vboxSds is not null && File.Exists(vboxSds) && LooksLikeComNotReady(output) && sw.Elapsed >= TimeSpan.FromSeconds(10))
            {
                triedRegservice = true;
                status?.Invoke("Registering the VirtualBox background service. Approve UAC if Windows asks...");
                PrerequisiteService.TryStartElevated(vboxSds, "--regservice");
                await Task.Delay(10000, ct).ConfigureAwait(false);
                continue;
            }

            status?.Invoke($"Waiting for VirtualBox to respond ({(int)Math.Max(0, timeout.TotalSeconds - sw.Elapsed.TotalSeconds)}s left)...");
            await Task.Delay(4000, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Uses list vms so missing VMs do not produce VirtualBox object-not-found stderr in the log.</summary>
    public static async Task<bool> VmExistsAsync(string vboxManage, string vmName, CancellationToken ct)
    {
        var (c, o) = await RunVBoxAsync(vboxManage, new[] { "list", "vms" }, ct, reportToCommandLog: false).ConfigureAwait(false);
        if (c != 0)
            return false;

        foreach (var line in o.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var t = line.Trim();
            if (t.Length < 3 || t[0] != '"')
                continue;
            var end = t.IndexOf('"', 1);
            if (end <= 1)
                continue;
            var name = t[1..end];
            if (name.Equals(vmName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>Power off if running, then unregistervm --delete (removes VM and attached media from VirtualBox).</summary>
    public static async Task<(bool ok, string message)> TryRemoveVmAsync(string vboxManage, string vmName, CancellationToken ct)
    {
        if (!await VmExistsAsync(vboxManage, vmName, ct).ConfigureAwait(false))
            return (true, "");

        if (await IsVmRunningAsync(vboxManage, vmName, ct).ConfigureAwait(false))
        {
            await RunVBoxAsync(vboxManage, new[] { "controlvm", vmName, "poweroff" }, ct).ConfigureAwait(false);
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                if (!await IsVmRunningAsync(vboxManage, vmName, ct).ConfigureAwait(false))
                    break;
            }
        }

        var (c, o) = await RunVBoxAsync(vboxManage, new[] { "unregistervm", vmName, "--delete" }, ct).ConfigureAwait(false);
        if (c != 0)
            return (false, $"Could not remove VM \"{vmName}\": {o.Trim()}");

        return (true, "");
    }

    /// <summary>Reads VirtualBox default machine folder from <c>list systemproperties</c>, or null if parsing fails.</summary>
    private static async Task<string?> TryGetDefaultMachineFolderAsync(string vboxManage, CancellationToken ct)
    {
        var (c, o) = await RunVBoxAsync(vboxManage, new[] { "list", "systemproperties" }, ct, reportToCommandLog: false).ConfigureAwait(false);
        if (c != 0 || string.IsNullOrWhiteSpace(o))
            return null;

        foreach (var raw in o.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = raw.Trim();
            var idx = line.IndexOf(':');
            if (idx <= 0)
                continue;
            var key = line[..idx].Trim();
            if (!key.Equals("Default machine folder", StringComparison.OrdinalIgnoreCase))
                continue;
            var val = line[(idx + 1)..].Trim();
            if (val.Length > 0)
                return val;
        }

        return null;
    }

    private static string FallbackDefaultMachineFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "VirtualBox VMs");

    private static string? TryParseMachineSettingsPathFromCreateVmError(string output)
    {
        var m = MachineSettingsFilePathInErrorRegex.Match(output);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    private static bool LooksLikeCreateVmMachineFileConflict(string output) =>
        !string.IsNullOrWhiteSpace(output)
        && output.Contains("already exists", StringComparison.OrdinalIgnoreCase)
        && (output.Contains(".vbox", StringComparison.OrdinalIgnoreCase) || output.Contains("Machine settings file", StringComparison.OrdinalIgnoreCase));

    /// <summary>Registers a stray <c>.vbox</c> on disk then removes it so <c>createvm</c> can recreate the same name.</summary>
    private static async Task<bool> TryRemoveOrphanVmRegistrationAsync(string vboxManage, string vmName, string vboxSettingsPath, CancellationToken ct)
    {
        if (!File.Exists(vboxSettingsPath))
            return true;
        var (r, _) = await RunVBoxAsync(vboxManage, new[] { "registervm", vboxSettingsPath }, ct).ConfigureAwait(false);
        if (r != 0)
            return false;
        var (ok, _) = await TryRemoveVmAsync(vboxManage, vmName, ct).ConfigureAwait(false);
        return ok;
    }

    /// <summary>Creates a Linux VM with two SATA HDDs (system + data) and a DVD (ISO) on the last port so the guest boots disks first.</summary>
    public static async Task<(bool ok, string message, bool usesBridgedNic)> CreateDogeBoxVmAsync(
        string vboxManage,
        string vmName,
        string isoPath,
        string systemDiskPath,
        int systemDiskMb,
        string dataDiskPath,
        int dataDiskMb,
        int memoryMb,
        bool overwriteExisting,
        CancellationToken ct)
    {
        if (!File.Exists(isoPath))
            return (false, "ISO file not found.", false);

        foreach (var p in new[] { systemDiskPath, dataDiskPath })
        {
            var dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }

        var defaultMachineFolder = await TryGetDefaultMachineFolderAsync(vboxManage, ct).ConfigureAwait(false) ?? FallbackDefaultMachineFolder();
        var defaultVboxPath = Path.Combine(defaultMachineFolder, vmName, vmName + ".vbox");

        if (await VmExistsAsync(vboxManage, vmName, ct).ConfigureAwait(false))
        {
            if (!overwriteExisting)
                return (false, $"A VM named \"{vmName}\" already exists. Turn on Replace existing VM below, or remove it in VirtualBox.", false);

            var (removed, rmMsg) = await TryRemoveVmAsync(vboxManage, vmName, ct).ConfigureAwait(false);
            if (!removed)
                return (false, rmMsg, false);
        }
        else if (File.Exists(defaultVboxPath))
        {
            if (!overwriteExisting)
            {
                var folder = Path.GetDirectoryName(defaultVboxPath);
                return (false,
                    $"Leftover VirtualBox files exist at \"{folder}\" (VM is not registered). Turn on Replace existing VirtualBox VM on step 2 so Buddy can remove them, or delete that folder in Explorer, then try again.",
                    false);
            }

            if (!await TryRemoveOrphanVmRegistrationAsync(vboxManage, vmName, defaultVboxPath, ct).ConfigureAwait(false))
            {
                return (false,
                    $"Could not remove leftover VM files at \"{defaultVboxPath}\". Close VirtualBox, delete that folder, then try again (or run Buddy with Replace enabled).",
                    false);
            }
        }

        // Linux_64 = VirtualBox "Other Linux (64-bit)" - matches https://dogebox.org/docs/usage/installing/vm/virtualbox
        var (c1, o1) = await RunVBoxAsync(vboxManage, new[] { "createvm", "--name", vmName, "--register", "--ostype", "Linux_64" }, ct).ConfigureAwait(false);
        if (c1 != 0 && LooksLikeCreateVmMachineFileConflict(o1))
        {
            if (!overwriteExisting)
            {
                return (false,
                    $"createvm failed: {o1}\n\nTurn on Replace existing VirtualBox VM on step 2, or delete the leftover folder for this VM name, then try again.",
                    false);
            }

            var pathFromError = TryParseMachineSettingsPathFromCreateVmError(o1);
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in new[] { pathFromError, defaultVboxPath })
            {
                if (string.IsNullOrWhiteSpace(path) || !tried.Add(path))
                    continue;
                if (File.Exists(path))
                    await TryRemoveOrphanVmRegistrationAsync(vboxManage, vmName, path, ct).ConfigureAwait(false);
            }

            (c1, o1) = await RunVBoxAsync(vboxManage, new[] { "createvm", "--name", vmName, "--register", "--ostype", "Linux_64" }, ct).ConfigureAwait(false);
        }

        if (c1 != 0)
            return (false, $"createvm failed: {o1}", false);

        // EFI + ICH9: Dogebox docs require EFI (installed system won't boot correctly without it). ICH9 pairs well with UEFI in VirtualBox.
        // Boot: disks first, optical last (boot4). NIC1 is configured after media attach (bridged preferred per dogebox.org, NAT fallback).
        await RunVBoxAsync(vboxManage, new[] { "modifyvm", vmName, "--memory", memoryMb.ToString(), "--cpus", "2", "--firmware", "efi", "--chipset", "ich9", "--boot1", "disk", "--boot2", "none", "--boot3", "none", "--boot4", "dvd" }, ct).ConfigureAwait(false);

        // VirtualBox recommends VMSVGA for Linux; otherwise Settings shows "graphics controller other than the recommended one".
        var (gCode, gOut) = await RunVBoxAsync(vboxManage, new[] { "modifyvm", vmName, "--graphicscontroller", "vmsvga", "--vram", "128" }, ct).ConfigureAwait(false);
        if (gCode != 0)
            return (false, $"Could not set display to VMSVGA: {gOut.Trim()}", false);

        const string ctl = "SATA Controller";
        await RunVBoxAsync(vboxManage, new[] { "storagectl", vmName, "--name", ctl, "--add", "sata", "--controller", "IntelAhci" }, ct).ConfigureAwait(false);

        const string portSystem = "0";
        const string portData = "1";
        const string portDvd = "2";

        if (!File.Exists(systemDiskPath))
        {
            var (cs, os) = await RunVBoxAsync(vboxManage, new[] { "createmedium", "disk", "--filename", systemDiskPath, "--size", systemDiskMb.ToString(), "--format", "VDI" }, ct).ConfigureAwait(false);
            if (cs != 0)
                return (false, $"createmedium (system disk) failed: {os}", false);
        }

        if (!File.Exists(dataDiskPath))
        {
            var (cd, od) = await RunVBoxAsync(vboxManage, new[] { "createmedium", "disk", "--filename", dataDiskPath, "--size", dataDiskMb.ToString(), "--format", "VDI" }, ct).ConfigureAwait(false);
            if (cd != 0)
                return (false, $"createmedium (data disk) failed: {od}", false);
        }

        var (a0, e0) = await RunVBoxAsync(vboxManage, new[] { "storageattach", vmName, "--storagectl", ctl, "--port", portSystem, "--device", "0", "--type", "hdd", "--medium", systemDiskPath }, ct).ConfigureAwait(false);
        if (a0 != 0)
            return (false, $"attach system disk failed: {e0}", false);

        var (a1, e1) = await RunVBoxAsync(vboxManage, new[] { "storageattach", vmName, "--storagectl", ctl, "--port", portData, "--device", "0", "--type", "hdd", "--medium", dataDiskPath }, ct).ConfigureAwait(false);
        if (a1 != 0)
            return (false, $"attach data disk failed: {e1}", false);

        var (a2, e2) = await RunVBoxAsync(vboxManage, new[] { "storageattach", vmName, "--storagectl", ctl, "--port", portDvd, "--device", "0", "--type", "dvddrive", "--medium", isoPath }, ct).ConfigureAwait(false);
        if (a2 != 0)
            return (false, $"attach ISO failed: {e2}", false);

        var (nicOk, nicMsg, bridged) = await ConfigureBridgedOrNatNic1Async(vboxManage, vmName, ct).ConfigureAwait(false);
        if (!nicOk)
            return (false, nicMsg, false);

        return (true, $"VM \"{vmName}\" is ready. {nicMsg}", bridged);
    }

    /// <summary>Maps host 127.0.0.1 to guest ports (NAT NIC1). VM should be powered off.</summary>
    public static async Task<(bool ok, string message)> ApplyNatForwardingAsync(string vboxManage, string vmName, CancellationToken ct)
    {
        foreach (var (_, spec) in NatForwardRules)
        {
            var (c, o) = await RunVBoxAsync(vboxManage, new[] { "modifyvm", vmName, "--natpf1", spec }, ct).ConfigureAwait(false);
            if (c != 0)
                return (false, $"NAT port forward failed ({spec}): {o}");
        }

        return (true, "NAT ok");
    }

    /// <summary>
    /// After the VM is running, (re)apply NAT forwards with controlvm natpf1 (web, 8080, 3000 on localhost).
    /// Deletes our rule names first so repeats do not conflict with <see cref="ApplyNatForwardingAsync"/>.
    /// </summary>
    public static async Task<(bool ok, string message)> EnsureNatForwardingOnRunningVmAsync(string vboxManage, string vmName, CancellationToken ct)
    {
        if (!await IsVmRunningAsync(vboxManage, vmName, ct).ConfigureAwait(false))
            return (false, "VM is not running; cannot apply NAT forwards.");

        foreach (var (ruleName, _) in NatForwardRules)
            await RunVBoxAsync(vboxManage, new[] { "controlvm", vmName, "natpf1", "delete", ruleName }, ct, reportToCommandLog: false).ConfigureAwait(false);

        foreach (var (_, spec) in NatForwardRules)
        {
            var (c, o) = await RunVBoxAsync(vboxManage, new[] { "controlvm", vmName, "natpf1", spec }, ct).ConfigureAwait(false);
            if (c != 0)
                return (false, $"NAT forward on running VM failed ({spec}): {o}");
        }

        return (true, "NAT forwards applied on running VM.");
    }

    public static async Task<bool> IsVmRunningAsync(string vboxManage, string vmName, CancellationToken ct)
    {
        var (c, o) = await RunVBoxAsync(vboxManage, new[] { "showvminfo", vmName, "--machinereadable" }, ct, reportToCommandLog: false).ConfigureAwait(false);
        if (c != 0)
            return false;
        return o.Contains("VMState=\"running\"", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One compact log line for NAT / NIC1 from machinereadable output (avoids dumping the whole VM config).</summary>
    public static async Task TraceNatSummaryToLogAsync(string vboxManage, string vmName, CancellationToken ct)
    {
        var (c, o) = await RunVBoxAsync(vboxManage, new[] { "showvminfo", vmName, "--machinereadable" }, ct, reportToCommandLog: false).ConfigureAwait(false);
        if (c != 0)
        {
            var detail = o.Trim();
            var missingVm = detail.Contains("Could not find a registered machine", StringComparison.OrdinalIgnoreCase)
                            || detail.Contains("VBOX_E_OBJECT_NOT_FOUND", StringComparison.OrdinalIgnoreCase);
            if (missingVm)
            {
                VBoxCommandTrace.Report(
                    FormatVBoxCommandLine(vboxManage, new List<string> { "showvminfo", vmName, "--machinereadable" }) + " (NAT summary)",
                    0,
                    "VM is not registered under this name right now (normal if it was just removed or not created yet).");
            }
            else
            {
                VBoxCommandTrace.Report(FormatVBoxCommandLine(vboxManage, new List<string> { "showvminfo", vmName, "--machinereadable" }) + " (NAT summary)", c, detail);
            }

            return;
        }

        var lines = o.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keep = lines.Where(l =>
            l.Contains("Forwarding", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("nic1", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("bridge", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("NAT", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("natpf", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("VMState", StringComparison.OrdinalIgnoreCase)).ToList();
        var body = keep.Count > 0
            ? string.Join(Environment.NewLine, keep)
            : "(no NAT / Forwarding / nic1 lines found in machinereadable output)";
        VBoxCommandTrace.Report(FormatVBoxCommandLine(vboxManage, new List<string> { "showvminfo", vmName, "--machinereadable" }) + " (NAT / NIC1 summary only)", 0, body);
    }

    public static async Task<(bool ok, string message)> StartVmGuiAsync(string vboxManage, string vmName, CancellationToken ct)
    {
        var managerExe = FindVirtualBoxExe(vboxManage);
        var vmRunnerExe = FindVirtualBoxVmExe(vboxManage);

        if (await IsVmRunningAsync(vboxManage, vmName, ct).ConfigureAwait(false))
        {
            TryOpenVirtualBoxManager(managerExe);
            return (true, "already running");
        }

        var (c, o) = await RunVBoxAsync(vboxManage, new[] { "startvm", vmName, "--type", "gui" }, ct).ConfigureAwait(false);
        if (c == 0)
        {
            await Task.Delay(800, ct).ConfigureAwait(false);
            if (await IsVmRunningAsync(vboxManage, vmName, ct).ConfigureAwait(false))
            {
                TryOpenVirtualBoxManager(managerExe);
                return (true, "started");
            }
        }

        if (TryStartVmViaRunner(vmRunnerExe, vmName))
        {
            await Task.Delay(2500, ct).ConfigureAwait(false);
            if (await IsVmRunningAsync(vboxManage, vmName, ct).ConfigureAwait(false))
            {
                TryOpenVirtualBoxManager(managerExe);
                return (true, "started via VirtualBoxVM.exe");
            }
        }

        return (false, $"Could not start VM \"{vmName}\". Open VirtualBox and start it manually. VBoxManage said: {o}");
    }

    /// <summary>True for IPs that are not useful when the host opens the guest from Windows on a bridged NIC (NAT-style guest IP, link-local).</summary>
    public static bool IsNotHostReachableBridgedGuestIp(string ip)
    {
        if (!IPAddress.TryParse(ip, out var a) || a.AddressFamily != AddressFamily.InterNetwork)
            return true;
        var b = a.GetAddressBytes();
        if (b[0] == 127)
            return true;
        if (b[0] == 0)
            return true;
        // VirtualBox NAT default inside a guest (wrong for host -> bridged guest URL)
        if (b[0] == 10 && b[1] == 0 && b[2] == 2)
            return true;
        if (b[0] == 169 && b[1] == 254)
            return true;
        return false;
    }

    private static readonly Regex EnumerateGuestIpv4Regex = new(
        @"GuestInfo/Net/\d+/V4/IP[^\n\r]*?(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<string> ParseGuestInfoIpsFromGuestPropertyEnumerate(string output)
    {
        foreach (Match m in EnumerateGuestIpv4Regex.Matches(output))
        {
            var token = m.Groups[1].Value;
            if (IPAddress.TryParse(token, out var a) && a.AddressFamily == AddressFamily.InterNetwork)
                yield return token;
        }
    }

    private static string? PickGuestIpForHostBrowser(IReadOnlyList<string> candidates, bool preferGuestLanForBridgedHost)
    {
        if (candidates.Count == 0)
            return null;
        var distinct = candidates.Distinct(StringComparer.Ordinal).ToList();
        if (!preferGuestLanForBridgedHost)
        {
            return distinct.FirstOrDefault(ip => !ip.StartsWith("127.", StringComparison.Ordinal) && ip != "0.0.0.0")
                   ?? distinct.FirstOrDefault();
        }

        var usable = distinct.Where(ip => !IsNotHostReachableBridgedGuestIp(ip)).ToList();
        if (usable.Count == 0)
            return null;
        // Prefer typical home LAN, then any usable RFC1918 / public
        return usable
            .OrderByDescending(ip => ip.StartsWith("192.168.", StringComparison.Ordinal))
            .ThenByDescending(ip => ip.StartsWith("10.", StringComparison.Ordinal))
            .ThenByDescending(ip => ip.StartsWith("172.", StringComparison.Ordinal))
            .ThenBy(ip => ip, StringComparer.Ordinal)
            .First();
    }

    /// <summary>
    /// Best-effort guest IPv4 via Guest Additions (may be empty until GA + boot).
    /// When <paramref name="preferGuestLanForBridgedHost"/> is true, skips 10.0.2.x / link-local so the host can open http://that-ip:8080 on bridged NICs.
    /// </summary>
    public static async Task<string?> TryGetGuestIpAsync(
        string vboxManage,
        string vmName,
        int maxAttempts,
        TimeSpan delay,
        CancellationToken ct,
        bool preferGuestLanForBridgedHost = false)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = new List<string>();
            for (var nic = 0; nic < 8; nic++)
            {
                var key = $"/VirtualBox/GuestInfo/Net/{nic}/V4/IP";
                var (c, o) = await RunVBoxAsync(vboxManage, new[] { "guestproperty", "get", vmName, key }, ct, reportToCommandLog: false).ConfigureAwait(false);
                if (c != 0)
                    continue;

                foreach (var line in o.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!line.StartsWith("Value:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var v = line["Value:".Length..].Trim();
                    if (string.IsNullOrWhiteSpace(v) || v.Equals("no value set", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (v.StartsWith("127.", StringComparison.Ordinal))
                        continue;
                    if (v == "0.0.0.0")
                        continue;
                    candidates.Add(v);
                }
            }

            if (preferGuestLanForBridgedHost)
            {
                var (ce, en) = await RunVBoxAsync(vboxManage, new[] { "guestproperty", "enumerate", vmName }, ct, reportToCommandLog: false).ConfigureAwait(false);
                if (ce == 0 && !string.IsNullOrWhiteSpace(en))
                    candidates.AddRange(ParseGuestInfoIpsFromGuestPropertyEnumerate(en));
            }

            var pick = PickGuestIpForHostBrowser(candidates, preferGuestLanForBridgedHost);
            if (!string.IsNullOrWhiteSpace(pick))
                return pick;

            await Task.Delay(delay, ct).ConfigureAwait(false);
        }

        VBoxCommandTrace.Report(
            "(quiet) guest IPv4 not ready yet. NAT: use http://127.0.0.1:" + DogeboxWebHelper.ForwardHostPort8080 + ". Bridged first-install: http://" + DogeboxWebHelper.GuestNixosLanHost + ":" + DogeboxWebHelper.ForwardGuestPort8080 + ".",
            0,
            "");
        return null;
    }
}
