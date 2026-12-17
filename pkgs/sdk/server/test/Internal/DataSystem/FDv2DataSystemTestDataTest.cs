using System;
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
                // off as interrupted.
                testData.UpdateStatus(state, error);
                var status = client.DataSourceStatusProvider.Status;
                Assert.Equal(DataSourceState.Interrupted, status.State);
                Assert.Equal(error?.StatusCode, status.LastError?.StatusCode);

                testData.Update(testData.Flag("flag").BooleanFlag().VariationForAll(false));

                var deadline = DateTime.UtcNow.AddSeconds(5);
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
