using System;
using System.Threading.Tasks;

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
        /// Returns how many sources the composite can still use: its list, minus any source that
        /// has been blocked. A block that is still queued is not counted until it has run.
        /// </summary>
        int EligibleSourceCount();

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
    }
}
