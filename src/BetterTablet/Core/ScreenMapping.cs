using System;

namespace BetterTablet.Core
{
    /// <summary>One axis of the mapping from virtual-desktop pixels to SendInput's absolute 0..65535 range.</summary>
    public readonly struct ScreenAxis
    {
        private readonly double _origin, _scale;
        private readonly int _min, _max;

        /// <param name="origin">Virtual desktop start (px).</param>
        /// <param name="size">Virtual desktop size (px).</param>
        /// <param name="start">Mapped display start (px).</param>
        /// <param name="length">Mapped display size (px).</param>
        /// <param name="clip">Keep the cursor on the mapped display.</param>
        public ScreenAxis(double origin, double size, double start, double length, bool clip)
        {
            _origin = origin;
            _scale = 65536.0 / Math.Max(1, size);
            _min = 0;
            _max = 65535;
            if (!clip) return;
            // Windows rounds down to a pixel, and start + length is already the next monitor's first pixel:
            // use exactly the values that land on the display's own pixels.
            _min = (int)Math.Clamp(Math.Ceiling((start - origin) * _scale), 0, 65535);
            _max = (int)Math.Clamp(Math.Ceiling((start + length - origin) * _scale) - 1, _min, 65535);
        }

        public int ToAbsolute(double px) => (int)Math.Clamp(Math.Round((px - _origin) * _scale), _min, _max);
    }
}
