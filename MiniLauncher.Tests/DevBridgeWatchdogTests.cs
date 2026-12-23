using System.Net;
using MiniLauncher.Services;

namespace MiniLauncher.Tests
{
    public class DevBridgeWatchdogTests
    {
        private const string Hub = "120.24.63.165";
        private const string GameExe = @"C:\Game\MiniGameApp.exe";

        // Waits briefly for the watchdog's background poll to fire the callback.
        private static bool WaitForTrip(Func<bool> tripped)
        {
            for (int i = 0; i < 100 && !tripped(); i++) Thread.Sleep(20);
            return tripped();
        }

        private static DevBridgeWatchdog Make(out Func<string?> reason,
            IEnumerable<(IPAddress, uint)> connections, Func<uint, string?> resolve)
        {
            string? captured = null;
            var sync = new object();
            reason = () => { lock (sync) return captured; };
            return new DevBridgeWatchdog(
                onContact: r => { lock (sync) captured = r; },
                log: null,
                hubIps: [Hub],
                resolvePid: resolve,
                connections: () => connections.Select(c => (c.Item1, c.Item2)));
        }

        [Fact]
        public void Trips_when_a_game_process_connects_to_the_hub()
        {
            using var w = Make(out var reason,
                connections: [(IPAddress.Parse(Hub), 4242u)],
                resolve: _ => GameExe);

            Assert.True(WaitForTrip(() => reason() != null));
            Assert.Contains(Hub, reason());
            Assert.Contains("dohttp", reason());
        }

        [Fact]
        public void Ignores_a_non_game_process_connecting_to_the_hub()
        {
            // A separate studio/editor the player runs themselves must not force-close the game.
            using var w = Make(out var reason,
                connections: [(IPAddress.Parse(Hub), 5555u)],
                resolve: _ => @"C:\Studio\miniworld-studio.exe");

            Assert.False(WaitForTrip(() => reason() != null));
        }

        [Fact]
        public void Ignores_a_game_process_connecting_elsewhere()
        {
            using var w = Make(out var reason,
                connections: [(IPAddress.Parse("43.174.218.12"), 4242u)],
                resolve: _ => GameExe);

            Assert.False(WaitForTrip(() => reason() != null));
        }

        [Fact]
        public void Fires_the_callback_only_once()
        {
            int count = 0;
            using var w = new DevBridgeWatchdog(
                onContact: _ => Interlocked.Increment(ref count),
                hubIps: [Hub],
                resolvePid: _ => GameExe,
                connections: () => [(IPAddress.Parse(Hub), 4242u)]);

            WaitForTrip(() => Volatile.Read(ref count) > 0);
            Thread.Sleep(120); // let a couple more poll cycles run
            Assert.Equal(1, Volatile.Read(ref count));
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
        public void FromMibAddr_decodes_network_byte_order()
        {
            // 120.24.63.165 as the little-endian uint the TCP table reports (network byte order bytes).
            uint dw = BitConverter.ToUInt32(IPAddress.Parse(Hub).GetAddressBytes(), 0);
            Assert.Equal(IPAddress.Parse(Hub), DevBridgeWatchdog.FromMibAddr(dw));
        }
    }
}
