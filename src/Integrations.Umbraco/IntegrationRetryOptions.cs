namespace Relewise.Integrations.Umbraco;

/// <summary>
/// Controls automatic retries for integration tracker writes. Retrying a write after losing its
/// response can increase consumption even if the original write succeeded.
/// </summary>
public sealed class IntegrationRetryOptions
{
    /// <summary>
    /// Maximum additional attempts per request. Defaults to two. Set to zero to disable retries.
    /// </summary>
    public int MaxRetryAttempts { get; set; } = 2;

    /// <summary>
    /// Retry only HTTP 429 responses. By default connection errors, HTTP 408 and server errors
    /// are also eligible for retry within the tracker timeout.
    /// </summary>
    public bool RateLimitOnly { get; set; }
}
