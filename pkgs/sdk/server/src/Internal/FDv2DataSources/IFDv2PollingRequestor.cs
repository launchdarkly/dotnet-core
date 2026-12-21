using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using LaunchDarkly.Sdk.Server.Internal.FDv2Payloads;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    /// <summary>
    /// Represents the response from an FDv2 polling request.
    /// </summary>
    internal struct FDv2PollingResponse
    {
        /// <summary>
        /// The list of FDv2 events returned by the polling endpoint.
        /// </summary>
        public IEnumerable<FDv2Event> Events { get; }

        /// <summary>
        /// Optional headers from the HTTP response.
        /// </summary>
        public IEnumerable<KeyValuePair<string, IEnumerable<string>>> Headers { get; }

        public FDv2PollingResponse(
            IEnumerable<FDv2Event> events,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
        {
            Events = events ?? throw new ArgumentNullException(nameof(events));
            Headers = headers;
        }
    }

    /// <summary>
    /// Thrown when a polling response has a success status but a body that cannot be parsed. It carries the
    /// response headers, which can still hold a directive such as the FDv1 fallback.
    /// </summary>
    internal sealed class FDv2MalformedPollingResponseException : JsonException
    {
        /// <summary>
        /// The headers of the response.
        /// </summary>
        public IEnumerable<KeyValuePair<string, IEnumerable<string>>> Headers { get; }

        public FDv2MalformedPollingResponseException(JsonException inner,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers) : base(inner.Message, inner)
        {
            Headers = headers;
        }
    }

    /// <summary>
    /// Interface for making FDv2 polling requests to the LaunchDarkly service.
    /// </summary>
    internal interface IFDv2PollingRequestor : IDisposable
    {
        /// <summary>
        /// Makes a polling request to the FDv2 endpoint.
        /// </summary>
        /// <param name="selector">The current selector state for the request.</param>
        /// <returns>The polling response containing events and headers, or null if the data has not been modified (304 response).</returns>
        /// <exception cref="FDv2MalformedPollingResponseException">The response body could not be parsed.</exception>
        Task<FDv2PollingResponse?> PollingRequestAsync(Subsystems.Selector selector);

        /// <summary>
        /// Forgets the entity tag of the last response, so that the next request for the same selector gets
        /// the whole response again and not a "not modified". Called when the last response could not be used.
        /// </summary>
        void DiscardLastResponse();
    }
}
