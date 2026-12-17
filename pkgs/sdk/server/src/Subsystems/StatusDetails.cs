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
    }
}
