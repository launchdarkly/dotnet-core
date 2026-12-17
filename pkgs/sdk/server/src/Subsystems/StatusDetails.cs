namespace LaunchDarkly.Sdk.Server.Subsystems
{
    /// <summary>
    /// What a data source can say about a status update beyond its state and error.
    /// </summary>
    /// <remarks>
    /// These details travel from a data source to the action appliers of the composite that runs it, and no
    /// further. They are not part of the status that the application sees.
    /// </remarks>
    internal struct StatusDetails
    {
        /// <summary>
        /// True when the data source has operated healthily for long enough that a failure from now on should
        /// be treated as the first one. A streaming data source reports this after a period of healthy
        /// streaming, and a polling data source after enough successful polls in a row.
        /// </summary>
        public bool ResetThresholdMet { get; set; }

        /// <summary>
        /// True when the status does not describe the data source itself, which goes on working. A test data
        /// source reports this when a test simulates a change of status, so that an application can test how
        /// it reacts. The action appliers of a synchronizer do not act on such a status.
        /// </summary>
        public bool Simulated { get; set; }
    }
}
