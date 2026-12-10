// CamWall - deterministic self-test of the multi-channel rules (part of CamWall --selftest): which channels of a hub or
// NVR are empty slots (EmptyChannels), from made-up profile lists like the ones real devices report, and the wording of
// clock readings (Describe). Nothing is contacted. Prints a table and returns the number of failures.
using System;
using System.Collections.Generic;

namespace CamWall
{
    public static partial class Server
    {
        public static int ChannelSelfTest()
        {
            var rows = new List<string[]>();
            int fails = 0;
            Action<string, string, string> same = delegate(string scenario, string expect, string got)
            {
                bool pass = expect == got;
                if (!pass) fails++;
                rows.Add(new[] { scenario, expect, got ?? "(null)", pass ? "PASS" : "FAIL" });
            };
            Func<List<StreamInfo>, string> empty = delegate(List<StreamInfo> l)
            {
                var names = new List<string>();
                foreach (var kv in EmptyChannels(l)) names.Add(kv.Key);
                return names.Count == 0 ? "(none)" : string.Join(",", names);
            };

            // The tester's Reolink Home Hub Mini (firmware 3.3.0.609): E1 Pro ch0, E1 Pro ch1, slot ch2 empty but listed as
            // JPEG 896x512 with a placeholder snapshot that works, Video Doorbell ch4.
            var hub = new List<StreamInfo>();
            HubChannel(hub, "000", "H.264", 2560, 1440, 640, 360, true);
            HubChannel(hub, "001", "H.264", 2560, 1440, 640, 360, true);
            HubChannel(hub, "002", "JPEG", 896, 512, 896, 512, true);
            HubChannel(hub, "004", "H.265", 2560, 1920, 640, 480, true);
            same("Reolink hub: empty slot listed as JPEG with a placeholder snapshot", "VideoSource_002", empty(hub));
            string why = null;
            foreach (var kv in EmptyChannels(hub)) why = kv.Value;
            same("Reolink hub: the reason names JPEG only", "True", (why != null && why.Contains("JPEG")).ToString());

            // The 2.2.1 case: the empty slot has no size and no working snapshot.
            var hub2 = new List<StreamInfo>();
            HubChannel(hub2, "000", "H.264", 2560, 1440, 640, 360, true);
            HubChannel(hub2, "002", "JPEG", 0, 0, 0, 0, false);
            same("Hub: empty slot without size or snapshot", "VideoSource_002", empty(hub2));

            // A real single JPEG-only camera stays.
            var jpegCam = new List<StreamInfo>();
            HubChannel(jpegCam, "000", "JPEG", 1280, 720, 640, 360, true);
            same("Single JPEG-only camera: kept", "(none)", empty(jpegCam));

            // A device whose channels are all JPEG: everything kept rather than nothing.
            var allJpeg = new List<StreamInfo>();
            HubChannel(allJpeg, "000", "JPEG", 1280, 720, 640, 360, true);
            HubChannel(allJpeg, "001", "JPEG", 1280, 720, 640, 360, true);
            same("Multi-channel device, all channels JPEG: kept", "(none)", empty(allJpeg));

            // A channel with an H.264 main stream and a JPEG snapshot profile is a camera.
            var mixed = new List<StreamInfo>();
            HubChannel(mixed, "000", "H.264", 1920, 1080, 640, 360, true);
            HubChannel(mixed, "001", "H.264", 1920, 1080, 640, 360, true);
            mixed.Add(new StreamInfo { Key = "p001j", Name = "jpeg", Encoding = "JPEG", Width = 640, Height = 360, Source = "VideoSource_001" });
            same("NVR: channel with H.264 and an extra JPEG profile: kept", "(none)", empty(mixed));

            // MPEG4 is video too.
            var mpeg4 = new List<StreamInfo>();
            HubChannel(mpeg4, "000", "H.264", 1920, 1080, 640, 360, true);
            HubChannel(mpeg4, "001", "MPEG4", 704, 576, 352, 288, true);
            same("NVR: an MPEG4 channel is a camera", "(none)", empty(mpeg4));

            // 2.2.4: the Reolink hub's own channel list (GetChannelstatus), as the B60 hub answered on 2026-12-09:
            // ch0 Garage, ch1 Kitchen, ch2 "Side Patio" (battery camera, asleep), ch3 empty, ch4 Front door.
            string status = "[{\"cmd\":\"GetChannelstatus\",\"code\":0,\"value\":{\"count\":5,\"status\":[" +
                "{\"channel\":0,\"name\":\"Garage\",\"online\":1,\"sleep\":0,\"uid\":\"A1\",\"typeInfo\":\"E1 Pro\"}," +
                "{\"channel\":1,\"name\":\"Kitchen\",\"online\":1,\"sleep\":0,\"uid\":\"A2\"}," +
                "{\"channel\":2,\"name\":\"Side Patio\",\"online\":1,\"sleep\":1,\"uid\":\"A3\"}," +
                "{\"channel\":3,\"name\":\"\",\"online\":0,\"sleep\":0,\"uid\":\"\"}," +
                "{\"channel\":4,\"name\":\"Front door\",\"online\":1,\"sleep\":0,\"uid\":\"A5\"}]}}]";
            var hs = ParseChannelStatus(status);
            same("Hub status: channels parsed", "5", hs == null ? "null" : hs.Count.ToString());
            same("Hub status: ch2 asleep, has a camera", "True,True", hs == null ? "null" : hs[2].Asleep + "," + hs[2].HasCamera);
            same("Hub status: ch3 empty", "False", hs == null ? "null" : hs[3].HasCamera.ToString());
            same("Hub status: an error reply", "null", ParseChannelStatus("[{\"cmd\":\"GetChannelstatus\",\"code\":1,\"error\":{\"detail\":\"please login first\"}}]") == null ? "null" : "map");

            // Form 1 of the sleeping camera: H.264 sizes, snapshot failed; and ch3 listed as JPEG with a placeholder.
            var f1 = new Camera();
            HubChannel(f1.Streams, "000", "H.264", 2880, 1616, 896, 512, true);
            HubChannel(f1.Streams, "002", "H.264", 2880, 1616, 896, 512, false);
            HubChannel(f1.Streams, "003", "JPEG", 896, 512, 896, 512, true);
            HubChannel(f1.Streams, "004", "H.265", 2560, 1920, 640, 480, true);
            var keep1 = ApplyHubChannels(f1, hs, null);
            DropEmptyChannels(f1, null, keep1);
            same("Hub: asleep camera (H.264, no snapshot) kept, empty slot left out", "VideoSource_000,VideoSource_002,VideoSource_004", string.Join(",", SourcesOf(f1.Streams)));
            same("Hub: the asleep camera gets the hub's name", "Side Patio", HubName(f1, "VideoSource_002"));

            // Form 3: the sleeping camera listed as JPEG with no snapshot. The R1 rule alone would leave it out.
            var f3 = new Camera();
            HubChannel(f3.Streams, "000", "H.264", 2880, 1616, 896, 512, true);
            HubChannel(f3.Streams, "002", "JPEG", 0, 0, 0, 0, false);
            same("R1 rule alone: JPEG form left out", "VideoSource_002", empty(f3.Streams));
            DropEmptyChannels(f3, null, ApplyHubChannels(f3, hs, null));
            same("Hub: asleep camera in the JPEG form kept", "VideoSource_000,VideoSource_002", string.Join(",", SourcesOf(f3.Streams)));

            // Form 2: not listed by ONVIF at all. Made from another channel's Reolink addresses.
            var f2 = new Camera();
            f2.Streams.Add(new StreamInfo { Key = "Profile000_MainStream", Name = "MainStream", Encoding = "H.264", Width = 2880, Height = 1616, Source = "000", Rtsp = "rtsp://hub:554/Preview_01_main" });
            f2.Streams.Add(new StreamInfo { Key = "Profile001_SubStream", Name = "SubStream", Encoding = "H.264", Width = 896, Height = 512, Source = "000", Rtsp = "rtsp://hub:554/Preview_01_sub" });
            f2.Streams.Add(new StreamInfo { Key = "Profile040_MainStream", Name = "MainStream", Encoding = "H.265", Width = 2560, Height = 1920, Source = "004", Rtsp = "rtsp://hub:554/Preview_05_main" });
            DropEmptyChannels(f2, null, ApplyHubChannels(f2, hs, null));
            same("Hub: cameras ONVIF didn't list are added (Kitchen, Side Patio)", "000,004,001,002", string.Join(",", SourcesOf(f2.Streams)));
            string sub2 = null;
            foreach (var x in f2.Streams) if (x.Source == "002" && x.Name == "SubStream") sub2 = x.Rtsp;
            same("Hub: its address is the hub's for channel 3", "rtsp://hub:554/Preview_03_sub", sub2);

            // Channel numbers follow the video source, so they don't shift when a channel is missing.
            same("Channel number of source 004 with 002 missing", "5", ChannelNumber(new List<string> { "000", "001", "004" }, "004").ToString());
            same("Channel number of source 004 with 002 listed", "5", ChannelNumber(new List<string> { "000", "001", "002", "004" }, "004").ToString());
            same("Channel numbers already 1-based", "2", ChannelNumber(new List<string> { "VideoSource_1", "VideoSource_2" }, "VideoSource_2").ToString());
            same("Channel numbers without digits: list order", "2", ChannelNumber(new List<string> { "a", "b" }, "b").ToString());

            // Clock wording: ONVIF reads whole seconds, so "about".
            same("Clock: ONVIF on time", "on time (about +1.4 s)", Describe(1400, "onvif"));
            same("Clock: ONVIF local time, behind", "about 5 s behind", Describe(-5000, "onvif-local"));
            same("Clock: RTCP reading, exact", "on time (+120 ms)", Describe(120, "rtcp"));
            same("Clock: no method", "3 s ahead", Describe(3000));

            int w0 = 6, w1 = 8, w2 = 3;
            foreach (var r in rows) { w0 = Math.Max(w0, r[0].Length); w1 = Math.Max(w1, r[1].Length); w2 = Math.Max(w2, r[2].Length); }
            Console.WriteLine();
            Console.WriteLine("| " + "Channels and clocks".PadRight(w0) + " | " + "Expected".PadRight(w1) + " | " + "Got".PadRight(w2) + " | Result |");
            Console.WriteLine("|" + new string('-', w0 + 2) + "|" + new string('-', w1 + 2) + "|" + new string('-', w2 + 2) + "|--------|");
            foreach (var r in rows) Console.WriteLine("| " + r[0].PadRight(w0) + " | " + r[1].PadRight(w1) + " | " + r[2].PadRight(w2) + " | " + r[3].PadRight(6) + " |");
            Console.WriteLine();
            Console.WriteLine(rows.Count + " checks, " + fails + " failed");
            return fails;
        }

        // One channel as inspect builds it: a main and a sub profile of one video source, with snapshots when they work.
        static void HubChannel(List<StreamInfo> l, string ch, string enc, int mw, int mh, int sw, int sh, bool snap)
        {
            string src = "VideoSource_" + ch;
            l.Add(new StreamInfo { Key = "Profile" + ch + "_MainStream", Name = "MainStream", Encoding = enc, Width = mw, Height = mh, Source = src,
                                   Snapshot = snap ? "http://hub/snap?ch=" + ch : null, Rtsp = "rtsp://hub/ch" + ch + "/main" });
            l.Add(new StreamInfo { Key = "Profile" + ch + "_SubStream", Name = "SubStream", Encoding = enc, Width = sw, Height = sh, Source = src,
                                   Snapshot = snap ? "http://hub/snap?ch=" + ch : null, Rtsp = "rtsp://hub/ch" + ch + "/sub" });
        }
    }
}
