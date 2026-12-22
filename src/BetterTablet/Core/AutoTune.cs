using System;
using System.Numerics;

namespace BetterTablet.Core
{
    /// <summary>
    /// Per-tablet, per-setup tuning from measurements instead of one-size-fits-all defaults:
    /// the tablet's real report period (learned by the sample clock), its sensor noise (<see cref="NoiseMeter"/>),
    /// and how many screen pixels one millimetre of tablet becomes with the current area and display.
    /// </summary>
    public static class AutoTune
    {
        /// <param name="PeriodMs">Tablet report period (ms).</param>
        /// <param name="NoiseMm">Sensor noise, σ per axis (mm).</param>
        /// <param name="PxPerMm">Screen pixels per tablet millimetre (area → display scale).</param>
        /// <param name="HighResTimer">Whether the 0.5 ms waitable timer is available for upsampling.</param>
        public readonly record struct Input(double PeriodMs, double NoiseMm, double PxPerMm, bool HighResTimer);

        /// <summary>RMS cursor shake per axis (screen pixels) allowed while the pen is held still.</summary>
        public const double BalancedJitterPx = 0.25;

        public static FilterSettings Recommend(Input x) => Build(x, BalancedJitterPx, 1.0, 0.6);

        public static FilterSettings Preset(string name, Input x) => name switch
        {
            "raw" => new FilterSettings
            {
                Upsample = false, UpsampleHz = x.HighResTimer ? 1000 : 500, PredictionMs = 0, PredictionMaxMm = 0,
                PredictionResponse = 0.6, DynamicPrediction = false, Stabilizer = false, MinCutoff = 10, Beta = 5,
            },
            "stable" => Build(x, 0.1, 0.5, 0.5),
            // ≈ the simulated optimum (prediction ≈ 90-99% of the modelled total latency at every report rate).
            "fast" => Build(x, 0.4, 1.65, 0.8),
            _ => Recommend(x),
        };

        /// <summary>True when applying <paramref name="a"/> instead of <paramref name="b"/> would change the feel noticeably.</summary>
        public static bool Differs(FilterSettings a, FilterSettings b) =>
            a.Upsample != b.Upsample || Math.Abs(a.UpsampleHz - b.UpsampleHz) > 1 ||
            Math.Abs(a.PredictionMs - b.PredictionMs) >= 0.25 || Math.Abs(a.PredictionMaxMm - b.PredictionMaxMm) >= 0.25 ||
            Math.Abs(a.PredictionResponse - b.PredictionResponse) >= 0.05 || a.DynamicPrediction != b.DynamicPrediction ||
            a.Stabilizer != b.Stabilizer || Math.Abs(a.MinCutoff - b.MinCutoff) > Math.Max(0.5, 0.1 * b.MinCutoff) ||
            Math.Abs(a.Beta - b.Beta) >= 0.5;

        private static FilterSettings Build(Input x, double jitterPx, double predictionScale, double response)
        {
            double period = Math.Clamp(x.PeriodMs > 0 ? x.PeriodMs : 7.5, 1, 20);
            var f = new FilterSettings
            {
                Upsample = true,
                // Without the high-resolution timer, 1 ms ticks are too coarse for a clean 1000 Hz.
                UpsampleHz = x.HighResTimer ? 1000 : 500,
                PredictionResponse = response,
                DynamicPrediction = true,
                Stabilizer = true,
                AutoTuned = true,
            };

            // Prediction makes up for latency we cannot observe: the tablet's own sensing + processing delay (about
            // half a scan period plus ~1 ms) and USB delivery (~0.5 ms), so it scales with the scan period.
            // Anchored at 3 ms for a 133 Hz tablet, the value tested on the CTL-480; more starts to overshoot stops.
            double latency = period / 2 + 1.5;
            f.PredictionMs = RoundTo(Math.Clamp(3.0 * latency / (7.5 / 2 + 1.5) * predictionScale, 0.5, 8), 0.5);
            f.PredictionMaxMm = RoundTo(Math.Clamp(f.PredictionMs * 0.67, 1, 5), 0.5);

            double pxPerMm = Math.Max(x.PxPerMm, 0.1);
            TuneStabilizer(f, period, Math.Max(x.NoiseMm, 0.0005), jitterPx / pxPerMm);
            return f;
        }

        /// <summary>
        /// Pick the lightest smoothing (highest cutoff = least lag) that keeps a still pen's cursor within the target,
        /// by running the real filter on a simulated still pen with this tablet's noise and report rate.
        /// </summary>
        private static void TuneStabilizer(FilterSettings f, double periodMs, double noiseMm, double targetMm)
        {
            const double MaxCutoff = 40, MinCutoffFloor = 1, BetaFloor = 2;
            f.Beta = 5;
            if (StillJitterMm(f, periodMs, noiseMm, MaxCutoff, f.Beta) <= targetMm)
            {
                f.MinCutoff = MaxCutoff; // quiet tablet for this area: barely any smoothing needed
                return;
            }

            if (StillJitterMm(f, periodMs, noiseMm, MinCutoffFloor, f.Beta) > targetMm)
            {
                // Very noisy for this area/screen: also open the filter up more slowly when moving. Not below
                // BetaFloor though: lag on slow aim is worse than a slightly restless still cursor.
                double lo = BetaFloor, hi = 5;
                for (int i = 0; i < 8; i++)
                {
                    double mid = (lo + hi) / 2;
                    if (StillJitterMm(f, periodMs, noiseMm, MinCutoffFloor, mid) <= targetMm) lo = mid; else hi = mid;
                }
                f.Beta = FloorTo(lo, 0.5);
                f.MinCutoff = MinCutoffFloor;
                return;
            }

            double cLo = MinCutoffFloor, cHi = MaxCutoff;
            for (int i = 0; i < 12; i++)
            {
                double mid = (cLo + cHi) / 2;
                if (StillJitterMm(f, periodMs, noiseMm, mid, f.Beta) <= targetMm) cLo = mid; else cHi = mid;
            }
            f.MinCutoff = Math.Max(MinCutoffFloor, FloorTo(cLo, 0.5)); // slider steps are 0.5 Hz; round toward steadier
        }

        /// <summary>
        /// RMS cursor shake per axis (mm) of a perfectly still pen with white sensor noise, through the real filter
        /// (stabilizer, prediction and upsampling): sampled at each report and half-way to the next one.
        /// </summary>
        public static double StillJitterMm(FilterSettings f, double periodMs, double noiseMm, double minCutoff, double beta)
        {
            var core = new LowLatencyCore();
            f.ApplyTo(core);
            core.MinCutoff = (float)minCutoff;
            core.Beta = (float)beta;
            core.NoiseMm = (float)noiseMm; // the engine gives the filter the measured noise too
            core.InitialPeriodMs = periodMs;
            core.ResetAll();

            uint seed = 0x9E3779B9; // fixed: the same input always gives the same recommendation
            var center = new Vector2(50, 50);
            double sum = 0;
            int n = 0;
            for (int i = 0; i < 1200; i++)
            {
                double t = 1000 + i * periodMs;
                var noise = new Vector2((float)(noiseMm * Gauss(ref seed)), (float)(noiseMm * Gauss(ref seed)));
                core.Push(center + noise, t);
                if (i < 150) continue; // let the filter settle
                for (int k = 0; k < 2; k++)
                {
                    var d = core.Output(t + k * periodMs * 0.5) - center;
                    sum += d.X * (double)d.X + d.Y * (double)d.Y;
                    n += 2;
                }
            }
            return Math.Sqrt(sum / n);
        }

        private static double RoundTo(double v, double step) => Math.Round(v / step) * step;
        private static double FloorTo(double v, double step) => Math.Floor(v / step + 1e-9) * step;

        private static double Uniform(ref uint s)
        {
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            return (s + 0.5) / 4294967296.0;
        }

        private static double Gauss(ref uint s) => Math.Sqrt(-2 * Math.Log(Uniform(ref s))) * Math.Cos(2 * Math.PI * Uniform(ref s));
    }
}
