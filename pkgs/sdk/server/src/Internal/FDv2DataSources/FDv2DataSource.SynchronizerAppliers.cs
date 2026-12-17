using System;
using System.Collections.Generic;
using LaunchDarkly.Logging;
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
        /// Creates the action appliers for a synchronizer. They fall back to the next synchronizer when the
        /// current one is off, stays interrupted for too long, or provides no data in time during startup, and
        /// they recover to the first synchronizer when a later one stays valid for long enough.
        /// </summary>
        /// <param name="actionable">the composite that the appliers move</param>
        /// <param name="logger">the logger instance to use</param>
        /// <param name="interruptedFallbackTimeout">how long the synchronizer may stay interrupted</param>
        /// <param name="validRecoveryTimeout">how long a synchronizer that is not the first must stay valid
        /// before the appliers recover to the first one</param>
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
                group => new ActionApplierFallBackWhenOff(group)
            };
            if (hasDataBeenApplied != null)
            {
                memberFactories.Add(group =>
                    new ActionApplierStartupFallback(group, hasDataBeenApplied, startupFallbackTimeout));
            }
            memberFactories.Add(group => new ActionApplierInterruptedFallback(group, interruptedFallbackTimeout));
            memberFactories.Add(group => new ActionApplierRecovery(group, validRecoveryTimeout));

            return new ActionApplierGroup(actionable, logger, memberFactories.ToArray());
        }

        /// <summary>
        /// Creates the idle entry of a composite that parks its entries: a data source that does nothing, and
        /// an action applier that waits for the first parked entry to become usable again.
        /// </summary>
        internal static (SourceFactory Factory, ActionApplierFactory ActionApplierFactory) CreateIdleEntry(
            Logger logger) =>
            (sink => new IdlePlaceholder(),
                actionable => new ActionApplierGroup(actionable, logger,
                    group => new ActionApplierWaitForUnpark(group)));

        // Disposes the current source and starts the next one.
        private static void FallBackToNext(ICompositeSourceActionable actionable, bool blockCurrent)
        {
            if (blockCurrent)
            {
                actionable.BlockCurrent();
            }
            actionable.DisposeCurrent();
            actionable.GoToNext();
            actionable.StartCurrent();
        }

        /// <summary>
        /// Retires the group when an update carries the FDv1 fallback directive.
        /// </summary>
        /// <remarks>
        /// The FDv1 fallback applier of the outer composite owns that transition. Retiring the group means that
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
                    Group.Retire();
                }
            }
        }

        /// <summary>
        /// Falls back to the next source at once when the source is off. A source that is off with an error
        /// that is not recoverable is not used again.
        /// </summary>
        internal sealed class ActionApplierFallBackWhenOff : ActionApplierGroupMember
        {
            public ActionApplierFallBackWhenOff(ActionApplierGroup group) : base(group)
            {
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                if (newState == DataSourceState.Off)
                {
                    var blockCurrent = newError != null && !newError.Value.Recoverable;
                    Group.TryMove(actionable => FallBackToNext(actionable, blockCurrent));
                }
            }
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

            public ActionApplierStartupFallback(ActionApplierGroup group, Func<bool> hasDataBeenApplied,
                TimeSpan timeout) : base(group)
            {
                _hasDataBeenApplied = hasDataBeenApplied ?? throw new ArgumentNullException(nameof(hasDataBeenApplied));
                _timeout = timeout;
                _timer = group.CreateTimer(timeout, OnTimeout);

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
                    _timer.Disarm();
                }
            }

            internal override void OnData()
            {
                _timer.Disarm();
            }

            private void OnTimeout()
            {
                // With no other source, the current source keeps running.
                if (_hasDataBeenApplied() || !Group.Actionable.HasOtherSource())
                {
                    return;
                }

                Group.Logger.Info(
                    "Current data source has not provided data within {0} seconds of starting, falling back to next source.",
                    _timeout.TotalSeconds);
                Group.TryMove(actionable => FallBackToNext(actionable, false));
            }
        }

        /// <summary>
        /// Falls back to the next source when the source stays interrupted for a timeout.
        /// </summary>
        internal sealed class ActionApplierInterruptedFallback : ActionApplierGroupMember
        {
            private readonly TimeSpan _timeout;
            private readonly TimedCondition _timer;

            public ActionApplierInterruptedFallback(ActionApplierGroup group, TimeSpan timeout) : base(group)
            {
                _timeout = timeout;
                _timer = group.CreateTimer(timeout, OnTimeout);
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                switch (newState)
                {
                    case DataSourceState.Interrupted:
                        // Arming an armed timer keeps its deadline, so repeated interruptions keep the first one.
                        _timer.Arm();
                        break;
                    case DataSourceState.Off:
                        break;
                    default:
                        _timer.Disarm();
                        break;
                }
            }

            private void OnTimeout()
            {
                Group.Logger.Warn(
                    "Current data source has been interrupted for more than {0} minutes, falling back to next source.",
                    _timeout.TotalMinutes);
                Group.TryMove(actionable => FallBackToNext(actionable, false));
            }
        }

        /// <summary>
        /// The member of the idle entry's group. It waits until the first parked entry may be used again, and
        /// then starts the most preferred entry that is not parked.
        /// </summary>
        /// <remarks>
        /// If the wait ends a little before any entry is usable, the composite makes the idle entry current
        /// again, and a new member waits again. A minimum wait keeps that from turning into a busy loop.
        /// </remarks>
        internal sealed class ActionApplierWaitForUnpark : ActionApplierGroupMember
        {
            internal static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(10);

            public ActionApplierWaitForUnpark(ActionApplierGroup group) : base(group)
            {
                var wait = group.Actionable.TimeUntilEarliestUnpark() ?? TimeSpan.Zero;
                var timer = group.CreateTimer(wait > MinimumWait ? wait : MinimumWait, OnWaitOver);
                timer.Arm();
            }

            private void OnWaitOver()
            {
                Group.TryMove(actionable =>
                {
                    actionable.DisposeCurrent();
                    actionable.GoToFirst();
                    actionable.StartCurrent();
                });
            }
        }

        /// <summary>
        /// Recovers to the first source when a source that is not the first stays valid for a timeout.
        /// </summary>
        internal sealed class ActionApplierRecovery : ActionApplierGroupMember
        {
            private readonly TimeSpan _timeout;
            private readonly TimedCondition _timer;

            public ActionApplierRecovery(ActionApplierGroup group, TimeSpan timeout) : base(group)
            {
                _timeout = timeout;
                _timer = group.CreateTimer(timeout, OnTimeout);
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                switch (newState)
                {
                    case DataSourceState.Valid:
                        if (!Group.Actionable.IsAtFirst())
                        {
                            _timer.Arm();
                        }
                        break;
                    case DataSourceState.Off:
                        break;
                    default:
                        _timer.Disarm();
                        break;
                }
            }

            private void OnTimeout()
            {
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
    }
}
