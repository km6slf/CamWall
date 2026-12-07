// CamWall AI - live detections for CamWall's tile overlays.
//
//   GET /api/svc/detections?cams=<id,id>   (signed; paired peers only)   text/event-stream
//     data: {cameraId, utcMs, w, h, tracks:[{id, label, score, box:[x,y,w,h], zone, speedBhs, keypoints?}],
//            alerts:[{alert, severity, trackIds, zone}]}
//   keypoints (people with a recent pose only, see Pose.cs): 51 numbers, x, y, score for each COCO-17 keypoint (nose,
//   eyes, ears, shoulders, elbows, wrists, hips, knees, ankles), x and y normalised like the box.
//   One message per analysed frame per camera. utcMs is the frame's capture time (stream PTS mapped to this host's
//   UTC clock), so the browser can line boxes up with the video. Boxes are normalised 0..1. A comment line
//   (": hb <utc>") is sent every 5 s. A slow subscriber gets only the newest frame per camera: nothing is buffered.
//
// Nothing here runs extra inference: the pipeline publishes what it already produced, and only while someone listens.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace CamWall.Ai
{
    public class DetectionBus
    {
        class Sub
        {
            public HashSet<string> Cams;   // null = all
            public readonly Dictionary<string, byte[]> Latest = new Dictionary<string, byte[]>();
            public readonly SemaphoreSlim Signal = new SemaphoreSlim(0, int.MaxValue);
            public long Dropped;
        }

        readonly List<Sub> subs = new List<Sub>();
        static readonly JsonCompat Json = new JsonCompat();
        public int Count { get { lock (subs) return subs.Count; } }

        public bool Wanted(string cam)
        {
            lock (subs) foreach (var s in subs) if (s.Cams == null || s.Cams.Contains(cam)) return true;
            return false;
        }

        public void Publish(string cam, Dictionary<string, object> msg)
        {
            byte[] data = null;
            lock (subs)
                foreach (var s in subs)
                {
                    if (s.Cams != null && !s.Cams.Contains(cam)) continue;
                    if (data == null) data = Encoding.UTF8.GetBytes("data: " + Json.Serialize(msg) + "\n\n");
                    lock (s.Latest) { if (s.Latest.ContainsKey(cam)) s.Dropped++; s.Latest[cam] = data; }
                    s.Signal.Release();
                }
        }

        // Serve one subscriber until it goes away. Runs on the request's own thread.
        public void Serve(WebContext ctx, string cams)
        {
            var sub = new Sub();
            if (!string.IsNullOrEmpty(cams)) sub.Cams = new HashSet<string>(cams.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.SetHeader("Cache-Control", "no-cache");
            ctx.Response.SetHeader("X-Accel-Buffering", "no");
            lock (subs) subs.Add(sub);
            try
            {
                var o = ctx.Response.OutputStream;
                Write(o, Encoding.UTF8.GetBytes("retry: 3000\n: hello\n\n"));
                long lastBeat = Crypto.NowMs();
                while (!ctx.Aborted)
                {
                    sub.Signal.Wait(1000);
                    var batch = new List<byte[]>();
                    lock (sub.Latest) { batch.AddRange(sub.Latest.Values); sub.Latest.Clear(); }
                    while (sub.Signal.CurrentCount > 0) sub.Signal.Wait(0);
                    foreach (var b in batch) Write(o, b);
                    long now = Crypto.NowMs();
                    if (now - lastBeat >= 5000) { Write(o, Encoding.UTF8.GetBytes(": hb " + now + "\n\n")); lastBeat = now; }
                }
            }
            catch { }   // the subscriber went away
            finally { lock (subs) subs.Remove(sub); }
        }

        static void Write(System.IO.Stream o, byte[] b) { o.Write(b, 0, b.Length); o.Flush(); }
    }
}
