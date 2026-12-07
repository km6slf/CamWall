// CamWall.Core - how CamWall, CamWall NVR and CamWall AI talk to each other.
//
//   Pairing      An add-on shows a one-time pairing code. An admin enters the add-on's address and that code in
//                CamWall. The two sides agree on a shared secret with ECDH (P-256), salted with the code, and prove
//                to each other that they used the same code. The secret itself never crosses the network, which
//                matters on AREDN links: Part 97 rules out encrypting traffic, so anything sent is readable.
//   Service calls  Every call between paired installs is signed: HMAC-SHA256 over method, path, time and body hash.
//                Signatures are checked, not hidden. A call is accepted within 10 minutes of the receiver's clock;
//                a caller whose clock is further off learns the receiver's time from the refusal and retries.
//   Sign-on tokens  CamWall signs a short-lived token naming a user, role and permissions; a link from CamWall
//                carries it to an add-on, which then signs the user in without a password.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace CamWall
{
    public static class Crypto
    {
        public static string B64Url(byte[] b) { return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }

        public static byte[] B64UrlDecode(string s)
        {
            s = (s ?? "").Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4) { case 2: s += "=="; break; case 3: s += "="; break; }
            return Convert.FromBase64String(s);
        }

        public static string NewToken(int bytes) { return B64Url(RandomNumberGenerator.GetBytes(bytes)); }

        // Account passwords: PBKDF2-SHA1, 100,000 rounds (the format CamWall 2.0 stores).
        public static string HashPassword(string pw, string salt)
        {
            return B64Url(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pw ?? ""), B64UrlDecode(salt), 100000, HashAlgorithmName.SHA1, 32));
        }

        public static bool FixedEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
        }

        public static string Hmac(byte[] key, string text)
        {
            using (var h = new HMACSHA256(key)) return B64Url(h.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }

        public static string Sha256(byte[] data) { return Convert.ToHexString(SHA256.HashData(data ?? new byte[0])).ToLowerInvariant(); }

        public static long NowMs() { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
    }

    // One paired install, as the other side stores it.
    public class Peer
    {
        public string Id, Kind, Name, ServiceUrl, ViewerUrl;   // Kind: "camwall", "nvr" or "ai"
        public byte[] Secret;
        public long ClockOffsetMs;            // their clock minus ours, measured on calls
        public DateTime LastSeenUtc = DateTime.MinValue;
        public string LastError = "";
        public string IntroducedBy;           // for add-on to add-on peers: the CamWall id that introduced them (2.2)

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> {
                { "id", Id }, { "kind", Kind }, { "name", Name }, { "serviceUrl", ServiceUrl }, { "viewerUrl", ViewerUrl },
                { "secret", Secrets.Protect(Crypto.B64Url(Secret)) }, { "introducedBy", IntroducedBy } };
        }

        public static Peer FromDict(Dictionary<string, object> d)
        {
            Func<string, string> g = k => { object v; return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null; };
            string s = Secrets.Unprotect(g("secret"));
            if (string.IsNullOrEmpty(s)) return null;
            return new Peer { Id = g("id"), Kind = g("kind"), Name = g("name"), ServiceUrl = g("serviceUrl"), ViewerUrl = g("viewerUrl"), Secret = Crypto.B64UrlDecode(s), IntroducedBy = g("introducedBy") };
        }
    }

    public class SvcResult
    {
        public int Status;
        public string Text = "", Error;
        public byte[] Body = new byte[0];
        public bool Ok { get { return Error == null && Status >= 200 && Status < 300; } }
    }

    public static class Svc
    {
        public const string HPeer = "X-CamWall-Peer", HTime = "X-CamWall-Time", HSig = "X-CamWall-Sig";
        public const int WindowMs = 10 * 60 * 1000;
        static readonly HttpClient Client = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2), UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };
        // for calls allowed more than 30 s (timeoutMs above 30000, e.g. the NVR asking CamWall AI for a shift summary)
        static readonly HttpClient LongClient = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2), UseProxy = false }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        static readonly JsonCompat Json = new JsonCompat();

        static string Canonical(string method, string pathAndQuery, long ms, byte[] body)
        {
            return method.ToUpperInvariant() + "\n" + pathAndQuery + "\n" + ms.ToString(CultureInfo.InvariantCulture) + "\n" + Crypto.Sha256(body);
        }

        public static string Sign(byte[] secret, string method, string pathAndQuery, long ms, byte[] body)
        {
            return Crypto.Hmac(secret, Canonical(method, pathAndQuery, ms, body));
        }

        // ---- calling a peer
        public static SvcResult Call(Peer p, string myId, string method, string pathAndQuery, object jsonBody, int timeoutMs = 30000)
        {
            byte[] body = jsonBody == null ? new byte[0] : (jsonBody as byte[] ?? Encoding.UTF8.GetBytes(Json.Serialize(jsonBody)));
            SvcResult r = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                long ms = Crypto.NowMs() + p.ClockOffsetMs;
                r = Send(p, myId, method, pathAndQuery, body, ms, timeoutMs, out long theirMs, out long rtt);
                if (theirMs > 0)
                {
                    long mid = Crypto.NowMs() - rtt / 2;
                    long off = theirMs - mid;
                    // the offset decides the signing time, so follow it at once when calls are refused, gently otherwise
                    p.ClockOffsetMs = r.Status == 401 && r.Text.Contains("clock") ? off : (p.ClockOffsetMs * 3 + off) / 4;
                }
                if (r.Status == 401 && r.Text.Contains("clock") && attempt == 0) continue;
                break;
            }
            if (r.Error == null) { p.LastSeenUtc = DateTime.UtcNow; p.LastError = r.Ok ? "" : "HTTP " + r.Status; }
            else p.LastError = r.Error;
            return r;
        }

        static SvcResult Send(Peer p, string myId, string method, string pathAndQuery, byte[] body, long ms, int timeoutMs, out long theirMs, out long rtt)
        {
            theirMs = 0; rtt = 0;
            var r = new SvcResult();
            try
            {
                var req = new HttpRequestMessage(new HttpMethod(method), p.ServiceUrl.TrimEnd('/') + pathAndQuery);
                req.Headers.TryAddWithoutValidation(HPeer, myId);
                req.Headers.TryAddWithoutValidation(HTime, ms.ToString(CultureInfo.InvariantCulture));
                req.Headers.TryAddWithoutValidation(HSig, Sign(p.Secret, method, pathAndQuery, ms, body));
                if (body.Length > 0 || method != "GET") { req.Content = new ByteArrayContent(body); req.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json"); }
                long t0 = Crypto.NowMs();
                using (var cts = new System.Threading.CancellationTokenSource(timeoutMs))
                using (var resp = (timeoutMs > 30000 ? LongClient : Client).Send(req, cts.Token))
                {
                    r.Status = (int)resp.StatusCode;
                    using (var s = resp.Content.ReadAsStream()) { var m = new MemoryStream(); s.CopyTo(m); r.Body = m.ToArray(); }
                    rtt = Crypto.NowMs() - t0;
                    r.Text = Encoding.UTF8.GetString(r.Body);
                    IEnumerable<string> tv;
                    if (resp.Headers.TryGetValues(HTime, out tv)) foreach (var v in tv) long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out theirMs);
                }
            }
            catch (Exception e) { r.Error = e is OperationCanceledException ? "timed out" : (e.InnerException ?? e).Message; }
            return r;
        }

        // A signed GET whose answer is read as it arrives (server-sent events, video). Returns the open response
        // stream, or null with status/error; dispose the returned stream to close the connection. No retry on a
        // clock refusal: call Call() once first if the peer's clock offset isn't known yet.
        public static Stream OpenStream(Peer p, string myId, string pathAndQuery, int connectTimeoutMs, out int status, out string error)
        {
            status = 0; error = null;
            try
            {
                long ms = Crypto.NowMs() + p.ClockOffsetMs;
                var req = new HttpRequestMessage(HttpMethod.Get, p.ServiceUrl.TrimEnd('/') + pathAndQuery);
                req.Headers.TryAddWithoutValidation(HPeer, myId);
                req.Headers.TryAddWithoutValidation(HTime, ms.ToString(CultureInfo.InvariantCulture));
                req.Headers.TryAddWithoutValidation(HSig, Sign(p.Secret, "GET", pathAndQuery, ms, new byte[0]));
                req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
                var cts = new System.Threading.CancellationTokenSource(connectTimeoutMs);
                var resp = StreamClient.Send(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                status = (int)resp.StatusCode;
                if (!resp.IsSuccessStatusCode) { error = "HTTP " + status; resp.Dispose(); return null; }
                p.LastSeenUtc = DateTime.UtcNow;
                return resp.Content.ReadAsStream();
            }
            catch (Exception e) { error = e is OperationCanceledException ? "timed out" : (e.InnerException ?? e).Message; return null; }
        }
        static readonly HttpClient StreamClient = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

        public static Dictionary<string, object> JsonOf(SvcResult r)
        {
            try { return r.Text.Length > 0 && r.Text[0] == '{' ? Json.Deserialize<Dictionary<string, object>>(r.Text) : null; } catch { return null; }
        }

        // ---- accepting a call. Returns the peer, or null with an error for the 401 reply.
        static readonly Dictionary<string, long> Seen = new Dictionary<string, long>();

        public static Peer Verify(WebReq req, byte[] body, Func<string, Peer> findPeer, out string error)
        {
            error = null;
            string id = req.Header(HPeer), ts = req.Header(HTime), sig = req.Header(HSig);
            if (id == null || ts == null || sig == null) { error = "not a signed service call"; return null; }
            Peer p = findPeer(id);
            if (p == null) { error = "unknown peer: pair again"; return null; }
            long ms;
            if (!long.TryParse(ts, NumberStyles.Integer, CultureInfo.InvariantCulture, out ms)) { error = "bad time"; return null; }
            long now = Crypto.NowMs();
            if (Math.Abs(now - ms) > WindowMs) { error = "clock: the request time is " + (ms - now) / 1000 + " s from this computer's clock"; return null; }
            if (!Crypto.FixedEquals(Sign(p.Secret, req.HttpMethod, req.PathAndQuery, ms, body), sig)) { error = "bad signature: pair again"; return null; }
            lock (Seen)
            {
                if (Seen.ContainsKey(sig)) { error = "replayed request"; return null; }
                Seen[sig] = now;
                if (Seen.Count > 5000)
                {
                    var old = new List<string>();
                    foreach (var kv in Seen) if (now - kv.Value > 2 * WindowMs) old.Add(kv.Key);
                    foreach (var k in old) Seen.Remove(k);
                }
            }
            p.LastSeenUtc = DateTime.UtcNow;
            return p;
        }

        // Every reply to a service call carries this computer's time, so callers can measure the offset.
        public static void StampTime(WebResp resp) { resp.SetHeader(HTime, Crypto.NowMs().ToString(CultureInfo.InvariantCulture)); }
    }

    // Sign-on tokens: base64url(JSON).signature, signed with the pairing secret of the add-on they are meant for.
    public static class SignOn
    {
        static readonly JsonCompat Json = new JsonCompat();

        public static string Issue(Peer to, string user, string role, IEnumerable<string> perms, int ttlSec)
        {
            var d = new Dictionary<string, object> {
                { "u", user ?? "" }, { "r", role }, { "p", new List<string>(perms ?? new string[0]) },
                { "exp", Crypto.NowMs() + to.ClockOffsetMs + ttlSec * 1000L }, { "n", Crypto.NewToken(6) } };
            string body = Crypto.B64Url(Encoding.UTF8.GetBytes(Json.Serialize(d)));
            return body + "." + Crypto.Hmac(to.Secret, "signon." + body);
        }

        // Returns the claims (u, r, p), or null.
        public static Dictionary<string, object> Check(Peer from, string token)
        {
            if (from == null || string.IsNullOrEmpty(token)) return null;
            int dot = token.IndexOf('.');
            if (dot <= 0) return null;
            string body = token.Substring(0, dot);
            if (!Crypto.FixedEquals(Crypto.Hmac(from.Secret, "signon." + body), token.Substring(dot + 1))) return null;
            try
            {
                var d = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Crypto.B64UrlDecode(body)));
                object exp;
                if (!d.TryGetValue("exp", out exp) || Convert.ToInt64(exp, CultureInfo.InvariantCulture) < Crypto.NowMs() - 5000) return null;
                return d;
            }
            catch { return null; }
        }
    }

    // Pairing: ECDH key agreement, salted with the one-time code, with proofs both ways.
    //   caller -> POST /api/pair        { id, kind, name, url, pub }
    //   callee <- { id, kind, name, pub, proof }       proof = HMAC(secret, "callee" + transcript)
    //   caller -> POST /api/pair/confirm { id, proof }  proof = HMAC(secret, "caller" + transcript)
    public class Pairing
    {
        readonly ECDiffieHellman ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        public string PublicKey { get { return Crypto.B64Url(ecdh.ExportSubjectPublicKeyInfo()); } }

        public byte[] Derive(string otherPub, string code, string callerId, string calleeId)
        {
            using (var other = ECDiffieHellman.Create())
            {
                other.ImportSubjectPublicKeyInfo(Crypto.B64UrlDecode(otherPub), out _);
                byte[] raw = ecdh.DeriveRawSecretAgreement(other.PublicKey);
                return HKDF.DeriveKey(HashAlgorithmName.SHA256, raw, 32, Encoding.UTF8.GetBytes(NormalizeCode(code)),
                                      Encoding.UTF8.GetBytes("camwall pairing v1|" + callerId + "|" + calleeId));
            }
        }

        public static string Proof(byte[] secret, string side, string callerPub, string calleePub)
        {
            return Crypto.Hmac(secret, side + "|" + callerPub + "|" + calleePub);
        }

        // 8 characters from an alphabet without look-alikes, shown as XXXX-XXXX.
        public static string NewCode()
        {
            const string A = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
            var b = RandomNumberGenerator.GetBytes(8);
            var s = new StringBuilder();
            for (int i = 0; i < 8; i++) { if (i == 4) s.Append('-'); s.Append(A[b[i] % A.Length]); }
            return s.ToString();
        }

        public static string NormalizeCode(string c) { return (c ?? "").ToUpperInvariant().Replace("-", "").Replace(" ", ""); }
    }
}
