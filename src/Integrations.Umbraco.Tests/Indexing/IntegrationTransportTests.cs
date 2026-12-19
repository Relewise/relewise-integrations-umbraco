using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Extensions;
using Relewise.Client.Extensions.DependencyInjection;
using Relewise.Client.Requests;
using Relewise.Integrations.Umbraco.Indexing;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class IntegrationTransportTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyIntegrationWritesOptIntoRetriesByDefault(bool disable)
    {
        var services = new ServiceCollection();
        var builder = new UmbracoSearchTestBuilder(services);
        if (disable)
            builder.Config["Relewise:Umbraco:DisableIntegrationRetries"] = "true";

        builder.AddRelewise();
        services.AddRelewise(options =>
        {
            options.DatasetId = Guid.NewGuid();
            options.ApiKey = "test";
            options.ServerUrl = new Uri("https://localhost/");
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        var clients = provider.GetRequiredService<IRelewiseClientFactory>();
        ITracker tracker = IntegrationTransport.GetTracker(clients, provider);

        Assert.Equal(disable, tracker.OverriddenHttpClient == null);
        Assert.Null(clients.GetClient<ITracker>(Constants.ClientNames.BehavioralTracking).OverriddenHttpClient);
        Assert.Null(clients.GetClient<IDataAccessor>(Constants.ClientNames.Integration).OverriddenHttpClient);
    }

    [Theory]
    [InlineData(408, 3)]
    [InlineData(429, 3)]
    [InlineData(503, 3)]
    [InlineData(400, 1)]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(422, 1)]
    public async Task PostRetriesAreBoundedAndExcludePermanentFailures(int status, int expected)
    {
        var handler = new Responses((HttpStatusCode)status);
        using HttpClient client = IntegrationTransport.CreateClient(handler);
        using var content = new StringContent("payload");
        using HttpResponseMessage response = await client.PostAsync("https://localhost/", content);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(Enumerable.Repeat("payload", expected), handler.Bodies);
    }

    [Fact]
    public async Task SdkResendsTheSameSerializedDeletionAfterRejection()
    {
        var handler = new Responses(HttpStatusCode.TooManyRequests, HttpStatusCode.OK);
        using HttpClient client = IntegrationTransport.CreateClient(handler);
        var tracker = new Tracker(Guid.NewGuid(), "test", "https://localhost/") { OverriddenHttpClient = client };
        Trackable[] items = [EntityExportDelivery.DeleteIdentity(typeof(Product), "product")];

        await tracker.TrackAsync(items, CancellationToken.None);

        Assert.Equal(2, handler.Bodies.Count);
        Assert.NotEmpty(handler.Bodies[0]);
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
    }

    [Fact]
    public async Task OnlyTheFailedRequestIsRepeated()
    {
        var handler = new Responses(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        using HttpClient client = IntegrationTransport.CreateClient(handler);
        foreach (string body in new[] { "update", "delete" })
        {
            using var content = new StringContent(body);
            using HttpResponseMessage response = await client.PostAsync("https://localhost/", content);
            response.EnsureSuccessStatusCode();
        }

        Assert.Equal(["update", "delete", "delete"], handler.Bodies);
    }

    [Fact]
    public async Task CancellationInterruptsRetryAfter()
    {
        var handler = new Responses(HttpStatusCode.TooManyRequests) { Delay = TimeSpan.FromMinutes(1) };
        using HttpClient client = IntegrationTransport.CreateClient(handler);
        using var content = new StringContent("payload");
        using var cancellation = new CancellationTokenSource();
        Task<HttpResponseMessage> request = client.PostAsync("https://localhost/", content, cancellation.Token);
        await handler.Sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Single(handler.Bodies);
    }

    private sealed class Responses(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan Delay { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(token));
            var response = new HttpResponseMessage(statuses[Math.Min(Bodies.Count, statuses.Length) - 1]);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(Delay);
            Sent.TrySetResult();
            return response;
        }
    }
}
