using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BetterTablet.Core
{
    /// <summary>
    /// Pure math core (no OS dependencies) so it can be simulated and benchmarked.
    /// Positions are in millimetres; times are absolute milliseconds from one monotonic clock.
    ///
    /// No AggressiveOptimization here or in the engine: it discards the precompiled code, so the first pen report had
    /// to wait 3-4 ms for the JIT, and it turns profile-guided optimization off.
    ///
    /// Pipeline per report:
    ///   1. Sample clock: recover the tablet's own steady sample timing from jittery USB/OS arrival times.
    ///   2. One Euro stabilizer: steady when still, near-zero lag when moving.
    ///   3. Motion model: velocity (+ braking / curvature from acceleration) for upsampling and prediction.
    /// </summary>
    public sealed class LowLatencyCore
    {
        // ---------------- tunables ----------------
        public bool StabilizerEnabled = true;
        /// <summary>One Euro: cutoff (Hz) while still. Lower = steadier.</summary>
        public float MinCutoff = 10f;
        /// <summary>One Euro: how fast the cutoff rises with speed (Hz per mm/s). Higher = less lag when moving.</summary>
        public float Beta = 5f;
        /// <summary>Cutoff (Hz) for the speed estimate used by One Euro.</summary>
        public float DerivativeCutoff = 30f;
        /// <summary>
        /// Measured sensor noise (σ per axis, mm); 0 = unknown. Noise alone makes One Euro's speed estimate non-zero,
        /// which opens the filter up while the pen is still. Knowing the noise, that part of the speed is ignored:
        /// steadier at rest with no extra lag once the pen really moves.
        /// </summary>
        public float NoiseMm;

        /// <summary>How far ahead to predict (ms). 0 disables prediction.</summary>
        public float PredictionMs = 3f;
        /// <summary>Maximum distance prediction may push the cursor ahead (mm).</summary>
        public float PredictionMaxMm = 2f;
        /// <summary>0..1: how quickly the prediction velocity follows an accelerating pen (1 = instant).</summary>
        public float PredictionResponse = 0.6f;
        /// <summary>Use acceleration: brake into stops (less overshoot) and bend along curves.</summary>
        public bool DynamicPrediction = true;
        /// <summary>How much of the measured curvature to apply when extrapolating (0..1).</summary>
        public float CurveGain = 1f;

        /// <summary>
        /// The measured velocity is the average since the previous report, so it is half a sample period old. These say
        /// how much of that age to make up for with the measured acceleration (0..1): sideways (the turn made since)
        /// and along the path while braking. Braking uses half: all of it falls short when little prediction is used.
        /// </summary>
        public float TurnCatchUp = 1f, BrakeCatchUp = 0.5f;

        /// <summary>Speed (mm/ms) where the turn catch-up is at half strength: when slower, the measured turn is mostly noise.</summary>
        public float TurnCatchUpSpeed = 0.06f;

        /// <summary>Speed (mm/ms) below which motion is treated as noise/tremor and extrapolation fades out (0.02 = 20 mm/s).</summary>
        public float NoiseSpeed = 0.02f;
        /// <summary>Gap after which the pen is treated as freshly entering range.</summary>
        public float ResetGapMs = 50f;
        /// <summary>Initial guess of the tablet's sample period (CTL-480 ≈ 133 Hz).</summary>
        public double InitialPeriodMs = 7.5;
        /// <summary>When false, behave like a naive driver: use raw arrival times (for benchmarking only).</summary>
        public bool UseSampleClock = true;

        // ---------------- sample clock ----------------
        private double _period = 7.5;   // estimated sample period (ms)
        private double _sampleTime;     // estimated arrival time of the latest sample with minimal delivery delay
        private double _lastArrival;
        private double _jitterVar;
        private long _dropped;
        private int _periodSamples; // gaps seen so far: the first ones learn the period fast, then fine tracking

        // ---------------- motion state ----------------
        private bool _hasState, _hasVelocity;
        private Vector2 _filtered, _speedEst, _velocity, _lastVel, _accel;
        private float _velocityAge; // ms: half the time the latest velocity was measured over

        public bool HasState => _hasState;
        /// <summary>The tablet's report period has been measured (not just the initial guess).</summary>
        public bool PeriodLearned => _periodSamples >= 32;
        public double SamplePeriodMs => _period;
        public double SampleTimeMs => _sampleTime;
        public double ArrivalJitterMs => Math.Sqrt(_jitterVar);
        public long DroppedReports => _dropped;
        public Vector2 Filtered => _filtered;
        public Vector2 Velocity => _velocity;

        /// <summary>Pen left range: forget the motion, keep the learned sample clock.</summary>
        public void Reset() => _hasState = false;

        /// <summary>New device: forget everything, including the learned sample period.</summary>
        public void ResetAll()
        {
            _hasState = false;
            _period = InitialPeriodMs;
            _periodSamples = 0;
            _jitterVar = 0;
            _dropped = 0;
        }

        public void Push(Vector2 raw, double arrivalMs)
        {
            if (!IsFinite(raw))
                return;

            double gap = arrivalMs - _lastArrival;
            if (!_hasState || gap > ResetGapMs || gap < 0)
            {
                _hasState = true;
                _hasVelocity = false;
                if (_period <= 0) _period = InitialPeriodMs;
                _sampleTime = arrivalMs;
                _lastArrival = arrivalMs;
                _filtered = raw;
                _speedEst = _velocity = _lastVel = _accel = Vector2.Zero;
                return;
            }

            // ---- 1. sample clock ----
            float dt;
            if (UseSampleClock)
            {
                // Samples elapsed since the previous report: normally 1, more if reports were lost.
                int n = (int)Math.Max(1, Math.Round((arrivalMs - _sampleTime) / _period));
                if (n > 1) _dropped += n - 1;
                double expected = _sampleTime + n * _period;
                double err = arrivalMs - expected;
                // USB polling and OS scheduling can only make a report LATE, never early. So an early arrival
                // means our clock estimate runs late (follow fast), while a late one is mostly delivery delay (follow slowly).
                _sampleTime = expected + (err < 0 ? 0.5 : 0.03) * err;
                // Period: arrival-to-arrival spacing is unbiased (delivery jitter averages out).
                // Learn fast from the first gaps (in case the tablet is not exactly 133 Hz), then track slowly.
                if (_periodSamples < 32)
                {
                    if (gap > 1 && gap < 30)
                    {
                        _period += (gap - _period) * 0.2;
                        if (++_periodSamples == 32)
                            _dropped = 0; // drop counts during learning were guesses
                    }
                }
                else
                {
                    double observed = gap / n;
                    if (observed > _period * 0.7 && observed < _period * 1.3)
                        _period += (observed - _period) * 0.01;
                }
                _jitterVar += (err * err - _jitterVar) * 0.02;
                dt = (float)(n * _period);
            }
            else
            {
                _sampleTime = arrivalMs;
                dt = (float)Math.Max(gap, 0.25);
            }
            _lastArrival = arrivalMs;

            // ---- 2. One Euro stabilizer ----
            Vector2 prevFiltered = _filtered;
            if (StabilizerEnabled)
            {
                float dtS = dt / 1000f;
                Vector2 dx = (raw - _filtered) / dtS;
                float ad = Alpha(DerivativeCutoff, dtS);
                _speedEst = Vector2.Lerp(_speedEst, dx, ad);
                float moving = _speedEst.Length();
                if (NoiseMm > 0f)
                {
                    // Noise-only speed per axis after the derivative low-pass is σ/dt·√(a/(2-a)); its 2-D magnitude
                    // stays below ~2.5x that almost always (Rayleigh). Treat that much speed as "not moving".
                    float noiseSpeed = NoiseMm / dtS * MathF.Sqrt(ad / (2f - ad));
                    moving = MathF.Max(0f, moving - 2.5f * noiseSpeed);
                }
                float cutoff = MinCutoff + Beta * moving;
                _filtered = Vector2.Lerp(_filtered, raw, Alpha(cutoff, dtS));
            }
            else
            {
                _filtered = raw;
            }

            // ---- 3. motion model ----
            _velocityAge = dt * 0.5f;
            Vector2 newVel = (_filtered - prevFiltered) / dt;
            float speed = newVel.Length();
            if (speed < NoiseSpeed)
                newVel *= speed / NoiseSpeed; // fade out below tremor speed: no extrapolation of sensor noise

            if (_hasVelocity)
            {
                Vector2 rawAccel = (newVel - _lastVel) / dt;
                _accel = Vector2.Lerp(_accel, rawAccel, 0.5f);
            }
            _lastVel = newVel;
            _hasVelocity = true;

            float now = newVel.Length(), was = _velocity.Length();
            if (now <= was || now < 1e-9f || Vector2.Dot(newVel, _velocity) < 0f)
            {
                _velocity = newVel; // reversing or slowing down: follow instantly, never carry stale momentum
            }
            else
            {
                // Speeding up: only the speed follows gradually. The direction is always the newest one, or the
                // prediction would cut every curve.
                float eased = was + (now - was) * Math.Clamp(PredictionResponse, 0.01f, 1f);
                _velocity = newVel * (eased / now);
            }
        }

        /// <summary>Cursor position (mm) to show at time <paramref name="nowMs"/>.</summary>
        public Vector2 Output(double nowMs)
        {
            if (!_hasState)
                return _filtered;

            // Upsampling: follow the motion between reports, but never beyond one sample period
            // (if a report is late we hold position instead of running away).
            float between = (float)Math.Clamp(nowMs - _sampleTime, 0, _period);
            Vector2 offset = Displacement(between);

            if (PredictionMs > 0f)
            {
                Vector2 predict = Displacement(between + PredictionMs) - offset;
                float len = predict.Length();
                float max = Math.Max(PredictionMaxMm, 0f);
                if (len > max && len > 0f)
                    predict *= max / len;
                offset += predict;
            }

            return _filtered + offset;
        }

        /// <summary>Expected travel over the next <paramref name="t"/> ms.</summary>
        private Vector2 Displacement(float t)
        {
            Vector2 v = _velocity;
            float s = v.Length();
            if (!DynamicPrediction || s < 1e-6f || t <= 0f)
                return v * t;

            Vector2 dir = v / s;
            float along = Vector2.Dot(_accel, dir);

            // Braking: if the pen is decelerating, it will stop after s/decel ms; never extrapolate past the stop.
            // Speeding up is NOT extrapolated (that is where overshoot comes from).
            float dist;
            if (along < 0f)
            {
                float decel = -along;
                s = MathF.Max(0f, s - decel * _velocityAge * BrakeCatchUp); // it kept braking since that velocity
                float tt = MathF.Min(t, s / decel);
                dist = s * tt - 0.5f * decel * tt * tt;
            }
            else
            {
                dist = s * t;
            }

            // Curvature: bend the path toward the side the pen is turning (circles, sliders).
            Vector2 perp = _accel - dir * along;
            float v2 = v.LengthSquared();
            float catchUp = TurnCatchUp * v2 / (v2 + TurnCatchUpSpeed * TurnCatchUpSpeed);
            Vector2 bend = perp * ((0.5f * t + _velocityAge * catchUp) * t * CurveGain);
            float bendLen = bend.Length();
            float bendMax = dist * 0.5f; // a bend can never exceed half the travel: keeps noise harmless
            if (bendLen > bendMax && bendLen > 0f)
                bend *= bendMax / bendLen;

            return dir * dist + bend;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Alpha(float cutoffHz, float dtS)
        {
            float tau = 1f / (2f * MathF.PI * Math.Max(cutoffHz, 0.001f));
            return 1f / (1f + tau / dtS);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFinite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);
    }
}
