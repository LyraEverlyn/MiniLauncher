using System.Net;
using System.Net.Http;
using MiniLauncher.Services;

namespace MiniLauncher.Tests
{
    public class LockdownToggleTests
    {
        [Fact]
        public void ProxyBlocksOnlyThePortItCanSee()
        {
            // The proxy only sees the HTTP alloc port; the raw ws gateways are separate (WFP's job), so they must
            // NOT be in the set the proxy claims to block (that was the misleading part the review caught).
            Assert.Contains(19601, InviteChannelRule.Ports);
            Assert.DoesNotContain(19701, InviteChannelRule.Ports);
            Assert.DoesNotContain(19702, InviteChannelRule.Ports);
            Assert.Contains(19701, InviteChannelRule.RawGatewayPorts);
            Assert.Contains(19702, InviteChannelRule.RawGatewayPorts);
        }

        [Fact]
        public void IsInvitePathMatchesTheMinilbEndpointOnly()
        {
            // The push channel (alloc + rpc) all sits under /minilb/, on any host/port. This is the stable signal
            // the live trace showed we need, because the gateway host:port the server hands out varies.
            Assert.True(InviteChannelRule.IsInvitePath("/minilb/alloc"));
            Assert.True(InviteChannelRule.IsInvitePath("/MiniLB/rpc"));        // case-insensitive
            Assert.True(InviteChannelRule.IsInvitePath("/v2/minilb/alloc"));   // not anchored at the root
            Assert.False(InviteChannelRule.IsInvitePath("/minilobby/alloc"));  // different endpoint
            Assert.True(InviteChannelRule.IsInvitePath("/minigate/gate/"));    // the push WebSocket
            Assert.False(InviteChannelRule.IsInvitePath("/login"));
            Assert.False(InviteChannelRule.IsInvitePath(""));
            Assert.False(InviteChannelRule.IsInvitePath(null));
        }

        [Fact]
        public async Task ProxyRefusesMinilbPathOnAnyPortWhenInviteBlockOn()
        {
            using var proxy = new GameProxy(HostFilter.Default(), (_, _) => { }) { BlockInviteChannel = true };
            using var handler = new HttpClientHandler { Proxy = new WebProxy($"http://127.0.0.1:{proxy.Port}"), UseProxy = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            // 192.0.2.0/24 is TEST-NET-1 (never routable): if the proxy did NOT refuse first it would try to
            // connect upstream and we'd see 502/timeout, not 403. A 403 proves it was refused at the proxy by
            // the /minilb/ path, on a non-19601 port.
            var resp = await http.GetAsync("http://192.0.2.1:8088/minilb/alloc");
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        [Fact]
        public void SanitizeUrlRedactsSecretsButKeepsThePath()
        {
            // The evidence log must never record the game's own credentials, but must keep the path/host so we
            // can see what delivered a payload.
            Assert.Equal("http://h/server/friend", RequestHistory.SanitizeUrl("http://h/server/friend"));
            Assert.Equal("http://h/a?uin=123&token=***",
                RequestHistory.SanitizeUrl("http://h/a?uin=123&token=abc123"));
            Assert.Equal("http://h/a?sign=***&sessionid=***&id=7",
                RequestHistory.SanitizeUrl("http://h/a?sign=deadbeef&sessionid=zzz&id=7"));
            Assert.DoesNotContain("abc123", RequestHistory.SanitizeUrl("http://h/a?access_token=abc123"));
        }

        [Fact]
        public void InviteGatewayFirewallBlocksTheAllocAndRawGatewayPorts()
        {
            Assert.Contains(19601, InviteGatewayFirewall.DefaultPorts); // alloc (proxy backup)
            Assert.Contains(19701, InviteGatewayFirewall.DefaultPorts); // raw ws gateway the game dialed live
            Assert.Contains(19702, InviteGatewayFirewall.DefaultPorts); // raw ws gateway
        }

        [Fact]
        public void MandatoryLabelRoundTripsOnWindows()
        {
            if (!OperatingSystem.IsWindows()) return; // native label APIs are Windows-only; verified on device
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mlrb_" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            string file = System.IO.Path.Combine(dir, "secret.txt");
            System.IO.File.WriteAllText(file, "x");
            try
            {
                Assert.False(MandatoryLabel.HasNoReadUp(file));
                Assert.Equal(0u, MandatoryLabel.SetNoReadUp(dir));
                Assert.True(MandatoryLabel.HasNoReadUp(file)); // inherited by the existing child
                Assert.Equal(0u, MandatoryLabel.Clear(dir));
                Assert.False(MandatoryLabel.HasNoReadUp(file));
            }
            finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void InviteChannelBlockIsOffByDefault()
        {
            using var proxy = new GameProxy(HostFilter.Default(), (_, _) => { });
            Assert.False(proxy.BlockInviteChannel);
            proxy.BlockInviteChannel = true;
            Assert.True(proxy.BlockInviteChannel); // runtime toggle
        }

        [Fact]
        public void SecretProbesFindChromiumCredentialFiles()
        {
            // Path/enumeration logic only (no Windows API), so it runs on the build host.
            string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ud_" + System.Guid.NewGuid().ToString("N"), "User Data");
            string prof = System.IO.Path.Combine(root, "Default");
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(prof, "Network"));
            foreach (var f in new[] { System.IO.Path.Combine(root, "Local State"),
                                      System.IO.Path.Combine(prof, "Login Data"),
                                      System.IO.Path.Combine(prof, "Cookies"),
                                      System.IO.Path.Combine(prof, "Network", "Cookies") })
                System.IO.File.WriteAllText(f, "x");
            try
            {
                var probes = SensitiveFolderGuard.SecretProbes(root);
                Assert.Contains(probes, p => p.EndsWith("Local State"));
                Assert.Contains(probes, p => p.EndsWith(System.IO.Path.Combine("Default", "Login Data")));
                Assert.Contains(probes, p => p.EndsWith(System.IO.Path.Combine("Default", "Cookies")));
                Assert.Contains(probes, p => p.EndsWith(System.IO.Path.Combine("Network", "Cookies")));
                Assert.DoesNotContain(probes, p => p.EndsWith("Web Data")); // not created => not returned
            }
            finally { try { System.IO.Directory.Delete(System.IO.Path.GetDirectoryName(root)!, true); } catch { } }
        }

        [Fact]
        public void SensitiveFoldersAreDistinctAndExist()
        {
            // On the build host (non-Windows) the browser/Discord folders do not exist, so the list is empty;
            // the contract we assert is that it only returns existing folders and never duplicates.
            var folders = SensitiveFolderGuard.SensitiveFolders(includeDocuments: false);
            Assert.Equal(folders.Count, folders.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(folders, f => Assert.True(System.IO.Directory.Exists(f)));
        }
    }
}
