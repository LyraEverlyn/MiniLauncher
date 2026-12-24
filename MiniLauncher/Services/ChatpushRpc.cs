using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniLauncher.Services
{
    /// <summary>
    /// One call the game makes to "/minilb/rpc/" (chatpush_rpc in managerbase.lua). The URL's extend_data holds a
    /// JSON array [service, method, arguments], obfuscated by rotating each byte and XORing it with a repeating
    /// four-byte key, then base64. The answer uses the same scheme.
    /// <para>
    /// The key is worked out from the text every call starts with, so it is not stored here and a changed key keeps
    /// working. Anything that does not decode to a proper call is not recognised, and the caller refuses it.
    /// </para>
    /// </summary>
    public sealed class ChatpushRpc
    {
        private const int KeyLength = 4;

        // The start of the JSON text for a call to the friend service, with and without spacing.
        private static readonly string[] KnownStarts = ["[\"bu", "[ \"b", "[\n\"b", "[\n\t\"", "[\n  ", "[\r\n\""];

        private static readonly JsonSerializerOptions Plain =
            new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private readonly byte[] _key;

        public string Service { get; }
        public string Method { get; }

        /// <summary>The call that returns the player's friends: ids, relation, online flag and note.</summary>
        public bool IsFriendList => Service == "buddysvr" && Method == "friend_list";

        private ChatpushRpc(byte[] key, string service, string method)
        {
            _key = key;
            Service = service;
            Method = method;
        }

        /// <summary>Reads the call in a "/minilb/rpc/" URL, or returns null when it is not a friend-service call.</summary>
        public static ChatpushRpc? Read(Uri url)
        {
            if (!url.AbsolutePath.TrimEnd('/').Equals("/minilb/rpc", StringComparison.OrdinalIgnoreCase)) return null;
            string[] values = url.Query.TrimStart('?').Split('&')
                .Where(p => p.StartsWith("extend_data=", StringComparison.Ordinal))
                .Select(p => p["extend_data=".Length..]).ToArray();
            // Two copies could be read differently by the server than by us.
            if (values.Length != 1) return null;

            byte[]? data = FromBase64(Uri.UnescapeDataString(values[0])
                .Replace('-', '+').Replace(';', '/').Replace('_', '='));
            if (data == null || data.Length < KeyLength) return null;

            foreach (string start in KnownStarts)
            {
                byte[] key = new byte[KeyLength];
                for (int i = 0; i < KeyLength; i++) key[i] = (byte)(data[i] ^ Rotate(start[i], 3));
                if (ParseArray(Decrypt(data, key)) is { Count: >= 2 } call
                    && call[0] is JsonValue s && s.TryGetValue(out string? service) && service == "buddysvr"
                    && call[1] is JsonValue m && m.TryGetValue(out string? method))
                    return new ChatpushRpc(key, service, method);
            }
            return null;
        }

        /// <summary>An answer that tells the game the call failed, in the form it expects.</summary>
        public string FailureAnswer() => Encode("[-1]");

        /// <summary>
        /// Rebuilds a friend_list answer from plain values only. The game runs some strings from friend data as
        /// Lua code, so nested values (such as a status) are dropped and the characters needed to break out of a
        /// Lua string are removed. Returns null when the answer is not a friend list.
        /// </summary>
        public string? CleanFriendList(string answer)
        {
            var standard = new StringBuilder(answer.Length);
            foreach (char c in answer)
                if (char.IsAsciiLetterOrDigit(c) || c is '+' or '/') standard.Append(c); // as the game does
            while (standard.Length % 4 != 0) standard.Append('=');
            byte[]? data = FromBase64(standard.ToString());
            if (data == null || ParseArray(Decrypt(data, _key)) is not { Count: >= 1 } result) return null;
            if (result[0] is not JsonValue code || code.GetValueKind() != JsonValueKind.Number) return null;

            var clean = new JsonArray(code.DeepClone());
            if (result.Count > 1 && result[1] != null)
            {
                if (result[1] is JsonObject { Count: 0 }) clean.Add(new JsonArray()); // an empty Lua table
                else if (result[1] is JsonArray friends)
                {
                    var list = new JsonArray();
                    foreach (JsonNode? friend in friends)
                    {
                        if (friend is not JsonObject fields) return null;
                        list.Add(CleanFriend(fields));
                    }
                    clean.Add(list);
                }
                else return null;
            }
            return Encode(clean.ToJsonString(Plain));
        }

        private static JsonObject CleanFriend(JsonObject fields)
        {
            var clean = new JsonObject();
            foreach (var (name, value) in fields)
            {
                if (value is not JsonValue plain || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) continue;
                clean[name] = plain.TryGetValue(out string? text)
                    ? string.Concat(text.Where(c => !char.IsControl(c) && c is not ('"' or '\'' or '\\' or '[' or ']')))
                    : plain.DeepClone();
            }
            return clean;
        }

        private string Encode(string json)
        {
            byte[] data = Encoding.UTF8.GetBytes(json);
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(Rotate(data[i], 3) ^ _key[i % KeyLength]);
            return Convert.ToBase64String(data);
        }

        private static byte[] Decrypt(byte[] data, byte[] key)
        {
            var plain = new byte[data.Length];
            for (int i = 0; i < data.Length; i++) plain[i] = Rotate(data[i] ^ key[i % KeyLength], 5);
            return plain;
        }

        private static byte Rotate(int value, int bits) => (byte)((value << bits) | (value >> (8 - bits)));

        private static byte[]? FromBase64(string text)
        {
            try { return Convert.FromBase64String(text); }
            catch (FormatException) { return null; }
        }

        private static JsonArray? ParseArray(byte[] utf8)
        {
            // Strict text decoding and no duplicate names, so the game cannot read the data differently from us.
            try
            {
                string text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(utf8);
                return JsonNode.Parse(text, documentOptions: new() { AllowDuplicateProperties = false }) as JsonArray;
            }
            catch (Exception ex) when (ex is JsonException or DecoderFallbackException) { return null; }
        }
    }
}
