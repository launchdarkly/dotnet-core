using System.Threading.Tasks;
using LaunchDarkly.Sdk.Server.Interfaces;
using LaunchDarkly.Sdk.Server.Subsystems;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// The data source of a composite's idle entry. It provides no data. It exists so that the composite has
    /// a current data source, and an action applier to wait with, after a park and while every entry in its
    /// list is parked.
    /// </summary>
    internal sealed class IdlePlaceholder : IDataSource
    {
        private readonly IDataSourceUpdatesV2 _updates;

        public IdlePlaceholder(IDataSourceUpdatesV2 updates)
        {
            _updates = updates;
        }

        public override string ToString() => "IdlePlaceholder";

        // While the placeholder is current, no data source is providing data. Reporting that is also what
        // tells the idle entry's action applier that the placeholder has been started. The task is already
        // complete, so that starting the placeholder leaves nothing pending behind.
        public Task<bool> Start()
        {
            _updates.UpdateStatus(DataSourceState.Interrupted, null);
            return Task.FromResult(false);
        }

        public bool Initialized => false;

        public void Dispose()
        {
        }
    }
}
