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
        /// <summary>
        /// Creates an entry of a list.
        /// </summary>
        public CompositeEntry(SourceFactory factory, ActionApplierFactory actionApplierFactory,
            CompositeEntryKind kind)
        {
            Factory = factory;
            ActionApplierFactory = actionApplierFactory;
            Kind = kind;
        }

        /// <summary>
        /// Creates an idle entry. It is not in a list, so it has no kind.
        /// </summary>
        public CompositeEntry(SourceFactory factory, ActionApplierFactory actionApplierFactory)
        {
            Factory = factory;
            ActionApplierFactory = actionApplierFactory;
        }

        public SourceFactory Factory { get; }

        public ActionApplierFactory ActionApplierFactory { get; }

        /// <summary>
        /// The kind of the entry, or null for an idle entry.
        /// </summary>
        public CompositeEntryKind? Kind { get; }

        /// <summary>
        /// The number of times the entry has been parked since the count was last reset.
        /// </summary>
        internal int ParkCount { get; set; }

        /// <summary>
        /// When the entry may be used again, on the clock of the composite's park policy, or null if the
        /// entry is not parked.
        /// </summary>
        internal TimeSpan? UnparkTime { get; set; }
    }
}
