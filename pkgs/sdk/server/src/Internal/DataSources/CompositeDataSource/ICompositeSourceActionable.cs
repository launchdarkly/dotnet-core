using System;
using System.Threading.Tasks;
using LaunchDarkly.Sdk.Server.Interfaces;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// Defines operations that can be performed by <see cref="IDataSourceObserver"/>s
    /// on a composite data source.
    /// </summary>
    internal interface ICompositeSourceActionable
    {
        /// <summary>
        /// Starts the current data source.
        /// </summary>
        Task<bool> StartCurrent();

        /// <summary>
        /// Disposes of the current data source. You must call GoToNext or GoToFirst after this to change to a new factory.
        /// </summary>
        void DisposeCurrent();

        /// <summary>
        /// Switches to the next source in the list. You must still call StartCurrent after this to actually start the new source.
        /// </summary>
        void GoToNext();

        /// <summary>
        /// Switches to the first source in the list. You must still call StartCurrent after this to actually start the new source.
        /// </summary>
        void GoToFirst();

        /// <summary>
        /// Returns whether the composite source is currently at the first source in the list.
        /// </summary>
        bool IsAtFirst();

        /// <summary>
        /// Returns whether the composite source has a source other than the current one that it can still use.
        /// Returns false after the composite source is disposed.
        /// </summary>
        bool HasOtherSource();

        /// <summary>
        /// Blocks the the current source's factory. This prevents the current source's factory from being used again.
        /// Note that this does not tear down the current data source, it just prevents its factory from being used again.
        /// </summary>
        void BlockCurrent();

        /// <summary>
        /// Removes every entry whose kind matches the predicate from the source list, regardless
        /// of its position. The current data source is not disposed -- callers that want the
        /// current source torn down should follow this with <see cref="DisposeCurrent"/> or
        /// <see cref="GoToNext"/>. If the current entry was removed, the internal "current entry"
        /// reference is cleared so subsequent block operations don't accidentally remove a
        /// remaining entry.
        /// </summary>
        /// <param name="kindMatches">predicate selecting which kinds to remove</param>
        void BlockAll(Predicate<CompositeEntryKind> kindMatches);

        /// <summary>
        /// Parks the current source's entry: it stays in the list, but it is not used again until its park
        /// delay has passed. The delay grows with each park in a row. This does not tear down the current
        /// data source. A composite without a park policy ignores this.
        /// </summary>
        /// <param name="error">the error that caused the park, if any, for logging</param>
        void ParkCurrent(DataSourceStatus.ErrorInfo? error);

        /// <summary>
        /// Resets the park count of the current source's entry, so that its next park is the first in a row.
        /// </summary>
        void ResetCurrentParkCount();

        /// <summary>
        /// After a short, randomized delay, starts the next entry after the current one that is not parked.
        /// If every entry is parked, the composite waits for the first one to become usable again. You must
        /// call <see cref="DisposeCurrent"/> before this. A composite without a park policy ignores this.
        /// </summary>
        void StartNextAfterFailoverDelay();

        /// <summary>
        /// Returns whether an entry before the current one in the list is not parked.
        /// </summary>
        bool HasMorePreferredEligible();

        /// <summary>
        /// Returns how long it is until the first parked entry may be used again, or null if no entry is
        /// parked. An entry whose park delay has passed is not parked.
        /// </summary>
        TimeSpan? TimeUntilEarliestUnpark();
    }
}
