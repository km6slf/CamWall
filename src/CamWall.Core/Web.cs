// CamWall - a small request/response wrapper over ASP.NET Core's Kestrel web server, shaped like the
// HttpListener API the rest of the server was written against (CamWall 1.x ran on Windows' http.sys).
using System;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace CamWall
{
    public class WebContext
    {
        public readonly HttpContext Http;
        public readonly WebReq Request;
        public readonly WebResp Response;

        public WebContext(HttpContext http)
        {
            Http = http;
            Request = new WebReq(http);
            Response = new WebResp(http);
        }

        // true once the browser has gone away (long feeds check this between frames)
        public bool Aborted { get { return Http.RequestAborted.IsCancellationRequested; } }
    }

    public class WebReq
    {
        readonly HttpContext h;
        NameValueCollection query;
        public WebReq(HttpContext http) { h = http; }

        public string Path { get { return h.Request.Path.HasValue ? h.Request.Path.Value : "/"; } }
        public string PathAndQuery { get { return Path + h.Request.QueryString.Value; } }
        public string HttpMethod { get { return h.Request.Method; } }
        public string ContentType { get { return h.Request.ContentType; } }
        public Stream InputStream { get { return h.Request.Body; } }
        public IPAddress RemoteAddress { get { return h.Connection.RemoteIpAddress ?? IPAddress.None; } }
        public string Header(string name) { Microsoft.Extensions.Primitives.StringValues v; return h.Request.Headers.TryGetValue(name, out v) ? v.ToString() : null; }
        public string Host { get { return h.Request.Host.Value; } }
        public bool IsLoopback { get { return IPAddress.IsLoopback(RemoteAddress); } }
        public string Cookie(string name) { string v; return h.Request.Cookies.TryGetValue(name, out v) ? v : null; }

        public NameValueCollection QueryString
        {
            get
            {
                if (query == null)
                {
                    query = new NameValueCollection();
                    foreach (var kv in h.Request.Query) query[kv.Key] = kv.Value.ToString();
                }
                return query;
            }
        }
    }

    public class WebResp
    {
        readonly HttpContext h;
        public WebResp(HttpContext http) { h = http; }

        public int StatusCode { get { return h.Response.StatusCode; } set { h.Response.StatusCode = value; } }
        public string ContentType { get { return h.Response.ContentType; } set { h.Response.ContentType = value; } }
        public long ContentLength { set { h.Response.ContentLength = value; } }
        public Stream OutputStream { get { return h.Response.Body; } }
        public void SetHeader(string name, string value) { h.Response.Headers[name] = value; }
        public void AppendHeader(string name, string value) { h.Response.Headers.Append(name, value); }
        public void Redirect(string location) { h.Response.StatusCode = 302; h.Response.Headers["Location"] = location; }
        public void Flush() { h.Response.Body.Flush(); }
        public void Abort() { try { h.Abort(); } catch { } }
    }
}
