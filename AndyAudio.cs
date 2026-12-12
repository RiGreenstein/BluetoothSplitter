// AndyAudio (Bluetooth audio splitter): plays the PC's sound on several output devices at once, in sync.
// While running, Windows plays into a spare "source" device that AndyAudio mutes; AndyAudio captures it (WASAPI loopback,
// which ignores mute) and writes the same copy to every chosen speaker, so they all get the same delay.
// Written for the C# 5 compiler that ships with Windows (.NET Framework 4.x), so no newer syntax.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AndyAudio
{
    class Device
    {
        public string Id, Name;
        public bool Checked;                         // UI state, kept across "Refresh devices"
        public volatile int Volume = 100, Delay = 0; // read live by the audio thread
        // A squared curve sounds closer to even steps of loudness than a straight line.
        public float Gain { get { float v = Volume / 100f; return v * v; } }
        public override string ToString() { return Name; }
    }

    static class Wasapi
    {
        public const int Render = 0, Capture = 1;
        const int Active = 1, ConsoleRole = 0, Multimedia = 1, ClsctxAll = 23;
        public const int Loopback = 0x00020000, AutoConvertPcm = unchecked((int)0x80000000), SrcDefaultQuality = 0x08000000;
        static readonly Guid IidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        static readonly Guid IidEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
        public static readonly Guid IidCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        public static readonly Guid IidRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        public static readonly Guid IidAudioClock = new Guid("CD63314F-3FBA-4a1b-812C-EF96358728E7");
        static PropKey FriendlyName = new PropKey { Fmt = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 14 };

        static IMMDeviceEnumerator Enumerator() { return (IMMDeviceEnumerator)new MMDeviceEnumerator(); }

        public static List<Device> Devices(int flow)
        {
            var list = new List<Device>();
            IMMDeviceCollection col;
            Enumerator().EnumAudioEndpoints(flow, Active, out col);
            int n;
            col.GetCount(out n);
            for (int i = 0; i < n; i++)
            {
                IMMDevice d;
                col.Item(i, out d);
                string id;
                d.GetId(out id);
                IPropertyStore props;
                d.OpenPropertyStore(0, out props);
                PropVariant v;
                props.GetValue(ref FriendlyName, out v);
                list.Add(new Device { Id = id, Name = Marshal.PtrToStringUni(v.Ptr) ?? id });
                PropVariantClear(ref v);
            }
            return list.OrderBy(x => x.Name).ToList();
        }

        public static string DefaultId(int flow)
        {
            IMMDevice d;
            Enumerator().GetDefaultAudioEndpoint(flow, Multimedia, out d);
            string id;
            d.GetId(out id);
            return id;
        }

        // Undocumented but stable since Windows 7 (the same call the Windows sound settings and EarTrumpet use).
        public static void SetDefault(string id)
        {
            var p = (IPolicyConfig)new PolicyConfigClient();
            p.SetDefaultEndpoint(id, ConsoleRole);
            p.SetDefaultEndpoint(id, Multimedia);
        }

        static object Activate(string id, Guid iid)
        {
            IMMDevice d;
            Enumerator().GetDevice(id, out d);
            object o;
            d.Activate(ref iid, ClsctxAll, IntPtr.Zero, out o);
            return o;
        }

        public static IAudioClient Client(string id) { return (IAudioClient)Activate(id, IidAudioClient); }
        public static IAudioEndpointVolume Volume(string id) { return (IAudioEndpointVolume)Activate(id, IidEndpointVolume); }

        public static T Service<T>(IAudioClient c, Guid iid)
        {
            object o;
            c.GetService(ref iid, out o);
            return (T)o;
        }

        // Captures what every other program plays, tapped before any device's volume, mute or driver processing, so it
        // still works on PCs whose audio driver silences device capture while the device is muted (some Realtek and
        // Intel drivers). Our own output is excluded, so nothing feeds back. Needs Windows 10 version 2004 or later.
        public static IAudioClient AppCapture(out IntPtr fmt)
        {
            fmt = IntPtr.Zero;
            IntPtr blob = Marshal.AllocHGlobal(12), pv = Marshal.AllocHGlobal(24);
            try
            {
                Marshal.WriteInt32(blob, 0, 1); // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                Marshal.WriteInt32(blob, 4, Process.GetCurrentProcess().Id);
                Marshal.WriteInt32(blob, 8, 1); // PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE
                for (int i = 0; i < 24; i++) Marshal.WriteByte(pv, i, 0);
                Marshal.WriteInt16(pv, 0, 65); // PROPVARIANT VT_BLOB: size, then pointer
                Marshal.WriteInt32(pv, 8, 12);
                Marshal.WriteIntPtr(pv, 8 + IntPtr.Size, blob);
                var done = new ActivationDone();
                IActivateAudioInterfaceAsyncOperation op;
                ActivateAudioInterfaceAsync("VAD\\Process_Loopback", IidAudioClient, pv, done, out op);
                if (!done.Event.WaitOne(3000)) throw new TimeoutException();
                int hr;
                object o;
                op.GetActivateResult(out hr, out o);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                var client = (IAudioClient)o;
                // This capture has no format of its own: ask for 48 kHz stereo 32-bit float (a plain WAVEFORMATEX).
                fmt = Marshal.AllocCoTaskMem(18);
                Marshal.WriteInt16(fmt, 0, 3);
                Marshal.WriteInt16(fmt, 2, 2);
                Marshal.WriteInt32(fmt, 4, 48000);
                Marshal.WriteInt32(fmt, 8, 48000 * 8);
                Marshal.WriteInt16(fmt, 12, 8);
                Marshal.WriteInt16(fmt, 14, 32);
                Marshal.WriteInt16(fmt, 16, 0);
                client.Initialize(0, Loopback | AutoConvertPcm | SrcDefaultQuality, 2000000, 0, fmt, IntPtr.Zero);
                return client;
            }
            catch (Exception)
            {
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                fmt = IntPtr.Zero;
                throw;
            }
            finally
            {
                Marshal.FreeHGlobal(blob);
                Marshal.FreeHGlobal(pv);
            }
        }

        // How much Windows would attenuate this output at its current volume setting (1 = full).
        public static float Gain(IAudioEndpointVolume v)
        {
            float scalar, db;
            v.GetMasterVolumeLevelScalar(out scalar);
            if (scalar <= 0) return 0;
            v.GetMasterVolumeLevel(out db);
            return (float)Math.Pow(10, db / 20);
        }

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, [MarshalAs(UnmanagedType.LPStruct)] Guid iid,
            IntPtr activationParams, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);
        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant v);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] public static extern void Copy(IntPtr dst, IntPtr src, IntPtr bytes);
        [DllImport("winmm.dll")] public static extern int timeBeginPeriod(int ms);
    }

    // Points Windows at the source device and keeps it muted; Undo puts both back.
    class Takeover
    {
        readonly string source, oldDefault, restoreTo;
        readonly bool oldMute;
        readonly float oldLevel;
        readonly MuteGuard guard;
        IAudioEndpointVolume vol;

        // fallbackId: where Windows should play afterwards if it was already set to the source when we started
        // (otherwise Stop would leave Windows playing into a silent spare output).
        public Takeover(string sourceId, string fallbackId = null)
        {
            source = sourceId;
            oldDefault = Wasapi.DefaultId(Wasapi.Render);
            restoreTo = oldDefault != source ? oldDefault : fallbackId;
            vol = Wasapi.Volume(sourceId);
            vol.GetMute(out oldMute);
            Guid g = Guid.Empty;
            vol.SetMute(true, ref g); // mute first so nothing blares out of it when Windows switches over
            // Its volume is Windows' volume while we run, and acts as the master volume for the speakers (see MuteGuard).
            // Start at 100% (it is muted) so a spare output left at 30% or 0% doesn't make every speaker quiet or silent.
            vol.GetMasterVolumeLevelScalar(out oldLevel);
            vol.SetMasterVolumeLevelScalar(1f, ref g);
            Router.Master = 1;
            // It is now Windows' output, so the volume keys and taskbar slider act on it, and Windows unmutes an output
            // whenever its volume is changed. The guard re-mutes it at once and passes the new volume on as the master.
            guard = new MuteGuard(sourceId);
            vol.RegisterControlChangeNotify(guard);
            if (oldDefault != source) Wasapi.SetDefault(source);
        }

        public void Undo()
        {
            if (vol == null) return;
            try { vol.UnregisterControlChangeNotify(guard); } catch (Exception) { }
            try
            {
                // Only switch back if the user hasn't picked another output themselves meanwhile.
                if (restoreTo != null && Wasapi.DefaultId(Wasapi.Render) == source) Wasapi.SetDefault(restoreTo);
            }
            catch (Exception) { } // old device gone (e.g. speaker switched off): Windows picks one itself
            try
            {
                Guid g = Guid.Empty;
                vol.SetMasterVolumeLevelScalar(oldLevel, ref g); // volume back down before it can make a sound again
                vol.SetMute(oldMute, ref g);
            }
            catch (Exception) { }
            vol = null;
            Router.Master = 1;
        }
    }

    // Called by Windows (on its own thread) whenever the borrowed output's volume or mute changes.
    public class MuteGuard : IAudioEndpointVolumeCallback
    {
        readonly string id;
        public MuteGuard(string deviceId) { id = deviceId; }

        public int OnNotify(IntPtr data)
        {
            // Don't call back into Windows from inside its notification: do the work from a pool thread.
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var v = Wasapi.Volume(id);
                    bool muted;
                    v.GetMute(out muted);
                    Guid g = Guid.Empty;
                    if (!muted) v.SetMute(true, ref g);
                    Router.Master = Wasapi.Gain(v);
                }
                catch (Exception) { }
            });
            return 0;
        }
    }

    // Copies the source device's loopback stream to every output until stopped. All audio objects live on this one worker thread.
    class Router
    {
        volatile bool running;
        Thread thread;
        public Action<string> OnStatus = delegate { };
        public volatile float Level; // loudest captured sample since the UI last reset it: shows whether sound is arriving
        volatile Output[] live = new Output[0];
        long statPackets, statSilentPackets;
        float statPeak;
        string mode = "not started";
        public static bool ForceDeviceCapture = false; // tests only: use the old device capture
        public static volatile float Master = 1;  // Windows' volume while running, set by Takeover and MuteGuard
        static volatile bool masterApplies;
        // App capture ignores the spare output's volume, so we apply it; device capture already comes scaled by it.
        public static float MasterGain { get { return masterApplies ? Master : 1f; } }
        public string Mode { get { return mode; } }

        public string Info()
        {
            return string.Format("capture ({3}): packets {0}, flagged silent {1}, loudest sample ever {2:F3}, master volume {4:F2}\r\n",
                       statPackets, statSilentPackets, statPeak, mode, MasterGain) +
                   string.Join("\r\n", live.Select(o => "  " + o.Info()));
        }
        public bool Running { get { return running; } }

        public void Start(string sourceId, List<Device> outputs)
        {
            running = true;
            thread = new Thread(() => Loop(sourceId, outputs)) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            if (thread != null) thread.Join();
        }

        void Loop(string sourceId, List<Device> devices)
        {
            var outs = new List<Output>();
            IAudioClient cap = null;
            IntPtr fmt = IntPtr.Zero;
            string end = "Stopped.";
            try
            {
                string why = "forced";
                if (!ForceDeviceCapture)
                {
                    try { cap = Wasapi.AppCapture(out fmt); }
                    catch (Exception e) { why = e.Message.Trim(); }
                }
                masterApplies = cap != null;
                mode = cap != null ? "apps" : "device, because app capture failed: " + why;
                if (cap == null) // older Windows: capture the spare output itself (silent on drivers that mute it)
                {
                    cap = Wasapi.Client(sourceId);
                    cap.GetMixFormat(out fmt);
                    cap.Initialize(0, Wasapi.Loopback, 2000000, 0, fmt, IntPtr.Zero); // 200 ms capture buffer
                }
                var cc = Wasapi.Service<IAudioCaptureClient>(cap, Wasapi.IidCaptureClient);
                int channels = Marshal.ReadInt16(fmt, 2);
                bool isFloat = Marshal.ReadInt16(fmt, 14) == 32;
                var peek = new float[0];

                var failed = new List<string>();
                foreach (var d in devices)
                {
                    try { outs.Add(new Output(d, fmt)); }
                    catch (Exception e) { failed.Add(d.Name + " (" + e.Message.Trim() + ")"); }
                }
                if (outs.Count == 0) throw new Exception("could not open " + string.Join(", ", failed));
                live = outs.ToArray();
                statPackets = statSilentPackets = 0;
                statPeak = 0;
                cap.Start();
                OnStatus("Playing on " + string.Join(", ", outs.Select(o => o.Dev.Name)) +
                         (failed.Count > 0 ? ".  Could not open: " + string.Join(", ", failed) : ""));

                while (running)
                {
                    Thread.Sleep(2);
                    uint n;
                    cc.GetNextPacketSize(out n);
                    if (n == 0)
                        foreach (var o in outs)
                            try { o.KeepAlive(); } catch (Exception) { } // a vanished device is dealt with on the next Write
                    while (n > 0 && running)
                    {
                        IntPtr data;
                        uint frames, flags;
                        ulong pos, qpc;
                        cc.GetBuffer(out data, out frames, out flags, out pos, out qpc);
                        bool silent = (flags & 2) != 0;
                        statPackets++;
                        if (silent) statSilentPackets++;
                        if (!silent && isFloat)
                        {
                            int k = (int)frames * channels;
                            if (peek.Length < k) peek = new float[k];
                            Marshal.Copy(data, peek, 0, k);
                            float peak = Level;
                            for (int i = 0; i < k; i++) peak = Math.Max(peak, Math.Abs(peek[i]));
                            Level = peak;
                            statPeak = Math.Max(statPeak, peak);
                        }
                        for (int i = outs.Count - 1; i >= 0; i--)
                        {
                            try { outs[i].Write(data, (int)frames, silent, qpc); }
                            catch (Exception) // device turned off or disconnected: keep the others going
                            {
                                OnStatus("Lost " + outs[i].Dev.Name + ", still playing on the rest.");
                                outs[i].Dispose();
                                outs.RemoveAt(i);
                            }
                        }
                        cc.ReleaseBuffer(frames);
                        if (outs.Count == 0) throw new Exception("every output disconnected");
                        cc.GetNextPacketSize(out n);
                    }
                }
            }
            catch (Exception e)
            {
                end = "Stopped: " + e.Message.Trim();
            }
            foreach (var o in outs) o.Dispose();
            if (cap != null) try { cap.Stop(); } catch (Exception) { }
            if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
            running = false;
            OnStatus(end);
        }
    }

    // One speaker. Keeps its buffer filled to exactly BaseMs + its Delay, so every speaker plays each sample at the same moment.
    class Output : IDisposable
    {
        // Headroom against packet timing jitter; the same for every speaker, so it doesn't affect sync. It must exceed
        // KeepAlive's 22 ms plus the usual capture lag (~13 ms), so audio resuming after a gap never has to be trimmed.
        const int BaseMs = 40;
        public readonly Device Dev;
        readonly IAudioClient client;
        readonly IAudioRenderClient render;
        readonly int size, rate, channels, block;
        readonly bool isFloat;
        readonly IAudioClock clock;
        readonly double clockFreq;
        float[] inBuf = new float[0], outBuf = new float[0], hist; // hist: the last 3 source frames, for interpolating
        double phase;      // position of the next output sample between source frames
        double speed = 1;  // source frames used per frame played
        bool late;         // the last packet was dropped for being late
        long written;                    // frames handed to Windows, counted from the last restart
        double offset = double.MaxValue; // see Write
        double avgErr;
        int lastDelay = -1;
        // For "Copy info": what this speaker has been doing.
        long statPlayed, statSkipped, statSilence, statPackets, statJumps, statUntrusted, statDry, statLate, statEarly, statKept;
        bool idle; // we have been feeding it silence because no audio was arriving
        double statErr, statAge;
        int statFill;

        public string Info()
        {
            return string.Format("{0}: packets {1}, played {2}, skipped {3}, silence {4}, jumps {5} (ran dry {13}, late {14}, early {15}, kept alive {16}), clock rejected {6}, buffer {7}/{8}, err {9:F1} ms, age {10:F1} ms, speed {17:+0.00;-0.00}%, volume {11}%, delay {12}",
                Dev.Name, statPackets, statPlayed, statSkipped, statSilence, statJumps, statUntrusted, statFill, size, statErr, statAge, Dev.Volume, Dev.Delay,
                statDry, statLate, statEarly, statKept, (speed - 1) * 100);
        }

        public Output(Device d, IntPtr fmt)
        {
            Dev = d;
            channels = Marshal.ReadInt16(fmt, 2);
            rate = Marshal.ReadInt32(fmt, 4);
            block = Marshal.ReadInt16(fmt, 12);
            isFloat = Marshal.ReadInt16(fmt, 14) == 32; // shared-mode mix formats are 32-bit float
            hist = new float[3 * channels];
            client = Wasapi.Client(d.Id);
            // Windows converts the source's format (rate, channels) to whatever this device uses. 1 s buffer: room for the delay.
            client.Initialize(0, Wasapi.AutoConvertPcm | Wasapi.SrcDefaultQuality, 10000000, 0, fmt, IntPtr.Zero);
            uint s;
            client.GetBufferSize(out s);
            size = (int)s;
            render = Wasapi.Service<IAudioRenderClient>(client, Wasapi.IidRenderClient);
            clock = Wasapi.Service<IAudioClock>(client, Wasapi.IidAudioClock);
            ulong freq;
            clock.GetFrequency(out freq);
            clockFreq = freq;
            client.Start();
        }

        // Called while no captured audio is waiting. A speaker that runs completely dry can take a while to restart
        // (USB speakers: 250 ms measured), which clips the start of the next sound, so keep a little silence queued.
        public void KeepAlive()
        {
            uint p;
            double now;
            Fill(out p, out now); // keeps learning the device's own delay, so the jump when audio resumes lands exactly
            if (p >= rate * 12 / 1000) return;
            Silence(rate * 22 / 1000 - (int)p);
            idle = true;
            statKept++;
        }

        // Frames queued in this speaker right now. p is Windows' own count, which is always right but moves in 10 ms steps.
        double Fill(out uint p, out double now)
        {
            client.GetCurrentPadding(out p);
            ulong pos, posTime;
            clock.GetPosition(out pos, out posTime);
            now = Now();
            double played = (pos / clockFreq + (now - posTime) / 1e7) * rate; // frames played by now, smooth
            if (p == 0) // start, or this speaker ran dry: count afresh
            {
                written = (long)played;
                offset = double.MaxValue;
                return 0;
            }
            double ahead = written - played;
            offset = Math.Min(offset, ahead - p); // the device's own fixed pipeline delay (smallest gap seen)
            double fill = ahead - offset;
            // Some drivers report positions that stall or jump; trusting those would make us throw audio away for good.
            // Use the fine value only while it agrees with Windows' count.
            if (Math.Abs(fill - p) > rate * 0.015)
            {
                fill = p;
                offset = double.MaxValue;
                statUntrusted++;
            }
            return fill;
        }

        static double Now() { return Stopwatch.GetTimestamp() * 1e7 / Stopwatch.Frequency; } // 100 ns units, like Windows' audio timestamps

        // packetTime: when the source captured this packet. Each speaker is steered so a sample plays BaseMs + Delay after it
        // was captured; every speaker gets the same packets, so they play together.
        public void Write(IntPtr src, int n, bool silent, ulong packetTime)
        {
            uint p;
            double now;
            double fill = Fill(out p, out now);
            int delay = Dev.Delay;
            double age = packetTime == 0 ? 0 : (now - packetTime) / 1e4;
            age = Math.Max(0, Math.Min(30, age)); // bounded, so a capture timestamp that is not on our clock can't make us chase it
            statPackets++;
            statFill = (int)p;
            statAge = age;
            double err = age + fill * 1000 / rate - (BaseMs + delay); // ms: positive = this packet would play late
            int used = (int)p;
            // (a speaker that stalled is brought all the way back in step, not just under the 40 ms limit)
            if (p == 0 || idle || delay != lastDelay || Math.Abs(err) > 40 || (late && err > 10))
            {
                // start, audio arriving again after a gap, or new delay setting: jump straight there
                idle = false;
                int k = (int)Math.Round(Math.Abs(err) * rate / 1000);
                if (err < 0) used += Silence(Math.Min(k, size - used - n));
                else Skip(ref src, ref n, k);
                avgErr = 0;
                speed = 1;
                phase = 0;
                Array.Clear(hist, 0, hist.Length);
                late = err > 10;
                lastDelay = delay;
                statJumps++;
                if (p == 0) statDry++; else if (err > 40) statLate++; else if (err < -40) statEarly++;
            }
            else
            {
                // Clock drift: play a touch faster or slower (0.5% at most, far too little to hear). Dropping or repeating
                // samples instead clicks. Smoothed over half a second: a single reading is only good to a few ms.
                late = false;
                avgErr += (err - avgErr) * 0.02;
                speed = 1 + Math.Max(-0.005, Math.Min(0.005, avgErr * 0.0005));
            }
            statErr = err;
            Play(src, n, silent, size - used);
        }

        // Plays n source frames at the current speed, interpolating between samples (Catmull-Rom).
        void Play(IntPtr src, int n, bool silent, int room)
        {
            if (n <= 0) return;
            if (!isFloat) // shortcut: no volume or drift correction for non-float formats (Windows' mix formats are float); convert them if one ever shows up
            {
                Put(src, Math.Min(n, room), silent);
                return;
            }
            int ch = channels;
            int m = Math.Min(room, (int)Math.Ceiling((n - phase) / speed)); // output frames whose position falls inside this packet
            float gain = Dev.Gain * Router.MasterGain;
            if (inBuf.Length < (n + 3) * ch) inBuf = new float[(n + 3) * ch];
            Array.Copy(hist, 0, inBuf, 0, 3 * ch);
            if (silent) Array.Clear(inBuf, 3 * ch, n * ch);
            else Marshal.Copy(src, inBuf, 3 * ch, n * ch);
            Array.Copy(inBuf, n * ch, hist, 0, 3 * ch);
            double q = phase;
            phase = Math.Max(0, phase + m * speed - n);
            if (m <= 0) return;
            if (silent || gain <= 0)
            {
                Silence(m);
                return;
            }
            if (outBuf.Length < m * ch) outBuf = new float[m * ch];
            for (int j = 0; j < m; j++, q += speed)
            {
                int i = (int)q * ch;
                float x = (float)(q - (int)q);
                for (int c = 0; c < ch; c++, i++)
                {
                    float a = inBuf[i], b = inBuf[i + ch], d = inBuf[i + 2 * ch], e = inBuf[i + 3 * ch];
                    outBuf[j * ch + c] = gain * (b + 0.5f * x * (d - a + x * (2 * a - 5 * b + 4 * d - e + x * (3 * (b - d) + e - a))));
                }
            }
            IntPtr dst;
            render.GetBuffer((uint)m, out dst);
            Marshal.Copy(outBuf, 0, dst, m * ch);
            render.ReleaseBuffer((uint)m, 0);
            written += m;
            statPlayed += m;
        }

        void Skip(ref IntPtr src, ref int n, int k)
        {
            k = Math.Min(k, n);
            src = IntPtr.Add(src, k * block);
            n -= k;
            statSkipped += k;
        }

        int Silence(int n)
        {
            if (n <= 0) return 0;
            IntPtr dst;
            render.GetBuffer((uint)n, out dst);
            render.ReleaseBuffer((uint)n, 2); // AUDCLNT_BUFFERFLAGS_SILENT
            written += n;
            statSilence += n;
            return n;
        }

        int Put(IntPtr src, int n, bool silent)
        {
            if (silent) return Silence(n);
            if (n <= 0) return 0;
            IntPtr dst;
            render.GetBuffer((uint)n, out dst);
            Wasapi.Copy(dst, src, (IntPtr)(n * block));
            render.ReleaseBuffer((uint)n, 0);
            written += n;
            statPlayed += n;
            return n;
        }

        public void Dispose()
        {
            try { client.Stop(); } catch (Exception) { }
        }
    }

    class MainForm : Form
    {
        readonly ComboBox source = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        readonly TableLayoutPanel rows = new TableLayoutPanel { ColumnCount = 4, AutoSize = true, Dock = DockStyle.Top };
        readonly Button go = new Button { Text = "Start", AutoSize = true };
        readonly Button refresh = new Button { Text = "Refresh devices", AutoSize = true };
        readonly Button copy = new Button { Text = "Copy info", AutoSize = true };
        readonly Label status = new Label { AutoSize = true, Margin = new Padding(3, 8, 3, 3), MaximumSize = new Size(570, 0),
            Text = "Tick your speakers and press Start. They all get the same copy, so they play in sync." };
        readonly ProgressBar meter = new ProgressBar { Width = 90, Height = 14, Margin = new Padding(12, 9, 3, 3) };
        readonly Label meterText = new Label { AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 100 };
        int quietTicks;
        readonly Router router = new Router();
        readonly Dictionary<string, Device> known = new Dictionary<string, Device>();
        readonly List<CheckBox> checks = new List<CheckBox>();
        List<Device> devices = new List<Device>();
        Takeover takeover;

        public MainForm()
        {
            Text = "AndyAudio 1.7";
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(600, 500);
            MinimumSize = new Size(480, 340);
            Icon = SystemIcons.Application;

            var list = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BorderStyle = BorderStyle.FixedSingle };
            list.Controls.Add(rows);
            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
            buttons.Controls.Add(go);
            buttons.Controls.Add(refresh);
            buttons.Controls.Add(copy);
            buttons.Controls.Add(meter);
            buttons.Controls.Add(meterText);
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10) };
            for (int i = 0; i < 6; i++) grid.RowStyles.Add(new RowStyle(i == 1 ? SizeType.Percent : SizeType.AutoSize, 100));
            grid.Controls.Add(new Label { AutoSize = true, Text = "Speakers to play on:" });
            grid.Controls.Add(list);
            grid.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(570, 0), Margin = new Padding(3, 12, 3, 3),
                Text = "Spare output to borrow. Windows plays into it while AndyAudio runs and it's muted, so pick one you " +
                       "aren't listening to, like laptop speakers or a monitor:" });
            grid.Controls.Add(source);
            grid.Controls.Add(buttons);
            grid.Controls.Add(status);
            Controls.Add(grid);

            go.Click += delegate { Toggle(); };
            refresh.Click += delegate { LoadDevices(); };
            copy.Click += delegate { CopyInfo(); };
            router.OnStatus = s =>
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => { status.Text = s; SyncUi(); }));
            };
            tick.Tick += delegate { ShowLevel(); };
            tick.Start();
            FormClosing += delegate { router.Stop(); EndTakeover(); };
            AppDomain.CurrentDomain.UnhandledException += delegate { EndTakeover(); };
            LoadDevices();
        }

        void LoadDevices()
        {
            var oldSource = source.SelectedItem as Device;
            try
            {
                devices = Wasapi.Devices(Wasapi.Render).Select(d =>
                {
                    Device k;
                    if (!known.TryGetValue(d.Id, out k)) known[d.Id] = k = d;
                    k.Name = d.Name;
                    return k;
                }).ToList();
            }
            catch (Exception e)
            {
                devices = new List<Device>();
                status.Text = "No sound devices found (" + e.Message + ")";
            }

            rows.SuspendLayout();
            rows.Controls.Clear();
            checks.Clear();
            rows.Controls.Add(new Label { AutoSize = true, Text = "" });
            rows.Controls.Add(new Label { AutoSize = true, Text = "Volume" }, 1, 0);
            rows.Controls.Add(new Label { AutoSize = true, Text = "" }, 2, 0);
            rows.Controls.Add(new Label { AutoSize = true, Text = "Delay (ms)" }, 3, 0);
            foreach (var d in devices) AddRow(d);
            rows.ResumeLayout();

            source.Items.Clear();
            source.Items.AddRange(devices.ToArray());
            string def = null;
            try { def = Wasapi.DefaultId(Wasapi.Render); } catch (Exception) { }
            var pick = devices.FirstOrDefault(d => oldSource != null && d.Id == oldSource.Id && !d.Checked)
                       ?? devices.FirstOrDefault(d => d.Id == def && !d.Checked)
                       ?? devices.FirstOrDefault(d => !d.Checked);
            if (pick != null) source.SelectedItem = pick;
        }

        void AddRow(Device d)
        {
            var check = new CheckBox { Text = d.Name, AutoSize = true, Checked = d.Checked, Anchor = AnchorStyles.Left };
            var vol = new TrackBar { Minimum = 0, Maximum = 100, Value = d.Volume, TickStyle = TickStyle.None, AutoSize = false,
                                     Height = 26, Width = 140, SmallChange = 5, LargeChange = 10, Anchor = AnchorStyles.Left };
            var pct = new Label { AutoSize = true, Text = d.Volume + "%", Anchor = AnchorStyles.Left, MinimumSize = new Size(40, 0) };
            var delay = new NumericUpDown { Minimum = 0, Maximum = 500, Increment = 10, Value = d.Delay, Width = 64, Anchor = AnchorStyles.Left };
            check.CheckedChanged += delegate
            {
                d.Checked = check.Checked;
                if (d.Checked && source.SelectedItem == d) // a speaker can't also be the muted source
                {
                    var other = devices.FirstOrDefault(x => !x.Checked);
                    source.SelectedItem = other;
                }
            };
            vol.ValueChanged += delegate { d.Volume = vol.Value; pct.Text = vol.Value + "%"; };
            delay.ValueChanged += delegate { d.Delay = (int)delay.Value; };
            rows.Controls.Add(check);
            rows.Controls.Add(vol);
            rows.Controls.Add(pct);
            rows.Controls.Add(delay);
            checks.Add(check);
        }

        void Toggle()
        {
            if (router.Running)
            {
                router.Stop();
                EndTakeover();
                SyncUi();
                return;
            }
            var src = source.SelectedItem as Device;
            var outs = devices.Where(d => d.Checked).ToList();
            if (outs.Count == 0) { status.Text = "Tick at least one speaker."; return; }
            if (src == null) { status.Text = "Pick a spare output to borrow at the bottom."; return; }
            if (outs.Contains(src))
            {
                status.Text = src.Name + " is ticked, so it can't also be the spare output. Pick another one at the bottom.";
                return;
            }
            try { takeover = new Takeover(src.Id, outs[0].Id); }
            catch (Exception e) { status.Text = "Couldn't switch Windows to " + src.Name + ": " + e.Message; return; }
            status.Text = "Starting...";
            router.Start(src.Id, outs);
            SyncUi();
        }

        // Shows whether Windows' sound is reaching AndyAudio at all, to tell "nothing captured" from "speaker not playing".
        void ShowLevel()
        {
            float level = router.Level;
            router.Level = 0;
            bool on = router.Running;
            meter.Value = on ? Math.Min(100, (int)(Math.Sqrt(level) * 100)) : 0;
            quietTicks = on && level < 0.0005f ? quietTicks + 1 : 0;
            meterText.Text = !on ? "" : quietTicks < 30 ? "sound from Windows" :
                "no sound from Windows right now (if something is playing, restart that app)";
        }

        // Everything needed to see why a PC is silent, as text to paste into a bug report.
        void CopyInfo()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(Text + " on " + Environment.OSVersion.VersionString + (router.Running ? " (running)" : " (stopped)"));
            sb.AppendLine("status: " + status.Text + " | " + meterText.Text);
            string def = null;
            try { def = Wasapi.DefaultId(Wasapi.Render); } catch (Exception) { }
            foreach (var d in devices)
            {
                string state;
                try
                {
                    var v = Wasapi.Volume(d.Id);
                    bool muted;
                    float level;
                    v.GetMute(out muted);
                    v.GetMasterVolumeLevelScalar(out level);
                    state = string.Format("Windows volume {0:F0}%{1}", level * 100, muted ? ", MUTED" : "");
                }
                catch (Exception e) { state = e.Message.Trim(); }
                sb.AppendLine((d.Id == def ? "[Windows output] " : "") + (d.Checked ? "[ticked] " : "") +
                              (source.SelectedItem == d ? "[spare] " : "") + d.Name + ": " + state);
            }
            sb.AppendLine(router.Info());
            try
            {
                Clipboard.SetText(sb.ToString());
                status.Text = "Info copied. Paste it into your chat with Claude.";
            }
            catch (Exception e) { status.Text = "Could not copy: " + e.Message; }
        }

        void EndTakeover()
        {
            if (takeover != null) takeover.Undo();
            takeover = null;
        }

        void SyncUi()
        {
            if (!router.Running) EndTakeover(); // also covers the router stopping by itself (source unplugged)
            go.Text = router.Running ? "Stop" : "Start";
            source.Enabled = refresh.Enabled = !router.Running;
            foreach (var c in checks) c.Enabled = !router.Running; // volume and delay stay live
        }

        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            bool first;
            var only = new Mutex(true, "AndyAudio.OneInstance", out first);
            if (!first) // two copies would capture and replay each other's output in a loop
            {
                MessageBox.Show("AndyAudio is already running.", "AndyAudio");
                return;
            }
            SetProcessDPIAware();
            Wasapi.timeBeginPeriod(1); // 1 ms sleeps keep the added delay low
            Application.EnableVisualStyles();
            Application.Run(new MainForm());
            GC.KeepAlive(only);
        }
    }

    // ---- Windows Core Audio COM interfaces (methods in vtable order; _n are slots we never call) ----

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] class PolicyConfigClient { }

    [StructLayout(LayoutKind.Sequential)] struct PropKey { public Guid Fmt; public int Pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropVariant { [FieldOffset(0)] public short Vt; [FieldOffset(8)] public IntPtr Ptr; }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, int stateMask, out IMMDeviceCollection devices);
        void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out int count);
        void Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        void OpenPropertyStore(int access, out IPropertyStore props);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out int count);
        void GetAt(int index, out PropKey key);
        void GetValue(ref PropKey key, out PropVariant value);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IAudioEndpointVolumeCallback callback);
        void UnregisterControlChangeNotify(IAudioEndpointVolumeCallback callback);
        void _2(); void _3();
        void SetMasterVolumeLevelScalar(float level, ref Guid context);
        void GetMasterVolumeLevel(out float decibels);
        void GetMasterVolumeLevelScalar(out float level);
        void _7(); void _8(); void _9(); void _10();
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object activated);
    }

    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    // Windows calls this from its own thread when the capture is ready; it must be callable from any thread (agile).
    public class ActivationDone : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Event = new ManualResetEvent(false);
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation) { Event.Set(); }
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(IntPtr data);
    }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        void _0(); void _1(); void _2(); void _3(); void _4(); void _5(); void _6(); void _7(); void _8(); void _9();
        void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        void IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("CD63314F-3FBA-4a1b-812C-EF96358728E7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClock
    {
        void GetFrequency(out ulong frequency);
        void GetPosition(out ulong position, out ulong qpcPosition);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        void GetBuffer(uint frames, out IntPtr data);
        void ReleaseBuffer(uint frames, uint flags);
    }
}
