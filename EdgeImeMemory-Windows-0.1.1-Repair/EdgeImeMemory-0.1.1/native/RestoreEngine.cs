using System;

namespace EdgeImeMemory
{
    internal enum RestoreAction { None, SetIme, ToggleShift }
    internal sealed class EngineResult
    {
        public RestoreAction Action;
        public string Remember;
        public string Code;
        public bool Restored;
    }

    // Pure, deterministic engine. Every side effect happens in the controller after
    // a second foreground/context check. Heartbeats never reset an operation.
    internal sealed class RestoreEngine
    {
        private enum Stage { Preparing, ImeWait, ShiftWait, Observing, Failed }
        private Context identity;
        private Stage stage;
        private string desired;
        private string strategy;
        private string calibrationFingerprint;
        private string candidate;
        private long candidateSince;
        private long phaseSince;
        private long actionStartedAt;
        private string lastRemembered;
        private bool didRestore;
        public string Desired { get { return desired; } }

        public void Bind(Context context, long now)
        {
            string fingerprint = context.Calibration.Fingerprint();
            if (identity != null && identity.SameIdentity(context) && fingerprint == calibrationFingerprint && context.Strategy == strategy) return;
            identity = context;
            desired = context.Desired;
            strategy = context.Strategy;
            calibrationFingerprint = fingerprint;
            candidate = null; lastRemembered = null; didRestore = false;
            stage = Stage.Preparing; phaseSince = now; actionStartedAt = -1;
        }
        public void Clear() { identity = null; candidate = null; }
        public void Pause() { candidate = null; }
        private void Track(string mode, long now)
        {
            if (candidate != mode) { candidate = mode; candidateSince = now; }
        }
        private EngineResult Result(string code, RestoreAction action, string remember)
        {
            return new EngineResult { Code = code, Action = action, Remember = remember, Restored = didRestore };
        }
        private void Observe(long now, bool restored)
        {
            stage = Stage.Observing; phaseSince = now; candidate = null; didRestore = restored;
        }
        public EngineResult Sample(string mode, long now)
        {
            if (identity == null || mode == null) { Pause(); return Result("unreadable", RestoreAction.None, null); }
            if (stage == Stage.Failed) return Result("restore_failed", RestoreAction.None, null);
            // Waiting for the user to stop typing is not a failed restore attempt.
            // The deadline begins only when we actually request a state change.
            if ((stage == Stage.ImeWait || stage == Stage.ShiftWait) && now - actionStartedAt > 5000)
            {
                stage = Stage.Failed; return Result("restore_failed", RestoreAction.None, null);
            }
            Track(mode, now);
            if (stage == Stage.Preparing)
            {
                if (now - candidateSince < 120) return Result("restoring", RestoreAction.None, null);
                if (desired == null || desired == mode)
                {
                    Observe(now, desired != null);
                    Track(mode, now);
                    return Result("ready", RestoreAction.None, null);
                }
                phaseSince = actionStartedAt = now; candidate = null;
                if (strategy == "shift") { stage = Stage.ShiftWait; return Result("restoring", RestoreAction.ToggleShift, null); }
                stage = Stage.ImeWait;
                return Result("restoring", RestoreAction.SetIme, null);
            }
            if (stage == Stage.ImeWait)
            {
                if (mode == desired && now - phaseSince >= 100)
                {
                    Observe(now, true); return Result("ready", RestoreAction.None, null);
                }
                if (now - phaseSince >= 450)
                {
                    if (strategy == "auto")
                    {
                        phaseSince = now; candidate = null; stage = Stage.ShiftWait;
                        return Result("restoring", RestoreAction.ToggleShift, null);
                    }
                    stage = Stage.Failed; return Result("restore_failed", RestoreAction.None, null);
                }
                return Result("restoring", RestoreAction.None, null);
            }
            if (stage == Stage.ShiftWait)
            {
                if (mode == desired && now - phaseSince >= 100)
                {
                    Observe(now, true); return Result("ready", RestoreAction.None, null);
                }
                if (now - phaseSince >= 700)
                {
                    stage = Stage.Failed; return Result("restore_failed", RestoreAction.None, null);
                }
                return Result("restoring", RestoreAction.None, null);
            }
            // The post-restore grace period prevents stale bridge replies from
            // being saved as deliberate manual changes.
            long grace = didRestore ? 250 : 0;
            if (now - candidateSince >= 200 && now - phaseSince >= grace && mode != lastRemembered)
            {
                lastRemembered = mode;
                return Result("ready", RestoreAction.None, mode);
            }
            return Result("ready", RestoreAction.None, null);
        }
        public void ActionFailed()
        {
            // Native IME delivery can succeed without changing mode; normal
            // readback handles that. A rejected Shift injection is terminal.
            stage = Stage.Failed;
            candidate = null;
        }
    }
}
