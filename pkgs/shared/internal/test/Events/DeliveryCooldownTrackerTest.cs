using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LaunchDarkly.Sdk.Internal.Events
{
    public class DeliveryCooldownTrackerTest
    {
        private long _nowMillis;

        private DeliveryCooldownTracker MakeTracker() =>
            new DeliveryCooldownTracker(() => Interlocked.Read(ref _nowMillis));

        private void Advance(TimeSpan d) => Interlocked.Add(ref _nowMillis, (long)d.TotalMilliseconds);

        // Records an unexpected failure on a fresh delivery, then advances past the window it opened.
        private TimeSpan FailPastWindow(DeliveryCooldownTracker tracker)
        {
            var window = tracker.RecordUnexpectedFailure(tracker.BeginDelivery());
            Assert.True(window > TimeSpan.Zero);
            Advance(window + TimeSpan.FromSeconds(1));
            return window;
        }

        [Fact]
        public void StartsOutsideWindow()
        {
            var tracker = MakeTracker();
            Assert.False(tracker.InCooldown());
            Assert.Equal(TimeSpan.Zero, tracker.Remaining());
            Assert.NotNull(tracker.BeginDeliveryUnlessInCooldown());
        }

        [Fact]
        public void WindowDoublesToCeiling()
        {
            var tracker = MakeTracker();
            var expected = new[] { 5, 10, 20, 40, 60, 60 };
            foreach (var minutes in expected)
            {
                Assert.Equal(TimeSpan.FromMinutes(minutes), FailPastWindow(tracker));
            }
        }

        [Fact]
        public void ResetsAfterTwoConsecutiveSuccesses()
        {
            var tracker = MakeTracker();
            FailPastWindow(tracker);
            tracker.RecordSuccess(tracker.BeginDelivery());
            tracker.RecordSuccess(tracker.BeginDelivery());
            Assert.Equal(TimeSpan.FromMinutes(5), tracker.RecordUnexpectedFailure(tracker.BeginDelivery()));
        }

        [Fact]
        public void SingleSuccessDoesNotReset()
        {
            var tracker = MakeTracker();
            FailPastWindow(tracker);
            tracker.RecordSuccess(tracker.BeginDelivery());
            Assert.Equal(TimeSpan.FromMinutes(10), tracker.RecordUnexpectedFailure(tracker.BeginDelivery()));
        }

        [Fact]
        public void OrdinaryFailureBreaksStreakWithoutOpeningWindow()
        {
            var tracker = MakeTracker();
            tracker.RecordFailure(tracker.BeginDelivery());
            Assert.False(tracker.InCooldown());

            FailPastWindow(tracker);
            tracker.RecordSuccess(tracker.BeginDelivery());
            tracker.RecordFailure(tracker.BeginDelivery()); // the successes around it are no longer consecutive
            tracker.RecordSuccess(tracker.BeginDelivery());
            Assert.Equal(TimeSpan.FromMinutes(10), tracker.RecordUnexpectedFailure(tracker.BeginDelivery()));
        }

        [Fact]
        public void StaleOutcomeDoesNotMoveWindowOrLadder()
        {
            var tracker = MakeTracker();
            var preWindow = tracker.BeginDelivery();
            Assert.Equal(TimeSpan.FromMinutes(5), tracker.RecordUnexpectedFailure(preWindow));

            // An outcome arriving while the window is open is from a delivery already in flight; its token
            // is stale, so it neither extends the window nor advances the ladder.
            Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(TimeSpan.Zero, tracker.RecordUnexpectedFailure(preWindow));
            Assert.Equal(TimeSpan.FromMinutes(4), tracker.Remaining());

            // The next real failed probe doubles once, to 10 minutes, not twice.
            Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(TimeSpan.FromMinutes(10), tracker.RecordUnexpectedFailure(tracker.BeginDelivery()));
        }

        [Fact]
        public void StaleFailureStillBreaksStreak()
        {
            var tracker = MakeTracker();
            var inFlight = tracker.BeginDelivery(); // goes stale once the window opens
            FailPastWindow(tracker);
            tracker.RecordSuccess(tracker.BeginDelivery());
            tracker.RecordFailure(inFlight);
            tracker.RecordSuccess(tracker.BeginDelivery());
            Assert.Equal(TimeSpan.FromMinutes(10), tracker.RecordUnexpectedFailure(tracker.BeginDelivery()));
        }

        [Fact]
        public void UnstampedOutcomesUpdateNothing()
        {
            var tracker = MakeTracker();
            Assert.Equal(TimeSpan.Zero, tracker.RecordUnexpectedFailure(null));
            Assert.False(tracker.RecordSuccess(null));
            tracker.RecordFailure(null);
            Assert.False(tracker.InCooldown());
        }

        [Fact]
        public void RemainingCountsDown()
        {
            var tracker = MakeTracker();
            tracker.RecordUnexpectedFailure(tracker.BeginDelivery());
            Advance(TimeSpan.FromMinutes(2));
            Assert.Equal(TimeSpan.FromMinutes(3), tracker.Remaining());
            Assert.True(tracker.InCooldown());
            Assert.Null(tracker.BeginDeliveryUnlessInCooldown());
            Advance(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(1));
            Assert.Equal(TimeSpan.Zero, tracker.Remaining());
            Assert.False(tracker.InCooldown());
            Assert.NotNull(tracker.BeginDeliveryUnlessInCooldown());
        }

        [Fact]
        public void ResumeIsReportedOnlyOnce()
        {
            var tracker = MakeTracker();
            Assert.False(tracker.RecordSuccess(tracker.BeginDelivery())); // no window ever opened
            tracker.RecordUnexpectedFailure(tracker.BeginDelivery());
            Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
            Assert.True(tracker.RecordSuccess(tracker.BeginDelivery())); // the probe ends the window
            Assert.False(tracker.RecordSuccess(tracker.BeginDelivery()));
        }

        [Fact]
        public void SiblingOutcomeAfterSuccessfulProbeIsStale()
        {
            var tracker = MakeTracker();
            tracker.RecordUnexpectedFailure(tracker.BeginDelivery());
            Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

            // Two deliveries go out after the window elapses, sharing one era.
            var probe = tracker.BeginDelivery();
            var sibling = tracker.BeginDelivery();
            Assert.True(tracker.RecordSuccess(probe));

            // The probe's success ended the window, so the sibling's failure must not open a new one.
            Assert.Equal(TimeSpan.Zero, tracker.RecordUnexpectedFailure(sibling));
            Assert.False(tracker.InCooldown());
        }

        [Fact]
        public void SiblingOutcomeAfterRecoverablyFailedProbeIsStale()
        {
            var tracker = MakeTracker();
            tracker.RecordUnexpectedFailure(tracker.BeginDelivery());
            Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

            var probe = tracker.BeginDelivery();
            var sibling = tracker.BeginDelivery();
            tracker.RecordFailure(probe); // ends the window without a resumption

            Assert.Equal(TimeSpan.Zero, tracker.RecordUnexpectedFailure(sibling));
            Assert.False(tracker.RecordSuccess(sibling));
            Assert.False(tracker.InCooldown());
        }

        [Fact]
        public void DiscardWarningIsTakenOncePerWindow()
        {
            var tracker = MakeTracker();
            tracker.RecordUnexpectedFailure(tracker.BeginDelivery());
            Assert.True(tracker.TakeDiscardWarning());
            Assert.False(tracker.TakeDiscardWarning());

            Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
            tracker.RecordUnexpectedFailure(tracker.BeginDelivery());
            Assert.True(tracker.TakeDiscardWarning());
        }

        [Fact]
        public void ConcurrentFailuresFromOneRoundStepTheLadderOnce()
        {
            var tracker = MakeTracker();
            var token = tracker.BeginDelivery();
            var opened = 0;
            Parallel.For(0, 50, _ =>
            {
                if (tracker.RecordUnexpectedFailure(token) > TimeSpan.Zero)
                {
                    Interlocked.Increment(ref opened);
                }
            });
            Assert.Equal(1, opened);
            Assert.Equal(TimeSpan.FromMinutes(5), tracker.Remaining());
        }
    }
}
