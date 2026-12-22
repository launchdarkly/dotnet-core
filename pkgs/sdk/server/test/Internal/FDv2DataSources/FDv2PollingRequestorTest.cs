using System;
using System.Text.Json;
using System.Threading.Tasks;
using LaunchDarkly.Sdk.Server.Subsystems;
using LaunchDarkly.TestHelpers.HttpTest;
using Xunit;
using Xunit.Abstractions;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    public class FDv2PollingRequestorTest : BaseTest
    {
        public FDv2PollingRequestorTest(ITestOutputHelper testOutput) : base(testOutput) { }

        [Fact]
        public async Task EtagIsNotStoredIfResponseCannotBeParsed()
        {
            var etag = @"""abc123"""; // note that etag strings must be quoted
            var responses = Handlers.SequentialWithLastRepeating(
                Handlers.Header("Etag", etag).Then(Handlers.BodyJson("{not valid json")),
                Handlers.BodyJson(@"{""events"":[]}")
                );

            using (var server = HttpServer.Start(responses))
            {
                var context = ContextFrom(BasicConfig().Build());
                using (var requestor = new FDv2PollingRequestor(context, server.Uri))
                {
                    await Assert.ThrowsAnyAsync<JsonException>(() => requestor.PollingRequestAsync(Selector.Empty));
                    var result = await requestor.PollingRequestAsync(Selector.Empty);
                    Assert.NotNull(result);

                    var req1 = server.Recorder.RequireRequest();
                    var req2 = server.Recorder.RequireRequest();
                    Assert.Null(req1.Headers.Get("If-None-Match"));
                    // The first response was not applied, so its etag must not be sent back; otherwise the
                    // server could answer 304 and the SDK would never receive the data.
                    Assert.Null(req2.Headers.Get("If-None-Match"));
                }
            }
        }
    }
}
