using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Internal.DataSources;
using LaunchDarkly.Sdk.Server.Subsystems;
using static LaunchDarkly.Sdk.Server.Subsystems.DataStoreTypes;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    using FactoryList = List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>;


    internal static partial class FDv2DataSource
    {
        /// <summary>
        /// Creates a new FDv2 data source.
        /// </summary>
        /// <param name="updatesSink">the sink that receives updates from the active source</param>
        /// <param name="initializers">List of data source factories used for initialization</param>
        /// <param name="synchronizers">List of data source factories used for synchronization</param>
        /// <param name="fdv1Synchronizers">List of data source factories used for FDv1 synchronization if fallback to FDv1 occurs</param>
        /// <param name="logger">the logger instance to use</param>
        /// <param name="startupFallbackTimeout">how long a synchronizer may go without providing data, before any
        /// data has been applied, before the data source falls back to the next synchronizer; null for the
        /// default of 10 seconds</param>
        /// <returns>a new data source instance</returns>
        public static IDataSource CreateFDv2DataSource(
            IDataSourceUpdatesV2 updatesSink,
            IList<SourceFactory> initializers,
            IList<SourceFactory> synchronizers,
            IList<SourceFactory> fdv1Synchronizers,
            Logger logger,
            TimeSpan? startupFallbackTimeout = null)
        {
            var sublogger = logger.SubLogger(LogNames.FDv2DataSourceSubLog);

            // The flow-control appliers (fast-fallback, blacklist, timed-fallback-and-recovery)
            // each watch for the FDv1 directive on their inputs and bail when it is set, so the
            // FDv1 fallback applier owns the transition uncontested. The directive arrives either
            // on UpdateStatus (errorInfo.FDv1Fallback) or on Apply (changeSet.FDv1Fallback) when
            // the response was a successful FDv2 payload that also carried the directive header.
            ActionApplierFactory blacklistWhenSuccessOrOff =
                (actionable) => new ActionApplierBlacklistWhenSuccessOrOff(actionable);
            ActionApplierFactory fastFallbackApplierFactory = (actionable) => new ActionApplierFastFallback(actionable);
            ActionApplierFactory timedFallbackAndRecoveryApplierFactory =
                (actionable) => new ActionApplierTimedFallbackAndRecovery(actionable, sublogger);

            // Before any data has been applied, a synchronizer that stays silent is abandoned after a short
            // startup timeout, if another synchronizer can take over.
            var dataAppliedObserver = new DataAppliedObserver();
            ActionApplierFactory synchronizerApplierFactory =
                (actionable) => new ActionApplierTimedFallbackAndRecovery(actionable, sublogger,
                    () => dataAppliedObserver.DataApplied,
                    startupFallbackTimeout ?? ActionApplierTimedFallbackAndRecovery.DefaultStartupFallbackTimeout);

            // The FDv1 fallback applier is phase-agnostic: when the directive is observed it
            // calls BlockAll(FDv2) to remove every FDv2 entry from the outer list, then GoToNext
            // lands on the FDv1 fallback entry (or on exhaustion when none was configured).
            ActionApplierFactory fdv1FallbackApplierFactory =
                (actionable) => new FDv1FallbackActionApplier(actionable);

            // The FDv1 fallback replaces the FDv2 synchronizers. Without an FDv2 synchronizer, there is
            // nothing to replace, so the data system does not use the FDv1 fallback. An FDv1 entry after
            // the initializers would otherwise start when the initializers finish or send the directive.
            var useFdv1Fallback = Any(synchronizers) && Any(fdv1Synchronizers);
            if (!Any(synchronizers) && Any(fdv1Synchronizers))
            {
                sublogger.Warn("An FDv1 fallback is configured without an FDv2 synchronizer; the FDv1 fallback is not used");
            }

            var initializationTracker =
                new InitializationTracker(Any(initializers), Any(synchronizers), useFdv1Fallback);
            var initializationObserver =
                new InitializationObserver(initializationTracker, DataSourceCategory.Initializers);
            var synchronizationObserver =
                new InitializationObserver(initializationTracker, DataSourceCategory.Synchronizers);
            var fallbackSynchronizationObserver =
                new InitializationObserver(initializationTracker, DataSourceCategory.FallbackSynchronizers);

            var underlyingComposites = new FactoryList();

            // Only create the initializers composite if initializers are provided
            if (initializers != null && initializers.Count > 0)
            {
                underlyingComposites.Add((
                    // Create the initializersCompositeSource with action logic unique to initializers
                    (sink) =>
                    {
                        var initializerFactory = new FactoryList();
                        for (int i = 0; i < initializers.Count; i++)
                        {
                            initializerFactory.Add((initializers[i],
                                fastFallbackApplierFactory,
                                CompositeEntryKind.FDv2));
                        }

                        // The common data source updates implements both IDataSourceUpdates and IDataSourceUpdatesV2.
                        return new CompositeSource("Initializers", sink, initializerFactory, sublogger, circular: false);
                    },
                    (actionable) => new CompositeObserver(
                        dataAppliedObserver,
                        initializationObserver,
                        fdv1FallbackApplierFactory(actionable),
                        blacklistWhenSuccessOrOff(actionable)),
                    CompositeEntryKind.FDv2
                ));
            }

            // Only create the synchronizers composite if synchronizers are provided
            if (synchronizers != null && synchronizers.Count > 0)
            {
                underlyingComposites.Add((
                    // Create synchronizersCompositeSource with action logic unique to synchronizers
                    (sink) =>
                    {
                        var synchronizersFactoryTuples =
                            new FactoryList();
                        for (int i = 0; i < synchronizers.Count; i++)
                        {
                            synchronizersFactoryTuples.Add((synchronizers[i],
                                synchronizerApplierFactory,
                                CompositeEntryKind.FDv2));
                        }

                        return new CompositeSource("Synchronizers", sink, synchronizersFactoryTuples, sublogger);
                    },
                    (actionable) => new CompositeObserver(dataAppliedObserver, synchronizationObserver,
                        fdv1FallbackApplierFactory(actionable)),
                    CompositeEntryKind.FDv2
                ));
            }

            // Add the FDv1 fallback synchronizers composite if it is used
            if (useFdv1Fallback)
            {
                underlyingComposites.Add((
                    // Create fdv1SynchronizersCompositeSource with action logic unique to fdv1Synchronizers
                    (sink) =>
                    {
                        var fdv1SynchronizersFactoryTuples =
                            new FactoryList();
                        for (int i = 0; i < fdv1Synchronizers.Count; i++)
                        {
                            // The Kind is irrelevant inside this inner sub-composite (its
                            // appliers never call BlockAll); FDv2 is the inert default.
                            fdv1SynchronizersFactoryTuples.Add((fdv1Synchronizers[i],
                                timedFallbackAndRecoveryApplierFactory,
                                CompositeEntryKind.FDv2));
                        }

                        return new CompositeSource("FDv1FallbackSynchronizers", sink, fdv1SynchronizersFactoryTuples, sublogger);
                    },
                    (applier) => fallbackSynchronizationObserver,
                    CompositeEntryKind.FDv1Fallback
                ));
            }

            return new CompletingDataSource(new CompositeSource("FDv2DataSource", updatesSink, underlyingComposites, sublogger, circular: false),
                initializationTracker);
        }

        /// <summary>
        /// Action applier for initializers that handles falling back to the next initializer when Interrupted and Off states is seen.
        /// </summary>
        private class ActionApplierFastFallback : IDataSourceObserver
        {
            private readonly ICompositeSourceActionable _actionable;

            public ActionApplierFastFallback(ICompositeSourceActionable actionable)
            {
                _actionable = actionable ?? throw new ArgumentNullException(nameof(actionable));
            }

            public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                // When the FDv1 directive rides on the status, the FDv1 fallback applier owns the
                // transition. Bail so we don't double-advance the inner initializers list.
                if (newError?.FDv1Fallback == true) return;

                // when an initializer has an issue, fall back
                if (newState == DataSourceState.Interrupted || newState == DataSourceState.Off || newError != null)
                {
                    _actionable.DisposeCurrent();
                    _actionable.GoToNext();
                    _actionable.StartCurrent();
                }
            }

            public void Apply(ChangeSet<ItemDescriptor> changeSet)
            {
                if (!changeSet.Selector.IsEmpty)
                {
                    // If the selector is non-empty, then we will transition from initializers to synchronizers.
                    // If it is empty we attempt to move to the next initializer. If there are none, that will
                    // trigger an error, which will then initiate the transition.
                    return;
                }

                // Empty selector with directive: still defer to the FDv1 fallback applier.
                if (changeSet.FDv1Fallback) return;

                _actionable.DisposeCurrent();
                _actionable.GoToNext();
                _actionable.StartCurrent();
            }
        }

        /// <summary>
        /// Action applier for synchronizers. It falls back to the next synchronizer when the current one is off,
        /// stays interrupted for too long, or provides no data in time during startup. It recovers to the first
        /// synchronizer when a later one stays valid for long enough.
        /// </summary>
        /// <remarks>
        /// Each condition only tells this applier that it is met. This applier is the only one that moves the
        /// composite, and it moves it at most once.
        /// </remarks>
        internal class ActionApplierTimedFallbackAndRecovery : IDataSourceObserver
        {
            private readonly ICompositeSourceActionable _actionable;
            private readonly Logger _log;
            private readonly object _lock = new object();
            private readonly TimeSpan _interruptedFallbackTimeout;
            private readonly TimeSpan _validRecoveryTimeout;
            private readonly TimeSpan _startupFallbackTimeout;
            private readonly Func<bool> _hasDataBeenApplied;
            // Met when the source provides no data within the startup timeout. It is armed only while the data
            // system has no data.
            private readonly TimedCondition _startupFallback;
            // Met when the source stays interrupted for the interrupted fallback timeout.
            private readonly TimedCondition _interruptedFallback;
            // Met when a source that is not the first stays valid for the valid recovery timeout.
            private readonly TimedCondition _validRecovery;
            // True after this applier moves the composite to another source, or after the FDv1 fallback takes
            // over. Statuses that its source reports after that are ignored.
            private bool _retired;
            private static readonly TimeSpan DefaultInterruptedFallbackTimeout = TimeSpan.FromMinutes(2);
            private static readonly TimeSpan DefaultValidRecoveryTimeout = TimeSpan.FromMinutes(5);
            internal static readonly TimeSpan DefaultStartupFallbackTimeout = TimeSpan.FromSeconds(10);

            public ActionApplierTimedFallbackAndRecovery(ICompositeSourceActionable actionable, Logger logger)
                : this(actionable, logger, DefaultInterruptedFallbackTimeout, DefaultValidRecoveryTimeout)
            {
            }

            // hasDataBeenApplied reports whether the data system has applied any data. While it has not, the
            // current source is abandoned if it provides no data within the startup timeout.
            public ActionApplierTimedFallbackAndRecovery(ICompositeSourceActionable actionable, Logger logger,
                Func<bool> hasDataBeenApplied, TimeSpan startupFallbackTimeout)
                : this(actionable, logger, DefaultInterruptedFallbackTimeout, DefaultValidRecoveryTimeout,
                    hasDataBeenApplied, startupFallbackTimeout)
            {
            }

            internal ActionApplierTimedFallbackAndRecovery(ICompositeSourceActionable actionable, Logger logger, TimeSpan interruptedFallbackTimeout, TimeSpan validRecoveryTimeout)
                : this(actionable, logger, interruptedFallbackTimeout, validRecoveryTimeout, null, TimeSpan.Zero)
            {
            }

            internal ActionApplierTimedFallbackAndRecovery(ICompositeSourceActionable actionable, Logger logger,
                TimeSpan interruptedFallbackTimeout, TimeSpan validRecoveryTimeout,
                Func<bool> hasDataBeenApplied, TimeSpan startupFallbackTimeout)
            {
                _actionable = actionable ?? throw new ArgumentNullException(nameof(actionable));
                _log = logger ?? throw new ArgumentNullException(nameof(logger));
                _interruptedFallbackTimeout = interruptedFallbackTimeout;
                _validRecoveryTimeout = validRecoveryTimeout;
                _hasDataBeenApplied = hasDataBeenApplied;
                _startupFallbackTimeout = startupFallbackTimeout;
                _startupFallback = new TimedCondition(startupFallbackTimeout, _lock, OnStartupFallbackMet);
                _interruptedFallback = new TimedCondition(interruptedFallbackTimeout, _lock, OnInterruptedFallbackMet);
                _validRecovery = new TimedCondition(validRecoveryTimeout, _lock, OnValidRecoveryMet);

                // An applier is created each time its source becomes the current source, so this times
                // the source from when it is started.
                if (_hasDataBeenApplied != null && !_hasDataBeenApplied())
                {
                    lock (_lock)
                    {
                        _startupFallback.Arm();
                    }
                }
            }

            public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                lock (_lock)
                {
                    if (_retired)
                    {
                        return;
                    }

                    // When the FDv1 directive rides on the status, the FDv1 fallback applier owns the
                    // transition. Stop here, so that this applier does not start the next synchronizer
                    // before the outer composite disposes this one.
                    if (newError?.FDv1Fallback == true)
                    {
                        Retire();
                        return;
                    }

                    switch (newState)
                    {
                        case DataSourceState.Off:
                            // An off source falls back at once. A source with a non-recoverable error is
                            // not used again.
                            FallBack(newError != null && !newError.Value.Recoverable);
                            break;
                        case DataSourceState.Valid:
                            _startupFallback.Disarm();
                            _interruptedFallback.Disarm();
                            if (!_actionable.IsAtFirst())
                            {
                                _validRecovery.Arm();
                            }
                            break;
                        case DataSourceState.Interrupted:
                            _validRecovery.Disarm();
                            _interruptedFallback.Arm();
                            break;
                        default:
                            _interruptedFallback.Disarm();
                            _validRecovery.Disarm();
                            break;
                    }
                }
            }

            public void Apply(ChangeSet<ItemDescriptor> changeSet)
            {
                // Data from the source ends its startup timeout; otherwise only status matters
                lock (_lock)
                {
                    _startupFallback.Disarm();
                }
            }

            // The condition callbacks below run while the lock is held.

            private void OnStartupFallbackMet()
            {
                // With no other source, the current source keeps running.
                if (_hasDataBeenApplied() || !_actionable.HasOtherSource())
                {
                    return;
                }

                _log.Info("Current data source has not provided data within {0} seconds of starting, falling back to next source.", _startupFallbackTimeout.TotalSeconds);
                FallBack(false);
            }

            private void OnInterruptedFallbackMet()
            {
                _log.Warn("Current data source has been interrupted for more than {0} minutes, falling back to next source.", _interruptedFallbackTimeout.TotalMinutes);
                FallBack(false);
            }

            private void OnValidRecoveryMet()
            {
                _log.Info("Current data source has been valid for more than {0} minutes, recovering to primary source.", _validRecoveryTimeout.TotalMinutes);
                Retire();
                _actionable.DisposeCurrent();
                _actionable.GoToFirst();
                _actionable.StartCurrent();
            }

            // Disposes the current source and starts the next one. The caller holds the lock.
            private void FallBack(bool blockCurrent)
            {
                Retire();
                if (blockCurrent)
                {
                    _actionable.BlockCurrent();
                }
                _actionable.DisposeCurrent();
                _actionable.GoToNext();
                _actionable.StartCurrent();
            }

            // Stops every condition and makes this applier ignore its source from now on. The caller holds
            // the lock.
            private void Retire()
            {
                _retired = true;
                _startupFallback.Disarm();
                _interruptedFallback.Disarm();
                _validRecovery.Disarm();
            }
        }

        /// <summary>
        /// Action applier that blacklists the current datasource when init occurs or when Off status is seen,
        /// then disposes the current datasource, goes to the next datasource, and starts it.
        /// </summary>
        /// <remarks>
        /// When the FDv1 directive rides on the input (changeset or error info), this applier
        /// bails so the FDv1 fallback applier can drive the transition uncontested.
        /// </remarks>
        internal class ActionApplierBlacklistWhenSuccessOrOff : IDataSourceObserver
        {
            private readonly ICompositeSourceActionable _actionable;

            public ActionApplierBlacklistWhenSuccessOrOff(ICompositeSourceActionable actionable)
            {
                _actionable = actionable ?? throw new ArgumentNullException(nameof(actionable));
            }

            public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                if (newState != DataSourceState.Off) return;
                if (newError?.FDv1Fallback == true) return;

                // When Off status is seen, blacklist current, dispose current, go to next, and start current
                _actionable.BlockCurrent();
                _actionable.DisposeCurrent();
                _actionable.GoToNext();
                _actionable.StartCurrent();
            }

            public void Apply(ChangeSet<ItemDescriptor> changeSet)
            {
                // If this change has a selector, then we know we can move out of the current phase.
                // This doesn't look at the type of the changeset (Full, Partial, None), because having
                // a selector means that we have some payload.
                // From a forward development perspective this could be because we had a local stale selector which was
                // persisted in some way, and we are getting up to date via an initializer.
                if (changeSet.Selector.IsEmpty) return;
                if (changeSet.FDv1Fallback) return;

                _actionable.BlockCurrent();
                _actionable.DisposeCurrent();
                _actionable.GoToNext();
                _actionable.StartCurrent();
            }
        }

        /// <summary>
        /// Action applier that observes an FDv1 fallback signal and advances the outer composite
        /// to the FDv1 fallback synchronizer entry. The directive may arrive either on
        /// <see cref="UpdateStatus"/> (errorInfo.FDv1Fallback) or on <see cref="Apply"/>
        /// (changeSet.FDv1Fallback) when a successful payload also carried the directive header.
        /// </summary>
        /// <remarks>
        /// Phase-agnostic: when attached to either the initializers entry or the synchronizers
        /// entry of the outer FDv2 composite, <see cref="ICompositeSourceActionable.BlockAll"/>
        /// removes every FDv2 entry in one shot, leaving the FDv1 fallback entry (if configured)
        /// as the next stop. When no FDv1 fallback entry was configured the outer list is exhausted
        /// and the composite halts the data system.
        ///
        /// The single-shot _triggered flag makes this applier idempotent in case the directive
        /// arrives more than once on the same propagation chain (for example, on a successful FDv2
        /// response the source emits Apply with the flag and then UpdateStatus(Off, FDv1Fallback)
        /// during shutdown).
        /// </remarks>
        internal class FDv1FallbackActionApplier : IDataSourceObserver
        {
            private readonly ICompositeSourceActionable _actionable;
            private int _triggered;

            public FDv1FallbackActionApplier(ICompositeSourceActionable actionable)
            {
                _actionable = actionable ?? throw new ArgumentNullException(nameof(actionable));
            }

            public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                if (newError?.FDv1Fallback != true) return;
                Trigger();
            }

            public void Apply(ChangeSet<ItemDescriptor> changeSet)
            {
                if (!changeSet.FDv1Fallback) return;
                Trigger();
            }

            private void Trigger()
            {
                if (Interlocked.CompareExchange(ref _triggered, 1, 0) != 0) return;

                _actionable.BlockAll(kind => kind == CompositeEntryKind.FDv2);
                // DisposeCurrent is defensive: a well-behaved source will have already shut
                // itself down by the time the directive is observed, but DisposeCurrent is
                // idempotent and guards against sources that don't.
                _actionable.DisposeCurrent();
                _actionable.GoToNext();
                _actionable.StartCurrent();
            }
        }


        /// <summary>
        /// Records whether any data has been applied, from any source.
        /// </summary>
        private class DataAppliedObserver : IDataSourceObserver
        {
            private volatile bool _dataApplied;

            public bool DataApplied => _dataApplied;

            public void Apply(ChangeSet<ItemDescriptor> changeSet)
            {
                _dataApplied = true;
            }

            public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
            }
        }

        public enum DataSourceCategory
        {
            Initializers,
            Synchronizers,
            FallbackSynchronizers
        }

        /// <summary>
        /// Observes signals from underlying composites to determine if the data source is initialized.
        /// </summary>
        private class InitializationObserver : IDataSourceObserver
        {
            private readonly InitializationTracker _initializationTracker;
            private readonly DataSourceCategory _category;

            public InitializationObserver(InitializationTracker initializationTracker, DataSourceCategory category)
            {
                _initializationTracker = initializationTracker ??
                                         throw new ArgumentNullException(nameof(initializationTracker));
                _category = category;
            }

            public void Apply(ChangeSet<ItemDescriptor> changeSet)
            {
                _initializationTracker.Apply(changeSet, _category);
            }

            public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                _initializationTracker.UpdateStatus(newState, newError, _category);
            }
        }

        private static bool Any<T>(params IList<T>[] items)
        {
            foreach (var item in items)
            {
                if (item != null && item.Count > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
