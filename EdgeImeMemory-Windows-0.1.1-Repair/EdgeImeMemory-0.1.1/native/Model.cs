// Edge IME Memory. Local-only helper for Microsoft Edge and Microsoft Pinyin.
// .NET Framework 4.x / C# 5. No third-party runtime or NuGet packages.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace EdgeImeMemory
{
    internal sealed class RawState
    {
        public int Conversion;
        public int Open;
        public string Layout = "0804";
        public Dictionary<string, object> ToJson()
        {
            return Json.Object("conversion", Conversion, "open", Open, "layout", Layout);
        }
        public static RawState Parse(object value)
        {
            Dictionary<string, object> obj = value as Dictionary<string, object>;
            if (obj == null) return null;
            int conversion = Json.Int(obj, "conversion", -1);
            int open = Json.Int(obj, "open", -1);
            if (conversion < 0 || conversion > 65535 || (open != 0 && open != 1)) return null;
            return new RawState { Conversion = conversion, Open = open };
        }
    }

    internal sealed class Calibration
    {
        public RawState Chinese;
        public RawState English;
        public bool UsesConversion;
        public bool Valid;
        public static Calibration Parse(object value)
        {
            Calibration result = new Calibration();
            Dictionary<string, object> obj = value as Dictionary<string, object>;
            if (obj == null) return result;
            object raw;
            if (obj.TryGetValue("zh", out raw)) result.Chinese = RawState.Parse(raw);
            if (obj.TryGetValue("en", out raw)) result.English = RawState.Parse(raw);
            if (result.Chinese == null || result.English == null) return result;
            result.UsesConversion = (result.Chinese.Conversion & 1) != (result.English.Conversion & 1);
            result.Valid = result.UsesConversion || result.Chinese.Open != result.English.Open;
            return result;
        }
        public string ReadMode(RawState raw)
        {
            if (!Valid || raw == null) return null;
            if (UsesConversion)
            {
                // When calibration saw the same open status in both modes, a different
                // status now is not verified. E.g. some password controls close the IME.
                if (Chinese.Open == English.Open && raw.Open != Chinese.Open) return null;
                return (raw.Conversion & 1) == (Chinese.Conversion & 1) ? "zh" : "en";
            }
            return raw.Open == Chinese.Open ? "zh" : "en";
        }
        public int DesiredConversion(RawState current, string mode)
        {
            int bit = (mode == "zh" ? Chinese.Conversion : English.Conversion) & 1;
            return (current.Conversion & ~1) | bit;
        }
        public int DesiredOpen(string mode) { return mode == "zh" ? Chinese.Open : English.Open; }
        public string Fingerprint()
        {
            if (!Valid) return "invalid";
            return Chinese.Conversion + "/" + Chinese.Open + "/" + English.Conversion + "/" + English.Open;
        }
    }

    internal sealed class Context
    {
        public long Sequence;
        public string Token;
        public string Host;
        public string Title;
        public string Desired;
        public string Strategy;
        public bool Active;
        public bool Editable;
        public bool Secure;
        public bool Composing;
        public bool Calibrating;
        public int QuietMilliseconds;
        public long ReceivedAt;
        public Calibration Calibration;
        public static Context Parse(Dictionary<string, object> obj, long receivedAt)
        {
            long seq = Json.Long(obj, "seq", -1);
            if (seq < 0 || seq > 9007199254740991L) throw new FormatException("Invalid sequence.");
            string token = Json.String(obj, "token", "");
            string host = Json.String(obj, "host", "");
            string title = Json.String(obj, "title", "");
            bool calibrating = Json.Bool(obj, "calibrating", false);
            if (token.Length == 0 || token.Length > 512) throw new FormatException("Invalid context token.");
            if (title.Length == 0 || title.Length > 2048) throw new FormatException("Missing or oversized title.");
            if (calibrating)
            {
                if (host != "__calibration__") throw new FormatException("Invalid calibration context.");
            }
            else if (!IsHostname(host)) throw new FormatException("Invalid hostname.");
            string desired = Json.String(obj, "desired", null);
            if (desired != null && desired != "zh" && desired != "en") throw new FormatException("Invalid desired mode.");
            string strategy = Json.String(obj, "strategy", "auto");
            if (strategy != "auto" && strategy != "ime" && strategy != "shift") throw new FormatException("Invalid strategy.");
            object cal;
            obj.TryGetValue("calibration", out cal);
            return new Context
            {
                Sequence = seq, Token = token, Host = host, Title = title, Desired = desired,
                Strategy = strategy, Active = Json.Bool(obj, "active", false),
                Editable = Json.Bool(obj, "editable", false), Secure = Json.Bool(obj, "secure", true),
                Composing = Json.Bool(obj, "composing", true), Calibrating = calibrating,
                QuietMilliseconds = Math.Max(0, Math.Min(60000, Json.Int(obj, "quietMs", 0))),
                ReceivedAt = receivedAt, Calibration = Calibration.Parse(cal)
            };
        }
        public static bool IsHostname(string value)
        {
            if (String.IsNullOrEmpty(value) || value.Length > 253 || value != value.ToLowerInvariant()) return false;
            if (value[0] == '.' || value[value.Length - 1] == '.') return false;
            foreach (char c in value)
                if (!(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '-' && c != '.' && c != ':' && c != '[' && c != ']') return false;
            return true;
        }
        public bool SameIdentity(Context other)
        {
            return other != null && Sequence == other.Sequence && Token == other.Token && Host == other.Host && Calibrating == other.Calibrating;
        }
        public string Gate(long now)
        {
            if (now - ReceivedAt > 1200 || now < ReceivedAt) return "stale";
            if (!Active) return "suspended";
            if (!Editable || Secure) return "waiting_focus";
            if (Composing) return "composing";
            if ((long)QuietMilliseconds + now - ReceivedAt < 150) return "keys_down";
            return null;
        }
    }

    internal static class Json
    {
        public static Dictionary<string, object> Object(params object[] pairs)
        {
            Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
            for (int i = 0; i < pairs.Length; i += 2) result.Add((string)pairs[i], pairs[i + 1]);
            return result;
        }
        public static string String(Dictionary<string, object> obj, string key, string fallback)
        {
            object value; return obj.TryGetValue(key, out value) && value is string ? (string)value : fallback;
        }
        public static bool Bool(Dictionary<string, object> obj, string key, bool fallback)
        {
            object value; return obj.TryGetValue(key, out value) && value is bool ? (bool)value : fallback;
        }
        public static int Int(Dictionary<string, object> obj, string key, int fallback)
        {
            long value = Long(obj, key, fallback);
            return value >= Int32.MinValue && value <= Int32.MaxValue ? (int)value : fallback;
        }
        public static long Long(Dictionary<string, object> obj, string key, long fallback)
        {
            object value;
            if (!obj.TryGetValue(key, out value) || value == null || value is bool || value is string) return fallback;
            try
            {
                decimal number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                if (Decimal.Truncate(number) != number || number < Int64.MinValue || number > Int64.MaxValue) return fallback;
                return (long)number;
            }
            catch { return fallback; }
        }
    }
}
