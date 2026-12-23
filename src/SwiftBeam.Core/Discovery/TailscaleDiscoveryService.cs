using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SwiftBeam.Core.Discovery;

public sealed record TailscalePeerRecord(
    string Id,
    string HostName,
    string DnsName,
    string OsPlatform,
    string IPv4Address,
    bool Online,
    bool Active,
    bool IsDirect = false,
    string? RelayRegion = null)
{
    public string RouteLabel => IsDirect
        ? "Direct"
        : (!string.IsNullOrWhiteSpace(RelayRegion) ? $"Relay ({RelayRegion})" : "Tailscale");
}

public sealed record TailscaleStatusSnapshot(
    bool IsInstalled,
    bool IsRunning,
    string BackendState,
    string? SelfIp,
    string? SelfHostName,
    string? TailnetName,
    IReadOnlyList<TailscalePeerRecord> OnlinePeers)
{
    public static TailscaleStatusSnapshot NotInstalled { get; } = new(
        IsInstalled: false,
        IsRunning: false,
        BackendState: "NotInstalled",
        SelfIp: null,
        SelfHostName: null,
        TailnetName: null,
        OnlinePeers: Array.Empty<TailscalePeerRecord>());
}

public static class TailscaleDiscoveryService
{
    private static string? _cachedExePath;
    private static DateTime _lastExeLookupUtc = DateTime.MinValue;

    public static string? FindTailscaleExecutable()
    {
        // Re-check every 30s in case user just installed Tailscale while SwiftBeam is running
        if (_cachedExePath is not null && File.Exists(_cachedExePath))
            return _cachedExePath;

        if ((DateTime.UtcNow - _lastExeLookupUtc).TotalSeconds < 30 && _cachedExePath is null)
            return null;

        _lastExeLookupUtc = DateTime.UtcNow;

        IEnumerable<string> candidates = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? GetWindowsCandidates()
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? GetMacCandidates()
                : GetLinuxCandidates();

        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                _cachedExePath = path;
                return path;
            }
        }

        // Fallback: search PATH
        string exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "tailscale.exe" : "tailscale";
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string full = Path.Combine(dir, exeName);
                    if (File.Exists(full))
                    {
                        _cachedExePath = full;
                        return full;
                    }
                }
                catch
                {
                    // Ignore invalid PATH entries
                }
            }
        }

        return null;
    }

    public static void ResetExecutableCache()
    {
        _cachedExePath = null;
        _lastExeLookupUtc = DateTime.MinValue;
    }

    public static async Task<TailscaleStatusSnapshot> GetStatusAsync(CancellationToken ct = default)
    {
        string? exe = FindTailscaleExecutable();
        if (exe is null)
        {
            // Fallback: detect an active Tailscale network adapter even if CLI wasn't found
            var tsNic = NetworkInfo.GetActiveAddresses().FirstOrDefault(a => a.LinkKind == LinkKind.Tailscale);
            if (tsNic is not null)
            {
                return new TailscaleStatusSnapshot(
                    IsInstalled: true,
                    IsRunning: true,
                    BackendState: "Running",
                    SelfIp: tsNic.Address.ToString(),
                    SelfHostName: Environment.MachineName,
                    TailnetName: null,
                    OnlinePeers: Array.Empty<TailscalePeerRecord>());
            }

            return TailscaleStatusSnapshot.NotInstalled;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "status --json",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc is null)
                return TailscaleStatusSnapshot.NotInstalled;

            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new TailscaleStatusSnapshot(
                    IsInstalled: true,
                    IsRunning: false,
                    BackendState: "Timeout",
                    SelfIp: null,
                    SelfHostName: null,
                    TailnetName: null,
                    OnlinePeers: Array.Empty<TailscalePeerRecord>());
            }

            string stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(stdout) && stdout.TrimStart().StartsWith('{'))
            {
                return ParseStatusJson(stdout);
            }

            return new TailscaleStatusSnapshot(
                IsInstalled: true,
                IsRunning: false,
                BackendState: "Stopped",
                SelfIp: null,
                SelfHostName: null,
                TailnetName: null,
                OnlinePeers: Array.Empty<TailscalePeerRecord>());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new TailscaleStatusSnapshot(
                IsInstalled: true,
                IsRunning: false,
                BackendState: "Unavailable",
                SelfIp: null,
                SelfHostName: null,
                TailnetName: null,
                OnlinePeers: Array.Empty<TailscalePeerRecord>());
        }
    }

    public static TailscaleStatusSnapshot ParseStatusJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return TailscaleStatusSnapshot.NotInstalled;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string backendState = TryGetString(root, "BackendState") ?? "Unknown";
            bool isRunning = string.Equals(backendState, "Running", StringComparison.OrdinalIgnoreCase);

            string? tailnetName = null;
            if (root.TryGetProperty("CurrentTailnet", out var tailnetEl) && tailnetEl.ValueKind == JsonValueKind.Object)
            {
                tailnetName = TryGetString(tailnetEl, "Name");
            }

            string? selfIp = null;
            string? selfHostName = null;
            if (root.TryGetProperty("Self", out var selfEl) && selfEl.ValueKind == JsonValueKind.Object)
            {
                selfHostName = TryGetString(selfEl, "HostName");
                selfIp = ExtractFirstIPv4(selfEl);
            }

            var peers = new List<TailscalePeerRecord>();
            if (isRunning && root.TryGetProperty("Peer", out var peersEl) && peersEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in peersEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                        continue;

                    bool online = TryGetBool(prop.Value, "Online");
                    if (!online)
                        continue;

                    string? ipv4 = ExtractFirstIPv4(prop.Value);
                    if (string.IsNullOrWhiteSpace(ipv4))
                        continue;

                    // Never include self if it somehow appears in Peer map
                    if (!string.IsNullOrWhiteSpace(selfIp) && string.Equals(ipv4, selfIp, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string hostName = TryGetString(prop.Value, "HostName") ?? ipv4;
                    string dnsName = (TryGetString(prop.Value, "DNSName") ?? string.Empty).TrimEnd('.');
                    string os = NormalizeOsName(TryGetString(prop.Value, "OS"));
                    bool active = TryGetBool(prop.Value, "Active");
                    string? curAddr = TryGetString(prop.Value, "CurAddr");
                    string? relay = TryGetString(prop.Value, "Relay");
                    bool isDirect = !string.IsNullOrWhiteSpace(curAddr);
                    string id = TryGetString(prop.Value, "ID") ?? prop.Name;

                    peers.Add(new TailscalePeerRecord(
                        Id: id,
                        HostName: hostName,
                        DnsName: dnsName,
                        OsPlatform: os,
                        IPv4Address: ipv4,
                        Online: online,
                        Active: active,
                        IsDirect: isDirect,
                        RelayRegion: string.IsNullOrWhiteSpace(relay) ? null : relay));
                }
            }

            peers.Sort((a, b) => string.Compare(a.HostName, b.HostName, StringComparison.OrdinalIgnoreCase));

            return new TailscaleStatusSnapshot(
                IsInstalled: true,
                IsRunning: isRunning && !string.IsNullOrWhiteSpace(selfIp),
                BackendState: backendState,
                SelfIp: selfIp,
                SelfHostName: selfHostName,
                TailnetName: tailnetName,
                OnlinePeers: peers);
        }
        catch
        {
            return new TailscaleStatusSnapshot(
                IsInstalled: true,
                IsRunning: false,
                BackendState: "ParseError",
                SelfIp: null,
                SelfHostName: null,
                TailnetName: null,
                OnlinePeers: Array.Empty<TailscalePeerRecord>());
        }
    }

    private static string? ExtractFirstIPv4(JsonElement obj)
    {
        if (!obj.TryGetProperty("TailscaleIPs", out var ipsEl) || ipsEl.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var item in ipsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            string? s = item.GetString();
            if (string.IsNullOrWhiteSpace(s)) continue;
            if (IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                return ip.ToString();
        }

        return null;
    }

    private static string? TryGetString(JsonElement obj, string propName)
    {
        return obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }

    private static bool TryGetBool(JsonElement obj, string propName)
    {
        return obj.TryGetProperty(propName, out var el) &&
               (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False) &&
               el.GetBoolean();
    }

    private static string NormalizeOsName(string? os)
    {
        if (string.IsNullOrWhiteSpace(os)) return "Remote";
        return os.Trim().ToLowerInvariant() switch
        {
            "windows" => "Windows",
            "linux" => "Linux",
            "macos" or "darwin" => "macOS",
            "android" => "Android",
            "ios" => "iOS",
            _ => os.Trim()
        };
    }

    private static IEnumerable<string> GetWindowsCandidates()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (!string.IsNullOrWhiteSpace(pf))
            yield return Path.Combine(pf, "Tailscale", "tailscale.exe");
        if (!string.IsNullOrWhiteSpace(pf86))
            yield return Path.Combine(pf86, "Tailscale", "tailscale.exe");
        if (!string.IsNullOrWhiteSpace(localApp))
            yield return Path.Combine(localApp, "Tailscale", "tailscale.exe");
    }

    private static IEnumerable<string> GetLinuxCandidates()
    {
        yield return "/usr/bin/tailscale";
        yield return "/usr/local/bin/tailscale";
        yield return "/snap/bin/tailscale";
    }

    private static IEnumerable<string> GetMacCandidates()
    {
        yield return "/Applications/Tailscale.app/Contents/MacOS/Tailscale";
        yield return "/usr/local/bin/tailscale";
        yield return "/opt/homebrew/bin/tailscale";
    }
}
