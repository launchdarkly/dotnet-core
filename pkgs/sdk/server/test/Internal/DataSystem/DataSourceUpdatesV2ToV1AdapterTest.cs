using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Internal.DataSources;
using LaunchDarkly.Sdk.Server.Internal.FDv2DataSources;
using LaunchDarkly.Sdk.Server.Subsystems;
using Xunit;
using static LaunchDarkly.Sdk.Server.Subsystems.DataStoreTypes;
using static LaunchDarkly.Sdk.Server.Internal.DataStores.DataStoreTestTypes;

namespace LaunchDarkly.Sdk.Server.Internal.DataSystem
{
    public class DataSourceUpdatesV2ToV1AdapterTest
    {
        private readonly CapturingDataSourceUpdatesWithHeaders _sink = new CapturingDataSourceUpdatesWithHeaders();

        private static FullDataSet<ItemDescriptor> MakeDataSet() =>
            new TestDataBuilder().Add(TestDataKind, "key1", 1, new TestItem("item1")).Build();

        [Fact]
        public void SuccessfulInitReportsValid()
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink);

            Assert.True(adapter.Init(MakeDataSet()));

            Assert.Equal(DataSourceState.Valid, _sink.StatusUpdates.ExpectValue().State);
        }

        private sealed class RecordingActionable : ICompositeSourceActionable
        {
            public volatile bool FellBack;
            public Task<bool> StartCurrent() => Task.FromResult(true);
            public void DisposeCurrent() { }
            public void GoToNext() => FellBack = true;
            public void GoToFirst() { }
            public bool IsAtFirst() => false;
            public bool HasOtherSource() => true;
            public void BlockCurrent() { }
            public void BlockAll(Predicate<CompositeEntryKind> kindMatches) { }
        }

        [Fact]
        public async Task SuccessfulInitAfterAFailureCancelsThePendingFallback()
        {
            // An FDv1 source, such as the FDv1 fallback poller, reports a failure and then loads data on its next
            // attempt. The data system's applier sees only what reaches it through the adapter, so the valid status
            // that the adapter reports for the load is what stops the fallback that the failure started.
            var actionable = new RecordingActionable();
            var applier = new FDv2DataSource.ActionApplierTimedFallbackAndRecovery(actionable, Logs.None.Logger(""),
                TimeSpan.FromMilliseconds(200), TimeSpan.FromMinutes(10));
            var adapter = new DataSourceUpdatesV2ToV1Adapter(
                new ObservableDataSourceUpdates(_sink, new IDataSourceObserver[] { applier }));

            adapter.UpdateStatus(DataSourceState.Interrupted, null);
            Assert.True(adapter.Init(MakeDataSet()));

            await Task.Delay(TimeSpan.FromMilliseconds(600));
            Assert.False(actionable.FellBack, "the source fell back although it loaded data after the failure");
        }

        [Fact]
        public void InitThatTheStoreRejectsReportsNoStatus()
        {
            _sink.AppliesShouldFail = 1;
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink);

            Assert.False(adapter.Init(MakeDataSet()));

            _sink.StatusUpdates.ExpectNoValue();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void InitCreatesFullChangeSetWithTheSourceFlag(bool shouldPersist)
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink, shouldPersist);

            adapter.Init(MakeDataSet());

            var changeSet = _sink.Applies.ExpectValue();
            Assert.Equal(ChangeSetType.Full, changeSet.Type);
            Assert.Equal(shouldPersist, changeSet.ShouldPersist);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void InitWithHeadersCreatesFullChangeSetWithTheSourceFlag(bool shouldPersist)
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink, shouldPersist);

            adapter.InitWithHeaders(MakeDataSet(), new List<KeyValuePair<string, IEnumerable<string>>>());

            var changeSet = _sink.Applies.ExpectValue();
            Assert.Equal(ChangeSetType.Full, changeSet.Type);
            Assert.Equal(shouldPersist, changeSet.ShouldPersist);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void UpsertCreatesPartialChangeSetWithTheSourceFlag(bool shouldPersist)
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink, shouldPersist);

            adapter.Upsert(TestDataKind, "key1", new ItemDescriptor(2, new TestItem("item1")));

            var changeSet = _sink.Applies.ExpectValue();
            Assert.Equal(ChangeSetType.Partial, changeSet.Type);
            Assert.Equal(shouldPersist, changeSet.ShouldPersist);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void InitWithDataSetNotToBePersistedCreatesChangeSetNotToBePersisted(bool sourceShouldPersist)
        {
            // For example, a file data source whose configurer is wrapped by another configurer.
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink, sourceShouldPersist);

            adapter.Init(new FullDataSet<ItemDescriptor>(MakeDataSet().Data, false));

            Assert.False(_sink.Applies.ExpectValue().ShouldPersist);
        }

        [Fact]
        public void UpsertAfterDataSetNotToBePersistedIsNotToBePersisted()
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink, true);

            adapter.Init(new FullDataSet<ItemDescriptor>(MakeDataSet().Data, false));
            adapter.Upsert(TestDataKind, "key1", new ItemDescriptor(2, new TestItem("item1")));

            Assert.False(_sink.Applies.ExpectValue().ShouldPersist);
            Assert.False(_sink.Applies.ExpectValue().ShouldPersist);
        }

        [Fact]
        public void UpsertAfterDataSetToBePersistedAgainIsToBePersisted()
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink, true);

            adapter.Init(new FullDataSet<ItemDescriptor>(MakeDataSet().Data, false));
            adapter.Init(MakeDataSet());
            adapter.Upsert(TestDataKind, "key1", new ItemDescriptor(2, new TestItem("item1")));

            Assert.False(_sink.Applies.ExpectValue().ShouldPersist);
            Assert.True(_sink.Applies.ExpectValue().ShouldPersist);
            Assert.True(_sink.Applies.ExpectValue().ShouldPersist);
        }

        [Fact]
        public void FlagDefaultsToPersist()
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink);

            adapter.Init(MakeDataSet());
            adapter.Upsert(TestDataKind, "key1", new ItemDescriptor(2, new TestItem("item1")));

            Assert.True(_sink.Applies.ExpectValue().ShouldPersist);
            Assert.True(_sink.Applies.ExpectValue().ShouldPersist);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ApplyPassesChangeSetThroughWithItsOwnFlag(bool changeSetShouldPersist)
        {
            // An FDv2 source applies its change sets directly; the adapter does not change their flag.
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink, !changeSetShouldPersist);
            var data = ImmutableList.Create(new KeyValuePair<DataKind, KeyedItems<ItemDescriptor>>(
                TestDataKind, KeyedItems<ItemDescriptor>.Empty()));

            adapter.Apply(new ChangeSet<ItemDescriptor>(ChangeSetType.Full, Selector.Make(1, "state1"), data, null,
                shouldPersist: changeSetShouldPersist));

            Assert.Equal(changeSetShouldPersist, _sink.Applies.ExpectValue().ShouldPersist);
        }
    }
}
