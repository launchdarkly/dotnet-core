using System;
using System.Collections.Generic;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Internal.Http;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Internal.DataSources;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    internal static partial class FDv2DataSource
    {
        internal static readonly TimeSpan DefaultInterruptedFallbackTimeout = TimeSpan.FromMinutes(2);
        internal static readonly TimeSpan DefaultValidRecoveryTimeout = TimeSpan.FromMinutes(5);
        internal static readonly TimeSpan DefaultStartupFallbackTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Creates the action appliers for a synchronizer.
        /// </summary>
        /// <remarks>
        /// <para>
        /// They park the synchronizer when it fails in a way that retrying will not fix, and the composite then
        /// starts the next synchronizer. They fall back to the next synchronizer when the current one stays
        /// interrupted for too long, or provides no data in time during startup, and they recover to the most
        /// preferred synchronizer when a later one stays valid for long enough.
        /// </para>
        /// <para>
        /// A fallback or recovery that is due when no other synchronizer can take over does not move the
        /// composite. Only the end of a park can make another synchronizer usable, so it is checked again when
        /// the next park ends, and not at all while no synchronizer is parked.
        /// </para>
        /// </remarks>
        /// <param name="actionable">the composite that the appliers move</param>
        /// <param name="logger">the logger instance to use</param>
        /// <param name="interruptedFallbackTimeout">how long the synchronizer may stay interrupted</param>
        /// <param name="validRecoveryTimeout">how long a synchronizer that is not the first must stay valid
        /// before the appliers recover to the most preferred one</param>
        /// <param name="hasDataBeenApplied">reports whether the data system has applied any data; null for no
        /// startup fallback</param>
        /// <param name="startupFallbackTimeout">how long the synchronizer may go without providing data while
        /// the data system has none</param>
        /// <returns>the appliers, as a group</returns>
        internal static ActionApplierGroup CreateSynchronizerApplierGroup(ICompositeSourceActionable actionable,
            Logger logger, TimeSpan interruptedFallbackTimeout, TimeSpan validRecoveryTimeout,
            Func<bool> hasDataBeenApplied = null, TimeSpan startupFallbackTimeout = default)
        {
            var memberFactories = new List<Func<ActionApplierGroup, ActionApplierGroupMember>>
            {
                group => new ActionApplierYieldToDirective(group),
                group => new ActionApplierPark(group)
            };
            if (hasDataBeenApplied != null)
            {
                memberFactories.Add(group =>
                    new ActionApplierStartupFallback(group, hasDataBeenApplied, startupFallbackTimeout));
            }
            memberFactories.Add(group => new ActionApplierInterruptedFallback(group, interruptedFallbackTimeout));
            memberFactories.Add(group => new ActionApplierRecovery(group, validRecoveryTimeout));
            memberFactories.Add(group => new ActionApplierParkCountReset(group));

            return new ActionApplierGroup(actionable, logger, memberFactories.ToArray());
        }

        /// <summary>
        /// Creates the factory for the idle entries of a composite that parks its entries. An idle entry is a
        /// data source that provides no data, and an action applier that waits and then has the composite
        /// move on.
        /// </summary>
        internal static IdleEntryFactory CreateIdleEntryFactory(Logger logger) =>
            (wait, everyEntryIsParked) =>
                (sink => new IdlePlaceholder(sink),
                    actionable => new ActionApplierGroup(actionable, logger,
                        group => new ActionApplierIdleWait(group, wait, everyEntryIsParked)));

        // Disposes the current source and starts the next one.
        private static void FallBackToNext(ICompositeSourceActionable actionable)
        {
            actionable.DisposeCurrent();
            actionable.GoToNext();
            actionable.StartCurrent();
        }

        // Arms a timer to end when the first parked source may be used again. With no parked source, no other
        // source can become usable, so the timer is left disarmed.
        //
        // The caller reads the time until the earliest unpark before it checks whether another source is
        // usable. A park that ends between the two is then seen by the check, and one that ends after the
        // check is covered by the timer.
        private static void ArmUntilEarliestUnpark(TimedCondition timer, TimeSpan? timeUntilEarliestUnpark)
        {
            if (timeUntilEarliestUnpark.HasValue)
            {
                timer.Arm(ActionApplierIdleWait.WaitFor(timeUntilEarliestUnpark.Value));
            }
        }

        /// <summary>
        /// Disposes of the group when an update carries the FDv1 fallback directive.
        /// </summary>
        /// <remarks>
        /// The FDv1 fallback applier of the outer composite owns that transition. Disposing of the group means that
        /// no other member starts another synchronizer before the outer composite disposes this one.
        /// </remarks>
        internal sealed class ActionApplierYieldToDirective : ActionApplierGroupMember
        {
            public ActionApplierYieldToDirective(ActionApplierGroup group) : base(group)
            {
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                if (newError?.FDv1Fallback == true)
                {
                    Group.Dispose();
                }
            }
        }

        /// <summary>
        /// Parks the source when it fails in a way that retrying will not fix, and has the composite move on.
        /// </summary>
        /// <remarks>
        /// <para>
        /// That is the case when the source is off, since a source that is off has stopped itself, and when it
        /// reports an HTTP error that is not expected to clear on its own, such as a 401. It comes before the
        /// fallback members, so that such a failure parks the source instead of starting a fallback timer.
        /// </para>
        /// <para>
        /// After a park, the next entry of the composite is an idle one, which waits out a short delay before
        /// the composite starts a source that is not parked.
        /// </para>
        /// </remarks>
        internal sealed class ActionApplierPark : ActionApplierGroupMember
        {
            public ActionApplierPark(ActionApplierGroup group) : base(group)
            {
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                if (newState == DataSourceState.Off || IsUnexpectedFailure(newError))
                {
                    Group.TryMove(actionable =>
                    {
                        actionable.ParkCurrent(newError);
                        FallBackToNext(actionable);
                    });
                }
            }

            private static bool IsUnexpectedFailure(DataSourceStatus.ErrorInfo? error) =>
                error?.Kind == DataSourceStatus.ErrorKind.ErrorResponse &&
                HttpErrors.ClassifyHttpFailure(error.Value.StatusCode) == FailureClass.Unexpected;
        }

        /// <summary>
        /// Falls back to the next source when the source provides no data within a timeout of starting, while
        /// the data system has no data.
        /// </summary>
        internal sealed class ActionApplierStartupFallback : ActionApplierGroupMember
        {
            private readonly Func<bool> _hasDataBeenApplied;
            private readonly TimeSpan _timeout;
            private readonly TimedCondition _timer;

            // Armed, for the time until the next park ends, once the timeout has passed while no other source
            // could take over.
            private readonly TimedCondition _unparkWait;

            public ActionApplierStartupFallback(ActionApplierGroup group, Func<bool> hasDataBeenApplied,
                TimeSpan timeout) : base(group)
            {
                _hasDataBeenApplied = hasDataBeenApplied ?? throw new ArgumentNullException(nameof(hasDataBeenApplied));
                _timeout = timeout;
                _timer = group.CreateTimer(timeout, OnTimeout);
                _unparkWait = group.CreateTimer(TimeSpan.Zero, OnTimeout);

                // A group is created each time its source becomes the current source, so this times the source
                // from when it is started.
                if (!_hasDataBeenApplied())
                {
                    _timer.Arm();
                }
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                if (newState == DataSourceState.Valid)
                {
                    Stop();
                }
            }

            internal override void OnData()
            {
                Stop();
            }

            private void Stop()
            {
                _timer.Disarm();
                _unparkWait.Disarm();
            }

            private void OnTimeout()
            {
                if (_hasDataBeenApplied())
                {
                    return;
                }

                // With no other source, the current source keeps running. Another source can only become
                // usable when its park ends, so the condition is checked again then.
                var timeUntilEarliestUnpark = Group.Actionable.TimeUntilEarliestUnpark();
                if (!Group.Actionable.HasOtherSource())
                {
                    ArmUntilEarliestUnpark(_unparkWait, timeUntilEarliestUnpark);
                    return;
                }

                Group.Logger.Info(
                    "Current data source has not provided data within {0} seconds of starting, falling back to next source.",
                    _timeout.TotalSeconds);
                Group.TryMove(FallBackToNext);
            }
        }

        /// <summary>
        /// Falls back to the next source when the source stays interrupted for a timeout.
        /// </summary>
        internal sealed class ActionApplierInterruptedFallback : ActionApplierGroupMember
        {
            private readonly TimeSpan _timeout;
            private readonly TimedCondition _timer;

            // Armed, for the time until the next park ends, once the timeout has passed while no other source
            // could take over.
            private readonly TimedCondition _unparkWait;

            // True once the timeout has passed while no other source could take over. A later interruption
            // does not start the timeout again; only a status other than interrupted ends this.
            private bool _timedOut;

            public ActionApplierInterruptedFallback(ActionApplierGroup group, TimeSpan timeout) : base(group)
            {
                _timeout = timeout;
                _timer = group.CreateTimer(timeout, OnTimeout);
                _unparkWait = group.CreateTimer(TimeSpan.Zero, OnTimeout);
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                switch (newState)
                {
                    case DataSourceState.Interrupted:
                        // Arming an armed timer keeps its deadline, so repeated interruptions keep the first one.
                        if (!_timedOut)
                        {
                            _timer.Arm();
                        }
                        break;
                    case DataSourceState.Off:
                        break;
                    default:
                        _timer.Disarm();
                        _unparkWait.Disarm();
                        _timedOut = false;
                        break;
                }
            }

            private void OnTimeout()
            {
                // With no other source, the current source keeps running. Falling back to the same source would
                // only restart it. Another source can only become usable when its park ends, so the condition
                // is checked again then.
                var timeUntilEarliestUnpark = Group.Actionable.TimeUntilEarliestUnpark();
                if (!Group.Actionable.HasOtherSource())
                {
                    _timedOut = true;
                    ArmUntilEarliestUnpark(_unparkWait, timeUntilEarliestUnpark);
                    return;
                }

                Group.Logger.Warn(
                    "Current data source has been interrupted for more than {0} minutes, falling back to next source.",
                    _timeout.TotalMinutes);
                Group.TryMove(FallBackToNext);
            }
        }

        /// <summary>
        /// Recovers to the most preferred source when a source that is not the first stays valid for a timeout.
        /// </summary>
        /// <remarks>
        /// The timeout starts whenever the source is not first in the list, whether or not a more preferred
        /// source can be used at that moment. A more preferred source may be parked, and its park may end before
        /// the timeout does. Whether one can be used is checked when the timeout ends, and again each time a
        /// park ends while the source stays valid.
        /// </remarks>
        internal sealed class ActionApplierRecovery : ActionApplierGroupMember
        {
            private readonly TimeSpan _timeout;
            private readonly TimedCondition _timer;

            // Armed, for the time until the next park ends, once the timeout has passed while no more preferred
            // source was usable.
            private readonly TimedCondition _unparkWait;

            // True once the timeout has passed while no more preferred source was usable. A later valid status
            // does not start the timeout again; only a status other than valid ends this.
            private bool _timedOut;

            public ActionApplierRecovery(ActionApplierGroup group, TimeSpan timeout) : base(group)
            {
                _timeout = timeout;
                _timer = group.CreateTimer(timeout, OnTimeout);
                _unparkWait = group.CreateTimer(TimeSpan.Zero, OnTimeout);
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                switch (newState)
                {
                    case DataSourceState.Valid:
                        if (!_timedOut && !Group.Actionable.IsAtFirst())
                        {
                            _timer.Arm();
                        }
                        break;
                    case DataSourceState.Off:
                        break;
                    default:
                        _timer.Disarm();
                        _unparkWait.Disarm();
                        _timedOut = false;
                        break;
                }
            }

            private void OnTimeout()
            {
                // A more preferred source can only become usable when its park ends. The park that ends next
                // may belong to a less preferred source, in which case this waits for the one after it.
                var timeUntilEarliestUnpark = Group.Actionable.TimeUntilEarliestUnpark();
                if (!Group.Actionable.HasMorePreferredEligible())
                {
                    _timedOut = true;
                    ArmUntilEarliestUnpark(_unparkWait, timeUntilEarliestUnpark);
                    return;
                }

                Group.Logger.Info(
                    "Current data source has been valid for more than {0} minutes, recovering to primary source.",
                    _timeout.TotalMinutes);
                Group.TryMove(actionable =>
                {
                    actionable.DisposeCurrent();
                    actionable.GoToFirst();
                    actionable.StartCurrent();
                });
            }
        }

        /// <summary>
        /// Resets the park count of the source's entry when the source reports that its reset threshold is met,
        /// so that its next park is the first in a row. A source that never reports it keeps its park count.
        /// </summary>
        internal sealed class ActionApplierParkCountReset : ActionApplierGroupMember
        {
            public ActionApplierParkCountReset(ActionApplierGroup group) : base(group)
            {
            }

            internal override void OnResetThresholdMet()
            {
                Group.Actionable.ResetCurrentParkCount();
            }
        }

        /// <summary>
        /// The member of an idle entry's group. It waits for the time it is given, and then has the composite
        /// move on to its next entry.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The composite's list decides what the wait is for and what comes after it. One wait is the delay
        /// between a park and the next start. The other lasts until the first parked entry may be used again,
        /// while every entry is parked. If that wait ends a little before any entry is usable, the list hands
        /// out another idle entry, and a new member waits again. A minimum wait keeps that from turning into
        /// a busy loop.
        /// </para>
        /// <para>
        /// The wait starts when the idle entry's data source is started, which that data source reports as
        /// interrupted. It does not start when the entry is made current. A move is several calls to the
        /// composite, and the last of them starts the new entry. If the wait could end before that call
        /// arrived, the call would start whichever entry came after the idle one a second time.
        /// </para>
        /// </remarks>
        internal sealed class ActionApplierIdleWait : ActionApplierGroupMember
        {
            internal static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(10);

            private readonly TimedCondition _timer;

            public ActionApplierIdleWait(ActionApplierGroup group, TimeSpan wait, bool everyEntryIsParked)
                : base(group)
            {
                if (everyEntryIsParked)
                {
                    group.Logger.Warn("{0}: every data source is backing off; the next attempt is in {1} seconds.",
                        group.Actionable, (long)Math.Ceiling(wait.TotalSeconds));
                }

                _timer = group.CreateTimer(WaitFor(wait), OnWaitOver);
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                // Arming an armed timer keeps its deadline.
                if (newState == DataSourceState.Interrupted)
                {
                    _timer.Arm();
                }
            }

            // The length of the timer for a wait. A timer counts whole milliseconds and drops the rest, so the
            // wait is rounded up. Otherwise the timer could end just before the park does, and the wait would
            // have to be repeated.
            internal static TimeSpan WaitFor(TimeSpan wait)
            {
                var rounded = TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));
                return rounded > MinimumWait ? rounded : MinimumWait;
            }

            private void OnWaitOver()
            {
                Group.TryMove(FallBackToNext);
            }
        }
    }
}
