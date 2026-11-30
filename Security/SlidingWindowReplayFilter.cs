using System;

namespace VibeDesk.Security
{
    /// <summary>
    /// WireGuard/DTLS-style 128-packet sliding window replay filter for unreliable UDP packets,
    /// plus strict monotonic validation mode for reliable ordered packets.
    /// </summary>
    public sealed class SlidingWindowReplayFilter
    {
        public const int WindowSize = 128;

        private readonly object _lock = new();
        private readonly bool _strictMonotonic;
        private ulong _maxCounter;
        private ulong _bitmapLow;  // offsets 0..63 behind _maxCounter
        private ulong _bitmapHigh; // offsets 64..127 behind _maxCounter

        public SlidingWindowReplayFilter(bool strictMonotonic = false)
        {
            _strictMonotonic = strictMonotonic;
        }

        /// <summary>
        /// Checks whether the counter is valid and not replayed WITHOUT advancing the window.
        /// Call Accept() after AEAD tag verification succeeds so forged packets cannot shift the window!
        /// </summary>
        public bool IsValidCandidate(ulong counter)
        {
            if (counter == 0) return false;

            lock (_lock)
            {
                if (_strictMonotonic)
                {
                    return counter > _maxCounter;
                }

                if (counter > _maxCounter)
                {
                    return true;
                }

                ulong diff = _maxCounter - counter;
                if (diff >= WindowSize)
                {
                    return false;
                }

                if (diff < 64)
                {
                    return (_bitmapLow & (1UL << (int)diff)) == 0;
                }
                else
                {
                    return (_bitmapHigh & (1UL << (int)(diff - 64))) == 0;
                }
            }
        }

        /// <summary>
        /// Marks the counter as seen and advances the sliding window. Must be called ONLY after AEAD authentication succeeds.
        /// </summary>
        public bool TryAccept(ulong counter)
        {
            if (counter == 0) return false;

            lock (_lock)
            {
                if (_strictMonotonic)
                {
                    if (counter <= _maxCounter) return false;
                    _maxCounter = counter;
                    return true;
                }

                if (counter > _maxCounter)
                {
                    ulong shift = counter - _maxCounter;
                    if (shift >= WindowSize)
                    {
                        _bitmapLow = 1UL;
                        _bitmapHigh = 0UL;
                    }
                    else if (shift >= 64)
                    {
                        int s = (int)(shift - 64);
                        _bitmapHigh = _bitmapLow << s;
                        _bitmapLow = 1UL;
                    }
                    else
                    {
                        int s = (int)shift;
                        _bitmapHigh = (_bitmapHigh << s) | (_bitmapLow >> (64 - s));
                        _bitmapLow = (_bitmapLow << s) | 1UL;
                    }

                    _maxCounter = counter;
                    return true;
                }

                ulong diff = _maxCounter - counter;
                if (diff >= WindowSize)
                {
                    return false;
                }

                if (diff < 64)
                {
                    ulong mask = 1UL << (int)diff;
                    if ((_bitmapLow & mask) != 0) return false;
                    _bitmapLow |= mask;
                    return true;
                }
                else
                {
                    ulong mask = 1UL << (int)(diff - 64);
                    if ((_bitmapHigh & mask) != 0) return false;
                    _bitmapHigh |= mask;
                    return true;
                }
            }
        }
    }
}
