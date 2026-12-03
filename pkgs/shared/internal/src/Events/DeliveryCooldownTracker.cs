using System;
using System.Diagnostics;

namespace LaunchDarkly.Sdk.Internal.Events
{
    /// <summary>
    /// Tracks the cooldown window that analytics event delivery enters after an unexpected failure, such
    /// as an invalid SDK key. Outcomes arrive on flush workers, so every method takes the same lock.
    /// </summary>
    internal sealed class DeliveryCooldownTracker
    {
        internal static readonly TimeSpan InitialWindow = TimeSpan.FromMinutes(5);
        internal static readonly TimeSpan MaxWindow = TimeSpan.FromHours(1);
        internal const int ResetThreshold = 2;

        private static readonly Stopwatch MonotonicClock = Stopwatch.StartNew();

        /// <summary>
        /// Identifies the window era in which a delivery was dispatched. Outcomes reported with a token
        /// from an earlier era are ignored.
        /// </summary>
        internal sealed class WindowToken
        {
            internal long Generation { get; }

            internal WindowToken(long generation)
            {
                Generation = generation;
            }
        }

        private readonly object _lock = new object();
        private readonly Func<long> _nowMillis;
        private int _attempts;
        private int _consecutiveSuccesses;
        private long? _windowEndMillis;
        private long _epoch;
        private bool _warnedThisWindow;

        /// <param name="nowMillis">a monotonic clock in milliseconds; null for the default. Only tests
        /// pass a value.</param>
        internal DeliveryCooldownTracker(Func<long> nowMillis)
        {
            _nowMillis = nowMillis ?? (() => MonotonicClock.ElapsedMilliseconds);
        }

        /// <summary>
        /// Returns true if a cooldown window is in effect.
        /// </summary>
        internal bool InCooldown()
        {
            lock (_lock)
            {
                return _windowEndMillis.HasValue && _nowMillis() < _windowEndMillis.Value;
            }
        }

        /// <summary>
        /// Returns the token for a delivery dispatched now.
        /// </summary>
        internal WindowToken BeginDelivery()
        {
            lock (_lock)
            {
                return new WindowToken(_epoch + 1);
            }
        }

        /// <summary>
        /// Returns the token for a delivery dispatched now, or null if a cooldown window is in effect.
        /// </summary>
        internal WindowToken BeginDeliveryUnlessInCooldown()
        {
            lock (_lock)
            {
                return InCooldown() ? null : BeginDelivery();
            }
        }

        /// <summary>
        /// Returns true the first time it is called in each window.
        /// </summary>
        internal bool TakeDiscardWarning()
        {
            lock (_lock)
            {
                if (_warnedThisWindow)
                {
                    return false;
                }
                _warnedThisWindow = true;
                return true;
            }
        }

        /// <summary>
        /// Returns how much of the current window is left, or zero outside a window.
        /// </summary>
        internal TimeSpan Remaining()
        {
            lock (_lock)
            {
                if (!_windowEndMillis.HasValue)
                {
                    return TimeSpan.Zero;
                }
                long remaining = _windowEndMillis.Value - _nowMillis();
                return remaining > 0 ? TimeSpan.FromMilliseconds(remaining) : TimeSpan.Zero;
            }
        }

        /// <summary>
        /// Records a successful delivery, and returns true if it ended a window.
        /// </summary>
        internal bool RecordSuccess(WindowToken token)
        {
            lock (_lock)
            {
                if (!IsCurrent(token) || InCooldown())
                {
                    return false;
                }
                bool resumed = false;
                if (_windowEndMillis.HasValue)
                {
                    // The probe ends the window, so tokens issued before it go stale.
                    _windowEndMillis = null;
                    resumed = true;
                    _epoch++;
                }
                _consecutiveSuccesses++;
                if (_consecutiveSuccesses >= ResetThreshold)
                {
                    _attempts = 0;
                }
                return resumed;
            }
        }

        /// <summary>
        /// Records a failure that was not unexpected. It never opens or lengthens a window.
        /// </summary>
        internal void RecordFailure(WindowToken token)
        {
            lock (_lock)
            {
                if (token is null)
                {
                    return;
                }
                // Any real failure breaks the streak, even one from an earlier era: it makes the
                // successes around it non-consecutive.
                _consecutiveSuccesses = 0;
                if (!IsCurrent(token) || InCooldown())
                {
                    return;
                }
                if (_windowEndMillis.HasValue)
                {
                    // A probe that fails recoverably still ends the window.
                    _windowEndMillis = null;
                    _epoch++;
                }
            }
        }

        /// <summary>
        /// Records an unexpected failure, opening a window, and returns the window's length, or
        /// <see cref="TimeSpan.Zero"/> if none was opened.
        /// </summary>
        internal TimeSpan RecordUnexpectedFailure(WindowToken token)
        {
            lock (_lock)
            {
                if (token is null)
                {
                    return TimeSpan.Zero;
                }
                _consecutiveSuccesses = 0;
                if (!IsCurrent(token) || InCooldown())
                {
                    return TimeSpan.Zero;
                }
                _attempts++;
                _epoch++;
                _warnedThisWindow = false;
                long initialMillis = (long)InitialWindow.TotalMilliseconds;
                long maxMillis = (long)MaxWindow.TotalMilliseconds;
                long windowMillis = maxMillis;
                // Scale the ceiling down rather than the base up, so the shift cannot overflow.
                int exponent = _attempts - 1;
                if (exponent >= 0 && exponent < 63 && initialMillis <= (maxMillis >> exponent))
                {
                    windowMillis = initialMillis << exponent;
                }
                _windowEndMillis = _nowMillis() + windowMillis;
                return TimeSpan.FromMilliseconds(windowMillis);
            }
        }

        private bool IsCurrent(WindowToken token) =>
            token != null && token.Generation == _epoch + 1;
    }
}
