using System.Threading.Tasks;
using LaunchDarkly.Sdk.Server.Subsystems;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// The data source of a composite's idle entry. It does nothing. It exists so that the composite has a
    /// current data source, and an action applier to wait with, while every entry in its list is parked.
    /// </summary>
    internal sealed class IdlePlaceholder : IDataSource
    {
        public override string ToString() => "IdlePlaceholder";

        // The task is already complete, so that starting the placeholder leaves nothing pending behind.
        public Task<bool> Start() => Task.FromResult(false);

        public bool Initialized => false;

        public void Dispose()
        {
        }
    }
}
