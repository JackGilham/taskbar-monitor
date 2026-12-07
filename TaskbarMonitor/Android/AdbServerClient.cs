using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace TaskbarMonitor.Android
{
    /// <summary>Outcome of asking the local ADB server for its device list.</summary>
    public enum AdbServerState
    {
        /// <summary>The server returned its device list.</summary>
        Listed,
        /// <summary>Nothing is listening on the ADB server port.</summary>
        NotRunning,
        /// <summary>Something is listening on the port but did not return a device list.</summary>
        Unresponsive
    }

    public sealed class AdbDeviceList
    {
        public AdbDeviceList(AdbServerState state, IList<AdbTransport> transports)
        {
            State = state;
            Transports = state == AdbServerState.Listed ? (transports ?? new List<AdbTransport>()) : null;
        }

        public AdbServerState State { get; }
        /// <summary>The listed transports; null unless <see cref="State"/> is <see cref="AdbServerState.Listed"/>.</summary>
        public IList<AdbTransport> Transports { get; }
    }

    /// <summary>Read-only access to the local ADB server.</summary>
    public interface IAdbServer
    {
        /// <summary>Lists transports. Never throws; failures are reported through the state.</summary>
        AdbDeviceList ListDevices();

        /// <summary>
        /// Runs a shell command on the device with this exact serial and returns its output.
        /// Throws on failure or when <paramref name="timeout"/> elapses.
        /// </summary>
        string Exec(string serial, string command, TimeSpan timeout);
    }

    /// <summary>Starts the ADB server when one is needed and not running.</summary>
    public interface IAdbServerStarter
    {
        bool TryStartServer();
    }

    public sealed class AdbProtocolException : Exception
    {
        public AdbProtocolException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Minimal client for the ADB server's smart-socket protocol: a four-digit hex length followed by
    /// the request; replies start with OKAY or FAIL. It never kills or restarts the server.
    /// See https://android.googlesource.com/platform/packages/modules/adb/+/HEAD/docs/dev/services.md
    /// </summary>
    public sealed class AdbServerClient : IAdbServer
    {
        public const int DefaultPort = 5037;
        const int MaximumReplyBytes = 256 * 1024;
        static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(1);
        static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(3);

        readonly int port;

        public AdbServerClient()
            : this(ResolvePort())
        {
        }

        public AdbServerClient(int port)
        {
            this.port = port;
        }

        /// <summary>Honours ANDROID_ADB_SERVER_PORT, as the adb client does.</summary>
        public static int ResolvePort()
        {
            string value = Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT");
            int parsed;
            if (!string.IsNullOrEmpty(value) && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) && parsed > 0 && parsed < 65536)
            {
                return parsed;
            }
            return DefaultPort;
        }

        public AdbDeviceList ListDevices()
        {
            if (!IsListening(port))
            {
                return new AdbDeviceList(AdbServerState.NotRunning, null);
            }
            DateTime deadline = DateTime.UtcNow + ListTimeout;
            try
            {
                using (Socket socket = Connect(deadline))
                {
                    SendRequest(socket, "host:devices-l", deadline);
                    ReadStatus(socket, deadline);
                    int length = ReadHexLength(socket, deadline);
                    string text = Encoding.UTF8.GetString(ReadExactly(socket, length, deadline));
                    return new AdbDeviceList(AdbServerState.Listed, AdbTelemetry.ParseDeviceList(text));
                }
            }
            catch (Exception ex) when (ex is SocketException || ex is IOException || ex is TimeoutException || ex is AdbProtocolException || ex is ObjectDisposedException)
            {
                Debug.WriteLine("ADB device list unavailable: " + ex.Message);
                return new AdbDeviceList(AdbServerState.Unresponsive, null);
            }
        }

        /// <summary>
        /// Whether anything listens on the port. Windows takes about two seconds to refuse a loopback
        /// connection, longer than the connect timeout, so absence is read from the TCP listener table.
        /// </summary>
        static bool IsListening(int port)
        {
            try
            {
                foreach (IPEndPoint listener in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                {
                    if (listener.Port == port)
                    {
                        return true;
                    }
                }
                return false;
            }
            catch (NetworkInformationException ex)
            {
                // Unknown: report a listener so that no server is started on a guess.
                Debug.WriteLine("TCP listener table unavailable: " + ex.Message);
                return true;
            }
        }

        public string Exec(string serial, string command, TimeSpan timeout)
        {
            if (string.IsNullOrEmpty(serial))
            {
                throw new ArgumentException("A device serial is required.", nameof(serial));
            }
            DateTime deadline = DateTime.UtcNow + timeout;
            using (Socket socket = Connect(deadline))
            {
                // Route by the exact USB serial. Transport ids are reused after a server restart;
                // the serial is a property of the phone itself.
                SendRequest(socket, "host:transport:" + serial, deadline);
                ReadStatus(socket, deadline);
                SendRequest(socket, "exec:" + command, deadline);
                ReadStatus(socket, deadline);
                return Encoding.UTF8.GetString(ReadToEnd(socket, deadline));
            }
        }

        Socket Connect(DateTime deadline)
        {
            Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                TimeSpan wait = Min(ConnectTimeout, Remaining(deadline));
                IAsyncResult pending = socket.BeginConnect(IPAddress.Loopback, port, null, null);
                if (!pending.AsyncWaitHandle.WaitOne(wait))
                {
                    throw new TimeoutException("Timed out connecting to the ADB server.");
                }
                socket.EndConnect(pending);
                return socket;
            }
            catch
            {
                socket.Close();
                throw;
            }
        }

        static void SendRequest(Socket socket, string request, DateTime deadline)
        {
            byte[] payload = Encoding.UTF8.GetBytes(request);
            if (payload.Length > 0xFFFF)
            {
                throw new AdbProtocolException("ADB request is too long.");
            }
            byte[] message = Encoding.ASCII.GetBytes(payload.Length.ToString("x4", CultureInfo.InvariantCulture));
            Array.Resize(ref message, 4 + payload.Length);
            Buffer.BlockCopy(payload, 0, message, 4, payload.Length);
            socket.SendTimeout = TimeoutMilliseconds(deadline);
            int sent = 0;
            while (sent < message.Length)
            {
                sent += socket.Send(message, sent, message.Length - sent, SocketFlags.None);
            }
        }

        static void ReadStatus(Socket socket, DateTime deadline)
        {
            string status = Encoding.ASCII.GetString(ReadExactly(socket, 4, deadline));
            if (status == "OKAY")
            {
                return;
            }
            if (status == "FAIL")
            {
                int length = ReadHexLength(socket, deadline);
                throw new AdbProtocolException(Encoding.UTF8.GetString(ReadExactly(socket, length, deadline)));
            }
            throw new AdbProtocolException("Unexpected ADB reply.");
        }

        static int ReadHexLength(Socket socket, DateTime deadline)
        {
            string hex = Encoding.ASCII.GetString(ReadExactly(socket, 4, deadline));
            int length;
            if (!int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out length))
            {
                throw new AdbProtocolException("Invalid ADB length prefix.");
            }
            return length;
        }

        static byte[] ReadExactly(Socket socket, int count, DateTime deadline)
        {
            byte[] buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                socket.ReceiveTimeout = TimeoutMilliseconds(deadline);
                int received = ReceiveOrTimeout(socket, buffer, read, count - read);
                if (received == 0)
                {
                    throw new IOException("ADB closed the connection early.");
                }
                read += received;
            }
            return buffer;
        }

        static byte[] ReadToEnd(Socket socket, DateTime deadline)
        {
            using (MemoryStream output = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                while (true)
                {
                    socket.ReceiveTimeout = TimeoutMilliseconds(deadline);
                    int received = ReceiveOrTimeout(socket, buffer, 0, buffer.Length);
                    if (received == 0)
                    {
                        return output.ToArray();
                    }
                    if (output.Length + received > MaximumReplyBytes)
                    {
                        throw new AdbProtocolException("ADB reply is too large.");
                    }
                    output.Write(buffer, 0, received);
                }
            }
        }

        static int ReceiveOrTimeout(Socket socket, byte[] buffer, int offset, int count)
        {
            try
            {
                return socket.Receive(buffer, offset, count, SocketFlags.None);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
            {
                throw new TimeoutException("Timed out waiting for ADB.", ex);
            }
        }

        static int TimeoutMilliseconds(DateTime deadline)
        {
            double remaining = Remaining(deadline).TotalMilliseconds;
            if (remaining <= 0)
            {
                throw new TimeoutException("Timed out waiting for ADB.");
            }
            // Socket timeouts below 500 ms are rounded up by Windows; keep the deadline meaningful.
            return (int)Math.Max(1, Math.Min(int.MaxValue, Math.Ceiling(remaining)));
        }

        static TimeSpan Remaining(DateTime deadline)
        {
            TimeSpan remaining = deadline - DateTime.UtcNow;
            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }

        static TimeSpan Min(TimeSpan a, TimeSpan b)
        {
            return a < b ? a : b;
        }
    }

    /// <summary>
    /// Locates the user's Platform-Tools <c>adb.exe</c> and runs <c>adb start-server</c>. It is used only
    /// when a phone exposes an ADB interface and nothing listens on the server port. The server's later
    /// lifetime is left to normal development tooling.
    /// </summary>
    public sealed class AdbExecutableStarter : IAdbServerStarter
    {
        static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);
        readonly Func<string> configuredPath;

        public AdbExecutableStarter(Func<string> configuredPath)
        {
            this.configuredPath = configuredPath;
        }

        public bool TryStartServer()
        {
            string adb = Resolve(configuredPath == null ? null : configuredPath());
            if (adb == null)
            {
                Debug.WriteLine("adb.exe was not found; Android graphs use basic readings.");
                return false;
            }
            try
            {
                ProcessStartInfo start = new ProcessStartInfo(adb, "start-server")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetDirectoryName(adb)
                };
                // Output is not redirected: the server inherits the client's handles, and a redirected
                // pipe would never reach end-of-file while the server keeps running.
                using (Process process = Process.Start(start))
                {
                    if (process == null)
                    {
                        return false;
                    }
                    if (!process.WaitForExit((int)StartTimeout.TotalMilliseconds))
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                        return false;
                    }
                    return process.ExitCode == 0;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException || ex is IOException)
            {
                Debug.WriteLine("adb start-server failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Resolution order: the configured path, ANDROID_HOME, ANDROID_SDK_ROOT, the Android Studio
        /// default SDK folder, then PATH. Only a file named adb.exe is accepted.
        /// </summary>
        public static string Resolve(string configured)
        {
            List<string> candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                string path = Environment.ExpandEnvironmentVariables(configured.Trim().Trim('"'));
                // An explicit setting wins; do not silently run a different adb.
                return IsAdb(path) ? Path.GetFullPath(path) : null;
            }
            AddSdk(candidates, Environment.GetEnvironmentVariable("ANDROID_HOME"));
            AddSdk(candidates, Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"));
            AddSdk(candidates, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk"));
            string pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string directory in pathVariable.Split(Path.PathSeparator))
            {
                string trimmed = directory.Trim().Trim('"');
                if (IsFullyQualified(trimmed))
                {
                    candidates.Add(Path.Combine(trimmed, "adb.exe"));
                }
            }
            foreach (string candidate in candidates)
            {
                if (IsAdb(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            return null;
        }

        static void AddSdk(List<string> candidates, string sdkRoot)
        {
            if (sdkRoot != null && IsFullyQualified(sdkRoot.Trim()))
            {
                candidates.Add(Path.Combine(sdkRoot.Trim(), "platform-tools", "adb.exe"));
            }
        }

        static bool IsAdb(string path)
        {
            try
            {
                return IsFullyQualified(path)
                    && string.Equals(Path.GetFileName(path), "adb.exe", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(path);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        /// <summary>
        /// A drive path with a root (<c>C:\…</c>) or a UNC path. Path.IsPathRooted also accepts
        /// <c>C:adb.exe</c> and <c>\tools\adb.exe</c>, which depend on the current directory or drive.
        /// </summary>
        internal static bool IsFullyQualified(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }
            if (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
            {
                return true;
            }
            return path.Length >= 3 && (path[0] == '\\' || path[0] == '/') && (path[1] == '\\' || path[1] == '/');
        }
    }
}
