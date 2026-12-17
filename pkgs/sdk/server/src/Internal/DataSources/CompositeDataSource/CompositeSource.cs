using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Internal;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Subsystems;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// A composite source is a source that can dynamically switch between sources with the
    /// help of a list of <see cref="SourceFactory"/> delegates and <see cref="ActionApplierFactory"/> delegates.
    /// The SourceFactory delegates are used to create the data sources, and the ActionApplierFactory creates the action appliers that are used
    ///  to apply actions to the composite source as updates are received from the data sources.
    /// </summary>
    /// <remarks>
    /// A composite that is given a <see cref="ParkPolicy"/> can park an entry: the entry stays in the list
    /// but is skipped until its park delay has passed. If it is also given an idle entry, then when every
    /// entry in the list is parked the idle entry becomes current, and its action applier waits for the
    /// first entry to become usable again. The list does not know about the idle entry. A composite without
    /// a park policy never parks an entry, and is exhausted when its list runs out.
    /// </remarks>
    internal sealed class CompositeSource : IDataSource, ICompositeSourceActionable
    {
        // All mutable state and the internal action queue are protected by this lock.
        // We also use a small, non-recursive action queue so that any re-entrant calls
        // from action applier logic is serialized and processed iteratively instead
        // of recursively, avoiding the risk of stack overflows.
        private readonly string _compositeDescription;
        private readonly Logger _log;
        private readonly object _lock = new object();
        private readonly object _actionQueueLock = new object();
        private readonly Queue<Action> _pendingActions = new Queue<Action>();
        private bool _actionQueueShutdown = false;
        private bool _isProcessingActions;
        private bool _disposed;

        private readonly IDataSourceUpdatesV2 _originalUpdateSink;
        private readonly IDataSourceUpdatesV2 _sanitizedUpdateSink;
        private readonly SourcesList<CompositeEntry> _sourcesList;
        private readonly DisableableDataSourceUpdatesTracker _disableableTracker;

        // The policy for parking entries, or null if entries are never parked.
        private readonly ParkPolicy _parkPolicy;

        // The entry that becomes current while every entry in the list is parked, or null if there is none.
        // It is not in the list.
        private readonly CompositeEntry _idleEntry;

        // Tracks the entry from the sources list that was used to create the current
        // data source instance. This allows operations such as blacklist to remove
        // the correct entry from the list. It may also be the idle entry.
        private CompositeEntry _currentEntry;
        private IDataSource _currentDataSource;

        // The action applier created for the current data source, if it can be retired. It is retired when
        // the composite stops using that data source, so that its timers cannot act on the composite later.
        private IRetirable _currentApplier;

        // The pending start of the next entry after a park, if any. While it is pending, no data source is
        // current and none is started.
        private CancellationTokenSource _pendingDelayedStart;

        /// <summary>
        /// Creates a new <see cref="CompositeSource"/>. Each entry carries an explicit
        /// <see cref="CompositeEntryKind"/> so appliers can express "block every FDv2 entry"
        /// via <see cref="ICompositeSourceActionable.BlockAll"/> without needing to know list
        /// positions. For inner sub-composites whose entries never participate in cross-kind
        /// blocking, callers should pass <see cref="CompositeEntryKind.FDv2"/> uniformly.
        /// </summary>
        /// <param name="compositeDescription">description of the composite source for logging purposes</param>
        /// <param name="updatesSink">the sink that receives updates from the active source</param>
        /// <param name="factoryTuples">the ordered list of source factories, action applier factories, and entry kinds</param>
        /// <param name="logger">the logger instance to use</param>
        /// <param name="circular">whether to loop off the end of the list back to the start when fallback occurs</param>
        /// <param name="parkPolicy">how to park entries, or null if entries are never parked</param>
        /// <param name="idleEntry">the factories of the entry that becomes current while every entry is parked,
        /// or null for none; only used with a park policy</param>
        public CompositeSource(
            string compositeDescription,
            IDataSourceUpdatesV2 updatesSink,
            IList<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)> factoryTuples,
            Logger logger,
            bool circular = true,
            ParkPolicy parkPolicy = null,
            (SourceFactory Factory, ActionApplierFactory ActionApplierFactory)? idleEntry = null)
        {
            if (updatesSink is null)
            {
                throw new ArgumentNullException(nameof(updatesSink));
            }
            if (factoryTuples is null)
            {
                throw new ArgumentNullException(nameof(factoryTuples));
            }

            _compositeDescription = compositeDescription;
            _log = logger;

            _originalUpdateSink = updatesSink;
            _sanitizedUpdateSink = new DataSourceUpdatesSanitizer(updatesSink);

            // this tracker is used to disconnect the current source from the updates sink when it is no longer needed.
            _disableableTracker = new DisableableDataSourceUpdatesTracker();

            _sourcesList = new SourcesList<CompositeEntry>(
                circular: circular,
                initialList: factoryTuples.Select(t => new CompositeEntry(t.Factory, t.ActionApplierFactory, t.Kind))
            );

            _parkPolicy = parkPolicy;
            if (parkPolicy != null && idleEntry.HasValue)
            {
                _idleEntry = new CompositeEntry(idleEntry.Value.Factory, idleEntry.Value.ActionApplierFactory,
                    CompositeEntryKind.FDv2);
            }
        }

        /// <summary>
        /// Returns a string representation of this data source for informational purposes.
        /// </summary>
        public override string ToString() => _compositeDescription;

        /// <summary>
        /// When <see cref="Start"/> is called, the current data source is started. This should only be called once.
        /// </summary>
        /// <returns>
        /// a task that completes when the underlying current source has finished starting
        /// </returns>
        public Task<bool> Start()
        {
            return StartCurrent();
        }

        /// <summary>
        /// Returns whether the current underlying data source has finished initializing.
        /// </summary>
        public bool Initialized => _currentDataSource?.Initialized ?? false;

        /// <summary>
        /// Disposes of the composite data source.
        /// </summary>
        public void Dispose()
        {
            InternalDispose();
        }

        private void InternalDispose(DataSourceStatus.ErrorInfo? error = null)
        {
            lock (_actionQueueLock)
            {
                _pendingActions.Clear();
                _actionQueueShutdown = true;
            }
            // When disposing the whole composite, we bypass the action queue and tear
            // down the current data source immediately while still honoring the same
            // state transitions under the shared lock. Any queued actions become no-ops
            // because there is no current data source
            // been disconnected.
            IRetirable applierToRetire;
            lock (_lock)
            {
                CancelDelayedStartUnderLock();

                // cut off all the update proxies that have been handed out first
                _disableableTracker.DisablePreviouslyTracked();

                // dispose of the current data source
                applierToRetire = DisposeCurrentDataSourceUnderLock();
                _currentEntry = null;
                _disposed = true;
            }
            applierToRetire?.Retire();

            // report state Off directly to the original sink, bypassing the sanitizer
            // which would map Off to Interrupted (that mapping is only for underlying sources)
            _originalUpdateSink.UpdateStatus(DataSourceState.Off, error);
        }

        /// <summary>
        /// Enqueue a state-changing operation to be executed under the shared lock.
        /// If no other operation is currently running, this will asynchronously process
        /// the queue on a background thread. Any re-entrant calls from within the operations
        /// will only enqueue more work; they will not trigger another processing loop, so
        /// the call stack does not grow with the queue length. Processing actions on a
        /// background thread prevents blocking the calling thread and allows operations like
        /// disposal to proceed even when actions are continuously being enqueued.
        /// </summary>
        private void EnqueueAction(Action action)
        {
            bool shouldProcess = false;
            lock (_actionQueueLock)
            {
                if (_actionQueueShutdown)
                {
                    return;
                }
                _pendingActions.Enqueue(action);
                if (!_isProcessingActions)
                {
                    _isProcessingActions = true;
                    shouldProcess = true;
                }
            }

            if (shouldProcess)
            {
                // Process actions on a background thread to prevent blocking the caller
                // and allow Start() to return even when actions are continuously enqueued
                _ = Task.Run(() => ProcessQueuedActions());
            }
        }

        /// <summary>
        /// Processes the queued actions on a background thread.
        /// </summary>
        private void ProcessQueuedActions()
        {
            while (true)
            {
                Action action;
                lock (_actionQueueLock)
                {
                    // Check if disposed to allow disposal to interrupt action processing
                    if (_actionQueueShutdown || _pendingActions.Count == 0)
                    {
                        _isProcessingActions = false;
                        return;
                    }

                    action = _pendingActions.Dequeue();
                }

                // Execute outside of the lock so that operations can do more work,
                // including calling back into the composite and queuing additional
                // actions without blocking the queue.
                // If an action throws an exception, catch it and continue processing
                // the next action to prevent one failure from stopping all processing.
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    // Continue processing remaining actions even if one fails
                    LogHelpers.LogException(_log, _compositeDescription + " failed to process an action", e);
                }
            }
        }

        // Disposes of the current data source and clears it. The data source is cleared even if
        // its Dispose throws, so that the composite does not go on treating it as current.
        // Returns the action applier of that data source, if it can be retired. The caller retires
        // it after releasing _lock, because an applier calls into the composite while holding a lock
        // of its own, so taking the applier's lock while holding _lock could deadlock.
        // This method must only be called while holding _lock.
        private IRetirable DisposeCurrentDataSourceUnderLock()
        {
            var dataSource = _currentDataSource;
            var applier = _currentApplier;
            _currentDataSource = null;
            _currentApplier = null;
            try
            {
                dataSource?.Dispose();
            }
            catch (Exception e)
            {
                LogHelpers.LogException(_log, _compositeDescription + " failed to dispose of " + dataSource, e);
            }
            return applier;
        }

        // This method must only be called while holding _lock.
        private void TryFindNextUnderLock()
        {
            // While a delayed start is pending, the next entry is started when it ends, not before.
            if (_currentDataSource != null || _pendingDelayedStart != null)
            {
                return;
            }

            var entry = _parkPolicy is null ? _sourcesList.Next() : _sourcesList.Next(IsEligibleUnderLock);

            if (entry is null)
            {
                // With every remaining entry parked, the idle entry waits for the first one to become usable
                // again. With nothing parked there is nothing to wait for, so the composite is exhausted as it
                // would be without an idle entry.
                if (_idleEntry != null && AnyParkedUnderLock())
                {
                    GoIdleUnderLock();
                    return;
                }

                // Failed to find a next source, report error and shut down the composite source
                var errorInfo = new DataSourceStatus.ErrorInfo
                {
                    Kind = DataSourceStatus.ErrorKind.Unknown,
                    Message = "Composite source " + _compositeDescription + " has exhausted its constituent sources.",
                    Time = DateTime.Now
                };
                InternalDispose(errorInfo);
                return;
            }

            CreateDataSourceUnderLock(entry);
        }

        // Creates the data source and action applier of an entry and makes them current.
        // This method must only be called while holding _lock.
        private void CreateDataSourceUnderLock(CompositeEntry entry)
        {
            // here we wrap the sink in observability so that we can trigger actions, the sanitized sink is
            // invoked before the observers to ensure actions don't trigger before data can propagate
            var observers = new List<IDataSourceObserver>();
            var observableUpdates = new ObservableDataSourceUpdates(_sanitizedUpdateSink, observers);
            var disableableUpdates = _disableableTracker.WrapAndTrack(observableUpdates);

            _currentEntry = entry;
            IDataSource dataSource;
            try
            {
                dataSource = entry.Factory(disableableUpdates);
            }
            catch (Exception e) when (_parkPolicy != null && entry != _idleEntry)
            {
                // There is no action applier yet to act on the failure, so the composite parks the entry
                // itself and moves on, as it would after an unexpected failure of a data source.
                LogHelpers.LogException(_log, _compositeDescription + " failed to create a data source", e);
                ParkEntryUnderLock(entry, LogValues.ExceptionSummary(e).ToString());
                ScheduleDelayedStartUnderLock();
                return;
            }

            _currentDataSource = dataSource;
            entry.Description = dataSource?.ToString();

            // The action applier is created only once the data source exists. If the factory throws, no
            // applier is left behind to act on whichever data source becomes current later. The data source
            // has not been started yet, so it cannot have reported anything to the applier.
            if (entry.ActionApplierFactory != null)
            {
                var applier = entry.ActionApplierFactory(this);
                observers.Add(applier);
                _currentApplier = applier as IRetirable;
            }
        }

        // Makes the idle entry current. This method must only be called while holding _lock.
        private void GoIdleUnderLock()
        {
            // Log once each time the composite runs out of usable entries, and not again each time the idle
            // entry wakes before any entry is usable.
            if (_currentEntry != _idleEntry)
            {
                var wait = TimeUntilEarliestUnparkUnderLock() ?? TimeSpan.Zero;
                _log.Warn("{0}: every data source is backing off; the next attempt is in {1} seconds.",
                    _compositeDescription, (long)Math.Ceiling(wait.TotalSeconds));
            }

            _sanitizedUpdateSink.UpdateStatus(DataSourceState.Interrupted, null);
            CreateDataSourceUnderLock(_idleEntry);
        }

        // Parks an entry. This method must only be called while holding _lock.
        private void ParkEntryUnderLock(CompositeEntry entry, string reason)
        {
            entry.ParkCount++;
            var delay = _parkPolicy.ParkDelay(entry.ParkCount);
            entry.UnparkTime = _parkPolicy.Now + delay;
            _log.Warn("{0}: {1} is backing off for {2} seconds after an unexpected error ({3}); it will be retried.",
                _compositeDescription, entry.Description ?? "a data source that failed to be created",
                (long)Math.Ceiling(delay.TotalSeconds), reason);
        }

        // Returns whether an entry is not parked. An entry whose park delay has passed stops being parked here,
        // when that is first observed. This method must only be called while holding _lock.
        private bool IsEligibleUnderLock(CompositeEntry entry)
        {
            if (entry.UnparkTime is null)
            {
                return true;
            }
            if (_parkPolicy.Now < entry.UnparkTime.Value)
            {
                return false;
            }

            entry.UnparkTime = null;
            _log.Info("{0}: {1} is eligible to run again.", _compositeDescription, entry.Description);
            return true;
        }

        // This method must only be called while holding _lock.
        private bool AnyParkedUnderLock()
        {
            for (var i = 0; i < _sourcesList.Length; i++)
            {
                if (!IsEligibleUnderLock(_sourcesList[i]))
                {
                    return true;
                }
            }
            return false;
        }

        // An entry whose park delay has passed is not parked, even if that has not been observed yet, so it is
        // not counted here. This method must only be called while holding _lock.
        private TimeSpan? TimeUntilEarliestUnparkUnderLock()
        {
            var now = _parkPolicy.Now;
            TimeSpan? earliest = null;
            for (var i = 0; i < _sourcesList.Length; i++)
            {
                var unparkTime = _sourcesList[i].UnparkTime;
                if (unparkTime.HasValue && now < unparkTime.Value &&
                    (earliest is null || unparkTime.Value < earliest.Value))
                {
                    earliest = unparkTime;
                }
            }
            return earliest - now;
        }

        // Starts the next entry after the failover delay. This method must only be called while holding _lock.
        private void ScheduleDelayedStartUnderLock()
        {
            CancelDelayedStartUnderLock();
            var canceller = new CancellationTokenSource();
            _pendingDelayedStart = canceller;
            _ = Task.Delay(_parkPolicy.NextFailoverDelay(), canceller.Token).ContinueWith(delayTask =>
            {
                if (!delayTask.IsCanceled)
                {
                    EnqueueAction(() => RunDelayedStart(canceller));
                }
            }, TaskScheduler.Default);
        }

        // This method must only be called while holding _lock.
        private void CancelDelayedStartUnderLock()
        {
            var canceller = _pendingDelayedStart;
            if (canceller is null)
            {
                return;
            }
            _pendingDelayedStart = null;
            canceller.Cancel();
            canceller.Dispose();
        }

        private void RunDelayedStart(CancellationTokenSource canceller)
        {
            lock (_lock)
            {
                // The start was cancelled or replaced, or something else became current in the meantime.
                if (_pendingDelayedStart != canceller || _currentDataSource != null)
                {
                    return;
                }
                _pendingDelayedStart = null;
            }
            canceller.Dispose();
            RunStartCurrent(new TaskCompletionSource<bool>());
        }

        // Finds the next source if there is no current source, and starts the current source. This runs as a
        // queued action.
        private void RunStartCurrent(TaskCompletionSource<bool> tcs)
        {
            try
            {
                IDataSource dataSourceToStart;
                bool disposed;
                lock (_lock)
                {
                    TryFindNextUnderLock();
                    dataSourceToStart = _currentDataSource;
                    disposed = _disposed;
                }

                if (disposed)
                {
                    // Disposed while getting the data source.
                    tcs.SetResult(false);
                    return;
                }

                if (dataSourceToStart is null)
                {
                    // No sources available.
                    tcs.SetResult(false);
                    return;
                }

                // Start the source asynchronously and complete the task when it finishes.
                // We do this outside the lock to avoid blocking the queue.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        _log.Debug("{0} started {1}.", _compositeDescription, dataSourceToStart.ToString());
                        var result = await dataSourceToStart.Start().ConfigureAwait(false);
                        tcs.TrySetResult(result);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                });
            }
            catch (Exception ex)
            {
                // If an exception occurs while finding or setting up the data source,
                // ensure the task is completed so callers don't wait indefinitely.
                tcs.TrySetException(ex);
            }
        }

        #region ICompositeSourceActionable

        public Task<bool> StartCurrent()
        {
            if (_disposed)
            {
                return Task.FromResult(false);
            }

            var tcs = new TaskCompletionSource<bool>();
            EnqueueAction(() => RunStartCurrent(tcs));
            return tcs.Task;
        }

        public void DisposeCurrent()
        {
            if (_disposed)
            {
                return;
            }

            EnqueueAction(() =>
            {
                IRetirable applierToRetire;
                lock (_lock)
                {
                    String currentDescription = _currentDataSource?.ToString();
                    _log.Debug("{0} is going to dispose of {1}.", _compositeDescription, currentDescription);

                    // cut off all the update proxies that have been handed out first, this is
                    // necessary to avoid a cascade of actions leading to callbacks leading to actions, etc.
                    _disableableTracker.DisablePreviouslyTracked();

                    // dispose of the current data source
                    applierToRetire = DisposeCurrentDataSourceUnderLock();

                    // spoof interrupted (if the underlying source reported interrupted, sanitizer will not report it again)
                    _sanitizedUpdateSink.UpdateStatus(DataSourceState.Interrupted, null);
                }
                applierToRetire?.Retire();
            });
        }

        public void GoToNext()
        {
            if (_disposed)
            {
                return;
            }

            EnqueueAction(() =>
            {
                IRetirable applierToRetire;
                lock (_lock)
                {
                    // Get description of current source before disposing it
                    String previousDescription = _currentDataSource?.ToString();

                    // cut off all the update proxies that have been handed out first, this is
                    // necessary to avoid a cascade of actions leading to callbacks leading to actions, etc.
                    _disableableTracker.DisablePreviouslyTracked();

                    applierToRetire = DisposeCurrentDataSourceUnderLock();

                    // spoof interrupted (if the underlying source reported interrupted, sanitizer will not report it again)
                    _sanitizedUpdateSink.UpdateStatus(DataSourceState.Interrupted, null);

                    // An explicit move replaces a pending delayed start.
                    CancelDelayedStartUnderLock();
                    TryFindNextUnderLock();

                    String currentDescription = _currentDataSource?.ToString();
                    logTransition(previousDescription, currentDescription);
                }
                applierToRetire?.Retire();
            });
        }

        public void GoToFirst()
        {
            if (_disposed)
            {
                return;
            }

            EnqueueAction(() =>
            {
                IRetirable applierToRetire;
                lock (_lock)
                {
                    String previousDescription = _currentDataSource?.ToString();

                    // moving always disconnects the current source
                    _disableableTracker.DisablePreviouslyTracked();

                    applierToRetire = DisposeCurrentDataSourceUnderLock();

                    // spoof interrupted (if the underlying source reported interrupted, sanitizer will not report it again)
                    _sanitizedUpdateSink.UpdateStatus(DataSourceState.Interrupted, null);

                    // An explicit move replaces a pending delayed start.
                    CancelDelayedStartUnderLock();
                    _sourcesList.Reset();
                    TryFindNextUnderLock();

                    String currentDescription = _currentDataSource?.ToString();

                    logTransition(previousDescription, currentDescription);
                }
                applierToRetire?.Retire();
            });
        }

        public bool IsAtFirst()
        {
            lock (_lock)
            {
                if (_currentEntry is null)
                {
                    return false; // No current entry means we're not at first
                }
                return _sourcesList.IndexOf(_currentEntry) == 0;
            }
        }

        public bool HasOtherSource()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return false;
                }
                for (var i = 0; i < _sourcesList.Length; i++)
                {
                    var entry = _sourcesList[i];
                    if (entry != _currentEntry && (_parkPolicy is null || IsEligibleUnderLock(entry)))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public void BlockCurrent()
        {
            if (_disposed)
            {
                return;
            }

            EnqueueAction(() =>
            {
                lock (_lock)
                {
                    // If we've never had a current entry, there's nothing to blacklist. The idle entry is not
                    // in the list, so it cannot be blocked either.
                    if (_currentEntry is null || _currentEntry == _idleEntry)
                    {
                        return;
                    }

                    String currentDescription = _currentDataSource?.ToString();

                    // remove the entry for our current source
                    // note: blacklisting does not tear down the current data source, it just prevents it from being used again
                    _sourcesList.Remove(_currentEntry);
                    _currentEntry = null;

                    _log.Debug("{0} has blocked factory used to create {1} from being used again.", _compositeDescription, currentDescription);
                }
            });
        }

        public void BlockAll(Predicate<CompositeEntryKind> kindMatches)
        {
            if (kindMatches is null) throw new ArgumentNullException(nameof(kindMatches));
            if (_disposed)
            {
                return;
            }

            EnqueueAction(() =>
            {
                lock (_lock)
                {
                    var removed = _sourcesList.RemoveAll(entry => kindMatches(entry.Kind));
                    if (removed == 0)
                    {
                        return;
                    }

                    // If the current entry was removed, clear the reference so a subsequent
                    // BlockCurrent doesn't accidentally remove a remaining entry. The current
                    // data source is left running -- callers are expected to follow BlockAll
                    // with DisposeCurrent / GoToNext when they want it torn down.
                    if (_currentEntry != null && _currentEntry != _idleEntry && kindMatches(_currentEntry.Kind))
                    {
                        _currentEntry = null;
                    }

                    _log.Debug("{0} blocked {1} entries by kind predicate.", _compositeDescription, removed);
                }
            });
        }

        public void ParkCurrent(DataSourceStatus.ErrorInfo? error)
        {
            if (_disposed)
            {
                return;
            }

            EnqueueAction(() =>
            {
                lock (_lock)
                {
                    // Only an entry in the list can be parked, so not the idle entry or a blocked one.
                    if (_parkPolicy is null || _currentEntry is null || _sourcesList.IndexOf(_currentEntry) < 0)
                    {
                        return;
                    }
                    ParkEntryUnderLock(_currentEntry, error?.ToString() ?? "no error information");
                }
            });
        }

        public void ResetCurrentParkCount()
        {
            if (_disposed)
            {
                return;
            }

            EnqueueAction(() =>
            {
                lock (_lock)
                {
                    if (_currentEntry != null && _sourcesList.IndexOf(_currentEntry) >= 0)
                    {
                        _currentEntry.ParkCount = 0;
                    }
                }
            });
        }

        public void StartNextAfterFailoverDelay()
        {
            if (_disposed)
            {
                return;
            }

            EnqueueAction(() =>
            {
                lock (_lock)
                {
                    if (_parkPolicy is null || _disposed)
                    {
                        return;
                    }
                    ScheduleDelayedStartUnderLock();
                }
            });
        }

        public bool HasMorePreferredEligible()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return false;
                }
                // Every entry in the list is more preferred than a current entry that is not in it.
                var currentIndex = _currentEntry is null ? -1 : _sourcesList.IndexOf(_currentEntry);
                var end = currentIndex < 0 ? _sourcesList.Length : currentIndex;
                for (var i = 0; i < end; i++)
                {
                    if (_parkPolicy is null || IsEligibleUnderLock(_sourcesList[i]))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public TimeSpan? TimeUntilEarliestUnpark()
        {
            lock (_lock)
            {
                return _parkPolicy is null ? (TimeSpan?)null : TimeUntilEarliestUnparkUnderLock();
            }
        }

        private void logTransition(String previousDescription, String currentDescription) {
            if (previousDescription != null && currentDescription != null) {
                _log.Debug("{0} transitioned from {1} to {2}.", _compositeDescription, previousDescription, currentDescription);
            } else if (previousDescription != null) {
                _log.Debug("{0} transitioned away from {1}.", _compositeDescription, previousDescription);
            } else if (currentDescription != null) {
                _log.Debug("{0} at {1}.", _compositeDescription, currentDescription);
            }
        }

        #endregion
    }
}
