using System;
using System.Numerics;

namespace BetterTablet.Core
{
    /// <summary>
    /// Measures a tablet's sensor noise from normal use: no calibration step needed.
    /// Uses second differences (p[n] - 2p[n-1] + p[n-2]): constant-velocity motion cancels out exactly and slow
    /// hand motion almost entirely, while white sensor noise of σ per axis shows up with variance 6σ².
    /// Only nearly-still moments are used, so the estimate is not polluted by fast strokes.
    /// </summary>
    public sealed class NoiseMeter
    {
        /// <summary>Reports moving more than this (mm per report) are not "still" enough to measure noise.</summary>
        public double StillStepMm = 0.1;
        public int ReadySamples = 200;
        /// <summary>Reports right after the pen enters range are still settling: skip them.</summary>
        public int SettleReports = 4;

        private Vector2 _p1, _p2;
        private int _run;
        private double _var;
        private int _samples;

        public double NoiseMm => Math.Sqrt(_var);
        public int Samples => _samples;
        public bool Ready => _samples >= ReadySamples;

        public void Reset()
        {
            _run = 0;
            _var = 0;
            _samples = 0;
        }

        /// <summary>The pen left range or reports were interrupted: the next samples start a new run.</summary>
        public void Break() => _run = 0;

        public void Add(Vector2 p)
        {
            if (_run >= 2 + SettleReports && (p - _p1).LengthSquared() < StillStepMm * StillStepMm)
            {
                Vector2 d2 = p - 2 * _p1 + _p2;
                double v = (d2.X * (double)d2.X + d2.Y * (double)d2.Y) / 12.0; // two axes, 6σ² each
                _samples++;
                // Plain average while warming up, then a slow moving average (~100 reports).
                double k = _samples < 100 ? 1.0 / _samples : 0.01;
                _var += (v - _var) * k;
            }
            _p2 = _p1;
            _p1 = p;
            _run++;
        }
    }
}
