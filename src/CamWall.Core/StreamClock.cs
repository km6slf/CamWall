// CamWall.Core - when a picture really arrived: stream time to this computer's clock, from ffmpeg's -debug_ts.
//
// CamWall (live video), CamWall NVR (recorded segments) and CamWall AI (detections) each stamp pictures with this
// computer's UTC, and overlays only line up if all three mean the same moment: when the picture came off the network.
// Anything later depends on the program: decoders hold pictures back to reorder them (up to about a second for an
// H.264 stream that doesn't say it has no B-frames), filters wait for the next picture, encoders buffer. So the stamp
// is taken where the stream enters ffmpeg: with -debug_ts, ffmpeg logs every packet the demuxer hands over
// ("demuxer+ffmpeg -> ... type:video ... pkt_pts_time:12.4"), and the smallest arrival-minus-stream-time over the
// last 10 seconds maps stream time to UTC (the packet that arrived fastest; the window follows clock drift and a
// changed network delay). Stream time going back by more than a second (a restarted source) starts over.
// The muxer lines ("muxer <- ... dts_time:12.6") give the stream time of the first packet written, which MP4 output
// counts as its time zero. A fragmented MP4 relay read over HTTP (the NVR's, CamWall's) sends each fragment when the
// next packet arrives, so even its fastest packet waited one frame: with HttpInput set, that frame is taken off.
using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CamWall
{
    public class StreamClock
    {
        static readonly Regex DemuxRx = new Regex(@"demuxer\+ffmpeg -> .*?type:video .*?pkt_pts_time:(-?[0-9.]+)(?:.*?duration_time:([0-9.]+))?", RegexOptions.CultureInvariant);
        static readonly Regex MuxRx = new Regex(@"muxer <- .*?dts_time:(-?[0-9.]+)", RegexOptions.CultureInvariant);
        static readonly Regex LevelRx = new Regex(@"^((?:\[[^\]]*\] )*)\[(trace|debug|verbose|info|warning|error|fatal|panic)\] ", RegexOptions.CultureInvariant);

        const int Buckets = 10;              // one-second buckets of the smallest offset
        readonly double[] bucketMin = new double[Buckets];
        readonly long[] bucketSec = new long[Buckets];
        double lastPts = double.NaN;
        readonly object gate = new object();

        public double FirstMuxDts = double.NaN;   // stream time (s) of the first video packet the muxer took
        public long Packets;                      // demuxed video packets seen
        public bool HttpInput;                    // the input is read over HTTP (an MP4 relay there held each packet)
        volatile bool mp4Input;

        public StreamClock() { Reset(); }

        public void Reset()
        {
            lock (gate)
            {
                for (int i = 0; i < Buckets; i++) { bucketMin[i] = double.NaN; bucketSec[i] = long.MinValue; }
                lastPts = double.NaN; FirstMuxDts = double.NaN; Packets = 0;
            }
            mp4Input = false;
        }

        // One stderr line of an ffmpeg started with -debug_ts. True if it was a -debug_ts line (not for the error log).
        public bool Feed(string line, long nowMs)
        {
            if (line == null) return false;
            if (line.StartsWith("Input #", StringComparison.Ordinal)) { mp4Input = line.Contains(" mov,"); return false; }
            if (line.IndexOf("demuxer+ffmpeg -> ", StringComparison.Ordinal) >= 0)
            {
                var m = DemuxRx.Match(line);
                double pts, dur;
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out pts))
                {
                    if (HttpInput && mp4Input && double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out dur) && dur < 1)
                        nowMs -= (long)Math.Round(dur * 1000);   // it waited for the next packet at the relay
                    Add(nowMs, pts);
                }
                return true;
            }
            if (line.IndexOf("muxer <- ", StringComparison.Ordinal) >= 0)
            {
                // video output streams are "vost#..." (ffmpeg 7 and later) or say "type:video" (ffmpeg 6)
                if (double.IsNaN(FirstMuxDts) && (line.Contains("vost#") || line.Contains("type:video")))
                {
                    var m = MuxRx.Match(line);
                    double dts;
                    if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out dts)) FirstMuxDts = dts;
                }
                return true;
            }
            return IsDebugTs(line);
        }

        // The other -debug_ts lines (demuxer, decoder, filter, encoder stages).
        public static bool IsDebugTs(string line)
        {
            return line.Contains("demuxer -> ") || line.Contains("demuxer+tsfixup -> ") || line.Contains("decoder -> ") || line.Contains("filter -> ") ||
                   line.Contains("filter_raw -> ") || line.Contains("encoder <- ") || line.Contains("encoder -> ") || line.Contains("muxer <- ");
        }

        // A line from ffmpeg run with "-loglevel level+...": its level ("info", "error"...) and the line without the tag.
        // Lines without a tag (continuations) get "".
        public static string Level(string line, out string rest)
        {
            var m = LevelRx.Match(line ?? "");
            if (!m.Success) { rest = line; return ""; }
            rest = m.Groups[1].Value + line.Substring(m.Length);
            return m.Groups[2].Value;
        }

        public void Add(long arrivalMs, double ptsSec)
        {
            double ptsMs = ptsSec * 1000, off = arrivalMs - ptsMs;
            long sec = arrivalMs / 1000;
            lock (gate)
            {
                if (!double.IsNaN(lastPts) && ptsMs < lastPts - 1000)
                    for (int i = 0; i < Buckets; i++) { bucketMin[i] = double.NaN; bucketSec[i] = long.MinValue; }
                lastPts = ptsMs;
                Packets++;
                int b = (int)(sec % Buckets);
                if (bucketSec[b] != sec) { bucketSec[b] = sec; bucketMin[b] = off; }
                else if (off < bucketMin[b]) bucketMin[b] = off;
            }
        }

        // Arrival minus stream time (ms), the smallest in the last 10 seconds; NaN before the first packet.
        public double OffsetMs(long nowMs)
        {
            long sec = nowMs / 1000;
            double best = double.NaN;
            lock (gate)
                for (int i = 0; i < Buckets; i++)
                    if (bucketSec[i] > sec - Buckets && !double.IsNaN(bucketMin[i]) && (double.IsNaN(best) || bucketMin[i] < best)) best = bucketMin[i];
            return best;
        }

        public bool Known(long nowMs) { return !double.IsNaN(OffsetMs(nowMs)); }

        // When the picture with this stream time arrived (UTC ms); long.MinValue if not known yet.
        public long Utc(double ptsSec, long nowMs)
        {
            double off = OffsetMs(nowMs);
            return double.IsNaN(off) ? long.MinValue : (long)Math.Round(ptsSec * 1000 + off);
        }
    }
}
