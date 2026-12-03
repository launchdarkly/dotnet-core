using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Json;
using Moq;
using Xunit;

using static LaunchDarkly.Sdk.Internal.Events.EventTypes;
using static LaunchDarkly.Sdk.TestUtil;
using static LaunchDarkly.TestHelpers.JsonAssertions;

namespace LaunchDarkly.Sdk.Internal.Events
{
    public class EventProcessorTest
    {
        private static readonly UnixMillisecondTime _fixedTimestamp = UnixMillisecondTime.OfMillis(10000);

        private static readonly Context _context = Context.Builder("userKey").Name("Red").Build();

        private static readonly EvaluationReason _irrelevantReason = EvaluationReason.OffReason;

        private static TestFlagProperties BasicFlag => new TestFlagProperties
        {
            Key = "flagkey",
            Version = 11
        };

        private static TestFlagProperties BasicFlagWithTracking => new TestFlagProperties
        {
            Key = "flagkey",
            Version = 11,
            TrackEvents = true
        };

        private static TestEvalProperties BasicEval => new TestEvalProperties
        {
            Timestamp = _fixedTimestamp,
            Context = _context,
            Variation = 1,
            Value = LdValue.Of("value")
        };

        private static TestCustomEventProperties BasicCustom => new TestCustomEventProperties
        {
            Timestamp = _fixedTimestamp,
            Context = _context,
            Key = "eventkey",
            Data = LdValue.Of(3)
        };

        private EventsConfiguration _config = new EventsConfiguration();
        private readonly LdValue _contextJson = LdValue.Parse("{\"kind\":\"user\",\"key\":\"userKey\",\"name\":\"Red\"}");

        public EventProcessorTest()
        {
            _config.EventCapacity = 100;
            _config.EventFlushInterval = TimeSpan.FromMilliseconds(-1);
            _config.DiagnosticRecordingInterval = TimeSpan.FromMinutes(5);
        }

        private Mock<IEventSender> MakeMockSender()
        {
            var mockSender = new Mock<IEventSender>(MockBehavior.Strict);
            mockSender.Setup(s => s.Dispose());
            return mockSender;
        }

        private Mock<IDiagnosticStore> MakeDiagnosticStore(
            DiagnosticEvent? persistedUnsentEvent,
            DiagnosticEvent? initEvent,
            DiagnosticEvent statsEvent
        )
        {
            var mockDiagnosticStore = new Mock<IDiagnosticStore>(MockBehavior.Strict);
            mockDiagnosticStore.Setup(diagStore => diagStore.PersistedUnsentEvent).Returns(persistedUnsentEvent);
            mockDiagnosticStore.Setup(diagStore => diagStore.InitEvent).Returns(initEvent);
            mockDiagnosticStore.Setup(diagStore => diagStore.DataSince).Returns(DateTime.UtcNow);
            mockDiagnosticStore.Setup(diagStore => diagStore.RecordEventsInBatch(It.IsAny<long>()));
            mockDiagnosticStore.Setup(diagStore => diagStore.CreateEventAndReset()).Returns(statsEvent);
            return mockDiagnosticStore;
        }

        private EventProcessor MakeProcessor(EventsConfiguration config, Mock<IEventSender> mockSender)
        {
            return MakeProcessor(config, mockSender, null, null, null);
        }

        private EventProcessor MakeProcessor(EventsConfiguration config, Mock<IEventSender> mockSender,
            IDiagnosticStore diagnosticStore, IDiagnosticDisabler diagnosticDisabler, CountdownEvent diagnosticCountdown)
        {
            return new EventProcessor(config, mockSender.Object, new TestContextDeduplicator(),
                diagnosticStore, diagnosticDisabler, NullLogger, () => { diagnosticCountdown.Signal(); });
        }

        private void RecordEval(EventProcessor ep, TestFlagProperties f, TestEvalProperties e)
        {
            ep.RecordEvaluationEvent(new EvaluationEvent
            {
                Timestamp = e.Timestamp,
                Context = e.Context,
                FlagKey = f.Key,
                FlagVersion = f.Version,
                Variation = e.Variation,
                Value = e.Value,
                Default = e.DefaultValue,
                Reason = e.Reason,
                PrereqOf = e.PrereqOf,
                TrackEvents = f.TrackEvents,
                DebugEventsUntilDate = f.DebugEventsUntilDate
            });
        }

        private void RecordIdentify(EventProcessor ep, UnixMillisecondTime time, Context context) =>
            ep.RecordIdentifyEvent(new IdentifyEvent { Timestamp = time, Context = context});

        private void RecordCustom(EventProcessor ep, TestCustomEventProperties e)
        {
            ep.RecordCustomEvent(new CustomEvent
            {
                Timestamp = e.Timestamp,
                Context = e.Context,
                EventKey = e.Key,
                Data = e.Data,
                MetricValue = e.MetricValue
            });
        }

        private void FlushAndWait(EventProcessor ep, EventCapture captured)
        {
            ep.Flush();
            captured.AwaitPayload();
        }

        [Fact]
        public void FlushingNoEventsCompletes()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                var start = DateTime.Now;
                // This should complete immediately. If it doesn't then that is a problem.
                // If this is broken, and you do not provide a timeout, then it could wait forever.
                ep.FlushAndWait(TimeSpan.FromSeconds(10));
                var diff = DateTime.Now - start;
                if (diff.Seconds > 5)
                {
                    Assert.Fail("Flushing without events did not complete immediately.");
                }
                Assert.Empty(captured.Events);
            }
        }

        [Fact]
        public void IdentifyEventIsQueued()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIdentifyEvent(item, _fixedTimestamp, _contextJson));
            }
        }

        [Fact]
        public void IndividualFeatureEventIsQueuedWithIndexEvent()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordEval(ep, BasicFlagWithTracking, BasicEval);
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, BasicEval.Timestamp, _contextJson),
                    item => CheckFeatureEvent(item, BasicFlagWithTracking, BasicEval, _contextJson),
                    item => CheckSummaryEvent(item));
            }
        }

        [Fact]
        public void ItDoesNotQueueAFeatureEventWithSamplingRatioOfZero()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                ep.RecordEvaluationEvent(new EvaluationEvent
                {
                    FlagKey =  "the-flag",
                    Value = LdValue.Of("value"),
                    Default = LdValue.Of("default"),
                    SamplingRatio = 0,
                    Context = _context,
                    Timestamp = BasicEval.Timestamp
                });
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, BasicEval.Timestamp, _contextJson),
                    item => CheckSummaryEvent(item));
            }
        }

        [Fact]
        public void ItDoesNotSummarizeAFeatureEventThatIsExcludedFromSummaries()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                ep.RecordEvaluationEvent(new EvaluationEvent
                {
                    FlagKey =  "the-flag",
                    Value = LdValue.Of("value"),
                    Default = LdValue.Of("default"),
                    SamplingRatio = 0,
                    ExcludeFromSummaries = true,
                    Context = _context,
                    Timestamp = BasicEval.Timestamp
                });
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, BasicEval.Timestamp, _contextJson));
            }
        }

        [Fact]
        public void FeatureEventCanHaveReason()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                var reasons = new EvaluationReason[]
                {
                    _irrelevantReason,
                    EvaluationReason.FallthroughReason,
                    EvaluationReason.TargetMatchReason,
                    EvaluationReason.RuleMatchReason(1, "id"),
                    EvaluationReason.PrerequisiteFailedReason("key"),
                    EvaluationReason.ErrorReason(EvaluationErrorKind.WrongType)
                };
                var userCounter = 0;
                foreach (var reason in reasons)
                {
                    captured.Events.Clear();

                    var userKey = "user" + (++userCounter);
                    var contextJson = LdValue.Parse("{\"kind\":\"user\",\"key\":\"" + userKey + "\"}");
                    var context = Context.New(userKey);
                    var eval = BasicEval;
                    eval.Context = context;
                    eval.Reason = reason;
                    RecordEval(ep, BasicFlagWithTracking, eval);
                    FlushAndWait(ep, captured);

                    Assert.Collection(captured.Events,
                        item => CheckIndexEvent(item),
                        item => CheckFeatureEvent(item, BasicFlagWithTracking, eval, contextJson),
                        item => CheckSummaryEvent(item));
                }
            }
        }

        [Fact]
        public void EventKindIsDebugIfFlagIsTemporarilyInDebugMode()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                var flag = BasicFlag;
                flag.DebugEventsUntilDate = UnixMillisecondTime.Now.PlusMillis(1000000);
                RecordEval(ep, flag, BasicEval);
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, BasicEval.Timestamp, _contextJson),
                    item => CheckDebugEvent(item, flag, BasicEval, _contextJson),
                    item => CheckSummaryEvent(item));
            }
        }

        [Fact]
        public void EventCanBeBothTrackedAndDebugged()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                var flag = BasicFlagWithTracking;
                flag.DebugEventsUntilDate = UnixMillisecondTime.Now.PlusMillis(1000000);
                RecordEval(ep, flag, BasicEval);
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, BasicEval.Timestamp, _contextJson),
                    item => CheckFeatureEvent(item, flag, BasicEval, _contextJson),
                    item => CheckDebugEvent(item, flag, BasicEval, _contextJson),
                    item => CheckSummaryEvent(item));
            }
        }

        [Fact]
        public void DebugModeExpiresBasedOnClientTimeIfClientTimeIsLaterThanServerTime()
        {
            // Pick a server time that is somewhat behind the client time
            var serverTime = DateTime.UtcNow.Subtract(TimeSpan.FromSeconds(20));

            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.Succeeded, serverTime));

            using (var ep = MakeProcessor(_config, mockSender))
            {
                // Send and flush an event we don't care about, just to set the last server time
                RecordIdentify(ep, _fixedTimestamp, Context.New("otherUser"));
                FlushAndWait(ep, captured);
                captured.Events.Clear();
                ep.WaitUntilInactive(); // this waits till flush tasks have completed, so the time has been updated from the response

                // Now send an event with debug mode on, with a "debug until" time that is further in
                // the future than the server time, but in the past compared to the client.
                var flag = BasicFlag;
                flag.DebugEventsUntilDate = UnixMillisecondTime.FromDateTime(serverTime).PlusMillis(1000);
                RecordEval(ep, flag, BasicEval);
                FlushAndWait(ep, captured);

                // Should get a summary event only, not a full feature event
                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, BasicEval.Timestamp, _contextJson),
                    item => CheckSummaryEvent(item));
            }
        }

        [Fact]
        public void DebugModeExpiresBasedOnServerTimeIfServerTimeIsLaterThanClientTime()
        {
            // Pick a server time that is somewhat ahead of the client time
            var serverTime = DateTime.UtcNow.Add(TimeSpan.FromSeconds(20));

            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.Succeeded, serverTime));

            using (var ep = MakeProcessor(_config, mockSender))
            {
                // Send and flush an event we don't care about, just to set the last server time
                RecordIdentify(ep, _fixedTimestamp, Context.New("otherUser"));
                FlushAndWait(ep, captured);
                captured.Events.Clear();
                ep.WaitUntilInactive(); // this waits till flush tasks have completed, so the time has been updated from the response

                // Now send an event with debug mode on, with a "debug until" time that is further in
                // the future than the client time, but in the past compared to the server.
                var flag = BasicFlag;
                flag.DebugEventsUntilDate = UnixMillisecondTime.FromDateTime(serverTime).PlusMillis(-1000);
                RecordEval(ep, flag, BasicEval);
                FlushAndWait(ep, captured);

                // Should get a summary event only, not a full feature event
                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, BasicEval.Timestamp, _contextJson),
                    item => CheckSummaryEvent(item));
            }
        }

        [Fact]
        public void TwoFeatureEventsForSameUserGenerateOnlyOneIndexEvent()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                var flag1 = new TestFlagProperties { Key = "flagkey1", Version = 11, TrackEvents = true };
                var flag2 = new TestFlagProperties { Key = "flagkey2", Version = 22, TrackEvents = true };
                var value = LdValue.Of("value");
                RecordEval(ep, flag1, BasicEval);
                RecordEval(ep, flag2, BasicEval);
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, BasicEval.Timestamp, _contextJson),
                    item => CheckFeatureEvent(item, flag1, BasicEval, _contextJson),
                    item => CheckFeatureEvent(item, flag2, BasicEval, _contextJson),
                    item => CheckSummaryEvent(item));
            }
        }

        [Fact]
        public void NonTrackedEventsAreSummarized()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                var flag1 = new TestFlagProperties { Key = "flagkey1", Version = 11 };
                var flag2 = new TestFlagProperties { Key = "flagkey2", Version = 22 };
                var value1 = LdValue.Of("value1");
                var value2 = LdValue.Of("value2");
                var default1 = LdValue.Of("default1");
                var default2 = LdValue.Of("default2");
                var earliestTime = UnixMillisecondTime.OfMillis(10000);
                var latestTime = UnixMillisecondTime.OfMillis(20000);
                RecordEval(ep, flag1, new TestEvalProperties
                {
                    Timestamp = earliestTime,
                    Context = _context,
                    Variation = 1,
                    Value = value1,
                    DefaultValue = default1
                });
                RecordEval(ep, flag1, new TestEvalProperties
                {
                    Timestamp = UnixMillisecondTime.OfMillis(earliestTime.Value + 10),
                    Context = _context,
                    Variation = 1,
                    Value = value1,
                    DefaultValue = default1
                });
                RecordEval(ep, flag1, new TestEvalProperties
                {
                    Timestamp = UnixMillisecondTime.OfMillis(earliestTime.Value + 20),
                    Context = _context,
                    Variation = 2,
                    Value = value2,
                    DefaultValue = default1
                });
                RecordEval(ep, flag2, new TestEvalProperties
                {
                    Timestamp = latestTime,
                    Context = _context,
                    Variation = 2,
                    Value = value2,
                    DefaultValue = default2
                });
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, earliestTime, _contextJson),
                    item => CheckSummaryEventDetails(item,
                        earliestTime,
                        latestTime,
                        MustHaveFlagSummary(flag1.Key, default1,
                            MustHaveFlagSummaryCounter(value1, 1, flag1.Version, 2),
                            MustHaveFlagSummaryCounter(value2, 2, flag1.Version, 1)
                        ),
                        MustHaveFlagSummary(flag2.Key, default2,
                            MustHaveFlagSummaryCounter(value2, 2, flag2.Version, 1)
                        )
                    )
                );
            }
        }

        [Fact]
        public void CustomEventIsQueuedWithUser()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                var ce = new TestCustomEventProperties
                {
                    Timestamp = _fixedTimestamp,
                    Context = _context,
                    Key = "eventkey",
                    Data = LdValue.Of(3),
                    MetricValue = 1.5
                };
                RecordCustom(ep, ce);
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, ce.Timestamp, _contextJson),
                    item => CheckCustomEvent(item, ce, _contextJson));
            }
        }

        [Fact]
        public void AsyncFlushWithNoWait()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);
            captured.Delay = TimeSpan.FromMilliseconds(200);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                ep.Flush();

                Assert.Empty(captured.Events); // Flush() returns before flush has actually happened

                captured.AwaitPayload(); // but it does happen if we wait
                Assert.Collection(captured.Events,
                    item => CheckIdentifyEvent(item, _fixedTimestamp, _contextJson));
            };
        }

        [Fact]
        public void FlushAndWaitSucceeds()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);
            captured.Delay = TimeSpan.FromMilliseconds(100);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                bool sent = ep.FlushAndWait(TimeSpan.FromMilliseconds(500)); // allow for random execution delays

                Assert.True(sent);
                Assert.Collection(captured.Events,
                    item => CheckIdentifyEvent(item, _fixedTimestamp, _contextJson));
            };
        }

        [Fact]
        public void FlushAndWaitTimesOut()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);
            captured.Delay = TimeSpan.FromMilliseconds(200);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                bool sent = ep.FlushAndWait(TimeSpan.FromMilliseconds(10));

                Assert.False(sent);
                Assert.Empty(captured.Events); // flush hasn't happened yet
                captured.AwaitPayload(); // but it does happen if we wait
            };
        }

        [Fact]
        public async Task AsyncFlushAndWaitSucceeds()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);
            captured.Delay = TimeSpan.FromMilliseconds(100);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                bool sent = await ep.FlushAndWaitAsync(TimeSpan.FromMilliseconds(500)); // allow for random execution delays

                Assert.True(sent);
                Assert.Collection(captured.Events,
                    item => CheckIdentifyEvent(item, _fixedTimestamp, _contextJson));
            };
        }

        [Fact]
        public async Task AsyncFlushAndWaitTimesOut()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);
            captured.Delay = TimeSpan.FromMilliseconds(200);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                bool sent = await ep.FlushAndWaitAsync(TimeSpan.FromMilliseconds(10));

                Assert.False(sent);
                Assert.Empty(captured.Events); // flush hasn't happened yet
                captured.AwaitPayload(); // but it does happen if we wait
            };
        }

        [Fact]
        public void FinalFlushIsDoneOnDispose()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);

                ep.Dispose();

                Assert.Collection(captured.Events,
                    item => CheckIdentifyEvent(item, _fixedTimestamp, _contextJson));
                mockSender.Verify(s => s.Dispose(), Times.Once());
            }
        }

        [Fact]
        public void FlushDoesNothingIfThereAreNoEvents()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                ep.Flush();
                captured.ExpectNoMorePayloads();
            }
        }

        [Fact]
        public void FlushDoesNothingWhenOffline()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                ep.SetOffline(true);
                RecordIdentify(ep, _fixedTimestamp, _context);
                ep.Flush();
                captured.ExpectNoMorePayloads();

                // We should have still held on to that event, so if we go online again and flush, it is sent.
                ep.SetOffline(false);
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIdentifyEvent(item, _fixedTimestamp, _contextJson));
            };
        }

        [Fact]
        public void EventsAreStillPostedAfterRecoverableFailure()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.Failed, null));

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckIdentifyEvent(item, _fixedTimestamp, _contextJson));
                captured.Events.Clear();

                RecordCustom(ep, BasicCustom);
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events,
                    item => CheckCustomEvent(item, BasicCustom, _contextJson));
            }
        }

        [Fact]
        public void EventsAreNotPostedDuringCooldownAfterUnexpectedFailure()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null));

            using (var ep = MakeProcessor(_config, mockSender))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                // Use the synchronous FlushAndWait so the flush fully completes -- including the
                // processor opening a cooldown window in response to FailedUnexpectedly -- before
                // we flush again. We still drain this first payload (AwaitPayload) so
                // ExpectNoMorePayloads below only sees payloads produced *after* the window opened.
                ep.FlushAndWait(TimeSpan.FromSeconds(5));
                captured.AwaitPayload();

                Assert.Collection(captured.Events,
                    item => CheckIdentifyEvent(item, _fixedTimestamp, _contextJson));

                RecordCustom(ep, BasicCustom);
                ep.Flush();
                captured.ExpectNoMorePayloads();
            }
        }

        [Fact]
        public void DeliveryResumesAfterCooldownWindow()
        {
            long nowMillis = 0;
            _config.CooldownClockMillis = () => Interlocked.Read(ref nowMillis);
            var result = new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null);
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender, () => result);
            var logCapture = Logs.Capture();

            using (var ep = new EventProcessor(_config, mockSender.Object, new TestContextDeduplicator(),
                null, null, logCapture.Logger(""), null))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.AwaitPayload();

                // Still inside the window: nothing is attempted, even once the endpoint would succeed.
                result = new EventSenderResult(DeliveryStatus.Succeeded, null);
                Interlocked.Add(ref nowMillis, (long)TimeSpan.FromMinutes(4).TotalMilliseconds);
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.ExpectNoMorePayloads();

                // Past the window: the next flush probes and delivers only what was recorded since the
                // in-window discard. The window's opening made the deduplicator forget the context, so the
                // payload introduces it again.
                Interlocked.Add(ref nowMillis, (long)TimeSpan.FromMinutes(1.5).TotalMilliseconds);
                captured.Events.Clear();
                RecordCustom(ep, BasicCustom);
                // Wait for the flush worker, not just the payload: the worker records the outcome and logs
                // the resumption after the send returns.
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.AwaitPayload();

                Assert.Collection(captured.Events,
                    item => CheckIndexEvent(item, _fixedTimestamp, _contextJson),
                    item => CheckCustomEvent(item, BasicCustom, _contextJson));
                Assert.Equal(1, logCapture.GetMessages().Count(m =>
                    m.Level == LogLevel.Info && m.Text.Contains("Event delivery resumed after cooldown")));
            }
        }

        [Fact]
        public void OpeningCooldownWindowForgetsContextKeys()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null));
            var deduplicator = new TestContextDeduplicator();

            using (var ep = new EventProcessor(_config, mockSender.Object, deduplicator, null, null, NullLogger, null))
            {
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.AwaitPayload();
                // The window-opening worker queues the request to forget context keys before the flush
                // completes, so one sync is enough for the main loop to have handled it.
                ep.WaitUntilInactive();

                Assert.Equal(1, deduplicator.FlushCount);
            }
        }

        [Fact]
        public void InWindowDiscardForgetsContextIntroductions()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null));
            var deduplicator = new TestContextDeduplicator();

            using (var ep = new EventProcessor(_config, mockSender.Object, deduplicator, null, null, NullLogger, null))
            {
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.AwaitPayload();
                ep.WaitUntilInactive();
                var flushesAfterWindowOpened = deduplicator.FlushCount;

                // A context first seen inside the window is introduced by an index event that is then
                // discarded, so the deduplicator must forget it.
                RecordCustom(ep, new TestCustomEventProperties
                {
                    Timestamp = _fixedTimestamp,
                    Context = Context.New("otherKey"),
                    Key = "eventkey"
                });
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.ExpectNoMorePayloads();

                Assert.Equal(flushesAfterWindowOpened + 1, deduplicator.FlushCount);
            }
        }

        [Fact]
        public void InWindowDiscardWithoutIntroductionsLeavesDeduplicatorAlone()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null));
            var deduplicator = new TestContextDeduplicator();

            using (var ep = new EventProcessor(_config, mockSender.Object, deduplicator, null, null, NullLogger, null))
            {
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.AwaitPayload();
                ep.WaitUntilInactive();

                // The processor is idle, so the context can be made known again directly. A custom event
                // for it then carries no index event, and its in-window discard must not make the
                // deduplicator forget anything.
                deduplicator.ProcessContext(_context);
                var flushesBefore = deduplicator.FlushCount;
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.ExpectNoMorePayloads();

                Assert.Equal(flushesBefore, deduplicator.FlushCount);
            }
        }

        [Fact]
        public void InWindowDiscardReportsNoBatchToDiagnostics()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null));
            EventCapture.DiagnosticsFrom(mockSender);
            var mockDiagnosticStore = MakeDiagnosticStore(null, null,
                new DiagnosticEvent(LdValue.BuildObject().Add("stats", "testValue").Build()));
            mockDiagnosticStore.Setup(d => d.IncrementDeduplicatedUsers());

            using (var ep = MakeProcessor(_config, mockSender, mockDiagnosticStore.Object, null, new CountdownEvent(1)))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.AwaitPayload();

                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.ExpectNoMorePayloads();

                mockDiagnosticStore.Verify(d => d.RecordEventsInBatch(0), Times.Once());
            }
        }

        [Fact]
        public void EmptyInWindowFlushReportsNoBatchToDiagnostics()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null));
            EventCapture.DiagnosticsFrom(mockSender);
            var mockDiagnosticStore = MakeDiagnosticStore(null, null,
                new DiagnosticEvent(LdValue.BuildObject().Add("stats", "testValue").Build()));

            using (var ep = MakeProcessor(_config, mockSender, mockDiagnosticStore.Object, null, new CountdownEvent(1)))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.AwaitPayload();
                mockDiagnosticStore.Verify(d => d.RecordEventsInBatch(1), Times.Once());

                // Nothing was recorded during the window, so the flush has nothing to discard, but the
                // stat must stop reporting the refused batch's size.
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.ExpectNoMorePayloads();

                mockDiagnosticStore.Verify(d => d.RecordEventsInBatch(0), Times.Once());
            }
        }

        [Fact]
        public void InWindowFlushCompletesEvenIfDiscardThrows()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null));
            EventCapture.DiagnosticsFrom(mockSender);
            var mockDiagnosticStore = MakeDiagnosticStore(null, null,
                new DiagnosticEvent(LdValue.BuildObject().Add("stats", "testValue").Build()));
            mockDiagnosticStore.Setup(d => d.IncrementDeduplicatedUsers());
            mockDiagnosticStore.Setup(d => d.RecordEventsInBatch(0)).Throws(new InvalidOperationException("sorry"));

            using (var ep = MakeProcessor(_config, mockSender, mockDiagnosticStore.Object, null, new CountdownEvent(1)))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.AwaitPayload();

                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)), "an in-window flush must complete even if the discard throws");
            }
        }

        [Fact]
        public void SenderExceptionBreaksSuccessStreak()
        {
            long nowMillis = 0;
            _config.CooldownClockMillis = () => Interlocked.Read(ref nowMillis);
            Func<EventSenderResult> result = () => new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null);
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender, () => result());
            var logCapture = Logs.Capture();

            using (var ep = new EventProcessor(_config, mockSender.Object, new TestContextDeduplicator(),
                null, null, logCapture.Logger(""), null))
            {
                // Open a 5 minute window, then let it elapse.
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                Interlocked.Add(ref nowMillis, (long)TimeSpan.FromMinutes(5.5).TotalMilliseconds);

                // Success, a lost batch, then success again: the two successes are not consecutive, so
                // the next unexpected failure must step the ladder to 10 minutes, not reset it to 5.
                result = () => new EventSenderResult(DeliveryStatus.Succeeded, null);
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                result = () => throw new InvalidOperationException("sorry");
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                result = () => new EventSenderResult(DeliveryStatus.Succeeded, null);
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                result = () => new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null);
                RecordCustom(ep, BasicCustom);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));

                Assert.Equal(1, logCapture.GetMessages().Count(m =>
                    m.Level == LogLevel.Error && m.Text.Contains("not be attempted for the next 600 seconds")));
            }
        }

        [Fact]
        public void InWindowDiscardWarnsOncePerWindow()
        {
            var logCapture = Logs.Capture();
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender,
                new EventSenderResult(DeliveryStatus.FailedUnexpectedly, null));

            using (var ep = new EventProcessor(_config, mockSender.Object, new TestContextDeduplicator(),
                null, null, logCapture.Logger(""), null))
            {
                RecordIdentify(ep, _fixedTimestamp, _context);
                Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                captured.AwaitPayload();

                for (var i = 0; i < 3; i++)
                {
                    RecordCustom(ep, BasicCustom);
                    Assert.True(ep.FlushAndWait(TimeSpan.FromSeconds(5)));
                }
                captured.ExpectNoMorePayloads();

                Assert.Equal(1, logCapture.GetMessages().Count(m =>
                    m.Level == LogLevel.Warn && m.Text.Contains("event delivery is cooling down")));
                Assert.Equal(2, logCapture.GetMessages().Count(m =>
                    m.Level == LogLevel.Debug && m.Text.Contains("event delivery is cooling down")));
            }
        }

        [Fact]
        public void EventsInBatchRecorded()
        {
            var expectedStats = LdValue.BuildObject().Add("stats", "testValue").Build();
            var mockDiagnosticStore = MakeDiagnosticStore(null, null, new DiagnosticEvent(expectedStats));

            var mockSender = MakeMockSender();
            var eventCapture = EventCapture.From(mockSender);
            var diagnosticCapture = EventCapture.DiagnosticsFrom(mockSender);
            CountdownEvent diagnosticCountdown = new CountdownEvent(1);

            using (var ep = MakeProcessor(_config, mockSender, mockDiagnosticStore.Object, null, diagnosticCountdown))
            {
                RecordEval(ep, BasicFlagWithTracking, BasicEval);
                FlushAndWait(ep, eventCapture);

                mockDiagnosticStore.Verify(diagStore => diagStore.RecordEventsInBatch(2), Times.Once(),
                    "Diagnostic store's RecordEventsInBatch should be called with the number of events in last flush");

                ep.DoDiagnosticSend(null);
                diagnosticCountdown.Wait();
                mockDiagnosticStore.Verify(diagStore => diagStore.CreateEventAndReset(), Times.Once());

                Assert.Equal(expectedStats, diagnosticCapture.EventsQueue.Take());
            }
        }

        [Fact]
        public void DiagnosticStorePersistedUnsentEventSentToDiagnosticUri()
        {
            var expected = LdValue.BuildObject().Add("testKey", "testValue").Build();
            var mockDiagnosticStore = MakeDiagnosticStore(new DiagnosticEvent(expected), null,
                new DiagnosticEvent(LdValue.Null));

            var mockSender = MakeMockSender();
            var eventCapture = EventCapture.From(mockSender);
            var diagnosticCapture = EventCapture.DiagnosticsFrom(mockSender);
            var diagnosticCountdown = new CountdownEvent(1);

            using (var ep = MakeProcessor(_config, mockSender, mockDiagnosticStore.Object, null, diagnosticCountdown))
            {
                diagnosticCountdown.Wait();

                Assert.Equal(expected, diagnosticCapture.EventsQueue.Take());
            }
        }

        [Fact]
        public void DiagnosticStoreInitEventSentToDiagnosticUri()
        {
            var expected = LdValue.BuildObject().Add("testKey", "testValue").Build();
            var mockDiagnosticStore = MakeDiagnosticStore(null, new DiagnosticEvent(expected),
                new DiagnosticEvent(LdValue.Null));

            var mockSender = MakeMockSender();
            var eventCapture = EventCapture.From(mockSender);
            var diagnosticCapture = EventCapture.DiagnosticsFrom(mockSender);
            var diagnosticCountdown = new CountdownEvent(1);

            using (var ep = MakeProcessor(_config, mockSender, mockDiagnosticStore.Object, null, diagnosticCountdown))
            {
                diagnosticCountdown.Wait();

                Assert.Equal(expected, diagnosticCapture.EventsQueue.Take());
            }
        }

        [Fact]
        public void DiagnosticDisablerDisablesInitialDiagnostics()
        {
            var testDiagnostic = LdValue.BuildObject().Add("testKey", "testValue").Build();
            var mockDiagnosticStore = MakeDiagnosticStore(new DiagnosticEvent(testDiagnostic),
                new DiagnosticEvent(testDiagnostic), new DiagnosticEvent(LdValue.Null));

            var mockDiagnosticDisabler = new Mock<IDiagnosticDisabler>(MockBehavior.Strict);
            mockDiagnosticDisabler.Setup(diagDisabler => diagDisabler.Disabled).Returns(true);

            var mockSender = MakeMockSender();
            var eventCapture = EventCapture.From(mockSender);
            var diagnosticCapture = EventCapture.DiagnosticsFrom(mockSender);

            using (var ep = MakeProcessor(_config, mockSender, mockDiagnosticStore.Object, mockDiagnosticDisabler.Object, null))
            {
            }
            mockDiagnosticStore.Verify(diagStore => diagStore.InitEvent, Times.Never());
            mockDiagnosticStore.Verify(diagStore => diagStore.PersistedUnsentEvent, Times.Never());
            Assert.Empty(diagnosticCapture.Events);
        }

        [Fact]
        public void DiagnosticDisablerEnabledInitialDiagnostics()
        {
            var expectedStats = LdValue.BuildObject().Add("stats", "testValue").Build();
            var expectedInit = LdValue.BuildObject().Add("init", "testValue").Build();
            var mockDiagnosticStore = MakeDiagnosticStore(new DiagnosticEvent(expectedStats),
                new DiagnosticEvent(expectedInit), new DiagnosticEvent(LdValue.Null));

            var mockDiagnosticDisabler = new Mock<IDiagnosticDisabler>(MockBehavior.Strict);
            mockDiagnosticDisabler.Setup(diagDisabler => diagDisabler.Disabled).Returns(false);

            var mockSender = MakeMockSender();
            var eventCapture = EventCapture.From(mockSender);
            var diagnosticCapture = EventCapture.DiagnosticsFrom(mockSender);
            var diagnosticCountdown = new CountdownEvent(1);

            using (var ep = MakeProcessor(_config, mockSender, mockDiagnosticStore.Object, mockDiagnosticDisabler.Object, diagnosticCountdown))
            {
                diagnosticCountdown.Wait();

                Assert.Equal(expectedStats, diagnosticCapture.EventsQueue.Take());
                Assert.Equal(expectedInit, diagnosticCapture.EventsQueue.Take());
            }
        }

        [Fact]
        public void ItCanQueueAMigrationOpEvent()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                ep.RecordMigrationOpEvent(new MigrationOpEvent
                {
                    Context = _context,
                    FlagKey = "flag-key",
                    Value = LdValue.Of("live"),
                    Default =  LdValue.Of("off"),
                    SamplingRatio = 1,
                    Invoked = new MigrationOpEvent.InvokedMeasurement
                    {
                        New = true
                    }
                });
                FlushAndWait(ep, captured);

                Assert.Collection(captured.Events, AssertMigrationEvent);
            }
        }

        [Fact]
        public void ItDoesNotQueueAMigrationOpEventWithASamplingRatioOfZero()
        {
            var mockSender = MakeMockSender();
            var captured = EventCapture.From(mockSender);

            using (var ep = MakeProcessor(_config, mockSender))
            {
                ep.RecordMigrationOpEvent(new MigrationOpEvent
                {
                    Context = _context,
                    FlagKey = "flag-key",
                    Value = LdValue.Of("live"),
                    Default =  LdValue.Of("off"),
                    SamplingRatio = 0,
                    Invoked = new MigrationOpEvent.InvokedMeasurement
                    {
                        New = true
                    }
                });

                Assert.True(ep.FlushAndWait(TimeSpan.Zero));
                captured.ExpectNoMorePayloads();
                Assert.Empty(captured.Events);
            }
        }

        private void AssertMigrationEvent(LdValue item)
        {
            // For most tests we just need to check that there is a migration event.
            // The output formatting test verify the contents of the events.
            Assert.Equal("migration_op", item.Get("kind").AsString);
        }


        private void CheckIdentifyEvent(LdValue t, UnixMillisecondTime timestamp, LdValue contextJson) =>
            AssertJsonEqual(
                LdValue.BuildObject().Set("kind", "identify").
                    Set("creationDate", timestamp.Value).
                    Set("context", contextJson).Build().ToJsonString(),
                t.ToJsonString());

        private void CheckIndexEvent(LdValue t)
        {
            Assert.Equal(LdValue.Of("index"), t.Get("kind"));
        }

        private void CheckIndexEvent(LdValue t, UnixMillisecondTime timestamp, LdValue contextJson) =>
            AssertJsonEqual(
                LdValue.BuildObject().Set("kind", "index").
                    Set("creationDate", timestamp.Value).
                    Set("context", contextJson).Build().ToJsonString(),
                t.ToJsonString());

        private void CheckFeatureEvent(LdValue t, TestFlagProperties f, TestEvalProperties e, LdValue userJson)
        {
            CheckFeatureOrDebugEvent("feature", t, f, e, userJson);
        }

        private void CheckDebugEvent(LdValue t, TestFlagProperties f, TestEvalProperties e,
            LdValue userJson)
        {
            CheckFeatureOrDebugEvent("debug", t, f, e, userJson);
        }

        private void CheckFeatureOrDebugEvent(string kind, LdValue t, TestFlagProperties f, TestEvalProperties e,
            LdValue userJson)
        {
            Assert.Equal(LdValue.Of(kind), t.Get("kind"));
            Assert.Equal(LdValue.Of(e.Timestamp.Value), t.Get("creationDate"));
            Assert.Equal(LdValue.Of(f.Key), t.Get("key"));
            Assert.Equal(LdValue.Of(f.Version), t.Get("version"));
            Assert.Equal(e.Variation.HasValue ? LdValue.Of(e.Variation.Value) : LdValue.Null, t.Get("variation"));
            Assert.Equal(e.Value, t.Get("value"));
            Assert.Equal(userJson, t.Get("context"));
            Assert.Equal(e.Reason.HasValue ?
                LdValue.Parse(LdJsonSerialization.SerializeObject(e.Reason.Value)) : LdValue.Null,
                t.Get("reason"));
        }

        private void CheckCustomEvent(LdValue t, TestCustomEventProperties e, LdValue contextJson)
        {
            Assert.Equal(LdValue.Of("custom"), t.Get("kind"));
            Assert.Equal(LdValue.Of(e.Key), t.Get("key"));
            Assert.Equal(e.Data, t.Get("data"));
            Assert.Equal(contextJson, t.Get("context"));
            Assert.Equal(e.MetricValue.HasValue ? LdValue.Of(e.MetricValue.Value) : LdValue.Null, t.Get("metricValue"));
        }

        private void CheckSummaryEvent(LdValue t)
        {
            Assert.Equal(LdValue.Of("summary"), t.Get("kind"));
        }

        private void CheckSummaryEventDetails(LdValue o, UnixMillisecondTime startDate, UnixMillisecondTime endDate, params Action<LdValue>[] flagChecks)
        {
            CheckSummaryEvent(o);
            Assert.Equal(LdValue.Of(startDate.Value), o.Get("startDate"));
            Assert.Equal(LdValue.Of(endDate.Value), o.Get("endDate"));
            var features = o.Get("features");
            Assert.Equal(flagChecks.Length, features.Count);
            foreach (var flagCheck in flagChecks)
            {
                flagCheck(features);
            }
        }

        private Action<LdValue> MustHaveFlagSummary(string flagKey, LdValue defaultVal, params Action<string, LdValue>[] counterChecks)
        {
            return o =>
            {
                var fo = o.Get(flagKey);
                if (fo.IsNull)
                {
                    Assert.True(false, "could not find flag '" + flagKey + "' in: " + fo.ToString());
                }
                LdValue cs = fo.Get("counters");
                Assert.True(defaultVal.Equals(fo.Get("default")),
                    "default should be " + defaultVal + " in " + fo);
                if (counterChecks.Length != cs.Count)
                {
                    Assert.True(false, "number of counters should be " + counterChecks.Length + " in " + fo + " for flag " + flagKey);
                }
                foreach (var counterCheck in counterChecks)
                {
                    counterCheck(flagKey, cs);
                }
            };
        }

        private Action<string, LdValue> MustHaveFlagSummaryCounter(LdValue value, int? variation, int? version, int count)
        {
            return (flagKey, items) =>
            {
                if (!items.AsList(LdValue.Convert.Json).Any(o =>
                {
                    return o.Get("value").Equals(value)
                        && o.Get("version").Equals(version.HasValue ? LdValue.Of(version.Value) : LdValue.Null)
                        && o.Get("variation").Equals(variation.HasValue ? LdValue.Of(variation.Value) : LdValue.Null)
                        && o.Get("count").Equals(LdValue.Of(count));
                }))
                {
                    Assert.True(false, "could not find counter for (" + value + ", " + version + ", " + variation + ", " + count
                        + ") in: " + items.ToString() + " for flag " + flagKey);
                }
            };
        }
    }

    class EventCapture
    {
        public readonly List<LdValue> Events = new List<LdValue>();
        public readonly BlockingCollection<LdValue> Payloads = new BlockingCollection<LdValue>();
        public readonly BlockingCollection<LdValue> EventsQueue = new BlockingCollection<LdValue>();

        public TimeSpan? Delay;

        public LdValue AwaitPayload(TimeSpan? timeout = null)
        {
            if (!Payloads.TryTake(out var p, timeout ?? TimeSpan.FromSeconds(5)))
            {
                throw new Exception("timed out waiting for event payload");
            }
            return p;
        }

        public void ExpectNoMorePayloads(TimeSpan? timeout = null)
        {
            if (Payloads.TryTake(out _, timeout ?? TimeSpan.FromMilliseconds(100)))
            {
                throw new Exception("received unexpected event payload");
            }
        }

        internal static EventCapture From(Mock<IEventSender> mockSender) =>
            From(mockSender, new EventSenderResult(DeliveryStatus.Succeeded, null));

        internal static EventCapture From(Mock<IEventSender> mockSender, EventSenderResult result) =>
            From(mockSender, EventDataKind.AnalyticsEvents, result);

        internal static EventCapture DiagnosticsFrom(Mock<IEventSender> mockSender) =>
            From(mockSender, EventDataKind.DiagnosticEvent, new EventSenderResult(DeliveryStatus.Succeeded, null));

        internal static EventCapture From(Mock<IEventSender> mockSender, EventDataKind forKind, EventSenderResult result) =>
            From(mockSender, forKind, () => result);

        // The result is read on each send, so a test can change the outcome part way through.
        internal static EventCapture From(Mock<IEventSender> mockSender, Func<EventSenderResult> result) =>
            From(mockSender, EventDataKind.AnalyticsEvents, result);

        internal static EventCapture From(Mock<IEventSender> mockSender, EventDataKind forKind, Func<EventSenderResult> result)
        {
            var ec = new EventCapture();
            mockSender.Setup(
                s => s.SendEventDataAsync(forKind, It.IsAny<byte[]>(), It.IsAny<int>())
            ).Callback<EventDataKind, byte[], int>((kind, data, count) =>
            {
                if (ec.Delay.HasValue)
                {
                    Thread.Sleep(ec.Delay.Value);
                }
                var parsed = TestUtil.TryParseJson(data);
                var events = kind == EventDataKind.DiagnosticEvent ? new List<LdValue> { parsed } :
                    parsed.AsList(LdValue.Convert.Json);
                ec.Events.AddRange(events);
                foreach (var e in events)
                {
                    ec.EventsQueue.Add(e);
                }
                ec.Payloads.Add(parsed);
            }).Returns(() => Task.FromResult(result()));
            return ec;
        }
    }

    class TestContextDeduplicator : IContextDeduplicator
    {
        private HashSet<string> _contextKeys = new HashSet<string>();
        private int _flushCount;
        public TimeSpan? FlushInterval => null;

        public int FlushCount => Volatile.Read(ref _flushCount);

        public void Flush()
        {
            _contextKeys.Clear();
            Interlocked.Increment(ref _flushCount);
        }

        public bool ProcessContext(in Context context)
        {
            if (!_contextKeys.Contains(context.FullyQualifiedKey))
            {
                _contextKeys.Add(context.FullyQualifiedKey);
                return true;
            }
            return false;
        }
    }
}
