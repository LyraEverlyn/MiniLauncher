using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MiniLauncher.Services
{
    /// <summary>The game's device ID ("WIN" and 32 hex digits) and the encoding of its achive_profile file.</summary>
    public static partial class DeviceIdFormat
    {
        private const string Standard = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=";
        private const string Game = "Vg21WQ5KdRt0yNpcr9m4O3PoHaZvsLeCY8FjSwiTkUbuEBIJlAG7fqXM6xDnzh-;_";

        public static string NewRandom() =>
            "WIN" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        /// <summary>The content of achive_profile for an ID, byte for byte as the official launcher writes it.</summary>
        public static string EncodeProfile(string deviceId)
        {
            string json = $"{{\n\t\"deviceID\": \"{deviceId}\" \n}} \n";
            return Translate(Convert.ToBase64String(Encoding.UTF8.GetBytes(json)), Standard, Game);
        }

        /// <summary>The ID in the content of achive_profile, or null if there is none.</summary>
        public static string? DecodeProfile(string content)
        {
            try
            {
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(Translate(content.Trim(), Game, Standard)));
                return IdPattern().Match(json) is { Success: true } m ? m.Value : null;
            }
            catch (FormatException) { return null; }
        }

        /// <summary>Enough of an ID to tell it from another, without giving it away in a log or screenshot.</summary>
        public static string Short(string? deviceId) =>
            deviceId == null ? "(none)" : deviceId.Length < 16 ? "(invalid)" : $"{deviceId[..7]}…{deviceId[^4..]}";

        private static string Translate(string text, string from, string to) =>
            string.Concat(text.Select(c => from.IndexOf(c) is >= 0 and var i ? to[i] : '?')); // '?' is not base64

        [GeneratedRegex("WIN[0-9a-fA-F]{32}")]
        private static partial Regex IdPattern();
    }
}
