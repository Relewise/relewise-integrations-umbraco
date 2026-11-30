using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Logging;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

internal sealed class UmbracoSearchTestBuilder(IServiceCollection services) : IUmbracoBuilder
{
    private readonly Dictionary<Type, ICollectionBuilder> _collections = new();
    public IServiceCollection Services => services;
    public IConfiguration Config { get; } = new ConfigurationBuilder().Build();
    public TypeLoader TypeLoader => throw new NotSupportedException();
    public ILoggerFactory BuilderLoggerFactory => throw new NotSupportedException();
    public IProfiler Profiler => throw new NotSupportedException();
    public AppCaches AppCaches => throw new NotSupportedException();

    public TBuilder WithCollectionBuilder<TBuilder>() where TBuilder : ICollectionBuilder
    {
        if (!_collections.TryGetValue(typeof(TBuilder), out ICollectionBuilder? builder))
        {
            _collections.Add(typeof(TBuilder), builder = Activator.CreateInstance<TBuilder>());
        }

        return (TBuilder)builder;
    }

    public void Build() => throw new NotSupportedException();
}
