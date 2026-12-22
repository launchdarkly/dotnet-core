using System;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// A function type that creates the factories of an idle entry: a data source that provides no data, and
    /// an action applier that waits and then has the composite move on.
    /// </summary>
    /// <param name="wait">how long the action applier waits</param>
    /// <param name="everyEntryIsParked">true if the wait is for the first parked entry to become usable
    /// again; false if it is the delay between a park and the next start</param>
    /// <returns>the factories of the idle entry</returns>
    internal delegate (SourceFactory Factory, ActionApplierFactory ActionApplierFactory) IdleEntryFactory(
        TimeSpan wait, bool everyEntryIsParked);
}
