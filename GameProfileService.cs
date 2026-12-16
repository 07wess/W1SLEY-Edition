using System.Diagnostics;
using System.Text.Json;

namespace W1sleyEdition;

public sealed class GameProfileService(
    PowerModeService powerModes,
    ProcessOptimizationService optimizer,
    NetworkOptimizationService network,
    ActionLogger logger)
{
    private readonly PowerModeService _powerModes = powerModes;
    private readonly ProcessOptimizationService _optimizer = optimizer;
    private readonly NetworkOptimizationService _network = network;
    private readonly ActionLogger _logger = logger;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly Dictionary<ProcessIdentity, ProcessPriorityClass> _originalPriorities = [];
    private readonly Dictionary<string, GameProfile> _activePriorityProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _activePriorityNetworkPolicies = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _manualPresetIds = new(StringComparer.OrdinalIgnoreCase);
    private ActiveSession? _active;

    public bool IsActive => _active is not null || _activePriorityProfiles.Count > 0;
    public bool HasActivePreset => _manualPresetIds.Count > 0;
    public string ActivePresetName => _manualPresetIds
        .Select(id => _activePriorityProfiles.GetValueOrDefault(id)?.Name)
        .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "";
    public string ActiveProfileName => _active?.Profile.Name
        ?? string.Join(", ", _activePriorityProfiles.Values.Select(profile => profile.Name));
    public event EventHandler<GameSessionChangedEventArgs>? SessionChanged;

    public IReadOnlyList<GameProfile> Load()
    {
        RestorePersistedPriorities();
        if (!File.Exists(AppPaths.ProfilesPath)) return [];
        try
        {
            var profiles = JsonSerializer.Deserialize<List<GameProfile>>(File.ReadAllText(AppPaths.ProfilesPath)) ?? [];
            foreach (var profile in profiles)
            {
                if (profile.Mode is not (PowerMode.AggressivePerformance or PowerMode.FullPerformance or PowerMode.StablePerformance))
                    profile.Mode = PowerMode.StablePerformance;
                if (!Enum.IsDefined(profile.ProfileType)) profile.ProfileType = WorkloadProfileType.Game;
                if (profile.Cs2MaxMatchmakingPing != 0 && (profile.Cs2MaxMatchmakingPing < 25 || profile.Cs2MaxMatchmakingPing > 350))
                    profile.Cs2MaxMatchmakingPing = 0;
                profile.BackgroundUploadLimitMbps = Math.Clamp(profile.BackgroundUploadLimitMbps, 1, 100);
            }
            return profiles;
        }
        catch { return []; }
    }

    public void Save(IEnumerable<GameProfile> profiles)
    {
        AppPaths.EnsureCreated();
        File.WriteAllText(AppPaths.ProfilesPath, JsonSerializer.Serialize(profiles, _jsonOptions));
    }

    public async Task<string> LaunchAsync(GameProfile profile)
    {
        await _sessionGate.WaitAsync();
        try
        {
            ValidateProfile(profile);
            if (profile.UsePriorityPolicy)
                return await LaunchPriorityProfileAsync(profile);
            if (_active is not null) throw new InvalidOperationException($"Önce aktif '{_active.Profile.Name}' oturumunun bitmesini bekle.");
            if (_activePriorityProfiles.Count > 0)
                throw new InvalidOperationException("Önce etkin uygulama profilinin bitmesini bekle.");

            using var existing = FindTriggerProcess(profile);
            if (existing is not null)
            {
                await BeginSessionAsync(profile, existing, "W1SLEY başlatıcısı mevcut oyuna bağlandı");
                return $"{profile.Name} zaten açıktı; profil mevcut oyuna uygulandı.";
            }

            await BeginSessionAsync(profile, null, "W1SLEY başlatıcısından açıldı");
            return $"{profile.Name} W1SLEY üzerinden başlatıldı.";
        }
        finally { _sessionGate.Release(); }
    }

    public async Task<string?> PollAsync(IEnumerable<GameProfile> profiles)
    {
        if (!await _sessionGate.WaitAsync(0)) return null;
        try
        {
            if (_active is not null)
            {
                if (!IsRunning(_active.ProcessId))
                {
                    await EndSessionInternalAsync();
                }
            }

            if (_active is null && _activePriorityProfiles.Count == 0)
            {
                foreach (var profile in profiles.Where(profile => profile.Enabled && !profile.UsePriorityPolicy && File.Exists(profile.ExecutablePath)))
                {
                    if (profile.Mode == PowerMode.AggressivePerformance && !profile.RiskAcknowledged)
                        continue;
                    using var process = FindTriggerProcess(profile);
                    if (process is null) continue;
                    await BeginSessionAsync(profile, process, "Otomatik algılandı");
                    break;
                }
            }

            string? changedProfiles = null;
            if (_active is null)
            {
                var policyProfiles = profiles
                    .Where(profile => profile.Enabled && profile.UsePriorityPolicy && File.Exists(profile.ExecutablePath))
                    .ToList();
                changedProfiles = await UpdateActivePriorityProfilesAsync(policyProfiles);
                ReconcileManagedPriorities();
            }
            if (changedProfiles is not null) return changedProfiles;
            return null;
        }
        finally { _sessionGate.Release(); }
    }

    public async Task StopAsync()
    {
        await _sessionGate.WaitAsync();
        try
        {
            await EndSessionInternalAsync();
            var stoppedProfiles = _activePriorityProfiles.Values.ToList();
            _activePriorityProfiles.Clear();
            _manualPresetIds.Clear();
            foreach (var sessionId in _activePriorityNetworkPolicies.Values.ToList())
                await _network.RemoveBackgroundUploadLimitAsync(sessionId);
            _activePriorityNetworkPolicies.Clear();
            ReconcileManagedPriorities();
            foreach (var profile in stoppedProfiles)
            {
                SessionChanged?.Invoke(this, new GameSessionChangedEventArgs(false, profile.Name,
                    profile.ProfileTypeLabel, $"{profile.Name} profili durduruldu; değiştirilen işlem öncelikleri geri yüklendi."));
            }
        }
        finally { _sessionGate.Release(); }
    }

    public async Task<string> ApplyPresetAsync(GameProfile profile)
    {
        await _sessionGate.WaitAsync();
        try
        {
            if (_active is not null)
                throw new InvalidOperationException($"Önce aktif '{_active.Profile.Name}' oturumunun bitmesini bekle.");
            if (!profile.UsePriorityPolicy ||
                !ParseProcessNames(profile.PriorityProcesses).Any() && !ParseProcessNames(profile.BackgroundProcesses).Any())
                throw new InvalidOperationException("Hazır modda dengelenecek bir uygulama bulunamadı.");

            var replacedPresets = _manualPresetIds
                .Select(id => _activePriorityProfiles.GetValueOrDefault(id))
                .Where(existing => existing is not null)
                .Cast<GameProfile>()
                .ToList();
            foreach (var id in _manualPresetIds) _activePriorityProfiles.Remove(id);
            _manualPresetIds.Clear();

            _activePriorityProfiles[profile.Id] = profile;
            _manualPresetIds.Add(profile.Id);
            ReconcileManagedPriorities();

            foreach (var replaced in replacedPresets)
                SessionChanged?.Invoke(this, new GameSessionChangedEventArgs(false, replaced.Name,
                    replaced.ProfileTypeLabel, $"{replaced.Name} modu değiştirildi; yeni hazır mod uygulanıyor."));

            var detail = BuildPriorityPolicyDetail(profile);
            await _logger.LogAsync(new ActionLogEntry
            {
                Action = "Hazır kullanım modu başladı",
                Detail = $"{profile.Name} ({profile.ProfileTypeLabel}); {detail}",
                Success = true
            });
            SessionChanged?.Invoke(this, new GameSessionChangedEventArgs(true, profile.Name,
                profile.ProfileTypeLabel, detail));
            return $"{profile.Name} modu etkin; eşleşen uygulamalar açıkken geçici işlem önceliği uygulanır.";
        }
        finally { _sessionGate.Release(); }
    }

    public async Task<string> StopPresetsAsync()
    {
        await _sessionGate.WaitAsync();
        try
        {
            var stoppedPresets = _manualPresetIds
                .Select(id => _activePriorityProfiles.GetValueOrDefault(id))
                .Where(profile => profile is not null)
                .Cast<GameProfile>()
                .ToList();
            foreach (var id in _manualPresetIds) _activePriorityProfiles.Remove(id);
            _manualPresetIds.Clear();
            ReconcileManagedPriorities();

            foreach (var profile in stoppedPresets)
            {
                var detail = $"{profile.Name} modu durduruldu; özgün işlem öncelikleri geri yüklendi.";
                await _logger.LogAsync(new ActionLogEntry
                {
                    Action = "Hazır kullanım modu durduruldu",
                    Detail = detail,
                    Success = true
                });
                SessionChanged?.Invoke(this, new GameSessionChangedEventArgs(false, profile.Name,
                    profile.ProfileTypeLabel, detail));
            }

            return stoppedPresets.Count == 0
                ? "Etkin bir hazır mod yok."
                : "Hazır mod durduruldu; özgün işlem öncelikleri geri yüklendi.";
        }
        finally { _sessionGate.Release(); }
    }

    private async Task<string> LaunchPriorityProfileAsync(GameProfile profile)
    {
        if (_active is not null)
            throw new InvalidOperationException($"Önce aktif '{_active.Profile.Name}' oturumunun bitmesini bekle.");
        if (_activePriorityProfiles.ContainsKey(profile.Id))
            return $"{profile.Name} profili zaten etkin.";

        using var existing = FindTriggerProcess(profile);
        Process? started = null;
        string? networkPolicySession = null;
        try
        {
            if (existing is null && IsCs2Profile(profile) && profile.Cs2MaxMatchmakingPing is >= 25 and <= 350 &&
                !await _network.SetCs2MaxMatchmakingPingAsync(profile.Cs2MaxMatchmakingPing))
                throw new InvalidOperationException("CS2 eşleştirme ping sınırı uygulanamadı. CS2 kapalı ve ayar dosyası mevcut olmalı.");

            if (existing is null)
            {
                started = Process.Start(new ProcessStartInfo
                {
                    FileName = profile.ExecutablePath,
                    WorkingDirectory = Path.GetDirectoryName(profile.ExecutablePath) ?? AppContext.BaseDirectory,
                    UseShellExecute = true
                });
                if (started is null) throw new InvalidOperationException("Uygulama başlatılamadı.");
                await Task.Delay(350);
                if (started.HasExited) throw new InvalidOperationException("Uygulama başlatıldıktan hemen sonra kapandı.");
            }

            networkPolicySession = await ApplyProfileUploadLimitAsync(profile);
            _activePriorityProfiles[profile.Id] = profile;
            if (networkPolicySession is not null) _activePriorityNetworkPolicies[profile.Id] = networkPolicySession;
            ReconcileManagedPriorities();
            var detail = BuildPriorityPolicyDetail(profile);
            await _logger.LogAsync(new ActionLogEntry
            {
                Action = "Uygulama profili başladı",
                Detail = $"{profile.Name} ({profile.ProfileTypeLabel}); {detail}",
                Success = true
            });
            SessionChanged?.Invoke(this, new GameSessionChangedEventArgs(true, profile.Name,
                profile.ProfileTypeLabel, detail));
            return existing is null
                ? $"{profile.Name} profili açıldı; işlem öncelikleri dengeleniyor."
                : profile.Cs2MaxMatchmakingPing is >= 25 and <= 350 && IsCs2Profile(profile)
                    ? $"{profile.Name} zaten açıktı; işlem profili bağlandı. CS2 ping sınırı sonraki başlatmada etkinleşir."
                    : $"{profile.Name} zaten açıktı; profil mevcut uygulamaya bağlandı.";
        }
        catch
        {
            _activePriorityProfiles.Remove(profile.Id);
            if (networkPolicySession is not null) await _network.RemoveBackgroundUploadLimitAsync(networkPolicySession);
            _activePriorityNetworkPolicies.Remove(profile.Id);
            ReconcileManagedPriorities();
            throw;
        }
        finally { started?.Dispose(); }
    }

    private async Task<string?> UpdateActivePriorityProfilesAsync(IReadOnlyList<GameProfile> profiles)
    {
        string? status = null;
        var profilesById = profiles.ToDictionary(profile => profile.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var existing in _activePriorityProfiles.Keys.ToList())
        {
            if (_manualPresetIds.Contains(existing)) continue;
            if (profilesById.TryGetValue(existing, out var latest) && HasRunningTrigger(latest))
            {
                _activePriorityProfiles[existing] = latest;
                continue;
            }

            var ended = _activePriorityProfiles[existing];
            _activePriorityProfiles.Remove(existing);
            if (_activePriorityNetworkPolicies.Remove(existing, out var endedNetworkPolicy))
                await _network.RemoveBackgroundUploadLimitAsync(endedNetworkPolicy);
            var detail = $"{ended.Name} kapandı; değiştirilen işlem öncelikleri geri yüklendi.";
            _ = _logger.LogAsync(new ActionLogEntry { Action = "Uygulama profili bitti", Detail = detail, Success = true });
            SessionChanged?.Invoke(this, new GameSessionChangedEventArgs(false, ended.Name,
                ended.ProfileTypeLabel, detail));
            status = detail;
        }

        foreach (var profile in profiles)
        {
            if (_activePriorityProfiles.ContainsKey(profile.Id) || !HasRunningTrigger(profile)) continue;
            _activePriorityProfiles[profile.Id] = profile;
            var networkPolicy = await ApplyProfileUploadLimitAsync(profile);
            if (networkPolicy is not null) _activePriorityNetworkPolicies[profile.Id] = networkPolicy;
            var detail = BuildPriorityPolicyDetail(profile);
            _ = _logger.LogAsync(new ActionLogEntry
            {
                Action = "Uygulama profili başladı",
                Detail = $"{profile.Name} ({profile.ProfileTypeLabel}); {detail}",
                Success = true
            });
            SessionChanged?.Invoke(this, new GameSessionChangedEventArgs(true, profile.Name,
                profile.ProfileTypeLabel, detail));
            status = $"{profile.Name} profili algılandı; işlem öncelikleri dengeleniyor.";
        }

        return status;
    }

    private async Task<string?> ApplyProfileUploadLimitAsync(GameProfile profile)
    {
        if (!profile.LimitBackgroundUpload) return null;
        try
        {
            var backgroundNames = ParseProcessNames(profile.BackgroundProcesses);
            var protectedNames = ParseProcessNames(profile.ProtectedProcesses)
                .Append(Path.GetFileNameWithoutExtension(profile.ExecutablePath));
            if (!backgroundNames.Any())
            {
                await _logger.LogAsync(new ActionLogEntry
                {
                    Action = "Oyun ağı dengeleme",
                    Detail = $"{profile.Name} profilinde arka plan ağı sınırı açık ancak sınırlandırılacak uygulama seçilmedi.",
                    Success = false
                });
                return null;
            }
            var sessionId = Guid.NewGuid().ToString("N");
            return await _network.ApplyBackgroundUploadLimitAsync(
                backgroundNames, protectedNames, profile.BackgroundUploadLimitMbps, sessionId);
        }
        catch (Exception ex)
        {
            await _logger.LogAsync(new ActionLogEntry
            {
                Action = "Oyun ağı dengeleme",
                Detail = $"{profile.Name} için arka plan ağ sınırı uygulanamadı.",
                Success = false,
                Error = ex.Message
            });
            return null;
        }
    }

    private static bool IsCs2Profile(GameProfile profile) =>
        Path.GetFileName(profile.ExecutablePath).Equals("cs2.exe", StringComparison.OrdinalIgnoreCase);

    private void ReconcileManagedPriorities()
    {
        if (_active is not null) return;
        var activeProfiles = _active is null ? _activePriorityProfiles.Values.ToList() : [];
        var priorityNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var protectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var balancingProtectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var backgroundNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trackedProcessIds = _originalPriorities.Keys.Select(key => key.ProcessId).ToHashSet();
        foreach (var profile in activeProfiles)
        {
            foreach (var name in ParseProcessNames(profile.PriorityProcesses)) priorityNames.Add(name);
            var triggerName = Path.GetFileNameWithoutExtension(profile.ExecutablePath);
            if (!string.IsNullOrWhiteSpace(triggerName)) priorityNames.Add(triggerName);
            foreach (var name in ParseProcessNames(profile.ProtectedProcesses)) protectedNames.Add(name);
            if (profile.ProfileType != WorkloadProfileType.Game)
                foreach (var name in ParseProcessNames(profile.ProtectedProcesses)) balancingProtectedNames.Add(name);
            foreach (var name in ParseProcessNames(profile.BackgroundProcesses)) backgroundNames.Add(name);
        }

        var seen = new HashSet<ProcessIdentity>();
        var processes = Process.GetProcesses();
        var runningNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in processes)
        {
            try { if (!process.HasExited) runningNames.Add(process.ProcessName); }
            catch { }
        }
        var protectedWorkloadIsRunning = balancingProtectedNames.Any(runningNames.Contains);

        foreach (var process in processes)
        {
            try
            {
                if (process.Id == Environment.ProcessId || process.HasExited) continue;
                var name = process.ProcessName;
                var isConfigured = priorityNames.Contains(name) || protectedNames.Contains(name) ||
                    backgroundNames.Contains(name) || trackedProcessIds.Contains(process.Id);
                if (!isConfigured) continue;
                var identity = GetProcessIdentity(process);
                if (identity is null) continue;
                var hasSnapshot = _originalPriorities.TryGetValue(identity.Value, out var originalPriority);

                if (ProcessOptimizationService.IsProtected(name))
                {
                    if (hasSnapshot) RestoreProcessPriority(process, identity.Value, originalPriority);
                    continue;
                }

                if (protectedNames.Contains(name))
                {
                    if (hasSnapshot) RestoreProcessPriority(process, identity.Value, originalPriority);
                    continue;
                }

                ProcessPriorityClass? desired = null;
                if (priorityNames.Contains(name))
                    desired = protectedWorkloadIsRunning ? ProcessPriorityClass.Normal : ProcessPriorityClass.AboveNormal;
                else if (backgroundNames.Contains(name)) desired = ProcessPriorityClass.BelowNormal;

                if (desired is null)
                {
                    if (hasSnapshot) RestoreProcessPriority(process, identity.Value, originalPriority);
                    continue;
                }

                seen.Add(identity.Value);
                if (!hasSnapshot)
                {
                    try
                    {
                        originalPriority = process.PriorityClass;
                        _originalPriorities[identity.Value] = originalPriority;
                        hasSnapshot = true;
                        PersistPriorityBackups();
                    }
                    catch { continue; }
                }

                if (originalPriority is ProcessPriorityClass.High or ProcessPriorityClass.RealTime) continue;
                try
                {
                    if (process.PriorityClass != desired.Value) process.PriorityClass = desired.Value;
                }
                catch { }
            }
            catch { }
            finally { process.Dispose(); }
        }

        var staleKeys = _originalPriorities.Keys.Where(key => !seen.Contains(key)).ToList();
        foreach (var stale in staleKeys)
            _originalPriorities.Remove(stale);
        if (staleKeys.Count > 0) PersistPriorityBackups();
    }

    private void RestoreProcessPriority(Process process, ProcessIdentity identity, ProcessPriorityClass originalPriority)
    {
        try
        {
            if (!process.HasExited && process.PriorityClass != originalPriority)
                process.PriorityClass = originalPriority;
        }
        catch { }
        _originalPriorities.Remove(identity);
        PersistPriorityBackups();
    }

    private void RestorePersistedPriorities()
    {
        try
        {
            if (!File.Exists(AppPaths.ProcessPriorityBackupPath)) return;
            var entries = JsonSerializer.Deserialize<List<PriorityBackupEntry>>(
                File.ReadAllText(AppPaths.ProcessPriorityBackupPath)) ?? [];
            var pending = new List<PriorityBackupEntry>();
            foreach (var entry in entries)
            {
                Process process;
                try
                {
                    process = Process.GetProcessById(entry.ProcessId);
                }
                catch { continue; }

                using (process)
                {
                    try
                    {
                        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != entry.StartTimeTicks) continue;
                        if (process.PriorityClass != entry.OriginalPriority)
                            process.PriorityClass = entry.OriginalPriority;
                    }
                    catch { pending.Add(entry); }
                }
            }

            WritePriorityBackups(pending);
        }
        catch { }
    }

    private void PersistPriorityBackups() => WritePriorityBackups(_originalPriorities
        .Select(pair => new PriorityBackupEntry(pair.Key.ProcessId, pair.Key.StartTimeTicks, pair.Value))
        .ToList());

    private static void WritePriorityBackups(IReadOnlyCollection<PriorityBackupEntry> entries)
    {
        try
        {
            if (entries.Count == 0)
            {
                if (File.Exists(AppPaths.ProcessPriorityBackupPath)) File.Delete(AppPaths.ProcessPriorityBackupPath);
                return;
            }

            AppPaths.EnsureCreated();
            var temporaryPath = AppPaths.ProcessPriorityBackupPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(entries));
            File.Move(temporaryPath, AppPaths.ProcessPriorityBackupPath, true);
        }
        catch { }
    }

    private static IEnumerable<string> ParseProcessNames(string? names) =>
        (names ?? "").Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => Path.GetFileNameWithoutExtension(name.Trim()))
            .Where(name => !string.IsNullOrWhiteSpace(name));

    private static string BuildPriorityPolicyDetail(GameProfile profile)
    {
        var detail = $"Öncelik: {string.Join(", ", ParseProcessNames(profile.PriorityProcesses).DefaultIfEmpty(Path.GetFileNameWithoutExtension(profile.ExecutablePath)))}; " +
            $"korunan: {string.Join(", ", ParseProcessNames(profile.ProtectedProcesses).DefaultIfEmpty("yok"))}; " +
            $"arka plan: {string.Join(", ", ParseProcessNames(profile.BackgroundProcesses).DefaultIfEmpty("yok"))}. Geçici işlem öncelikleri değiştirilir.";
        if (profile.LimitBackgroundUpload)
            detail += $" Arka plan uygulamalarının giden ağ trafiği en çok {profile.BackgroundUploadLimitMbps} Mbps olur.";
        return detail;
    }

    private static bool HasRunningTrigger(GameProfile profile)
    {
        using var process = FindTriggerProcess(profile);
        return process is not null;
    }

    private static Process? FindTriggerProcess(GameProfile profile)
    {
        var processName = Path.GetFileNameWithoutExtension(profile.ExecutablePath);
        if (string.IsNullOrWhiteSpace(processName)) return null;
        Process[] candidates;
        try { candidates = Process.GetProcessesByName(processName); }
        catch { return null; }

        var expectedPath = Path.GetFullPath(profile.ExecutablePath);
        Process? match = null;
        foreach (var process in candidates)
        {
            if (match is not null)
            {
                process.Dispose();
                continue;
            }
            try
            {
                if (process.HasExited) continue;
                string? actualPath = null;
                try { actualPath = process.MainModule?.FileName; } catch { }
                if (string.IsNullOrWhiteSpace(actualPath) || Path.GetFullPath(actualPath).Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
                    match = process;
            }
            catch { }
            if (!ReferenceEquals(match, process)) process.Dispose();
        }

        return match;
    }

    private static ProcessIdentity? GetProcessIdentity(Process process)
    {
        try { return new ProcessIdentity(process.Id, process.StartTime.ToUniversalTime().Ticks); }
        catch { return null; }
    }

    private async Task BeginSessionAsync(GameProfile profile, Process? existingProcess, string source)
    {
        ValidateProfile(profile);
        var previousState = await _powerModes.CaptureStateAsync();
        string? dnsSnapshot = null;
        string? networkPolicySession = null;
        List<(string Name, string Path)> closedApps = [];
        var powerApplied = false;
        ProcessPriorityClass? previousGamePriority = null;
        int? gameProcessId = null;

        try
        {
            if (profile.DnsMode != GameDnsMode.Unchanged)
                dnsSnapshot = await _network.CaptureDnsStateAsync();

            await _powerModes.SetModeAsync(profile.Mode);
            powerApplied = true;
            await ApplyProfileDnsAsync(profile.DnsMode);

            var names = profile.BackgroundProcesses.Split(',', ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var candidates = _optimizer.GetProcesses()
                .Where(item => names.Any(name => name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (var item in candidates) item.IsSelected = true;
            var optimization = await _optimizer.OptimizeAsync(candidates);
            closedApps = optimization.ClosedApps;

            if (existingProcess is null && IsCs2Profile(profile) && profile.Cs2MaxMatchmakingPing is >= 25 and <= 350 &&
                !await _network.SetCs2MaxMatchmakingPingAsync(profile.Cs2MaxMatchmakingPing))
                throw new InvalidOperationException("CS2 eşleştirme ping sınırı uygulanamadı. CS2 kapalı ve ayar dosyası mevcut olmalı.");

            var gameProcess = existingProcess ?? Process.Start(new ProcessStartInfo
            {
                FileName = profile.ExecutablePath,
                WorkingDirectory = Path.GetDirectoryName(profile.ExecutablePath) ?? AppContext.BaseDirectory,
                UseShellExecute = true
            });
            if (gameProcess is null) throw new InvalidOperationException("Oyun işlemi başlatılamadı.");
            await Task.Delay(350);
            if (gameProcess.HasExited) throw new InvalidOperationException("Oyun işlemi başlatıldıktan hemen sonra kapandı.");
            try
            {
                previousGamePriority = gameProcess.PriorityClass;
                gameProcess.PriorityClass = ProcessPriorityClass.High;
            }
            catch { }
            var processId = gameProcess.Id;
            gameProcessId = processId;
            gameProcess.Dispose();

            if (profile.UsePriorityPolicy)
                networkPolicySession = await ApplyProfileUploadLimitAsync(profile);

            _active = new ActiveSession(profile, processId, previousGamePriority, previousState, dnsSnapshot, closedApps, networkPolicySession, DateTimeOffset.Now);
            var detail = $"{source}; {PowerModeService.Label(profile.Mode)}; DNS: {profile.DnsLabel}; {optimization.Closed} uygulama kapatıldı";
            await _logger.LogAsync(new ActionLogEntry { Action = "Oyun oturumu başladı", Detail = $"{profile.Name}; {detail}", Success = true });
            SessionChanged?.Invoke(this, new GameSessionChangedEventArgs(true, profile.Name, PowerModeService.Label(profile.Mode), detail));
        }
        catch (Exception ex)
        {
            if (gameProcessId is { } launchedProcessId && previousGamePriority is { } originalPriority)
            {
                try
                {
                    using var gameProcess = Process.GetProcessById(launchedProcessId);
                    if (!gameProcess.HasExited && gameProcess.PriorityClass != originalPriority)
                        gameProcess.PriorityClass = originalPriority;
                }
                catch { }
            }
            if (dnsSnapshot is not null) try { await _network.RestoreDnsStateAsync(dnsSnapshot); } catch { }
            if (networkPolicySession is not null) await _network.RemoveBackgroundUploadLimitAsync(networkPolicySession);
            if (powerApplied) try { await _powerModes.RestoreStateAsync(previousState); } catch { }
            if (profile.RestoreClosedApps) RestoreApplications(closedApps);
            await _logger.LogAsync(new ActionLogEntry { Action = "Oyun başlatıcı", Detail = profile.Name, Success = false, Error = ex.Message });
            throw;
        }
    }

    private async Task EndSessionInternalAsync()
    {
        var session = _active;
        _active = null;
        if (session is null) return;

        var errors = new List<string>();
        if (session.DnsSnapshot is not null)
        {
            try
            {
                if (!await _network.RestoreDnsStateAsync(session.DnsSnapshot)) errors.Add("DNS geri yüklenemedi");
                else await _network.FlushDnsCacheAsync();
            }
            catch (Exception ex) { errors.Add("DNS: " + ex.Message); }
        }
        if (session.NetworkPolicySession is not null && !await _network.RemoveBackgroundUploadLimitAsync(session.NetworkPolicySession))
            errors.Add("Arka plan ağ sınırı kaldırılamadı");
        try { await _powerModes.RestoreStateAsync(session.PreviousPowerState); }
        catch (Exception ex) { errors.Add("Güç modu: " + ex.Message); }

        if (session.PreviousGamePriority is { } previousPriority)
        {
            try
            {
                using var gameProcess = Process.GetProcessById(session.ProcessId);
                if (!gameProcess.HasExited && gameProcess.PriorityClass != previousPriority)
                    gameProcess.PriorityClass = previousPriority;
            }
            catch (Exception ex) { errors.Add("Uygulama önceliği: " + ex.Message); }
        }

        if (session.Profile.RestoreClosedApps) RestoreApplications(session.ClosedApps);
        var duration = DateTimeOffset.Now - session.StartedAt;
        var detail = $"{session.Profile.Name}; süre {duration.ToString(@"hh\:mm\:ss")}; önceki güç/DNS ve uygulamalar geri yüklendi";
        if (errors.Count > 0) detail += "; uyarı: " + string.Join(" | ", errors);
        await _logger.LogAsync(new ActionLogEntry { Action = "Oyun oturumu bitti", Detail = detail, Success = errors.Count == 0, Error = errors.Count == 0 ? null : string.Join(" | ", errors) });
        var previousMode = session.PreviousPowerState.MaximumFrequencyMhz == 0
            ? PowerModeService.FromBoostIndex(session.PreviousPowerState.BoostMode)
            : PowerMode.Custom;
        SessionChanged?.Invoke(this, new GameSessionChangedEventArgs(false, session.Profile.Name, PowerModeService.Label(previousMode), detail));
    }

    private async Task ApplyProfileDnsAsync(GameDnsMode mode)
    {
        var success = mode switch
        {
            GameDnsMode.Cloudflare => await _network.SetDnsAsync("1.1.1.1", "1.0.0.1", createUndo: false),
            GameDnsMode.Google => await _network.SetDnsAsync("8.8.8.8", "8.8.4.4", createUndo: false),
            GameDnsMode.Automatic => await _network.ResetDnsToDhcpAsync(createUndo: false),
            _ => true
        };
        if (!success) throw new InvalidOperationException("Oyun profili DNS ayarı uygulanamadı veya doğrulanamadı.");
        if (mode != GameDnsMode.Unchanged) await _network.FlushDnsCacheAsync();
    }

    private static void ValidateProfile(GameProfile profile)
    {
        if (!File.Exists(profile.ExecutablePath)) throw new FileNotFoundException("Oyun .exe dosyası bulunamadı.", profile.ExecutablePath);
        if (!profile.UsePriorityPolicy && profile.Mode == PowerMode.AggressivePerformance && !profile.RiskAcknowledged)
            throw new InvalidOperationException("Agresif Performans profili yeniden kaydedilip onaylanmadan çalıştırılamaz.");
    }

    private static void RestoreApplications(IEnumerable<(string Name, string Path)> apps)
    {
        foreach (var app in apps.Where(app => File.Exists(app.Path)))
        {
            try { Process.Start(new ProcessStartInfo(app.Path) { UseShellExecute = true }); } catch { }
        }
    }

    private static bool IsRunning(int processId)
    {
        try { using var process = Process.GetProcessById(processId); return !process.HasExited; }
        catch { return false; }
    }

    private sealed record ActiveSession(
        GameProfile Profile,
        int ProcessId,
        ProcessPriorityClass? PreviousGamePriority,
        PowerStateSnapshot PreviousPowerState,
        string? DnsSnapshot,
        List<(string Name, string Path)> ClosedApps,
        string? NetworkPolicySession,
        DateTimeOffset StartedAt);

    private readonly record struct ProcessIdentity(int ProcessId, long StartTimeTicks);
    private sealed record PriorityBackupEntry(int ProcessId, long StartTimeTicks, ProcessPriorityClass OriginalPriority);
}

public sealed class GameSessionChangedEventArgs(bool started, string profileName, string modeLabel, string detail) : EventArgs
{
    public bool Started { get; } = started;
    public string ProfileName { get; } = profileName;
    public string ModeLabel { get; } = modeLabel;
    public string Detail { get; } = detail;
}
