using System.Security.Cryptography;
using System.Text;

namespace MiniLauncher.Services
{
    /// <summary>Builds the command line the game expects from its launcher.</summary>
    public static class GameLaunch
    {
        public const string Executable = "MiniGameApp.exe";

        /// <summary>A command line with a fresh random device id and session id.</summary>
        public static string NewArguments(string apiId) => Arguments(DeviceIdFormat.NewRandom(), RandomHex(16), apiId);

        internal static string Arguments(string deviceId, string sessionId, string apiId)
        {
            string info = $"account=MNWPC&deviceId={deviceId}&sessionId={sessionId}&userNames=&openstring=&apiid={apiId}";
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(info)).TrimEnd('=') + "*";
            return $"parenthwnd=0&baseinfo={encoded}";
        }

        private static string RandomHex(int bytes) =>
            Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
    }
}
