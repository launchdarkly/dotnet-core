using System;
using System.Collections.Generic;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Internal.DataSources;
using LaunchDarkly.Sdk.Server.Subsystems;
using static LaunchDarkly.Sdk.Server.Subsystems.DataStoreTypes;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    internal static partial class FDv2DataSource
    {
        /// <summary>
        /// The action appliers attached to one data source, as a unit.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The group is the observer of the data source. It offers each update to its members in order, under
        /// one lock, and stops as soon as it is disposed of. A member that moves the composite disposes of the group
        /// first, which stops every member's timers and makes the group ignore the data source from then on.
        /// So at most one member moves the composite, and it moves it at most once.
        /// </para>
        /// <para>
        /// A member does not consume an update by seeing it. One update can concern several members, so each
        /// member is offered every update until one of them disposes of the group.
        /// </para>
        /// <para>
        /// Members are created in order, under the group's lock, when the group is created. A member creates
        /// its timers in its constructor and may arm them there. A timer callback runs while the group's lock
        /// is held.
        /// </para>
        /// <para>
        /// Members call into the composite while holding the group's lock, so the composite must not take the
        /// group's lock while holding its own. It disposes of the group only after releasing its own lock.
        /// </para>
        /// </remarks>
        internal sealed class ActionApplierGroup : IDataSourceObserver, IDisposable
        {
            private readonly object _lock = new object();
            private readonly List<ActionApplierGroupMember> _members = new List<ActionApplierGroupMember>();
            private readonly List<TimedCondition> _timers = new List<TimedCondition>();
            private bool _disposed;

            /// <summary>
            /// The composite that the members move.
            /// </summary>
            internal ICompositeSourceActionable Actionable { get; }

            internal Logger Logger { get; }

            public ActionApplierGroup(ICompositeSourceActionable actionable, Logger logger,
                params Func<ActionApplierGroup, ActionApplierGroupMember>[] memberFactories)
            {
                Actionable = actionable ?? throw new ArgumentNullException(nameof(actionable));
                Logger = logger ?? throw new ArgumentNullException(nameof(logger));
                lock (_lock)
                {
                    foreach (var memberFactory in memberFactories)
                    {
                        _members.Add(memberFactory(this));
                    }
                }
            }

            public void Apply(ChangeSet<ItemDescriptor> changeSet)
            {
                lock (_lock)
                {
                    foreach (var member in _members)
                    {
                        if (_disposed)
                        {
                            return;
                        }
                        member.OnData();
                    }
                }
            }

            public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError,
                StatusDetails details = default)
            {
                lock (_lock)
                {
                    // A reset reported with a status is applied before anything the same status leads to, such
                    // as a failure that it also reports.
                    if (details.ResetThresholdMet)
                    {
                        foreach (var member in _members)
                        {
                            if (_disposed)
                            {
                                return;
                            }
                            member.OnResetThresholdMet();
                        }
                    }

                    foreach (var member in _members)
                    {
                        if (_disposed)
                        {
                            return;
                        }
                        member.OnStatus(newState, newError);
                    }
                }
            }

            /// <summary>
            /// Stops every timer and makes the group ignore its data source from now on, without moving the
            /// composite.
            /// </summary>
            public void Dispose()
            {
                lock (_lock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    foreach (var timer in _timers)
                    {
                        timer.Disarm();
                    }
                }
            }

            /// <summary>
            /// Disposes of the group and then moves the composite, unless the group has already been disposed of.
            /// This is the only way a member moves the composite. The caller holds the group's lock, as a
            /// member does in its hooks and timer callbacks.
            /// </summary>
            /// <param name="move">the calls that move the composite</param>
            /// <returns>true if the composite was moved</returns>
            internal bool TryMove(Action<ICompositeSourceActionable> move)
            {
                if (_disposed)
                {
                    return false;
                }

                Dispose();
                move(Actionable);
                return true;
            }

            /// <summary>
            /// Creates a timer whose callback runs while the group's lock is held, and that disposing of the group
            /// stops. A member calls this from its constructor.
            /// </summary>
            internal TimedCondition CreateTimer(TimeSpan timeout, Action onMet)
            {
                var timer = new TimedCondition(timeout, _lock, onMet);
                _timers.Add(timer);
                return timer;
            }
        }

        /// <summary>
        /// One concern of an <see cref="ActionApplierGroup"/>. A member only works inside a group.
        /// </summary>
        /// <remarks>
        /// The group calls the hooks while holding its lock, and only while it has not been disposed of. Each hook
        /// does nothing by default, so a member overrides only the ones it is concerned with.
        /// </remarks>
        internal abstract class ActionApplierGroupMember
        {
            protected ActionApplierGroupMember(ActionApplierGroup group)
            {
                Group = group ?? throw new ArgumentNullException(nameof(group));
            }

            protected ActionApplierGroup Group { get; }

            /// <summary>
            /// Called when the data source reports a status.
            /// </summary>
            internal virtual void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
            }

            /// <summary>
            /// Called when the data source applies data.
            /// </summary>
            internal virtual void OnData()
            {
            }

            /// <summary>
            /// Called when the data source reports that it has operated healthily for long enough that a
            /// failure from now on should be treated as the first one. It is called before
            /// <see cref="OnStatus"/> for the status the data source reported it with.
            /// </summary>
            internal virtual void OnResetThresholdMet()
            {
            }
        }
    }
}
