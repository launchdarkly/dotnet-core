using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using LaunchDarkly.Sdk.Server.Integrations;
using LaunchDarkly.Sdk.Server.Interfaces;
using Xunit;
using Xunit.Abstractions;

namespace LaunchDarkly.Sdk.Server.Internal.DataSystem
{
    public class FDv2DataSystemTestDataTest : BaseTest
    {
        private static readonly Context User = Context.New("user");

        public FDv2DataSystemTestDataTest(ITestOutputHelper testOutput) : base(testOutput)
        {
        }

        public static TheoryData<DataSourceState, DataSourceStatus.ErrorInfo?> SimulatedFailures =>
            new TheoryData<DataSourceState, DataSourceStatus.ErrorInfo?>
            {
                { DataSourceState.Off, null },
                { DataSourceState.Off, DataSourceStatus.ErrorInfo.FromHttpError(401, false) },
                { DataSourceState.Interrupted, DataSourceStatus.ErrorInfo.FromHttpError(401, false) },
                { DataSourceState.Interrupted, DataSourceStatus.ErrorInfo.FromHttpError(503, true) }
            };

        [Theory]
        [MemberData(nameof(SimulatedFailures))]
        public void TestDataStillDeliversUpdatesAfterASimulatedFailure(DataSourceState state,
            DataSourceStatus.ErrorInfo? error)
        {
            var testData = TestData.DataSource();
            testData.Update(testData.Flag("flag").BooleanFlag().VariationForAll(true));
            var config = BasicConfig()
                .DataSystem(Components.DataSystem().Custom().Synchronizers(testData))
                .StartWaitTime(TimeSpan.FromSeconds(5))
                .Build();

            using (var client = new LdClient(config))
            {
                Assert.True(client.BoolVariation("flag", User, false));

                // The application sees the simulated status. The data system reports a synchronizer that is
                // off as interrupted. The statuses are collected as they change, and not read afterwards: the
                // test data source reports that it is valid as the last step of starting, and that can
                // arrive after the client is ready.
                var statuses = new ConcurrentQueue<DataSourceStatus>();
                client.DataSourceStatusProvider.StatusChanged += (sender, status) => statuses.Enqueue(status);
                testData.UpdateStatus(state, error);

                bool SimulatedStatusSeen() => statuses.Any(status =>
                    status.State == DataSourceState.Interrupted &&
                    status.LastError?.StatusCode == error?.StatusCode);

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!SimulatedStatusSeen() && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(20);
                }
                Assert.True(SimulatedStatusSeen(), "the application did not see the simulated status");

                testData.Update(testData.Flag("flag").BooleanFlag().VariationForAll(false));

                deadline = DateTime.UtcNow.AddSeconds(5);
                while (client.BoolVariation("flag", User, true) && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(20);
                }
                Assert.False(client.BoolVariation("flag", User, true),
                    "the update made after the simulated failure was not delivered");
            }
        }
    }
}
