using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Internal.Http;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Internal.DataSources;
using LaunchDarkly.Sdk.Server.Internal.DataSystem;
using LaunchDarkly.Sdk.Server.Internal.FDv2Payloads;
using LaunchDarkly.Sdk.Server.Subsystems;
using LaunchDarkly.TestHelpers;
using Moq;
using Xunit;
using Xunit.Abstractions;
using static LaunchDarkly.Sdk.Server.Subsystems.DataStoreTypes;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    public class FDv2PollingDataSourceTest : BaseTest
    {
        private static readonly TimeSpan BriefPollInterval = TimeSpan.FromMilliseconds(50);

        private readonly CapturingDataSourceUpdatesWithHeaders
            _updateSink = new CapturingDataSourceUpdatesWithHeaders();

        private readonly Mock<IFDv2PollingRequestor> _mockRequestor = new Mock<IFDv2PollingRequestor>();

        public FDv2PollingDataSourceTest(ITestOutputHelper testOutput) : base(testOutput)
        {
        }

        private FDv2PollingDataSource MakeDataSource(
            TimeSpan? pollInterval = null,
            FDv2PollingDataSource.SelectorSource selectorSource = null)
        {
            var defaultedSelectorSource = selectorSource ?? (() => Selector.Empty);

            return new FDv2PollingDataSource(
                BasicContext,
                _updateSink,
                _mockRequestor.Object,
                pollInterval ?? BriefPollInterval,
                defaultedSelectorSource
            );
        }

        private static FDv2PollingResponse CreatePollingResponse(
            params FDv2Event[] events)
        {
            return CreatePollingResponseWithHeaders(events, new List<KeyValuePair<string, IEnumerable<string>>>());
        }

        private static FDv2PollingResponse CreatePollingResponseWithHeaders(
            FDv2Event[] events,
            List<KeyValuePair<string, IEnumerable<string>>> headers)
        {
            return new FDv2PollingResponse(events, headers);
        }

        private static FDv2Event CreateServerIntentEvent(string intentCode, string payloadId, int target)
        {
            var json = $@"{{
                ""payloads"": [
                    {{
                        ""id"": ""{payloadId}"",
                        ""target"": {target},
                        ""intentCode"": ""{intentCode}"",
                        ""reason"": ""test reason""
                    }}
                ]
            }}";
            return new FDv2Event(FDv2EventTypes.ServerIntent, JsonDocument.Parse(json).RootElement);
        }

        private static FDv2Event CreatePutObjectEvent(string kind, string key, int version, string objectJson)
        {
            var json = $@"{{
                ""version"": {version},
                ""kind"": ""{kind}"",
                ""key"": ""{key}"",
                ""object"": {objectJson}
            }}";
            return new FDv2Event(FDv2EventTypes.PutObject, JsonDocument.Parse(json).RootElement);
        }

        private static FDv2Event CreateDeleteObjectEvent(string kind, string key, int version)
        {
            var json = $@"{{
                ""version"": {version},
                ""kind"": ""{kind}"",
                ""key"": ""{key}""
            }}";
            return new FDv2Event(FDv2EventTypes.DeleteObject, JsonDocument.Parse(json).RootElement);
        }

        private static FDv2Event CreatePayloadTransferredEvent(string state, int version)
        {
            var json = $@"{{
                ""state"": ""{state}"",
                ""version"": {version}
            }}";
            return new FDv2Event(FDv2EventTypes.PayloadTransferred, JsonDocument.Parse(json).RootElement);
        }

        private static FDv2Event CreateErrorEvent(string payloadId, string reason)
        {
            var json = $@"{{
                ""id"": ""{payloadId}"",
                ""reason"": ""{reason}""
            }}";
            return new FDv2Event(FDv2EventTypes.Error, JsonDocument.Parse(json).RootElement);
        }

        private static FDv2Event CreateGoodbyeEvent(string reason)
        {
            var json = $@"{{
                ""reason"": ""{reason}""
            }}";
            return new FDv2Event(FDv2EventTypes.Goodbye, JsonDocument.Parse(json).RootElement);
        }

        [Fact]
        public void DataSourceNotInitializedBeforeReceivingData()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse());

            using (var dataSource = MakeDataSource())
            {
                dataSource.Start();
                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public async Task ServerIntentNoneMarksDataSourceInitialized()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse(
                    CreateServerIntentEvent("none", "test-payload", 1)
                ));

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                var result = await startTask;
                Assert.True(result);
                Assert.True(dataSource.Initialized);

                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.None, changeSet.Type);
            }
        }

        [Fact]
        public async Task FullTransferWithMultipleFlagsAndSegmentsInitializesDataSource()
        {
            const string flag1Json = @"{
                ""key"": ""should-crash"",
                ""on"": true,
                ""version"": 81,
                ""variations"": [""a"", ""b""],
                ""fallthrough"": {""variation"": 0},
                ""offVariation"": 1,
                ""salt"": ""salt1"",
                ""trackEvents"": false,
                ""trackEventsFallthrough"": false,
                ""deleted"": false,
                ""clientSide"": false
            }";
            const string flag2Json = @"{
                ""key"": ""verbose-response"",
                ""on"": true,
                ""version"": 334,
                ""variations"": [""x"", ""y""],
                ""fallthrough"": {""variation"": 0},
                ""offVariation"": 1,
                ""salt"": ""salt2"",
                ""trackEvents"": false,
                ""trackEventsFallthrough"": false,
                ""deleted"": false,
                ""clientSide"": false
            }";
            const string segmentJson = @"{
                ""key"": ""always-gift-card"",
                ""version"": 334,
                ""included"": [],
                ""excluded"": [],
                ""rules"": [],
                ""salt"": ""seg-salt"",
                ""deleted"": false
            }";

            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse(
                    CreateServerIntentEvent("xfer-full", "p1", 355),
                    CreatePutObjectEvent("flag", "should-crash", 81, flag1Json),
                    CreatePutObjectEvent("flag", "verbose-response", 334, flag2Json),
                    CreatePutObjectEvent("segment", "always-gift-card", 334, segmentJson),
                    CreatePayloadTransferredEvent("(p:p1:355)", 355)
                ));

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                var result = await startTask;
                Assert.True(result);
                Assert.True(dataSource.Initialized);

                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet.Type);
                Assert.True(changeSet.ShouldPersist);

                var allData = changeSet.Data.SelectMany(kv => kv.Value.Items).ToList();
                Assert.Equal(3, allData.Count);

                var flags = changeSet.Data.First(kv => kv.Key.Name == "features").Value.Items.ToList();
                Assert.Equal(2, flags.Count);
                Assert.Contains(flags, f => f.Key == "should-crash");
                Assert.Contains(flags, f => f.Key == "verbose-response");

                var segments = changeSet.Data.First(kv => kv.Key.Name == "segments").Value.Items.ToList();
                Assert.Single(segments);
                Assert.Contains(segments, s => s.Key == "always-gift-card");
            }
        }

        [Fact]
        public async Task PartialTransferWithFlagUpdateAppliesChanges()
        {
            const string flagJson = @"{
                ""key"": ""test-flag"",
                ""on"": false,
                ""version"": 100,
                ""variations"": [""off"", ""on""],
                ""fallthrough"": {""variation"": 0},
                ""offVariation"": 0,
                ""salt"": ""salt"",
                ""trackEvents"": false,
                ""trackEventsFallthrough"": false,
                ""deleted"": false,
                ""clientSide"": false
            }";

            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse(
                    CreateServerIntentEvent("xfer-changes", "p2", 200),
                    CreatePutObjectEvent("flag", "test-flag", 100, flagJson),
                    CreatePayloadTransferredEvent("(p:p2:200)", 200)
                ));

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                var result = await startTask;
                Assert.True(result);
                Assert.True(dataSource.Initialized);

                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Partial, changeSet.Type);

                var flags = changeSet.Data.First(kv => kv.Key.Name == "features").Value.Items.ToList();
                Assert.Single(flags);
                Assert.Equal("test-flag", flags[0].Key);
                Assert.Equal(100, flags[0].Value.Version);
            }
        }

        [Fact]
        public async Task DeleteObjectAppliesCorrectly()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse(
                    CreateServerIntentEvent("xfer-changes", "p3", 300),
                    CreateDeleteObjectEvent("flag", "old-flag", 99),
                    CreatePayloadTransferredEvent("(p:p3:300)", 300)
                ));

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                var result = await startTask;
                Assert.True(result);
                Assert.True(dataSource.Initialized);

                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Partial, changeSet.Type);

                var flags = changeSet.Data.First(kv => kv.Key.Name == "features").Value.Items.ToList();
                Assert.Single(flags);
                Assert.Equal("old-flag", flags[0].Key);
                Assert.Null(flags[0].Value.Item); // Deleted items have null Item
                Assert.Equal(99, flags[0].Value.Version);
            }
        }

        [Fact]
        public async Task EnvironmentIdExtractedFromHeaders()
        {
            const string flagJson = @"{
                ""key"": ""test-flag"",
                ""on"": true,
                ""version"": 1,
                ""variations"": [""a""],
                ""fallthrough"": {""variation"": 0},
                ""salt"": ""salt"",
                ""trackEvents"": false,
                ""trackEventsFallthrough"": false,
                ""deleted"": false,
                ""clientSide"": false
            }";

            var headers = new List<KeyValuePair<string, IEnumerable<string>>>
            {
                new KeyValuePair<string, IEnumerable<string>>("x-ld-envid", new[] { "test-env-123" })
            };

            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponseWithHeaders(
                    new[]
                    {
                        CreateServerIntentEvent("xfer-full", "p1", 1),
                        CreatePutObjectEvent("flag", "test-flag", 1, flagJson),
                        CreatePayloadTransferredEvent("(p:p1:1)", 1)
                    },
                    headers
                ));

            using (var dataSource = MakeDataSource())
            {
                await dataSource.Start();

                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal("test-env-123", changeSet.EnvironmentId);
            }
        }

        [Fact]
        public void HttpErrorRecoverableUpdatesStatusToInterrupted()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ThrowsAsync(new UnsuccessfulResponseException(503));

            using (var dataSource = MakeDataSource())
            {
                _ = dataSource.Start();

                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Interrupted, status.State);
                Assert.NotNull(status.LastError);
                Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                Assert.Equal(503, status.LastError.Value.StatusCode);
                Assert.True(status.LastError.Value.Recoverable, "Recoverable should be true for recoverable errors");

                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public async Task HttpErrorUnrecoverableUpdatesStatusToOffAndShutsDownDataSource()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ThrowsAsync(new UnsuccessfulResponseException(401));

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                var result = await startTask;
                // The task completes with a false result.
                Assert.False(result);

                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Off, status.State);
                Assert.NotNull(status.LastError);
                Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                Assert.False(status.LastError.Value.Recoverable, "Recoverable should be false for unrecoverable errors");

                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public void SelectorPassedToRequestor()
        {
            var expectedSelector = Selector.Make(42, "test-state");
            var capturedSelectors = new EventSink<Selector>();

            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .Callback<Selector>(s => capturedSelectors.Enqueue(s))
                .ReturnsAsync(CreatePollingResponse());

            using (var dataSource = MakeDataSource(selectorSource: () => expectedSelector))
            {
                dataSource.Start();

                var actualSelector = capturedSelectors.ExpectValue();
                Assert.Equal(expectedSelector.Version, actualSelector.Version);
                Assert.Equal(expectedSelector.State, actualSelector.State);
            }
        }

        [Fact]
        public void ErrorEventIsLoggedAndEndsTheResponse()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse(
                    CreateErrorEvent("payload-123", "test error reason")
                ));

            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                _ = dataSource.Start();

                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Interrupted, status.State);
                Assert.Equal(DataSourceStatus.ErrorKind.Unknown, status.LastError.Value.Kind);
                Assert.Equal("test error reason", status.LastError.Value.Message);
                Assert.False(dataSource.Initialized);

                // The error is logged once, at info level, with the wording the payload specification gives.
                AssertLogMessage(true, LogLevel.Info,
                    "An issue was encountered receiving updates for payload 'payload-123' with reason:"
                    + " 'test error reason'. Automatic retry will occur.");
                Assert.Empty(LogCapture.GetMessages().Where(m => m.Level == LogLevel.Error));
            }
        }

        [Fact]
        public void ResponseWithOnlyAGoodbyeIsRejected()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse(
                    CreateGoodbyeEvent("server shutting down")
                ));

            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                _ = dataSource.Start();

                // The goodbye is logged and skipped, and the response then ends with no payload.
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Interrupted, status.State);
                Assert.Equal(DataSourceStatus.ErrorKind.InvalidData, status.LastError.Value.Kind);
                AssertLogMessage(true, LogLevel.Info, "FDv2 server disconnecting: server shutting down");
                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public async Task PollingContinuesAfterInitialization()
        {
            const string flag1Json = @"{
                ""key"": ""flag1"",
                ""on"": true,
                ""version"": 1,
                ""variations"": [""a""],
                ""fallthrough"": {""variation"": 0},
                ""salt"": ""salt1"",
                ""trackEvents"": false,
                ""trackEventsFallthrough"": false,
                ""deleted"": false,
                ""clientSide"": false
            }";
            const string flag2Json = @"{
                ""key"": ""flag2"",
                ""on"": false,
                ""version"": 2,
                ""variations"": [""b""],
                ""fallthrough"": {""variation"": 0},
                ""salt"": ""salt2"",
                ""trackEvents"": false,
                ""trackEventsFallthrough"": false,
                ""deleted"": false,
                ""clientSide"": false
            }";

            var callCount = 0;
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        // First poll: full transfer
                        return CreatePollingResponse(
                            CreateServerIntentEvent("xfer-full", "p1", 1),
                            CreatePutObjectEvent("flag", "flag1", 1, flag1Json),
                            CreatePayloadTransferredEvent("(p:p1:1)", 1)
                        );
                    }
                    else
                    {
                        // Subsequent polls: partial transfer
                        return CreatePollingResponse(
                            CreateServerIntentEvent("xfer-changes", "p2", 2),
                            CreatePutObjectEvent("flag", "flag2", 2, flag2Json),
                            CreatePayloadTransferredEvent("(p:p2:2)", 2)
                        );
                    }
                });

            using (var dataSource = MakeDataSource())
            {
                await dataSource.Start();
                Assert.True(dataSource.Initialized);

                // ExpectValue blocks until the second Apply arrives
                var changeSet1 = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet1.Type);

                var changeSet2 = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Partial, changeSet2.Type);
            }
        }

        [Fact]
        public async Task NotModifiedResponseSkipsProcessing()
        {
            var callCount = 0;
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        // First poll: return data
                        const string flagJson = @"{
                            ""key"": ""test-flag"",
                            ""on"": true,
                            ""version"": 1,
                            ""variations"": [""a""],
                            ""fallthrough"": {""variation"": 0},
                            ""salt"": ""salt"",
                            ""trackEvents"": false,
                            ""trackEventsFallthrough"": false,
                            ""deleted"": false,
                            ""clientSide"": false
                        }";

                        return CreatePollingResponse(
                            CreateServerIntentEvent("xfer-full", "p1", 1),
                            CreatePutObjectEvent("flag", "test-flag", 1, flagJson),
                            CreatePayloadTransferredEvent("(p:p1:1)", 1)
                        );
                    }
                    else
                    {
                        // Second poll: return null (304 Not Modified)
                        return null;
                    }
                });

            using (var dataSource = MakeDataSource())
            {
                await dataSource.Start();
                Assert.True(dataSource.Initialized);

                // First poll should apply data
                var changeSet1 = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet1.Type);

                // Second poll should return 304, so no second Apply
                _updateSink.Applies.ExpectNoValue(TimeSpan.FromMilliseconds(150));
            }
        }

        [Fact]
        public async Task NotModifiedBeforeInitializationStillWaitsForData()
        {
            var callCount = 0;
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() =>
                {
                    callCount++;
                    if (callCount <= 2)
                    {
                        // First two polls: return null (304 Not Modified)
                        return null;
                    }
                    else
                    {
                        // Third poll: return actual data
                        const string flagJson = @"{
                            ""key"": ""test-flag"",
                            ""on"": true,
                            ""version"": 1,
                            ""variations"": [""a""],
                            ""fallthrough"": {""variation"": 0},
                            ""salt"": ""salt"",
                            ""trackEvents"": false,
                            ""trackEventsFallthrough"": false,
                            ""deleted"": false,
                            ""clientSide"": false
                        }";

                        return CreatePollingResponse(
                            CreateServerIntentEvent("xfer-full", "p1", 1),
                            CreatePutObjectEvent("flag", "test-flag", 1, flagJson),
                            CreatePayloadTransferredEvent("(p:p1:1)", 1)
                        );
                    }
                });

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                // Should not be initialized yet (received 304s)
                Assert.False(dataSource.Initialized);

                // Wait for actual data on third poll
                var result = await startTask;
                Assert.True(result);
                Assert.True(dataSource.Initialized);

                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet.Type);
            }
        }

        [Fact]
        public async Task PollThatAppliesDataReportsValid()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() => CreatePollingResponse(
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1)));

            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                await dataSource.Start();

                _updateSink.Applies.ExpectValue();
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Valid, status.State);
                Assert.Null(status.LastError);
            }
        }

        [Fact]
        public async Task NotModifiedResponseUpdatesStatusToValid()
        {
            var callCount = 0;
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        // First poll: return data to initialize
                        const string flagJson = @"{
                            ""key"": ""test-flag"",
                            ""on"": true,
                            ""version"": 1,
                            ""variations"": [""a""],
                            ""fallthrough"": {""variation"": 0},
                            ""salt"": ""salt"",
                            ""trackEvents"": false,
                            ""trackEventsFallthrough"": false,
                            ""deleted"": false,
                            ""clientSide"": false
                        }";

                        return CreatePollingResponse(
                            CreateServerIntentEvent("xfer-full", "p1", 1),
                            CreatePutObjectEvent("flag", "test-flag", 1, flagJson),
                            CreatePayloadTransferredEvent("(p:p1:1)", 1)
                        );
                    }
                    else
                    {
                        // Second poll: return null (304 Not Modified)
                        return null;
                    }
                });

            using (var dataSource = MakeDataSource())
            {
                await dataSource.Start();
                Assert.True(dataSource.Initialized);

                // First poll should apply data and update status
                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet.Type);

                // Wait for second poll to happen (304 response)
                // This should update status to Valid
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Valid, status.State);
                Assert.Null(status.LastError);
            }
        }

        [Fact]
        public async Task NotModifiedResponseRecoverStatusFromInterruptedToValid()
        {
            var callCount = 0;
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        // First poll: return data to initialize
                        const string flagJson = @"{
                            ""key"": ""test-flag"",
                            ""on"": true,
                            ""version"": 1,
                            ""variations"": [""a""],
                            ""fallthrough"": {""variation"": 0},
                            ""salt"": ""salt"",
                            ""trackEvents"": false,
                            ""trackEventsFallthrough"": false,
                            ""deleted"": false,
                            ""clientSide"": false
                        }";

                        return CreatePollingResponse(
                            CreateServerIntentEvent("xfer-full", "p1", 1),
                            CreatePutObjectEvent("flag", "test-flag", 1, flagJson),
                            CreatePayloadTransferredEvent("(p:p1:1)", 1)
                        );
                    }
                    else if (callCount == 2)
                    {
                        // Second poll: throw recoverable error
                        throw new UnsuccessfulResponseException(503);
                    }
                    else
                    {
                        // Third poll: return null (304 Not Modified) - should recover to Valid
                        return null;
                    }
                });

            using (var dataSource = MakeDataSource())
            {
                await dataSource.Start();
                Assert.True(dataSource.Initialized);

                // First poll should apply data and report valid
                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet.Type);
                Assert.Equal(DataSourceState.Valid, _updateSink.StatusUpdates.ExpectValue().State);

                // Second poll should set status to Interrupted
                var interruptedStatus = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Interrupted, interruptedStatus.State);
                Assert.NotNull(interruptedStatus.LastError);
                Assert.Equal(503, interruptedStatus.LastError.Value.StatusCode);

                // Third poll returns 304, should recover status to Valid
                var validStatus = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Valid, validStatus.State);
                Assert.Null(validStatus.LastError);
            }
        }

        [Fact]
        public async Task JsonErrorInEventUpdatesStatusToInterrupted()
        {
            // Create an event with malformed JSON data that will trigger a JsonError
            var badDataEvent = new FDv2Event(FDv2EventTypes.ServerIntent,
                JsonDocument.Parse(@"{""invalid"":""data""}").RootElement);

            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse(badDataEvent));

            using (var dataSource = MakeDataSource())
            {
                _ = dataSource.Start();

                // Wait for poll to happen and process the malformed event
                await Task.Delay(TimeSpan.FromMilliseconds(100));

                // Should update status to Interrupted with InvalidData error kind
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Interrupted, status.State);
                Assert.NotNull(status.LastError);
                Assert.Equal(DataSourceStatus.ErrorKind.InvalidData, status.LastError.Value.Kind);
                Assert.True(status.LastError.Value.Recoverable, "Recoverable should be true for invalid data errors");
                Assert.Contains("Failed to deserialize", status.LastError.Value.Message);

                // Data source should not be initialized due to the error
                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public async Task JsonErrorInEventHasInvalidDataErrorKind()
        {
            var callCount = 0;
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        // First poll: return valid data to initialize
                        const string flagJson = @"{
                            ""key"": ""test-flag"",
                            ""on"": true,
                            ""version"": 1,
                            ""variations"": [""a""],
                            ""fallthrough"": {""variation"": 0},
                            ""salt"": ""salt"",
                            ""trackEvents"": false,
                            ""trackEventsFallthrough"": false,
                            ""deleted"": false,
                            ""clientSide"": false
                        }";

                        return CreatePollingResponse(
                            CreateServerIntentEvent("xfer-full", "p1", 1),
                            CreatePutObjectEvent("flag", "test-flag", 1, flagJson),
                            CreatePayloadTransferredEvent("(p:p1:1)", 1)
                        );
                    }
                    else
                    {
                        // Second poll: return response with malformed event
                        var badEvent = new FDv2Event(FDv2EventTypes.PutObject,
                            JsonDocument.Parse(@"{""missing"":""required fields""}").RootElement);
                        return CreatePollingResponse(badEvent);
                    }
                });

            using (var dataSource = MakeDataSource())
            {
                await dataSource.Start();
                Assert.True(dataSource.Initialized);

                // First poll should initialize successfully
                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet.Type);
                Assert.Equal(DataSourceState.Valid, _updateSink.StatusUpdates.ExpectValue().State);

                // Second poll should set status to Interrupted with InvalidData error
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Interrupted, status.State);
                Assert.NotNull(status.LastError);
                Assert.Equal(DataSourceStatus.ErrorKind.InvalidData, status.LastError.Value.Kind);
                Assert.True(status.LastError.Value.Recoverable, "Recoverable should be true for invalid data errors");
                Assert.Contains("Failed to deserialize", status.LastError.Value.Message);

                // Data source should remain initialized
                Assert.True(dataSource.Initialized);
            }
        }

        private const string SimpleFlagJson = @"{
            ""key"": ""test-flag"",
            ""on"": true,
            ""version"": 1,
            ""variations"": [""a""],
            ""fallthrough"": {""variation"": 0},
            ""salt"": ""salt""
        }";

        private static FDv2Event CreateMalformedPutObjectEvent() =>
            new FDv2Event(FDv2EventTypes.PutObject,
                JsonDocument.Parse(@"{""missing"":""required fields""}").RootElement);

        // Starts a source that polls once, with the given response, and returns the task from Start.
        private Task<bool> StartWithSingleResponse(FDv2PollingDataSource dataSource, params FDv2Event[] events)
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() => CreatePollingResponse(events));
            return dataSource.Start();
        }

        // Expects the single outcome of a failed response: one interrupted status, no data, and the entity tag of
        // the response forgotten, so that the next poll is not answered "not modified".
        private void ExpectResponseRejected(DataSourceStatus.ErrorKind expectedKind)
        {
            var status = _updateSink.StatusUpdates.ExpectValue();
            Assert.Equal(DataSourceState.Interrupted, status.State);
            Assert.NotNull(status.LastError);
            Assert.Equal(expectedKind, status.LastError.Value.Kind);
            Assert.True(status.LastError.Value.Recoverable);
            _updateSink.Applies.ExpectNoValue();
            _updateSink.StatusUpdates.ExpectNoValue();
            _mockRequestor.Verify(r => r.DiscardLastResponse(), Times.Once());
        }

        private static readonly List<KeyValuePair<string, IEnumerable<string>>> FallbackHeaders =
            new List<KeyValuePair<string, IEnumerable<string>>>
            {
                new KeyValuePair<string, IEnumerable<string>>("x-ld-fd-fallback", new[] { "true" })
            };

        private static FDv2Event CreateServerIntentWithNoPayloadsEvent() =>
            new FDv2Event(FDv2EventTypes.ServerIntent, JsonDocument.Parse(@"{""payloads"":[]}").RootElement);

        // A flag that the event parser accepts but that cannot be read as a flag.
        private const string UnreadableFlagJson = @"{""key"":""test-flag"",""version"":""not a number""}";

        // Bodies that the source rejects, by name, for the theories below.
        private static FDv2Event[] RejectedBody(string name)
        {
            switch (name)
            {
                case "error event":
                    return new[]
                    {
                        CreateServerIntentEvent("xfer-full", "p1", 1),
                        CreateErrorEvent("p1", "test error reason")
                    };
                case "payload transferred without intent":
                    return new[] { CreatePayloadTransferredEvent("(p:p1:1)", 1) };
                case "intent with no payloads":
                    return new[] { CreateServerIntentWithNoPayloadsEvent() };
                case "malformed put":
                    return new[] { CreateServerIntentEvent("xfer-full", "p1", 1), CreateMalformedPutObjectEvent() };
                case "unreadable flag":
                    return new[]
                    {
                        CreateServerIntentEvent("xfer-full", "p1", 1),
                        CreatePutObjectEvent("flag", "test-flag", 1, UnreadableFlagJson),
                        CreatePayloadTransferredEvent("(p:p1:1)", 1)
                    };
                case "no payload transferred":
                    return new[] { CreateServerIntentEvent("xfer-full", "p1", 1) };
                default:
                    throw new ArgumentException(name);
            }
        }

        [Theory]
        [InlineData("error event")]
        [InlineData("payload transferred without intent")]
        [InlineData("intent with no payloads")]
        [InlineData("malformed put")]
        [InlineData("unreadable flag")]
        [InlineData("no payload transferred")]
        public void RejectedResponseWithTheFallbackHeaderReportsOnlyTheDirective(string body)
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() => CreatePollingResponseWithHeaders(RejectedBody(body), FallbackHeaders));

            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                var startTask = dataSource.Start();

                // An interrupted status without the directive would let a data system move on before it sees the
                // directive, so the directive is the only status.
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Off, status.State);
                Assert.True(status.LastError?.FDv1Fallback);
                _updateSink.StatusUpdates.ExpectNoValue();
                _updateSink.Applies.ExpectNoValue();
                Assert.True(startTask.IsCompleted);
                Assert.False(startTask.Result);
            }
        }

        [Theory]
        [InlineData("intent with no payloads", DataSourceStatus.ErrorKind.InvalidData)]
        [InlineData("unreadable flag", DataSourceStatus.ErrorKind.InvalidData)]
        public void RejectedResponseWithoutTheFallbackHeaderIsReportedAsInterrupted(string body,
            DataSourceStatus.ErrorKind expectedKind)
        {
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                StartWithSingleResponse(dataSource, RejectedBody(body));

                ExpectResponseRejected(expectedKind);
                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public void PutObjectWithANullObjectIsInvalidData()
        {
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                StartWithSingleResponse(dataSource,
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    CreatePutObjectEvent("flag", "test-flag", 1, "null"),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1));

                ExpectResponseRejected(DataSourceStatus.ErrorKind.InvalidData);
            }
        }

        [Fact]
        public void MalformedBodyWithTheFallbackHeaderReportsTheDirective()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ThrowsAsync(new FDv2MalformedPollingResponseException(new JsonException("not JSON"), FallbackHeaders));

            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                var startTask = dataSource.Start();

                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Off, status.State);
                Assert.True(status.LastError?.FDv1Fallback);
                _updateSink.StatusUpdates.ExpectNoValue();
                Assert.True(startTask.IsCompleted);
            }
        }

        [Fact]
        public void MalformedBodyWithoutTheFallbackHeaderIsReportedAsInvalidData()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ThrowsAsync(new FDv2MalformedPollingResponseException(new JsonException("not JSON"),
                    new List<KeyValuePair<string, IEnumerable<string>>>()));

            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                _ = dataSource.Start();

                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Interrupted, status.State);
                Assert.Equal(DataSourceStatus.ErrorKind.InvalidData, status.LastError.Value.Kind);
            }
        }

        [Fact]
        public void HeartbeatInsideAPayloadIsSkipped()
        {
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                StartWithSingleResponse(dataSource,
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    new FDv2Event(FDv2EventTypes.HeartBeat, JsonDocument.Parse("{}").RootElement),
                    CreatePutObjectEvent("flag", "test-flag", 1, SimpleFlagJson),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1));

                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet.Type);
                Assert.Equal(DataSourceState.Valid, _updateSink.StatusUpdates.ExpectValue().State);
                _mockRequestor.Verify(r => r.DiscardLastResponse(), Times.Never());
            }
        }

        [Fact]
        public void StartTaskCompletesWhenTheSourceIsDisposedBeforeItInitializes()
        {
            Task<bool> startTask;
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                startTask = StartWithSingleResponse(dataSource, RejectedBody("error event"));
                _updateSink.StatusUpdates.ExpectValue();
                Assert.False(startTask.IsCompleted);
            }

            // A source that will never initialize does not leave its start task waiting for good.
            Assert.True(startTask.IsCompleted);
            Assert.False(startTask.Result);
        }

        private sealed class StartRecordingDataSource : IDataSource
        {
            private readonly TaskCompletionSource<bool> _started;
            public StartRecordingDataSource(TaskCompletionSource<bool> started) { _started = started; }
            public Task<bool> Start() { _started.TrySetResult(true); return Task.FromResult(true); }
            public bool Initialized => false;
            public void Dispose() { }
        }

        [Theory]
        [InlineData("error event")]
        [InlineData("payload transferred without intent")]
        public async Task DataSystemFallsBackToFDv1WhenARejectedInitializerResponseCarriesTheDirective(string body)
        {
            // The polling initializer receives the directive with a body it rejects. The data system must start the
            // FDv1 fallback synchronizer every time, and not the FDv2 synchronizer or nothing at all. This was a race,
            // so it is run many times.
            const int runs = 20;
            for (var i = 0; i < runs; i++)
            {
                var fdv2Started = new TaskCompletionSource<bool>();
                var fdv1Started = new TaskCompletionSource<bool>();
                var requestor = new Mock<IFDv2PollingRequestor>();
                requestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                    .ReturnsAsync(() => CreatePollingResponseWithHeaders(RejectedBody(body), FallbackHeaders));

                SourceFactory initializer = sink => new FDv2PollingDataSource(BasicContext,
                    new DataSourceUpdatesV2ToV1Adapter(sink), requestor.Object, TimeSpan.FromHours(1),
                    () => Selector.Empty);
                SourceFactory synchronizer = sink => new StartRecordingDataSource(fdv2Started);
                SourceFactory fdv1Fallback = sink => new StartRecordingDataSource(fdv1Started);

                var dataSystem = FDv2DataSource.CreateFDv2DataSource(new CapturingDataSourceUpdatesWithHeaders(),
                    new List<SourceFactory> { initializer }, new List<SourceFactory> { synchronizer },
                    new List<SourceFactory> { fdv1Fallback }, TestLogger);
                using (dataSystem)
                {
                    _ = dataSystem.Start();
                    var started = await Task.WhenAny(fdv1Started.Task, fdv2Started.Task, Task.Delay(TimeSpan.FromSeconds(5)));
                    Assert.True(started == fdv1Started.Task,
                        $"run {i}: " + (started == fdv2Started.Task ? "the FDv2 synchronizer started" : "nothing started"));
                }
            }
        }

        private sealed class RecordingActionable : ICompositeSourceActionable
        {
            public readonly TaskCompletionSource<bool> RecoveredToFirst = new TaskCompletionSource<bool>();
            public Task<bool> StartCurrent() => Task.FromResult(true);
            public void DisposeCurrent() { }
            public void GoToNext() { }
            public void GoToFirst() => RecoveredToFirst.TrySetResult(true);
            public bool IsAtFirst() => false;
            public bool HasOtherSource() => true;
            public void BlockCurrent() { }
            public void BlockAll(Predicate<CompositeEntryKind> kindMatches) { }
        }

        [Fact]
        public async Task PollingFallbackThatAppliesDataRecoversToThePrimarySynchronizer()
        {
            // The polling source runs as a fallback synchronizer, which is not the first. Its data polls are what
            // let the action applier start the recovery timer, which then returns to the primary synchronizer.
            var actionable = new RecordingActionable();
            var applier = new FDv2DataSource.ActionApplierTimedFallbackAndRecovery(actionable, TestLogger,
                TimeSpan.FromMinutes(10), TimeSpan.FromMilliseconds(100));
            var sink = new ObservableDataSourceUpdates(new CapturingDataSourceUpdatesWithHeaders(),
                new IDataSourceObserver[] { applier });
            var requestor = new Mock<IFDv2PollingRequestor>();
            requestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() => CreatePollingResponse(
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    CreatePutObjectEvent("flag", "test-flag", 1, SimpleFlagJson),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1)));

            // The data system gives a data source its sink through the adapter, as here.
            using (var dataSource = new FDv2PollingDataSource(BasicContext, new DataSourceUpdatesV2ToV1Adapter(sink),
                       requestor.Object, TimeSpan.FromHours(1), () => Selector.Empty))
            {
                await dataSource.Start();
                var recovered = await Task.WhenAny(actionable.RecoveredToFirst.Task, Task.Delay(TimeSpan.FromSeconds(5)));
                Assert.True(recovered == actionable.RecoveredToFirst.Task, "the applier did not recover to the primary");
            }
        }

        [Fact]
        public void MalformedEventRejectsTheWholeResponse()
        {
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                // The second object cannot be read. The first one and the end of the payload are well formed.
                var startTask = StartWithSingleResponse(dataSource,
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    CreatePutObjectEvent("flag", "test-flag", 1, SimpleFlagJson),
                    CreateMalformedPutObjectEvent(),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1));

                // Nothing from the response is applied, and it is reported as invalid once.
                ExpectResponseRejected(DataSourceStatus.ErrorKind.InvalidData);
                Assert.False(dataSource.Initialized);
                Assert.False(startTask.IsCompleted);
            }
        }

        [Fact]
        public void PayloadTransferredWithoutServerIntentRejectsTheWholeResponse()
        {
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                // The response opens with the end of a payload that was never started, then holds a whole one.
                StartWithSingleResponse(dataSource,
                    CreatePayloadTransferredEvent("(p:p1:1)", 1),
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    CreatePutObjectEvent("flag", "test-flag", 1, SimpleFlagJson),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1));

                ExpectResponseRejected(DataSourceStatus.ErrorKind.Unknown);
                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public void ErrorEventRejectsTheWholeResponse()
        {
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                // The service reports an error part way through the payload, and the payload then ends normally.
                StartWithSingleResponse(dataSource,
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    CreatePutObjectEvent("flag", "test-flag", 1, SimpleFlagJson),
                    CreateErrorEvent("p1", "test error reason"),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1));

                ExpectResponseRejected(DataSourceStatus.ErrorKind.Unknown);
                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public void ResponseThatEndsBeforeThePayloadIsTransferredIsRejected()
        {
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                StartWithSingleResponse(dataSource,
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    CreatePutObjectEvent("flag", "test-flag", 1, SimpleFlagJson));

                ExpectResponseRejected(DataSourceStatus.ErrorKind.InvalidData);
                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public async Task OnlyTheFirstPayloadOfAResponseIsApplied()
        {
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                // The response holds a whole payload, then a second one.
                await StartWithSingleResponse(dataSource,
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    CreatePutObjectEvent("flag", "test-flag", 1, SimpleFlagJson),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1),
                    CreatePutObjectEvent("flag", "other-flag", 2, SimpleFlagJson),
                    CreatePayloadTransferredEvent("(p:p1:2)", 2));

                // The first payload is applied and reported, and the rest of the response is not read.
                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet.Type);
                Assert.Equal(1, changeSet.Selector.Version);
                Assert.Equal(DataSourceState.Valid, _updateSink.StatusUpdates.ExpectValue().State);
                _updateSink.Applies.ExpectNoValue();
                _updateSink.StatusUpdates.ExpectNoValue();
            }
        }

        [Fact]
        public void PollWhoseDataCannotBeAppliedReportsNoStatus()
        {
            _updateSink.AppliesShouldFail = 1;

            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                var startTask = StartWithSingleResponse(dataSource,
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1));

                // The sink reports its own failure. The source does not report the poll as valid, and forgets the
                // entity tag so that the next poll receives the payload again.
                _updateSink.Applies.ExpectValue();
                _updateSink.StatusUpdates.ExpectNoValue();
                Assert.False(dataSource.Initialized);
                Assert.False(startTask.IsCompleted);
                _mockRequestor.Verify(r => r.DiscardLastResponse(), Times.Once());
            }
        }

        [Fact]
        public async Task UnknownEventTypeAndGoodbyeDoNotEndTheResponse()
        {
            var unknownEvent = new FDv2Event("some-future-event", JsonDocument.Parse("{}").RootElement);

            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                await StartWithSingleResponse(dataSource,
                    CreateServerIntentEvent("xfer-full", "p1", 1),
                    unknownEvent,
                    CreateGoodbyeEvent("server shutting down"),
                    CreatePutObjectEvent("flag", "test-flag", 1, SimpleFlagJson),
                    CreatePayloadTransferredEvent("(p:p1:1)", 1));

                // Both events are logged and skipped, and the payload around them is applied. An event of an
                // unknown type is expected as the service adds types, so it is not logged as an error.
                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.Full, changeSet.Type);
                Assert.Equal(DataSourceState.Valid, _updateSink.StatusUpdates.ExpectValue().State);
                _updateSink.StatusUpdates.ExpectNoValue();
                AssertLogMessageRegex(true, LogLevel.Debug, "Skipping an FDv2 event");
                Assert.Empty(LogCapture.GetMessages().Where(m => m.Level == LogLevel.Error));
            }
        }

        [Fact]
        public void ResponseWithNoEventsUpdatesStatusToInterruptedWithInvalidData()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse());

            using (var dataSource = MakeDataSource())
            {
                // Start polling against a server that answers with an empty events array.
                var startTask = dataSource.Start();

                // The response is invalid data, so the source is interrupted and does not initialize.
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Interrupted, status.State);
                Assert.NotNull(status.LastError);
                Assert.Equal(DataSourceStatus.ErrorKind.InvalidData, status.LastError.Value.Kind);
                Assert.True(status.LastError.Value.Recoverable, "Recoverable should be true for invalid data errors");
                Assert.False(dataSource.Initialized);
                Assert.False(startTask.IsCompleted);
            }
        }

        [Fact]
        public async Task ResponseWithNoEventsAndFallbackHeaderSignalsFDv1Fallback()
        {
            var headers = new List<KeyValuePair<string, IEnumerable<string>>>
            {
                new KeyValuePair<string, IEnumerable<string>>(
                    "x-ld-fd-fallback", new[] { "true" })
            };

            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponseWithHeaders(new FDv2Event[0], headers));

            using (var dataSource = MakeDataSource())
            {
                // Start polling against a server that answers with no events and the fallback header.
                var startTask = dataSource.Start();

                // The fallback directive applies, so the source turns off with FDv1Fallback set.
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Off, status.State);
                Assert.NotNull(status.LastError);
                Assert.True(status.LastError.Value.FDv1Fallback,
                    "FDv1Fallback should be set when the response carried the fallback header");
                Assert.False(await startTask);
            }
        }

        [Fact]
        public void RecoverableHttpErrorWithFallbackHeaderSetsFDv1Fallback()
        {
            // Create an HttpResponseMessage with the fallback header
            using (var response = new HttpResponseMessage((HttpStatusCode)503))
            {
                response.Headers.Add("x-ld-fd-fallback", "true");
                var exception = new UnsuccessfulResponseException(503, response.Headers);

                _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                    .ThrowsAsync(exception);

                using (var dataSource = MakeDataSource())
                {
                    _ = dataSource.Start();

                    var status = _updateSink.StatusUpdates.ExpectValue();
                    Assert.Equal(DataSourceState.Interrupted, status.State);
                    Assert.NotNull(status.LastError);
                    Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                    Assert.Equal(503, status.LastError.Value.StatusCode);
                    Assert.True(status.LastError.Value.FDv1Fallback, "FDv1Fallback should be true when fallback header is present");
                    Assert.True(status.LastError.Value.Recoverable, "Recoverable should be true for recoverable errors");

                    Assert.False(dataSource.Initialized);
                }
            }
        }

        [Fact]
        public async Task UnrecoverableHttpErrorWithFallbackHeaderSetsFDv1Fallback()
        {
            // Create an HttpResponseMessage with the fallback header
            using (var response = new HttpResponseMessage((HttpStatusCode)401))
            {
                response.Headers.Add("x-ld-fd-fallback", "true");
                var exception = new UnsuccessfulResponseException(401, response.Headers);

                _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                    .ThrowsAsync(exception);

                using (var dataSource = MakeDataSource())
                {
                    var startTask = dataSource.Start();

                    var result = await startTask;
                    Assert.False(result);

                    var status = _updateSink.StatusUpdates.ExpectValue();
                    Assert.Equal(DataSourceState.Off, status.State);
                    Assert.NotNull(status.LastError);
                    Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                    Assert.Equal(401, status.LastError.Value.StatusCode);
                    Assert.True(status.LastError.Value.FDv1Fallback, "FDv1Fallback should be true when fallback header is present");
                    Assert.False(status.LastError.Value.Recoverable, "Recoverable should be false for unrecoverable errors");

                    Assert.False(dataSource.Initialized);
                }
            }
        }

        [Fact]
        public void RecoverableHttpErrorWithoutFallbackHeaderDoesNotSetFDv1Fallback()
        {
            // Create an HttpResponseMessage without the fallback header
            using (var response = new HttpResponseMessage((HttpStatusCode)503))
            {
                var exception = new UnsuccessfulResponseException(503, response.Headers);

                _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                    .ThrowsAsync(exception);

                using (var dataSource = MakeDataSource())
                {
                    _ = dataSource.Start();

                    var status = _updateSink.StatusUpdates.ExpectValue();
                    Assert.Equal(DataSourceState.Interrupted, status.State);
                    Assert.NotNull(status.LastError);
                    Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                    Assert.Equal(503, status.LastError.Value.StatusCode);
                    Assert.False(status.LastError.Value.FDv1Fallback, "FDv1Fallback should be false when fallback header is not present");
                    Assert.True(status.LastError.Value.Recoverable, "Recoverable should be true for recoverable errors");

                    Assert.False(dataSource.Initialized);
                }
            }
        }

        [Fact]
        public void RecoverableHttpErrorWithFallbackHeaderFalseDoesNotSetFDv1Fallback()
        {
            // Create an HttpResponseMessage with the fallback header set to false
            using (var response = new HttpResponseMessage((HttpStatusCode)503))
            {
                response.Headers.Add("x-ld-fd-fallback", "false");
                var exception = new UnsuccessfulResponseException(503, response.Headers);

                _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                    .ThrowsAsync(exception);

                using (var dataSource = MakeDataSource())
                {
                    _ = dataSource.Start();

                    var status = _updateSink.StatusUpdates.ExpectValue();
                    Assert.Equal(DataSourceState.Interrupted, status.State);
                    Assert.NotNull(status.LastError);
                    Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                    Assert.Equal(503, status.LastError.Value.StatusCode);
                    Assert.False(status.LastError.Value.FDv1Fallback, "FDv1Fallback should be false when fallback header value is false");
                    Assert.True(status.LastError.Value.Recoverable, "Recoverable should be true for recoverable errors");

                    Assert.False(dataSource.Initialized);
                }
            }
        }

        [Fact]
        public async Task UnrecoverableHttpErrorWithFallbackHeaderFalseDoesNotSetFDv1Fallback()
        {
            // Create an HttpResponseMessage with the fallback header set to false
            using (var response = new HttpResponseMessage((HttpStatusCode)401))
            {
                response.Headers.Add("x-ld-fd-fallback", "false");
                var exception = new UnsuccessfulResponseException(401, response.Headers);

                _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                    .ThrowsAsync(exception);

                using (var dataSource = MakeDataSource())
                {
                    var startTask = dataSource.Start();

                    var result = await startTask;
                    Assert.False(result);

                    var status = _updateSink.StatusUpdates.ExpectValue();
                    Assert.Equal(DataSourceState.Off, status.State);
                    Assert.NotNull(status.LastError);
                    Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                    Assert.Equal(401, status.LastError.Value.StatusCode);
                    Assert.False(status.LastError.Value.FDv1Fallback, "FDv1Fallback should be false when fallback header value is false");
                    Assert.False(status.LastError.Value.Recoverable, "Recoverable should be false for unrecoverable errors");

                    Assert.False(dataSource.Initialized);
                }
            }
        }

        [Fact]
        public async Task SuccessfulResponseWithFallbackHeaderAppliesPayloadThenSignalsFDv1Fallback()
        {
            // The server can include x-ld-fd-fallback: true on a successful 200 response. The SDK
            // must apply the payload first (so evaluations see the freshest data the server is
            // willing to give us) and then emit Off + FDv1Fallback so the action applier hands off
            // to the FDv1 fallback synchronizer.
            var headers = new List<KeyValuePair<string, IEnumerable<string>>>
            {
                new KeyValuePair<string, IEnumerable<string>>(
                    "x-ld-fd-fallback", new[] { "true" })
            };

            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponseWithHeaders(
                    new[] { CreateServerIntentEvent("none", "test-payload", 1) },
                    headers));

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                // The payload must be applied -- the SDK's first observable side effect is the
                // ChangeSet reaching the data store.
                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.None, changeSet.Type);

                // After the payload, the data source emits Off with FDv1Fallback=true so the action
                // applier can swap to FDv1.
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Off, status.State);
                Assert.NotNull(status.LastError);
                Assert.True(
                    status.LastError.Value.FDv1Fallback,
                    "FDv1Fallback should be set when the success response carried the fallback header");

                // Init task completes successfully because the payload was applied.
                var result = await startTask;
                Assert.True(result);
            }
        }

        [Fact]
        public async Task SuccessfulResponseWithoutFallbackHeaderDoesNotSignalFDv1Fallback()
        {
            // Sanity check: a successful response with no fallback header must NOT trigger fallback.
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(CreatePollingResponse(
                    CreateServerIntentEvent("none", "test-payload", 1)));

            // A long poll interval, so that only the first poll happens during the test.
            using (var dataSource = MakeDataSource(TimeSpan.FromHours(1)))
            {
                var startTask = dataSource.Start();
                var result = await startTask;
                Assert.True(result);

                var changeSet = _updateSink.Applies.ExpectValue();
                Assert.Equal(ChangeSetType.None, changeSet.Type);

                // The only status update is valid: the data source remains active and would simply
                // poll again on the next tick without falling back.
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Valid, status.State);
                Assert.Null(status.LastError);
                _updateSink.StatusUpdates.ExpectNoValue(TimeSpan.FromMilliseconds(50));
            }
        }

        [Fact]
        public async Task UnrecoverableHttpError403ReportsOffStatusWithRecoverableFalse()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ThrowsAsync(new UnsuccessfulResponseException(403));

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                var result = await startTask;
                Assert.False(result); // Init task completes even on error

                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Off, status.State);
                Assert.NotNull(status.LastError);
                Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                Assert.Equal(403, status.LastError.Value.StatusCode);
                Assert.False(status.LastError.Value.Recoverable, "Recoverable should be false for unrecoverable errors");

                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public async Task UnrecoverableHttpError401ReportsOffStatusWithRecoverableFalse()
        {
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ThrowsAsync(new UnsuccessfulResponseException(401));

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                var result = await startTask;
                Assert.False(result); // Init task completes even on error

                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Off, status.State);
                Assert.NotNull(status.LastError);
                Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                Assert.Equal(401, status.LastError.Value.StatusCode);
                Assert.False(status.LastError.Value.Recoverable, "Recoverable should be false for unrecoverable errors");

                Assert.False(dataSource.Initialized);
            }
        }

        [Fact]
        public async Task UnrecoverableHttpErrorAfterInitializationReportsOffStatusWithRecoverableFalse()
        {
            var callCount = 0;
            _mockRequestor.Setup(r => r.PollingRequestAsync(It.IsAny<Selector>()))
                .ReturnsAsync(() =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        // First poll: return server-intent "none" to initialize
                        return CreatePollingResponse(
                            CreateServerIntentEvent("none", "test-payload", 1)
                        );
                    }
                    else
                    {
                        // Second poll: throw unrecoverable error
                        throw new UnsuccessfulResponseException(403);
                    }
                });

            using (var dataSource = MakeDataSource())
            {
                var startTask = dataSource.Start();

                var result = await startTask;
                Assert.True(result);
                Assert.True(dataSource.Initialized);

                // The first poll reports valid
                Assert.Equal(DataSourceState.Valid, _updateSink.StatusUpdates.ExpectValue().State);

                // Wait for second poll to happen and trigger the error
                await Task.Delay(TimeSpan.FromMilliseconds(100));

                // Now trigger an unrecoverable error after initialization
                var status = _updateSink.StatusUpdates.ExpectValue();
                Assert.Equal(DataSourceState.Off, status.State);
                Assert.NotNull(status.LastError);
                Assert.Equal(DataSourceStatus.ErrorKind.ErrorResponse, status.LastError.Value.Kind);
                Assert.Equal(403, status.LastError.Value.StatusCode);
                Assert.False(status.LastError.Value.Recoverable, "Recoverable should be false for unrecoverable errors");
            }
        }
    }
}
