namespace Relewise.Integrations.Umbraco;

/// <summary>
/// Controls automatic retries for integration tracker writes. Retrying a write after losing its
/// response can increase consumption even if the original write succeeded.
/// </summary>
internal sealed class IntegrationRetryOptions
{
    public const int DefaultMaxRetryAttempts = 2;

    public int MaxRetryAttempts { get; set; } = DefaultMaxRetryAttempts;
}
