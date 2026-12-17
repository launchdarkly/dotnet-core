using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Internal;
using LaunchDarkly.Sdk.Internal.Concurrent;
using LaunchDarkly.Sdk.Internal.Http;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Subsystems;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    internal sealed class FDv2PollingDataSource : IDataSource
    {
        internal delegate Selector SelectorSource();

        private readonly IFDv2PollingRequestor _requestor;
        private readonly IDataSourceUpdates _dataSourceUpdates;
        private readonly TaskExecutor _taskExecutor;
        private readonly TimeSpan _pollInterval;
        private readonly AtomicBoolean _initialized = new AtomicBoolean(false);
        private readonly TaskCompletionSource<bool> _initTask;
        private readonly Logger _log;
        private readonly FDv2ProtocolHandler _protocolHandler = new FDv2ProtocolHandler();
        private readonly object _protocolLock = new object();
        private readonly SelectorSource _selectorSource;

        private CancellationTokenSource _canceler;
        private string _environmentId;

        private bool _disposed = false;
        private readonly AtomicBoolean _shuttingDown = new AtomicBoolean(false);

        /// <summary>
        /// The number of successful polls in a row after which the source reports that its reset threshold is
        /// met.
        /// </summary>
        internal const int ResetThresholdPolls = 2;

        // Successful polls in a row. Only the poll task uses it.
        private int _consecutiveSuccesses;

        /// <summary>
        /// Returns a string representation of this data source for informational purposes.
        /// </summary>
        public override string ToString() => "FDv2PollingDataSource";

        // Reports a status. The details overload is used whenever the sink supports it, so that the composite
        // knows this source reports its own reset threshold.
        private void ReportStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError,
            StatusDetails details = default)
        {
            if (_dataSourceUpdates is IDataSourceUpdatesV2 updatesWithDetails)
            {
                updatesWithDetails.UpdateStatus(newState, newError, details);
            }
            else
            {
                _dataSourceUpdates.UpdateStatus(newState, newError);
            }
        }

        // Reports a successful poll as valid, and reports the reset threshold on the poll that meets it.
        private void ReportSuccessfulPoll()
        {
            _consecutiveSuccesses++;
            ReportStatus(DataSourceState.Valid, null,
                new StatusDetails { ResetThresholdMet = _consecutiveSuccesses == ResetThresholdPolls });
        }

        private void ReportFailedPoll(DataSourceState newState, DataSourceStatus.ErrorInfo errorInfo)
        {
            _consecutiveSuccesses = 0;
            ReportStatus(newState, errorInfo);
        }

        internal FDv2PollingDataSource(
            LdClientContext context,
            IDataSourceUpdates dataSourceUpdates,
            IFDv2PollingRequestor requestor,
            TimeSpan pollInterval,
            SelectorSource selectorSource
        )
        {
            _requestor = requestor;
            _dataSourceUpdates = dataSourceUpdates;
            _taskExecutor = context.TaskExecutor;
            _pollInterval = pollInterval;
            _selectorSource = selectorSource;
            _initTask = new TaskCompletionSource<bool>();
            _log = context.Logger.SubLogger(LogNames.FDv2DataSourceSubLog);

            _log.Debug("Created LaunchDarkly FDv2 polling data source");
        }

        public bool Initialized => _initialized.Get();

        public Task<bool> Start()
        {
            lock (this)
            {
                // If we have a canceler, then the source has already been started.
                if (_canceler != null) return _initTask.Task;

                _log.Info("Starting LaunchDarkly FDv2 polling with interval: {0} milliseconds",
                    _pollInterval.TotalMilliseconds);
                _canceler = _taskExecutor.StartRepeatingTask(TimeSpan.Zero,
                    _pollInterval, UpdateTaskAsync);
            }

            return _initTask.Task;
        }

        private async Task UpdateTaskAsync()
        {
            _log.Debug("Polling LaunchDarkly for feature flag updates");
            try
            {
                var selector = _selectorSource();
                var response = await _requestor.PollingRequestAsync(selector);

                if (response == null)
                {
                    // This means we got a cached response (304), so we are valid.
                    // We could have previously been interrupted, so we need to return to valid even
                    // if there are no changes.
                    ReportSuccessfulPoll();
                    return;
                }

                if (response.Value.Headers != null)
                {
                    _environmentId = response.Value.Headers.FirstOrDefault(item =>
                            item.Key.ToLower() == HeaderConstants.EnvironmentId).Value
                        ?.FirstOrDefault();
                }

                var fdv1Fallback = HasFDv1FallbackHeader(response.Value.Headers);
                var applied = ProcessPollingResponse(response.Value, fdv1Fallback);

                // On a successful response carrying the directive, the changeset above already
                // rode the FDv1Fallback flag through to the appliers, which trigger the fallback
                // transition. Tear down the polling loop here so we stop hitting the server.
                if (fdv1Fallback)
                {
                    _log.Info("LaunchDarkly polling response indicates fallback to FDv1");
                    var fallbackError = new DataSourceStatus.ErrorInfo
                    {
                        Kind = DataSourceStatus.ErrorKind.Unknown,
                        Time = DateTime.Now,
                        FDv1Fallback = true
                    };
                    // Resolve _initTask so the polling source's Start() task doesn't leak when
                    // ProcessChangeSet failed (e.g. transient data store error): Shutdown below
                    // permanently cancels the poll loop, so the task would otherwise never
                    // complete. TrySet is a no-op if ProcessChangeSet already set it to true.
                    _initTask.TrySetResult(false);
                    Shutdown(fallbackError);
                    return;
                }

                // A response must contain at least one event. A response with no events is not
                // valid, so report it as invalid data. An initializer then moves to the next
                // initializer, and a synchronizer polls again.
                if (!response.Value.Events.Any())
                {
                    HandleJsonError("FDv2 polling response contains no events");
                }
                else if (applied)
                {
                    // A poll that applied data is valid, as a not-modified poll is. The action appliers act on
                    // this status; for example, it is what lets a polling fallback recover to the primary
                    // synchronizer.
                    ReportSuccessfulPoll();
                }
                else
                {
                    // The data could not be applied, so the poll does not count toward the reset threshold.
                    _consecutiveSuccesses = 0;
                }
            }
            catch (UnsuccessfulResponseException ex)
            {
                // Every failure is retried: a normal one by this source, and an unexpected one by the data
                // system after a delay. So the error is reported as recoverable either way.
                var failureClass = HttpErrors.ClassifyAndLogHttpFailure(_log, ex.StatusCode, "on polling request",
                    "will retry");
                var errorInfo = DataSourceStatus.ErrorInfo.FromHttpError(ex.StatusCode, true);

                // Check for LD fallback header
                if (ex.Headers != null)
                {
                    errorInfo.FDv1Fallback = ex.Headers
                        .Where(h => string.Equals(h.Key, "x-ld-fd-fallback", StringComparison.OrdinalIgnoreCase))
                        .SelectMany(h => h.Value)
                        .Any(v => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                }

                if (failureClass == FailureClass.Normal)
                {
                    ReportFailedPoll(DataSourceState.Interrupted, errorInfo);
                }
                else
                {
                    // An unexpected failure is not retried by this source. It stops, and the data system
                    // decides when to try again.
                    try
                    {
                        _initTask.SetResult(false);
                    }
                    catch (InvalidOperationException)
                    {
                        // the task was already set - nothing more to do
                    }

                    Shutdown(errorInfo);
                }
            }
            catch (JsonException ex)
            {
                _log.Error("Polling request received malformed data: {0}", LogValues.ExceptionSummary(ex));
                var errorInfo = new DataSourceStatus.ErrorInfo
                {
                    Kind = DataSourceStatus.ErrorKind.InvalidData,
                    Message = ex.Message,
                    Time = DateTime.Now,
                    Recoverable = true
                };
                ReportFailedPoll(DataSourceState.Interrupted, errorInfo);
            }
            catch (Exception ex)
            {
                var realEx = (ex is AggregateException ae) ? ae.Flatten() : ex;
                _log.Warn("Polling for feature flag updates failed: {0}", LogValues.ExceptionSummary(ex));
                _log.Debug(LogValues.ExceptionTrace(ex));
                var errorInfo = DataSourceStatus.ErrorInfo.FromException(realEx, true); // default to recoverable
                ReportFailedPoll(DataSourceState.Interrupted, errorInfo);
            }
        }

        // Returns true if any changeset in the response was applied.
        private bool ProcessPollingResponse(FDv2PollingResponse response, bool fdv1Fallback)
        {
            var applied = false;
            lock (_protocolLock)
            {
                _protocolHandler.Reset();

                foreach (var evt in response.Events)
                {
                    var action = _protocolHandler.HandleEvent(evt);
                    applied |= ProcessProtocolAction(action, fdv1Fallback);
                }
            }
            return applied;
        }

        private void HandleJsonError(string message)
        {
            _log.Error("LaunchDarkly polling request received invalid data: {0}", message);

            var errorInfo = new DataSourceStatus.ErrorInfo
            {
                Kind = DataSourceStatus.ErrorKind.InvalidData,
                Message = message,
                Time = DateTime.Now,
                Recoverable = true
            };
            ReportFailedPoll(DataSourceState.Interrupted, errorInfo);
        }

        // Returns true if the action was a changeset that was applied.
        private bool ProcessProtocolAction(IFDv2ProtocolAction action, bool fdv1Fallback)
        {
            switch (action)
            {
                case FDv2ActionChangeset changesetAction:
                    return ProcessChangeSet(changesetAction.Changeset, fdv1Fallback);
                case FDv2ActionError errorAction:
                    _log.Error("FDv2 error event: {0} - {1}", errorAction.Id, errorAction.Reason);
                    break;
                case FDv2ActionGoodbye goodbyeAction:
                    _log.Info("FDv2 server disconnecting: {0}", goodbyeAction.Reason);
                    break;
                case FDv2ActionInternalError internalErrorAction:
                    _log.Error("FDv2 protocol error ({0}): {1}", internalErrorAction.ErrorType,
                        internalErrorAction.Message);
                    // Handle JsonError by updating status to Interrupted with InvalidData error kind
                    if (internalErrorAction.ErrorType == FDv2ProtocolErrorType.JsonError)
                    {
                        HandleJsonError(internalErrorAction.Message);
                    }
                    break;
                case FDv2ActionNone _:
                    // No action needed
                    break;
                default:
                    // Represents an implementation error. Actions expanded without the handling
                    // being expanded.
                    _log.Error("Unhandled FDv2 Protocol Action.");
                    break;
            }
            return false;
        }

        // Returns true if the changeset was applied.
        private bool ProcessChangeSet(FDv2ChangeSet fdv2ChangeSet, bool fdv1Fallback)
        {
            if (!(_dataSourceUpdates is ITransactionalDataSourceUpdates transactionalDataSourceUpdates))
                throw new InvalidOperationException("Cannot apply updates to non-transactional data source");

            // This source delivers LaunchDarkly data, which it declares may be persisted. An initializer or
            // synchronizer declares that for every basis and delta it returns (DATASYSTEM 1.1.7 and 1.2.8).
            var dataStoreChangeSet = FDv2ChangeSetTranslator.ToChangeSet(fdv2ChangeSet, _log, true,
                environmentId: _environmentId, fdv1Fallback: fdv1Fallback);

            // If the update fails, then we wait until the next poll and try again.
            // This is different from a streaming data source, which will need to re-start to get an initial
            // payload.
            if (!transactionalDataSourceUpdates.Apply(dataStoreChangeSet)) return false;

            // Only mark as initialized after successfully applying a changeset
            if (!_initialized.GetAndSet(true))
            {
                _initTask.TrySetResult(true);
                _log.Info("First polling request successful");
            }
            return true;
        }

        void IDisposable.Dispose()
        {
            // dispose is currently overloaded with shutdown responsibility, we handle this first
            Shutdown(null);

            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing) {
                // dispose managed resources if any
                _requestor.Dispose();
            }

            _disposed = true;
        }

        private void Shutdown(DataSourceStatus.ErrorInfo? errorInfo)
        {
            // Prevent concurrent shutdown calls - only allow the first call to proceed
            // GetAndSet returns the OLD value, so if it was already true, we return early
            if (_shuttingDown.GetAndSet(true)) return;

            _canceler?.Cancel();
            ReportStatus(DataSourceState.Off, errorInfo);
        }

        internal static bool HasFDv1FallbackHeader(
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
        {
            if (headers == null) return false;
            return headers
                .Where(h => string.Equals(h.Key, "x-ld-fd-fallback", StringComparison.OrdinalIgnoreCase))
                .SelectMany(h => h.Value)
                .Any(v => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
        }
    }
}
