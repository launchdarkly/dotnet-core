using System;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.EventSource;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Internal;
using LaunchDarkly.Sdk.Internal.Concurrent;
using LaunchDarkly.Sdk.Internal.Events;
using LaunchDarkly.Sdk.Internal.Http;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Internal.FDv2Payloads;
using LaunchDarkly.Sdk.Server.Subsystems;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    internal sealed class FDv2StreamingDataSource : IDataSource
    {
        internal delegate Selector SelectorSource();

        internal delegate IEventSource EventSourceCreator(Uri streamUri,
            HttpConfiguration httpConfig);

        // The read timeout for the stream is different from the read timeout that can be set in the SDK configuration.
        // It is a fixed value that is set to be slightly longer than the expected interval between heartbeats
        // from the LaunchDarkly streaming server. If this amount of time elapses with no new data, the connection
        // will be cycled.
        private static readonly TimeSpan LaunchDarklyStreamReadTimeout = TimeSpan.FromMinutes(5);

        private readonly IEventSource _es;
        private readonly TaskCompletionSource<bool> _initTask = new TaskCompletionSource<bool>();
        private DateTime _esStarted;
        private readonly Stopwatch _esTimer = new Stopwatch();
        private readonly AtomicBoolean _initialized = new AtomicBoolean(false);
        private readonly FDv2ProtocolHandler _protocolHandler = new FDv2ProtocolHandler();
        private readonly object _protocolLock = new object();

        private readonly IDiagnosticStore _diagnosticStore;
        private readonly IDataSourceUpdates _dataSourceUpdates;
        private readonly ITransactionalDataSourceUpdates _transactionalDataSourceUpdates;

        private readonly TimeSpan _initialReconnectDelay;
        private readonly Logger _log;
        private readonly bool _storeStatusMonitoringEnabled;

        private readonly SelectorSource _selectorSource;

        private volatile string _environmentId;

        // _fdv1FallbackRequested is set to true when the streaming response carries the
        // x-ld-fd-fallback: true header. Once any payload is successfully applied while this is set,
        // the SDK shuts the stream down and signals the FDv1 fallback action applier.
        private volatile bool _fdv1FallbackRequested;

        /// <summary>
        /// When the store enters a failed state, and we don't have "data source monitoring", we want to log
        /// a message that we are restarting the event source. We don't want to log this message on multiple
        /// sequential failures. This boolean is used to determine if the previous attempt to write also
        /// failed, and in which case we will not log.
        /// </summary>
        private readonly AtomicBoolean _lastStoreUpdateFailed = new AtomicBoolean(false);

        private bool _disposed = false;
        private readonly AtomicBoolean _shuttingDown = new AtomicBoolean(false);

        /// <summary>
        /// How long a stream must stay healthy, from its first valid result, before the source reports that its
        /// reset threshold is met.
        /// </summary>
        internal static readonly TimeSpan DefaultResetThreshold = TimeSpan.FromSeconds(60);

        private readonly TimeSpan _resetThreshold;

        // The pending report that the reset threshold is met, for the current stream. A failure cancels it
        // under the lock before reporting the failure, and the timer reports under the same lock, so a reset
        // can never be reported for a stream after its failure.
        private readonly object _resetTimerLock = new object();
        private CancellationTokenSource _resetTimer;

        /// <summary>
        /// Returns a string representation of this data source for informational purposes.
        /// </summary>
        public override string ToString() => "FDv2StreamingDataSource";

        internal FDv2StreamingDataSource(
            LdClientContext context,
            IDataSourceUpdates dataSourceUpdates,
            Uri baseUri,
            TimeSpan initialReconnectDelay,
            SelectorSource selectorSource,
            EventSourceCreator eventSourceCreator = null,
            TimeSpan? resetThreshold = null
        )
        {
            _resetThreshold = resetThreshold ?? DefaultResetThreshold;
            _log = context.Logger.SubLogger(LogNames.FDv2DataSourceSubLog);
            _log.Debug("Created LaunchDarkly streaming data source");

            if (dataSourceUpdates is ITransactionalDataSourceUpdates transactionalDataSourceUpdates)
            {
                _transactionalDataSourceUpdates = transactionalDataSourceUpdates;
            }
            else
            {
                throw new InvalidOperationException("dataSourceUpdates must be ITransactionalDataSourceUpdates");
            }

            _dataSourceUpdates = dataSourceUpdates;

            _initialReconnectDelay = initialReconnectDelay;
            _diagnosticStore = context.DiagnosticStore;
            _selectorSource = selectorSource;
            // The event source creator is primarily provided for testing.
            var esc = eventSourceCreator ?? CreateEventSource;

            _storeStatusMonitoringEnabled = _dataSourceUpdates.DataStoreStatusProvider.StatusMonitoringEnabled;

            // The query parameters will be handled by the event source request
            // modifier. The modifier is called during initial connection and reconnections.
            var streamUri = baseUri.AddPath(StandardEndpoints.FDv2StreamingRequestPath);
            _es = esc(streamUri, context.Http);
            _es.MessageReceived += OnMessage;
            _es.Error += OnError;
            _es.Opened += OnOpen;
            _es.Closed += OnClosed;
        }

        public void Dispose()
        {
            // dispose is currently overloaded with shutdown responsibility, we handle this first
            Shutdown(null);

            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing)
            {
                // dispose managed resources if any
            }

            _disposed = true;
        }

        private void Shutdown(DataSourceStatus.ErrorInfo? errorInfo)
        {
            // Prevent concurrent shutdown calls - only allow the first call to proceed
            // GetAndSet returns the OLD value, so if it was already true, we return early
            if (_shuttingDown.GetAndSet(true)) return;

            // A report after shutdown is dropped anyway, since the composite has cut off this source's sink by
            // then, or the failure that led here already cancelled the timer.
            CancelResetTimerWithoutLock();

            _es.Close();

            ReportStatus(DataSourceState.Off, errorInfo);
        }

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

        // Starts timing a healthy stream, unless that is already being timed.
        private void ArmResetTimer()
        {
            lock (_resetTimerLock)
            {
                if (_resetTimer != null || _shuttingDown.Get())
                {
                    return;
                }

                var canceller = new CancellationTokenSource();
                _resetTimer = canceller;
                _ = Task.Delay(_resetThreshold, canceller.Token).ContinueWith(delayTask =>
                {
                    if (delayTask.IsCanceled)
                    {
                        return;
                    }
                    lock (_resetTimerLock)
                    {
                        if (_resetTimer != canceller || _shuttingDown.Get())
                        {
                            return;
                        }
                        _resetTimer = null;
                        ReportStatus(DataSourceState.Valid, null, new StatusDetails { ResetThresholdMet = true });
                    }
                }, TaskScheduler.Default);
            }
        }

        // Stops timing the stream. A failure calls this before it reports anything.
        private void CancelResetTimer()
        {
            lock (_resetTimerLock)
            {
                _resetTimer?.Cancel();
                _resetTimer = null;
            }
        }

        // Stops timing the stream without taking the reset timer's lock, for a caller that the composite may
        // have reached while holding its own lock, as it does when it disposes of this source. The timer may
        // hold the reset timer's lock while its report waits for the composite.
        private void CancelResetTimerWithoutLock()
        {
            Interlocked.Exchange(ref _resetTimer, null)?.Cancel();
        }

        public Task<bool> Start()
        {
            _log.Info("Connecting to LaunchDarkly stream");
            Task.Run(() =>
            {
                _esStarted = DateTime.UtcNow;
                _esTimer.Restart();
                return _es.StartAsync();
            });

            return _initTask.Task;
        }

        public bool Initialized => _initialized.Get();

        private void HandleJsonError(string message)
        {
            _log.Error("LaunchDarkly service request failed or received invalid data: {0}", message);

            var errorInfo = new DataSourceStatus.ErrorInfo
            {
                Kind = DataSourceStatus.ErrorKind.InvalidData,
                Message = message,
                Time = DateTime.Now,
                Recoverable = true
            };
            CancelResetTimer();
            ReportStatus(DataSourceState.Interrupted, errorInfo);

            _es.Restart(false);
        }

        private void HandleStoreError(string message)
        {
            var errorInfo = new DataSourceStatus.ErrorInfo
            {
                Kind = DataSourceStatus.ErrorKind.StoreError,
                Message = message,
                Time = DateTime.Now,
                Recoverable = true
            };
            CancelResetTimer();
            ReportStatus(DataSourceState.Interrupted, errorInfo);
            if (_storeStatusMonitoringEnabled) return;

            // If the value before the set was false, then we log the warning.
            // We want to only log this once per outage.
            if (!_lastStoreUpdateFailed.GetAndSet(true))
            {
                _log.Warn("Restarting stream to ensure that we have the latest data");
            }

            _es.Restart(false);
        }

        private void OnMessage(object sender, MessageReceivedEventArgs e)
        {
            if (!FDv2ProtocolHandler.HandledEventTypes.Contains(e.Message.Name))
            {
                _log.Debug("Received unknown event type {0} from LaunchDarkly streaming service", e.Message.Name);
                // Ignore unknown message types from the protocol.
                return;
            }

            var parsed = FDv2Event.TryDeserializeFromJsonString(
                e.Message.Name,
                e.Message.Data,
                out var evt,
                out var error);

            if (!parsed)
            {
                HandleJsonError(error);
                return;
            }

            IFDv2ProtocolAction action;
            lock (_protocolLock)
            {
                action = _protocolHandler.HandleEvent(evt);
            }

            switch (action)
            {
                case FDv2ActionChangeset changeAction:
                {
                    var changeset = changeAction.Changeset;
                    var fdv1Fallback = _fdv1FallbackRequested;
                    // This source delivers LaunchDarkly data, which it declares may be persisted. A synchronizer
                    // declares that for every basis and delta it returns (DATASYSTEM 1.2.8).
                    var storeError = !_transactionalDataSourceUpdates.Apply(
                        FDv2ChangeSetTranslator.ToChangeSet(changeAction.Changeset, _log, true,
                            environmentId: _environmentId, fdv1Fallback: fdv1Fallback));

                    if (!storeError)
                    {
                        _lastStoreUpdateFailed.GetAndSet(false);
                        MaybeMarkInitialized();

                        // On a successful response carrying the FDv1 directive, the changeset
                        // above already rode the FDv1Fallback flag through to the appliers, which
                        // trigger the fallback transition. Tear down the stream here so we stop
                        // reconnecting.
                        if (fdv1Fallback)
                        {
                            _log.Info("LaunchDarkly streaming response indicates fallback to FDv1");
                            var fallbackError = new DataSourceStatus.ErrorInfo
                            {
                                Kind = DataSourceStatus.ErrorKind.Unknown,
                                Time = DateTime.Now,
                                FDv1Fallback = true
                            };
                            Shutdown(fallbackError);
                            return;
                        }

                        ReportStatus(DataSourceState.Valid, null);

                        // The stream is healthy from its first valid result. If it stays healthy for the reset
                        // threshold, the source reports that.
                        ArmResetTimer();
                    }
                    else
                    {
                        HandleStoreError($"failed to write changeset: {changeset.Type}");
                    }
                }

                    break;
                case FDv2ActionError errorAction:
                    _log.Error(errorAction.Reason);
                    break;
                case FDv2ActionGoodbye goodbyeAction:
                    _log.Info(goodbyeAction.Reason);
                    // TODO: Should we handle this proactively in any way?
                    break;
                case FDv2ActionNone _:
                    break;
                case FDv2ActionInternalError internalErrorEvent:
                    _log.Error(internalErrorEvent.Message);
                    switch (internalErrorEvent.ErrorType)
                    {
                        case FDv2ProtocolErrorType.JsonError:
                            HandleJsonError(internalErrorEvent.Message);
                            break;
                        case FDv2ProtocolErrorType.MissingPayload:
                        case FDv2ProtocolErrorType.ProtocolError:
                        case FDv2ProtocolErrorType.UnknownEvent:
                        // TODO: Should we consider restarting in these situations?
                        case FDv2ProtocolErrorType.ImplementationError:
                        default:
                            _log.Error(internalErrorEvent.Message);
                            break;
                    }

                    break;
                default:
                    // Represents an implementation error. Actions expanded without the handling
                    // being expanded.
                    _log.Error("Unhandled FDv2 Protocol Action.");
                    break;
            }

            return;

            void MaybeMarkInitialized()
            {
                if (_initialized.GetAndSet(true)) return;
                _initTask.TrySetResult(true);
                _log.Info("LaunchDarkly streaming is active");
            }
        }

        private void OnError(object sender, ExceptionEventArgs e)
        {
            var ex = e.Exception;
            DataSourceStatus.ErrorInfo errorInfo;
            var failureClass = FailureClass.Normal;

            if (ex is EventSourceServiceUnsuccessfulResponseException respEx)
            {
                var status = respEx.StatusCode;
                // Every failure is retried: a normal one by this source, and an unexpected one by the data
                // system after a delay. So the error is reported as recoverable either way.
                failureClass = HttpErrors.ClassifyAndLogHttpFailure(_log, status, "in streaming connection",
                    "will retry");
                errorInfo = DataSourceStatus.ErrorInfo.FromHttpError(status, true);

                // Check for LD fallback header
                if (respEx.Headers != null)
                {
                    errorInfo.FDv1Fallback = respEx.Headers
                        .Where(h => string.Equals(h.Key, "x-ld-fd-fallback", StringComparison.OrdinalIgnoreCase))
                        .SelectMany(h => h.Value)
                        .Any(v => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                }

                RecordStreamInit(true);
            }
            else
            {
                errorInfo = DataSourceStatus.ErrorInfo.FromException(ex, true); // default to recoverable
                _log.Warn("Encountered EventSource error: {0}", LogValues.ExceptionSummary(ex));
                _log.Debug(LogValues.ExceptionTrace(ex));
            }

            // The stream has failed, so it is no longer healthy.
            CancelResetTimer();

            if (failureClass == FailureClass.Normal)
            {
                ReportStatus(DataSourceState.Interrupted, errorInfo);
                return;
            }
            else
            {
                // An unexpected failure is not retried by this source. It stops, and the data system decides
                // when to try again. Make _initTask complete to tell the client to stop waiting for this source.
                // We use TrySetResult rather than SetResult here because it might have already been completed
                // (if, for instance, the stream started successfully, then restarted and got a 401).
                _initTask.TrySetResult(false);
                Shutdown(errorInfo);
            }
        }

        private void OnOpen(object sender, StateChangedEventArgs e)
        {
            lock (_protocolLock)
            {
                // Reset the protocol handler whenever the connection opens. We need to discard any partial state
                // that may have accumulated.
                _protocolHandler.Reset();
            }

            _environmentId = e.Headers?.FirstOrDefault((item) =>
                    item.Key.ToLower() == HeaderConstants.EnvironmentId).Value
                ?.FirstOrDefault();

            // Capture the FDv1 fallback header from the connection-open response. The SDK applies
            // any payload that arrives on this stream and then shuts the stream down so the action
            // applier can switch to the FDv1 fallback synchronizer.
            _fdv1FallbackRequested = FDv2PollingDataSource.HasFDv1FallbackHeader(e.Headers);

            _log.Debug("EventSource Opened");
            RecordStreamInit(false);
        }

        private void OnClosed(object sender, StateChangedEventArgs e)
        {
            // A stream that has ended is no longer healthy, whatever ended it. The server can close a stream
            // without an error, so the timer is stopped here and not only when a stream fails. The next
            // stream is then timed from its own first valid result. The event source also raises this event
            // inside Close, which Shutdown calls, so the reset timer's lock is not taken.
            CancelResetTimerWithoutLock();
        }

        private void RecordStreamInit(bool failed)
        {
            if (_diagnosticStore == null) return;

            var duration = _esTimer.Elapsed;
            var streamStarted = _esStarted;
            _esStarted = DateTime.UtcNow;
            _esTimer.Restart();
            _diagnosticStore.AddStreamInit(streamStarted, duration, failed);
        }

        private IEventSource CreateEventSource(Uri uri, HttpConfiguration httpConfig)
        {
            var configBuilder = EventSource.Configuration.Builder(uri)
                .HttpRequestModifier((req) =>
                {
                    var selector = _selectorSource();
                    if (selector.IsEmpty) return;
                    // Update the request to include the current selector.
                    var queryParams = QueryStringHelper.ParseQueryString(req.RequestUri.Query);
                    queryParams["basis"] = selector.State;
                    var uriBuilder = new UriBuilder(uri)
                    {
                        Query = QueryStringHelper.ToQueryString(queryParams)
                    };
                    req.RequestUri = uriBuilder.Uri;
                })
                .Method(HttpMethod.Get)
                .HttpMessageHandler(httpConfig.HttpProperties.NewHttpMessageHandler())
                .ResponseStartTimeout(httpConfig.ResponseStartTimeout)
                .InitialRetryDelay(_initialReconnectDelay)
                .ReadTimeout(LaunchDarklyStreamReadTimeout)
                .RequestHeaders(httpConfig.DefaultHeaders.ToDictionary(kv => kv.Key, kv => kv.Value))
                .PreferDataAsUtf8Bytes(true) // See StreamProcessorEvents
                .Logger(_log);
            return new EventSource.EventSource(configBuilder.Build());
        }
    }
}
