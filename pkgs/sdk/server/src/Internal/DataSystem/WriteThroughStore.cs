using System;
using System.Collections.Generic;
using System.Linq;
using LaunchDarkly.Sdk.Internal.Concurrent;
using LaunchDarkly.Sdk.Server.Subsystems;

namespace LaunchDarkly.Sdk.Server.Internal.DataSystem
{
    internal class WriteThroughStore : IDataStore, ITransactionalDataStore, IDataStoreMetadata
    {
        private readonly IDataStore _memoryStore;
        private readonly ITransactionalDataStore _txMemoryStore;
        private readonly IDataStoreMetadata _metadataMemoryStore;
        private readonly IDataStore _persistentStore;
        private bool _disposed = false;

        private readonly bool _hasPersistence;

        private readonly object _activeStoreLock = new object();
        private volatile IDataStore _activeReadStore;

        /// <summary>
        /// Indicates that this store has received a payload which would result in an initialized store.
        /// This is an independent concept of the store being initialized, as a persistent store may be initialized
        /// before receiving such a payload.
        /// <para>
        /// If we are using a persistent store, and we have some data sources, then this is a marker to switch to
        /// the in-memory store. This transition happens once, and then subsequently we only use the memory store.
        /// </para>
        /// </summary>
        private readonly AtomicBoolean _hasReceivedAnInitializingPayload = new AtomicBoolean(false);
        
        private readonly DataSystemConfiguration.DataStoreMode _persistenceMode;

        public WriteThroughStore(IDataStore memoryStore, IDataStore persistentStore, DataSystemConfiguration.DataStoreMode persistenceMode)
        {
            _memoryStore = memoryStore;
            _txMemoryStore = (ITransactionalDataStore)_memoryStore;
            _metadataMemoryStore = (IDataStoreMetadata)_memoryStore;
            _persistentStore = persistentStore;
            _hasPersistence = persistentStore != null;
            // During initializations read will happen from the persistent store.
            _activeReadStore = _hasPersistence ? _persistentStore : _memoryStore;
            _persistenceMode = persistenceMode;
        }

        public void Dispose()
        {
            Dispose(true);
        }

        private void Dispose(bool disposing)
        {
            if (!disposing) return;
            if (_disposed) return;
            _memoryStore.Dispose();
            _persistentStore?.Dispose();
            _disposed = true;
        }

        public bool StatusMonitoringEnabled => _persistentStore?.StatusMonitoringEnabled ?? false;

        public void Init(DataStoreTypes.FullDataSet<DataStoreTypes.ItemDescriptor> allData) =>
            InitWithMetadata(allData, new DataStoreTypes.InitMetadata());

        public void InitWithMetadata(DataStoreTypes.FullDataSet<DataStoreTypes.ItemDescriptor> allData,
            DataStoreTypes.InitMetadata metadata)
        {
            _metadataMemoryStore.InitWithMetadata(allData, metadata);
            MaybeSwitchStore();

            // Data from a source that does not request persistence is served from memory only.
            if (_persistenceMode == DataSystemConfiguration.DataStoreMode.ReadWrite && allData.ShouldPersist)
            {
                _persistentStore?.Init(new DataStoreTypes.FullDataSet<DataStoreTypes.ItemDescriptor>(
                    WithAllKinds(allData.Data), allData.ShouldPersist));
            }
        }

        /// <summary>
        /// Only the memory store tracks metadata, because metadata comes from the payloads that the
        /// data sources deliver. A persistent store has no metadata of its own to report.
        /// </summary>
        public DataStoreTypes.InitMetadata GetMetadata() => _metadataMemoryStore.GetMetadata();

        public DataStoreTypes.ItemDescriptor? Get(DataStoreTypes.DataKind kind, string key)
        {
            return _activeReadStore.Get(kind, key);
        }

        public DataStoreTypes.KeyedItems<DataStoreTypes.ItemDescriptor> GetAll(DataStoreTypes.DataKind kind)
        {
            return _activeReadStore.GetAll(kind);
        }

        public bool Upsert(DataStoreTypes.DataKind kind, string key, DataStoreTypes.ItemDescriptor item)
        {
            // An upsert carries no persistence flag, so it is always written through. The FDv2 data system does
            // not call this: every data source update reaches this store through Apply, which has the flag.
            var result = _memoryStore.Upsert(kind, key, item);
            if (_hasPersistence && _persistenceMode == DataSystemConfiguration.DataStoreMode.ReadWrite)
            {
                result &= _persistentStore.Upsert(kind, key, item);
            }
            
            // We aren't going to switch from persistence on an update.
            // Currently, an upsert should not ever be the first operation on a store.
            // If selector support for persistent stores was added, then they would use the apply path.
            return result;
        }

        public bool Initialized()
        {
            return _activeReadStore.Initialized();
        }

        public void Apply(DataStoreTypes.ChangeSet<DataStoreTypes.ItemDescriptor> changeSet)
        {
            _txMemoryStore.Apply(changeSet);
            MaybeSwitchStore();

            // Data from a source that does not request persistence is served from memory only.
            if (!_hasPersistence || _persistenceMode != DataSystemConfiguration.DataStoreMode.ReadWrite ||
                !changeSet.ShouldPersist) return;

            if (_persistentStore is ITransactionalDataStore txPersistentStore)
            {
                txPersistentStore.Apply(changeSet.Type == DataStoreTypes.ChangeSetType.Full
                    ? new DataStoreTypes.ChangeSet<DataStoreTypes.ItemDescriptor>(changeSet.Type, changeSet.Selector,
                        WithAllKinds(changeSet.Data), changeSet.EnvironmentId, changeSet.FDv1Fallback,
                        changeSet.ShouldPersist)
                    : changeSet);
            }
            else
            {
                // If an apply fails at init, that will throw on its own, but if it fails via an upsert, then
                // we need to throw something to work with the current data source updates implementation.
                if (!ApplyToLegacyPersistence(changeSet))
                {
                    // The exception type doesn't matter here, as it will be converted to data store status.
                    throw new Exception("Failure to apply data set to persistent store.");
                }
            }
        }

        public Selector Selector => _txMemoryStore.Selector;

        private void MaybeSwitchStore()
        {
            if (_hasReceivedAnInitializingPayload.GetAndSet(true)) return;
            lock (_activeStoreLock)
            {
                _activeReadStore = _memoryStore;
                if (_persistentStore is IDisableableCache disableable)
                {
                    disableable.DisableCache();
                }
            }
        }

        private bool ApplyToLegacyPersistence(DataStoreTypes.ChangeSet<DataStoreTypes.ItemDescriptor> sortedChangeSet)
        {
            // Data will have been sorted by data source updates.
            switch (sortedChangeSet.Type)
            {
                case DataStoreTypes.ChangeSetType.Full:
                    ApplyFullChangeSetToLegacyStore(sortedChangeSet);
                    break;
                case DataStoreTypes.ChangeSetType.Partial:
                    return ApplyPartialChangeSetToLegacyStore(sortedChangeSet);
                case DataStoreTypes.ChangeSetType.None:
                default:
                    break;
            }

            return true;
        }

        private void ApplyFullChangeSetToLegacyStore(
            DataStoreTypes.ChangeSet<DataStoreTypes.ItemDescriptor> sortedChangeSet)
        {
            _persistentStore.Init(
                new DataStoreTypes.FullDataSet<DataStoreTypes.ItemDescriptor>(WithAllKinds(sortedChangeSet.Data)));
        }

        /// <summary>
        /// Returns the data with an empty collection added for each data kind it lacks.
        /// </summary>
        /// <remarks>
        /// A full data set replaces all data, but it holds only the kinds that had items. A persistent store's
        /// Init clears only the kinds it is given, so without this a payload with no segments would leave
        /// stale segments in the store.
        /// </remarks>
        private static IEnumerable<KeyValuePair<DataStoreTypes.DataKind,
            DataStoreTypes.KeyedItems<DataStoreTypes.ItemDescriptor>>> WithAllKinds(
            IEnumerable<KeyValuePair<DataStoreTypes.DataKind,
                DataStoreTypes.KeyedItems<DataStoreTypes.ItemDescriptor>>> data)
        {
            var result = data.ToList();
            foreach (var kind in DataModel.AllDataKinds)
            {
                if (!result.Any(kv => kv.Key == kind))
                {
                    result.Add(new KeyValuePair<DataStoreTypes.DataKind,
                        DataStoreTypes.KeyedItems<DataStoreTypes.ItemDescriptor>>(
                        kind, DataStoreTypes.KeyedItems<DataStoreTypes.ItemDescriptor>.Empty()));
                }
            }

            return result;
        }

        private bool ApplyPartialChangeSetToLegacyStore(
            DataStoreTypes.ChangeSet<DataStoreTypes.ItemDescriptor> sortedChangeset)
        {
            foreach (var kindItemsPair in sortedChangeset.Data)
            {
                foreach (var item in kindItemsPair.Value.Items)
                {
                    var applySuccess = _persistentStore.Upsert(kindItemsPair.Key, item.Key, item.Value);
                    if (!applySuccess)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }
}
