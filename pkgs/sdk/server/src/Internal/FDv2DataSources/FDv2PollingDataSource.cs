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

        // Why the current response was rejected, when it also carries the FDv1 fallback directive, so that the
        // directive's status can carry the reason. Polls run one at a time, and each one starts by clearing it.
        private DataSourceStatus.ErrorInfo? _rejectionWithFallback;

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
            _rejectionWithFallback = null;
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
                var completed = ProcessPollingResponse(response.Value, fdv1Fallback);

                // A response must contain at least one event, and must end in a changeset or a failure. A
                // response that does neither is not valid, so report it as invalid data. An initializer then
                // moves to the next initializer, and a synchronizer polls again.
                if (!response.Value.Events.Any())
                {
                    ReportInvalidResponse(DataSourceStatus.ErrorKind.InvalidData,
                        "FDv2 polling response contains no events", fdv1Fallback);
                }
                else if (!completed)
                {
                    ReportInvalidResponse(DataSourceStatus.ErrorKind.InvalidData,
                        "FDv2 polling response ended before a payload was transferred", fdv1Fallback);
                }

                // A response carrying the directive ends the polling loop, so we stop hitting the server, and
                // the directive is reported whether or not the response could be used. On a successful response
                // the changeset above already rode the FDv1Fallback flag through to the appliers. When the
                // response was rejected, the status carries the reason.
                if (fdv1Fallback)
                {
                    _log.Info("LaunchDarkly polling response indicates fallback to FDv1");
                    var rejection = _rejectionWithFallback;
                    var fallbackError = new DataSourceStatus.ErrorInfo
                    {
                        Kind = rejection?.Kind ?? DataSourceStatus.ErrorKind.Unknown,
                        Message = rejection?.Message,
                        Time = DateTime.Now,
                        FDv1Fallback = true
                    };
                    // Resolve _initTask so the polling source's Start() task doesn't leak when
                    // ProcessChangeSet failed (e.g. transient data store error): Shutdown below
                    // permanently cancels the poll loop, so the task would otherwise never
                    // complete. TrySet is a no-op if ProcessChangeSet already set it to true.
                    _initTask.TrySetResult(false);
                    Shutdown(fallbackError);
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

        // A response has one outcome: its first changeset, or its first failure. Events after that are not
        // read, so a response that fails applies nothing. Returns false if the response ended with neither.
        private bool ProcessPollingResponse(FDv2PollingResponse response, bool fdv1Fallback)
        {
            lock (_protocolLock)
            {
                _protocolHandler.Reset();

                foreach (var evt in response.Events)
                {
                    var action = _protocolHandler.HandleEvent(evt);
                    if (ProcessProtocolAction(action, fdv1Fallback))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // When the response carries the FDv1 fallback directive, the directive is its outcome, and it is reported
        // when the source shuts down after the response, with this rejection as its reason. An interrupted status
        // reported first could make the data system move on before it sees the directive.
        private void ReportInvalidResponse(DataSourceStatus.ErrorKind kind, string message, bool fdv1Fallback)
        {
            _log.Error("LaunchDarkly polling request received invalid data: {0}", message);

            var errorInfo = new DataSourceStatus.ErrorInfo
            {
                Kind = kind,
                Message = message,
                Time = DateTime.Now,
                Recoverable = true
            };
            if (fdv1Fallback)
            {
                _rejectionWithFallback = errorInfo;
                return;
            }
            ReportFailedPoll(DataSourceState.Interrupted, errorInfo);
        }

        // Returns true if the action is the outcome of the response, after which no more events are read.
        private bool ProcessProtocolAction(IFDv2ProtocolAction action, bool fdv1Fallback)
        {
            switch (action)
            {
                case FDv2ActionChangeset changesetAction:
                    ProcessChangeSet(changesetAction.Changeset, fdv1Fallback);
                    return true;
                case FDv2ActionError errorAction:
                    // The service could not send the payload, and a polling response has nothing after it
                    // that could recover, so the data received so far is discarded.
                    _log.Error("FDv2 error event: {0} - {1}", errorAction.Id, errorAction.Reason);
                    ReportInvalidResponse(DataSourceStatus.ErrorKind.Unknown, errorAction.Reason, fdv1Fallback);
                    return true;
                case FDv2ActionGoodbye goodbyeAction:
                    _log.Info("FDv2 server disconnecting: {0}", goodbyeAction.Reason);
                    break;
                case FDv2ActionInternalError internalErrorAction:
                    _log.Error("FDv2 protocol error ({0}): {1}", internalErrorAction.ErrorType,
                        internalErrorAction.Message);
                    switch (internalErrorAction.ErrorType)
                    {
                        case FDv2ProtocolErrorType.UnknownEvent:
                            // An event type this SDK does not know is skipped, so that the service can add
                            // event types.
                            break;
                        case FDv2ProtocolErrorType.JsonError:
                        case FDv2ProtocolErrorType.MissingPayload:
                            ReportInvalidResponse(DataSourceStatus.ErrorKind.InvalidData,
                                internalErrorAction.Message, fdv1Fallback);
                            return true;
                        default:
                            ReportInvalidResponse(DataSourceStatus.ErrorKind.Unknown,
                                internalErrorAction.Message, fdv1Fallback);
                            return true;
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

        private void ProcessChangeSet(FDv2ChangeSet fdv2ChangeSet, bool fdv1Fallback)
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
            if (!transactionalDataSourceUpdates.Apply(dataStoreChangeSet))
            {
                // The data could not be applied, so the poll does not count toward the reset threshold.
                _consecutiveSuccesses = 0;
                return;
            }

            // Only mark as initialized after successfully applying a changeset
            if (!_initialized.GetAndSet(true))
            {
                _initTask.TrySetResult(true);
                _log.Info("First polling request successful");
            }

            // A poll that applied data is valid, as a not-modified poll is. The action appliers act on this
            // status; for example, it is what lets a polling fallback recover to the primary synchronizer. With
            // the FDv1 fallback directive the source shuts down instead, as the streaming source does.
            if (!fdv1Fallback)
            {
                ReportSuccessfulPoll();
            }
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
