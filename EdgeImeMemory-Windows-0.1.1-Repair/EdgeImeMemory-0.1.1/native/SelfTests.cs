using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EdgeImeMemory
{
    internal static class SelfTests
    {
        private static readonly List<Dictionary<string, object>> results = new List<Dictionary<string, object>>();
        private static int failed;
        private static void Assert(bool value, string message)
        {
            if (!value) throw new Exception(message);
        }
        private static void Test(string name, Action test)
        {
            try { test(); results.Add(Json.Object("name", name, "passed", true)); }
            catch (Exception ex) { failed++; results.Add(Json.Object("name", name, "passed", false, "error", ex.Message)); }
        }
        private static void Throws(Action action)
        {
            bool threw = false;
            try { action(); } catch { threw = true; }
            Assert(threw, "Expected invalid input to be rejected.");
        }
        private static Calibration Cal(int zhConversion, int enConversion, int zhOpen, int enOpen)
        {
            return Calibration.Parse(Json.Object("zh", Json.Object("conversion", zhConversion, "open", zhOpen),
                "en", Json.Object("conversion", enConversion, "open", enOpen)));
        }
        private static Context Ctx(string desired, string strategy, long sequence)
        {
            return new Context {
                Sequence = sequence, Token = "tab-1/focus-1", Host = "chatgpt.com", Title = "Test page",
                Desired = desired, Strategy = strategy, Active = true, Editable = true, Secure = false,
                Composing = false, QuietMilliseconds = 500, ReceivedAt = 0, Calibration = Cal(1025, 1024, 1, 1)
            };
        }
        private static MemoryStream Bytes(params byte[] bytes) { return new MemoryStream(bytes); }

        public static int Run(string[] args)
        {
            results.Clear(); failed = 0;
            Test("framing Unicode byte length and round trip", delegate {
                Framing f = new Framing(); MemoryStream stream = new MemoryStream();
                f.Write(stream, Json.Object("type", "status", "message", "中文 / English\n"));
                byte[] bytes = stream.ToArray();
                int n = bytes[0] | bytes[1] << 8 | bytes[2] << 16 | bytes[3] << 24;
                Assert(n == bytes.Length - 4, "UTF-8 length must be bytes, not characters.");
                stream.Position = 0;
                Assert(Json.String(f.Read(stream), "message", "") == "中文 / English\n", "Round trip failed.");
                Assert(f.Read(stream) == null, "Clean EOF should terminate.");
            });
            Test("framing fragmented reads", delegate {
                Framing f = new Framing(); MemoryStream stream = new MemoryStream();
                f.Write(stream, Json.Object("type", "ping"));
                Dictionary<string, object> decoded = f.Read(new TinyReadStream(stream.ToArray()));
                Assert(Json.String(decoded, "type", "") == "ping", "Fragmented pipe read failed.");
            });
            Test("framing rejects partial header", delegate { Throws(delegate { new Framing().Read(Bytes(1, 0)); }); });
            Test("framing rejects partial payload", delegate { Throws(delegate { new Framing().Read(Bytes(3, 0, 0, 0, 123)); }); });
            Test("framing rejects oversized payload", delegate { Throws(delegate { new Framing().Read(Bytes(1, 0, 1, 0)); }); });
            Test("framing rejects signed overflow length", delegate { Throws(delegate { new Framing().Read(Bytes(255, 255, 255, 255)); }); });
            Test("framing rejects zero length", delegate { Throws(delegate { new Framing().Read(Bytes(0, 0, 0, 0)); }); });
            Test("framing rejects invalid UTF8", delegate { Throws(delegate { new Framing().Read(Bytes(1, 0, 0, 0, 255)); }); });
            Test("framing rejects nonobject JSON", delegate { Throws(delegate { new Framing().Read(Bytes(2, 0, 0, 0, 91, 93)); }); });
            Test("framing enforces output cap", delegate {
                Throws(delegate { new Framing().Write(new MemoryStream(), Json.Object("x", new string('x', 65536))); });
            });
            Test("calibration accepts changing conversion bit", delegate {
                Calibration c = Cal(1025, 1024, 1, 1);
                Assert(c.Valid && c.UsesConversion, "Conversion calibration invalid.");
                Assert(c.ReadMode(new RawState { Conversion = 1025, Open = 1 }) == "zh", "Chinese not recognized.");
                Assert(c.ReadMode(new RawState { Conversion = 1024, Open = 1 }) == "en", "English not recognized.");
            });
            Test("calibration rejects constant zeros", delegate { Assert(!Cal(0, 0, 0, 0).Valid, "Always-zero bridge must not be trusted."); });
            Test("calibration rejects unrelated conversion bit changes", delegate { Assert(!Cal(1024, 0, 1, 1).Valid, "Non-native flags are not language evidence."); });
            Test("calibration preserves actual user labels", delegate {
                Calibration c = Cal(0, 1, 1, 1);
                Assert(c.ReadMode(new RawState { Conversion = 0, Open = 1 }) == "zh", "Calibrated labels must win.");
            });
            Test("calibration can use distinct open states", delegate {
                Calibration c = Cal(0, 0, 1, 0);
                Assert(c.Valid && !c.UsesConversion, "Open mapping invalid.");
                Assert(c.ReadMode(new RawState { Conversion = 0, Open = 0 }) == "en", "Open mapping incorrect.");
            });
            Test("calibration rejects unverified closed context", delegate {
                Assert(Cal(1, 0, 1, 1).ReadMode(new RawState { Conversion = 1, Open = 0 }) == null, "Changed context must remain unknown.");
            });
            Test("setting conversion preserves other bits", delegate {
                Calibration c = Cal(1025, 1024, 1, 1);
                Assert(c.DesiredConversion(new RawState { Conversion = 0x419, Open = 1 }, "en") == 0x418, "Other conversion flags changed.");
                Assert(c.DesiredConversion(new RawState { Conversion = 0x418, Open = 1 }, "zh") == 0x419, "Native bit was not set.");
            });
            Test("context rejects URL paths as hostname", delegate {
                Assert(!Context.IsHostname("https://chatgpt.com/a?b=1") && !Context.IsHostname("CHATGPT.com"), "Invalid host accepted.");
                Assert(Context.IsHostname("chatgpt.com") && Context.IsHostname("127.0.0.1") && Context.IsHostname("[::1]"), "Valid host rejected.");
            });
            Test("context safe defaults and malformed values", delegate {
                Dictionary<string, object> d = Json.Object("seq", 1, "token", "x", "host", "chatgpt.com", "title", "A");
                Context c = Context.Parse(d, 0);
                Assert(!c.Active && !c.Editable && c.Secure && c.Composing, "Missing fields must not enable input changes.");
                d["seq"] = 1.5;
                Throws(delegate { Context.Parse(d, 0); });
            });
            Test("context TTL and composition gates", delegate {
                Context c = Ctx(null, "auto", 1);
                Assert(c.Gate(1201) == "stale", "Expired heartbeat accepted.");
                c.ReceivedAt = 1100; c.Composing = true;
                Assert(c.Gate(1201) == "composing", "Composition must stop actions.");
                c.Composing = false; c.Secure = true;
                Assert(c.Gate(1201) == "waiting_focus", "Password field accepted.");
            });
            Test("context keyboard quiet period uses local elapsed time", delegate {
                Context c = Ctx(null, "auto", 1); c.QuietMilliseconds = 0;
                Assert(c.Gate(149) == "keys_down" && c.Gate(150) == null, "Quiet interval wrong.");
            });
            Test("first visit learns stable state without changing it", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx(null, "auto", 1), 0);
                Assert(e.Sample("zh", 0).Action == RestoreAction.None, "Unexpected injection.");
                e.Sample("zh", 130);
                Assert(e.Sample("zh", 340).Remember == "zh", "First visit was not learned.");
                Assert(e.Sample("zh", 700).Remember == null, "Unchanged state emitted repeatedly.");
            });
            Test("known site restores before learning", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx("zh", "auto", 1), 0);
                e.Sample("en", 0);
                EngineResult set = e.Sample("en", 130);
                Assert(set.Action == RestoreAction.SetIme && set.Remember == null, "Restore action missing.");
                Assert(e.Sample("zh", 260).Restored, "Readback not recognized.");
                e.Sample("zh", 510);
                Assert(e.Sample("zh", 750).Remember == "zh", "Verified restore not learned.");
            });
            Test("manual Shift is remembered without restoration loop", delegate {
                Context c = Ctx("zh", "auto", 1); RestoreEngine e = new RestoreEngine(); e.Bind(c, 0);
                e.Sample("zh", 0); e.Sample("zh", 130); e.Sample("zh", 400);
                e.Sample("en", 450);
                EngineResult r = e.Sample("en", 700);
                Assert(r.Remember == "en" && r.Action == RestoreAction.None, "Manual switch was overridden.");
                c.Desired = "en"; e.Bind(c, 750);
                Assert(e.Sample("en", 800).Action == RestoreAction.None, "Heartbeat rearmed restore.");
            });
            Test("failed IME-only restore cannot overwrite saved memory", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx("zh", "ime", 1), 0);
                e.Sample("en", 0); e.Sample("en", 130);
                EngineResult r = e.Sample("en", 600);
                Assert(r.Code == "restore_failed" && r.Remember == null && r.Action == RestoreAction.None, "Failed restore leaked memory.");
                Assert(e.Sample("en", 10000).Remember == null, "Failure later became observation.");
            });
            Test("auto fallback toggles Shift at most once", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx("zh", "auto", 1), 0);
                e.Sample("en", 0); e.Sample("en", 130);
                Assert(e.Sample("en", 580).Action == RestoreAction.ToggleShift, "No fallback.");
                Assert(e.Sample("en", 700).Action == RestoreAction.None, "Repeated fallback.");
                Assert(e.Sample("en", 1300).Code == "restore_failed", "Unsuccessful fallback did not fail.");
                Assert(e.Sample("en", 1400).Action == RestoreAction.None, "Failure kept injecting.");
            });
            Test("Shift-only strategy bypasses setters", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx("en", "shift", 1), 0);
                e.Sample("zh", 0);
                Assert(e.Sample("zh", 130).Action == RestoreAction.ToggleShift, "Shift strategy used wrong operation.");
            });
            Test("new generation restores independently", delegate {
                RestoreEngine e = new RestoreEngine(); Context c = Ctx(null, "auto", 1); e.Bind(c, 0);
                e.Sample("en", 0); e.Sample("en", 130); e.Sample("en", 400);
                Context next = Ctx("zh", "auto", 2); e.Bind(next, 500);
                e.Sample("en", 500);
                Assert(e.Sample("en", 630).Action == RestoreAction.SetIme, "New generation failed to rearm.");
            });
            Test("unknown readings never become English memory", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx(null, "auto", 1), 0);
                EngineResult r = e.Sample(null, 1000);
                Assert(r.Remember == null && r.Action == RestoreAction.None && r.Code == "unreadable", "Unknown state treated as English.");
            });
            Test("pause breaks observational stability", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx(null, "auto", 1), 0);
                e.Sample("zh", 0); e.Sample("zh", 130); e.Pause();
                Assert(e.Sample("zh", 500).Remember == null, "Pause retained old stability evidence.");
                Assert(e.Sample("zh", 710).Remember == "zh", "Stable resumption not learned.");
            });
            Test("typing before first restore does not exhaust attempt budget", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx("zh", "auto", 1), 0);
                e.Sample("en", 0); e.Pause();
                Assert(e.Sample("en", 10000).Code == "restoring", "Quiet waiting was counted as a failed action.");
                Assert(e.Sample("en", 10130).Action == RestoreAction.SetIme, "Restore was never attempted after typing stopped.");
            });
            Test("long interruption after attempted restore does not inject late Shift", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx("zh", "auto", 1), 0);
                e.Sample("en", 0); e.Sample("en", 130); e.Pause();
                EngineResult r = e.Sample("en", 10000);
                Assert(r.Code == "restore_failed" && r.Action == RestoreAction.None && r.Remember == null, "Late fallback was injected.");
            });
            Test("rejected injection is terminal for generation", delegate {
                RestoreEngine e = new RestoreEngine(); e.Bind(Ctx("zh", "auto", 1), 0);
                e.Sample("en", 0); e.Sample("en", 130); e.ActionFailed();
                EngineResult r = e.Sample("en", 800);
                Assert(r.Code == "restore_failed" && r.Action == RestoreAction.None && r.Remember == null, "Rejected injection kept running.");
            });
            Test("INPUT structure architecture alignment", delegate {
                Assert(ImeInterop.InputStructureSize() == (IntPtr.Size == 8 ? 40 : 28), "SendInput structure size is incorrect.");
            });
            Dictionary<string, object> report = Json.Object("version", Controller.Version, "passed", results.Count - failed,
                "failed", failed, "windowsImeTested", false, "tests", results);
            string text = new Framing().Serialize(report);
            for (int i = 1; i + 1 < args.Length; i++)
                if (args[i] == "--self-test-report") File.WriteAllText(args[i + 1], text, new UTF8Encoding(false));
            try { Console.WriteLine(text); } catch { }
            return failed == 0 ? 0 : 1;
        }
        private sealed class TinyReadStream : MemoryStream
        {
            public TinyReadStream(byte[] bytes) : base(bytes) { }
            public override int Read(byte[] buffer, int offset, int count) { return base.Read(buffer, offset, Math.Min(1, count)); }
        }
    }
}
