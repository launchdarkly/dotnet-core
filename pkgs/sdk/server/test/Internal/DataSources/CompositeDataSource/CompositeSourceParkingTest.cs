using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Internal.FDv2DataSources;
using LaunchDarkly.Sdk.Server.Subsystems;
using Xunit;
using Xunit.Abstractions;
using static LaunchDarkly.Sdk.Server.Subsystems.DataStoreTypes;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    public class CompositeSourceParkingTest : BaseTest
    {
        public CompositeSourceParkingTest(ITestOutputHelper testOutput) : base(testOutput)
        {
        }

        private static ParkPolicy MakePolicy(TimeSpan parkDelay, TimeSpan failoverDelay) =>
            new ParkPolicy(parkDelay, TimeSpan.FromHours(1), failoverDelay, jitter: delay => delay);

        [Fact]
        public void ParkDelayDoublesUpToTheMaximum()
        {
            var policy = new ParkPolicy(TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), TimeSpan.FromSeconds(1),
                jitter: delay => delay);

            Assert.Equal(TimeSpan.FromMinutes(5), policy.ParkDelay(1));
            Assert.Equal(TimeSpan.FromMinutes(10), policy.ParkDelay(2));
            Assert.Equal(TimeSpan.FromMinutes(20), policy.ParkDelay(3));
            Assert.Equal(TimeSpan.FromMinutes(40), policy.ParkDelay(4));
            Assert.Equal(TimeSpan.FromHours(1), policy.ParkDelay(5));
            Assert.Equal(TimeSpan.FromHours(1), policy.ParkDelay(1000));
            Assert.Equal(TimeSpan.FromHours(1), policy.ParkDelay(int.MaxValue));
        }

        [Fact]
        public void JitterShortensADelayByUpToHalf()
        {
            var policy = ParkPolicy.Default;
            for (var i = 0; i < 1000; i++)
            {
                var delay = policy.ParkDelay(1);
                Assert.InRange(delay, TimeSpan.FromMinutes(2.5), TimeSpan.FromMinutes(5));
                var failover = policy.NextFailoverDelay();
                Assert.InRange(failover, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1));
            }
        }

        [Fact]
        public async Task ParkedEntryIsSkippedAndTheNextOneStartsAfterTheFailoverDelay()
        {
            var failoverDelay = TimeSpan.FromMilliseconds(100);
            var builds = new BuildRecorder();
            var composite = new CompositeSource("synchronizers", new CapturingDataSourceUpdatesWithHeaders(),
                new List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                {
                    (builds.Factory("a", DataSourceState.Off), ParkOnOff, CompositeEntryKind.FDv2),
                    (builds.Factory("b", DataSourceState.Valid), ParkOnOff, CompositeEntryKind.FDv2)
                }, TestLogger, parkPolicy: MakePolicy(TimeSpan.FromHours(1), failoverDelay),
                idleEntryFactory: FDv2DataSource.CreateIdleEntryFactory(TestLogger));

            _ = composite.Start();
            var b = await builds.WaitFor("b");

            Assert.Equal(new List<string> { "a", "b" }, builds.Names);
            Assert.True(b - builds.TimeOf("a") >= failoverDelay - TimeSpan.FromMilliseconds(20),
                "the next entry started before the failover delay ended");

            // The first entry is parked, so it is not eligible while the second one runs.
            Assert.False(composite.HasMorePreferredEligible());
            Assert.False(composite.HasOtherSource());
            Assert.NotNull(composite.TimeUntilEarliestUnpark());

            composite.Dispose();
        }

        [Fact]
        public async Task OnlyEntryIsParkedThenStartedAgainWhenItsParkEnds()
        {
            var parkDelay = TimeSpan.FromMilliseconds(300);
            var builds = new BuildRecorder();
            var composite = new CompositeSource("synchronizers", new CapturingDataSourceUpdatesWithHeaders(),
                new List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                {
                    (builds.Factory("a", DataSourceState.Off, DataSourceState.Valid), ParkOnOff, CompositeEntryKind.FDv2)
                }, TestLogger, parkPolicy: MakePolicy(parkDelay, TimeSpan.FromMilliseconds(20)),
                idleEntryFactory: FDv2DataSource.CreateIdleEntryFactory(TestLogger));

            _ = composite.Start();
            await builds.WaitFor("a", count: 2);

            var times = builds.TimesOf("a");
            Assert.True(times[1] - times[0] >= parkDelay - TimeSpan.FromMilliseconds(20),
                "the entry was started again before its park ended");
            AssertLogMessageRegex(true, LogLevel.Warn, ".*every data source is backing off.*");

            composite.Dispose();
        }

        [Fact]
        public void CompositeWithAnIdleEntryButNothingParkedIsExhausted()
        {
            var sink = new CapturingDataSourceUpdatesWithHeaders();
            var builds = new BuildRecorder();
            ActionApplierFactory blockOnOff = actionable => new StatusApplier(DataSourceState.Off, () =>
            {
                actionable.BlockCurrent();
                actionable.DisposeCurrent();
                actionable.GoToNext();
                actionable.StartCurrent();
            });
            var composite = new CompositeSource("synchronizers", sink,
                new List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                {
                    (builds.Factory("a", DataSourceState.Off), blockOnOff, CompositeEntryKind.FDv2)
                }, TestLogger, parkPolicy: MakePolicy(TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(20)),
                idleEntryFactory: FDv2DataSource.CreateIdleEntryFactory(TestLogger));

            _ = composite.Start();

            // The list is empty, so there is no park to wait for, and the composite is exhausted as it would be
            // without an idle entry.
            var status = sink.StatusUpdates.ExpectValue();
            while (status.State != DataSourceState.Off)
            {
                status = sink.StatusUpdates.ExpectValue();
            }
            Assert.Contains("exhausted", status.LastError?.Message);
        }

        [Fact]
        public async Task FactoryThatThrowsIsParkedAndTheCompositeMovesOn()
        {
            var appliersCreated = 0;
            var builds = new BuildRecorder();
            SourceFactory throwingFactory = sink => throw new InvalidOperationException("the factory failed");
            var composite = new CompositeSource("synchronizers", new CapturingDataSourceUpdatesWithHeaders(),
                new List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                {
                    (throwingFactory, a => { Interlocked.Increment(ref appliersCreated); return ParkOnOff(a); },
                        CompositeEntryKind.FDv2),
                    (builds.Factory("b", DataSourceState.Valid), ParkOnOff, CompositeEntryKind.FDv2)
                }, TestLogger, parkPolicy: MakePolicy(TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(20)),
                idleEntryFactory: FDv2DataSource.CreateIdleEntryFactory(TestLogger));

            _ = composite.Start();
            await builds.WaitFor("b");

            Assert.Equal(0, Volatile.Read(ref appliersCreated));
            Assert.False(composite.HasMorePreferredEligible());
            AssertLogMessageRegex(true, LogLevel.Warn, ".*failed to be created is backing off.*");

            composite.Dispose();
        }

        [Fact]
        public async Task DisposingTheCompositeWhileIdleCancelsTheWait()
        {
            var parkDelay = TimeSpan.FromSeconds(2);
            var builds = new BuildRecorder();
            var composite = new CompositeSource("synchronizers", new CapturingDataSourceUpdatesWithHeaders(),
                new List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                {
                    (builds.Factory("a", DataSourceState.Off, DataSourceState.Valid), ParkOnOff, CompositeEntryKind.FDv2)
                }, TestLogger, parkPolicy: MakePolicy(parkDelay, TimeSpan.FromMilliseconds(20)),
                idleEntryFactory: FDv2DataSource.CreateIdleEntryFactory(TestLogger));

            _ = composite.Start();

            // The pause lets the short delay after the park end, so that the composite is waiting for the park
            // itself to end when it is disposed.
            await DisposeAfterAParkThenWait(composite, TimeSpan.FromMilliseconds(200),
                parkDelay + TimeSpan.FromMilliseconds(300));

            Assert.Single(builds.TimesOf("a"));
        }

        [Fact]
        public async Task DisposingTheCompositeDuringTheDelayAfterAParkStartsNothing()
        {
            var failoverDelay = TimeSpan.FromSeconds(2);
            var builds = new BuildRecorder();
            var composite = new CompositeSource("synchronizers", new CapturingDataSourceUpdatesWithHeaders(),
                new List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                {
                    (builds.Factory("a", DataSourceState.Off), ParkOnOff, CompositeEntryKind.FDv2),
                    (builds.Factory("b", DataSourceState.Valid), ParkOnOff, CompositeEntryKind.FDv2)
                }, TestLogger, parkPolicy: MakePolicy(TimeSpan.FromHours(1), failoverDelay),
                idleEntryFactory: FDv2DataSource.CreateIdleEntryFactory(TestLogger));

            _ = composite.Start();
            await DisposeAfterAParkThenWait(composite, TimeSpan.Zero, failoverDelay + TimeSpan.FromMilliseconds(300));

            Assert.Equal(new List<string> { "a" }, builds.Names);
        }

        // Disposes of the composite once it has parked an entry and the pause has passed, and then waits.
        //
        // This runs apart from the test method. The test runner resumes a test method on one of a few threads
        // of its own, which other tests can hold for seconds on a busy machine, and by then the composite's
        // wait would be over.
        private static Task DisposeAfterAParkThenWait(CompositeSource composite, TimeSpan pause, TimeSpan wait) =>
            Task.Run(async () =>
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!composite.TimeUntilEarliestUnpark().HasValue)
                {
                    if (DateTime.UtcNow >= deadline)
                    {
                        throw new Exception("timed out waiting for an entry to be parked");
                    }
                    await Task.Delay(5);
                }

                await Task.Delay(pause);
                composite.Dispose();
                await Task.Delay(wait);
            });

        // Parks the current entry and moves on when its source reports Off.
        private static IDataSourceObserver ParkOnOff(ICompositeSourceActionable actionable) =>
            new StatusApplier(DataSourceState.Off, () =>
            {
                actionable.ParkCurrent(null);
                actionable.DisposeCurrent();
                actionable.GoToNext();
                actionable.StartCurrent();
            });

        private sealed class StatusApplier : IDataSourceObserver
        {
            private readonly DataSourceState _state;
            private readonly Action _action;
            private int _acted;

            public StatusApplier(DataSourceState state, Action action)
            {
                _state = state;
                _action = action;
            }

            public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError,
                StatusDetails details)
            {
                if (newState == _state && Interlocked.Exchange(ref _acted, 1) == 0)
                {
                    _action();
                }
            }

            public void Apply(ChangeSet<ItemDescriptor> changeSet)
            {
            }
        }

        // Creates data sources that report a status when started, and records when each one was created.
        private sealed class BuildRecorder
        {
            private readonly object _lock = new object();
            private readonly List<(string Name, TimeSpan Time)> _builds = new List<(string, TimeSpan)>();
            private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

            public List<string> Names
            {
                get { lock (_lock) { return _builds.ConvertAll(b => b.Name); } }
            }

            public List<TimeSpan> TimesOf(string name)
            {
                lock (_lock)
                {
                    return _builds.FindAll(b => b.Name == name).ConvertAll(b => b.Time);
                }
            }

            public TimeSpan TimeOf(string name) => TimesOf(name)[0];

            // Each data source built from the factory reports the next state in the list when started.
            public SourceFactory Factory(string name, params DataSourceState[] statesPerBuild)
            {
                var builds = 0;
                return sink =>
                {
                    var state = statesPerBuild[Math.Min(builds, statesPerBuild.Length - 1)];
                    builds++;
                    lock (_lock)
                    {
                        _builds.Add((name, _clock.Elapsed));
                    }
                    return new ReportingDataSource(sink, state);
                };
            }

            public async Task<TimeSpan> WaitFor(string name, int count = 1)
            {
                // The builds are looked at before the clock, so that a caller that resumes after the deadline
                // still sees a build that happened in time.
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (true)
                {
                    var times = TimesOf(name);
                    if (times.Count >= count)
                    {
                        return times[count - 1];
                    }
                    if (DateTime.UtcNow >= deadline)
                    {
                        break;
                    }
                    await Task.Delay(10);
                }
                throw new Exception("timed out waiting for " + name + " to be created " + count + " times");
            }
        }

        private sealed class ReportingDataSource : IDataSource
        {
            private readonly IDataSourceUpdatesV2 _sink;
            private readonly DataSourceState _state;

            public ReportingDataSource(IDataSourceUpdatesV2 sink, DataSourceState state)
            {
                _sink = sink;
                _state = state;
            }

            public Task<bool> Start()
            {
                _ = Task.Run(() => _sink.UpdateStatus(_state, null));
                return Task.FromResult(true);
            }

            public bool Initialized => false;

            public void Dispose()
            {
            }
        }
    }
}
