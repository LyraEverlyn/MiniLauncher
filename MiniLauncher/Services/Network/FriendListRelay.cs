using System.IO;
using System.Net.Http;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Answers the friend-service calls the game makes while the invite channel is refused. It fetches the friend
    /// list itself and passes on a cleaned copy. Every other friend call gets a "failed" answer in the game's own
    /// format, because a bare 403 stops the game's friend-list code half way. Friend details and status, which the
    /// game may run as code, arrive over the push channel and stay refused.
    /// </summary>
    internal sealed class FriendListRelay(ConnectionPolicy policy, UpstreamConnector upstreams,
        Action<Refusal> report, LogSink log)
    {
        /// <summary>The HTTP answer for one friend-service call.</summary>
        public async Task<string> AnswerAsync(Uri url, ChatpushRpc call, CancellationToken token)
        {
            string answer = call.FailureAnswer();
            if (!call.IsFriendList)
                report(InviteChannelRule.Refuse(url.Host, url.Port, $"{url.AbsolutePath} {call.Method}"));
            else if (policy.CheckHost(new(RequestKind.PlainHttp, url.Host, url.Port, url.AbsolutePath,
                         $"http://{url.Host}:{url.Port}{url.AbsolutePath}")) is { } refusal)
                report(refusal);
            else
            {
                string? list = null;
                try { list = call.CleanFriendList(await FetchAsync(url, token)); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
                {
                    log.Network($"FRIEND LIST could not be fetched: {ex.Message}");
                }
                if (list != null) answer = list;
                log.Network(list != null ? "FRIEND LIST passed to the game (status and invites still refused)"
                                 : "FRIEND LIST not passed: no readable answer");
            }
            return "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n" +
                $"Content-Length: {answer.Length}\r\nConnection: close\r\n\r\n{answer}";
        }

        private async Task<string> FetchAsync(Uri url, CancellationToken token)
        {
            // UseProxy = false: the launcher's own http_proxy variable points back at this proxy.
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectCallback = async (context, _) =>
                    (await upstreams.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token))?.GetStream()
                        ?? throw new IOException("the server could not be reached"),
            };
            using var http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15),
                MaxResponseContentBufferSize = 4 * 1024 * 1024,
            };
            return await http.GetStringAsync(url, token);
        }
    }
}
