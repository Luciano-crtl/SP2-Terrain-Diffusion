using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Worlds;

namespace SP2TerrainDiffusion.Backend
{
    // One answer from the generator server. Status 0 = no answer (not running, refused, timed out).
    internal sealed class ServerReply
    {
        public int Status;
        public byte[] Body = new byte[0];

        // When the body was read and nobody keeps it: its array serves another answer. Optional.
        public void Release()
        {
            byte[] body = Body;
            Body = new byte[0];
            Ground.Buffers.ReturnBytes(body);
        }
        public string Source = "";   // X-Source of /block: disk or generated
        public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Error = "";
        public double Ms;

        public bool Ok => Status == 200;

        public string Header(string name)
        {
            string value;
            return Headers.TryGetValue(name, out value) ? value : "";
        }

        public object Json()
        {
            try
            {
                return MiniJson.Parse(Encoding.UTF8.GetString(Body));
            }
            catch (Exception)
            {
                return null;
            }
        }

        public string Describe()
        {
            if (Status == 0) return Error;
            string text = Encoding.UTF8.GetString(Body, 0, Math.Min(Body.Length, 300));
            string error = MiniJson.Str(Json(), "error", "");
            return "HTTP " + Status + (error.Length > 0 ? ": " + error : text.Length > 0 && text.Length < 200 ? ": " + text : "");
        }
    }

    // HTTP to the local generator server (127.0.0.1 only). Requests run on the thread pool; callers keep the Task and look at it from
    // their Tick on the main thread, so nothing here touches Unity.
    internal static class ServerApi
    {
        public static Task<ServerReply> Get(string pathAndQuery, float timeoutSeconds)
        {
            return Task.Run(() => Send("GET", pathAndQuery, null, timeoutSeconds));
        }

        public static Task<ServerReply> Post(string path, Dictionary<string, object> body, float timeoutSeconds)
        {
            byte[] data = Encoding.UTF8.GetBytes(Worlds.Json.Write(body ?? new Dictionary<string, object>()));
            return Task.Run(() => Send("POST", path, data, timeoutSeconds));
        }

        // Blocking: only for the thread pool, or for a short call while the game quits.
        public static ServerReply Send(string method, string pathAndQuery, byte[] body, float timeoutSeconds)
        {
            ServerReply reply = new ServerReply();
            Stopwatch clock = Stopwatch.StartNew();
            // Plain HTTP/1.0 over a socket: one request per connection, the server closes it after the answer. The game's Mono
            // HttpWebRequest never got an answer from the local server in game (P4 test), so nothing of System.Net's HTTP stack is used.
            try
            {
                int ms = (int)Math.Max(100f, timeoutSeconds * 1000f);
                using (TcpClient client = new TcpClient())
                {
                    client.NoDelay = true;
                    IAsyncResult connect = client.BeginConnect(IPAddress.Loopback, TdConfig.ServerPort.Value, null, null);
                    if (!connect.AsyncWaitHandle.WaitOne(Math.Min(ms, 3000)))
                        throw new TimeoutException("connect timed out");
                    client.EndConnect(connect);
                    client.SendTimeout = ms;
                    client.ReceiveTimeout = ms;
                    using (NetworkStream stream = client.GetStream())
                    {
                        byte[] payload = body ?? new byte[0];
                        string head = method + " " + pathAndQuery + " HTTP/1.0\r\nHost: 127.0.0.1\r\nConnection: close\r\n" +
                                      (body != null ? "Content-Type: application/json\r\n" : "") +
                                      "Content-Length: " + payload.Length + "\r\n\r\n";
                        byte[] headBytes = Encoding.ASCII.GetBytes(head);
                        stream.Write(headBytes, 0, headBytes.Length);
                        if (payload.Length > 0) stream.Write(payload, 0, payload.Length);
                        stream.Flush();

                        Receive(stream, reply);
                    }
                }
            }
            catch (Exception e)
            {
                reply.Status = 0;
                reply.Error = e.GetType().Name + ": " + e.Message;
            }
            reply.Ms = clock.Elapsed.TotalMilliseconds;
            return reply;
        }

        // The head, then the body straight into its own array (a big one is rented: ServerReply.Release).
        private static void Receive(Stream stream, ServerReply reply)
        {
            byte[] data = new byte[4096];
            int have = 0, end = -1;
            while (end < 0)
            {
                if (have == data.Length)
                {
                    if (have >= 65536) throw new IOException("the answer's head is too long");
                    Array.Resize(ref data, have * 2);
                }
                int n = stream.Read(data, have, data.Length - have);
                if (n <= 0) throw new IOException("incomplete answer (" + have + " bytes)");
                int from = Math.Max(0, have - 3);
                have += n;
                for (int i = from; i + 3 < have; i++)
                    if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                    {
                        end = i;
                        break;
                    }
            }
            string[] lines = Encoding.ASCII.GetString(data, 0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] status = lines[0].Split(' ');
            if (status.Length < 2 || !int.TryParse(status[1], out reply.Status)) throw new IOException("bad status line '" + lines[0] + "'");
            int length = -1;
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string name = lines[i].Substring(0, colon).Trim();
                string value = lines[i].Substring(colon + 1).Trim();
                reply.Headers[name] = value;
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(value, out length);
                else if (name.Equals("X-Source", StringComparison.OrdinalIgnoreCase)) reply.Source = value;
            }
            int start = end + 4, available = have - start;
            if (length < 0)
            {
                using (MemoryStream all = new MemoryStream())
                {
                    all.Write(data, start, available);
                    stream.CopyTo(all);   // until the server closes the connection
                    reply.Body = all.ToArray();
                }
                return;
            }
            byte[] body = Ground.Buffers.RentBytes(length);
            int at = Math.Min(available, length);
            Buffer.BlockCopy(data, start, body, 0, at);
            while (at < length)
            {
                int n = stream.Read(body, at, length - at);
                if (n <= 0) throw new IOException("answer cut short (" + at + " of " + length + " bytes)");
                at += n;
            }
            reply.Body = body;
        }

        public static string Query(params object[] pairs)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i + 1 < pairs.Length; i += 2)
            {
                sb.Append(i == 0 ? '?' : '&').Append(pairs[i]).Append('=')
                  .Append(Uri.EscapeDataString(Convert.ToString(pairs[i + 1], System.Globalization.CultureInfo.InvariantCulture)));
            }
            return sb.ToString();
        }
    }
}
