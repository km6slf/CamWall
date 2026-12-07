// CamWall - "Save snapshot": a fresh full-resolution picture for the viewer to download, optionally stamped with
// the camera name and capture time (drawn by ffmpeg, which works the same on Windows, Linux and macOS).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CamWall
{
    public static partial class Server
    {
        // GET /api/snapshot/<camera>?stamp=0|1
        static void ApiSnapshot(WebContext ctx, string id, UserAcct user)
        {
            var c = Find(id);
            if (c == null) { SendJson(ctx, 404, Err("No such camera.")); return; }
            DateTime taken;
            bool fresh;
            byte[] img = BestSnapshot(c, out taken, out fresh);
            if (img == null) { SendJson(ctx, 503, Err("No picture from this camera right now.")); return; }
            bool stamped = false;
            if (ctx.Request.QueryString["stamp"] != "0")
            {
                var s = Stamp(img, c.Name, taken);
                if (s != null) { img = s; stamped = true; }   // without ffmpeg: hand over the unstamped picture
            }
            string file = Regex.Replace(c.Name, @"[^A-Za-z0-9._-]+", "_").Trim('_') + "_" + taken.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + ".jpg";
            ctx.Response.AppendHeader("Content-Disposition", "attachment; filename=\"" + file + "\"");
            ctx.Response.AppendHeader("X-Snapshot-Fresh", fresh ? "1" : "0");
            ctx.Response.AppendHeader("X-Snapshot-Stamped", stamped ? "1" : "0");
            Log("snapshot of " + c.Name + " saved by " + (user == null || user.Name.Length == 0 ? "viewer" : "'" + user.Name + "'") +
                " from " + ctx.Request.RemoteAddress + (fresh ? "" : " (camera unreachable: last picture, " + taken.ToLocalTime().ToString("HH:mm:ss") + ")"));
            Send(ctx, 200, "image/jpeg", img);
        }

        // Full-screen stream first (largest picture); the last received picture if the camera doesn't answer.
        static byte[] BestSnapshot(Camera c, out DateTime taken, out bool fresh)
        {
            string snap, mjpeg, rtsp, user, pass;
            byte[] cached; DateTime lastOk; bool lastHd;
            lock (c.Lock)
            {
                snap = c.HiSnap ?? c.GridSnap; mjpeg = c.HiMjpeg ?? c.GridMjpeg; rtsp = c.HiRtsp ?? c.GridRtsp;
                user = c.User; pass = c.Pass;
                cached = c.Jpeg; lastOk = c.LastOk; lastHd = c.LastWasHd || (c.HiSnap == null && c.HiMjpeg == null && c.HiRtsp == null);
            }
            fresh = true;
            // already streaming the full-size picture: the newest frame is as good as a new request
            if (cached != null && lastHd && (DateTime.UtcNow - lastOk).TotalSeconds < 2) { taken = lastOk; return cached; }
            HttpResult r = snap != null ? Http("GET", snap, CredOf(user, pass), 30000, null, null)
                         : mjpeg != null ? MjpegSnapshot(mjpeg, user, pass, 15000)
                         : rtsp != null ? RtspSnapshot(c, rtsp, user, pass, 20000) : null;
            if (r != null && r.Status == 200 && IsJpeg(r.Body)) { taken = DateTime.UtcNow; return r.Body; }
            fresh = false;
            taken = lastOk;
            return cached;
        }

        // Camera name and time (with UTC offset) in the bottom-left corner on a dark band. null if ffmpeg isn't available.
        static byte[] Stamp(byte[] jpeg, string name, DateTime takenUtc)
        {
            if (FfmpegPath == null) return null;
            string text = name + "   " + takenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            // drawtext escaping: backslash, colon, quote and percent are special
            string esc = Regex.Replace(text, @"[\\:'%]", m => "\\" + m.Value);
            int w, h;
            if (!JpegSize(jpeg, out w, out h)) h = 720;
            int size = Math.Max(12, h / 36), pad = Math.Max(3, h / 120);
            string vf = "drawtext=text='" + esc + "':fontcolor=white:fontsize=" + size + ":box=1:boxcolor=black@0.65:boxborderw=" + pad +
                        ":x=" + pad + ":y=h-th-" + (2 * pad) +
                        (FontFile != null ? ":fontfile='" + FontFile.Replace("\\", "/").Replace(":", "\\:") + "'" : "");
            try
            {
                var p = ChildProcesses.Start(new ProcessStartInfo {
                    FileName = FfmpegPath, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    Arguments = "-hide_banner -loglevel error -nostdin -f image2pipe -c:v mjpeg -i pipe:0 -vf \"" + vf.Replace("\"", "\\\"") +
                                "\" -frames:v 1 -q:v 2 -f image2pipe -c:v mjpeg pipe:1" });
                var outTask = Task.Run(() => { using (var ms = new MemoryStream()) { p.StandardOutput.BaseStream.CopyTo(ms); return ms.ToArray(); } });
                var errTask = p.StandardError.ReadToEndAsync();
                p.StandardInput.BaseStream.Write(jpeg, 0, jpeg.Length);
                p.StandardInput.Close();
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return null; }
                var result = outTask.Result;
                if (p.ExitCode != 0 || !IsJpeg(result)) { Log("snapshot stamp failed: " + errTask.Result.Trim()); return null; }
                return result;
            }
            catch (Exception e) { Log("snapshot stamp failed: " + e.Message); return null; }
        }

        // A font for the stamp; without one ffmpeg asks fontconfig (usually fine on Linux).
        static string fontFile;
        static bool fontChecked;
        static string FontFile
        {
            get
            {
                if (fontChecked) return fontFile;
                fontChecked = true;
                foreach (var f in new[] {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeuib.ttf"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arialbd.ttf"),
                    "/System/Library/Fonts/Supplemental/Arial Bold.ttf", "/Library/Fonts/Arial Bold.ttf",
                    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf", "/usr/share/fonts/dejavu/DejaVuSans-Bold.ttf",
                    "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf", "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf" })
                    if (!string.IsNullOrEmpty(f) && File.Exists(f)) { fontFile = f; break; }
                return fontFile;
            }
        }
    }
}
