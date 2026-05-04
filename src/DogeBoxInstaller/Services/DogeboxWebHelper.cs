using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace DogeBoxInstaller.Services;

public static class DogeboxWebHelper
{
    /// <summary>NAT: host 127.0.0.1:18080 to guest port 80 (alternate / classic panel path).</summary>
    public const int DefaultHostHttpPort = 18080;
    public const int DefaultHostHttpsPort = 18443;

    /// <summary>NAT: host 127.0.0.1:8080 to guest :8080. Buddy opens this in the browser by default.</summary>
    public const int ForwardHostPort8080 = 8080;
    public const int ForwardGuestPort8080 = 8080;

    /// <summary>mDNS name the DogeBox guest should advertise (set in the guest OS; Buddy does not rename the VM).</summary>
    public const string GuestDotLocalHost = "dogebox.local";

    /// <summary>Some home routers resolve DHCP client name as hostname.lan — needs guest hostname dogebox, not the NixOS default nixos (which yields nixos.lan).</summary>
    public const string GuestDotLanHost = "dogebox.lan";

    /// <summary>Typical DNS for default NixOS hostname on home LANs (DogeBox ISO); Buddy waits on TCP here for bridged first-install, then opens the browser.</summary>
    public const string GuestNixosLanHost = "nixos.lan";

    /// <summary>Activity-log line while waiting for TCP on <see cref="GuestNixosLanHost"/> before opening the browser.</summary>
    public const string BridgedVmAliveWaitLogPrefix = "Waiting for DogeBox VM to come alive";

    /// <summary>NAT: host 127.0.0.1:3000 to guest :3000 (dev / extra services).</summary>
    public const int ForwardHostPort3000 = 3000;
    public const int ForwardGuestPort3000 = 3000;

    /// <summary>Shown after install and in dialogs: eject ISO after browser-driven setup asks for shutdown.</summary>
    public const string AfterBrowserShutdownAndIsoHint =
        "After you follow the instructions in the browser, DogeBox may ask you to shut down the VM. " +
        "Then in VirtualBox: open this VM's Settings, then Storage, select the virtual optical drive (the DogeBox ISO), " +
        "click the disk icon and Remove / Leave empty so the VM is not booting the installer ISO anymore. " +
        "Start the VM again to continue configuration from the installed disks.";

    /// <summary>
    /// Waits until the NAT forward on the host accepts TCP (something listening on the matching guest port).
    /// Guest Additions guestproperty IPs are unrelated; they stay empty until the guest publishes them.
    /// </summary>
    public static async Task<(bool ready, string hint)> WaitForLoopbackPortOpenAsync(
        int port,
        TimeSpan pollInterval,
        TimeSpan maxWait,
        Action<string>? status,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + maxWait;
        var attempt = 0;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct).ConfigureAwait(false);
                if (tcp.Connected)
                {
                    status?.Invoke($"Port {port} on this PC is open (VirtualBox NAT forward looks live).");
                    return (true, "");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                /* refused / reset until guest listens */
            }

            if (attempt == 1 || attempt % 8 == 0)
            {
                status?.Invoke(
                    $"Waiting for DogeBox on http://127.0.0.1:{port} (NAT to the same port in the guest). " +
                    "If the VM is still installing, keep the VM window in view until the installer finishes.");
            }

            await Task.Delay(pollInterval, ct).ConfigureAwait(false);
        }

        var hint =
            $"Nothing accepted TCP on 127.0.0.1:{port} within {(int)maxWait.TotalMinutes} min. " +
            "The browser will still open: finish setup inside the VM, then refresh that URL.";
        return (false, hint);
    }

    /// <summary>Waits until a TCP port accepts connections on an IPv4 address or a DNS/mDNS host name (e.g. bridged guest).</summary>
    /// <param name="vmAliveStatusPrefix">When set (e.g. <see cref="BridgedVmAliveWaitLogPrefix"/>), used for periodic log lines instead of the generic bridged message.</param>
    public static async Task<(bool ready, string hint)> WaitForTcpPortOpenAsync(
        string host,
        int port,
        TimeSpan pollInterval,
        TimeSpan maxWait,
        Action<string>? status,
        CancellationToken ct,
        string? vmAliveStatusPrefix = null)
    {
        var useIpv4 = IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;

        var deadline = DateTime.UtcNow + maxWait;
        var attempt = 0;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            try
            {
                using var tcp = new TcpClient();
                if (useIpv4)
                    await tcp.ConnectAsync(ip!, port, ct).ConfigureAwait(false);
                else
                    await tcp.ConnectAsync(host, port, ct).ConfigureAwait(false);
                if (tcp.Connected)
                {
                    status?.Invoke(
                        vmAliveStatusPrefix is not null
                            ? $"{vmAliveStatusPrefix}: http://{host}:{port}/ is accepting TCP (VM is up)."
                            : $"Port {port} on {host} is open (bridged guest looks live).");
                    return (true, "");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                /* refused / reset until guest listens */
            }

            if (attempt == 1 || attempt % 8 == 0)
            {
                var line = vmAliveStatusPrefix is not null
                    ? $"{vmAliveStatusPrefix} — still checking TCP on http://{host}:{port}/ (open the browser only after this succeeds)."
                    : $"Waiting for DogeBox on http://{host}:{port} (bridged NIC, same port inside the guest). " +
                      "If the VM is still installing, keep the VM window in view until the installer finishes.";
                status?.Invoke(line);
            }

            await Task.Delay(pollInterval, ct).ConfigureAwait(false);
        }

        var hint = vmAliveStatusPrefix is not null
            ? $"http://{host}:{port}/ did not accept TCP within {(int)maxWait.TotalMinutes} min. Open that URL manually when the VM is ready, or refresh if you opened it early."
            : $"Nothing accepted TCP on {host}:{port} within {(int)maxWait.TotalMinutes} min. " +
              "The browser will still open: finish setup inside the VM, then refresh that URL.";
        return (false, hint);
    }

    /// <summary>Opens the default browser on Windows to the main DogeBox URL (host port 8080 by default).</summary>
    public static void OpenPrimaryPanel() => OpenUrlInBrowser($"http://127.0.0.1:{ForwardHostPort8080}");

    /// <summary>Opens the panel on the guest LAN IP (bridged NIC1).</summary>
    public static void OpenBridgedPrimaryPanel(string guestIpv4) =>
        OpenUrlInBrowser($"http://{guestIpv4.Trim()}:{ForwardGuestPort8080}");

    private static void OpenUrlInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c start \"\" \"{url}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
            }
            catch
            {
                TryOpen(url);
            }
        }
    }

    public static string BuildAfterVmHelpText(bool usesBridgedNic, string? guestIp, bool bridgedNixosLanBrowserOpened = true)
    {
        var isoBlock = "\n\n" + AfterBrowserShutdownAndIsoHint;

        if (usesBridgedNic)
        {
            var guestLine = string.IsNullOrWhiteSpace(guestIp)
                ? bridgedNixosLanBrowserOpened
                    ? $"Buddy opened http://{GuestNixosLanHost}:{ForwardGuestPort8080} after TCP succeeded there (VM is up on the network). " +
                      $"If the page is blank, refresh once. Alternatives: http://{GuestDotLocalHost}:{ForwardGuestPort8080} (mDNS) or the guest LAN IP from your router."
                    : $"Buddy did not open the browser automatically: http://{GuestNixosLanHost}:{ForwardGuestPort8080} did not accept TCP in time. Open that URL when the VM is ready. " +
                      $"Alternatives: http://{GuestDotLocalHost}:{ForwardGuestPort8080} (mDNS), or the guest LAN IPv4 from VirtualBox / your router."
                : $"Use the DogeBox panel at http://{guestIp}:{ForwardGuestPort8080}. From this PC, any TCP port the guest listens on is reachable at {guestIp}:PORT (same as another machine on your Wi-Fi).";

            return
                "Buddy set NIC1 to bridged networking (free VirtualBox). That does not forward every port through localhost; " +
                "instead the guest gets a LAN address and you connect to that IP directly, so Pups can use ports like 22555, 10000, or anything else without listing each one.\n\n" +
                guestLine +
                "\n\nBridged mode needs your network to give the VM an address (some guest Wi-Fi or corporate LANs block this). If it fails, Buddy falls back to NAT with a fixed list of forwarded ports on 127.0.0.1." +
                "\n\nIf you disconnect this PC from Wi-Fi/Ethernet (fully offline), bridged mode usually stops working: NIC1 is tied to your real adapter, so there is no LAN segment for host↔VM ping or name lookups. NAT keeps a virtual link on localhost (127.0.0.1 forwards) and works without an uplink; use NAT for that case, or keep one interface with a link (even a USB Ethernet dongle to a switch)." +
                isoBlock +
                $"\n\nYou can also try: https://{GuestDotLocalHost} or http://{GuestDotLocalHost} (mDNS), or http://{GuestDotLanHost} when the guest hostname is dogebox." +
                "\n\nOfficial VirtualBox checklist (EFI, network, disks): https://dogebox.org/docs/usage/installing/vm/virtualbox";
        }

        var guestLineNat = string.IsNullOrWhiteSpace(guestIp)
            ? "VirtualBox guestproperty had no IPv4 yet. With NAT, from Windows you still use 127.0.0.1 below (not the guest-only 10.0.2.x address)."
            : $"Guest reported {guestIp} (often a NAT-only address). From Windows on the host, use localhost below, not that IP.";

        return
            "Buddy started the VM with NAT and port forwards on 127.0.0.1. Buddy adds many common TCP ports (8080, 22555, 10000, ...), but NAT cannot map every port automatically. For arbitrary ports, recreate the VM on a network where bridged mode works, or add forwards in VirtualBox.\n\n" +
            $"Default: http://127.0.0.1:{ForwardHostPort8080}  (to guest {ForwardGuestPort8080})\n" +
            $"Alternate (guest :80): http://127.0.0.1:{DefaultHostHttpPort}\n" +
            $"HTTPS: https://127.0.0.1:{DefaultHostHttpsPort}  (to guest 443)\n" +
            $"Also: http://127.0.0.1:{ForwardHostPort3000}  (to guest {ForwardGuestPort3000})\n\n" +
            guestLineNat + "\n\n" +
            "If the page does not load: finish installing DogeBox inside the VM window first, then refresh the browser." +
            isoBlock +
            $"\n\nAlso try: https://{GuestDotLocalHost} or http://{GuestDotLocalHost} (mDNS), or http://{GuestDotLanHost} if your router maps DHCP hostnames." +
            "\n\nOfficial VirtualBox checklist (EFI, network, disks): https://dogebox.org/docs/usage/installing/vm/virtualbox";
    }

    public static void TryOpen(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            /* ignore */
        }
    }
}
