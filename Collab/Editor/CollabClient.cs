using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnityCollab
{
    /// <summary>Thin ClientWebSocket wrapper. Everything is queued; the main thread polls TryRead().</summary>
    public class CollabClient
    {
        ClientWebSocket ws;
        CancellationTokenSource cts;
        readonly ConcurrentQueue<string> inbox = new ConcurrentQueue<string>();
        readonly ConcurrentQueue<string> outbox = new ConcurrentQueue<string>();

        public volatile bool Closed;
        public string LastError;
        public int OutboxCount { get { return outbox.Count; } }

        public bool TryRead(out string s) { return inbox.TryDequeue(out s); }
        public void Send(string s) { outbox.Enqueue(s); }

        public void Start(string url, string firstMessage)
        {
            cts = new CancellationTokenSource();
            var token = cts.Token;
            Task.Run(async () =>
            {
                try
                {
                    ws = new ClientWebSocket();
                    ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                    await ws.ConnectAsync(new Uri(url), token);
                    outbox.Enqueue(firstMessage);
                    var recv = ReceiveLoop(token);
                    var send = SendLoop(token);
                    await Task.WhenAny(recv, send);
                }
                catch (Exception e)
                {
                    if (!token.IsCancellationRequested) LastError = e.Message;
                }
                finally
                {
                    Closed = true;
                    try { if (ws != null) ws.Dispose(); } catch { }
                }
            });
        }

        async Task ReceiveLoop(CancellationToken ct)
        {
            var buf = new byte[64 * 1024];
            var ms = new MemoryStream();
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                inbox.Enqueue(Encoding.UTF8.GetString(ms.ToArray()));
            }
        }

        async Task SendLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                string s;
                if (outbox.TryDequeue(out s))
                {
                    var bytes = Encoding.UTF8.GetBytes(s);
                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
                }
                else await Task.Delay(5, ct);
            }
        }

        public void Stop()
        {
            try { if (cts != null) cts.Cancel(); } catch { }
            try { if (ws != null) ws.Abort(); } catch { }
        }
    }
}
