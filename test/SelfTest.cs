// End-to-end check: plays a tone on <source>, routes <source> -> <target> with the real Router, captures what Windows
// sends to both devices and checks level, volume, delay, and that the added latency is the same every time (= speakers in sync).
// Also checks the source takeover (switch Windows' output + mute, then restore).
// With a second target it also checks the two stay in step with each other while playing.
// Build + run: test\run.bat "<source output>" "<target output>" ["<second target>"]  (use outputs nobody listens to)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace AndyAudio
{
    static class SelfTest
    {
        static bool ok = true;

        static Device Find(int flow, string part)
        {
            return Wasapi.Devices(flow).First(d => d.Name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        static void Check(string what, bool pass)
        {
            Console.WriteLine((pass ? "  ok   " : "  FAIL ") + what);
            ok &= pass;
        }

        static int Main(string[] args)
        {
            Wasapi.timeBeginPeriod(1);
            if (args[0] == "--tone") // helper mode: just play the test tone (run as a separate program, see AppCaptureCheck)
            {
                Tone(Find(Wasapi.Render, args[1]).Id, 2500, new ManualResetEvent(true));
                return 0;
            }
            // These checks play their tone from this program, which app capture leaves out on purpose: use device capture.
            Router.ForceDeviceCapture = true;
            var src = Find(Wasapi.Render, args[0]);
            var dst = Find(Wasapi.Render, args[1]);
            Console.WriteLine("source {0} -> target {1}", src.Name, dst.Name);

            double rms, at;
            Measure(src, null, dst, out rms, out at);
            Check(string.Format("nothing arrives without routing (level {0:F4})", rms), rms < 0.01);

            var lat = new List<double>();
            for (int i = 0; i < 3; i++)
            {
                Measure(src, dst, dst, out rms, out at);
                lat.Add(at);
                Check(string.Format("tone arrives at full level ({0:F4}, expect 0.354), latency {1:F0} ms", rms, at), rms > 0.33);
            }
            Check(string.Format("latency repeatable run to run (spread {0:F0} ms, under 20 is inaudible)", lat.Max() - lat.Min()), lat.Max() - lat.Min() < 20);

            dst.Volume = 50;
            dst.Delay = 200;
            Measure(src, dst, dst, out rms, out at);
            Check(string.Format("volume 50% -> level {0:F4} (expect 0.088)", rms), Math.Abs(rms - 0.0884) < 0.01);
            Check(string.Format("delay 200 ms -> latency {0:F0} ms (expect {1:F0})", at, lat.Average() + 200),
                  Math.Abs(at - lat.Average() - 200) < 20);
            dst.Volume = 100;
            dst.Delay = 0;

            if (args.Length > 2) SyncCheck(src, dst, Find(Wasapi.Render, args[2]));

            // A spare output left at low volume used to make every speaker quiet (the capture is scaled by its volume).
            float level0;
            Guid none0 = Guid.Empty;
            Wasapi.Volume(src.Id).GetMasterVolumeLevelScalar(out level0);
            Wasapi.Volume(src.Id).SetMasterVolumeLevelScalar(0.05f, ref none0);
            var low = new Takeover(src.Id);
            Measure(src, dst, dst, out rms, out at);
            low.Undo();
            float levelAfter;
            Wasapi.Volume(src.Id).GetMasterVolumeLevelScalar(out levelAfter);
            Wasapi.Volume(src.Id).SetMasterVolumeLevelScalar(level0, ref none0);
            Check(string.Format("spare output at 5% volume: speakers still get full level ({0:F4})", rms), rms > 0.33);
            Check(string.Format("spare output volume put back afterwards ({0:F2})", levelAfter), Math.Abs(levelAfter - 0.05f) < 0.01);

            string before = Wasapi.DefaultId(Wasapi.Render);
            bool muteBefore = Muted(src.Id);
            var t = new Takeover(src.Id);
            Check("takeover: Windows plays to the source", Wasapi.DefaultId(Wasapi.Render) == src.Id);
            Check("takeover: source muted", Muted(src.Id));
            float level;
            Wasapi.Volume(src.Id).GetMasterVolumeLevelScalar(out level);
            Key(0xAF); // volume up: Windows unmutes the output it changes; AndyAudio must mute it again
            Thread.Sleep(300);
            Check("takeover: still muted after a volume key press", Muted(src.Id));
            Guid none = Guid.Empty;
            Wasapi.Volume(src.Id).SetMasterVolumeLevelScalar(level, ref none); // put the level back exactly
            t.Undo();
            Check("undo: Windows output restored", Wasapi.DefaultId(Wasapi.Render) == before);
            Check("undo: mute restored", Muted(src.Id) == muteBefore);

            // Windows already set to the spare when starting: Stop must not leave it there (that is silence).
            Wasapi.SetDefault(src.Id);
            var stuck = new Takeover(src.Id, dst.Id);
            stuck.Undo();
            Check("spare was already Windows' output: Stop moves Windows to a speaker instead", Wasapi.DefaultId(Wasapi.Render) == dst.Id);
            Wasapi.SetDefault(before);

            Router.ForceDeviceCapture = false;
            AppCaptureCheck(src, dst);

            Console.WriteLine(ok ? "PASS" : "FAIL");
            return ok ? 0 : 1;
        }

        // Routes src to A and B, plays five tone bursts, and checks the gap between A and B is the same for every burst.
        static void SyncCheck(Device src, Device A, Device B)
        {
            var r = new Router();
            r.Start(src.Id, new List<Device> { A, B });
            Thread.Sleep(300);
            List<double> ea = null, eb = null;
            var ta = new Thread(() => ea = Edges(A.Id, 7500));
            var tb = new Thread(() => eb = Edges(B.Id, 7500));
            ta.Start();
            tb.Start();
            Thread.Sleep(200);
            Bursts(src.Id, 5);
            ta.Join();
            tb.Join();
            r.Stop();
            // pair each burst on A with the nearest one on B (bursts are 1 s apart, device offsets well under 0.5 s)
            var gaps = ea.Where(x => eb.Count > 0).Select(x => eb.OrderBy(y => Math.Abs(y - x)).First() - x).Where(g => Math.Abs(g) < 500).ToList();
            Check(string.Format("{0} and {1} stay in step: gaps {2} ms (first burst is still settling; the fixed part is the devices' own delay)", A.Name, B.Name,
                  string.Join(" ", gaps.Select(g => g.ToString("F1")))), gaps.Count >= 4 && gaps.Skip(1).Max() - gaps.Skip(1).Min() < 3);
        }
        static void Bursts(string id, int count) { // 200 ms tone, 800 ms silence
    var c = Wasapi.Client(id); IntPtr f; c.GetMixFormat(out f); int rate = Marshal.ReadInt32(f, 4), ch = Marshal.ReadInt16(f, 2);
    c.Initialize(0,0,2000000,0,f,IntPtr.Zero); uint size; c.GetBufferSize(out size); var rc = Wasapi.Service<IAudioRenderClient>(c, Wasapi.IidRenderClient); c.Start();
    long t = 0, total = (long)rate * count;
    while (t < total) { uint pad; c.GetCurrentPadding(out pad); int n = (int)Math.Min(size - pad, total - t); if (n > 0) { var b = new float[n*ch]; for (int i = 0; i < n; i++) { long s = (t + i) % rate; float v = s < rate / 5 ? 0.5f * (float)Math.Sin(2*Math.PI*440*s/rate) : 0; for (int k = 0; k < ch; k++) b[i*ch+k] = v; } IntPtr p; rc.GetBuffer((uint)n, out p); Marshal.Copy(b,0,p,b.Length); rc.ReleaseBuffer((uint)n,0); t += n; } Thread.Sleep(5); }
    Thread.Sleep(400); c.Stop();
  }
        static List<double> Edges(string id, int ms) { // rising edges of loud audio in the device's loopback, as QPC ms
    var c = Wasapi.Client(id); IntPtr f; c.GetMixFormat(out f); int rate = Marshal.ReadInt32(f, 4), ch = Marshal.ReadInt16(f, 2);
    c.Initialize(0, Wasapi.Loopback, 2000000, 0, f, IntPtr.Zero); var cc = Wasapi.Service<IAudioCaptureClient>(c, Wasapi.IidCaptureClient); c.Start();
    var edges = new List<double>(); double lastLoud = -1e9; var end = DateTime.Now.AddMilliseconds(ms);
    while (DateTime.Now < end) { Thread.Sleep(3); uint n; cc.GetNextPacketSize(out n); while (n > 0) { IntPtr p; uint fr, fl; ulong x, q; cc.GetBuffer(out p, out fr, out fl, out x, out q); var b = new float[fr*ch]; if ((fl & 2) == 0) Marshal.Copy(p, b, 0, b.Length);
      for (int i = 0; i < fr; i++) if (Math.Abs(b[i*ch]) > 0.03) { double tm = q / 10000.0 + i * 1000.0 / rate; if (tm - lastLoud > 300) edges.Add(tm); lastLoud = tm; }
      cc.ReleaseBuffer(fr); cc.GetNextPacketSize(out n); } }
    c.Stop(); return edges;
  }

        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, int flags, IntPtr extra);
        static void Key(byte vk) { keybd_event(vk, 0, 0, IntPtr.Zero); keybd_event(vk, 0, 2, IntPtr.Zero); }

        // The real setup: spare output muted by Takeover, sound coming from another program, captured from the apps.
        // Some audio drivers silence device capture while the device is muted; app capture must not care about the
        // spare's mute or volume, and the spare's volume must work as the master volume.
        static void AppCaptureCheck(Device src, Device dst)
        {
            var take = new Takeover(src.Id);
            var router = new Router();
            router.Start(src.Id, new List<Device> { dst });
            Thread.Sleep(400);
            Check("captures from the apps, not the device (" + router.Mode + ")", router.Mode == "apps");
            double rms = ExternalTone(src, dst);
            Check(string.Format("muted spare: another program's sound reaches the speaker at full level ({0:F4})", rms), rms > 0.33);

            var vol = Wasapi.Volume(src.Id);
            Guid none = Guid.Empty;
            vol.SetMasterVolumeLevelScalar(0.5f, ref none); // what a volume key press does
            Thread.Sleep(400);
            double want = 0.3536 * Wasapi.Gain(vol);
            rms = ExternalTone(src, dst);
            Check(string.Format("Windows volume at 50% works as master volume: level {0:F4} (expect {1:F4})", rms, want), Math.Abs(rms - want) < 0.02 && want < 0.3);
            Check("spare still muted after the volume change", Muted(src.Id));
            router.Stop();
            take.Undo();
        }

        // Starts this exe again through WMI (so it is not our child: our own process tree is excluded from app capture)
        // to play the tone into src, and returns the level Windows sends to dst.
        static double ExternalTone(Device src, Device dst)
        {
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            new System.Management.ManagementClass("Win32_Process").InvokeMethod("Create",
                new object[] { "\"" + exe + "\" --tone \"" + src.Name + "\"", null, null, 0 });
            double rms, at;
            Record(dst.Id, true, 3000, null, out rms, out at);
            return rms;
        }

        static bool Muted(string id)
        {
            bool m;
            Wasapi.Volume(id).GetMute(out m);
            return m;
        }

        // Plays a 2.5 s tone into src (optionally routed to dst) and records rec. rms over the steady part; at = how long
        // after the tone shows up in src's own output (loopback) it shows up on rec, from Windows' sample timestamps.
        static void Measure(Device src, Device dst, Device rec, out double rms, out double at)
        {
            var router = new Router();
            if (dst != null)
            {
                router.Start(src.Id, new List<Device> { dst });
                Thread.Sleep(300); // let it open the devices
            }
            double srcRms = 0, srcAt = 0;
            var go = new ManualResetEvent(false);
            var loop = new Thread(() => Record(src.Id, true, 3000, null, out srcRms, out srcAt));
            var tone = new Thread(() => Tone(src.Id, 2500, go));
            loop.Start();
            tone.Start();
            double recAt;
            Record(rec.Id, true, 3000, go, out rms, out recAt);
            tone.Join();
            loop.Join();
            router.Stop();
            at = recAt - srcAt;
        }
        static void Tone(string id, int ms, ManualResetEvent go)
        {
            var c = Wasapi.Client(id);
            IntPtr fmt;
            c.GetMixFormat(out fmt);
            int rate = Marshal.ReadInt32(fmt, 4), ch = Marshal.ReadInt16(fmt, 2);
            c.Initialize(0, 0, 2000000, 0, fmt, IntPtr.Zero);
            uint size;
            c.GetBufferSize(out size);
            var r = Wasapi.Service<IAudioRenderClient>(c, Wasapi.IidRenderClient);
            go.WaitOne();
            c.Start();
            long t = 0, total = (long)rate * ms / 1000;
            while (t < total)
            {
                uint pad;
                c.GetCurrentPadding(out pad);
                int n = (int)Math.Min(size - pad, total - t);
                if (n > 0)
                {
                    var buf = new float[n * ch];
                    for (int i = 0; i < n; i++)
                        for (int k = 0; k < ch; k++) buf[i * ch + k] = 0.5f * (float)Math.Sin(2 * Math.PI * 440 * (t + i) / rate);
                    IntPtr p;
                    r.GetBuffer((uint)n, out p);
                    Marshal.Copy(buf, 0, p, buf.Length);
                    r.ReleaseBuffer((uint)n, 0);
                    t += n;
                }
                Thread.Sleep(5);
            }
            Thread.Sleep(300);
            c.Stop();
        }

        static void Record(string id, bool loopback, int ms, ManualResetEvent go, out double rms, out double at)
        {
            var c = Wasapi.Client(id);
            IntPtr fmt;
            c.GetMixFormat(out fmt);
            int rate = Marshal.ReadInt32(fmt, 4), ch = Marshal.ReadInt16(fmt, 2);
            c.Initialize(0, loopback ? Wasapi.Loopback : 0, 2000000, 0, fmt, IntPtr.Zero);
            var cc = Wasapi.Service<IAudioCaptureClient>(c, Wasapi.IidCaptureClient);
            c.Start();
            Thread.Sleep(100);
            uint n;
            for (cc.GetNextPacketSize(out n); n > 0; cc.GetNextPacketSize(out n)) // drop anything recorded before the tone
            {
                IntPtr p; uint frames, flags; ulong a, q;
                cc.GetBuffer(out p, out frames, out flags, out a, out q);
                cc.ReleaseBuffer(frames);
            }
            if (go != null) go.Set();
            var start = DateTime.Now;
            double sum = 0;
            long count = 0, seen = 0;
            double onset = -1;
            long from = rate * 7 / 10, to = rate * 2;  // steady part: 0.7 s .. 2 s after the tone starts
            while ((DateTime.Now - start).TotalMilliseconds < ms)
            {
                Thread.Sleep(5);
                cc.GetNextPacketSize(out n);
                while (n > 0)
                {
                    IntPtr p;
                    uint frames, flags;
                    ulong a, b;
                    cc.GetBuffer(out p, out frames, out flags, out a, out b);
                    var buf = new float[frames * ch];
                    if ((flags & 2) == 0) Marshal.Copy(p, buf, 0, buf.Length);
                    for (int i = 0; i < frames; i++, seen++)
                    {
                        float x = buf[i * ch];
                        if (onset < 0 && Math.Abs(x) > 0.03) onset = b / 10000.0 + i * 1000.0 / rate; // b: QPC time of the packet, 100 ns units
                        if (seen >= from && seen < to) { sum += x * x; count++; }
                    }
                    cc.ReleaseBuffer(frames);
                    cc.GetNextPacketSize(out n);
                }
            }
            c.Stop();
            rms = count == 0 ? 0 : Math.Sqrt(sum / count);
            at = onset;
        }
    }
}
