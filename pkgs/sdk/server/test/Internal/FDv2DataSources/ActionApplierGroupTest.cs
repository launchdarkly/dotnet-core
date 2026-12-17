using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Internal.DataSources;
using LaunchDarkly.Sdk.Server.Subsystems;
using Xunit;
using Xunit.Abstractions;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    public class ActionApplierGroupTest : BaseTest
    {
        public ActionApplierGroupTest(ITestOutputHelper testOutput) : base(testOutput)
        {
        }

        [Fact]
        public void GroupOffersAStatusToItsMembersInOrderAndStopsOnceDisposed()
        {
            var seen = new List<string>();
            var group = new FDv2DataSource.ActionApplierGroup(new RecordingActionable(), TestLogger,
                g => new RecordingMember(g, "first", seen, moves: false),
                g => new RecordingMember(g, "second", seen, moves: true),
                g => new RecordingMember(g, "third", seen, moves: false));

            group.UpdateStatus(DataSourceState.Interrupted, null);
            group.UpdateStatus(DataSourceState.Valid, null);

            // The second member moved the composite, which disposed of the group before the third member saw the
            // status, and the group ignores every later status.
            Assert.Equal(new List<string> { "first", "second" }, seen);
        }

        [Fact]
        public void GroupOffersEachMemberAResetJustBeforeTheStatusItCameWith()
        {
            var seen = new List<string>();
            var group = new FDv2DataSource.ActionApplierGroup(new RecordingActionable(), TestLogger,
                g => new RecordingMember(g, "first", seen, moves: false),
                g => new RecordingMember(g, "second", seen, moves: false));

            group.UpdateStatus(DataSourceState.Interrupted, null, new StatusDetails { ResetThresholdMet = true });

            Assert.Equal(new List<string> { "first reset", "first", "second reset", "second" }, seen);
        }

        [Fact]
        public void MemberThatMovesTheCompositeStopsLaterMembersFromSeeingTheReset()
        {
            var seen = new List<string>();
            var group = new FDv2DataSource.ActionApplierGroup(new RecordingActionable(), TestLogger,
                g => new RecordingMember(g, "first", seen, moves: true),
                g => new RecordingMember(g, "second", seen, moves: false));

            group.UpdateStatus(DataSourceState.Interrupted, null, new StatusDetails { ResetThresholdMet = true });

            Assert.Equal(new List<string> { "first reset", "first" }, seen);
        }

        [Fact]
        public void GroupDoesNotActOnASimulatedStatus()
        {
            var actionable = new RecordingActionable();
            var group = FDv2DataSource.CreateSynchronizerApplierGroup(actionable, TestLogger,
                TimeSpan.FromHours(1), TimeSpan.FromHours(1));

            group.UpdateStatus(DataSourceState.Off, DataSourceStatus.ErrorInfo.FromHttpError(401, false),
                new StatusDetails { Simulated = true });
            Assert.Empty(actionable.Calls);

            // The same status from the data source itself parks it.
            group.UpdateStatus(DataSourceState.Off, DataSourceStatus.ErrorInfo.FromHttpError(401, false));
            Assert.Equal(new List<string> { "ParkCurrent", "DisposeCurrent", "GoToNext", "StartCurrent" },
                actionable.Calls);
        }

        [Fact]
        public void ReportedResetThresholdResetsTheParkCount()
        {
            var actionable = new RecordingActionable();
            var group = FDv2DataSource.CreateSynchronizerApplierGroup(actionable, TestLogger,
                TimeSpan.FromHours(1), TimeSpan.FromHours(1));

            group.UpdateStatus(DataSourceState.Valid, null);
            group.UpdateStatus(DataSourceState.Valid, null, new StatusDetails { ResetThresholdMet = true });

            Assert.Equal(new List<string> { "ResetCurrentParkCount" }, actionable.Calls);
        }

        [Fact]
        public void DirectiveDisposesTheGroupBeforeAnyOtherMemberActs()
        {
            var actionable = new RecordingActionable();
            var group = FDv2DataSource.CreateSynchronizerApplierGroup(actionable, TestLogger,
                TimeSpan.FromHours(1), TimeSpan.FromHours(1));

            var error = DataSourceStatus.ErrorInfo.FromHttpError(401, false);
            error.FDv1Fallback = true;
            group.UpdateStatus(DataSourceState.Off, error);
            group.UpdateStatus(DataSourceState.Off, DataSourceStatus.ErrorInfo.FromHttpError(401, false));

            Assert.Empty(actionable.Calls);
        }

        [Theory]
        [InlineData(DataSourceState.Interrupted)]
        [InlineData(DataSourceState.Valid)]
        public async Task InitializingStopsTheInterruptedFallbackAndTheRecovery(DataSourceState firstState)
        {
            var actionable = new RecordingActionable { IsAtFirstResult = false };
            var group = FDv2DataSource.CreateSynchronizerApplierGroup(actionable, TestLogger,
                TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));

            group.UpdateStatus(firstState, null);
            group.UpdateStatus(DataSourceState.Initializing, null);
            await Task.Delay(TimeSpan.FromMilliseconds(400));

            Assert.Empty(actionable.Calls);
        }

        [Fact]
        public async Task IdleWaitStartsWhenTheIdleDataSourceIsStarted()
        {
            var actionable = new RecordingActionable();
            var idleEntry = FDv2DataSource.CreateIdleEntryFactory(TestLogger)(TimeSpan.FromMilliseconds(50), false);
            var applier = idleEntry.ActionApplierFactory(actionable);

            // The idle entry is current, but its data source has not been started, so the wait has not begun.
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            Assert.Empty(actionable.Calls);

            // The idle data source reports that it is interrupted when it is started.
            applier.UpdateStatus(DataSourceState.Interrupted, null, default);

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (actionable.Calls.Count < 3 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
            Assert.Equal(new List<string> { "DisposeCurrent", "GoToNext", "StartCurrent" }, actionable.Calls);
        }

        [Fact]
        public async Task DisposingTheCompositeDisposesTheApplierGroup()
        {
            RecordingActionable recorder = null;
            ActionApplierFactory applierFactory = actionable =>
            {
                recorder = new RecordingActionable(actionable);
                return FDv2DataSource.CreateSynchronizerApplierGroup(recorder, TestLogger,
                    TimeSpan.FromMilliseconds(100), TimeSpan.FromHours(1));
            };
            var sourceStarted = new TaskCompletionSource<bool>();
            SourceFactory interruptedSource = sink => new StartActionDataSource(() =>
            {
                sink.UpdateStatus(DataSourceState.Interrupted, null);
                sourceStarted.TrySetResult(true);
            });
            var composite = new CompositeSource("synchronizers", new CapturingDataSourceUpdatesWithHeaders(),
                new List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                {
                    (interruptedSource, applierFactory, CompositeEntryKind.FDv2),
                    (interruptedSource, applierFactory, CompositeEntryKind.FDv2)
                }, TestLogger);

            _ = composite.Start();
            await sourceStarted.Task;
            composite.Dispose();

            // The interrupted fallback was armed, but disposing the composite disposed of the group, so the timer
            // never moves the composite.
            await Task.Delay(TimeSpan.FromMilliseconds(400));
            Assert.Empty(recorder.Calls);
        }

        [Fact]
        public async Task DisposingTheCompositeWhileATimerCallsIntoItDoesNotDeadlock()
        {
            var inCallback = new ManualResetEventSlim();
            var proceed = new ManualResetEventSlim();
            ActionApplierFactory applierFactory = actionable =>
                FDv2DataSource.CreateSynchronizerApplierGroup(
                    new RecordingActionable(actionable)
                    {
                        // The startup fallback calls this from its timer callback, while holding the group's lock.
                        BeforeHasOtherSource = () =>
                        {
                            inCallback.Set();
                            proceed.Wait(TimeSpan.FromSeconds(5));
                        }
                    },
                    TestLogger, TimeSpan.FromHours(1), TimeSpan.FromHours(1), () => false,
                    TimeSpan.FromMilliseconds(20));
            SourceFactory silentSource = sink => new StartActionDataSource(() => { });
            var composite = new CompositeSource("synchronizers", new CapturingDataSourceUpdatesWithHeaders(),
                new List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                {
                    (silentSource, applierFactory, CompositeEntryKind.FDv2)
                }, TestLogger);

            _ = composite.Start();
            Assert.True(inCallback.Wait(TimeSpan.FromSeconds(5)), "the startup fallback did not run");

            // The composite disposes of the source while the callback holds the group's lock and is about to
            // call into the composite. The composite must not hold its own lock while it disposes of the group.
            var disposeTask = Task.Run(() => composite.Dispose());
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            proceed.Set();

            var completed = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(completed == disposeTask, "disposing of the composite did not complete");
        }

        private sealed class RecordingMember : FDv2DataSource.ActionApplierGroupMember
        {
            private readonly string _name;
            private readonly List<string> _seen;
            private readonly bool _moves;

            public RecordingMember(FDv2DataSource.ActionApplierGroup group, string name, List<string> seen,
                bool moves) : base(group)
            {
                _name = name;
                _seen = seen;
                _moves = moves;
            }

            internal override void OnStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
            {
                _seen.Add(_name);
                if (_moves)
                {
                    Group.TryMove(actionable => actionable.GoToNext());
                }
            }

            internal override void OnResetThresholdMet()
            {
                _seen.Add(_name + " reset");
            }
        }

        private sealed class StartActionDataSource : IDataSource
        {
            private readonly Action _onStart;

            public StartActionDataSource(Action onStart)
            {
                _onStart = onStart;
            }

            public Task<bool> Start()
            {
                _onStart();
                return Task.FromResult(true);
            }

            public bool Initialized => false;

            public void Dispose()
            {
            }
        }

        // Records the calls the appliers make. When given an inner actionable, it also passes each call on.
        internal sealed class RecordingActionable : ICompositeSourceActionable
        {
            private readonly ICompositeSourceActionable _inner;
            private readonly object _lock = new object();
            private readonly List<string> _calls = new List<string>();

            public RecordingActionable(ICompositeSourceActionable inner = null)
            {
                _inner = inner;
            }

            public bool IsAtFirstResult { get; set; } = true;
            public bool HasOtherSourceResult { get; set; } = true;
            public Action BeforeHasOtherSource { get; set; }

            public List<string> Calls
            {
                get { lock (_lock) { return new List<string>(_calls); } }
            }

            private void Record(string name)
            {
                lock (_lock)
                {
                    _calls.Add(name);
                }
            }

            public Task<bool> StartCurrent()
            {
                Record(nameof(StartCurrent));
                return _inner?.StartCurrent() ?? Task.FromResult(true);
            }

            public void DisposeCurrent()
            {
                Record(nameof(DisposeCurrent));
                _inner?.DisposeCurrent();
            }

            public void GoToNext()
            {
                Record(nameof(GoToNext));
                _inner?.GoToNext();
            }

            public void GoToFirst()
            {
                Record(nameof(GoToFirst));
                _inner?.GoToFirst();
            }

            public bool IsAtFirst() => _inner?.IsAtFirst() ?? IsAtFirstResult;

            public bool HasOtherSource()
            {
                BeforeHasOtherSource?.Invoke();
                return _inner?.HasOtherSource() ?? HasOtherSourceResult;
            }

            public void BlockCurrent()
            {
                Record(nameof(BlockCurrent));
                _inner?.BlockCurrent();
            }

            public void BlockAll(Predicate<CompositeEntryKind> kindMatches)
            {
                Record(nameof(BlockAll));
                _inner?.BlockAll(kindMatches);
            }

            public bool HasMorePreferredEligibleResult { get; set; } = true;

            public void ParkCurrent(DataSourceStatus.ErrorInfo? error)
            {
                Record(nameof(ParkCurrent));
                _inner?.ParkCurrent(error);
            }

            public void ResetCurrentParkCount()
            {
                Record(nameof(ResetCurrentParkCount));
                _inner?.ResetCurrentParkCount();
            }

            public bool HasMorePreferredEligible() => _inner?.HasMorePreferredEligible() ?? HasMorePreferredEligibleResult;

            public TimeSpan? TimeUntilEarliestUnpark() => _inner?.TimeUntilEarliestUnpark();
        }
    }
}
