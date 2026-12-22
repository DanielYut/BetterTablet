using System;
using System.Numerics;

namespace Legacy
{
    /// <summary>
    /// Pure math core (no OTD dependencies) so it can be simulated and tested.
    /// All positions are in millimetres, all times in milliseconds.
    /// </summary>
    public sealed class LowLatencyCore
    {
        // --- Tunables ---
        public bool StabilizerEnabled = true;
        /// <summary>One Euro: cutoff (Hz) while the pen is still. Lower = steadier, but slight drift-lag when barely moving.</summary>
        public float MinCutoff = 10f;
        /// <summary>One Euro: how fast cutoff rises with speed (Hz per mm/s). Higher = less lag while moving.</summary>
        public float Beta = 5f;
        /// <summary>Cutoff (Hz) for the speed estimate used by One Euro.</summary>
        public float DerivativeCutoff = 30f;

        /// <summary>How far ahead to predict, in ms. 0 disables prediction.</summary>
        public float PredictionMs = 3f;
        /// <summary>Maximum distance the prediction may move the cursor ahead, in mm.</summary>
        public float PredictionMaxMm = 2f;
        /// <summary>0..1: how quickly the prediction velocity follows new reports (1 = raw velocity).</summary>
        public float PredictionResponse = 0.6f;

        /// <summary>Speed (mm/ms) below which prediction/upsampling fades out. 0.02 mm/ms = 20 mm/s.</summary>
        public float NoiseSpeed = 0.02f;

        /// <summary>Gap after which the pen is treated as freshly entering range (state reset).</summary>
        public float ResetGapMs = 50f;

        // --- State ---
        private bool _hasState;
        private Vector2 _lastRaw;
        private Vector2 _filtered;
        private Vector2 _speedEst;      // One Euro derivative (mm/s)
        private Vector2 _velocity;      // prediction velocity (mm/ms)
        private float _reportIntervalMs = 7.5f;

        public Vector2 Filtered => _filtered;
        public Vector2 Velocity => _velocity;
        public float ReportIntervalMs => _reportIntervalMs;

        public void Reset() => _hasState = false;

        /// <summary>Feed a new raw report. dtMs = time since previous report.</summary>
        public void Push(Vector2 raw, float dtMs)
        {
            if (!_hasState || dtMs <= 0f || dtMs > ResetGapMs || !IsFinite(raw))
            {
                _hasState = IsFinite(raw);
                _lastRaw = raw;
                _filtered = raw;
                _speedEst = Vector2.Zero;
                _velocity = Vector2.Zero;
                return;
            }

            // Track the real report interval (used to bound upsampled extrapolation).
            _reportIntervalMs += (Math.Clamp(dtMs, 1f, 30f) - _reportIntervalMs) * 0.1f;

            Vector2 prevFiltered = _filtered;
            _lastRaw = raw;

            // ---- One Euro stabilizer ----
            if (StabilizerEnabled)
            {
                float dtS = dtMs / 1000f;
                Vector2 dx = (raw - _filtered) / dtS;
                _speedEst = Vector2.Lerp(_speedEst, dx, Alpha(DerivativeCutoff, dtS));
                float cutoff = MinCutoff + Beta * _speedEst.Length();
                _filtered = Vector2.Lerp(_filtered, raw, Alpha(cutoff, dtS));
            }
            else
            {
                _filtered = raw;
            }

            // ---- Prediction velocity, from the stabilized path (so sensor noise is not amplified) ----
            Vector2 newVel = (_filtered - prevFiltered) / dtMs;
            // Below ~NoiseSpeed the motion is mostly sensor noise / hand tremor: fade prediction out smoothly.
            float speed = newVel.Length();
            if (speed < NoiseSpeed)
                newVel *= speed / NoiseSpeed;
            if (Vector2.Dot(newVel, _velocity) < 0f || newVel.LengthSquared() < _velocity.LengthSquared())
                _velocity = newVel; // reversing or slowing down: follow instantly, never carry stale momentum (no overshoot on stops)
            else
                _velocity += (newVel - _velocity) * Math.Clamp(PredictionResponse, 0.01f, 1f);
        }

        /// <summary>
        /// Output position at <paramref name="sinceReportMs"/> after the last report
        /// (0 = right when it arrived; &gt;0 = upsampled tick in between reports).
        /// </summary>
        public Vector2 Output(float sinceReportMs)
        {
            if (!_hasState)
                return _lastRaw;

            // Upsampling: fill the gap between reports, but never beyond one report interval
            // (if a report is late we hold position instead of running away).
            float between = Math.Min(Math.Max(sinceReportMs, 0f), _reportIntervalMs);
            Vector2 offset = _velocity * between;

            // Prediction: look ahead PredictionMs, capped to PredictionMaxMm to limit overshoot.
            if (PredictionMs > 0f)
            {
                Vector2 predict = _velocity * PredictionMs;
                float len = predict.Length();
                float max = Math.Max(PredictionMaxMm, 0f);
                if (len > max && len > 0f)
                    predict *= max / len;
                offset += predict;
            }

            return _filtered + offset;
        }

        private static float Alpha(float cutoffHz, float dtS)
        {
            float tau = 1f / (2f * MathF.PI * Math.Max(cutoffHz, 0.001f));
            return 1f / (1f + tau / dtS);
        }

        private static bool IsFinite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);
    }
}
