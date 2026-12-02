using System;
using System.Diagnostics;

namespace LaunchDarkly.Sdk.Internal.Events
{
    /// <summary>
    /// Decides when analytics event delivery is in a cooldown window after an unexpected failure, so
    /// that a condition such as an invalid SDK key backs delivery off instead of permanently disabling it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every delivery outcome is reported together with the <see cref="WindowToken"/> issued when that
    /// delivery was dispatched. A token stops being current when a window opens or ends, which confines
    /// window and ladder movement to actual probes even with concurrent deliveries straddling a window
    /// boundary. A stale outcome can still do one thing: a failure breaks the consecutive-success streak
    /// regardless of which round dispatched it, since a real failure makes the successes around it
    /// non-consecutive. A stale success, by contrast, counts for nothing.
    /// </para>
    /// <para>
    /// The windows are not floored at the flush interval: delivery is attempted only when a flush occurs
    /// (scheduled, manual, or at shutdown), and in-window flushes of any kind make no attempt, so a window
    /// shorter than the flush interval cannot make the processor try faster while failing than while
    /// healthy.
    /// </para>
    /// <para>
    /// The tracker is pure state: it starts no tasks and does no I/O or logging. Deliveries are dispatched
    /// from the event processor's main thread while their outcomes arrive on flush workers, so every method
    /// takes the same lock, and holds it only briefly.
    /// </para>
    /// </remarks>
    internal sealed class DeliveryCooldownTracker
    {
        internal static readonly TimeSpan InitialWindow = TimeSpan.FromMinutes(5);
        internal static readonly TimeSpan MaxWindow = TimeSpan.FromHours(1);
        internal const int ResetThreshold = 2;

        private static readonly Stopwatch MonotonicClock = Stopwatch.StartNew();

        /// <summary>
        /// Identifies the span between cooldown-window boundaries in which a delivery was dispatched; a
        /// token stops being current when a window opens or ends.
        /// </summary>
        /// <remarks>
        /// The event processor obtains one when it hands a payload off for delivery and presents it with
        /// the delivery's outcome; the tracker ignores outcomes whose token is no longer current. A null
        /// token is never current, so an unstamped payload cannot pass for a live delivery.
        /// </remarks>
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

        /// <summary>
        /// Creates an instance.
        /// </summary>
        /// <param name="nowMillis">a monotonic clock reading in milliseconds, whose absolute value is
        /// meaningless; null to use the default monotonic clock. Only tests pass a non-null value.</param>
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
                return InCooldownLocked();
            }
        }

        /// <summary>
        /// Returns the token that a delivery dispatched now must present with its outcome.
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
        /// <remarks>
        /// The check and the token issue are one atomic step, so a window cannot open in between: a
        /// delivery either sees the window, or carries a token that the window's opening made stale.
        /// </remarks>
        internal WindowToken BeginDeliveryUnlessInCooldown()
        {
            lock (_lock)
            {
                return InCooldownLocked() ? null : new WindowToken(_epoch + 1);
            }
        }

        /// <summary>
        /// Returns true at most once per window, for the caller to make the first discard of each window
        /// more prominent than the rest.
        /// </summary>
        /// <remarks>
        /// The check-and-set runs under the same lock that opens windows.
        /// </remarks>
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
        /// Records a successful delivery.
        /// </summary>
        /// <remarks>
        /// The retry state resets only after <see cref="ResetThreshold"/> consecutive successes. Stale
        /// outcomes, and outcomes arriving while a window is open, update nothing.
        /// </remarks>
        /// <param name="token">the token issued when this delivery was dispatched</param>
        /// <returns>true when this success is the probe that ended a window (the first success after the
        /// window elapsed), so the caller can log the resumption</returns>
        internal bool RecordSuccess(WindowToken token)
        {
            lock (_lock)
            {
                if (!IsCurrent(token))
                {
                    return false;
                }
                if (InCooldownLocked())
                {
                    return false; // defensive: a current token cannot originate inside a window
                }
                bool resumed = false;
                if (_windowEndMillis.HasValue)
                {
                    _windowEndMillis = null;
                    resumed = true;
                    // The probe ends the window: the tokens previously given out go stale.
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
        /// Records a delivery failure that was not unexpected.
        /// </summary>
        /// <remarks>
        /// It breaks the consecutive-success streak, even on a stale token, but never opens or lengthens a
        /// window. Unstamped outcomes update nothing.
        /// </remarks>
        /// <param name="token">the token issued when this delivery was dispatched</param>
        internal void RecordFailure(WindowToken token)
        {
            lock (_lock)
            {
                if (token is null)
                {
                    return; // unstamped: not the outcome of a real delivery
                }
                // A real failure breaks the streak regardless of its era: the reset threshold counts
                // consecutive successful deliveries, and a failure between two successes makes them
                // non-consecutive no matter which round dispatched it.
                _consecutiveSuccesses = 0;
                if (!IsCurrent(token))
                {
                    return;
                }
                if (InCooldownLocked())
                {
                    return; // defensive: a current token cannot originate inside a window
                }
                if (_windowEndMillis.HasValue)
                {
                    // A probe that fails recoverably still ends the window: clear it so a later success is
                    // not misreported as the resumption.
                    _windowEndMillis = null;
                    _epoch++;
                }
            }
        }

        /// <summary>
        /// Records a delivery failure classified as unexpected.
        /// </summary>
        /// <remarks>
        /// It opens a window that doubles from <see cref="InitialWindow"/> up to <see cref="MaxWindow"/> per
        /// failed probe. A stale token still breaks the consecutive-success streak but never opens or steps
        /// a window, so one incident's concurrent failures step the ladder only once. Unstamped outcomes
        /// update nothing.
        /// </remarks>
        /// <param name="token">the token issued when this delivery was dispatched</param>
        /// <returns>the length of the newly opened window, or <see cref="TimeSpan.Zero"/> if no window
        /// was opened</returns>
        internal TimeSpan RecordUnexpectedFailure(WindowToken token)
        {
            lock (_lock)
            {
                if (token is null)
                {
                    return TimeSpan.Zero; // unstamped: not the outcome of a real delivery
                }
                // See RecordFailure: a real failure breaks the streak regardless of its era.
                _consecutiveSuccesses = 0;
                if (!IsCurrent(token))
                {
                    return TimeSpan.Zero;
                }
                if (InCooldownLocked())
                {
                    return TimeSpan.Zero; // defensive: a current token cannot originate inside a window
                }
                _attempts++;
                _epoch++;
                _warnedThisWindow = false;
                long initialMillis = (long)InitialWindow.TotalMilliseconds;
                long maxMillis = (long)MaxWindow.TotalMilliseconds;
                long windowMillis = maxMillis;
                // Compare against the ceiling scaled down rather than the base scaled up, so the shift
                // cannot overflow. (A shift of 63 or more would always be clamped anyway.)
                int exponent = _attempts - 1;
                if (exponent >= 0 && exponent < 63 && initialMillis <= (maxMillis >> exponent))
                {
                    windowMillis = initialMillis << exponent;
                }
                _windowEndMillis = _nowMillis() + windowMillis;
                return TimeSpan.FromMilliseconds(windowMillis);
            }
        }

        private bool InCooldownLocked() =>
            _windowEndMillis.HasValue && _nowMillis() < _windowEndMillis.Value;

        private bool IsCurrent(WindowToken token) =>
            token != null && token.Generation == _epoch + 1;
    }
}
