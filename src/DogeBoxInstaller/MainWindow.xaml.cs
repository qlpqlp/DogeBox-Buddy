using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using DogeBoxInstaller.Models;
using DogeBoxInstaller.Services;

namespace DogeBoxInstaller;

public partial class MainWindow : Window
{
    /// <summary>8 GB matches dogebox.org VirtualBox guidance for a core-style node; lower in VirtualBox settings if needed.</summary>
    private const int DefaultRamMb = 8192;
    private const int MinSystemDiskGb = 8;
    private const int MinDataDiskGb = 1;
    private const int MaxDiskGb = 8192;

    private readonly UserSettings _settings = UserSettingsStore.Load();
    private readonly GitHubOsReleaseClient _releases = new();
    private readonly FileDownloader _downloader = new();
    /// <summary>Holds SVG bytes after rewriting fills so SharpVectors can read without disposing early.</summary>
    private MemoryStream? _foundationSvgStream;
    private CancellationTokenSource? _opCts;
    private IReadOnlyList<GitHubRelease> _cached = Array.Empty<GitHubRelease>();
    private int _wizardStep;
    private bool _installRunning;
    private bool _installSessionFinished;

    private sealed class ReleaseRow
    {
        public ReleaseRow(GitHubRelease r)
        {
            Release = r;
            var badge = r.Prerelease ? " (pre)" : "";
            Display = $"{r.TagName}{badge} - {r.Name}";
        }

        public string Display { get; }
        public GitHubRelease Release { get; }
    }

    private sealed class AssetRow
    {
        public AssetRow(GitHubAsset a)
        {
            Asset = a;
            Display = $"{a.Name}  ({FormatSize(a.Size)})";
        }

        public string Display { get; }
        public GitHubAsset Asset { get; }
    }

    public MainWindow()
    {
        InitializeComponent();
        FolderBox.Text = _settings.InstallRoot;
        ChkOverwriteExistingVm.IsChecked = _settings.OverwriteExistingVm;
        DiskSystemGbBox.Text = _settings.VmSystemDiskGb.ToString();
        DiskDataGbBox.Text = _settings.VmDataDiskGb.ToString();
        ShowWizardStep(0);
    }

    private void ShowWizardStep(int step)
    {
        if (_installSessionFinished)
            return;

        _wizardStep = step;
        PanelWizardStep1.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelWizardStep2.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelWizardStep3.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;

        if (step == 0)
        {
            StepCaptionText.Text = "Step 1 of 3 - VirtualBox and DogeBox release";
            StepSubText.Text = "Check VirtualBox, pick a release and the x86_64.iso, and set the folder for the download.";
            BtnWizardBack.Visibility = Visibility.Collapsed;
            BtnWizardNext.Visibility = Visibility.Visible;
            BtnStartInstall.Visibility = Visibility.Collapsed;
        }
        else if (step == 1)
        {
            StepCaptionText.Text = "Step 2 of 3 - Virtual disks and options";
            StepSubText.Text = "Set system and data disk sizes. Turn on Replace only if you want to recreate an existing VM with the same name.";
            BtnWizardBack.Visibility = Visibility.Visible;
            BtnWizardNext.Visibility = Visibility.Collapsed;
            BtnStartInstall.Visibility = Visibility.Visible;
        }
        else
        {
            StepCaptionText.Text = "Step 3 of 3 - Installation";
            StepSubText.Text =
                "Progress and logs appear below. Buddy prefers free VirtualBox bridged networking so arbitrary Pup ports work at the guest LAN IP; if that is not possible it falls back to NAT with many common ports forwarded on localhost. " +
                "After the browser flow, if DogeBox asks you to shut down, eject the ISO in VirtualBox Storage before the next boot. Cancel stops the run.";
            BtnWizardBack.Visibility = Visibility.Collapsed;
            BtnWizardNext.Visibility = Visibility.Collapsed;
            BtnStartInstall.Visibility = Visibility.Collapsed;
            BtnStartInstall.IsEnabled = false;
        }

        if (!_installRunning)
        {
            ProgressBar.Visibility = Visibility.Collapsed;
            ProgressBar.Height = 0;
        }

        BtnWizardNext.IsDefault = step == 0 && !_installRunning;
        BtnStartInstall.IsDefault = step == 1 && !_installRunning;
        BtnWizardBack.IsEnabled = step == 1 && !_installRunning;
        BtnWizardNext.IsEnabled = step == 0 && !_installRunning;
        BtnStartInstall.IsEnabled = step == 1 && !_installRunning;
        BtnClose.Visibility = Visibility.Collapsed;
        BtnClose.IsDefault = false;
        BtnClose.IsCancel = false;
        BtnCancel.Visibility = Visibility.Visible;
        BtnCancel.IsCancel = true;
    }

    private void ShowInstallFinishedNav()
    {
        _installSessionFinished = true;
        _wizardStep = 2;
        PanelWizardStep1.Visibility = Visibility.Collapsed;
        PanelWizardStep2.Visibility = Visibility.Collapsed;
        PanelWizardStep3.Visibility = Visibility.Visible;
        StepCaptionText.Text = "Installation finished";
        StepSubText.Text =
            "Review the activity log above if you need details, then close Buddy. You can reopen Buddy to run another install.\n\n" +
            DogeboxWebHelper.AfterBrowserShutdownAndIsoHint;
        BtnWizardBack.Visibility = Visibility.Collapsed;
        BtnWizardNext.Visibility = Visibility.Collapsed;
        BtnStartInstall.Visibility = Visibility.Collapsed;
        BtnStartInstall.IsEnabled = false;
        BtnCancel.Visibility = Visibility.Collapsed;
        BtnCancel.IsCancel = false;
        BtnClose.Visibility = Visibility.Visible;
        BtnClose.IsDefault = true;
        BtnClose.IsCancel = true;
    }

    private void OnCloseFinishedClick(object sender, RoutedEventArgs e) => Close();

    private bool ValidateStep1ForNext()
    {
        if (ReleaseList.SelectedItem is not ReleaseRow || AssetList.SelectedItem is not AssetRow)
        {
            SetStatus("Pick a release and the x86_64.iso file.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(FolderBox.Text.Trim()))
        {
            SetStatus("Set a folder to save the download.");
            return false;
        }

        if (AssetList.SelectedItem is AssetRow ar && !ar.Asset.Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("Pick the x86_64.iso file for this PC.");
            return false;
        }

        PersistUiSettings();
        return true;
    }

    private void OnWizardNext(object sender, RoutedEventArgs e)
    {
        if (!ValidateStep1ForNext())
            return;
        ShowWizardStep(1);
    }

    private void OnWizardBack(object sender, RoutedEventArgs e)
    {
        ShowWizardStep(0);
    }

    private async void OnStartInstall(object sender, RoutedEventArgs e)
    {
        if (!ValidateStep1ForNext())
        {
            ShowWizardStep(0);
            return;
        }

        _installSessionFinished = false;
        BtnClose.Visibility = Visibility.Collapsed;
        BtnClose.IsDefault = false;
        BtnClose.IsCancel = false;
        BtnCancel.Visibility = Visibility.Visible;
        BtnCancel.IsCancel = true;

        if (!NormalizeAndPersistVmDiskFields())
        {
            SetStatus($"Enter whole numbers for disk sizes: system {MinSystemDiskGb}-{MaxDiskGb} GB, data {MinDataDiskGb}-{MaxDiskGb} GB.");
            return;
        }

        var dataDiskGb = _settings.VmDataDiskGb;
        if (dataDiskGb < 200)
        {
            var warn = System.Windows.MessageBox.Show(
                this,
                $"The data disk is set to {dataDiskGb} GB. A full Dogecoin Core blockchain usually needs at least 200 GB on that second drive.\n\n" +
                "If you are not installing Dogecoin Core, you can continue with a smaller data disk.\n\nContinue?",
                "Data disk size",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (warn != MessageBoxResult.Yes)
            {
                SetStatus("Cancelled. Adjust the data disk size if you need the full blockchain, then try again.");
                return;
            }
        }

        _installRunning = true;
        ShowWizardStep(2);
        ProgressBar.Visibility = Visibility.Visible;
        ProgressBar.Height = 22;
        ProgressBar.Value = 0;
        BtnCancel.IsEnabled = true;
        BtnWizardBack.IsEnabled = false;
        BtnWizardNext.IsEnabled = false;
        BtnStartInstall.IsEnabled = false;
        BtnStartInstall.Visibility = Visibility.Collapsed;
        Cursor = System.Windows.Input.Cursors.Wait;

        await RunInstallationFlowAsync();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_installRunning)
        {
            CancelOp();
            _installRunning = false;
            _installSessionFinished = false;
            ProgressBar.Visibility = Visibility.Collapsed;
            ProgressBar.Height = 0;
            Cursor = null;
            BtnCancel.Visibility = Visibility.Visible;
            BtnCancel.IsCancel = true;
            BtnClose.Visibility = Visibility.Collapsed;
            BtnClose.IsCancel = false;
            ShowWizardStep(1);
            SetStatus("Installation stopped.");
            return;
        }

        CancelOp();
        Close();
    }

    private void OnVmDiskFieldLostFocus(object sender, RoutedEventArgs e)
    {
        NormalizeAndPersistVmDiskFields();
    }

    /// <summary>Clamp disk GB fields into settings and save. Returns false if values are not valid integers in range.</summary>
    private bool NormalizeAndPersistVmDiskFields()
    {
        if (!int.TryParse(DiskSystemGbBox.Text.Trim(), out var sys) || sys < MinSystemDiskGb || sys > MaxDiskGb)
            return false;
        if (!int.TryParse(DiskDataGbBox.Text.Trim(), out var data) || data < MinDataDiskGb || data > MaxDiskGb)
            return false;
        _settings.VmSystemDiskGb = sys;
        _settings.VmDataDiskGb = data;
        DiskSystemGbBox.Text = sys.ToString();
        DiskDataGbBox.Text = data.ToString();
        UserSettingsStore.Save(_settings);
        return true;
    }

    private void OnOverwriteVmChanged(object sender, RoutedEventArgs e)
    {
        _settings.OverwriteExistingVm = ChkOverwriteExistingVm.IsChecked == true;
        UserSettingsStore.Save(_settings);
    }

    private static string VmNameFromReleaseTag(string tagName) => $"DogeBox-{tagName}".Replace('.', '-');

    private void AppendVBoxCommandLog(string commandLine, int exitCode, string output)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"> {commandLine}");
        sb.AppendLine($"  exit {exitCode}");
        if (!string.IsNullOrWhiteSpace(output))
            sb.AppendLine(output);
        sb.AppendLine();
        var chunk = sb.ToString();

        void Append()
        {
            VBoxLogExpander.IsExpanded = true;
            VBoxLogText.AppendText(chunk);
            if (VBoxLogText.Text.Length > 100_000)
                VBoxLogText.Text = VBoxLogText.Text[(VBoxLogText.Text.Length - 80_000)..];
            VBoxLogText.CaretIndex = VBoxLogText.Text.Length;
            VBoxLogText.ScrollToEnd();
        }

        if (Dispatcher.CheckAccess())
            Append();
        else
            Dispatcher.Invoke(Append);
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            LogoImage.Source = new BitmapImage(new Uri("pack://application:,,,/Assets/dogebox-logo.png"));
        }
        catch
        {
            /* logo optional */
        }

        TryLoadFoundationLogoSvg();

        UpdatePrerequisiteDisplay();
        await LoadReleasesAsync(silent: false);
    }

    private void Report(string msg)
    {
        if (Dispatcher.CheckAccess())
            SetStatus(msg);
        else
            Dispatcher.Invoke(() => SetStatus(msg));
    }

    private void ReportInstall(string msg)
    {
        Report(msg);
        VBoxCommandTrace.InstallLog(msg);
    }

    private void UpdatePrerequisiteDisplay()
    {
        var vboxOk = VirtualBoxProvisioner.FindVBoxManage() is not null;
        VBoxStatusText.Text = vboxOk
            ? "VirtualBox is ready. Buddy will use it to run DogeBox."
            : "VirtualBox not found yet. Buddy will install it when you choose Start installation (Windows may ask for permission).";
        VBoxStatusText.Foreground = TryFindResource(vboxOk ? "DogeSuccess" : "DogeDanger") as System.Windows.Media.Brush
                                  ?? System.Windows.Media.Brushes.LightGray;
    }

    private async Task<bool> EnsureVirtualBoxAsync(CancellationToken ct)
    {
        if (VirtualBoxProvisioner.FindVBoxManage() is not null)
        {
            ReportInstall("VirtualBox is already installed (VBoxManage found).");
            return true;
        }

        ReportInstall("VirtualBox not found. Buddy will install it. Approve UAC if Windows asks.");

        var wingetExe = PrerequisiteService.FindWinget();
        if (wingetExe is not null)
        {
            ReportInstall($"Using winget at: {wingetExe}");
            ReportInstall("Launching elevated: winget install -e --id Oracle.VirtualBox (silent, UAC may appear)...");
            if (!PrerequisiteService.TryInstallVirtualBoxWithWinget())
            {
                ReportInstall("Could not launch elevated winget. Try running DogeBox Buddy as Administrator.");
                return false;
            }

            ReportInstall("Winget is installing VirtualBox. Finish any installer window, then wait...");
            if (await PrerequisiteService.WaitForVirtualBoxAsync(TimeSpan.FromMinutes(25), ReportInstall, ct).ConfigureAwait(true))
                return true;
        }
        else
        {
            ReportInstall("winget not found on this PC. Downloading the official VirtualBox Windows installer instead...");
        }

        try
        {
            var tmp = Path.Combine(Path.GetTempPath(), "DogeBoxVirtualBoxWin.exe");
            await PrerequisiteService.DownloadLatestVirtualBoxInstallerAsync(tmp, ReportInstall, ct).ConfigureAwait(true);
            ReportInstall($"Starting elevated silent installer: {tmp}");
            if (!PrerequisiteService.TryRunVirtualBoxInstallerSilent(tmp))
            {
                ReportInstall("Could not start the VirtualBox installer. Install from https://www.virtualbox.org/");
                return false;
            }

            ReportInstall("VirtualBox installer started (silent). Waiting until VBoxManage.exe is available...");
            await PrerequisiteService.WaitForVirtualBoxAsync(TimeSpan.FromMinutes(30), ReportInstall, ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ReportInstall("VirtualBox setup error: " + ex.Message);
            return false;
        }

        return VirtualBoxProvisioner.FindVBoxManage() is not null;
    }

    private static string FormatSize(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < u.Length - 1)
        {
            v /= 1024;
            i++;
        }

        return $"{v:0.##} {u[i]}";
    }

    private void OnFolderLostFocus(object sender, RoutedEventArgs e) => PersistUiSettings();

    private void PersistUiSettings()
    {
        _settings.InstallRoot = FolderBox.Text.Trim();
        if (ReleaseList.SelectedItem is ReleaseRow rr)
            _settings.LastTag = rr.Release.TagName;
        if (AssetList.SelectedItem is AssetRow ar)
            _settings.LastAsset = ar.Asset.Name;
        UserSettingsStore.Save(_settings);
    }

    private async Task LoadReleasesAsync(bool silent)
    {
        CancelOp();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;
        try
        {
            SetReleaseLoading(true, silent ? "" : "Loading releases from GitHub...");
            _cached = await _releases.GetReleasesAsync(includeDrafts: false, ct).ConfigureAwait(true);
            ApplyReleaseFilter(selectLastTag: true);
        }
        catch (Exception ex)
        {
            SetStatus("Could not load releases. " + ex.Message);
        }
        finally
        {
            SetReleaseLoading(false, "");
        }
    }

    private void ApplyReleaseFilter(bool selectLastTag)
    {
        var filtered = _cached.Where(r => _settings.IncludePrereleases || !r.Prerelease).ToList();
        ReleaseList.Items.Clear();
        foreach (var r in filtered)
            ReleaseList.Items.Add(new ReleaseRow(r));

        if (ReleaseList.Items.Count == 0)
        {
            SetStatus("No releases found. Try again later.");
            return;
        }

        ReleaseRow? pick = null;
        if (selectLastTag && !string.IsNullOrEmpty(_settings.LastTag))
            pick = ReleaseList.Items.Cast<ReleaseRow>().FirstOrDefault(x => x.Release.TagName == _settings.LastTag);
        pick ??= ReleaseList.Items.Cast<ReleaseRow>().First();
        ReleaseList.SelectedItem = pick;
        SetStatus($"{filtered.Count} releases loaded. Pick the x86_64.iso for this PC.");
    }

    private void OnReleaseChanged(object sender, SelectionChangedEventArgs e)
    {
        AssetList.Items.Clear();
        if (ReleaseList.SelectedItem is not ReleaseRow row)
            return;

        foreach (var a in row.Release.Assets.OrderByDescending(x => x.Name.Contains("x86_64", StringComparison.OrdinalIgnoreCase)))
            AssetList.Items.Add(new AssetRow(a));

        AssetRow? assetPick = null;
        if (!string.IsNullOrEmpty(_settings.LastAsset))
            assetPick = AssetList.Items.Cast<AssetRow>().FirstOrDefault(x => x.Asset.Name == _settings.LastAsset);

        assetPick ??= AssetList.Items.Cast<AssetRow>().FirstOrDefault(x =>
                          x.Asset.Name.Contains("x86_64", StringComparison.OrdinalIgnoreCase) &&
                          x.Asset.Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                      ?? AssetList.Items.Cast<AssetRow>().FirstOrDefault();

        if (assetPick is not null)
            AssetList.SelectedItem = assetPick;

        RotateTagline();
        PersistUiSettings();
    }

    private void OnAssetChanged(object sender, SelectionChangedEventArgs e) => PersistUiSettings();

    private void RotateTagline()
    {
        var lines = new[]
        {
            "Much release. Very VM. Wow.",
            "So download. Many verify. Wow.",
            "One button. Such simple.",
            "x86_64.iso = PC / VirtualBox.",
        };
        TaglineText.Text = lines[Random.Shared.Next(lines.Length)];
    }

    private void OnReleasesLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo { FileName = e.Uri.AbsoluteUri, UseShellExecute = true });
        e.Handled = true;
    }

    /// <summary>Loads embedded SVG and replaces black fills with DogeTextPrimary for contrast on dark chrome.</summary>
    private void TryLoadFoundationLogoSvg()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/dogecoin-foundation.svg");
            var info = System.Windows.Application.GetResourceStream(uri);
            if (info?.Stream is null)
                return;

            string svg;
            using (var stream = info.Stream)
            using (var reader = new System.IO.StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false))
                svg = reader.ReadToEnd();

            var hex = "#E9E8EE";
            if (TryFindResource("DogeTextPrimary") is System.Windows.Media.SolidColorBrush brush)
                hex = $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}";

            var fillLight = $"fill:{hex}";
            svg = svg.Replace("fill:#000000", fillLight, StringComparison.OrdinalIgnoreCase);
            svg = svg.Replace("fill:#000;", fillLight + ";", StringComparison.OrdinalIgnoreCase);
            svg = svg.Replace("fill:#000\"", fillLight + "\"", StringComparison.OrdinalIgnoreCase);

            _foundationSvgStream?.Dispose();
            _foundationSvgStream = new MemoryStream(Encoding.UTF8.GetBytes(svg));
            FoundationLogoSvg.StreamSource = _foundationSvgStream;
        }
        catch
        {
            /* foundation badge optional */
        }
    }

    private void OnFoundationLogoClick(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo { FileName = "https://foundation.dogecoin.com/", UseShellExecute = true });
    }

    private void SetReleaseLoading(bool loading, string message)
    {
        if (_installSessionFinished)
            return;

        ReleaseList.IsEnabled = !loading;
        AssetList.IsEnabled = !loading;
        FolderBox.IsEnabled = !loading;
        BtnWizardNext.IsEnabled = !loading && _wizardStep == 0 && !_installRunning;
        BtnWizardBack.IsEnabled = !loading && _wizardStep == 1 && !_installRunning;
        BtnStartInstall.IsEnabled = !loading && _wizardStep == 1 && !_installRunning;
        if (!string.IsNullOrEmpty(message))
            SetStatus(message);
        Cursor = loading ? System.Windows.Input.Cursors.Wait : null;
    }

    private async Task RunInstallationFlowAsync()
    {
        if (ReleaseList.SelectedItem is not ReleaseRow rr || AssetList.SelectedItem is not AssetRow ar)
        {
            SetStatus("Pick a release and the x86_64.iso file first.");
            return;
        }

        var folder = FolderBox.Text.Trim();
        var iso = ar.Asset.Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
        if (!iso)
        {
            SetStatus("Pick the x86_64.iso to install DogeBox on this PC with Buddy.");
            return;
        }

        var systemDiskGb = _settings.VmSystemDiskGb;
        var dataDiskGb = _settings.VmDataDiskGb;

        Directory.CreateDirectory(folder);
        var dest = Path.Combine(folder, ar.Asset.Name);
        PersistUiSettings();

        CancelOp();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;
        var installFullySucceeded = false;

        try
        {
            VBoxLogText.Clear();
            VBoxCommandTrace.Set(AppendVBoxCommandLog);
            ReportInstall("Starting installation run. Activity log will show VirtualBox setup and VBoxManage commands.");

            SetStatus("Making sure VirtualBox is installed...");
            ProgressBar.Visibility = Visibility.Visible;
            ProgressBar.Height = 22;
            ProgressBar.IsIndeterminate = true;
            if (!await EnsureVirtualBoxAsync(ct).ConfigureAwait(true))
            {
                SetStatus("VirtualBox is required. Try running Buddy as Administrator, or install VirtualBox from virtualbox.org, then open Buddy again.");
                return;
            }

            ProgressBar.IsIndeterminate = false;

            var vboxPre = VirtualBoxProvisioner.FindVBoxManage();
            if (vboxPre is null)
            {
                SetStatus("VirtualBox disappeared from PATH. Restart Buddy or reboot, then try again.");
                return;
            }

            SetStatus("Waiting until VirtualBox can run commands (first launch after install can take a minute)...");
            ProgressBar.IsIndeterminate = true;
            if (!await VirtualBoxProvisioner.WaitUntilVBoxManageReadyAsync(vboxPre, TimeSpan.FromMinutes(12), ReportInstall, ct).ConfigureAwait(true))
            {
                SetStatus(
                    "VirtualBox is installed but Oracle COM is not ready (REGDB_E_CLASSNOTREG / VirtualBoxClientWrap). See the dialog for fix steps, then run Buddy again.");
                var vboxComHelp =
                    "Buddy could not run VirtualBox commands yet. The Oracle dialog \"Failed to acquire the VirtualBox COM object\" / REGDB_E_CLASSNOTREG means Windows has not registered VirtualBox's COM classes (or the install is damaged).\n\n" +
                    VirtualBoxProvisioner.UserHintWhenVBoxManageNotReady +
                    "\n\nThen close this dialog and run Buddy again. If it still fails, uninstall VirtualBox, reboot, and reinstall from https://www.virtualbox.org/";
                System.Windows.MessageBox.Show(
                    this,
                    vboxComHelp,
                    "VirtualBox – COM not registered",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            ProgressBar.IsIndeterminate = false;

            var vmName = VmNameFromReleaseTag(rr.Release.TagName);
            var vmExists = await VirtualBoxProvisioner.VmExistsAsync(vboxPre, vmName, ct).ConfigureAwait(true);
            var overwrite = ChkOverwriteExistingVm.IsChecked == true;
            if (vmExists && !overwrite)
            {
                SetStatus($"A VM named \"{vmName}\" already exists. Enable Replace existing VirtualBox VM on step 2, or remove that VM in VirtualBox, then try again.");
                return;
            }

            if (vmExists && overwrite)
            {
                var confirm = System.Windows.MessageBox.Show(
                    this,
                    $"Replace the existing VirtualBox VM \"{vmName}\"?\n\nBuddy will power it off if it is running, then remove that VM and its disks from VirtualBox. Your ISO download on disk is not deleted.",
                    "Replace VM?",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes)
                {
                    SetStatus("Cancelled. No changes were made.");
                    return;
                }
            }

            SetStatus($"Downloading {ar.Asset.Name}...");
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = 0;

            var url = new Uri(ar.Asset.BrowserDownloadUrl);
            var progress = new Progress<(long read, long? total)>(p =>
            {
                if (p.total is long total && total > 0)
                {
                    ProgressBar.Maximum = 100;
                    ProgressBar.Value = 100.0 * p.read / total;
                    SetStatus($"{FormatSize(p.read)} / {FormatSize(total)}");
                }
                else
                {
                    ProgressBar.IsIndeterminate = true;
                    SetStatus($"{FormatSize(p.read)} downloaded...");
                }
            });

            await _downloader.DownloadToFileAsync(url, dest, progress, ct).ConfigureAwait(true);

            if (!FileDownloader.TryVerifySha256(dest, ar.Asset.Digest, out var err))
            {
                SetStatus(err + ". Removing bad file.");
                try { File.Delete(dest); } catch { /* ignore */ }
                return;
            }

            SetStatus($"Saved: {dest}. Creating VM...");
            ProgressBar.Value = 100;

            var vbox = VirtualBoxProvisioner.FindVBoxManage();
            if (vbox is null)
            {
                SetStatus("VirtualBox disappeared from PATH. Restart Buddy or reboot, then try again.");
                return;
            }

            var systemDiskPath = Path.Combine(folder, $"{vmName}.vdi");
            var dataDiskPath = Path.Combine(folder, $"{vmName}-data.vdi");
            var systemDiskMb = systemDiskGb * 1024;
            var dataDiskMb = dataDiskGb * 1024;

            SetStatus("Creating VirtualBox VM...");
            ProgressBar.IsIndeterminate = true;
            var (ok, msg, vmUsesBridgedNic) = await VirtualBoxProvisioner.CreateDogeBoxVmAsync(
                vbox,
                vmName,
                dest,
                systemDiskPath,
                systemDiskMb,
                dataDiskPath,
                dataDiskMb,
                DefaultRamMb,
                overwrite,
                ct).ConfigureAwait(true);
            if (!ok)
            {
                SetStatus(msg);
                return;
            }

            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = 100;
            SetStatus(msg + " Starting VM and VirtualBox...");
            var (startOk, startMsg) = await VirtualBoxProvisioner.StartVmGuiAsync(vbox, vmName, ct).ConfigureAwait(true);
            if (!startOk)
            {
                SetStatus(startMsg);
                return;
            }

            if (!vmUsesBridgedNic)
            {
                for (var natAttempt = 0; natAttempt < 3; natAttempt++)
                {
                    if (natAttempt > 0)
                        await Task.Delay(1500, ct).ConfigureAwait(true);
                    var (natOk, natMsg) = await VirtualBoxProvisioner.EnsureNatForwardingOnRunningVmAsync(vbox, vmName, ct).ConfigureAwait(true);
                    if (natOk)
                        break;
                    if (natAttempt == 2)
                        SetStatus("NAT forwards could not be refreshed on the running VM. Try http://127.0.0.1:8080 anyway, or check port forwarding in VirtualBox for this VM. " + natMsg);
                }
            }
            else
            {
                Report("NIC1 is bridged - Buddy skips NAT port-forward refresh (not used on bridged adapters). Use the guest LAN IPv4 for any TCP port.");
            }

            await VirtualBoxProvisioner.TraceNatSummaryToLogAsync(vbox, vmName, ct).ConfigureAwait(true);

            await Task.Delay(600, ct).ConfigureAwait(true);

            bool portReady;
            string portHint;
            string? guestIp = null;

            if (vmUsesBridgedNic)
            {
                (portReady, portHint) = await DogeboxWebHelper.WaitForTcpPortOpenAsync(
                    DogeboxWebHelper.GuestNixosLanHost,
                    DogeboxWebHelper.ForwardGuestPort8080,
                    TimeSpan.FromSeconds(2),
                    TimeSpan.FromMinutes(12),
                    Report,
                    ct,
                    DogeboxWebHelper.BridgedVmAliveWaitLogPrefix).ConfigureAwait(true);
            }
            else
            {
                try
                {
                    guestIp = await VirtualBoxProvisioner.TryGetGuestIpAsync(
                        vbox,
                        vmName,
                        maxAttempts: 3,
                        TimeSpan.FromSeconds(2),
                        ct,
                        preferGuestLanForBridgedHost: false).ConfigureAwait(true);
                }
                catch
                {
                    /* ignore */
                }

                Report($"Waiting until DogeBox answers on http://127.0.0.1:{DogeboxWebHelper.ForwardHostPort8080} (NAT to guest port {DogeboxWebHelper.ForwardGuestPort8080}) ...");
                (portReady, portHint) = await DogeboxWebHelper.WaitForLoopbackPortOpenAsync(
                    DogeboxWebHelper.ForwardHostPort8080,
                    TimeSpan.FromSeconds(2),
                    TimeSpan.FromMinutes(6),
                    Report,
                    ct).ConfigureAwait(true);
            }

            if (!portReady && !string.IsNullOrEmpty(portHint))
                Report(portHint);

            var bridgedForUi = vmUsesBridgedNic;
            var guestIpForUi = guestIp;
            await Dispatcher.InvokeAsync(() =>
            {
                if (bridgedForUi && portReady)
                    DogeboxWebHelper.TryOpen($"http://{DogeboxWebHelper.GuestNixosLanHost}:{DogeboxWebHelper.ForwardGuestPort8080}");
                else if (!bridgedForUi)
                    DogeboxWebHelper.OpenPrimaryPanel();
                Activate();
                System.Windows.MessageBox.Show(
                    this,
                    DogeboxWebHelper.BuildAfterVmHelpText(bridgedForUi, guestIpForUi, vmUsesBridgedNic && portReady),
                    "DogeBox web UI",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(200, ct).ConfigureAwait(true);

            if (vmUsesBridgedNic)
            {
                SetStatus(
                    portReady
                        ? $"Done. VirtualBox and the VM should be open. Browser opened http://{DogeboxWebHelper.GuestNixosLanHost}:{DogeboxWebHelper.ForwardGuestPort8080}/ after the VM accepted TCP there."
                        : $"Done. VirtualBox and the VM should be open, but http://{DogeboxWebHelper.GuestNixosLanHost}:{DogeboxWebHelper.ForwardGuestPort8080}/ did not respond in time — open that URL manually when DogeBox is listening. Bridged needs your PC on a LAN.");
            }
            else
            {
                SetStatus(
                    $"Done. VirtualBox and the VM should be open. Browser used NAT http://127.0.0.1:{DogeboxWebHelper.ForwardHostPort8080}/ (Buddy also forwards many common ports on localhost; not every port).");
            }

            installFullySucceeded = true;
        }
        catch (OperationCanceledException)
        {
            SetStatus("Cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus("Error: " + ex.Message);
        }
        finally
        {
            VBoxCommandTrace.Set(null);
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Visibility = Visibility.Collapsed;
            ProgressBar.Height = 0;
            _installRunning = false;
            Cursor = null;
            if (installFullySucceeded)
                ShowInstallFinishedNav();
            else if (_wizardStep == 2 && !_installSessionFinished)
                ShowWizardStep(2);
            UpdatePrerequisiteDisplay();
        }
    }

    private void CancelOp()
    {
        try { _opCts?.Cancel(); } catch { /* */ }
        _opCts?.Dispose();
        _opCts = null;
    }

    private void SetStatus(string msg) => StatusText.Text = msg;

    protected override void OnClosed(EventArgs e)
    {
        CancelOp();
        _foundationSvgStream?.Dispose();
        _foundationSvgStream = null;
        _releases.Dispose();
        _downloader.Dispose();
        base.OnClosed(e);
    }
}
