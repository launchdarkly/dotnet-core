using System.Linq;
using System.Threading.Tasks;
using LaunchDarkly.Sdk.Server.Subsystems;
using LaunchDarkly.TestHelpers.HttpTest;
using Xunit;
using Xunit.Abstractions;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    public class FDv2PollingRequestorTest : BaseTest
    {
        private const string Etag = @"""abc123"""; // an entity tag must be quoted

        private const string UpToDateBody =
            @"{""events"":[{""event"":""server-intent"",""data"":{""payloads"":[{""id"":""p"",""target"":1,""intentCode"":""none"",""reason"":""up-to-date""}]}}]}";

        public FDv2PollingRequestorTest(ITestOutputHelper testOutput) : base(testOutput)
        {
        }

        private FDv2PollingRequestor MakeRequestor(HttpServer server) =>
            new FDv2PollingRequestor(ContextFrom(BasicConfig().Build()), server.Uri);

        [Fact]
        public async Task EntityTagIsSentWithTheNextRequest()
        {
            using (var server = HttpServer.Start(Handlers.Header("Etag", Etag).Then(Handlers.BodyJson(UpToDateBody))))
            using (var requestor = MakeRequestor(server))
            {
                await requestor.PollingRequestAsync(Selector.Empty);
                await requestor.PollingRequestAsync(Selector.Empty);

                Assert.Null(server.Recorder.RequireRequest().Headers.Get("If-None-Match"));
                Assert.Equal(Etag, server.Recorder.RequireRequest().Headers.Get("If-None-Match"));
            }
        }

        [Fact]
        public async Task EntityTagOfADiscardedResponseIsNotSent()
        {
            using (var server = HttpServer.Start(Handlers.Header("Etag", Etag).Then(Handlers.BodyJson(UpToDateBody))))
            using (var requestor = MakeRequestor(server))
            {
                // The source could not use the response, so the next request must get the whole response again
                // and not "not modified".
                await requestor.PollingRequestAsync(Selector.Empty);
                requestor.DiscardLastResponse();
                await requestor.PollingRequestAsync(Selector.Empty);

                Assert.Null(server.Recorder.RequireRequest().Headers.Get("If-None-Match"));
                Assert.Null(server.Recorder.RequireRequest().Headers.Get("If-None-Match"));
            }
        }

        [Fact]
        public async Task BodyThatCannotBeParsedThrowsWithTheHeadersAndItsEntityTagIsNotKept()
        {
            var handler = Handlers.Header("Etag", Etag).Then(Handlers.Header("x-ld-fd-fallback", "true"))
                .Then(Handlers.BodyJson("this is not JSON"));
            using (var server = HttpServer.Start(handler))
            using (var requestor = MakeRequestor(server))
            {
                var e = await Assert.ThrowsAsync<FDv2MalformedPollingResponseException>(
                    () => requestor.PollingRequestAsync(Selector.Empty));

                // The headers come with the failure, so that a directive in them is not lost.
                Assert.True(FDv2PollingDataSource.HasFDv1FallbackHeader(e.Headers));

                await Assert.ThrowsAsync<FDv2MalformedPollingResponseException>(
                    () => requestor.PollingRequestAsync(Selector.Empty));
                server.Recorder.RequireRequest();
                Assert.Null(server.Recorder.RequireRequest().Headers.Get("If-None-Match"));
            }
        }
    }
}
