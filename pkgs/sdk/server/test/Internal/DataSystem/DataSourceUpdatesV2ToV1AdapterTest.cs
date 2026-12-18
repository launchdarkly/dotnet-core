using System.Collections.Generic;
using System.Collections.Immutable;
using LaunchDarkly.Sdk.Server.Interfaces;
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

        [Fact]
        public void SecondSuccessInARowReportsTheResetThreshold()
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink);

            adapter.Init(MakeDataSet());
            adapter.UpdateStatus(DataSourceState.Valid, null);
            adapter.UpdateStatus(DataSourceState.Valid, null);

            Assert.Equal(new[] { false, true, false }, ResetFlags());
        }

        [Fact]
        public void InterruptedStartsTheCountOfSuccessesAgain()
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink);

            adapter.Init(MakeDataSet());
            adapter.UpdateStatus(DataSourceState.Interrupted, null);
            adapter.Init(MakeDataSet());
            adapter.UpdateStatus(DataSourceState.Valid, null);

            Assert.Equal(new[] { false, false, false, true }, ResetFlags());
        }

        [Fact]
        public void SuccessfulUpsertCountsAsASuccess()
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink);

            // A stream delivers a full data set, then a change to one item, and reports no status of its own.
            adapter.Init(MakeDataSet());
            Assert.True(adapter.Upsert(TestDataKind, "key1", new ItemDescriptor(2, new TestItem("item1"))));

            // Each is reported as valid, and the second meets the reset threshold.
            Assert.Equal(DataSourceState.Valid, _sink.StatusUpdates.ExpectValue().State);
            Assert.Equal(DataSourceState.Valid, _sink.StatusUpdates.ExpectValue().State);
            Assert.Equal(new[] { false, true }, ResetFlags());
        }

        [Fact]
        public void UpsertThatTheStoreRejectsReportsNoStatus()
        {
            var adapter = new DataSourceUpdatesV2ToV1Adapter(_sink);

            adapter.Init(MakeDataSet());
            _sink.StatusUpdates.ExpectValue();
            _sink.AppliesShouldFail = 1;
            Assert.False(adapter.Upsert(TestDataKind, "key1", new ItemDescriptor(2, new TestItem("item1"))));

            _sink.StatusUpdates.ExpectNoValue();
        }

        [Fact]
        public void StatusWithDetailsFromTheSourcePassesThroughAndIsNotCounted()
        {
            IDataSourceUpdatesV2 adapter = new DataSourceUpdatesV2ToV1Adapter(_sink);

            adapter.UpdateStatus(DataSourceState.Valid, null, new StatusDetails());
            adapter.UpdateStatus(DataSourceState.Valid, null, new StatusDetails());
            adapter.UpdateStatus(DataSourceState.Valid, null, new StatusDetails { ResetThresholdMet = true });

            Assert.Equal(new[] { false, false, true }, ResetFlags());
        }

        private bool[] ResetFlags() =>
            System.Linq.Enumerable.ToArray(
                System.Linq.Enumerable.Select(_sink.AllStatusDetails, d => d.ResetThresholdMet));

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
