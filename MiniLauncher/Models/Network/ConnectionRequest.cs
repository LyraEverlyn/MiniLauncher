namespace MiniLauncher.Models
{
    /// <summary>How the proxy learned where the game wants to go, which decides what a rule can see.</summary>
    public enum RequestKind
    {
        /// <summary>Plain HTTP: host, port and path.</summary>
        PlainHttp,
        /// <summary>The opening of an HTTPS tunnel: host and port, never the path.</summary>
        Tunnel,
        /// <summary>The server name in the TLS greeting sent inside a tunnel.</summary>
        TlsName,
    }

    /// <summary>One thing the game asks to connect to.</summary>
    /// <param name="Text">How the request is written in the log.</param>
    public sealed record ConnectionRequest(RequestKind Kind, string Host, int Port, string Path, string Text);
}
