// CamWall - which slots of a Reolink hub or NVR hold a camera, from the device's own API (2.2.4).
//
// Over ONVIF a Reolink Home Hub describes a slot differently from one inspect to the next: an empty slot as JPEG with a
// placeholder snapshot or with no size, and a battery camera that is asleep as H.264 with a failed snapshot, as JPEG,
// or not at all. Its own API (cgi-bin/api.cgi, GetChannelstatus) says for each channel whether a camera is connected
// (online, uid), whether it is asleep (sleep), and its name. Inspect asks it after ONVIF:
//  - no camera (online 0, no uid): the slot is left out, whatever ONVIF said;
//  - a camera (online, or a uid): the channel is kept, even when ONVIF made it look empty, with the hub's name; an
//    asleep battery camera is marked so ("video starts when it wakes"). When ONVIF didn't list it at all, its streams
//    are made from another channel's (Reolink's Preview_NN_main/sub addresses), so it can still be added.
// Channels are numbered by their video source (source 002 is "Channel 3" in every inspect), not by their place in the
// list, so names don't shift when the hub leaves a channel out. Devices without this API are unchanged.
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace CamWall
{
    public class HubChannelInfo
    {
        public int Channel;          // 0-based, as the hub numbers them
        public string Name, Uid, Type;
        public bool Online, Asleep;
        public bool HasCamera { get { return Online || !string.IsNullOrEmpty(Uid); } }
    }

    public partial class Camera
    {
        public Dictionary<string, HubChannelInfo> HubChannels;   // runtime (inspect): the hub's own word on each video source
    }

    public static partial class Server
    {
        // The trailing number of a video source token ("002", "VideoSource_002" -> 2), or -1.
        static int SourceNumber(string source)
        {
            var m = source == null ? null : Regex.Match(source, @"(\d+)$");
            int n;
            return m != null && m.Success && int.TryParse(m.Groups[1].Value, out n) ? n : -1;
        }

        // The channel number shown for a source: from the source's own number when every source has a distinct one
        // (1-based: source 000 is Channel 1), otherwise its place in the list.
        static int ChannelNumber(List<string> sources, string source)
        {
            var seen = new HashSet<int>();
            int min = int.MaxValue;
            foreach (var s in sources)
            {
                int n = SourceNumber(s);
                if (n < 0 || !seen.Add(n)) return sources.IndexOf(source) + 1;
                min = Math.Min(min, n);
            }
            int k = SourceNumber(source);
            if (k < 0) return sources.IndexOf(source) + 1;
            return min == 0 ? k + 1 : k;
        }

        // The hub's channel list from its own API, or null (not a Reolink device, no API, or the login doesn't work).
        // Logs in for a token (so the password is never in an address), asks GetChannelstatus, and logs out again.
        static Dictionary<int, HubChannelInfo> ReolinkChannels(Camera c, Action<string> log)
        {
            foreach (string scheme in new[] { "http", "https" })
            {
                string api = scheme + "://" + c.Ip + "/cgi-bin/api.cgi";
                var login = Http("POST", api + "?cmd=Login", null, 10000, Encoding.UTF8.GetBytes(Json.Serialize(new List<object> {
                    new Dictionary<string, object> { { "cmd", "Login" }, { "param", new Dictionary<string, object> {
                        { "User", new Dictionary<string, object> { { "Version", "0" }, { "userName", c.User ?? "" }, { "password", c.Pass ?? "" } } } } } } })),
                    "application/json");
                if (login.Status != 200) continue;
                string token = Rx(login.Text, @"""name""\s*:\s*""([^""]+)""");
                if (token == null) { Note(log, "The hub's own API didn't accept the login (" + ReolinkWhy(login.Text) + "); using ONVIF's channel list only."); return null; }
                try
                {
                    var st = Http("POST", api + "?cmd=GetChannelstatus&token=" + Uri.EscapeDataString(token), null, 10000,
                                  Encoding.UTF8.GetBytes("[{\"cmd\":\"GetChannelstatus\",\"action\":0,\"param\":{}}]"), "application/json");
                    var list = st.Status == 200 ? ParseChannelStatus(st.Text) : null;
                    if (list == null) Note(log, "The hub's own API didn't list its channels (" + (st.Status == 200 ? ReolinkWhy(st.Text) : st.Error ?? "HTTP " + st.Status) + ").");
                    return list;
                }
                finally
                {
                    Http("POST", api + "?cmd=Logout&token=" + Uri.EscapeDataString(token), null, 5000, Encoding.UTF8.GetBytes("[{\"cmd\":\"Logout\",\"action\":0,\"param\":{}}]"), "application/json");
                }
            }
            return null;
        }

        static string ReolinkWhy(string text) { return Rx(text ?? "", @"""detail""\s*:\s*""([^""]+)""") ?? "no reason given"; }

        // GetChannelstatus's reply: [{ cmd, code: 0, value: { count, status: [{ channel, name, online, sleep, uid, typeInfo }] } }]
        public static Dictionary<int, HubChannelInfo> ParseChannelStatus(string text)
        {
            try
            {
                var arr = Json.Deserialize<List<Dictionary<string, object>>>(text);
                foreach (var r in arr)
                {
                    var v = r.ContainsKey("value") ? r["value"] as Dictionary<string, object> : null;
                    var st = v != null && v.ContainsKey("status") ? v["status"] as List<object> : null;
                    if (st == null) continue;
                    var map = new Dictionary<int, HubChannelInfo>();
                    foreach (var o in st)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d == null || !d.ContainsKey("channel")) continue;
                        var h = new HubChannelInfo {
                            Channel = Convert.ToInt32(d["channel"]),
                            Name = d.ContainsKey("name") ? d["name"] as string : null,
                            Uid = d.ContainsKey("uid") ? d["uid"] as string : null,
                            Type = d.ContainsKey("typeInfo") ? d["typeInfo"] as string : null,
                            Online = d.ContainsKey("online") && Convert.ToInt32(d["online"]) != 0,
                            Asleep = d.ContainsKey("sleep") && Convert.ToInt32(d["sleep"]) != 0 };
                        if (string.IsNullOrWhiteSpace(h.Name)) h.Name = null;
                        map[h.Channel] = h;
                    }
                    return map.Count > 0 ? map : null;
                }
            }
            catch (Exception) { }
            return null;
        }

        // Inspect of a multi-channel device: the hub's word on each channel, applied to the ONVIF stream list. Returns
        // the sources the hub says hold a camera (never left out as empty). Logs what it changed.
        static HashSet<string> ApplyHubChannels(Camera c, Dictionary<int, HubChannelInfo> hub, Action<string> log)
        {
            var keep = new HashSet<string>();
            if (hub == null) return keep;
            c.HubChannels = new Dictionary<string, HubChannelInfo>();
            var sources = SourcesOf(c.Streams);
            var have = new HashSet<int>();
            foreach (var src in sources)
            {
                int n = SourceNumber(src);
                HubChannelInfo h;
                if (n < 0 || !hub.TryGetValue(n, out h)) continue;
                have.Add(n);
                if (!h.HasCamera)
                {
                    c.Streams.RemoveAll(s => s.Source == src);
                    Note(log, "Video source '" + src + "': the hub says no camera is connected to channel " + (n + 1) + "; left out.");
                    continue;
                }
                c.HubChannels[src] = h;
                keep.Add(src);
                if (h.Asleep) Note(log, "Video source '" + src + "' is " + (h.Name != null ? "'" + h.Name + "', " : "") + "a battery camera that is asleep: its video starts when it wakes.");
            }
            // cameras the hub knows that ONVIF didn't list this time (a sleeping battery camera): streams made from a
            // listed channel's, when its addresses carry Reolink's channel number
            foreach (var h in hub.Values)
            {
                if (!h.HasCamera || have.Contains(h.Channel)) continue;
                string what = (h.Name != null ? "'" + h.Name + "'" : "a camera") + " on channel " + (h.Channel + 1) + (h.Asleep ? " (asleep)" : "");
                string src = AddHubChannelStreams(c, h.Channel);
                if (src == null) { Note(log, "The hub lists " + what + ", but didn't describe its streams this time; inspect again once it is awake."); continue; }
                c.HubChannels[src] = h;
                keep.Add(src);
                Note(log, "The hub lists " + what + ", which ONVIF didn't report this time; added with the hub's usual stream addresses.");
            }
            return keep;
        }

        // Copies of another channel's streams for hub channel ch (0-based), with Reolink's Preview_NN_main/sub address
        // changed to that channel. Returns the new video source token, or null when no listed stream has such an address.
        static string AddHubChannelStreams(Camera c, int ch)
        {
            foreach (var src in SourcesOf(c.Streams))
            {
                int n = SourceNumber(src);
                if (n < 0) continue;
                var mine = c.Streams.FindAll(s => s.Source == src);
                string tag = (n + 1).ToString("00");
                if (!mine.TrueForAll(s => s.Rtsp != null && Regex.IsMatch(s.Rtsp, "(?i)Preview_" + tag + "_(main|sub|ext)"))) continue;
                var m = Regex.Match(src, @"(\d+)$");
                string newSrc = src.Substring(0, m.Index) + ch.ToString(new string('0', m.Length));
                foreach (var s in mine)
                {
                    var x = StreamInfo.FromDict(s.ToDict());
                    x.Source = newSrc;
                    x.Key = "hub" + ch + "_" + s.Key;
                    x.Rtsp = Regex.Replace(s.Rtsp, "(?i)(Preview_)" + tag + "(_(main|sub|ext))", "${1}" + (ch + 1).ToString("00") + "$2");
                    x.Width = 0; x.Height = 0; x.Snapshot = null; x.SnapKB = 0; x.Mjpeg = null;
                    c.Streams.Add(x);
                }
                return newSrc;
            }
            return null;
        }

        // The hub's name for a channel's camera, if it gave one.
        static HubChannelInfo HubInfo(Camera dev, string source)
        {
            HubChannelInfo h;
            return dev.HubChannels != null && source != null && dev.HubChannels.TryGetValue(source, out h) ? h : null;
        }
    }
}
