using MiniLauncher.Services;

namespace MiniLauncher.Tests
{
    public class LockdownToggleTests
    {
        [Fact]
        public void InvitePortsAreThePushChannelPorts()
        {
            Assert.Contains(19601, GameProxy.InvitePorts); // HTTP alloc (/minilb/alloc)
            Assert.Contains(19701, GameProxy.InvitePorts); // ws gateway
            Assert.Contains(19702, GameProxy.InvitePorts); // ws gateway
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
