// CamWall - JSON in the loose style the server uses: objects become Dictionary<string, object>, arrays become
// List<object>, numbers int/long/double, true/false bool. (Same shapes as .NET Framework's JavaScriptSerializer.)
using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CamWall
{
    public class JsonCompat
    {
        static readonly JsonSerializerOptions Opts = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public string Serialize(object o) { return JsonSerializer.Serialize(o, o == null ? typeof(object) : o.GetType(), Opts); }

        public T Deserialize<T>(string text) where T : class
        {
            using (var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }))
            {
                object v = Convert(doc.RootElement);
                if (typeof(T) == typeof(List<Dictionary<string, object>>))
                {
                    var l = new List<Dictionary<string, object>>();
                    var src = v as List<object>;
                    if (src == null) throw new FormatException("expected a JSON array");
                    foreach (var x in src) { var d = x as Dictionary<string, object>; if (d != null) l.Add(d); }
                    return l as T;
                }
                var r = v as T;
                if (r == null) throw new FormatException("unexpected JSON shape");
                return r;
            }
        }

        static object Convert(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var d = new Dictionary<string, object>();
                    foreach (var p in e.EnumerateObject()) d[p.Name] = Convert(p.Value);
                    return d;
                case JsonValueKind.Array:
                    var l = new List<object>();
                    foreach (var x in e.EnumerateArray()) l.Add(Convert(x));
                    return l;
                case JsonValueKind.String: return e.GetString();
                case JsonValueKind.Number:
                    int i; long n;
                    if (e.TryGetInt32(out i)) return i;
                    if (e.TryGetInt64(out n)) return n;
                    return e.GetDouble();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                default: return null;
            }
        }
    }
}
