using System;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// One entry in the list of a <see cref="CompositeSource"/>: the factories for a data source and its
    /// action applier, and the state the composite keeps about that data source across the instances it
    /// creates from the factory.
    /// </summary>
    /// <remarks>
    /// An entry is compared by reference, so that two entries with the same factories are still distinct.
    /// The mutable state is guarded by the lock of the composite that owns the entry.
    /// </remarks>
    internal sealed class CompositeEntry
    {
        public CompositeEntry(SourceFactory factory, ActionApplierFactory actionApplierFactory,
            CompositeEntryKind kind)
        {
            Factory = factory;
            ActionApplierFactory = actionApplierFactory;
            Kind = kind;
        }

        public SourceFactory Factory { get; }

        public ActionApplierFactory ActionApplierFactory { get; }

        public CompositeEntryKind Kind { get; }

        /// <summary>
        /// The number of times the entry has been parked since the count was last reset.
        /// </summary>
        internal int ParkCount { get; set; }

        /// <summary>
        /// When the entry may be used again, on the clock of the composite's park policy, or null if the
        /// entry is not parked.
        /// </summary>
        internal TimeSpan? UnparkTime { get; set; }

        /// <summary>
        /// A description of the last data source created from the entry, for logging.
        /// </summary>
        internal string Description { get; set; }
    }
}
