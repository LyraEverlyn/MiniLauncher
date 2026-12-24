using System.Net;
using MiniLauncher.Services;

namespace MiniLauncher.Tests
{
    public class DevBridgeWatchdogTests
    {
        private const string Hub = "120.24.63.165";
        private const string GameExe = @"C:\Game\MiniGameApp.exe";

        // Waits briefly for the watchdog's background poll to act.
        private static bool WaitFor(Func<bool> condition)
        {
            for (int i = 0; i < 100 && !condition(); i++) Thread.Sleep(20);
            return condition();
        }

        private static DevBridgeWatchdog Make(out Func<string?> reason,
            IEnumerable<DevBridgeWatchdog.Conn> connections, Func<uint, string?> resolve)
        {
            string? captured = null;
            var sync = new object();
            reason = () => { lock (sync) return captured; };
            return new DevBridgeWatchdog(
                onContact: r => { lock (sync) captured = r; },
                log: null,
                hubIps: [Hub],
                resolvePid: resolve,
                connections: () => connections);
        }

        [Fact]
        public void Warns_and_cuts_when_a_game_process_connects_to_the_hub()
        {
            int severed = 0;
            var conn = new DevBridgeWatchdog.Conn(IPAddress.Parse(Hub), 4242u,
                () => Interlocked.Increment(ref severed));
            using var w = Make(out var reason, connections: [conn], resolve: _ => GameExe);

            Assert.True(WaitFor(() => reason() != null));
            Assert.Contains(Hub, reason());
            Assert.Contains("dohttp", reason());
            Assert.True(WaitFor(() => Volatile.Read(ref severed) > 0));
        }

        [Fact]
        public void Ignores_a_non_game_process_connecting_to_the_hub()
        {
            // A separate studio/editor the player runs themselves must not be touched.
            int severed = 0;
            var conn = new DevBridgeWatchdog.Conn(IPAddress.Parse(Hub), 5555u,
                () => Interlocked.Increment(ref severed));
            using var w = Make(out var reason, connections: [conn],
                resolve: _ => @"C:\Studio\miniworld-studio.exe");

            Assert.False(WaitFor(() => reason() != null));
            Assert.Equal(0, Volatile.Read(ref severed));
        }

        [Fact]
        public void Ignores_a_game_process_connecting_elsewhere()
        {
            int severed = 0;
            var conn = new DevBridgeWatchdog.Conn(IPAddress.Parse("43.174.218.12"), 4242u,
                () => Interlocked.Increment(ref severed));
            using var w = Make(out var reason, connections: [conn], resolve: _ => GameExe);

            Assert.False(WaitFor(() => reason() != null));
            Assert.Equal(0, Volatile.Read(ref severed));
        }

        [Fact]
        public void Warns_only_once_even_across_repeated_polls()
        {
            int warned = 0;
            var conn = new DevBridgeWatchdog.Conn(IPAddress.Parse(Hub), 4242u, null);
            using var w = new DevBridgeWatchdog(
                onContact: _ => Interlocked.Increment(ref warned),
                hubIps: [Hub],
                resolvePid: _ => GameExe,
                connections: () => [conn]);

            WaitFor(() => Volatile.Read(ref warned) > 0);
            Thread.Sleep(150); // let several more poll cycles run
            Assert.Equal(1, Volatile.Read(ref warned));
        }

        [Fact]
        public void Keeps_cutting_the_connection_on_every_poll()
        {
            int severed = 0;
            var conn = new DevBridgeWatchdog.Conn(IPAddress.Parse(Hub), 4242u,
                () => Interlocked.Increment(ref severed));
            using var w = new DevBridgeWatchdog(
                hubIps: [Hub], resolvePid: _ => GameExe, connections: () => [conn]);

            // The link reappears each poll until the game stops dialing, so it is cut more than once.
            Assert.True(WaitFor(() => Volatile.Read(ref severed) >= 2));
        }

        [Theory]
        [InlineData(@"C:\Game\MiniGameApp.exe", true)]
        [InlineData(@"C:\Game\iworldpc.exe", true)]
        [InlineData(@"C:\Game\MICROMININEW.EXE", true)]
        [InlineData(@"C:\Studio\studio.exe", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsGameExecutable_matches_only_known_game_names(string? path, bool expected)
        {
            Assert.Equal(expected, DevBridgeWatchdog.IsGameExecutable(path));
        }

        [Fact]
        public void Dispose_while_polling_does_not_throw_and_is_idempotent()
        {
            // Disposing races the background poll thread's read of the token source; it must not crash.
            for (int i = 0; i < 20; i++)
            {
                var w = new DevBridgeWatchdog(
                    hubIps: [Hub], resolvePid: _ => GameExe,
                    connections: () => [new DevBridgeWatchdog.Conn(IPAddress.Parse(Hub), 4242u, null)]);
                w.Dispose();
                w.Dispose(); // second dispose must be safe too
            }
        }

        [Fact]
        public void FromMibAddr_decodes_network_byte_order()
        {
            uint dw = BitConverter.ToUInt32(IPAddress.Parse(Hub).GetAddressBytes(), 0);
            Assert.Equal(IPAddress.Parse(Hub), DevBridgeWatchdog.FromMibAddr(dw));
        }
    }
}
