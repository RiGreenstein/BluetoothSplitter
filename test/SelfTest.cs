// End-to-end check: plays a tone on <source>, routes <source> -> <target> with the real Router, records <recorder>
// (the capture side of <target>, e.g. a virtual cable) and checks the tone arrives only while routing.
// Build + run: test\run.bat "Steam Streaming Speakers" "CABLE Input" "CABLE Output"
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace AndyAudio
{
    static class SelfTest
    {
        static Device Find(int flow, string part)
        {
            return Wasapi.Devices(flow).First(d => d.Name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        static int Main(string[] args)
        {
            Wasapi.timeBeginPeriod(1);
            var src = Find(Wasapi.Render, args[0]);
            var dst = Find(Wasapi.Render, args[1]);
            var rec = Find(Wasapi.Capture, args[2]);
            Console.WriteLine("source {0} -> target {1}, recording {2}", src.Name, dst.Name, rec.Name);
            double off = Measure(src, dst, rec, false);
            double on = Measure(src, dst, rec, true);
            Console.WriteLine("level without routing {0:F4}, with routing {1:F4} (tone RMS ~0.354)", off, on);
            bool pass = on > 0.2 && off < 0.01;
            Console.WriteLine(pass ? "PASS" : "FAIL");
            return pass ? 0 : 1;
        }

        static double Measure(Device src, Device dst, Device rec, bool route)
        {
            var router = new Router();
            router.OnStatus = s => Console.WriteLine("  router: " + s);
            if (route) router.Start(src.Id, new List<Device> { dst });
            var tone = new Thread(() => Tone(src.Id, 3000));
            tone.Start();
            double rms = Record(rec.Id, 3000);
            tone.Join();
            router.Stop();
            return rms;
        }

        static void Tone(string id, int ms)
        {
            var c = Wasapi.Client(id);
            IntPtr fmt;
            c.GetMixFormat(out fmt);
            int rate = Marshal.ReadInt32(fmt, 4), ch = Marshal.ReadInt16(fmt, 2), bits = Marshal.ReadInt16(fmt, 14);
            if (bits != 32) throw new Exception("test expects a float mix format");
            c.Initialize(0, 0, 2000000, 0, fmt, IntPtr.Zero);
            uint size;
            c.GetBufferSize(out size);
            var r = Wasapi.Service<IAudioRenderClient>(c, Wasapi.IidRenderClient);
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
            Thread.Sleep(200);
            c.Stop();
        }

        static double Record(string id, int ms)
        {
            var c = Wasapi.Client(id);
            IntPtr fmt;
            c.GetMixFormat(out fmt);
            int rate = Marshal.ReadInt32(fmt, 4), ch = Marshal.ReadInt16(fmt, 2), bits = Marshal.ReadInt16(fmt, 14);
            if (bits != 32) throw new Exception("test expects a float mix format");
            c.Initialize(0, 0, 2000000, 0, fmt, IntPtr.Zero);
            var cc = Wasapi.Service<IAudioCaptureClient>(c, Wasapi.IidCaptureClient);
            c.Start();
            double sum = 0;
            long count = 0, seen = 0, skip = rate / 2; // ignore the first 0.5 s while everything starts
            var end = DateTime.Now.AddMilliseconds(ms);
            while (DateTime.Now < end)
            {
                Thread.Sleep(5);
                uint n;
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
                        if (seen > skip) { sum += buf[i * ch] * buf[i * ch]; count++; }
                    cc.ReleaseBuffer(frames);
                    cc.GetNextPacketSize(out n);
                }
            }
            c.Stop();
            return count == 0 ? 0 : Math.Sqrt(sum / count);
        }
    }
}
