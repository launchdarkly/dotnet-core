using System;
using System.Diagnostics;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// How a <see cref="CompositeSource"/> parks a data source that fails in a way that retrying will not
    /// fix: how long the park lasts, and how long the composite waits before starting another data source.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The park delay starts at <see cref="InitialParkDelay"/> and doubles with each park in a row, up to
    /// <see cref="MaximumParkDelay"/>. Each delay, and each failover delay, is shortened by a random amount
    /// of up to half, so that many SDK instances that failed together do not all retry together.
    /// </para>
    /// <para>
    /// Times are measured on a monotonic clock, so a change to the system clock cannot shorten or lengthen
    /// a park.
    /// </para>
    /// </remarks>
    internal sealed class ParkPolicy
    {
        internal static readonly TimeSpan DefaultInitialParkDelay = TimeSpan.FromMinutes(5);
        internal static readonly TimeSpan DefaultMaximumParkDelay = TimeSpan.FromHours(1);
        internal static readonly TimeSpan DefaultFailoverDelay = TimeSpan.FromSeconds(1);

        private static readonly Stopwatch MonotonicClock = Stopwatch.StartNew();

        // Random is not thread-safe on every target framework, so the shared instance is used under a lock.
        private static readonly Random SharedRandom = new Random();
        private static readonly object RandomLock = new object();

        private readonly Func<TimeSpan> _clock;
        private readonly Func<TimeSpan, TimeSpan> _jitter;

        /// <summary>
        /// Creates a policy.
        /// </summary>
        /// <param name="initialParkDelay">the delay of the first park since the count was reset</param>
        /// <param name="maximumParkDelay">the longest park delay</param>
        /// <param name="failoverDelay">how long to wait after a park before starting another data source</param>
        /// <param name="clock">a monotonic clock; null for the default, which is provided for testing</param>
        /// <param name="jitter">returns a delay shortened by a random amount; null for the default, which is
        /// provided for testing</param>
        public ParkPolicy(TimeSpan initialParkDelay, TimeSpan maximumParkDelay, TimeSpan failoverDelay,
            Func<TimeSpan> clock = null, Func<TimeSpan, TimeSpan> jitter = null)
        {
            InitialParkDelay = initialParkDelay;
            MaximumParkDelay = maximumParkDelay;
            FailoverDelay = failoverDelay;
            _clock = clock ?? (() => MonotonicClock.Elapsed);
            _jitter = jitter ?? Jitter;
        }

        /// <summary>
        /// The policy the SDK uses.
        /// </summary>
        internal static ParkPolicy Default { get; } =
            new ParkPolicy(DefaultInitialParkDelay, DefaultMaximumParkDelay, DefaultFailoverDelay);

        public TimeSpan InitialParkDelay { get; }

        public TimeSpan MaximumParkDelay { get; }

        public TimeSpan FailoverDelay { get; }

        /// <summary>
        /// The current time on the policy's monotonic clock. It is only meaningful compared with another
        /// time on the same clock.
        /// </summary>
        public TimeSpan Now => _clock();

        /// <summary>
        /// Returns how long to park a data source.
        /// </summary>
        /// <param name="parkCount">the number of parks in a row, including this one</param>
        public TimeSpan ParkDelay(int parkCount) =>
            _jitter(TimeSpan.FromMilliseconds(PollingStrategy.UnjitteredMillis(
                (long)InitialParkDelay.TotalMilliseconds, (long)MaximumParkDelay.TotalMilliseconds, parkCount)));

        /// <summary>
        /// Returns how long to wait after a park before starting another data source.
        /// </summary>
        public TimeSpan NextFailoverDelay() => _jitter(FailoverDelay);

        // Shortens a delay by a random amount from 0 up to half of it.
        private static TimeSpan Jitter(TimeSpan delay)
        {
            var halfMillis = (long)delay.TotalMilliseconds / 2;
            if (halfMillis <= 0)
            {
                return delay;
            }

            // A delay is at most the maximum park delay, so half of it fits in an int.
            var bound = halfMillis > int.MaxValue ? int.MaxValue : (int)halfMillis;
            int jitterMillis;
            lock (RandomLock)
            {
                jitterMillis = SharedRandom.Next(bound);
            }
            return delay - TimeSpan.FromMilliseconds(jitterMillis);
        }
    }
}
