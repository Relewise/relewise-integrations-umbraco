using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using Relewise.Client;
using Relewise.Client.Extensions;

namespace Relewise.Integrations.Umbraco.Indexing;

internal sealed class IntegrationTransport : IDisposable
{
    private readonly HttpClient? _client;

    public IntegrationTransport(IOptions<IntegrationRetryOptions> options)
    {
        IntegrationRetryOptions retries = options.Value;
        if (retries.MaxRetryAttempts == 0)
            return;

        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        _client = CreateClient(handler, retries);
    }

    public static ITracker GetTracker(IRelewiseClientFactory clients, IServiceProvider services)
    {
        var tracker = clients.GetClient<ITracker>(Constants.ClientNames.Integration);
        if (services.GetService<IntegrationTransport>()?._client is { } client)
            tracker.OverriddenHttpClient ??= client;

        return tracker;
    }

    public static HttpClient CreateClient(HttpMessageHandler handler, IntegrationRetryOptions retries)
    {
        var strategy = new HttpRetryStrategyOptions
        {
            MaxRetryAttempts = retries.MaxRetryAttempts,
            Delay = TimeSpan.FromSeconds(1),
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            ShouldRetryAfterHeader = true
        };

        if (retries.RateLimitOnly)
        {
            strategy.ShouldHandle = args =>
                ValueTask.FromResult(args.Outcome.Result?.StatusCode == HttpStatusCode.TooManyRequests);
        }

        // The SDK supplies a single cancellation budget covering all attempts and delays.
        ResiliencePipeline<HttpResponseMessage> pipeline = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(strategy)
            .Build();

        return new HttpClient(new ResilienceHandler(pipeline) { InnerHandler = handler })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public void Dispose() => _client?.Dispose();
}
