using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Server.Subsystems;
using Xunit;

using static LaunchDarkly.Sdk.Server.Subsystems.DataStoreTypes;

namespace LaunchDarkly.Sdk.Server.Integrations
{
    public class DynamoDBHelpersTest
    {
        private sealed class FakeAmazonDynamoDBClient : AmazonDynamoDBClient
        {
            public Func<BatchWriteItemRequest, BatchWriteItemResponse> OnBatchWrite { get; set; }
            public List<BatchWriteItemRequest> BatchWriteRequests { get; } = new List<BatchWriteItemRequest>();
            public List<PutItemRequest> PutItemRequests { get; } = new List<PutItemRequest>();
            public List<string> CallOrder { get; } = new List<string>();

            public FakeAmazonDynamoDBClient()
                : base(new BasicAWSCredentials("fake", "fake"), new AmazonDynamoDBConfig { ServiceURL = "http://localhost:8000" })
            {
            }

            public override Task<BatchWriteItemResponse> BatchWriteItemAsync(
                BatchWriteItemRequest request,
                CancellationToken cancellationToken = default)
            {
                BatchWriteRequests.Add(request);
                CallOrder.Add("BatchWriteItem");
                var resp = OnBatchWrite != null ? OnBatchWrite(request) : new BatchWriteItemResponse();
                return Task.FromResult(resp);
            }

            public override Task<PutItemResponse> PutItemAsync(
                PutItemRequest request,
                CancellationToken cancellationToken = default)
            {
                PutItemRequests.Add(request);
                CallOrder.Add("PutItem");
                return Task.FromResult(new PutItemResponse());
            }

            public override Task<QueryResponse> QueryAsync(
                QueryRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(new QueryResponse
                {
                    Items = new List<Dictionary<string, AttributeValue>>()
                });
            }
        }

        private static List<WriteRequest> MakeWriteRequests(int count)
        {
            var list = new List<WriteRequest>(count);
            for (int i = 0; i < count; i++)
            {
                list.Add(new WriteRequest(new PutRequest(new Dictionary<string, AttributeValue>
                {
                    { DynamoDB.DataStorePartitionKey, new AttributeValue("features") },
                    { DynamoDB.DataStoreSortKey, new AttributeValue("flag-" + i) }
                })));
            }
            return list;
        }

        [Fact]
        public async Task BatchWriteRequestsThrowsOnUnprocessedItems()
        {
            using (var client = new FakeAmazonDynamoDBClient())
            {
                client.OnBatchWrite = req => new BatchWriteItemResponse
                {
                    UnprocessedItems = new Dictionary<string, List<WriteRequest>>
                    {
                        { "test-table", new List<WriteRequest> { req.RequestItems["test-table"][0] } }
                    }
                };

                var requests = MakeWriteRequests(30);
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => DynamoDBHelpers.BatchWriteRequestsAsync(client, "test-table", requests));

                Assert.Contains("unprocessed", ex.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Single(client.BatchWriteRequests);
            }
        }

        [Fact]
        public async Task BatchWriteRequestsSucceedsWhenNoUnprocessedItems()
        {
            using (var client = new FakeAmazonDynamoDBClient())
            {
                client.OnBatchWrite = _ => new BatchWriteItemResponse
                {
                    UnprocessedItems = new Dictionary<string, List<WriteRequest>>()
                };

                var requests = MakeWriteRequests(30);
                await DynamoDBHelpers.BatchWriteRequestsAsync(client, "test-table", requests);

                Assert.Equal(2, client.BatchWriteRequests.Count);
                Assert.Equal(25, client.BatchWriteRequests[0].RequestItems["test-table"].Count);
                Assert.Equal(5, client.BatchWriteRequests[1].RequestItems["test-table"].Count);
            }
        }

        [Fact]
        public async Task InitAsyncDoesNotWriteInitedKeyWhenBatchWriteHasUnprocessedItems()
        {
            using (var client = new FakeAmazonDynamoDBClient())
            {
                client.OnBatchWrite = req => new BatchWriteItemResponse
                {
                    UnprocessedItems = new Dictionary<string, List<WriteRequest>>
                    {
                        { "test-table", new List<WriteRequest> { req.RequestItems["test-table"][0] } }
                    }
                };

                var store = new DynamoDBDataStoreImpl(client, true, "test-table", "", Logs.None.Logger(""));
                var allData = new FullDataSet<SerializedItemDescriptor>(new[]
                {
                    new KeyValuePair<DataKind, KeyedItems<SerializedItemDescriptor>>(
                        DataModel.Features,
                        new KeyedItems<SerializedItemDescriptor>(new[]
                        {
                            new KeyValuePair<string, SerializedItemDescriptor>(
                                "flag-1",
                                new SerializedItemDescriptor(1, false, "{\"key\":\"flag-1\"}"))
                        }))
                });

                await Assert.ThrowsAsync<InvalidOperationException>(() => store.InitAsync(allData));

                Assert.Empty(client.PutItemRequests);
                foreach (var batch in client.BatchWriteRequests)
                {
                    foreach (var write in batch.RequestItems["test-table"])
                    {
                        if (write.PutRequest != null &&
                            write.PutRequest.Item.TryGetValue(DynamoDB.DataStorePartitionKey, out var pk))
                        {
                            Assert.NotEqual("$inited", pk.S);
                        }
                    }
                }
            }
        }

        [Fact]
        public async Task InitAsyncWritesInitedKeyAfterBatchWriteSucceeds()
        {
            using (var client = new FakeAmazonDynamoDBClient())
            {
                client.OnBatchWrite = _ => new BatchWriteItemResponse
                {
                    UnprocessedItems = new Dictionary<string, List<WriteRequest>>()
                };

                var store = new DynamoDBDataStoreImpl(client, true, "test-table", "", Logs.None.Logger(""));
                var allData = new FullDataSet<SerializedItemDescriptor>(new[]
                {
                    new KeyValuePair<DataKind, KeyedItems<SerializedItemDescriptor>>(
                        DataModel.Features,
                        new KeyedItems<SerializedItemDescriptor>(new[]
                        {
                            new KeyValuePair<string, SerializedItemDescriptor>(
                                "flag-1",
                                new SerializedItemDescriptor(1, false, "{\"key\":\"flag-1\"}"))
                        }))
                });

                await store.InitAsync(allData);

                Assert.Equal(new[] { "BatchWriteItem", "PutItem" }, client.CallOrder);
                Assert.Single(client.PutItemRequests);
                Assert.Equal("$inited", client.PutItemRequests[0].Item[DynamoDB.DataStorePartitionKey].S);
                Assert.Equal("$inited", client.PutItemRequests[0].Item[DynamoDB.DataStoreSortKey].S);
            }
        }
    }
}
