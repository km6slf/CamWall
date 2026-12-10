// CamWall - multi-channel devices (NVRs, hubs such as the Reolink Home Hub): one ONVIF device with several video
// sources, each a physical camera with its own main and sub stream. Each channel becomes its own camera; they share
// the device's address, login and clock.
using System;
using System.Collections.Generic;

namespace CamWall
{
    public static partial class Server
    {
        // The video sources of a stream list, in the device's order.
        static List<string> SourcesOf(List<StreamInfo> streams)
        {
            var l = new List<string>();
            foreach (var s in streams) if (s.Source != null && !l.Contains(s.Source)) l.Add(s.Source);
            return l;
        }

        // Inspect of a multi-channel device: the PTZ profile of each channel, and the camera's own (its first channel).
        static void PtzPerChannel(Camera c, Dictionary<string, string> firstBySource, Dictionary<string, string> ptzBySource, Action<string> log)
        {
            c.ChannelPtz = new Dictionary<string, string>();
            foreach (var kv in firstBySource)
            {
                string t;
                if (ptzBySource.TryGetValue(kv.Key, out t)) c.ChannelPtz[kv.Key] = t;
                else if (ptzBySource.Count == 0) c.ChannelPtz[kv.Key] = kv.Value;   // no profile names PTZ: its first profile, as for one camera
            }
            var sources = SourcesOf(c.Streams);
            c.PtzToken = sources.Count > 0 ? ChannelPtzToken(c, sources[0]) : c.PtzToken;
            if (sources.Count > 1) Note(log, "This device has " + sources.Count + " channels (separate cameras); each can be added as its own camera.");
        }

        // An empty slot of a hub or NVR (no camera on that channel). Such channels are left out.
        static void DropEmptyChannels(Camera c, Action<string> log, HashSet<string> keep = null)
        {
            foreach (var kv in EmptyChannels(c.Streams))
            {
                if (keep != null && keep.Contains(kv.Key)) continue;   // the hub says a camera is there (asleep, perhaps)
                c.Streams.RemoveAll(s => s.Source == kv.Key);
                Note(log, "Video source '" + kv.Key + "' has no camera (" + kv.Value + "); left out.");
            }
        }

        // The empty slots among a device's video sources, with the reason for each. A slot is empty when
        //  - its profiles have no video size and no working snapshot (the Reolink hub may list them as JPEG without a
        //    resolution), or
        //  - on a device with several video sources, its profiles are all JPEG (no H.264, H.265 or other video
        //    encoder) while another channel has real video: the Reolink Home Hub lists an empty slot as JPEG 896x512 and
        //    answers its snapshot with a placeholder picture.
        // A single camera, or a device whose channels are all JPEG, is never cut down: everything is kept rather than
        // nothing.
        static List<KeyValuePair<string, string>> EmptyChannels(List<StreamInfo> streams)
        {
            var sources = SourcesOf(streams);
            var empty = new List<KeyValuePair<string, string>>();
            if (sources.Count < 2) return empty;
            bool anyVideo = false;
            foreach (var s in streams) if (s.Source != null && IsVideoCodec(s.Encoding)) anyVideo = true;
            foreach (var src in sources)
            {
                bool picture = false, video = false;
                foreach (var s in streams)
                {
                    if (s.Source != src) continue;
                    if ((s.Width > 0 && s.Height > 0 && s.Encoding != null) || s.Snapshot != null || s.Mjpeg != null) picture = true;
                    if (IsVideoCodec(s.Encoding)) video = true;
                }
                if (!picture) empty.Add(new KeyValuePair<string, string>(src, "no video size and no working snapshot"));
                else if (anyVideo && !video)
                    empty.Add(new KeyValuePair<string, string>(src, "its streams are JPEG pictures only, with no H.264 or H.265 video, while the " +
                                                                    "device's other channels have video: an empty slot, its snapshot is a placeholder"));
            }
            if (empty.Count == sources.Count) empty.Clear();   // keep everything rather than nothing
            return empty;
        }

        // A video encoder (H.264, H.265, MPEG4, AV1...), not still JPEG pictures.
        static bool IsVideoCodec(string encoding) { return !string.IsNullOrEmpty(encoding) && encoding != "JPEG"; }

        static string HubName(Camera dev, string source) { var h = HubInfo(dev, source); return h == null ? null : h.Name; }

        static string ChannelPtzToken(Camera dev, string source)
        {
            string t;
            return dev.ChannelPtz != null && source != null && dev.ChannelPtz.TryGetValue(source, out t) ? t : null;
        }

        static int ChannelIndex(List<string> sources, string source) { return ChannelNumber(sources, source); }

        // One channel of an inspected device as a camera: the device's addresses and login, that channel's streams.
        static Camera ChannelCamera(Camera dev, string source, string name)
        {
            var sources = SourcesOf(dev.Streams);
            var c = new Camera {
                Name = name, Ip = dev.Ip, User = dev.User, Pass = dev.Pass, Source = dev.Source, Origin = "manual",
                DeviceUrl = dev.DeviceUrl, MediaUrl = dev.MediaUrl, PtzUrl = dev.PtzUrl, PtzToken = ChannelPtzToken(dev, source),
                Channel = source, ChannelName = HubName(dev, source) ?? "Channel " + ChannelIndex(sources, source), Speed = dev.Speed, FirstSeen = DateTime.UtcNow };
            foreach (var s in dev.Streams) if (s.Source == source) c.Streams.Add(StreamInfo.FromDict(s.ToDict()));
            AssignRoles(c.Streams);
            ChooseDefaultStreams(c);
            return c;
        }

        // Inspect result: the channels of a multi-channel device (null for a single camera).
        static List<object> ChannelList(Camera dev, string host, string ip)
        {
            var sources = SourcesOf(dev.Streams);
            if (sources.Count < 2) return null;
            var l = new List<object>();
            foreach (var src in sources)
            {
                StreamInfo big = null; int n = 0;
                foreach (var s in dev.Streams) if (s.Source == src) { n++; if (big == null || s.Pixels > big.Pixels) big = s; }
                var known = ChannelCameraAt(host, src) ?? ChannelCameraAt(ip, src);
                var hub = HubInfo(dev, src);
                string chName = "Channel " + ChannelIndex(sources, src) + (hub != null && hub.Name != null ? ": " + hub.Name : "");
                l.Add(new Dictionary<string, object> {
                    { "source", src }, { "index", ChannelIndex(sources, src) }, { "name", chName }, { "hubName", hub == null ? null : hub.Name },
                    { "note", hub != null && hub.Asleep ? "asleep (battery camera): video starts when it wakes" : null },
                    { "width", big.Width }, { "height", big.Height }, { "encoding", big.Encoding }, { "streams", n },
                    { "ptz", dev.PtzUrl != null && ChannelPtzToken(dev, src) != null }, { "knownAs", known == null ? null : known.Name } });
            }
            return l;
        }

        // An inspected device's streams with their roles within their own channel, for the inspect result.
        static List<object> ChannelStreams(Camera dev)
        {
            var l = new List<object>();
            foreach (var src in SourcesOf(dev.Streams))
            {
                var mine = new List<StreamInfo>();
                foreach (var s in dev.Streams) if (s.Source == src) mine.Add(StreamInfo.FromDict(s.ToDict()));
                AssignRoles(mine);
                foreach (var s in mine) l.Add(s.ToDict());
            }
            return l;
        }

        // The camera for this channel of the device at host, if one is on the wall.
        static Camera ChannelCameraAt(string host, string source)
        {
            if (host == null) return null;
            lock (CamsLock)
                foreach (var c in Cams.Values)
                    if (string.Equals(c.Ip, host, StringComparison.OrdinalIgnoreCase) && c.Channel == source) return c;
            return null;
        }

        // A camera at host that holds the whole device (no channel chosen).
        static Camera WholeDeviceAt(string host)
        {
            if (host == null) return null;
            lock (CamsLock)
                foreach (var c in Cams.Values)
                    if (string.Equals(c.Ip, host, StringComparison.OrdinalIgnoreCase) && c.Channel == null) return c;
            return null;
        }

        // Add from inspect, multi-channel device: body channels = [{source, name}].
        static string AddChannels(Dictionary<string, object> b, Job j)
        {
            var dev = j.Cam;
            var sources = SourcesOf(dev.Streams);
            var picked = Items(b, "channels");
            if (picked.Count == 0) return "This device has " + sources.Count + " channels: pick the ones to add.";
            var whole = WholeDeviceAt(dev.Ip) ?? WholeDeviceAt(j.ResolvedIp);
            if (whole != null) return "This device is already on the wall as '" + whole.Name + "' (all channels in one camera). Use \"Split into channels\" on its Edit page.";
            string speed = S(b, "speed", j.SuggestedSpeed ?? "fast");
            if (!IsSpeed(speed)) return "Unknown speed setting.";
            var add = new List<Camera>();
            foreach (var p in picked)
            {
                string src = S(p, "source", ""), name = S(p, "name", "").Trim();
                if (!sources.Contains(src)) return "Unknown channel; inspect the device again.";
                string bad = CheckName(name);
                if (bad != null) return bad;
                var dup = ChannelCameraAt(dev.Ip, src) ?? ChannelCameraAt(j.ResolvedIp, src);
                if (dup != null) return "Channel " + ChannelIndex(sources, src) + " is already on the wall as '" + dup.Name + "'.";
                var c = ChannelCamera(dev, src, name);
                if (speed != c.Speed) { c.Speed = speed; ChooseDefaultStreams(c); }
                c.Ptz = c.PtzAvailable && B(b, "ptz", true);
                add.Add(c);
            }
            foreach (var c in add)
            {
                c.Id = UniqueId(c.Name);
                AddCamera(c);
                Log("camera '" + c.Name + "' (" + c.Ip + ", " + c.ChannelName + ") added from Settings, " + c.Speed + ", " + (c.Ptz ? "PTZ" : "fixed"));
            }
            SaveState();
            return null;
        }

        // "Split into channels": the camera keeps one channel (body keep = source token), the others in body add become
        // new cameras with its login and settings (recording off: turn it on per camera).
        static string SplitCamera(Dictionary<string, object> b, out object data)
        {
            data = null;
            var c = FindRaw(S(b, "id", ""));
            var j = GetJob(S(b, "job", ""));
            if (c == null) return "No such camera.";
            if (j == null || j.Kind != "inspect" || !j.Done || j.Cam == null) return "The check of the device didn't succeed; nothing changed.";
            var dev = j.Cam;
            var sources = SourcesOf(dev.Streams);
            if (sources.Count < 2)
            {
                // one video source: nothing to split, the re-check alone sets the roles right
                string err = UpdateStreamsFromInspect(b);
                if (err == null) data = new Dictionary<string, object> { { "channels", sources.Count }, { "added", new List<object>() } };
                return err;
            }
            string keep = S(b, "keep", sources[0]);
            if (!sources.Contains(keep)) return "Unknown channel; check the device again.";
            var kept = ChannelCamera(dev, keep, c.Name);
            lock (c.Lock)
            {
                c.Streams = kept.Streams;
                c.Channel = keep; c.ChannelName = kept.ChannelName;
                c.DeviceUrl = dev.DeviceUrl; c.MediaUrl = dev.MediaUrl; c.PtzUrl = dev.PtzUrl; c.PtzToken = kept.PtzToken;
                ChooseDefaultStreams(c);
                if (!c.PtzAvailable) c.Ptz = false;
                c.Failures = Math.Min(c.Failures, 1);
            }
            c.Wake.Set();
            var added = new List<object>();
            var addedNames = new List<string>();
            foreach (var src in L(b, "add", new string[0]))
            {
                if (src == keep || !sources.Contains(src) || ChannelCameraAt(c.Ip, src) != null) continue;
                var n = ChannelCamera(dev, src, Trunc(c.Name, 55) + " ch" + ChannelIndex(sources, src));
                lock (c.Lock)
                {
                    n.Speed = c.Speed; n.ClockSync = c.ClockSync; n.VideoCodec = c.VideoCodec; n.Overlays = c.Overlays; n.MainLimit = c.MainLimit;
                    n.RecordStream = c.RecordStream; n.RecordMainWhen = c.RecordMainWhen;
                }
                ChooseDefaultStreams(n);
                n.Ptz = n.PtzAvailable;
                n.Id = UniqueId(n.Name);
                AddCamera(n);
                added.Add(n.Name); addedNames.Add(n.Name);
            }
            SaveState();
            Log("camera '" + c.Name + "' split into channels: keeps " + c.ChannelName + (added.Count > 0 ? ", added " + string.Join(", ", addedNames) : ""));
            data = new Dictionary<string, object> { { "channels", sources.Count }, { "kept", c.ChannelName }, { "added", added } };
            return null;
        }

        static string Trunc(string s, int n) { return s.Length <= n ? s : s.Substring(0, n); }

        // The Edit page's warning for a camera that holds several channels of one device (null when fine).
        static string ChannelWarning(Camera c)
        {
            lock (c.Lock)
            {
                if (c.Channel != null) return null;
                int n = SourcesOf(c.Streams).Count;
                if (n > 1)
                    return "This camera holds " + n + " cameras (channels) of one device, an NVR or hub. CamWall uses its first channel's " +
                           "streams as Main and Sub; split it so each channel is its own camera with its own streams, recording and PTZ.";
                // saved before CamWall knew channels: a "Sub" above 1280x720 while a smaller stream exists, among many streams
                // or next to streams of the same size, is another channel's main stream
                if (c.DeviceUrl == null) return null;
                StreamInfo sub = null;
                foreach (var s in c.Streams) if (s.Role == "Sub") { sub = s; break; }
                if (sub == null || sub.Pixels <= 1280L * 720) return null;
                bool smaller = false; int same = 0;
                foreach (var s in c.Streams) { if (s.Pixels > 0 && s.Pixels < sub.Pixels) smaller = true; if (s.Pixels == sub.Pixels) same++; }
                if (!smaller || (c.Streams.Count < 4 && same < 2)) return null;
                return "Its \"Sub\" stream is " + sub.Width + "×" + sub.Height + " while a smaller stream exists: this looks like a device with several " +
                       "channels (an NVR or hub) added as one camera, so the NVR would record a main stream as \"Sub\". Split it into channels.";
            }
        }

        // ------------------------------------------------------------ the clock of a multi-channel device
        // Channels share one clock: it is read and set once per device (by its ONVIF address, host:port, the same grouping
        // as the main-stream limit), and the reading is shared.
        static string DeviceKey(Camera c) { return c.DeviceUrl == null ? null : MainDeviceKey(c); }

        static List<Camera> ClockSiblings(Camera c)
        {
            var l = new List<Camera>();
            string k = DeviceKey(c);
            if (k == null) return l;
            lock (CamsLock) foreach (var x in Cams.Values) if (x != c && !x.Removed && DeviceKey(x) == k) l.Add(x);
            return l;
        }

        static bool ClockSiblingBusy(Camera c)
        {
            foreach (var x in ClockSiblings(c)) if (x.ClockBusy) return true;
            return false;
        }

        // Keep the device's clock right if any of its channels asks for it.
        static bool DeviceClockSync(Camera c)
        {
            if (c.ClockSync) return true;
            foreach (var x in ClockSiblings(c)) if (x.ClockSync) return true;
            return false;
        }

        // One camera per device, for "check all" / "sync all".
        static List<Camera> OnePerDevice(List<Camera> cams)
        {
            var seen = new HashSet<string>();
            var l = new List<Camera>();
            foreach (var c in cams) { string k = DeviceKey(c); if (k == null || seen.Add(k)) l.Add(c); }
            return l;
        }

        // After c's clock was read (and maybe set): the other channels of its device take the same reading.
        static void ShareClock(Camera c)
        {
            var sib = ClockSiblings(c);
            if (sib.Count == 0) return;
            bool known; long off; string method, tz, mode, note; DateTime synced; bool waiting;
            lock (c.Lock)
            {
                known = c.ClockKnown; off = c.ClockOffsetMs; method = c.ClockMethod; tz = c.ClockTz; mode = c.ClockMode; note = c.ClockNote;
                synced = c.ClockSyncedUtc; waiting = c.ClockWaitingForHost;
            }
            foreach (var x in sib)
            {
                lock (x.Lock)
                {
                    x.ClockKnown = known; x.ClockOffsetMs = off; x.ClockMethod = method; x.ClockTz = tz; x.ClockMode = mode;
                    x.ClockNote = note; x.ClockSyncedUtc = synced; x.ClockWaitingForHost = waiting; x.ClockReadOn = c.Name;
                }
                x.ClockCheckedUtc = c.ClockCheckedUtc;
                x.ClockDue = false;
            }
        }
    }
}
