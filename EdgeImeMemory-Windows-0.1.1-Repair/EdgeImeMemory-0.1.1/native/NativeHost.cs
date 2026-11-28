using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace EdgeImeMemory
{
    internal sealed class Framing
    {
        public const int MaximumBytes = 65536;
        private readonly UTF8Encoding encoding = new UTF8Encoding(false, true);
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = MaximumBytes, RecursionLimit = 20 };
        public Dictionary<string, object> Read(Stream input)
        {
            byte[] header = new byte[4];
            int first = input.ReadByte();
            if (first < 0) return null;
            header[0] = (byte)first;
            ReadExactly(input, header, 1, 3);
            uint length = (uint)header[0] | ((uint)header[1] << 8) | ((uint)header[2] << 16) | ((uint)header[3] << 24);
            if (length == 0 || length > MaximumBytes) throw new FormatException("Invalid message length.");
            byte[] body = new byte[(int)length];
            ReadExactly(input, body, 0, body.Length);
            string json = encoding.GetString(body);
            Dictionary<string, object> obj = serializer.DeserializeObject(json) as Dictionary<string, object>;
            if (obj == null) throw new FormatException("Message must be a JSON object.");
            return obj;
        }
        private static void ReadExactly(Stream input, byte[] bytes, int offset, int length)
        {
            while (length > 0)
            {
                int count = input.Read(bytes, offset, length);
                if (count == 0) throw new EndOfStreamException("Truncated native message.");
                offset += count; length -= count;
            }
        }
        public string Serialize(Dictionary<string, object> obj) { return serializer.Serialize(obj); }
        public void Write(Stream output, Dictionary<string, object> obj)
        {
            byte[] body = encoding.GetBytes(serializer.Serialize(obj));
            if (body.Length == 0 || body.Length > MaximumBytes) throw new FormatException("Output message too long.");
            uint count = (uint)body.Length;
            byte[] prefix = new byte[] { (byte)count, (byte)(count >> 8), (byte)(count >> 16), (byte)(count >> 24) };
            output.Write(prefix, 0, prefix.Length);
            output.Write(body, 0, body.Length);
            output.Flush();
        }
    }

    internal sealed class Controller : IDisposable
    {
        internal const string Version = "0.1.1";
        internal const string ExtensionOrigin = "chrome-extension://bkcgggleanohfompgnmoolndjonjghob/";
        private readonly Stream output;
        private readonly Framing writer = new Framing();
        private readonly object writeGate = new object();
        private readonly object stateGate = new object();
        private readonly object requestGate = new object();
        private readonly Queue<string> diagnosticRequests = new Queue<string>();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly ImeInterop interop = new ImeInterop();
        private readonly RestoreEngine engine = new RestoreEngine();
        private readonly Thread worker;
        private volatile Context current;
        private volatile bool stopped;
        private long highestSequence = -1;
        private string previousStatus;
        private int errorCount;
        public Controller(Stream output)
        {
            this.output = output;
            worker = new Thread(Run) { IsBackground = true, Name = "Edge IME observer" };
        }
        public void Start()
        {
            Write(Json.Object("type", "hello", "version", Version, "platform", "windows", "pid", Process.GetCurrentProcess().Id));
            worker.Start();
        }
        public void Command(Dictionary<string, object> message)
        {
            string type = Json.String(message, "type", "");
            if (type == "context")
            {
                Context next = Context.Parse(message, clock.ElapsedMilliseconds);
                lock (stateGate)
                {
                    if (next.Sequence < highestSequence) return;
                    if (next.Sequence == highestSequence && current != null && !current.SameIdentity(next))
                        throw new FormatException("A generation cannot change context identity.");
                    // The worker first invalidates generation N, then resolves and
                    // supplies its context using the same N. Older N-1 is rejected.
                    highestSequence = next.Sequence;
                    current = next;
                }
            }
            else if (type == "suspend")
            {
                long seq = Json.Long(message, "seq", -1);
                if (seq < 0) throw new FormatException("Invalid suspend sequence.");
                lock (stateGate)
                {
                    if (seq < highestSequence) return;
                    highestSequence = seq;
                    current = null;
                }
            }
            else if (type == "diagnostics" || type == "ping")
            {
                string requestId = Json.String(message, "requestId", null);
                if (requestId != null && requestId.Length > 128) throw new FormatException("Invalid request identifier.");
                lock (requestGate)
                {
                    if (diagnosticRequests.Count < 16) diagnosticRequests.Enqueue(requestId);
                }
            }
            else throw new FormatException("Unsupported message type.");
        }
        public void ReportError(string code, string message)
        {
            Write(Json.Object("type", "error", "code", code, "message", message));
        }
        private bool IsCurrent(Context expected)
        {
            Context latest = current;
            return expected != null && expected.SameIdentity(latest) && latest.Gate(clock.ElapsedMilliseconds) == null
                && expected.Title == latest.Title && expected.Calibration.Fingerprint() == latest.Calibration.Fingerprint();
        }
        private void Run()
        {
            while (!stopped)
            {
                try { Tick(); errorCount = 0; }
                catch (Exception)
                {
                    // Never log message contents, titles, website list or text.
                    engine.Pause();
                    ReportError("native_error", "The Windows input method could not be inspected.");
                    errorCount++;
                    if (errorCount >= 3)
                    {
                        // Close the native pipe so Edge can report disconnection.
                        // Leaving the main stdin reader alive would look connected
                        // even though the observer could no longer do any work.
                        Environment.Exit(7);
                        return;
                    }
                }
                Thread.Sleep(65);
            }
        }
        private void Tick()
        {
            Context context = current;
            long now = clock.ElapsedMilliseconds;
            string code = context == null ? "suspended" : context.Gate(now);
            RawState raw = null;
            string mode = null;
            bool restored = false;
            WindowSnapshot snapshot = null;
            bool calibrationValid = context != null && context.Calibration.Valid;
            if (context == null) engine.Clear();
            else if (code == null)
            {
                code = interop.Capture(context, out snapshot);
                if (code == null && (!IsCurrent(context) || !interop.StillFocused(context, snapshot))) code = "waiting_focus";
                if (code == null)
                {
                    raw = snapshot.Raw;
                    mode = context.Calibration.ReadMode(raw);
                    if (context.Calibrating) { code = "calibrating"; engine.Clear(); }
                    else if (!calibrationValid) { code = "need_calibration"; engine.Clear(); }
                    else if (mode == null) { code = "unreadable"; engine.Pause(); }
                    else
                    {
                        engine.Bind(context, now);
                        EngineResult result = engine.Sample(mode, now);
                        code = result.Code;
                        restored = result.Restored;
                        if (result.Action != RestoreAction.None)
                        {
                            bool valid = IsCurrent(context) && interop.StillFocused(context, snapshot);
                            if (!valid) { engine.ActionFailed(); code = "restore_failed"; }
                            else if (result.Action == RestoreAction.SetIme)
                            {
                                // A delivery failure is allowed to reach the bounded,
                                // guarded Shift fallback; mode is still verified later.
                                interop.SetMode(context, snapshot, engine.Desired, delegate { return IsCurrent(context); });
                            }
                            else
                            {
                                if (!interop.ToggleShift(context, snapshot, delegate { return IsCurrent(context); }))
                                { engine.ActionFailed(); code = "restore_failed"; }
                            }
                        }
                        if (result.Remember != null && IsCurrent(context) && interop.StillFocused(context, snapshot))
                            Write(Json.Object("type", "remember", "seq", context.Sequence, "host", context.Host, "mode", result.Remember));
                    }
                }
            }
            if (code != "ready" && code != "restoring" && code != "calibrating") engine.Pause();
            // If a tab switch raced an API read, discard the sample and diagnostic.
            Context latestContext = current;
            if (context != null && !context.SameIdentity(latestContext))
            {
                context = latestContext; raw = null; mode = null; restored = false;
                calibrationValid = context != null && context.Calibration.Valid;
                code = context == null ? "suspended" : "waiting_focus";
            }
            long sequence;
            lock (stateGate) sequence = context == null ? highestSequence : context.Sequence;
            Dictionary<string, object> status = Json.Object("type", "status", "seq", sequence,
                "host", context == null ? null : context.Host, "code", code, "message", code,
                "mode", mode, "raw", raw == null ? null : raw.ToJson(), "restored", restored,
                "calibrationValid", calibrationValid);
            string serialized;
            lock (writeGate) serialized = writer.Serialize(status);
            if (serialized != previousStatus) { Write(status); previousStatus = serialized; }
            List<string> requests = new List<string>();
            lock (requestGate) while (diagnosticRequests.Count > 0) requests.Add(diagnosticRequests.Dequeue());
            foreach (string requestId in requests)
                Write(Json.Object("type", "diagnostics", "requestId", requestId, "version", Version,
                    "seq", sequence, "code", code, "raw", raw == null ? null : raw.ToJson(),
                    "calibrationValid", calibrationValid, "sampleAgeMs", raw == null ? -1 : clock.ElapsedMilliseconds - now,
                    "architecture", IntPtr.Size == 8 ? "x64" : "x86"));
        }
        private void Write(Dictionary<string, object> message)
        {
            if (stopped) return;
            try { lock (writeGate) writer.Write(output, message); }
            catch (IOException) { stopped = true; }
            catch (ObjectDisposedException) { stopped = true; }
        }
        public void Dispose()
        {
            stopped = true;
            if (worker.IsAlive) worker.Join(1000);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--self-test") return SelfTests.Run(args);
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return 3;
            using (Stream input = Console.OpenStandardInput())
            using (Stream output = Console.OpenStandardOutput())
            {
                Framing framing = new Framing();
                if (args.Length == 0 || args[0] != Controller.ExtensionOrigin)
                {
                    try { framing.Write(output, Json.Object("type", "error", "code", "unauthorized_origin", "message", "Start this helper through the Edge extension.")); }
                    catch { }
                    return 2;
                }
                bool created;
                Mutex mutex = null;
                try
                {
                    mutex = new Mutex(true, "Local\\EdgeImeMemory.NativeHost.v1", out created);
                    if (!created)
                    {
                        framing.Write(output, Json.Object("type", "error", "code", "already_running", "message", "The helper is already connected to another Edge profile."));
                        return 4;
                    }
                    using (Controller controller = new Controller(output))
                    {
                        controller.Start();
                        try
                        {
                            while (true)
                            {
                                Dictionary<string, object> message = framing.Read(input);
                                if (message == null) break;
                                controller.Command(message);
                            }
                        }
                        catch (Exception)
                        {
                            controller.ReportError("invalid_message", "Invalid or incomplete native message; reconnect the extension.");
                            return 5;
                        }
                    }
                    mutex.ReleaseMutex();
                    return 0;
                }
                catch (Exception)
                {
                    try { framing.Write(output, Json.Object("type", "error", "code", "startup_failed", "message", "The native helper could not start.")); }
                    catch { }
                    return 6;
                }
                finally { if (mutex != null) mutex.Dispose(); }
            }
        }
    }
}
