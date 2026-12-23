using Microsoft.Win32;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace W1sleyEdition;

public sealed class NetworkOptimizationService
{
    private const string InterfacesKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
    private readonly ActionLogger _logger;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public sealed record Cs2SdrPingScanResult(
        bool Success,
        string Message,
        string? BestPop = null,
        int? BestPingMs = null,
        int? RecommendedMaxPingMs = null);

    public sealed record PendingCs2PingApplyResult(int MaxPingMs, string BestPop, int BestPingMs);

    public sealed record IcmpEndpointMeasurement(string Label, string Address, double? AverageMs, double? JitterMs, double PacketLossPercent);

    public sealed record NetworkPathMeasurement(IcmpEndpointMeasurement? Gateway, IcmpEndpointMeasurement Internet);

    public NetworkOptimizationService(ActionLogger logger)
    {
        _logger = logger;
    }

    public async Task<string?> ApplyBackgroundUploadLimitAsync(
        IEnumerable<string> backgroundProcesses,
        IEnumerable<string> protectedProcesses,
        int limitMbps,
        string sessionId)
    {
        if (limitMbps is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limitMbps), "Arka plan yükleme sınırı 1–100 Mbps arasında olmalı.");

        var protectedNames = protectedProcesses.Select(NormalizeProcessName)
            .Where(name => name.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var processNames = backgroundProcesses.Select(NormalizeProcessName)
            .Where(name => name.Length > 0 && !protectedNames.Contains(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (processNames.Count == 0) return null;

        var safeSession = Regex.Replace(sessionId, "[^A-Za-z0-9_]", "");
        if (safeSession.Length == 0) safeSession = Guid.NewGuid().ToString("N");
        var policyPrefix = $"W1SLEY_GameNetwork_{safeSession}_";
        var policyNames = processNames.Select((_, index) => policyPrefix + index.ToString(CultureInfo.InvariantCulture)).ToList();
        var limitBitsPerSecond = checked((ulong)limitMbps * 1_000_000UL);
        var script = new StringBuilder("$ErrorActionPreference='Stop';");
        for (var index = 0; index < processNames.Count; index++)
        {
            var executableName = processNames[index].EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? processNames[index]
                : processNames[index] + ".exe";
            script.Append("New-NetQosPolicy -PolicyStore ActiveStore -Name ")
                .Append(PowerShellQuote(policyNames[index]))
                .Append(" -AppPathNameMatchCondition ")
                .Append(PowerShellQuote(executableName))
                .Append(" -ThrottleRateActionBitsPerSecond ")
                .Append(limitBitsPerSecond.ToString(CultureInfo.InvariantCulture))
                .Append(" | Out-Null;");
        }
        script.Append("$expected=@(")
            .Append(string.Join(",", policyNames.Select(PowerShellQuote)))
            .Append(");$found=Get-NetQosPolicy -PolicyStore ActiveStore | Where-Object { $expected -contains $_.Name };if(@($found).Count -ne $expected.Count){throw 'QoS policy verification failed'}");

        try
        {
            var result = await ProcessRunner.RunPowerShellAsync(script.ToString());
            if (result.ExitCode != 0) throw new InvalidOperationException(CleanError(result));
            await _logger.LogAsync(new ActionLogEntry
            {
                Action = "Oyun ağı dengeleme",
                Detail = $"Seçilen arka plan uygulamalarının giden trafiği en çok {limitMbps} Mbps olacak şekilde sınırlandı; oyun ve koruma listesindeki uygulamalar kapsam dışında.",
                Success = true
            });
            return safeSession;
        }
        catch
        {
            await RemoveBackgroundUploadLimitAsync(safeSession);
            throw;
        }
    }

    public async Task<bool> RemoveBackgroundUploadLimitAsync(string sessionId)
    {
        var safeSession = Regex.Replace(sessionId, "[^A-Za-z0-9_]", "");
        if (safeSession.Length == 0) return true;
        var prefix = PowerShellQuote($"W1SLEY_GameNetwork_{safeSession}_");
        var script = "$ErrorActionPreference='Stop';Get-NetQosPolicy -PolicyStore ActiveStore | Where-Object { $_.Name.StartsWith(" + prefix + ", [System.StringComparison]::OrdinalIgnoreCase) } | Remove-NetQosPolicy -Confirm:$false -ErrorAction Stop";
        try
        {
            var result = await ProcessRunner.RunPowerShellAsync(script);
            return result.ExitCode == 0;
        }
        catch { return false; }
    }

    public async Task RemoveStaleBackgroundUploadLimitsAsync()
    {
        const string marker = "W1SLEY_GameNetwork_";
        var script = "$ErrorActionPreference='Stop';Get-NetQosPolicy -PolicyStore ActiveStore | Where-Object { $_.Name.StartsWith('" + marker + "', [System.StringComparison]::OrdinalIgnoreCase) } | Remove-NetQosPolicy -Confirm:$false -ErrorAction Stop";
        try { await ProcessRunner.RunPowerShellAsync(script); } catch { }
    }

    public Task<int?> GetCs2MaxMatchmakingPingAsync()
    {
        return Task.Run<int?>(() =>
        {
            var path = FindCs2MachineConfig();
            if (path is null) return null;
            var contents = File.ReadAllText(path);
            var match = Regex.Match(contents, "\"mm_dedicated_search_maxping\"\\s+\"(?<value>\\d+)\"", RegexOptions.IgnoreCase);
            return match.Success && int.TryParse(match.Groups["value"].Value, out var value) ? value : null;
        });
    }

    public async Task<bool> SetCs2MaxMatchmakingPingAsync(int maxPing, string? configPathOverride = null)
    {
        if (maxPing is < 25 or > 350)
        {
            _logger.Log("CS2 sunucu ping sınırı", "Ping sınırı 25–350 ms arasında olmalı.", false, null);
            return false;
        }

        string? snapshotJson = null;
        try
        {
            if (Process.GetProcessesByName("cs2").Any(process =>
            {
                using (process) { try { return !process.HasExited; } catch { return false; } }
            }))
                throw new InvalidOperationException("CS2 açık. Ayar dosyasının oyun tarafından üzerine yazılmaması için oyunu kapatıp tekrar dene.");

            var path = !string.IsNullOrWhiteSpace(configPathOverride) && File.Exists(configPathOverride)
                ? configPathOverride
                : FindCs2MachineConfig();
            if (path is null)
                throw new FileNotFoundException("CS2 yapılandırma dosyası bulunamadı. Oyunu bir kez açtıktan sonra tekrar dene.");
            var original = await File.ReadAllTextAsync(path);
            var currentValue = Regex.Match(original, "\"mm_dedicated_search_maxping\"\\s+\"(?<value>\\d+)\"", RegexOptions.IgnoreCase);
            if (currentValue.Success && currentValue.Groups["value"].Value == maxPing.ToString(CultureInfo.InvariantCulture))
                return true;
            var changed = SetCs2Convar(original, maxPing);
            if (string.Equals(original, changed, StringComparison.Ordinal))
                throw new InvalidOperationException("CS2 ayar dosyasındaki eşleştirme ping değeri güncellenemedi.");

            snapshotJson = JsonSerializer.Serialize(new Cs2ConfigSnapshot
            {
                Path = path,
                HadValue = currentValue.Success,
                PreviousValue = currentValue.Success ? currentValue.Groups["value"].Value : null
            }, _jsonOptions);
            await File.WriteAllTextAsync(path, changed, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var verified = await File.ReadAllTextAsync(path);
            var match = Regex.Match(verified, "\"mm_dedicated_search_maxping\"\\s+\"(?<value>\\d+)\"", RegexOptions.IgnoreCase);
            if (!match.Success || match.Groups["value"].Value != maxPing.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException("CS2 ayarı yazıldı ancak doğrulanamadı.");

            await _logger.LogAsync(new ActionLogEntry
            {
                Action = "CS2 sunucu ping sınırı",
                Detail = $"Eşleştirme {maxPing} ms üstündeki sunucuları aramayacak şekilde ayarlandı. Önceki ayar Geri Al merkezine kaydedildi.",
                Success = true,
                UndoType = "cs2-match-ping",
                UndoData = new Dictionary<string, string> { ["snapshot"] = snapshotJson }
            });
            return true;
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(snapshotJson))
                try { await RestoreCs2ConfigAsync(snapshotJson); } catch { }
            _logger.Log("CS2 sunucu ping sınırı", ex.Message, false, null);
            return false;
        }
    }

    public Task<bool> RestoreCs2ConfigAsync(string snapshotJson)
    {
        return Task.Run(() =>
        {
            try
            {
                var snapshot = JsonSerializer.Deserialize<Cs2ConfigSnapshot>(snapshotJson, _jsonOptions);
                if (snapshot is null || !File.Exists(snapshot.Path)) return false;
                var current = File.ReadAllText(snapshot.Path);
                var restored = snapshot.HadValue && snapshot.PreviousValue is not null
                    ? SetCs2Convar(current, int.Parse(snapshot.PreviousValue, CultureInfo.InvariantCulture))
                    : Regex.Replace(current, "^[ \\t]*\"mm_dedicated_search_maxping\"\\s+\"[^\"]*\"[ \\t]*(?:\\r?\\n)?", "", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                File.WriteAllText(snapshot.Path, restored, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return true;
            }
            catch { return false; }
        });
    }

    public async Task<Cs2SdrPingScanResult> MeasureCs2SdrAndQueueLimitAsync()
    {
        if (IsCs2Running())
            return new(false, "CS2 şu anda açık. Ölçümü başlatabilmem için oyunu kapat; W1SLEY CS2'yi ölçüm komutuyla açacak.");

        var installation = FindCs2Installation();
        if (installation is null)
            return new(false, "Steam içinde CS2 kurulumu bulunamadı.");

        var configPath = FindCs2MachineConfig();
        if (configPath is null)
            return new(false, "CS2 ayar dosyası bulunamadı. Steam hesabında oyunu bir kez açıp tekrar dene.");

        var steamExe = Path.Combine(installation.SteamRoot, "steam.exe");
        if (!File.Exists(steamExe)) return new(false, "Steam başlatıcısı bulunamadı.");

        var consoleLogPath = Path.Combine(installation.GameDirectory, "game", "csgo", "console.log");
        var logOffset = GetSharedFileLength(consoleLogPath);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = steamExe,
                Arguments = "-applaunch 730 -condebug +net_print_sdr_ping_times",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            return new(false, "CS2 ölçüm için başlatılamadı: " + ex.Message);
        }

        var deadline = DateTime.UtcNow.AddSeconds(90);
        var lastLength = logOffset;
        var stableReads = 0;
        var newLog = new StringBuilder();
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(750);
            var currentLength = GetSharedFileLength(consoleLogPath);
            if (currentLength < logOffset)
            {
                logOffset = 0;
                newLog.Clear();
                currentLength = GetSharedFileLength(consoleLogPath);
            }
            newLog.Append(ReadSharedAppend(consoleLogPath, ref logOffset));
            if (newLog.Length == 0) continue;
            var newText = newLog.ToString();
            var measurements = ParseCs2SdrPingLines(newText);
            if (measurements.Count == 0)
            {
                lastLength = currentLength;
                stableReads = 0;
                continue;
            }

            if (currentLength == lastLength) stableReads++;
            else stableReads = 0;
            lastLength = currentLength;
            if (stableReads < 1) continue;

            var best = measurements.OrderBy(item => item.PingMs).First();
            // Leave room for short-term variation. The matchmaking limit is a filter,
            // not a command to force the game onto one specific city.
            var recommendedMaxPing = Math.Clamp(best.PingMs + 10, 25, 350);
            AppPaths.EnsureCreated();
            var pending = new PendingCs2Ping
            {
                ConfigPath = configPath,
                MaxPingMs = recommendedMaxPing,
                BestPop = best.Pop,
                BestPingMs = best.PingMs,
                CreatedUtc = DateTime.UtcNow
            };
            await File.WriteAllTextAsync(AppPaths.PendingCs2PingPath, JsonSerializer.Serialize(pending, _jsonOptions));

            var message = $"CS2 SDR ölçümü: en düşük gecikme {best.Pop.ToUpperInvariant()} POP noktasında {best.PingMs} ms. {recommendedMaxPing} ms sınırı CS2 kapandıktan sonra uygulanacak; sonraki açılışta geçerli.";
            return new(true, message, best.Pop, best.PingMs, recommendedMaxPing);
        }

        return new(false, "CS2'nin SDR ölçüm kaydı alınamadı. Ölçüm komutu CS2 konsoluna yazılmadı veya Steam henüz POP ölçümünü tamamlamadı; oyunu kapatıp yeniden deneyebilirsin.");
    }

    public async Task<PendingCs2PingApplyResult?> ApplyPendingCs2PingAsync()
    {
        if (IsCs2Running() || !File.Exists(AppPaths.PendingCs2PingPath)) return null;
        try
        {
            var pending = JsonSerializer.Deserialize<PendingCs2Ping>(await File.ReadAllTextAsync(AppPaths.PendingCs2PingPath), _jsonOptions);
            if (pending is null || pending.MaxPingMs is < 25 or > 350 || string.IsNullOrWhiteSpace(pending.ConfigPath)) return null;
            if (!await SetCs2MaxMatchmakingPingAsync(pending.MaxPingMs, pending.ConfigPath)) return null;
            File.Delete(AppPaths.PendingCs2PingPath);
            return new(pending.MaxPingMs, pending.BestPop, pending.BestPingMs);
        }
        catch { return null; }
    }

    public async Task<NetworkPathMeasurement> MeasureBasicNetworkPathAsync()
    {
        var gateway = FindDefaultIpv4Gateway();
        async Task<IcmpEndpointMeasurement?> MeasureGatewayAsync() => gateway is null
            ? null
            : await MeasureIcmpEndpointAsync("Modem / ağ geçidi", gateway);
        var gatewayTask = MeasureGatewayAsync();
        var internetTask = MeasureIcmpEndpointAsync("Genel internet • 1.1.1.1", IPAddress.Parse("1.1.1.1"));
        await Task.WhenAll(new Task[] { gatewayTask, internetTask });
        return new(await gatewayTask, await internetTask);
    }

    public async Task<bool> ApplyLatencyOptimizationAsync()
    {
        string? snapshotJson = null;
        try
        {
            snapshotJson = await Task.Run(() =>
            {
                var activeIds = GetActiveAdapters().Select(item => NormalizeId(item.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var snapshot = new TcpRegistrySnapshot();
                using var interfaces = Registry.LocalMachine.OpenSubKey(InterfacesKey, writable: true)
                    ?? throw new InvalidOperationException("TCP/IP arayüz kayıtları açılamadı.");
                var targetNames = interfaces.GetSubKeyNames().Where(name => activeIds.Contains(NormalizeId(name))).ToList();
                foreach (var subKeyName in targetNames)
                {
                    using var adapterKey = interfaces.OpenSubKey(subKeyName, writable: true);
                    if (adapterKey is null) continue;
                    BackupDword(snapshot, $@"{InterfacesKey}\{subKeyName}", adapterKey, "TcpAckFrequency");
                    BackupDword(snapshot, $@"{InterfacesKey}\{subKeyName}", adapterKey, "TCPNoDelay");
                }

                using var msmq = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\MSMQ\Parameters", writable: true);
                if (msmq is not null)
                    BackupDword(snapshot, @"SOFTWARE\Microsoft\MSMQ\Parameters", msmq, "TCPNoDelay");

                if (targetNames.Count == 0) throw new InvalidOperationException("Etkin Ethernet/Wi-Fi bağdaştırıcısı için kayıt bulunamadı.");
                var backupJson = JsonSerializer.Serialize(snapshot, _jsonOptions);
                try
                {
                    var changed = 0;
                    foreach (var subKeyName in targetNames)
                    {
                        using var adapterKey = interfaces.OpenSubKey(subKeyName, writable: true);
                        if (adapterKey is null) continue;
                        adapterKey.SetValue("TcpAckFrequency", 1, RegistryValueKind.DWord);
                        adapterKey.SetValue("TCPNoDelay", 1, RegistryValueKind.DWord);
                        if (ReadDword(adapterKey, "TcpAckFrequency") == 1 && ReadDword(adapterKey, "TCPNoDelay") == 1) changed++;
                    }
                    if (msmq is not null) msmq.SetValue("TCPNoDelay", 1, RegistryValueKind.DWord);
                    if (changed != targetNames.Count) throw new InvalidOperationException("Bazı etkin bağdaştırıcılarda kayıt doğrulaması başarısız oldu.");
                    return backupJson;
                }
                catch
                {
                    RestoreTcpSnapshot(snapshot);
                    throw;
                }
            });

            await _logger.LogAsync(new ActionLogEntry
            {
                Action = "Ağ gecikme ayarı",
                Detail = "TCP ACK ve NoDelay yalnızca etkin fiziksel bağdaştırıcılara uygulandı ve doğrulandı.",
                Success = true,
                UndoType = "network-latency",
                UndoData = new Dictionary<string, string> { ["snapshot"] = snapshotJson }
            });
            return true;
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(snapshotJson))
                try { await RestoreLatencyOptimizationAsync(snapshotJson); } catch { }
            _logger.Log("Ağ gecikme ayarı", $"Latency optimizasyon hatası: {ex.Message}", false, null);
            return false;
        }
    }

    public Task<bool> RestoreLatencyOptimizationAsync(string snapshotJson)
    {
        return Task.Run(() =>
        {
            try
            {
                var snapshot = JsonSerializer.Deserialize<TcpRegistrySnapshot>(snapshotJson, _jsonOptions)
                    ?? throw new InvalidOperationException("Ağ yedeği okunamadı.");
                return RestoreTcpSnapshot(snapshot);
            }
            catch { return false; }
        });
    }

    public async Task<bool> FlushDnsCacheAsync()
    {
        try
        {
            var result = await ProcessRunner.RunAsync("ipconfig.exe", "/flushdns");
            var ok = result.ExitCode == 0;
            _logger.Log("DNS önbelleği", ok ? "DNS önbelleği temizlendi ve komut doğrulandı." : $"DNS önbelleği temizlenemedi: {result.Error.Trim()}", ok, null);
            return ok;
        }
        catch (Exception ex)
        {
            _logger.Log("DNS önbelleği", $"DNS önbelleği hatası: {ex.Message}", false, null);
            return false;
        }
    }

    public async Task<bool> SetDnsAsync(string primaryDns, string secondaryDns, bool createUndo = true)
    {
        if (!IsIpv4(primaryDns) || !IsIpv4(secondaryDns))
        {
            _logger.Log("DNS ayarı", "Geçersiz IPv4 DNS adresi reddedildi.", false, null);
            return false;
        }

        var snapshot = await CaptureDnsStateAsync();
        try
        {
            var adapters = GetActiveAdapters();
            if (adapters.Count == 0) throw new InvalidOperationException("Etkin Ethernet/Wi-Fi bağdaştırıcısı bulunamadı.");
            var commands = adapters.Select(adapter =>
                $"Set-DnsClientServerAddress -InterfaceIndex {adapter.InterfaceIndex} -ServerAddresses @('{primaryDns}','{secondaryDns}')");
            var result = await ProcessRunner.RunPowerShellAsync("$ErrorActionPreference='Stop';" + string.Join(";", commands));
            if (result.ExitCode != 0) throw new InvalidOperationException(CleanError(result));

            await Task.Delay(650);
            if (!VerifyDns(adapters.Select(item => item.InterfaceIndex), primaryDns, secondaryDns))
                throw new InvalidOperationException("Komut tamamlandı ancak etkin bağdaştırıcıların DNS sonucu doğrulanamadı.");

            var entry = new ActionLogEntry
            {
                Action = "DNS ayarı",
                Detail = $"DNS doğrulandı: {primaryDns}, {secondaryDns}",
                Success = true
            };
            if (createUndo)
            {
                entry.UndoType = "network-dns";
                entry.UndoData = new Dictionary<string, string> { ["snapshot"] = snapshot };
            }
            await _logger.LogAsync(entry);
            return true;
        }
        catch (Exception ex)
        {
            try { await RestoreDnsStateAsync(snapshot); } catch { }
            _logger.Log("DNS ayarı", $"DNS değiştirilemedi: {ex.Message}", false, null);
            return false;
        }
    }

    public async Task<bool> ResetDnsToDhcpAsync(bool createUndo = true)
    {
        var snapshot = await CaptureDnsStateAsync();
        try
        {
            var adapters = GetActiveAdapters();
            if (adapters.Count == 0) throw new InvalidOperationException("Etkin Ethernet/Wi-Fi bağdaştırıcısı bulunamadı.");
            var commands = adapters.Select(adapter => $"Set-DnsClientServerAddress -InterfaceIndex {adapter.InterfaceIndex} -ResetServerAddresses");
            var result = await ProcessRunner.RunPowerShellAsync("$ErrorActionPreference='Stop';" + string.Join(";", commands));
            if (result.ExitCode != 0) throw new InvalidOperationException(CleanError(result));

            var entry = new ActionLogEntry { Action = "DNS ayarı", Detail = "DNS otomatik (DHCP) ayarına döndürüldü.", Success = true };
            if (createUndo)
            {
                entry.UndoType = "network-dns";
                entry.UndoData = new Dictionary<string, string> { ["snapshot"] = snapshot };
            }
            await _logger.LogAsync(entry);
            return true;
        }
        catch (Exception ex)
        {
            try { await RestoreDnsStateAsync(snapshot); } catch { }
            _logger.Log("DNS ayarı", $"DNS sıfırlanamadı: {ex.Message}", false, null);
            return false;
        }
    }

    public Task<string> CaptureDnsStateAsync()
    {
        return Task.Run(() =>
        {
            var snapshot = new DnsSnapshot();
            using var interfaces = Registry.LocalMachine.OpenSubKey(InterfacesKey);
            foreach (var adapter in GetActiveAdapters())
            {
                var registryName = interfaces?.GetSubKeyNames().FirstOrDefault(name =>
                    NormalizeId(name).Equals(NormalizeId(adapter.Id), StringComparison.OrdinalIgnoreCase));
                string configured = "";
                if (registryName is not null)
                {
                    using var key = interfaces!.OpenSubKey(registryName);
                    configured = key?.GetValue("NameServer")?.ToString()?.Trim() ?? "";
                }
                snapshot.Adapters.Add(new DnsAdapterSnapshot
                {
                    Id = adapter.Id,
                    InterfaceIndex = adapter.InterfaceIndex,
                    Name = adapter.Name,
                    Automatic = string.IsNullOrWhiteSpace(configured),
                    Servers = adapter.Servers
                });
            }
            return JsonSerializer.Serialize(snapshot, _jsonOptions);
        });
    }

    public async Task<bool> RestoreDnsStateAsync(string snapshotJson)
    {
        try
        {
            var snapshot = JsonSerializer.Deserialize<DnsSnapshot>(snapshotJson, _jsonOptions)
                ?? throw new InvalidOperationException("DNS yedeği okunamadı.");
            if (snapshot.Adapters.Count == 0) return true;

            var commands = new List<string>();
            foreach (var adapter in snapshot.Adapters)
            {
                var currentAdapter = GetActiveAdapters().FirstOrDefault(current =>
                    current.Id.Equals(adapter.Id, StringComparison.OrdinalIgnoreCase) || current.Name.Equals(adapter.Name, StringComparison.OrdinalIgnoreCase));
                var interfaceIndex = currentAdapter?.InterfaceIndex ?? adapter.InterfaceIndex;
                if (adapter.Automatic || adapter.Servers.Count == 0)
                {
                    commands.Add($"Set-DnsClientServerAddress -InterfaceIndex {interfaceIndex} -ResetServerAddresses");
                    continue;
                }

                var servers = adapter.Servers.Where(IsIpv4).Distinct().ToList();
                if (servers.Count == 0) return false;
                commands.Add($"Set-DnsClientServerAddress -InterfaceIndex {interfaceIndex} -ServerAddresses @({string.Join(",", servers.Select(ip => $"'{ip}'"))})");
            }

            var result = await ProcessRunner.RunPowerShellAsync("$ErrorActionPreference='Stop';" + string.Join(";", commands));
            return result.ExitCode == 0;
        }
        catch { return false; }
    }

    public Task<string> GetActiveDnsAsync()
    {
        return Task.Run(() =>
        {
            var primary = GetActiveAdapters().SelectMany(item => item.Servers).FirstOrDefault(IsIpv4);
            if (primary is null) return "DHCP";
            if (primary is "1.1.1.1" or "1.0.0.1") return "Cloudflare";
            if (primary is "8.8.8.8" or "8.8.4.4") return "Google";
            return IsPrivateOrLoopback(primary) ? "DHCP" : primary;
        });
    }

    private static List<ActiveAdapter> GetActiveAdapters()
    {
        var result = new List<ActiveAdapter>();
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up || !IsPhysicalAdapter(network.NetworkInterfaceType)) continue;
            try
            {
                var properties = network.GetIPProperties();
                var ipv4 = properties.GetIPv4Properties();
                if (ipv4 is null || !properties.UnicastAddresses.Any(item => item.Address.AddressFamily == AddressFamily.InterNetwork)) continue;
                result.Add(new ActiveAdapter(
                    network.Id,
                    network.Name,
                    ipv4.Index,
                    properties.DnsAddresses.Where(address => address.AddressFamily == AddressFamily.InterNetwork).Select(address => address.ToString()).ToList()));
            }
            catch { }
        }
        return result;
    }

    private static bool VerifyDns(IEnumerable<int> indices, params string[] expected)
    {
        var current = GetActiveAdapters().ToDictionary(item => item.InterfaceIndex);
        foreach (var index in indices)
        {
            if (!current.TryGetValue(index, out var adapter) || expected.Any(ip => !adapter.Servers.Contains(ip, StringComparer.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    private static bool IsPhysicalAdapter(NetworkInterfaceType type) => type is
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or
        NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT;

    private static string NormalizeId(string value) => value.Trim().Trim('{', '}');
    private static string NormalizeProcessName(string value)
    {
        var name = Path.GetFileName(value.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Trim();
    }

    private static string PowerShellQuote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static long GetSharedFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static string ReadSharedAppend(string path, ref long offset)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < offset) offset = 0;
            stream.Position = offset;
            using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var text = reader.ReadToEnd();
            offset = stream.Position;
            return text;
        }
        catch { return ""; }
    }

    private static List<(string Pop, int PingMs)> ParseCs2SdrPingLines(string text)
    {
        var entries = new List<(string Pop, int PingMs)>();

        // 1) Primary format emitted automatically by CS2 SteamNetSockets after startup ping measurement:
        //    [SteamNetSockets] Ping location: dvie=48+4,vie=49+4,dfra=51+5,ams=52+5,waw=60+6/62+4,...
        var pingLocationLines = Regex.Matches(text, @"(?im)Ping location:\s*(?<payload>[^\r\n]+)");
        foreach (Match lineMatch in pingLocationLines)
        {
            var payload = lineMatch.Groups["payload"].Value;
            var popMatches = Regex.Matches(payload, @"(?<![a-z0-9/])(?<pop>[a-z][a-z0-9]{1,7})=(?<ping>\d+(?:\.\d+)?)\+");
            foreach (Match popMatch in popMatches)
            {
                if (!double.TryParse(popMatch.Groups["ping"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ping) || ping is < 0 or > 1000)
                    continue;
                entries.Add((popMatch.Groups["pop"].Value, (int)Math.Round(ping)));
            }
        }

        // 2) Fallback format from explicit `net_print_sdr_ping_times` ("Measured RTT" table):
        //    vie: 49 ms
        if (entries.Count == 0 && text.Contains("Measured RTT", StringComparison.OrdinalIgnoreCase))
        {
            var matches = Regex.Matches(text, @"(?im)^\s{1,}(?<pop>[a-z0-9]{2,8})\s*:\s*(?<ping>\d+(?:\.\d+)?)\s*ms\b");
            foreach (Match match in matches)
            {
                if (!double.TryParse(match.Groups["ping"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ping) || ping is < 0 or > 1000)
                    continue;
                entries.Add((match.Groups["pop"].Value, (int)Math.Round(ping)));
            }
        }

        return entries;
    }

    private static bool IsCs2Running()
    {
        foreach (var process in Process.GetProcessesByName("cs2"))
        {
            using (process)
            {
                try { if (!process.HasExited) return true; }
                catch { }
            }
        }
        return false;
    }

    private static async Task<IcmpEndpointMeasurement> MeasureIcmpEndpointAsync(string label, IPAddress address)
    {
        const int count = 6;
        var samples = new List<long>();
        using var ping = new Ping();
        for (var index = 0; index < count; index++)
        {
            try
            {
                var reply = await ping.SendPingAsync(address, 900);
                if (reply.Status == IPStatus.Success) samples.Add(reply.RoundtripTime);
            }
            catch { }
            if (index < count - 1) await Task.Delay(180);
        }

        var average = samples.Count == 0 ? (double?)null : samples.Average();
        var jitter = samples.Count < 2
            ? (double?)null
            : samples.Zip(samples.Skip(1), (left, right) => Math.Abs(right - left)).Average();
        return new(label, address.ToString(), average, jitter, (count - samples.Count) * 100d / count);
    }

    private static IPAddress? FindDefaultIpv4Gateway()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus == OperationalStatus.Up && network.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel)
                .OrderByDescending(network => network.Speed)
                .SelectMany(network => network.GetIPProperties().GatewayAddresses)
                .Select(gateway => gateway.Address)
                .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        }
        catch { return null; }
    }

    private static SteamGameInstallation? FindCs2Installation()
    {
        foreach (var steamRoot in GetSteamRoots())
        {
            var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(steamRoot) };
            var libraryFile = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            try
            {
                if (File.Exists(libraryFile))
                {
                    var contents = File.ReadAllText(libraryFile);
                    foreach (Match match in Regex.Matches(contents, "\\\"path\\\"\\s+\\\"(?<path>[^\\\"]+)\\\"", RegexOptions.IgnoreCase))
                    {
                        var library = match.Groups["path"].Value.Replace(@"\\", @"\", StringComparison.Ordinal);
                        if (Directory.Exists(library)) libraries.Add(Path.GetFullPath(library));
                    }
                }
            }
            catch { }

            foreach (var library in libraries)
            {
                var gameDirectory = Path.Combine(library, "steamapps", "common", "Counter-Strike Global Offensive");
                var executable = Path.Combine(gameDirectory, "game", "bin", "win64", "cs2.exe");
                var appManifest = Path.Combine(library, "steamapps", "appmanifest_730.acf");
                if (File.Exists(executable) && File.Exists(appManifest))
                    return new(steamRoot, gameDirectory);
            }
        }
        return null;
    }

    private static HashSet<string> GetSteamRoots()
    {
        var steamRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddSteamRoot(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath", steamRoots);
        AddSteamRoot(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", steamRoots);
        return steamRoots;
    }

    private static string? FindCs2MachineConfig()
    {
        var steamRoots = GetSteamRoots();
        try
        {
            using var activeProcess = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            if (int.TryParse(activeProcess?.GetValue("ActiveUser")?.ToString(), out var activeUser) && activeUser > 0)
            {
                foreach (var root in steamRoots)
                {
                    var activePath = Path.Combine(root, "userdata", activeUser.ToString(CultureInfo.InvariantCulture), "730", "local", "cfg", "cs2_machine_convars.vcfg");
                    if (File.Exists(activePath)) return activePath;
                }
            }
        }
        catch { }

        var candidateFiles = new List<string>();
        foreach (var root in steamRoots)
        {
            var userdata = Path.Combine(root, "userdata");
            if (!Directory.Exists(userdata)) continue;
            try
            {
                foreach (var userDirectory in Directory.GetDirectories(userdata))
                {
                    var path = Path.Combine(userDirectory, "730", "local", "cfg", "cs2_machine_convars.vcfg");
                    if (File.Exists(path)) candidateFiles.Add(path);
                }
            }
            catch { }
        }
        return candidateFiles
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .Select(info => info.FullName)
            .FirstOrDefault();
    }

    private sealed record SteamGameInstallation(string SteamRoot, string GameDirectory);

    private sealed class PendingCs2Ping
    {
        public string ConfigPath { get; set; } = "";
        public int MaxPingMs { get; set; }
        public string BestPop { get; set; } = "";
        public int BestPingMs { get; set; }
        public DateTime CreatedUtc { get; set; }
    }

    private static void AddSteamRoot(RegistryKey root, string subKeyPath, string valueName, ISet<string> roots)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath);
            var value = key?.GetValue(valueName)?.ToString();
            if (!string.IsNullOrWhiteSpace(value) && Directory.Exists(value)) roots.Add(Path.GetFullPath(value));
        }
        catch { }
    }

    private static string SetCs2Convar(string contents, int maxPing)
    {
        const string pattern = "(?<prefix>\\\"mm_dedicated_search_maxping\\\"\\s+\\\")[^\\\"]*(?<suffix>\\\")";
        var match = Regex.Match(contents, pattern, RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return Regex.Replace(contents, pattern,
                found => found.Groups["prefix"].Value + maxPing.ToString(CultureInfo.InvariantCulture) + found.Groups["suffix"].Value,
                RegexOptions.IgnoreCase);
        }

        var convars = Regex.Match(contents, "\\\"convars\\\"\\s*\\{", RegexOptions.IgnoreCase);
        if (!convars.Success) throw new InvalidOperationException("CS2 yapılandırmasında convars bölümü bulunamadı.");
        var insertAt = convars.Index + convars.Length;
        var lineEnding = contents.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return contents.Insert(insertAt, lineEnding + "\t\t\"mm_dedicated_search_maxping\" \"" + maxPing.ToString(CultureInfo.InvariantCulture) + "\"");
    }

    private static bool IsIpv4(string value) => IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetwork;

    private static bool IsPrivateOrLoopback(string value)
    {
        if (!IPAddress.TryParse(value, out var address)) return false;
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168);
    }

    private static string CleanError(ProcessResult result) =>
        string.IsNullOrWhiteSpace(result.Error) ? $"Komut çıkış kodu: {result.ExitCode}" : result.Error.Trim();

    private static void BackupDword(TcpRegistrySnapshot snapshot, string path, RegistryKey key, string name)
    {
        var existed = key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);
        snapshot.Values.Add(new TcpRegistryValue
        {
            KeyPath = path,
            ValueName = name,
            Existed = existed,
            Value = existed ? ReadDword(key, name) : null
        });
    }

    private static int? ReadDword(RegistryKey key, string name)
    {
        try { return Convert.ToInt32(key.GetValue(name)); }
        catch { return null; }
    }

    private static bool RestoreTcpSnapshot(TcpRegistrySnapshot snapshot)
    {
        foreach (var item in snapshot.Values)
        {
            using var key = Registry.LocalMachine.OpenSubKey(item.KeyPath, writable: true);
            if (key is null) return false;
            if (item.Existed)
                key.SetValue(item.ValueName, item.Value ?? 0, RegistryValueKind.DWord);
            else
                key.DeleteValue(item.ValueName, throwOnMissingValue: false);
        }
        return true;
    }

    private sealed record ActiveAdapter(string Id, string Name, int InterfaceIndex, List<string> Servers);
    private sealed class TcpRegistrySnapshot { public List<TcpRegistryValue> Values { get; set; } = []; }
    private sealed class TcpRegistryValue
    {
        public string KeyPath { get; set; } = "";
        public string ValueName { get; set; } = "";
        public bool Existed { get; set; }
        public int? Value { get; set; }
    }
    private sealed class DnsSnapshot { public List<DnsAdapterSnapshot> Adapters { get; set; } = []; }
    private sealed class DnsAdapterSnapshot
    {
        public string Id { get; set; } = "";
        public int InterfaceIndex { get; set; }
        public string Name { get; set; } = "";
        public bool Automatic { get; set; }
        public List<string> Servers { get; set; } = [];
    }
    private sealed class Cs2ConfigSnapshot
    {
        public string Path { get; set; } = "";
        public bool HadValue { get; set; }
        public string? PreviousValue { get; set; }
    }
}
