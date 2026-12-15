using Microsoft.Extensions.DependencyInjection;
using Moq;
using Relewise.Client;
using Relewise.Client.Extensions;
using Relewise.Client.Extensions.DependencyInjection;
using Relewise.Integrations.Umbraco.Tests.Indexing;

namespace Relewise.Integrations.Umbraco.Tests.Tracking;

public class TrackerRegistrationTests
{
    [Fact]
    public void CustomTrackerKeepsItsOwnDeliveryPolicy()
    {
        var services = new ServiceCollection();
        new UmbracoSearchTestBuilder(services).AddRelewise();
        var factory = new Mock<IRelewiseClientFactory>(MockBehavior.Strict);
        var tracker = Mock.Of<ITracker>();
        factory.Setup(value => value.GetClient<ITracker>(Constants.ClientNames.Integration)).Returns(tracker);
        services.AddSingleton(factory.Object);

        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Same(tracker, provider.GetRequiredKeyedService<ITracker>(Constants.ClientNames.BehavioralTracking));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BehavioralTrackerUsesEffectiveIntegrationConnectionWithIndependentTimeout(bool sdkFirst)
    {
        var services = new ServiceCollection();
        var dataset = Guid.NewGuid();
        var server = new Uri("https://localhost:5001/");

        void Configure(RelewiseOptionsBuilder options)
        {
            options.DatasetId = Guid.NewGuid();
            options.ApiKey = "default-key";
            options.ServerUrl = new Uri("https://localhost:5000/");
            options.Tracker.Timeout = TimeSpan.FromSeconds(7);
            options.Named.Add(Constants.ClientNames.Integration, integration =>
            {
                integration.Tracker.DatasetId = dataset;
                integration.Tracker.ApiKey = "integration-key";
                integration.Tracker.ServerUrl = server;
            });
        }

        if (sdkFirst)
            services.AddRelewise(Configure);

        new UmbracoSearchTestBuilder(services).AddRelewise();

        if (!sdkFirst)
            services.AddRelewise(Configure);

        using ServiceProvider provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IRelewiseClientFactory>();
        var integration = factory.GetClient<ITracker>(Constants.ClientNames.Integration);
        using var transport = new HttpClient();
        integration.OverriddenHttpClient = transport;
        var behavioral = provider.GetRequiredKeyedService<ITracker>(Constants.ClientNames.BehavioralTracking);

        Assert.Same(transport, behavioral.OverriddenHttpClient);
        Assert.NotSame(integration, behavioral);
        Assert.Same(behavioral, provider.GetRequiredKeyedService<ITracker>(Constants.ClientNames.BehavioralTracking));
        Assert.Equal(dataset, behavioral.DatasetId);
        Assert.Equal(server.ToString(), behavioral.ServerUrl);
        Assert.Equal(TimeSpan.FromSeconds(2), behavioral.Timeout);
        Assert.Equal(TimeSpan.FromMinutes(2), integration.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(7), factory.GetClient<ITracker>().Timeout);
    }
}
