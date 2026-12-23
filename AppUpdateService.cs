using Microsoft.Win32;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace W1sleyEdition;

public enum UpdateInstallKind
{
    Installer,
    Portable
}

public sealed class UpdateSettings
{
    public bool AutoCheckOnStartup { get; set; } = true;
    public bool ShowTrayNotification { get; set; } = true;
    public bool NotificationSoundEnabled { get; set; } = true;
    public string? LastRunVersion { get; set; }
    public string? SkippedVersion { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
}

public sealed class UpdateCheckResult
{
    public bool IsUpdateAvailable { get; init; }
    public bool IsSkipped { get; init; }
    public string CurrentVersionText { get; init; } = "0.0.0";
    public string LatestVersionText { get; init; } = "0.0.0";
    public string ReleaseTag { get; init; } = "";
    public string ReleaseName { get; init; } = "";
    public string ReleaseNotes { get; init; } = "";
    public DateTimeOffset? PublishedAt { get; init; }
    public string ReleasePageUrl { get; init; } = "https://github.com/07wess/W1SLEY-Edition/releases";
    public UpdateInstallKind InstallKind { get; init; }
    public string DownloadUrl { get; init; } = "";
    public string AssetFileName { get; init; } = "";
    public long AssetSizeBytes { get; init; }
    public string? ExpectedSha256 { get; init; }
    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.Now;
    public bool UsedFallbackSource { get; init; }

    public string InstallKindLabel => InstallKind == UpdateInstallKind.Installer
        ? "Kurulum Paketi (Setup)"
        : "Taşınabilir Paket (ZIP)";

    public string AssetSizeLabel => AssetSizeBytes > 0
        ? $"{AssetSizeBytes / 1024d / 1024d:N1} MB"
        : "Boyut bilinmiyor";
}

public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    double Percentage,
    double BytesPerSecond,
    string StageText);

public sealed class AppUpdateService
{
    private const string RepoOwner = "07wess";
    private const string RepoName = "W1SLEY-Edition";
    private const string LatestApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    private const string LatestWebUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";
    private const string InnoUninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{B50C1B4B-3837-471B-90AF-9184434B0D72}_is1";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly HttpClient SharedClient = CreateHttpClient();

    private readonly ActionLogger _logger;

    public AppUpdateService(ActionLogger logger)
    {
        _logger = logger;
    }

    public static string CurrentVersionText
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "0.4.12" : $"{v.Major}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}";
        }
    }

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? new Version(0, 4, 11) : new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));
        }
    }

    public static bool IsPackagedExecutable =>
        Path.GetFileName(Environment.ProcessPath ?? string.Empty)
            .Equals("W1SLEYEdition.exe", StringComparison.OrdinalIgnoreCase);

    public UpdateInstallKind DetectInstallKind()
    {
        var baseDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
        if (File.Exists(Path.Combine(baseDir, "unins000.exe")))
            return UpdateInstallKind.Installer;

        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var key = root.OpenSubKey(InnoUninstallKeyPath);
                var appPath = key?.GetValue("Inno Setup: App Path")?.ToString()
                              ?? key?.GetValue("InstallLocation")?.ToString();
                if (!string.IsNullOrWhiteSpace(appPath) &&
                    NormalizeDirectoryPath(appPath).Equals(baseDir, StringComparison.OrdinalIgnoreCase))
                {
                    return UpdateInstallKind.Installer;
                }
            }
            catch { }
        }

        return UpdateInstallKind.Portable;
    }

    public UpdateSettings LoadSettings()
    {
        try
        {
            if (File.Exists(AppPaths.UpdateSettingsPath))
            {
                var json = File.ReadAllText(AppPaths.UpdateSettingsPath);
                var loaded = JsonSerializer.Deserialize<UpdateSettings>(json);
                if (loaded is not null) return loaded;
            }
        }
        catch { }

        return new UpdateSettings();
    }

    public void SaveSettings(UpdateSettings settings)
    {
        try
        {
            AppPaths.EnsureCreated();
            File.WriteAllText(AppPaths.UpdateSettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch { }
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var settings = LoadSettings();
        var installKind = DetectInstallKind();

        ReleaseDescriptor? release = null;
        var usedFallback = false;

        try
        {
            release = await FetchLatestFromGitHubApiAsync(cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            release = await FetchLatestViaWebRedirectAsync(cancellationToken);
            usedFallback = true;
        }

        if (release is null)
            throw new InvalidOperationException("GitHub üzerinden son sürüm bilgisi alınamadı.");

        var latestVersion = ParseReleaseVersion(release.TagName)
            ?? throw new InvalidOperationException($"Geçersiz sürüm etiketi: {release.TagName}");
        var latestVersionText = $"{latestVersion.Major}.{Math.Max(0, latestVersion.Minor)}.{Math.Max(0, latestVersion.Build)}";

        var checksums = await TryFetchChecksumsAsync(release.ChecksumsUrl, cancellationToken);
        var chosenAsset = SelectAsset(release, installKind, latestVersionText);
        if (chosenAsset is null)
            throw new InvalidOperationException("Sürüm için indirilebilir uygun paket bulunamadı.");

        string? expectedSha256 = null;
        if (checksums.TryGetValue(chosenAsset.Name, out var checksumFromTxt))
            expectedSha256 = checksumFromTxt;
        else if (!string.IsNullOrWhiteSpace(chosenAsset.DigestSha256))
            expectedSha256 = chosenAsset.DigestSha256;

        var effectiveKind = chosenAsset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? UpdateInstallKind.Installer
            : UpdateInstallKind.Portable;

        var isUpdateAvailable = latestVersion > CurrentVersion;
        var isSkipped = isUpdateAvailable &&
                        !string.IsNullOrWhiteSpace(settings.SkippedVersion) &&
                        settings.SkippedVersion.Equals(latestVersionText, StringComparison.OrdinalIgnoreCase);

        settings.LastCheckedAt = DateTimeOffset.Now;
        SaveSettings(settings);

        return new UpdateCheckResult
        {
            IsUpdateAvailable = isUpdateAvailable,
            IsSkipped = isSkipped,
            CurrentVersionText = CurrentVersionText,
            LatestVersionText = latestVersionText,
            ReleaseTag = release.TagName,
            ReleaseName = string.IsNullOrWhiteSpace(release.Name) ? release.TagName : release.Name,
            ReleaseNotes = FormatReleaseNotes(release.Notes),
            PublishedAt = release.PublishedAt,
            ReleasePageUrl = release.HtmlUrl,
            InstallKind = effectiveKind,
            DownloadUrl = chosenAsset.DownloadUrl,
            AssetFileName = chosenAsset.Name,
            AssetSizeBytes = chosenAsset.SizeBytes,
            ExpectedSha256 = expectedSha256,
            CheckedAt = DateTimeOffset.Now,
            UsedFallbackSource = usedFallback
        };
    }

    public async Task<string> DownloadAndVerifyAsync(
        UpdateCheckResult update,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl) || string.IsNullOrWhiteSpace(update.AssetFileName))
            throw new InvalidOperationException("İndirilecek güncelleme paketi adresi geçersiz.");

        AppPaths.EnsureCreated();
        CleanOldUpdateFiles();

        var finalPath = Path.Combine(AppPaths.UpdatesDirectory, update.AssetFileName);
        var partPath = finalPath + ".part";

        try
        {
            using var response = await SharedClient.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? (update.AssetSizeBytes > 0 ? update.AssetSizeBytes : null);
            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                var watch = Stopwatch.StartNew();
                var lastReportMs = 0L;

                while (true)
                {
                    var read = await remoteStream.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    totalRead += read;

                    var elapsedMs = watch.ElapsedMilliseconds;
                    if (elapsedMs - lastReportMs >= 100 || (totalBytes.HasValue && totalRead >= totalBytes.Value))
                    {
                        lastReportMs = elapsedMs;
                        var pct = totalBytes.HasValue && totalBytes.Value > 0
                            ? Math.Clamp(totalRead * 100d / totalBytes.Value, 0d, 100d)
                            : 0d;
                        var speed = watch.Elapsed.TotalSeconds > 0.1
                            ? totalRead / watch.Elapsed.TotalSeconds
                            : 0d;
                        progress?.Report(new UpdateDownloadProgress(
                            totalRead,
                            totalBytes,
                            pct,
                            speed,
                            $"v{update.LatestVersionText} paketi indiriliyor…"));
                    }
                }
            }

            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(partPath, finalPath);

            if (!string.IsNullOrWhiteSpace(update.ExpectedSha256))
            {
                progress?.Report(new UpdateDownloadProgress(
                    new FileInfo(finalPath).Length,
                    new FileInfo(finalPath).Length,
                    100,
                    0,
                    "SHA-256 güvenlik doğrulaması yapılıyor…"));

                var actualHash = await ComputeSha256Async(finalPath, cancellationToken);
                if (!actualHash.Equals(update.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(finalPath); } catch { }
                    await _logger.LogAsync(new ActionLogEntry
                    {
                        Action = "Güncelleme doğrulama",
                        Detail = $"{update.AssetFileName} SHA-256 uyuşmazlığı nedeniyle reddedildi.",
                        Success = false
                    });
                    throw new InvalidDataException("İndirilen güncelleme paketinin SHA-256 doğrulaması başarısız oldu. Güvenlik nedeniyle kurulum durduruldu.");
                }
            }

            await _logger.LogAsync(new ActionLogEntry
            {
                Action = "Güncelleme indirildi",
                Detail = $"v{update.LatestVersionText} ({update.AssetFileName}) indirildi" +
                         (string.IsNullOrWhiteSpace(update.ExpectedSha256) ? "." : " ve SHA-256 doğrulandı."),
                Success = true
            });

            return finalPath;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }

    public void LaunchUpdaterScript(string packagePath, UpdateCheckResult update)
    {
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("İndirilen güncelleme paketi bulunamadı.", packagePath);

        if (!IsPackagedExecutable)
            throw new InvalidOperationException("Otomatik güncelleme kurulumu yalnızca derlenmiş W1SLEYEdition.exe çalıştırılırken uygulanabilir.");

        AppPaths.EnsureCreated();
        var appDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
        var exePath = Environment.ProcessPath!;
        var scriptPath = Path.Combine(AppPaths.UpdatesDirectory, "apply-update.ps1");
        var manifestPath = Path.Combine(AppPaths.UpdatesDirectory, "update-manifest.json");
        var updateResultPath = Path.Combine(AppPaths.UpdatesDirectory, "update-result.json");
        var updaterLogPath = Path.Combine(AppPaths.LogsDirectory, "updater.log");
        var innoLogPath = Path.Combine(AppPaths.LogsDirectory, "inno-setup.log");

        var manifest = new
        {
            TargetPid = Environment.ProcessId,
            PackagePath = packagePath,
            AppDir = appDir,
            ExePath = exePath,
            InstallKind = update.InstallKind.ToString(),
            TargetVersion = update.LatestVersionText,
            LogPath = updaterLogPath,
            InnoLogPath = innoLogPath,
            ResultPath = updateResultPath,
            UpdaterMutexName = App.UpdaterRunningMutexName,
            SingleInstanceMutexName = App.SingleInstanceMutexName
        };
        try { if (File.Exists(updateResultPath)) File.Delete(updateResultPath); } catch { }
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        const string scriptContent = """
param(
    [Parameter(Mandatory = $true)]
    [string]$ManifestPath
)

$ErrorActionPreference = 'Stop'
$manifest = Get-Content -LiteralPath $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json

function Write-UpdateLog([string]$msg) {
    try {
        $line = "[{0}] {1}" -f (Get-Date -Format 'o'), $msg
        Add-Content -LiteralPath $manifest.LogPath -Value $line -Encoding UTF8
    }
    catch { }
}

function Write-UpdateResult([bool]$success, [string]$message) {
    try {
        $result = [pscustomobject]@{
            Success = $success
            TargetVersion = [string]$manifest.TargetVersion
            Message = $message
            CompletedAt = (Get-Date -Format 'o')
        }
        $json = $result | ConvertTo-Json -Depth 3
        [System.IO.File]::WriteAllText($manifest.ResultPath, $json, [System.Text.Encoding]::UTF8)
    }
    catch { Write-UpdateLog "Güncelleme sonucu kaydedilemedi: $($_.Exception.Message)" }
}

$updaterMutex = $null
$ownsUpdaterMutex = $false
try {
    $updaterMutex = New-Object System.Threading.Mutex($false, [string]$manifest.UpdaterMutexName)
    try { $ownsUpdaterMutex = $updaterMutex.WaitOne(0) }
    catch [System.Threading.AbandonedMutexException] { $ownsUpdaterMutex = $true }
    if (-not $ownsUpdaterMutex) {
        Write-UpdateLog "Başka bir güncelleme işlemi zaten çalışıyor; bu kopya sonlandırılıyor."
        return
    }
}
catch {
    Write-UpdateLog "Güncelleme kilidi alınamadı: $($_.Exception.Message)"
}

$uiState = [hashtable]::Synchronized(@{
    Title = "W1SLEY Edition v$($manifest.TargetVersion) Güncelleniyor"
    Status = "Uygulama kapatılıyor, lütfen bekleyin…"
    Close = $false
})
$uiRunspace = $null
$uiPowerShell = $null

function Set-UiStatus([string]$text) {
    $uiState.Status = $text
}

function Start-UpdateSplash() {
    try {
        $uiRunspace = [runspacefactory]::CreateRunspace()
        $uiRunspace.ApartmentState = 'STA'
        $uiRunspace.ThreadOptions = 'ReuseThread'
        $uiRunspace.Open()
        $uiRunspace.SessionStateProxy.SetVariable('UiState', $uiState)

        $script:uiPowerShell = [powershell]::Create()
        $script:uiPowerShell.Runspace = $uiRunspace
        [void]$script:uiPowerShell.AddScript({
            Add-Type -AssemblyName System.Windows.Forms
            Add-Type -AssemblyName System.Drawing
            [System.Windows.Forms.Application]::EnableVisualStyles()

            $form = New-Object System.Windows.Forms.Form
            $form.Text = 'W1SLEY Edition Güncelleyici'
            $form.FormBorderStyle = 'None'
            $form.StartPosition = 'CenterScreen'
            $form.Size = New-Object System.Drawing.Size(440, 148)
            $form.BackColor = [System.Drawing.Color]::FromArgb(14, 17, 24)
            $form.ShowInTaskbar = $true
            $form.TopMost = $false

            $panel = New-Object System.Windows.Forms.Panel
            $panel.Dock = 'Fill'
            $panel.BackColor = [System.Drawing.Color]::FromArgb(14, 17, 24)
            $panel.Add_Paint({
                param($s, $e)
                $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(220, 46, 88), 1.5)
                $e.Graphics.DrawRectangle($pen, 0, 0, $s.Width - 1, $s.Height - 1)
                $pen.Dispose()
            })

            $kicker = New-Object System.Windows.Forms.Label
            $kicker.Text = 'W1SLEY EDITION • OTOMATİK GÜNCELLEME'
            $kicker.ForeColor = [System.Drawing.Color]::FromArgb(255, 128, 168)
            $kicker.Font = New-Object System.Drawing.Font('Segoe UI', 8, [System.Drawing.FontStyle]::Bold)
            $kicker.Location = New-Object System.Drawing.Point(22, 18)
            $kicker.Size = New-Object System.Drawing.Size(396, 18)

            $title = New-Object System.Windows.Forms.Label
            $title.Text = $UiState.Title
            $title.ForeColor = [System.Drawing.Color]::FromArgb(244, 245, 248)
            $title.Font = New-Object System.Drawing.Font('Segoe UI', 13, [System.Drawing.FontStyle]::Bold)
            $title.Location = New-Object System.Drawing.Point(22, 38)
            $title.Size = New-Object System.Drawing.Size(396, 26)

            $status = New-Object System.Windows.Forms.Label
            $status.Text = $UiState.Status
            $status.ForeColor = [System.Drawing.Color]::FromArgb(165, 172, 188)
            $status.Font = New-Object System.Drawing.Font('Segoe UI', 9.5)
            $status.Location = New-Object System.Drawing.Point(22, 68)
            $status.Size = New-Object System.Drawing.Size(396, 22)

            $bar = New-Object System.Windows.Forms.ProgressBar
            $bar.Style = 'Marquee'
            $bar.MarqueeAnimationSpeed = 28
            $bar.Location = New-Object System.Drawing.Point(22, 102)
            $bar.Size = New-Object System.Drawing.Size(396, 14)

            $hint = New-Object System.Windows.Forms.Label
            $hint.Text = 'İşlem bitince uygulama otomatik yeniden açılacak.'
            $hint.ForeColor = [System.Drawing.Color]::FromArgb(115, 122, 138)
            $hint.Font = New-Object System.Drawing.Font('Segoe UI', 8)
            $hint.Location = New-Object System.Drawing.Point(22, 122)
            $hint.Size = New-Object System.Drawing.Size(396, 16)

            $panel.Controls.AddRange(@($kicker, $title, $status, $bar, $hint))
            $form.Controls.Add($panel)

            $timer = New-Object System.Windows.Forms.Timer
            $timer.Interval = 120
            $timer.Add_Tick({
                $status.Text = $UiState.Status
                if ($UiState.Close) {
                    $timer.Stop()
                    $form.Close()
                }
            })
            $timer.Start()
            [void]$form.ShowDialog()
            $timer.Dispose()
            $form.Dispose()
        })
        [void]$script:uiPowerShell.BeginInvoke()
        return $uiRunspace
    }
    catch {
        return $null
    }
}

$stageDir = Join-Path (Split-Path -Parent $manifest.PackagePath) 'stage'
$backupDir = Join-Path (Split-Path -Parent $manifest.PackagePath) 'rollback'
$changedFiles = New-Object 'System.Collections.Generic.List[object]'
$updateSucceeded = $false
$failureMessage = ''
$normalizedAppDir = $manifest.AppDir.TrimEnd('\', '/')

function Stop-AppProcessesInDir() {
    Get-Process -Name 'W1SLEYEdition' -ErrorAction SilentlyContinue | ForEach-Object {
        try {
            $procPath = $_.MainModule.FileName
            if ($procPath -and $procPath.StartsWith($normalizedAppDir, [System.StringComparison]::OrdinalIgnoreCase)) {
                Write-UpdateLog "Aynı klasörden çalışan süreç kapatılıyor (PID $($_.Id))."
                Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
            }
        }
        catch { }
    }
}

function Test-FilesEqual([string]$sourcePath, [string]$destinationPath) {
    if (-not (Test-Path -LiteralPath $destinationPath -PathType Leaf)) { return $false }
    try {
        $sourceInfo = Get-Item -LiteralPath $sourcePath
        $destinationInfo = Get-Item -LiteralPath $destinationPath
        if ($sourceInfo.Length -ne $destinationInfo.Length) { return $false }
        $sourceHash = (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash
        $destinationHash = (Get-FileHash -LiteralPath $destinationPath -Algorithm SHA256).Hash
        return $sourceHash.Equals($destinationHash, [System.StringComparison]::OrdinalIgnoreCase)
    }
    catch { return $false }
}

function Copy-UpdateFile([string]$sourcePath, [string]$destinationPath) {
    $temporaryPath = "$destinationPath.w1sley-update.tmp"
    $lastError = $null
    for ($attempt = 1; $attempt -le 15; $attempt++) {
        try {
            if (Test-Path -LiteralPath $destinationPath -PathType Leaf) {
                try { [System.IO.File]::SetAttributes($destinationPath, [System.IO.FileAttributes]::Normal) } catch { }
            }

            $replaced = $false
            try {
                [System.IO.File]::Copy($sourcePath, $temporaryPath, $true)
                if (Test-Path -LiteralPath $destinationPath -PathType Leaf) {
                    [System.IO.File]::Replace($temporaryPath, $destinationPath, $null)
                }
                else {
                    [System.IO.File]::Move($temporaryPath, $destinationPath)
                }
                $replaced = $true
            }
            catch {
                try { if (Test-Path -LiteralPath $temporaryPath) { Remove-Item -LiteralPath $temporaryPath -Force } } catch { }
                [System.IO.File]::Copy($sourcePath, $destinationPath, $true)
                $replaced = $true
            }
            if ($replaced) { return }
        }
        catch {
            $lastError = $_.Exception.Message
            try { if (Test-Path -LiteralPath $temporaryPath) { Remove-Item -LiteralPath $temporaryPath -Force } } catch { }
            if ($attempt -eq 3 -or $attempt -eq 8) {
                Stop-AppProcessesInDir
            }
            if ($attempt -lt 15) {
                Start-Sleep -Milliseconds ([Math]::Min(2000, 400 + ($attempt * 250)))
            }
        }
    }
    throw "Dosya 15 denemede güncellenemedi: $destinationPath. $lastError"
}

$uiRunspace = Start-UpdateSplash

try {
    Write-UpdateLog "Güncelleme başlatıldı: v$($manifest.TargetVersion) ($($manifest.InstallKind))"
    Write-UpdateLog "Uygulamanın kapanması bekleniyor (PID $($manifest.TargetPid))."
    for ($i = 0; $i -lt 60; $i++) {
        if (-not (Get-Process -Id $manifest.TargetPid -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 250
    }
    if (Get-Process -Id $manifest.TargetPid -ErrorAction SilentlyContinue) {
        Write-UpdateLog "Hedef süreç 15 saniyede kapanmadı; zorla sonlandırılıyor (PID $($manifest.TargetPid))."
        Stop-Process -Id $manifest.TargetPid -Force -ErrorAction SilentlyContinue
        for ($i = 0; $i -lt 20; $i++) {
            if (-not (Get-Process -Id $manifest.TargetPid -ErrorAction SilentlyContinue)) { break }
            Start-Sleep -Milliseconds 250
        }
    }
    Stop-AppProcessesInDir

    if (Get-Process -Id $manifest.TargetPid -ErrorAction SilentlyContinue) {
        $failureMessage = 'W1SLEY Edition kapatılamadı. Açık uygulamaları kapatıp yeniden dene.'
        Write-UpdateLog $failureMessage
    }
    else {
        Start-Sleep -Milliseconds 700
        try {
            if ($manifest.InstallKind -eq 'Installer') {
                Set-UiStatus "v$($manifest.TargetVersion) kurulum paketi çalıştırılıyor…"
                Write-UpdateLog "Inno Setup sessiz güncelleme çalıştırılıyor: $($manifest.PackagePath)"
                $setupArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG=`"$($manifest.InnoLogPath)`" /DIR=`"$($manifest.AppDir)`""
                $setupProc = Start-Process -FilePath $manifest.PackagePath -ArgumentList $setupArgs -Wait -PassThru
                Write-UpdateLog "Kurulum çıkış kodu: $($setupProc.ExitCode)"
                if ($setupProc.ExitCode -ne 0) {
                    throw "Kurulum aracı hata kodu döndürdü: $($setupProc.ExitCode)"
                }
            }
            else {
                Add-Type -AssemblyName System.IO.Compression.FileSystem
                if (Test-Path -LiteralPath $stageDir) {
                    Remove-Item -LiteralPath $stageDir -Recurse -Force
                }
                if (Test-Path -LiteralPath $backupDir) {
                    Remove-Item -LiteralPath $backupDir -Recurse -Force
                }
                Set-UiStatus "v$($manifest.TargetVersion) paketi açılıyor…"
                Write-UpdateLog "Taşınabilir paket açılıyor: $($manifest.PackagePath)"
                [System.IO.Compression.ZipFile]::ExtractToDirectory($manifest.PackagePath, $stageDir)

                Set-UiStatus "v$($manifest.TargetVersion) dosyaları güncelleniyor…"
                $sourceFiles = Get-ChildItem -LiteralPath $stageDir -File -Recurse |
                    Sort-Object @{ Expression = { if ($_.Name -in @('W1SLEYEdition.dll', 'W1SLEYEdition.exe')) { 1 } else { 0 } } }, FullName
                $copiedCount = 0
                $skippedCount = 0
                foreach ($sourceFile in $sourceFiles) {
                    $relativePath = $sourceFile.FullName.Substring($stageDir.Length).TrimStart('\')
                    $destinationPath = Join-Path $manifest.AppDir $relativePath
                    if (Test-FilesEqual $sourceFile.FullName $destinationPath) {
                        $skippedCount++
                        continue
                    }

                    $hadOriginal = Test-Path -LiteralPath $destinationPath -PathType Leaf
                    $backupPath = Join-Path $backupDir $relativePath
                    if ($hadOriginal) {
                        New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force | Out-Null
                        Copy-UpdateFile $destinationPath $backupPath
                    }
                    $changedFiles.Add([pscustomobject]@{ Path = $destinationPath; BackupPath = $backupPath; Existed = $hadOriginal; Applied = $false })
                    New-Item -ItemType Directory -Path (Split-Path -Parent $destinationPath) -Force | Out-Null
                    Copy-UpdateFile $sourceFile.FullName $destinationPath
                    $changedFiles[$changedFiles.Count - 1].Applied = $true
                    $copiedCount++
                }
                Write-UpdateLog "Taşınabilir paket uygulandı: $copiedCount dosya güncellendi, $skippedCount aynı dosya atlandı."
            }

            $updateSucceeded = $true
            $failureMessage = "W1SLEY Edition v$($manifest.TargetVersion) güncellemesi tamamlandı."
            Write-UpdateLog $failureMessage
            Remove-Item -LiteralPath $manifest.PackagePath -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $ManifestPath -Force -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue }
            if (Test-Path -LiteralPath $backupDir) { Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue }
        }
        catch {
            $failureMessage = $_.Exception.Message
            Set-UiStatus "Güncelleme başarısız oldu, eski dosyalar geri yükleniyor…"
            Write-UpdateLog "Güncelleme hatası; eski dosyalar geri yükleniyor: $failureMessage"
            $rollbackSucceeded = $true
            for ($index = $changedFiles.Count - 1; $index -ge 0; $index--) {
                $change = $changedFiles[$index]
                if (-not $change.Applied) { continue }
                try {
                    if ($change.Existed -and (Test-Path -LiteralPath $change.BackupPath -PathType Leaf)) {
                        Copy-UpdateFile $change.BackupPath $change.Path
                    }
                    elseif (-not $change.Existed -and (Test-Path -LiteralPath $change.Path -PathType Leaf)) {
                        Remove-Item -LiteralPath $change.Path -Force
                    }
                }
                catch {
                    $rollbackSucceeded = $false
                    Write-UpdateLog "Geri alma hatası ($($change.Path)): $($_.Exception.Message)"
                }
            }
            if ($rollbackSucceeded) {
                $failureMessage = "Güncelleme uygulanamadı; eski dosyalar geri yüklendi. Ayrıntı: $failureMessage"
            }
            else {
                $failureMessage = "Güncelleme uygulanamadı ve tüm dosyalar geri alınamadı. Bilgisayarı yeniden başlatıp tekrar dene. Ayrıntı: $failureMessage"
            }
            Write-UpdateLog $failureMessage
        }
    }

    Write-UpdateResult $updateSucceeded $failureMessage
}
finally {
    Set-UiStatus "W1SLEY Edition yeniden başlatılıyor…"
    $uiState.Close = $true
    Start-Sleep -Milliseconds 250
    try { if ($script:uiPowerShell) { $script:uiPowerShell.Dispose() } } catch { }
    try { if ($uiRunspace) { $uiRunspace.Close(); $uiRunspace.Dispose() } } catch { }
    if ($ownsUpdaterMutex -and $updaterMutex) {
        try { $updaterMutex.ReleaseMutex() } catch { }
    }
    if ($updaterMutex) {
        try { $updaterMutex.Dispose() } catch { }
    }
}

if ((Test-Path -LiteralPath $manifest.ExePath) -and
    -not (Get-Process -Id $manifest.TargetPid -ErrorAction SilentlyContinue)) {
    for ($waitIdx = 0; $waitIdx -lt 20; $waitIdx++) {
        $existingMutex = $null
        try {
            if ([System.Threading.Mutex]::TryOpenExisting([string]$manifest.SingleInstanceMutexName, [ref]$existingMutex)) {
                $existingMutex.Dispose()
                Start-Sleep -Milliseconds 150
                continue
            }
        }
        catch { }
        break
    }
    Write-UpdateLog "Uygulama yeniden başlatılıyor: $($manifest.ExePath)"
    Start-Process -FilePath $manifest.ExePath -WorkingDirectory $manifest.AppDir
}
""";

        File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        _logger.Log("Güncelleme uygulanıyor", $"v{update.LatestVersionText} için yeniden başlatmalı güncelleme başlatıldı.", true, null);

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" -ManifestPath \"{manifestPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppPaths.UpdatesDirectory
        };
        Process.Start(startInfo);
    }

    public void CleanOldUpdateFiles()
    {
        try
        {
            if (App.IsUpdaterRunning() || !Directory.Exists(AppPaths.UpdatesDirectory)) return;
            foreach (var file in Directory.EnumerateFiles(AppPaths.UpdatesDirectory))
            {
                var name = Path.GetFileName(file);
                if (name.Equals("apply-update.ps1", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("update-manifest.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("update-result.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                try { File.Delete(file); } catch { }
            }
            var stageDir = Path.Combine(AppPaths.UpdatesDirectory, "stage");
            if (Directory.Exists(stageDir))
            {
                try { Directory.Delete(stageDir, recursive: true); } catch { }
            }
            var rollbackDir = Path.Combine(AppPaths.UpdatesDirectory, "rollback");
            if (Directory.Exists(rollbackDir))
            {
                try { Directory.Delete(rollbackDir, recursive: true); } catch { }
            }
        }
        catch { }
    }

    private static async Task<ReleaseDescriptor?> FetchLatestFromGitHubApiAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestApiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await SharedClient.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub API HTTP {(int)response.StatusCode}");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
        var name = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
        var body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";
        var htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() ?? LatestWebUrl : LatestWebUrl;
        DateTimeOffset? publishedAt = root.TryGetProperty("published_at", out var pubProp) &&
                                      DateTimeOffset.TryParse(pubProp.GetString(), out var parsedDate)
            ? parsedDate
            : null;

        var assets = new List<ReleaseAssetDescriptor>();
        string? checksumsUrl = null;
        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                var assetName = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                var downloadUrl = asset.TryGetProperty("browser_download_url", out var dl) ? dl.GetString() ?? "" : "";
                var size = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var parsedSize) ? parsedSize : 0L;
                string? digest = null;
                if (asset.TryGetProperty("digest", out var dg) && dg.GetString() is string dStr &&
                    dStr.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    digest = dStr["sha256:".Length..].Trim();
                }

                if (assetName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl = downloadUrl;
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(assetName) && !string.IsNullOrWhiteSpace(downloadUrl))
                    assets.Add(new ReleaseAssetDescriptor(assetName, downloadUrl, size, digest));
            }
        }

        return new ReleaseDescriptor(tagName, name, body, htmlUrl, publishedAt, checksumsUrl, assets);
    }

    private static async Task<ReleaseDescriptor?> FetchLatestViaWebRedirectAsync(CancellationToken ct)
    {
        using var response = await SharedClient.GetAsync(LatestWebUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var finalUri = response.RequestMessage?.RequestUri?.ToString() ?? "";
        var marker = "/releases/tag/";
        var idx = finalUri.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;

        var tag = finalUri[(idx + marker.Length)..].Trim('/');
        var qIdx = tag.IndexOf('?');
        if (qIdx >= 0) tag = tag[..qIdx];
        if (string.IsNullOrWhiteSpace(tag)) return null;

        var parsed = ParseReleaseVersion(tag);
        if (parsed is null) return null;
        var ver = $"{parsed.Major}.{Math.Max(0, parsed.Minor)}.{Math.Max(0, parsed.Build)}";
        var encodedTag = Uri.EscapeDataString(tag);
        var baseDownload = $"https://github.com/{RepoOwner}/{RepoName}/releases/download/{encodedTag}";

        var assets = new List<ReleaseAssetDescriptor>();
        string? checksumsUrl = null;
        try
        {
            var expandedUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/expanded_assets/{encodedTag}";
            var html = await SharedClient.GetStringAsync(expandedUrl, ct);
            var hrefPattern = new Regex(
                @"href=""/" + Regex.Escape(RepoOwner) + "/" + Regex.Escape(RepoName) + @"/releases/download/[^""/]+/([^""/?#]+)""",
                RegexOptions.IgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in hrefPattern.Matches(html))
            {
                var fileName = Uri.UnescapeDataString(match.Groups[1].Value);
                if (string.IsNullOrWhiteSpace(fileName) || !seen.Add(fileName)) continue;

                var downloadUrl = $"{baseDownload}/{Uri.EscapeDataString(fileName)}";
                if (fileName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl = downloadUrl;
                    continue;
                }

                if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    assets.Add(new ReleaseAssetDescriptor(fileName, downloadUrl, 0, null));
                }
            }
        }
        catch { }

        if (assets.Count == 0)
        {
            checksumsUrl ??= $"{baseDownload}/SHA256SUMS.txt";
            assets.Add(new("W1SLEY-Edition-Setup-x64.exe", $"{baseDownload}/W1SLEY-Edition-Setup-x64.exe", 0, null));
            assets.Add(new($"W1SLEY-Edition-{ver}-win-x64.zip", $"{baseDownload}/W1SLEY-Edition-{ver}-win-x64.zip", 0, null));
        }

        return new ReleaseDescriptor(
            tag,
            tag,
            "GitHub API geçici olarak sınırlandığı için doğrudan sürüm sayfasından okundu.",
            finalUri,
            null,
            checksumsUrl,
            assets);
    }

    private static async Task<Dictionary<string, string>> TryFetchChecksumsAsync(string? checksumsUrl, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(checksumsUrl)) return map;

        try
        {
            var content = await SharedClient.GetStringAsync(checksumsUrl, ct);
            foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = rawLine.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].Length == 64)
                    map[parts[^1].Trim()] = parts[0].Trim();
            }
        }
        catch { }

        return map;
    }

    private static ReleaseAssetDescriptor? SelectAsset(ReleaseDescriptor release, UpdateInstallKind preferredKind, string versionText)
    {
        var installerAsset = release.Assets.FirstOrDefault(a =>
            a.Name.Equals("W1SLEY-Edition-Setup-x64.exe", StringComparison.OrdinalIgnoreCase))
            ?? release.Assets.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

        var portableAsset = release.Assets.FirstOrDefault(a =>
            a.Name.Equals($"W1SLEY-Edition-{versionText}-win-x64.zip", StringComparison.OrdinalIgnoreCase))
            ?? release.Assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

        return preferredKind == UpdateInstallKind.Installer
            ? installerAsset ?? portableAsset
            : portableAsset ?? installerAsset;
    }

    private static string FormatReleaseNotes(string? rawNotes)
    {
        if (string.IsNullOrWhiteSpace(rawNotes))
            return "Bu sürüm için sürüm notu GitHub üzerinde yer alıyor.";

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var formatted = new List<string>();
        foreach (var rawLine in rawNotes.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (formatted.Count > 0 && formatted[^1].Length > 0)
                    formatted.Add("");
                continue;
            }

            line = line.Replace("**", "");
            if (line.StartsWith("### ")) line = line[4..].ToUpperInvariant();
            else if (line.StartsWith("## ")) line = line[3..].ToUpperInvariant();
            else if (line.StartsWith("# ")) line = line[2..].ToUpperInvariant();
            else if (line.StartsWith("- ") || line.StartsWith("* ")) line = "• " + line[2..];

            if (!seen.Add(line)) continue;
            formatted.Add(line);
        }

        while (formatted.Count > 0 && formatted[^1].Length == 0)
            formatted.RemoveAt(formatted.Count - 1);

        return formatted.Count == 0
            ? "Bu sürüm için sürüm notu GitHub üzerinde yer alıyor."
            : string.Join(Environment.NewLine, formatted);
    }

    public static string GetReleaseNotesForVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "";
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md");
            if (!File.Exists(path)) return "";

            var lines = File.ReadAllLines(path, Encoding.UTF8);
            var heading = $"## v{version}";
            var start = Array.FindIndex(lines, line =>
                line.Trim().Equals(heading, StringComparison.OrdinalIgnoreCase));
            if (start < 0) return "";

            var nextLine = start + 1;
            var end = nextLine < lines.Length
                ? Array.FindIndex(lines, nextLine, line =>
                    line.TrimStart().StartsWith("## v", StringComparison.OrdinalIgnoreCase))
                : -1;
            if (end < 0) end = lines.Length;

            return FormatReleaseNotes(string.Join(Environment.NewLine, lines[nextLine..end]));
        }
        catch
        {
            return "";
        }
    }

    public static Version? ParseReleaseVersion(string? tagOrVersion)
    {
        if (string.IsNullOrWhiteSpace(tagOrVersion)) return null;
        var cleaned = tagOrVersion.Trim().TrimStart('v', 'V');
        var suffixIdx = cleaned.IndexOfAny(['-', '+']);
        if (suffixIdx >= 0) cleaned = cleaned[..suffixIdx];
        if (!Version.TryParse(cleaned, out var parsed)) return null;
        return new Version(parsed.Major, Math.Max(0, parsed.Minor), Math.Max(0, parsed.Build));
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash);
    }

    private static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("W1SLEY-Edition-Updater/1.0");
        return client;
    }

    private sealed record ReleaseAssetDescriptor(string Name, string DownloadUrl, long SizeBytes, string? DigestSha256);
    private sealed record ReleaseDescriptor(
        string TagName,
        string Name,
        string Notes,
        string HtmlUrl,
        DateTimeOffset? PublishedAt,
        string? ChecksumsUrl,
        List<ReleaseAssetDescriptor> Assets);
}
