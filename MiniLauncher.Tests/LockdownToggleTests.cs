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
