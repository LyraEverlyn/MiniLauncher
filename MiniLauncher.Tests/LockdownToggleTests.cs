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
            Assert.Contains(19601, GameProxy.InvitePorts);
            Assert.DoesNotContain(19701, GameProxy.InvitePorts);
            Assert.DoesNotContain(19702, GameProxy.InvitePorts);
            Assert.Contains(19701, GameProxy.RawGatewayPorts);
            Assert.Contains(19702, GameProxy.RawGatewayPorts);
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
            using var proxy = new GameProxy(HostFilter.Default(), _ => { });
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
