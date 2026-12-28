using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using CancellationTokenSource = System.Threading.CancellationTokenSource;

namespace TaskbarMonitor.Controllers
{
    /// <summary>
    /// One message-only window in the Windows 11 host. Raw Input delivers copies of
    /// gamepad reports without opening the controller or capturing input from games.
    /// </summary>
    internal sealed class ControllerCollector : NativeWindow, IDisposable
    {
        const int Input = 0xff;
        const int DeviceChange = 0xfe;
        const uint InputSink = 0x100;
        const uint DeviceNotify = 0x2000;
        const uint Remove = 1;
        const int HeaderSize = 24; // RAWINPUTHEADER in the x64 host
        const int DataOffset = HeaderSize + 8;

        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Timer timer = new Timer { Interval = 1000 };
        readonly byte[] buffer = new byte[4096];
        readonly Dictionary<IntPtr, long> ignored = new Dictionary<IntPtr, long>();
        ControllerSession session;
        IntPtr device;
        string path;
        bool passiveOnly;
        byte sequence;
        CancellationTokenSource request;

        public ControllerSnapshot Snapshot { get; private set; }
        public event Action Updated;

        public ControllerCollector()
        {
            timer.Tick += OnTick;
        }

        public void Configure(bool enabled, bool passive)
        {
            if (passiveOnly != passive)
            {
                session?.Interrupt();
                passiveOnly = passive;
            }
            if (enabled == (Handle != IntPtr.Zero))
            {
                return;
            }
            if (!enabled)
            {
                timer.Stop();
                Disconnect();
                ignored.Clear();
                Register(Remove, IntPtr.Zero);
                DestroyHandle();
                return;
            }
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
            if (!Register(InputSink | DeviceNotify, Handle))
            {
                DestroyHandle();
                return;
            }
            timer.Start();
        }

        static bool Register(uint flags, IntPtr target)
        {
            RawInputDevice gamepad = new RawInputDevice { Page = 1, Usage = 5, Flags = flags, Target = target };
            if (RegisterRawInputDevices(ref gamepad, 1, (uint)Marshal.SizeOf(typeof(RawInputDevice))))
            {
                return true;
            }
            Debug.WriteLine("Gamepad Raw Input registration failed: " + Marshal.GetLastWin32Error());
            return false;
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == Input)
            {
                ReadInput(message.LParam);
            }
            else if (message.Msg == DeviceChange)
            {
                ignored.Remove(message.LParam);
                if (message.LParam == device)
                {
                    Disconnect();
                }
            }
            base.WndProc(ref message);
        }

        void ReadInput(IntPtr input)
        {
            const uint RawInput = 0x10000003;
            uint size = (uint)buffer.Length;
            uint bytes = GetRawInputData(input, RawInput, buffer, ref size, HeaderSize);
            if (bytes < DataOffset || bytes > buffer.Length || BitConverter.ToUInt32(buffer, 0) != 2)
            {
                session?.Interrupt();
                return;
            }
            IntPtr source = new IntPtr(BitConverter.ToInt64(buffer, 8));
            uint length = BitConverter.ToUInt32(buffer, HeaderSize);
            uint count = BitConverter.ToUInt32(buffer, HeaderSize + 4);
            long now = clock.ElapsedMilliseconds;
            uint age = unchecked((uint)(Environment.TickCount - GetMessageTime()));
            long retryAfter;
            if (source == IntPtr.Zero || (session != null && source != device) ||
                (ignored.TryGetValue(source, out retryAfter) && now < retryAfter))
            {
                return;
            }
            // Ignore a backlog after the message loop was stalled. It cannot prove current idleness.
            if (length != 362 || count == 0 || count > (bytes - DataOffset) / length ||
                age >= ControllerSession.MaximumReportGap)
            {
                session?.Interrupt();
                return;
            }
            if (session == null)
            {
                bool retry;
                path = ControllerDevice.FindPath(source, out retry);
                if (path == null)
                {
                    ignored[source] = retry ? now + 5000 : long.MaxValue;
                    return;
                }
                ignored.Remove(source);
                device = source;
                session = new ControllerSession();
                session.Interrupted += CancelRequest;
            }
            for (int i = 0; i < count; i++)
            {
                session.Observe(buffer, DataOffset + i * (int)length, (int)length, now - age);
            }
        }

        void CancelRequest()
        {
            request?.Cancel();
        }

        async void OnTick(object sender, EventArgs args)
        {
            if (session == null)
            {
                return;
            }
            long now = clock.ElapsedMilliseconds;
            Publish(session.Sample(now));
            if (request != null)
            {
                return;
            }
            long? deadline = session.TryReserveQuery(now, passiveOnly);
            if (!deadline.HasValue)
            {
                return;
            }
            string target = path;
            byte number = sequence++;
            using (CancellationTokenSource timeout = new CancellationTokenSource((int)(deadline.Value - now)))
            {
                request = timeout;
                try
                {
                    await Task.Run(() => ControllerDevice.RequestAsync(target, number, clock, deadline.Value, timeout.Token));
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    // Activity, removal, a settings change, or the end of the quiet window.
                }
                catch (Exception ex)
                {
                    // A busy or disconnected controller can still be monitored passively.
                    Debug.WriteLine("Controller battery request failed: " + ex.Message);
                }
                finally
                {
                    request = null;
                }
            }
        }

        void Disconnect()
        {
            session?.Interrupt();
            session = null;
            device = IntPtr.Zero;
            path = null;
            Publish(null);
        }

        void Publish(ControllerSnapshot value)
        {
            if (Snapshot != value)
            {
                Snapshot = value;
                Updated?.Invoke();
            }
        }

        public void Dispose()
        {
            Configure(false, true);
            timer.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RawInputDevice
        {
            public ushort Page;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterRawInputDevices(ref RawInputDevice device, uint count, uint size);

        [DllImport("user32.dll")]
        static extern uint GetRawInputData(IntPtr input, uint command, [Out] byte[] data, ref uint size, uint headerSize);

        [DllImport("user32.dll")]
        static extern int GetMessageTime();
    }
}
