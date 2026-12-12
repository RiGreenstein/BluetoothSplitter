// AndyAudio (Bluetooth audio splitter): plays whatever one output device is playing on other output devices too.
// Windows audio (WASAPI) loopback capture -> shared-mode render on each chosen device. No drivers, no dependencies.
// Written for the C# 5 compiler that ships with Windows (.NET Framework 4.x), so no newer syntax.
using System;
using System.Collections.Generic;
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
        public override string ToString() { return Name; }
    }

    static class Wasapi
    {
        public const int Render = 0, Capture = 1;
        const int Active = 1, Multimedia = 1, ClsctxAll = 23;
        public const int Loopback = 0x00020000, AutoConvertPcm = unchecked((int)0x80000000), SrcDefaultQuality = 0x08000000;
        static readonly Guid IidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        public static readonly Guid IidCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        public static readonly Guid IidRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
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

        public static IAudioClient Client(string id)
        {
            IMMDevice d;
            Enumerator().GetDevice(id, out d);
            Guid g = IidAudioClient;
            object o;
            d.Activate(ref g, ClsctxAll, IntPtr.Zero, out o);
            return (IAudioClient)o;
        }

        public static T Service<T>(IAudioClient c, Guid iid)
        {
            object o;
            c.GetService(ref iid, out o);
            return (T)o;
        }

        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant v);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] public static extern void Copy(IntPtr dst, IntPtr src, IntPtr bytes);
        [DllImport("winmm.dll")] public static extern int timeBeginPeriod(int ms);
    }

    // Copies the source device's loopback stream to every output until stopped. All audio objects live on this one worker thread.
    class Router
    {
        volatile bool running;
        Thread thread;
        public Action<string> OnStatus = delegate { };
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
                cap = Wasapi.Client(sourceId);
                cap.GetMixFormat(out fmt);
                cap.Initialize(0, Wasapi.Loopback, 2000000, 0, fmt, IntPtr.Zero); // 200 ms capture buffer
                var cc = Wasapi.Service<IAudioCaptureClient>(cap, Wasapi.IidCaptureClient);
                int rate = Marshal.ReadInt32(fmt, 4), block = Marshal.ReadInt16(fmt, 12);

                var failed = new List<string>();
                foreach (var d in devices)
                {
                    try { outs.Add(new Output(d, fmt, rate, block)); }
                    catch (Exception e) { failed.Add(d.Name + " (" + e.Message + ")"); }
                }
                if (outs.Count == 0) throw new Exception("could not open " + string.Join(", ", failed));
                cap.Start();
                OnStatus("Playing on " + string.Join(", ", outs.Select(o => o.Name)) +
                         (failed.Count > 0 ? ".  Could not open: " + string.Join(", ", failed) : ""));

                while (running)
                {
                    Thread.Sleep(2);
                    uint n;
                    cc.GetNextPacketSize(out n);
                    while (n > 0 && running)
                    {
                        IntPtr data;
                        uint frames, flags;
                        ulong pos, qpc;
                        cc.GetBuffer(out data, out frames, out flags, out pos, out qpc);
                        bool silent = (flags & 2) != 0;
                        for (int i = outs.Count - 1; i >= 0; i--)
                        {
                            try { outs[i].Write(data, frames, silent); }
                            catch (Exception) // device turned off or disconnected: keep the others going
                            {
                                OnStatus("Lost " + outs[i].Name + ", still playing on the rest.");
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
                end = "Stopped: " + e.Message;
            }
            foreach (var o in outs) o.Dispose();
            if (cap != null) try { cap.Stop(); } catch (Exception) { }
            if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
            running = false;
            OnStatus(end);
        }
    }

    class Output : IDisposable
    {
        public readonly string Name;
        readonly IAudioClient client;
        readonly IAudioRenderClient render;
        readonly uint size, cushion;
        readonly int block;

        public Output(Device d, IntPtr fmt, int rate, int block)
        {
            Name = d.Name;
            this.block = block;
            client = Wasapi.Client(d.Id);
            // Windows converts the source's format (rate, channels) to whatever this device uses.
            client.Initialize(0, Wasapi.AutoConvertPcm | Wasapi.SrcDefaultQuality, 1000000, 0, fmt, IntPtr.Zero); // 100 ms buffer
            uint s;
            client.GetBufferSize(out s);
            size = s;
            cushion = Math.Min(size / 2, (uint)(rate * 40 / 1000)); // 40 ms
            render = Wasapi.Service<IAudioRenderClient>(client, Wasapi.IidRenderClient);
            client.Start();
        }

        public void Write(IntPtr src, uint frames, bool silent)
        {
            uint pad;
            client.GetCurrentPadding(out pad);
            if (pad == 0) // starved (start, or audio resumed): lead with a little silence so packet timing jitter can't crackle
            {
                Put(IntPtr.Zero, cushion, true);
                pad = cushion;
            }
            // shortcut: device clocks drift apart slowly; when this buffer fills the excess is dropped (a tiny skip every
            // ~15+ minutes of continuous audio). A drift-correcting resampler would fix that if it ever bothers anyone.
            uint n = Math.Min(frames, size - pad);
            if (n > 0) Put(src, n, silent);
        }

        void Put(IntPtr src, uint n, bool silent)
        {
            IntPtr dst;
            render.GetBuffer(n, out dst);
            if (!silent) Wasapi.Copy(dst, src, (IntPtr)(n * block));
            render.ReleaseBuffer(n, silent ? 2u : 0u);
        }

        public void Dispose()
        {
            try { client.Stop(); } catch (Exception) { }
        }
    }

    class MainForm : Form
    {
        readonly ComboBox source = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        readonly CheckedListBox targets = new CheckedListBox { CheckOnClick = true, Dock = DockStyle.Fill, IntegralHeight = false };
        readonly Button go = new Button { Text = "Start", AutoSize = true };
        readonly Button refresh = new Button { Text = "Refresh devices", AutoSize = true };
        readonly Label status = new Label { AutoSize = true, Text = "Pair your Bluetooth speakers/headphones in Windows first.", Margin = new Padding(3, 8, 3, 3) };
        readonly Router router = new Router();

        public MainForm()
        {
            Text = "AndyAudio";
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(420, 380);
            MinimumSize = new Size(360, 320);
            Icon = SystemIcons.Application;

            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
            buttons.Controls.Add(go);
            buttons.Controls.Add(refresh);
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10) };
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(new Label { AutoSize = true, Text = "Take the sound from (what Windows plays to):" });
            grid.Controls.Add(source);
            grid.Controls.Add(new Label { AutoSize = true, Text = "Also play it on:", Margin = new Padding(3, 12, 3, 3) });
            grid.Controls.Add(targets);
            grid.Controls.Add(buttons);
            grid.Controls.Add(status);
            Controls.Add(grid);

            go.Click += delegate { Toggle(); };
            refresh.Click += delegate { LoadDevices(); };
            router.OnStatus = s =>
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => { status.Text = s; SyncButtons(); }));
            };
            FormClosing += delegate { router.Stop(); };
            LoadDevices();
        }

        void LoadDevices()
        {
            var keep = new HashSet<string>(targets.CheckedItems.Cast<Device>().Select(d => d.Id));
            var oldSource = source.SelectedItem as Device;
            source.Items.Clear();
            targets.Items.Clear();
            try
            {
                string def = oldSource != null ? oldSource.Id : Wasapi.DefaultId(Wasapi.Render);
                foreach (var d in Wasapi.Devices(Wasapi.Render))
                {
                    source.Items.Add(d);
                    if (d.Id == def) source.SelectedItem = d;
                    targets.Items.Add(d, keep.Contains(d.Id));
                }
            }
            catch (Exception e)
            {
                status.Text = "No sound devices found (" + e.Message + ")";
            }
            if (source.SelectedIndex < 0 && source.Items.Count > 0) source.SelectedIndex = 0;
        }

        void Toggle()
        {
            if (router.Running)
            {
                router.Stop();
                SyncButtons();
                return;
            }
            var src = source.SelectedItem as Device;
            var outs = targets.CheckedItems.Cast<Device>().Where(d => src == null || d.Id != src.Id).ToList();
            if (src == null || outs.Count == 0)
            {
                status.Text = "Tick at least one device other than the source.";
                return;
            }
            status.Text = "Starting...";
            router.Start(src.Id, outs);
            SyncButtons();
        }

        void SyncButtons()
        {
            go.Text = router.Running ? "Stop" : "Start";
            source.Enabled = targets.Enabled = refresh.Enabled = !router.Running;
        }

        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            SetProcessDPIAware();
            Wasapi.timeBeginPeriod(1); // 1 ms sleeps keep the added delay low
            Application.EnableVisualStyles();
            Application.Run(new MainForm());
        }
    }

    // ---- Windows Core Audio COM interfaces (only the methods used, in vtable order) ----

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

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

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        void GetBuffer(uint frames, out IntPtr data);
        void ReleaseBuffer(uint frames, uint flags);
    }
}
