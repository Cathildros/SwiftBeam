using System.Net;
using SwiftBeam.Core.Discovery;
using Xunit;

namespace SwiftBeam.Core.Tests;

public sealed class TailscaleDiscoveryTests
{
    [Theory]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.100.100.100", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.128.0.1", false)]
    [InlineData("10.0.0.250", false)]
    [InlineData("192.168.1.5", false)]
    [InlineData("169.254.1.2", false)]
    public void IsTailscaleIPv4_MatchesCgnatRangeOnly(string ipText, bool expected)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expected, NetworkInfo.IsTailscaleIPv4(ip));
    }

    [Fact]
    public void ClassifyRemoteAddress_ReturnsTailscaleForTailscaleIp()
    {
        var kind = NetworkInfo.ClassifyRemoteAddress(
            IPAddress.Parse("100.92.14.88"),
            Array.Empty<LocalInterfaceAddress>());

        Assert.Equal(LinkKind.Tailscale, kind);
    }

    [Fact]
    public void PeerInfo_PrefersLocalLanOverTailscaleWhenBothExist()
    {
        var peer = new PeerInfo("srv-1", "HomePC", "Windows", 45890, requiresPin: true, allowUnencrypted: false);
        peer.UpsertEndpoint("100.88.12.34", 45890, LinkKind.Tailscale);
        Assert.True(peer.IsTailscaleBest);
        Assert.Equal("Tailscale", peer.BestEndpoint?.LinkBadge);

        // When back on home Wi-Fi, local LAN automatically wins over Tailscale
        peer.UpsertEndpoint("10.0.0.250", 45890, LinkKind.WiFi);
        Assert.False(peer.IsTailscaleBest);
        Assert.True(peer.HasTailscale);
        Assert.Equal("Wi-Fi", peer.BestEndpoint?.LinkBadge);
        Assert.Equal("10.0.0.250", peer.BestEndpoint?.Host);
    }

    [Fact]
    public void ParseStatusJson_ParsesRunningTailnetAndOnlinePeers()
    {
        const string json = """
        {
          "BackendState": "Running",
          "CurrentTailnet": { "Name": "user@example.com" },
          "Self": {
            "HostName": "arizona-laptop",
            "DNSName": "arizona-laptop.tail1234.ts.net.",
            "TailscaleIPs": ["100.101.10.2", "fd7a:115c:a1e0::2"],
            "Online": true
          },
          "Peer": {
            "nodekey:aaa": {
              "ID": "101",
              "HostName": "home-desktop",
              "DNSName": "home-desktop.tail1234.ts.net.",
              "OS": "windows",
              "TailscaleIPs": ["100.101.10.1", "fd7a:115c:a1e0::1"],
              "Online": true,
              "Active": true,
              "CurAddr": "203.0.113.5:41641",
              "Relay": "phx"
            },
            "nodekey:bbb": {
              "ID": "102",
              "HostName": "offline-box",
              "DNSName": "offline-box.tail1234.ts.net.",
              "OS": "linux",
              "TailscaleIPs": ["100.101.10.9"],
              "Online": false,
              "Active": false
            },
            "nodekey:ccc": {
              "ID": "103",
              "HostName": "pixel-phone",
              "DNSName": "pixel-phone.tail1234.ts.net.",
              "OS": "android",
              "TailscaleIPs": ["100.101.10.5"],
              "Online": true,
              "Active": false,
              "CurAddr": "",
              "Relay": "dfw"
            }
          }
        }
        """;

        var snapshot = TailscaleDiscoveryService.ParseStatusJson(json);

        Assert.True(snapshot.IsInstalled);
        Assert.True(snapshot.IsRunning);
        Assert.Equal("Running", snapshot.BackendState);
        Assert.Equal("100.101.10.2", snapshot.SelfIp);
        Assert.Equal("arizona-laptop", snapshot.SelfHostName);
        Assert.Equal("user@example.com", snapshot.TailnetName);
        Assert.Equal(2, snapshot.OnlinePeers.Count);
        Assert.Equal("home-desktop", snapshot.OnlinePeers[0].HostName);
        Assert.Equal("Windows", snapshot.OnlinePeers[0].OsPlatform);
        Assert.Equal("100.101.10.1", snapshot.OnlinePeers[0].IPv4Address);
        Assert.True(snapshot.OnlinePeers[0].IsDirect);
        Assert.Equal("Direct", snapshot.OnlinePeers[0].RouteLabel);
        Assert.Equal("pixel-phone", snapshot.OnlinePeers[1].HostName);
        Assert.Equal("Android", snapshot.OnlinePeers[1].OsPlatform);
        Assert.False(snapshot.OnlinePeers[1].IsDirect);
        Assert.Equal("Relay (dfw)", snapshot.OnlinePeers[1].RouteLabel);
    }

    [Fact]
    public void ParseStatusJson_HandlesStoppedAndMalformedJsonSafely()
    {
        var stopped = TailscaleDiscoveryService.ParseStatusJson("""{"BackendState":"NeedsLogin"}""");
        Assert.True(stopped.IsInstalled);
        Assert.False(stopped.IsRunning);
        Assert.Equal("NeedsLogin", stopped.BackendState);
        Assert.Empty(stopped.OnlinePeers);

        var malformed = TailscaleDiscoveryService.ParseStatusJson("{not valid json");
        Assert.True(malformed.IsInstalled);
        Assert.False(malformed.IsRunning);
        Assert.Equal("ParseError", malformed.BackendState);
    }

    [Theory]
    [InlineData("docs/readme.txt", true)]
    [InlineData("sub/dir/file.bin", true)]
    [InlineData("../escape.txt", false)]
    [InlineData("sub/../../escape.txt", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("C:/Windows/win.ini", false)]
    [InlineData("", false)]
    public void AutoSyncEngine_IsSafeRelativePath_RejectsTraversalAndRootedPaths(string path, bool expected)
    {
        Assert.Equal(expected, SwiftBeam.Core.Sync.AutoSyncEngine.IsSafeRelativePath(path));
    }
}
