using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Subsystems;

namespace LaunchDarkly.Sdk.Server.Internal.DataSystem
{
    /// <summary>
    /// Adapts an <see cref="IDataSourceUpdatesV2"/> to work with data sources expecting <see cref="IDataSourceUpdates"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The adapter is given the persistence flag of the source it serves, from the source's configurer, and
    /// applies it to the change sets it creates from full data sets and upserts alike. A full data set can also
    /// carry a flag of its own, which the SDK's file and test data sources set, so that their data stays out of
    /// a persistent store even when another configurer wraps theirs. A change set is persisted only if both
    /// flags allow it. An FDv1 upsert carries no flag, so it takes the flag of the last full data set, the data
    /// it changes.
    /// </para>
    /// <para>
    /// Change sets that an FDv2 source applies directly pass through with their own flag.
    /// </para>
    /// <para>
    /// A data source written for FDv1 does not report when its reset threshold is met, so the adapter does
    /// that for it. It counts successes in a row, a successful Init or Upsert or a valid status, and reports
    /// the reset threshold on the second. An interrupted or off status starts the count again. A status that a data
    /// source reports with details of its own, as the FDv2 sources do, passes through and is not counted.
    /// One adapter is created for each data source that is started, so the count covers one run.
    /// </para>
    /// </remarks>
    internal class DataSourceUpdatesV2ToV1Adapter : IDataSourceUpdates, IDataSourceUpdatesV2, IDataSourceUpdatesHeaders
    {
        /// <summary>
        /// The number of successes in a row after which the adapter reports that the reset threshold is met.
        /// </summary>
        internal const int ResetThresholdSuccesses = 2;

        private readonly IDataSourceUpdatesV2 _destination;
        private readonly bool _shouldPersist;
        private volatile bool _dataSetShouldPersist = true;

        private readonly object _successesLock = new object();
        private int _consecutiveSuccesses;

        public DataSourceUpdatesV2ToV1Adapter(IDataSourceUpdatesV2 sink, bool shouldPersist = true)
        {
            _destination = sink;
            _shouldPersist = shouldPersist;
        }

        public IDataStoreStatusProvider DataStoreStatusProvider => _destination.DataStoreStatusProvider;

        public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError)
        {
            var details = new StatusDetails();
            lock (_successesLock)
            {
                switch (newState)
                {
                    case DataSourceState.Valid:
                        details.ResetThresholdMet = ++_consecutiveSuccesses == ResetThresholdSuccesses;
                        break;
                    case DataSourceState.Interrupted:
                    case DataSourceState.Off:
                        _consecutiveSuccesses = 0;
                        break;
                }
            }

            // Reported outside the lock. The composite disposes of a data source while holding its own lock, and
            // the data source may report through here as it shuts down, while a report already in progress may
            // be waiting for the composite.
            _destination.UpdateStatus(newState, newError, details);
        }

        public void UpdateStatus(DataSourceState newState, DataSourceStatus.ErrorInfo? newError,
            StatusDetails details) =>
            _destination.UpdateStatus(newState, newError, details);

        public bool Init(DataStoreTypes.FullDataSet<DataStoreTypes.ItemDescriptor> allData)
        {
            return InitWithHeaders(allData, new List<KeyValuePair<string, IEnumerable<string>>>());
        }

        public bool Upsert(DataStoreTypes.DataKind kind, string key, DataStoreTypes.ItemDescriptor item)
        {
            // Create a single-item changeset for the upsert
            var items = ImmutableList.Create(new KeyValuePair<string, DataStoreTypes.ItemDescriptor>(key, item));
            var keyedItems = new DataStoreTypes.KeyedItems<DataStoreTypes.ItemDescriptor>(items);
            var data = ImmutableList.Create(
                new KeyValuePair<DataStoreTypes.DataKind, DataStoreTypes.KeyedItems<DataStoreTypes.ItemDescriptor>>(
                    kind, keyedItems));

            var changeSet = new DataStoreTypes.ChangeSet<DataStoreTypes.ItemDescriptor>(
                DataStoreTypes.ChangeSetType.Partial,
                Subsystems.Selector.Empty,
                data,
                null,
                shouldPersist: _shouldPersist && _dataSetShouldPersist
            );

            // A data source written for FDv1 reports no status when it updates one item, as a stream does for
            // each change after its first full data set. The update is reported as valid here, as a successful
            // Init is, so that a stream that is delivering changes can meet the reset threshold.
            var applied = _destination.Apply(changeSet);
            if (applied)
            {
                UpdateStatus(DataSourceState.Valid, null);
            }
            return applied;
        }

        public bool Apply(DataStoreTypes.ChangeSet<DataStoreTypes.ItemDescriptor> changeSet) =>
            _destination.Apply(changeSet);

        public bool InitWithHeaders(DataStoreTypes.FullDataSet<DataStoreTypes.ItemDescriptor> allData,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
        {
            // Extract environment ID from headers
            string environmentId = null;
            if (headers != null)
            {
                environmentId = headers.FirstOrDefault(item =>
                        item.Key.ToLower() == HeaderConstants.EnvironmentId).Value
                    ?.FirstOrDefault();
            }

            _dataSetShouldPersist = allData.ShouldPersist;

            // Convert FullDataSet to ChangeSet and call Apply
            var changeSet = new DataStoreTypes.ChangeSet<DataStoreTypes.ItemDescriptor>(
                DataStoreTypes.ChangeSetType.Full,
                Subsystems.Selector.Empty,
                allData.Data,
                environmentId,
                shouldPersist: _shouldPersist && allData.ShouldPersist
            );

            // A data source written for FDv1 relies on its sink to treat a successful Init as valid. Here Init
            // becomes an Apply, which reports no status, so the adapter reports it. Without this, the action
            // appliers of the composite that runs the data source would never see it as valid.
            var applied = _destination.Apply(changeSet);
            if (applied)
            {
                UpdateStatus(DataSourceState.Valid, null);
            }
            return applied;
        }
    }
}
