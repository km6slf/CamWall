// CamWall - Settings page API: users, camera logins, mesh options, adding/editing/removing cameras.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace CamWall
{
    public static partial class Server
    {
        static void HandleAdmin(WebContext ctx, string sub, UserAcct me)
        {
            if (sub == "settings") { SendJson(ctx, 200, AdminSettings()); return; }
            if (sub == "aredn") { SendJson(ctx, 200, ArednInfo()); return; }   // slow-ish (asks the node): separate call
            if (sub == "network-status") { var st = NetworkStatus(); st["ok"] = true; SendJson(ctx, 200, st); return; }   // slow-ish (asks Windows): separate call
            if (sub == "job") { JobStatus(ctx, ctx.Request.QueryString["id"]); return; }
            if (sub == "time" && ctx.Request.HttpMethod == "GET") { SendJson(ctx, 200, AdminTime()); return; }
            if (sub == "addons" && ctx.Request.HttpMethod == "GET") { SendJson(ctx, 200, AdminAddons()); return; }
            if (sub == "video" && ctx.Request.HttpMethod == "GET") { var vi = VideoInfo(); vi["ok"] = true; SendJson(ctx, 200, vi); return; }
            if (sub == "templates" && ctx.Request.HttpMethod == "GET") { SendJson(ctx, 200, AdminTemplates()); return; }   // CamWall.Rtsp.cs
            if (ctx.Request.HttpMethod != "POST") { SendJson(ctx, 405, Err("POST required")); return; }
            var b = ReadBody(ctx);
            if (b == null) { SendJson(ctx, 400, Err("expected a JSON body")); return; }
            string error;
            object data = null;
            try
            {
                switch (sub)
                {
                    case "users": error = AdminUsers(ctx, b, me); break;
                    case "logins": error = AdminLogins(b); break;
                    case "general": error = AdminGeneral(b); break;
                    case "unignore": error = AdminUnignore(b); break;
                    case "inspect": error = StartInspect(b, out data); break;
                    case "scan": error = StartScan(b, out data); break;
                    case "cancel": error = CancelJob(b); break;
                    case "camera-add": error = AddFromInspect(b); break;
                    case "camera-add-url": error = AddByUrl(b); break;
                    case "camera-update": error = UpdateCamera(b); break;
                    case "camera-remove": error = RemoveCamera(b); break;
                    case "camera-streams": error = UpdateStreamsFromInspect(b); break;
                    case "camera-split": error = SplitCamera(b, out data); break;   // CamWall.Channels.cs
                    case "camera-rtsp": error = AdminCameraRtsp(b, out data); break;
                    case "url-test": error = AdminUrlTest(b, out data); break;
                    case "network": error = AdminNetwork(b, ctx.Request.RemoteAddress, out data); break;
                    case "network-apply": error = StartNetworkApply(b, out data); break;
                    case "restart": error = AdminRestart(); break;
                    case "time": error = AdminTimeSettings(b, out data); break;
                    case "addon-launch": error = AdminAddonLaunch(b); data = AddonLaunchInfo(); break;   // CamWall.Launch.cs
                    case "boot-start": error = AdminBootStart(b, out data); break;   // CamWall.Boot.cs
                    case "time-confirm": error = AdminTimeConfirm(b, me); break;
                    case "clock-check": error = StartClockJob(b, false, out data); break;
                    case "clock-sync": error = StartClockJob(b, true, out data); break;
                    case "clock-manual": error = AdminClockManual(b); break;
                    case "camera-overlay": error = AdminOverlay(b); break;
                    case "pair": error = AdminPair(b, out data); break;
                    case "pair-local": error = AdminPairLocal(b, out data); break;
                    case "unpair": error = AdminUnpair(b); break;
                    case "addon-update": error = AdminAddonUpdate(b); break;
                    case "addon-introduce": error = AdminAddonIntroduce(out data); break;
                    case "addon-discover": error = AdminAddonDiscover(out data); break;
                    case "video": error = AdminVideoSettings(b, out data); break;
                    default: SendJson(ctx, 404, Err("unknown settings action")); return;
                }
            }
            catch (Exception e) { error = "Server error: " + e.Message; Log("settings action " + sub + " failed: " + e); }
            var r = new Dictionary<string, object> { { "ok", error == null }, { "error", error } };
            if (data != null) r["data"] = data;
            SendJson(ctx, error == null ? 200 : 400, r);
        }

        static Dictionary<string, object> AdminSettings()
        {
            var users = new List<object>();
            var logins = new List<object>();
            List<string> ignored;
            lock (SettingsLock)
            {
                foreach (var u in Users) users.Add(new Dictionary<string, object> { { "name", u.Name }, { "role", u.Role }, { "ptz", u.Role == "admin" || u.Ptz },
                                                                                   { "perms", new List<string>(PermsOf(u)) } });
                for (int i = 0; i < Creds.Count; i++)
                    logins.Add(new Dictionary<string, object> { { "index", i }, { "user", Creds[i].User }, { "hasPassword", Creds[i].Pass.Length > 0 } });
                ignored = new List<string>(Ignored);
            }
            ignored.Sort(StringComparer.OrdinalIgnoreCase);
            var cams = new List<Camera>();
            lock (CamsLock) cams.AddRange(Cams.Values);
            cams.Sort(delegate(Camera a, Camera c) { return string.Compare(a.Name, c.Name, StringComparison.OrdinalIgnoreCase); });
            var cl = new List<object>();
            foreach (var c in cams)
            {
                double fps = Fps(c);
                // main stream limit: shared by the cameras on one device (computed outside c.Lock: it reads the others)
                string dev; bool multi;
                int limitNow = MainLimitOf(c, out dev, out multi);
                var others = new List<object>();
                foreach (var x in DeviceCameras(dev)) if (x != c) others.Add(x.Name);
                var clock = ClockInfo(c);   // also outside c.Lock: a channel may show its device's reading, taken on another channel
                lock (c.Lock)
                {
                    var streams = new List<object>();
                    foreach (var s in c.Streams) streams.Add(s.ToDict());
                    cl.Add(new Dictionary<string, object> {
                        { "id", c.Id }, { "name", c.Name }, { "host", c.Ip }, { "origin", c.Origin }, { "meshName", c.MeshName },
                        { "source", c.Source }, { "user", c.User }, { "ptz", c.Ptz }, { "ptzAvailable", c.PtzAvailable },
                        { "speed", c.Speed }, { "streams", streams }, { "wallStream", c.WallStream }, { "focusStream", c.FocusStream },
                        { "gridSnap", c.GridSnap }, { "hiSnap", c.HiSnap }, { "gridMjpeg", c.GridMjpeg }, { "hiMjpeg", c.HiMjpeg },
                        { "gridRtsp", c.GridRtsp }, { "hiRtsp", c.HiRtsp }, { "recordAudio", c.RecordAudio },
                        { "fps", fps }, { "live", c.LiveActive }, { "status", CamStatus(c) }, { "error", c.Error },
                        { "clock", clock }, { "onvif", c.DeviceUrl != null },
                        { "record", c.Record }, { "recordStream", c.RecordStream }, { "recordMainWhen", c.RecordMainWhen }, { "liveViaNvr", c.LiveViaNvr }, { "videoCodec", c.VideoCodec ?? "" }, { "overlays", c.Overlays }, { "overlayDelayMs", c.OverlayDelayMs },
                        { "relays", RelaysFor(c.Id).Count }, { "snapshotOnly", SnapshotOnly(c) },
                        { "channel", c.Channel }, { "channelName", c.ChannelName }, { "channelWarning", ChannelWarning(c) },
                        { "mainLimit", c.MainLimit }, { "mainLimitNow", limitNow }, { "mainLimitDefault", multi ? 1 : 0 }, { "deviceCameras", others } });
                }
            }
            return new Dictionary<string, object> {
                { "ok", true }, { "authRequired", AuthRequired() }, { "users", users }, { "cameraLogins", logins },
                { "meshEnabled", MeshEnabled }, { "nodeUrls", NodeUrls }, { "nodeStatus", NodeStatus },
                { "excludeHostPattern", ExcludePattern }, { "noPtzPattern", NoPtzPattern }, { "gridIntervalMs", GridMs },
                { "ignoredHosts", ignored }, { "cameras", cl }, { "localSubnets", LocalSubnets() },
                { "listenUrl", ListenUrl }, { "runPort", RunPort }, { "portNote", PortNote }, { "browserUrl", BrowserUrl }, { "scanPorts", ScanPorts }, { "video", VideoInfo() },
                { "network", NetworkDict() }, { "networkSuggestions", NetworkSuggestions() },
                { "mdns", new Dictionary<string, object> { { "status", MdnsStatus }, { "url", "http://" + MdnsFqdn + (RunPort == 80 ? "" : ":" + RunPort) + "/" } } },
                { "version", Version }, { "platform", PlatformName }, { "time", TimeStatus() }, { "clockAutoSync", ClockAutoSync },
                { "addons", PeerList() }, { "nvrPaired", NvrPaired }, { "aiPaired", AiPaired }, { "clockKeeper", NvrIsClockKeeper ? "nvr" : "camwall" },
                { "clockKeeperNote", ClockKeeperNote() }, { "addonLaunch", AddonLaunchInfo() }, { "allPerms", new List<string>(AllPerms) }, { "videoCodec", LiveCodec } };
        }

        static Dictionary<string, object> AdminAddons()
        {
            return new Dictionary<string, object> { { "ok", true }, { "addons", PeerList() }, { "myId", MyPeerId }, { "name", InstanceName() },
                                                    { "clockKeeperNote", ClockKeeperNote() }, { "addonLaunch", AddonLaunchInfo() } };
        }

        // ------------------------------------------------------------ users
        static string AdminUsers(WebContext ctx, Dictionary<string, object> b, UserAcct me)
        {
            string action = S(b, "action", ""), name = S(b, "name", "").Trim();
            if (action == "save")
            {
                if (!Regex.IsMatch(name, @"^[A-Za-z0-9._@-]{1,40}$")) return "User names can use letters, digits and . _ @ - (up to 40 characters).";
                string role = S(b, "role", "viewer");
                if (role != "admin" && role != "viewer") return "Role must be admin or viewer.";
                bool ptz = role == "admin" || B(b, "ptz", false);
                List<string> perms = null;
                if (b.ContainsKey("perms"))
                {
                    perms = new List<string>();
                    foreach (var x in L(b, "perms", new string[0])) if (Array.IndexOf(AllPerms, x) >= 0 && !perms.Contains(x)) perms.Add(x);
                }
                string pw = S(b, "password", "");
                if (pw.Length > 0 && pw.Length < 6) return "Passwords need at least 6 characters.";
                bool cookie = false;
                UserAcct target;
                lock (SettingsLock)
                {
                    target = FindUser(name);
                    if (target == null)
                    {
                        if (pw.Length == 0) return "A new user needs a password.";
                        if (Users.Count == 0 && role != "admin") return "The first account must be an admin, so someone can still open Settings.";
                        cookie = Users.Count == 0;   // creating the first admin turns on logins: keep this browser logged in
                        target = new UserAcct { Name = name };
                        Users.Add(target);
                    }
                    else if (target.Role == "admin" && role != "admin" && AdminCount() == 1) return "You can't take away the last admin account's admin role.";
                    if (pw.Length > 0)
                    {
                        target.Salt = NewToken(16);
                        target.Hash = HashPassword(pw, target.Salt);
                        target.Stamp = NewToken(8);
                        if (me != null && string.Equals(me.Name, target.Name, StringComparison.OrdinalIgnoreCase)) cookie = true;
                    }
                    target.Role = role;
                    target.Ptz = ptz;
                    if (perms != null) target.Perms = perms;
                }
                SaveSettings();
                if (cookie) SetSessionCookie(ctx, target);
                Log("user account '" + target.Name + "' saved (" + role + (ptz ? ", PTZ" : "") +
                    (role != "admin" && target.Perms != null && target.Perms.Count > 0 ? ", " + string.Join(" ", target.Perms) : "") + (pw.Length > 0 ? ", password set" : "") + ")");
                return null;
            }
            if (action == "delete")
            {
                var u = FindUser(name);
                if (u == null) return "No such user.";
                if (u.Role == "admin" && AdminCount() == 1) return "You can't delete the last admin account.";
                lock (SettingsLock) Users.Remove(u);
                SaveSettings();
                if (me != null && string.Equals(me.Name, u.Name, StringComparison.OrdinalIgnoreCase)) ClearSessionCookie(ctx);
                Log("user account '" + u.Name + "' deleted");
                return null;
            }
            return "unknown user action";
        }

        // ------------------------------------------------------------ camera logins (tried in order on new cameras)
        static string AdminLogins(Dictionary<string, object> b)
        {
            string action = S(b, "action", "");
            int index = I(b, "index", -1);
            lock (SettingsLock)
            {
                if (action == "add")
                {
                    string user = S(b, "user", "").Trim(), pass = S(b, "password", "");
                    if (user.Length == 0) return "Enter the camera user name (often admin).";
                    foreach (var c in Creds) if (c.User == user && c.Pass == pass) return "That login is already in the list.";
                    Creds.Add(new Cred(user, pass));
                }
                else if (action == "delete")
                {
                    if (index < 0 || index >= Creds.Count) return "No such login.";
                    Creds.RemoveAt(index);
                }
                else if (action == "move")
                {
                    int to = index + (I(b, "dir", 0) < 0 ? -1 : 1);
                    if (index < 0 || index >= Creds.Count || to < 0 || to >= Creds.Count) return null;
                    var c = Creds[index]; Creds[index] = Creds[to]; Creds[to] = c;
                }
                else return "unknown login action";
            }
            SaveSettings();
            return null;
        }

        // ------------------------------------------------------------ mesh / general
        static string AdminGeneral(Dictionary<string, object> b)
        {
            var urls = new List<string>();
            foreach (var u in L(b, "nodeUrls", NodeUrls.ToArray()))
            {
                string t = u.Trim();
                if (t.Length == 0) continue;
                if (!t.Contains("://")) t = "http://" + t;
                Uri x;
                if (!Uri.TryCreate(t, UriKind.Absolute, out x) || (x.Scheme != "http" && x.Scheme != "https")) return "'" + u + "' isn't a valid node address.";
                urls.Add(t.TrimEnd('/'));
            }
            string excl = S(b, "excludeHostPattern", ExcludePattern).Trim(), noptz = S(b, "noPtzPattern", NoPtzPattern).Trim();
            foreach (var p in new[] { excl, noptz })
                if (p.Length > 0) { try { new Regex(p); } catch { return "'" + p + "' isn't a valid pattern."; } }
            bool mesh = B(b, "meshEnabled", MeshEnabled);
            if (mesh && urls.Count == 0) return "Mesh discovery needs at least one node address (for example http://localnode.local.mesh).";
            NodeUrls = urls;
            ExcludePattern = excl;
            NoPtzPattern = noptz;
            GridMs = Clamp(I(b, "gridIntervalMs", GridMs), 500, 60000);
            bool changed = mesh != MeshEnabled;
            MeshEnabled = mesh;
            SaveSettings();
            Log("network settings saved: mesh discovery " + (mesh ? "on" : "off") + ", wall refresh " + GridMs + " ms");
            if (changed || mesh) DiscoveryWake.Set();
            return null;
        }

        static string AdminUnignore(Dictionary<string, object> b)
        {
            string host = S(b, "host", "");
            lock (SettingsLock) if (!Ignored.Remove(host)) return "That host isn't hidden.";
            lock (ProbeLock) ProbeAfter.Remove(host);
            SaveSettings();
            DiscoveryWake.Set();
            Log("mesh host '" + Clean(host) + "' will be discovered again");
            return null;
        }

        // ------------------------------------------------------------ cameras
        static Camera FindRaw(string id) { Camera c; lock (CamsLock) Cams.TryGetValue(id ?? "", out c); return c; }

        static string CheckName(string name)
        {
            if (name.Length == 0) return "Give the camera a name.";
            if (name.Length > 60) return "Camera names can be up to 60 characters.";
            return null;
        }

        static string UniqueId(string name)
        {
            string b = MakeId(name);
            if (b.Length == 0) b = "camera";
            lock (CamsLock)
            {
                string id = b; int n = 2;
                while (Cams.ContainsKey(id)) id = b + "-" + n++;
                return id;
            }
        }

        static Camera CameraAt(string host)
        {
            lock (CamsLock)
                foreach (var c in Cams.Values) if (string.Equals(c.Ip, host, StringComparison.OrdinalIgnoreCase)) return c;
            return null;
        }

        static string AddFromInspect(Dictionary<string, object> b)
        {
            var j = GetJob(S(b, "job", ""));
            if (j == null || j.Kind != "inspect" || !j.Done || j.Cam == null) return "Inspect the camera first (the result may have expired; inspect it again).";
            if (SourcesOf(j.Cam.Streams).Count > 1) return AddChannels(b, j);   // NVR or hub: one camera per channel
            string name = S(b, "name", "").Trim();
            string bad = CheckName(name);
            if (bad != null) return bad;
            var s = j.Cam;
            var dup = CameraAt(s.Ip) ?? (j.ResolvedIp != null ? CameraAt(j.ResolvedIp) : null);
            if (dup != null) return "That camera is already on the wall as '" + dup.Name + "'.";
            string speed = S(b, "speed", j.SuggestedSpeed ?? "fast");
            if (!IsSpeed(speed)) return "Unknown speed setting.";
            var c = new Camera {
                Id = UniqueId(name), Name = name, Ip = s.Ip, User = s.User, Pass = s.Pass, Source = s.Source, Origin = "manual",
                DeviceUrl = s.DeviceUrl, MediaUrl = s.MediaUrl, PtzUrl = s.PtzUrl, PtzToken = s.PtzToken,
                GridSnap = s.GridSnap, HiSnap = s.HiSnap, GridMjpeg = s.GridMjpeg, HiMjpeg = s.HiMjpeg, GridRtsp = s.GridRtsp, HiRtsp = s.HiRtsp,
                WallStream = s.WallStream, FocusStream = s.FocusStream, Speed = speed, FirstSeen = DateTime.UtcNow };
            foreach (var x in s.Streams) c.Streams.Add(StreamInfo.FromDict(x.ToDict()));
            if (B(b, "autoStreams", false) || S(b, "wallStream", null) == null) { if (speed != s.Speed) ChooseDefaultStreams(c); }
            else ApplyStreams(c, S(b, "wallStream", c.WallStream), S(b, "focusStream", c.FocusStream));
            c.Ptz = c.PtzAvailable && B(b, "ptz", true);
            AddCamera(c);
            SaveState();
            Log("camera '" + c.Name + "' (" + c.Ip + ") added from Settings, " + speed + ", " + (c.Ptz ? "PTZ" : "fixed") +
                ", wall=" + (c.GridMjpeg ?? c.GridSnap ?? RedactUrl(c.GridRtsp)));
            return null;
        }

        static bool IsSpeed(string s) { return s == "mesh" || s == "fast" || s == "live"; }

        // "Re-check streams" on an existing camera: take the streams an inspect just found, keep the user's other settings.
        static string UpdateStreamsFromInspect(Dictionary<string, object> b)
        {
            var c = FindRaw(S(b, "id", ""));
            var j = GetJob(S(b, "job", ""));
            if (c == null) return "No such camera.";
            if (j == null || j.Kind != "inspect" || !j.Done || j.Cam == null) return "The stream check didn't succeed; nothing changed.";
            var s = j.Cam;
            bool hadLive = c.GridMjpeg != null || c.HiMjpeg != null;
            // one channel of a multi-channel device: only that channel's streams and PTZ profile
            string ptzToken = s.PtzToken;
            if (c.Channel != null)
            {
                if (!SourcesOf(s.Streams).Contains(c.Channel)) return "The device no longer reports this camera's channel (" + (c.ChannelName ?? c.Channel) + "); nothing changed.";
                ptzToken = ChannelPtzToken(s, c.Channel);
            }
            lock (c.Lock)
            {
                c.Streams = new List<StreamInfo>();
                foreach (var x in s.Streams) if (c.Channel == null || x.Source == c.Channel) c.Streams.Add(StreamInfo.FromDict(x.ToDict()));
                AssignRoles(c.Streams);
                if (s.MediaUrl != null) { c.DeviceUrl = s.DeviceUrl; c.MediaUrl = s.MediaUrl; c.PtzUrl = s.PtzUrl; c.PtzToken = ptzToken; }
                bool liveNow = false;
                foreach (var x in c.Streams) if (x.Mjpeg != null) liveNow = true;
                if (liveNow && !hadLive && c.Speed == "fast") c.Speed = "live";   // new live stream on a fast camera: use it
                if (StreamByKey(c, c.WallStream) != null) ApplyStreams(c, c.WallStream, c.FocusStream);
                else ChooseDefaultStreams(c);
                if (!c.PtzAvailable) c.Ptz = false;
                c.Failures = Math.Min(c.Failures, 1);
            }
            c.Wake.Set();
            SaveState();
            Log("camera '" + c.Name + "': streams re-checked (" + c.Streams.Count + " found), speed " + c.Speed);
            return null;
        }

        static string CheckUrl(string url, bool required)
        {
            if (url.Length == 0) return required ? "Enter the snapshot URL." : null;
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https")) return "'" + url + "' isn't an http:// or https:// address.";
            return null;
        }

        // Add by URL: any mix of snapshot, MJPEG and RTSP addresses. RTSP-only cameras get their wall pictures through ffmpeg.
        static string AddByUrl(Dictionary<string, object> b)
        {
            string name = S(b, "name", "").Trim(), url = S(b, "snapUrl", "").Trim(), hd = S(b, "hdUrl", "").Trim(), mj = S(b, "mjpegUrl", "").Trim();
            string user = S(b, "user", "").Trim(), pass = S(b, "password", "");
            string ru, rp, su, sp;
            string rt = SplitLogin(S(b, "rtspUrl", "").Trim(), out ru, out rp), rs = SplitLogin(S(b, "rtspSubUrl", "").Trim(), out su, out sp);
            if (user.Length == 0 && (ru ?? su) != null) { user = ru ?? su; pass = ru != null ? rp : sp; }   // login written into the RTSP address
            if (rt.Length == 0 && rs.Length > 0) { rt = rs; rs = ""; }   // only one RTSP address: it's the main one
            if (url.Length == 0 && mj.Length == 0 && rt.Length == 0) return "Enter a snapshot URL, a live MJPEG URL, an RTSP URL, or a mix.";
            string bad = CheckName(name) ?? CheckUrl(url, false) ?? CheckUrl(hd, false) ?? CheckUrl(mj, false) ?? CheckRtspUrl(rt) ?? CheckRtspUrl(rs);
            if (bad != null) return bad;
            if (url.Length == 0 && mj.Length == 0 && FfmpegPath == null)
                return "Pictures from an RTSP-only camera need ffmpeg, which CamWall can't find. Install ffmpeg (see the README), or add a snapshot URL too.";
            lock (CamsLock)
                foreach (var x in Cams.Values)
                {
                    if ((url.Length > 0 && x.GridSnap == url) || (mj.Length > 0 && x.GridMjpeg == mj)) return "That address is already on the wall as '" + x.Name + "'.";
                    lock (x.Lock) foreach (var xs in x.Streams) if (rt.Length > 0 && xs.Rtsp == rt) return "That RTSP address is already on the wall as '" + x.Name + "'.";
                }
            var c = new Camera { Id = UniqueId(name), Name = name, User = user, Pass = pass, Source = "url", Origin = "manual", FirstSeen = DateTime.UtcNow };
            if (rt.Length > 0)
            {
                // RTSP first: with no login typed it finds which saved login the camera takes, and the snapshot then uses it too
                var r = TestRtsp(rt, RtspCreds(user, pass));
                if (!r.Ok) return "The RTSP URL didn't work: " + r.Error + ".";
                if (user.Length == 0) { c.User = user = r.User ?? ""; c.Pass = pass = r.Pass ?? ""; }
                c.Streams.Add(RtspStream("Main", rt, r));
                if (rs.Length > 0)
                {
                    var r2 = TestRtsp(rs, new List<Cred> { new Cred(user, pass) });
                    if (!r2.Ok) return "The RTSP sub-stream URL didn't work: " + r2.Error + ". Leave it empty to add the camera with its main stream only.";
                    c.Streams.Add(RtspStream("Sub", rs, r2));
                }
            }
            if (url.Length > 0)
            {
                var r = Http("GET", url, CredOf(user, pass), 20000, null, null);
                if (!(r.Status == 200 && IsJpeg(r.Body))) return "The snapshot URL didn't return a JPEG picture (" + NotImage(r) + ").";
                var si = new StreamInfo { Key = "snap", Name = "snapshot", Encoding = "JPEG", Snapshot = url, SnapKB = r.Body.Length / 1024 };
                JpegSize(r.Body, out si.Width, out si.Height);
                c.Streams.Add(si);
            }
            if (hd.Length > 0)
            {
                var r2 = Http("GET", hd, CredOf(user, pass), 30000, null, null);
                if (!(r2.Status == 200 && IsJpeg(r2.Body))) return "The HD snapshot URL didn't return a JPEG picture (" + NotImage(r2) + ").";
                var si = new StreamInfo { Key = "hd", Name = "HD snapshot", Encoding = "JPEG", Snapshot = hd, SnapKB = r2.Body.Length / 1024 };
                JpegSize(r2.Body, out si.Width, out si.Height);
                c.Streams.Add(si);
            }
            if (mj.Length > 0)
            {
                string err;
                var f = MjpegFirstFrame(mj, user, pass, 10000, out err);
                if (f == null) return "The live MJPEG URL didn't work (" + err + ").";
                var si = new StreamInfo { Key = "mjpeg", Name = "live", Encoding = "MJPEG", Mjpeg = mj };
                JpegSize(f, out si.Width, out si.Height);
                c.Streams.Add(si);
            }
            c.Ip = new Uri(url.Length > 0 ? url : mj.Length > 0 ? mj : rt).Host;
            if (url.Length == 0 && mj.Length == 0) c.Source = "rtsp";
            c.Speed = S(b, "speed", mj.Length > 0 || rt.Length > 0 ? "live" : "fast");
            if (!IsSpeed(c.Speed)) c.Speed = "fast";
            AssignRoles(c.Streams);
            ChooseDefaultStreams(c);
            AddCamera(c);
            SaveState();
            string tpl = S(b, "template", "");
            Log("camera '" + c.Name + "' added by URL " + (url.Length > 0 ? url : mj.Length > 0 ? mj : RedactUrl(rt)) + (rt.Length > 0 && url.Length + mj.Length > 0 ? " + RTSP" : "") +
                (tpl.Length > 0 ? " (template " + Clean(tpl) + ")" : ""));
            return null;
        }

        static string UpdateCamera(Dictionary<string, object> b)
        {
            var c = FindRaw(S(b, "id", ""));
            if (c == null) return "No such camera.";
            string name = S(b, "name", c.Name).Trim();
            string grid = S(b, "gridSnap", c.GridSnap ?? "").Trim(), hi = S(b, "hiSnap", c.HiSnap ?? "").Trim();
            string gmj = S(b, "gridMjpeg", c.GridMjpeg ?? "").Trim(), hmj = S(b, "hiMjpeg", c.HiMjpeg ?? "").Trim();
            string dummyU, dummyP;
            string grt = SplitLogin(S(b, "gridRtsp", c.GridRtsp ?? "").Trim(), out dummyU, out dummyP), hrt = SplitLogin(S(b, "hiRtsp", c.HiRtsp ?? "").Trim(), out dummyU, out dummyP);
            string speed = S(b, "speed", c.Speed);
            if (!IsSpeed(speed)) return "Unknown speed setting.";
            if (grid.Length == 0 && gmj.Length == 0 && grt.Length == 0) return "The wall needs a snapshot URL, a live MJPEG URL or an RTSP address.";
            string bad = CheckName(name) ?? CheckUrl(grid, false) ?? CheckUrl(hi, false) ?? CheckUrl(gmj, false) ?? CheckUrl(hmj, false) ?? CheckRtspUrl(grt) ?? CheckRtspUrl(hrt);
            if (bad != null) return bad;
            object pv; bool newPass = b.TryGetValue("password", out pv) && pv != null && Convert.ToString(pv).Length > 0;
            if (B(b, "record", false) && !c.Record && SnapshotOnly(c)) return SnapshotOnlyNote;
            // "Main streams CamWall may open at once": "" = default, 0 = no limit
            string ml = S(b, "mainLimit", null);
            int n = -3;
            if (ml != null && ml.Trim().Length == 0) n = -1;
            else if (ml != null && (!int.TryParse(ml.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n < 0 || n > 16))
                return "Main streams CamWall may open at once: a number from 0 (no limit) to 16, or empty for the default.";
            lock (c.Lock)
            {
                c.Name = name;
                c.User = S(b, "user", c.User ?? "").Trim();
                if (newPass) c.Pass = Convert.ToString(pv);
                if (B(b, "clearPassword", false)) c.Pass = "";
                c.Speed = speed;
                c.WallStream = S(b, "wallStream", c.WallStream);
                c.FocusStream = S(b, "focusStream", c.FocusStream);
                c.GridSnap = grid.Length > 0 ? grid : null;
                c.HiSnap = hi.Length > 0 ? hi : null;
                c.GridMjpeg = gmj.Length > 0 ? gmj : null;
                c.HiMjpeg = hmj.Length > 0 ? hmj : null;
                // RTSP gives pictures only where there's no snapshot or MJPEG address (CamWall.Rtsp.cs)
                c.GridRtsp = grid.Length == 0 && gmj.Length == 0 && grt.Length > 0 ? grt : null;
                c.HiRtsp = hi.Length == 0 && hmj.Length == 0 && hrt.Length > 0 ? hrt : null;
                c.Ptz = c.PtzAvailable && B(b, "ptz", c.Ptz);
                bool sync = B(b, "clockSync", c.ClockSync);
                if (sync && !c.ClockSync) c.ClockDue = true;
                c.ClockSync = sync;
                c.Record = B(b, "record", c.Record);
                string rs = S(b, "recordStream", c.RecordStream);
                c.RecordStream = (rs == "Main" || rs == "Both" || rs == "SD") ? rs : "Sub";
                c.RecordMainWhen = MainWhen(S(b, "recordMainWhen", c.RecordMainWhen));
                c.LiveViaNvr = B(b, "liveViaNvr", c.LiveViaNvr);
                c.RecordAudio = B(b, "recordAudio", c.RecordAudio);
                c.Overlays = B(b, "overlays", c.Overlays);
                c.OverlayDelayMs = Math.Max(-2000, Math.Min(2000, I(b, "overlayDelayMs", c.OverlayDelayMs)));
                string vc = S(b, "videoCodec", c.VideoCodec ?? "");
                c.VideoCodec = vc == "auto" || vc == "av1" || vc == "hevc" || vc == "h264" || vc == "original" ? vc : "";
                c.Failures = Math.Min(c.Failures, 1);
            }
            // the main stream limit is the device's: saved on each of its cameras
            if (n >= -1)
            {
                bool changed = false;
                var same = DeviceCameras(MainDeviceKey(c));
                if (!same.Contains(c)) same.Add(c);
                foreach (var x in same) lock (x.Lock) { if (x.MainLimit != n) changed = true; x.MainLimit = n; }
                if (changed)
                    Log("camera '" + c.Name + "': main streams CamWall may open at once on its device: " + (n < 0 ? "default" : n == 0 ? "no limit" : n.ToString(CultureInfo.InvariantCulture)) +
                        (same.Count > 1 ? " (saved on its " + same.Count + " cameras)" : ""));
            }
            c.Wake.Set();
            SaveState();
            Log("camera '" + c.Name + "' updated from Settings");
            return null;
        }

        // A camera with only snapshot (JPEG) addresses: the NVR has no video stream to record.
        const string SnapshotOnlyNote = "Snapshot-only cameras can't be recorded (no video stream).";
        static bool SnapshotOnly(Camera c)
        {
            if (c.DeviceUrl != null || c.GridRtsp != null || c.HiRtsp != null || c.GridMjpeg != null || c.HiMjpeg != null) return false;
            lock (c.Lock) foreach (var s in c.Streams) if (!string.IsNullOrEmpty(s.Rtsp) || !string.IsNullOrEmpty(s.Mjpeg)) return false;
            return true;
        }

        static string RemoveCamera(Dictionary<string, object> b)
        {
            var c = FindRaw(S(b, "id", ""));
            if (c == null) return "No such camera.";
            lock (CamsLock) Cams.Remove(c.Id);
            c.Removed = true;
            c.Wake.Set();
            if (c.Origin == "mesh")
            {
                // otherwise mesh discovery would add it straight back
                lock (SettingsLock) Ignored.Add(c.MeshName ?? c.Name);
                SaveSettings();
            }
            try { File.Delete(Path.Combine(SnapDir, c.Id + ".jpg")); } catch { }
            SaveState();
            Log("camera '" + c.Name + "' removed from Settings" + (c.Origin == "mesh" ? " (mesh host hidden from discovery)" : ""));
            return null;
        }
    }
}
