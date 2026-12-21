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
        /// Returns a string representation of this data source for informational purposes.
        /// </summary>
        public override string ToString() => "FDv2PollingDataSource";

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
                    _dataSourceUpdates.UpdateStatus(DataSourceState.Valid, null);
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
                if (!completed)
                {
                    var message = response.Value.Events.Any()
                        ? "FDv2 polling response ended before a payload was transferred"
                        : "FDv2 polling response contains no events";
                    _log.Error("LaunchDarkly polling request received invalid data: {0}", message);
                    RejectResponse(DataSourceStatus.ErrorKind.InvalidData, message, fdv1Fallback);
                }

                // A response carrying the directive ends the polling loop, so we stop hitting the server, and
                // the directive is reported whether or not the response could be used. On a successful response
                // the changeset above already rode the FDv1Fallback flag through to the appliers.
                if (fdv1Fallback)
                {
                    FallBackToFDv1();
                }
            }
            catch (FDv2MalformedPollingResponseException ex) when (HasFDv1FallbackHeader(ex.Headers))
            {
                // The body cannot be used, but the directive in the headers still applies.
                _log.Error("Polling request received malformed data: {0}", LogValues.ExceptionSummary(ex));
                FallBackToFDv1();
            }
            catch (UnsuccessfulResponseException ex)
            {
                var recoverable = HttpErrors.IsRecoverable(ex.StatusCode);
                var errorInfo = DataSourceStatus.ErrorInfo.FromHttpError(ex.StatusCode, recoverable);

                // Check for LD fallback header
                if (ex.Headers != null)
                {
                    errorInfo.FDv1Fallback = ex.Headers
                        .Where(h => string.Equals(h.Key, "x-ld-fd-fallback", StringComparison.OrdinalIgnoreCase))
                        .SelectMany(h => h.Value)
                        .Any(v => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                }

                if (errorInfo.Recoverable)
                {
                    _log.Warn(HttpErrors.ErrorMessage(ex.StatusCode, "polling request", "will retry"));
                    _dataSourceUpdates.UpdateStatus(DataSourceState.Interrupted, errorInfo);
                }
                else
                {
                    _log.Error(HttpErrors.ErrorMessage(ex.StatusCode, "polling request", ""));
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
                _dataSourceUpdates.UpdateStatus(DataSourceState.Interrupted, errorInfo);
            }
            catch (Exception ex)
            {
                var realEx = (ex is AggregateException ae) ? ae.Flatten() : ex;
                _log.Warn("Polling for feature flag updates failed: {0}", LogValues.ExceptionSummary(ex));
                _log.Debug(LogValues.ExceptionTrace(ex));
                var errorInfo = DataSourceStatus.ErrorInfo.FromException(realEx, true); // default to recoverable
                _dataSourceUpdates.UpdateStatus(DataSourceState.Interrupted, errorInfo);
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

        // A response that cannot be used is reported as interrupted, and its entity tag is forgotten so that the
        // next poll receives it again and does not take a "not modified" for a payload that was never applied.
        // When the response carries the FDv1 fallback directive, the directive is its outcome and is reported
        // when the source shuts down. An interrupted status reported first could make the data system move on
        // before it sees the directive.
        private void RejectResponse(DataSourceStatus.ErrorKind kind, string message, bool fdv1Fallback)
        {
            _requestor.DiscardLastResponse();
            if (fdv1Fallback)
            {
                return;
            }

            var errorInfo = new DataSourceStatus.ErrorInfo
            {
                Kind = kind,
                Message = message,
                Time = DateTime.Now,
                Recoverable = true
            };
            _dataSourceUpdates.UpdateStatus(DataSourceState.Interrupted, errorInfo);
        }

        private void FallBackToFDv1()
        {
            _log.Info("LaunchDarkly polling response indicates fallback to FDv1");
            var fallbackError = new DataSourceStatus.ErrorInfo
            {
                Kind = DataSourceStatus.ErrorKind.Unknown,
                Time = DateTime.Now,
                FDv1Fallback = true
            };
            Shutdown(fallbackError);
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
                    // The data received so far is discarded. A streaming connection can receive the payload
                    // again after an error, and a polling response could in principle do the same, but the
                    // response is treated as failed instead, and the next poll requests the payload again.
                    _log.Info(
                        "An issue was encountered receiving updates for payload '{0}' with reason: '{1}'. Automatic retry will occur.",
                        errorAction.Id, errorAction.Reason);
                    RejectResponse(DataSourceStatus.ErrorKind.Unknown, errorAction.Reason, fdv1Fallback);
                    return true;
                case FDv2ActionGoodbye goodbyeAction:
                    _log.Info("FDv2 server disconnecting: {0}", goodbyeAction.Reason);
                    break;
                case FDv2ActionInternalError internalErrorAction:
                    switch (internalErrorAction.ErrorType)
                    {
                        case FDv2ProtocolErrorType.UnknownEvent:
                            // An event type this SDK does not know is skipped, so that the service can add
                            // event types.
                            _log.Debug("Skipping an FDv2 event: {0}", internalErrorAction.Message);
                            break;
                        case FDv2ProtocolErrorType.JsonError:
                        case FDv2ProtocolErrorType.MissingPayload:
                            _log.Error("LaunchDarkly polling request received invalid data: {0}",
                                internalErrorAction.Message);
                            RejectResponse(DataSourceStatus.ErrorKind.InvalidData, internalErrorAction.Message,
                                fdv1Fallback);
                            return true;
                        default:
                            _log.Error("FDv2 protocol error ({0}): {1}", internalErrorAction.ErrorType,
                                internalErrorAction.Message);
                            RejectResponse(DataSourceStatus.ErrorKind.Unknown, internalErrorAction.Message,
                                fdv1Fallback);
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
            DataStoreTypes.ChangeSet<DataStoreTypes.ItemDescriptor> dataStoreChangeSet;
            try
            {
                dataStoreChangeSet = FDv2ChangeSetTranslator.ToChangeSet(fdv2ChangeSet, _log, true,
                    environmentId: _environmentId, fdv1Fallback: fdv1Fallback);
            }
            catch (Exception e)
            {
                // An object in the payload could not be read, so none of the payload is applied.
                _log.Error("LaunchDarkly polling request received invalid data: {0}", LogValues.ExceptionSummary(e));
                RejectResponse(DataSourceStatus.ErrorKind.InvalidData, e.Message, fdv1Fallback);
                return;
            }

            // If the update fails, then we wait until the next poll and try again. The entity tag of the
            // response is forgotten, so that the next poll receives the payload again. This is different from
            // a streaming data source, which will need to re-start to get an initial payload.
            if (!transactionalDataSourceUpdates.Apply(dataStoreChangeSet))
            {
                _requestor.DiscardLastResponse();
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
                _dataSourceUpdates.UpdateStatus(DataSourceState.Valid, null);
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

            // A source that shuts down before it has initialized will not initialize, so the task returned by
            // Start is completed and nothing waits on it for good. This does nothing if it already completed.
            _initTask.TrySetResult(false);

            _canceler?.Cancel();
            _dataSourceUpdates.UpdateStatus(DataSourceState.Off, errorInfo);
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
