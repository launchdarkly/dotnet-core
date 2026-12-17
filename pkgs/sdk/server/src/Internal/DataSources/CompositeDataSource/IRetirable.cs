namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// An action applier that a composite source retires when it stops using the data source the applier
    /// was created for.
    /// </summary>
    /// <remarks>
    /// After it is retired, the applier ignores its data source and stops any timers of its own, so that
    /// nothing it started can act on the composite later. A composite calls <see cref="Retire"/> only after
    /// releasing its own lock, because an applier may call into the composite while holding a lock of its own.
    /// </remarks>
    internal interface IRetirable
    {
        /// <summary>
        /// Retires the applier. Calling this more than once has no further effect.
        /// </summary>
        void Retire();
    }
}
