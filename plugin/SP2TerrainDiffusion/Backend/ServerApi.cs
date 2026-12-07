using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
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
        public string Source = "";   // X-Source of /block: disk or generated
        public string Error = "";
        public double Ms;

        public bool Ok => Status == 200;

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
        private static string BaseUrl => "http://127.0.0.1:" + TdConfig.ServerPort.Value;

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
            try
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(BaseUrl + pathAndQuery);
                request.Method = method;
                request.Proxy = null;              // never send localhost traffic to a system proxy
                request.KeepAlive = false;         // a long /block must not hold up the polls behind it on a shared connection
                int ms = (int)Math.Max(100f, timeoutSeconds * 1000f);
                request.Timeout = ms;
                request.ReadWriteTimeout = ms;
                if (body != null)
                {
                    request.ContentType = "application/json";
                    request.ContentLength = body.Length;
                    using (Stream s = request.GetRequestStream())
                        s.Write(body, 0, body.Length);
                }
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    Read(response, reply);
            }
            catch (WebException e)
            {
                if (e.Response is HttpWebResponse response)
                {
                    using (response)
                        Read(response, reply);
                }
                else
                {
                    reply.Status = 0;
                    reply.Error = e.Status + ": " + e.Message;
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

        private static void Read(HttpWebResponse response, ServerReply reply)
        {
            reply.Status = (int)response.StatusCode;
            reply.Source = response.Headers["X-Source"] ?? "";
            using (Stream s = response.GetResponseStream())
            using (MemoryStream m = new MemoryStream())
            {
                if (s != null) s.CopyTo(m);
                reply.Body = m.ToArray();
            }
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
