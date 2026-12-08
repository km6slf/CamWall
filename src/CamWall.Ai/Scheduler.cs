// CamWall AI - the detector queue and the scheduler that keeps it short.
//
// Every camera has a frame budget (its profile's rate, default 5 fps). Frames that pass the motion gate wait in one
// queue in front of the detector; a camera has at most one frame waiting (a newer one replaces it), so a slow
// detector drops frames instead of falling behind. Queue latency is the time a frame waits before the detector
// starts on it. When it grows past 500 ms (or more than a fifth of the frames are replaced while waiting, the same
// overload seen with only a few cameras):
//   level 1: quiet cameras (no motion and no tracks for 10 s) drop to 1 fps
//   level 2: per-person extras pause (body poses, Pose.cs) and detection drops to 2 fps on every camera
// Cameras with an open High event keep their full rate. Levels step back down once latency stays under 200 ms.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace CamWall.Ai
{
    public class InferenceQueue
    {
        public class Job { public Pipeline Cam; public byte[] Frame; public int W, H; public long CaptureUtc, QueuedTicks; }

        readonly IInferenceBackend backend;
        readonly LinkedList<string> order = new LinkedList<string>();
        readonly Dictionary<string, Job> pending = new Dictionary<string, Job>();
        readonly object gate = new object();
        volatile bool running = true;
        public Action<string> Log = delegate { };

        // stats
        public double LatencyMs, InferMs, Fps;
        public long Done, Dropped, Errors, Submitted;
        public string LastError = "";
        long windowStart = Stopwatch.GetTimestamp(); int windowDone;

        public InferenceQueue(IInferenceBackend b)
        {
            backend = b;
            for (int i = 0; i < Math.Max(1, b.Workers); i++)
            {
                int w = i;
                var t = new Thread(() => Worker(w)) { IsBackground = true, Name = "detect-" + i };
                threads.Add(t);
                t.Start();
            }
        }

        public int Waiting { get { lock (gate) return pending.Count; } }

        public void Submit(Job j)
        {
            j.QueuedTicks = Stopwatch.GetTimestamp();
            lock (gate)
            {
                Submitted++;
                Job old;
                if (pending.TryGetValue(j.Cam.Id, out old))
                {
                    // a newer frame replaces the waiting one, but the camera has been waiting since the older one
                    Dropped++; j.Cam.Dropped++; j.QueuedTicks = old.QueuedTicks; pending[j.Cam.Id] = j; return;
                }
                pending[j.Cam.Id] = j;
                order.AddLast(j.Cam.Id);
                Monitor.Pulse(gate);
            }
        }

        readonly List<Thread> threads = new List<Thread>();

        // Waits (up to 5 s) for a detection in progress: disposing the backend under a running session hung OpenVINO.
        public void Stop()
        {
            running = false;
            lock (gate) Monitor.PulseAll(gate);
            var until = DateTime.UtcNow.AddSeconds(5);
            foreach (var t in threads) { var left = until - DateTime.UtcNow; if (left > TimeSpan.Zero) t.Join(left); }
        }

        void Worker(int w)
        {
            while (running)
            {
                Job j;
                lock (gate)
                {
                    while (running && order.Count == 0) Monitor.Wait(gate, 1000);
                    if (!running) return;
                    string id = order.First.Value; order.RemoveFirst();
                    j = pending[id]; pending.Remove(id);
                }
                long start = Stopwatch.GetTimestamp();
                double waited = (start - j.QueuedTicks) * 1000.0 / Stopwatch.Frequency;
                List<Detection> dets;
                try { dets = backend.Detect(j.Frame, j.W, j.H, w); }
                catch (Exception e)
                {
                    Errors++; LastError = e.Message;
                    if (Errors % 50 == 1) Log("detect: " + e.Message);
                    Thread.Sleep(200);
                    continue;
                }
                double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                lock (gate)
                {
                    LatencyMs = LatencyMs * 0.8 + waited * 0.2;
                    InferMs = InferMs * 0.9 + ms * 0.1;
                    Done++; windowDone++;
                    double el = (Stopwatch.GetTimestamp() - windowStart) * 1.0 / Stopwatch.Frequency;
                    if (el >= 5) { Fps = windowDone / el; windowDone = 0; windowStart = Stopwatch.GetTimestamp(); }
                }
                j.Cam.DetectMs = j.Cam.DetectMs * 0.8 + ms * 0.2;
                try { j.Cam.OnDetections(dets, j.CaptureUtc, j.W, j.H, j.Frame); }
                catch (Exception e) { Log("pipeline " + j.Cam.Id + ": " + e); }
            }
        }
    }

    public class Scheduler
    {
        public int Level;                 // 0 normal, 1 quiet cameras at 1 fps, 2 detection at 2 fps
        public double LatencyLimitMs = 500, RecoverMs = 200, DropLimit = 0.2;
        public double DropRatio;          // share of frames replaced before the detector reached them (last ~5 s)
        long lastChange, lastSubmitted, lastDropped, lastSample;
        readonly InferenceQueue q;

        public Scheduler(InferenceQueue q) { this.q = q; }

        // Called once a second.
        // Overloaded: frames wait more than 500 ms, or more than a fifth of them are replaced by newer ones before the
        // detector gets to them (one frame waits per camera, so with few cameras the wait alone stays short).
        public void Tick(long now)
        {
            if (now - lastSample >= 5000)
            {
                long sub = q.Submitted, drop = q.Dropped;
                DropRatio = sub > lastSubmitted ? (double)(drop - lastDropped) / (sub - lastSubmitted) : 0;
                lastSubmitted = sub; lastDropped = drop; lastSample = now;
            }
            double lat = q.LatencyMs;
            bool over = lat > LatencyLimitMs || DropRatio > DropLimit;
            bool calm = lat < RecoverMs && DropRatio < DropLimit / 4;
            if (over && Level < 2 && now - lastChange > 5000) { Level++; lastChange = now; }
            else if (calm && Level > 0 && now - lastChange > 15000) { Level--; lastChange = now; }
        }

        public double TargetFps(Pipeline c, long now)
        {
            double fps = c.ProfileFps;
            if (c.HighOpen) return fps;
            bool quiet = c.Quiet(now);
            if (Level >= 1 && quiet) fps = Math.Min(fps, 1);
            if (Level >= 2) fps = Math.Min(fps, 2);
            return fps;
        }

        public bool Allow(Pipeline c, long now)
        {
            double fps = TargetFps(c, now);
            c.TargetFps = fps;
            if (fps <= 0) return false;
            double interval = 1000.0 / fps;
            if (now - c.LastSubmitUtc < interval * 0.85) return false;
            c.LastSubmitUtc = now;
            return true;
        }
    }
}
