using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Extensions;
using Relewise.Client.Requests;
using Relewise.Client.Requests.Conditions;
using Relewise.Client.Requests.Filters;
using Relewise.Client.Requests.Queries;
using Relewise.Client.Requests.Shared;
using Relewise.Client.Responses;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Content = Relewise.Client.DataTypes.Content;

namespace Relewise.Integrations.Umbraco.Indexing;

internal static class EntityExportDelivery
{
    // Keep the entry points referenced by previously released Search assemblies.
    public static Task ReconcileAsync(
        IRelewiseClientFactory clients,
        IEnumerable<EntityReconciliationRequest> requests,
        CancellationToken token) =>
        ReconcileAsync(clients, clients.GetClient<ITracker>(Constants.ClientNames.Integration), requests, token);

    public static async Task MarkUnavailableAsync(
        IDataAccessor reader,
        ITracker tracker,
        Type type,
        FilterCollection filters,
        CancellationToken token)
    {
        List<Trackable> updates = await AvailabilityUpdatesAsync(reader, type, filters, token);
        if (updates.Count > 0)
            await tracker.TrackAsync(updates, token);
    }

    public static Trackable DeleteIdentity(Type type, string id) =>
        Administrative(type, new FilterCollection(IdentityFilter(type, id)), delete: true, enable: false);

    public static Task ReconcileAsync(
        IRelewiseClientFactory clients,
        ITracker tracker,
        IEnumerable<EntityReconciliationRequest> requests,
        CancellationToken token) =>
        ReconcileAsync(clients, tracker, requests, ownership: null, token);

    public static async Task ReconcileAsync(
        IRelewiseClientFactory clients,
        ITracker tracker,
        IEnumerable<EntityReconciliationRequest> requests,
        CacheExportOwnership? ownership,
        CancellationToken token)
    {
        var actions = new List<Trackable>();
        foreach (EntityReconciliationRequest request in requests)
        {
            ownership?.Check();

            // A permanent deletion removes the entity itself; no page-availability update is needed first.
            if (!(request.Synchronize && request.Delete) &&
                (request.EntityType == typeof(Content) || request.EntityType == typeof(Product)))
            {
                List<Trackable> updates = await AvailabilityUpdatesAsync(
                    clients.GetClient<IDataAccessor>(Constants.ClientNames.Integration),
                    request.EntityType,
                    request.Filters,
                    token);

                // Send small availability patches with the administrative actions, in that order.
                // Keep large reconciliation results separate instead of accumulating an entire rebuild.
                if (actions.Count + updates.Count <= 500)
                {
                    actions.AddRange(updates);
                }
                else if (updates.Count > 0)
                {
                    ownership?.Check();
                    await tracker.TrackAsync(updates, token);
                }
            }

            if (request.Synchronize)
            {
                actions.Add(Administrative(request.EntityType, request.Filters, delete: request.Delete, enable: false));
            }
        }

        if (actions.Count > 0)
        {
            ownership?.Check();
            await tracker.TrackAsync(actions, token);
        }
    }

    public static async Task DeleteAsync(
        IRelewiseClientFactory clients,
        ITracker tracker,
        DeletedEntity[] entities,
        CancellationToken token)
    {
        int limit = ExportBatch.RequestLimit(tracker);
        var offset = 0;
        while (offset < entities.Length)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(limit, entities.Length - offset);

            // Bound the OR filter for availability queries. Owned deletions need no read.
            if (size > 100 && Array.FindIndex(entities, offset, size, entity => !entity.Synchronize) >= 0)
                size = 100;

            var chunk = new ArraySegment<DeletedEntity>(entities, offset, size);
            await DeleteChunkAsync(clients, tracker, chunk, token);
            offset += size;
        }
    }

    private static async Task DeleteChunkAsync(
        IRelewiseClientFactory clients,
        ITracker tracker,
        ArraySegment<DeletedEntity> entities,
        CancellationToken token)
    {
        var actions = new List<Trackable>();
        foreach (IGrouping<Type, DeletedEntity> group in entities.Where(entity => !entity.Synchronize)
                     .GroupBy(entity => entity.EntityType))
        {
            Type type = group.Key;
            if (type != typeof(Content) && type != typeof(Product))
                continue;

            var filters = new FilterCollection(new OrFilter(
            [
                .. group.Select(entity => entity.NodeKey).Distinct().Select(key =>
                    DataFilter(type, RelewiseDataKeys.NodeKey, new EqualsCondition(key.ToString("D"))))
            ]));
            actions.AddRange(await AvailabilityUpdatesAsync(
                clients.GetClient<IDataAccessor>(Constants.ClientNames.Integration),
                type,
                filters,
                token));
        }

        foreach (DeletedEntity entity in entities.Where(entity => entity.Synchronize))
            actions.Add(DeleteIdentity(entity));

        if (actions.Count > 0)
            await tracker.TrackAsync(actions, token);
    }

    private static async Task<List<Trackable>> AvailabilityUpdatesAsync(
        IDataAccessor reader,
        Type type,
        FilterCollection filters,
        CancellationToken token)
    {
        // Availability Data must be patched by entity ID; administrative actions cannot patch Data by filter.
        // Only lifecycle/rebuild reconciliation needs this lookup; ordinary publication already knows the IDs.
        var updates = new List<Trackable>();

        if (type == typeof(Product))
        {
            var query = new ProductQuery(filters, excludeProductsWithNoVariants: false, pageSize: 500)
            {
                IncludeDisabledProducts = true,
                ResultSettings = new ProductQuery.SelectedPropertiesSettings
                { SelectedProductDetailsProperties = new SelectedProductDetailsPropertiesSettings() }
            };

            do
            {
                ProductDetailsCollectionResponse response = await reader.QueryAsync(query, token);

                foreach (ProductResultDetails? product in response.Products ?? [])
                {
                    updates.Add(
                        new ProductUpdate(
                            new Product(product.ProductId)
                            {
                                Assortments = null,
                                CategoryPaths = null,
                                Data = new Dictionary<string, DataValue?> { [RelewiseDataKeys.Published] = false }
                            },
                            ProductUpdate.UpdateKind.ReplaceProvidedProperties));
                }

                query.NextPageToken = response.NextPageToken;
            } while (query.NextPageToken != null);
        }
        else
        {
            var query = new ContentQuery(filters, 500) { IncludeDisabledContents = true };

            while (true)
            {
                ContentDetailsCollectionResponse response = await reader.QueryAsync(query, token);

                foreach (ContentResultDetails? content in response.Contents ?? [])
                {
                    updates.Add(
                        new ContentUpdate(
                            new Content(content.ContentId)
                            {
                                Assortments = null,
                                CategoryPaths = null,
                                Data = new Dictionary<string, DataValue?> { [RelewiseDataKeys.Published] = false }
                            },
                            ContentUpdate.UpdateKind.ReplaceProvidedProperties));
                }

                if ((response.Contents?.Length ?? 0) < query.NumberOfResults)
                {
                    break;
                }

                query.SkipNumberOfResults += query.NumberOfResults;
            }
        }

        return updates;
    }

    public static Filter DataFilter(
        Type type,
        string key,
        ValueCondition condition,
        bool filterOutIfKeyIsNotFound = true)
    {
        return type == typeof(Product) ? new ProductDataFilter(key, condition, filterOutIfKeyIsNotFound)
            : type == typeof(Content) ? new ContentDataFilter(key, condition, filterOutIfKeyIsNotFound)
            : type == typeof(Brand) ? new BrandDataFilter(key, condition, filterOutIfKeyIsNotFound)
            : type == typeof(ProductCategory) ? new ProductCategoryDataFilter(key, condition, filterOutIfKeyIsNotFound)
            : new ContentCategoryDataFilter(key, condition, filterOutIfKeyIsNotFound);
    }

    public static Trackable DeleteIdentity(DeletedEntity entity)
    {
        // A different Umbraco node may already own the same business ID when this request reaches Relewise.
        Type type = entity.EntityType;
        var filters = new FilterCollection(
            IdentityFilter(type, entity.Id),
            DataFilter(type, RelewiseDataKeys.NodeKey, new EqualsCondition(entity.NodeKey.ToString("D"))));
        return Administrative(type, filters, delete: true, enable: false);
    }

    private static Filter IdentityFilter(Type type, string id)
    {
        return type == typeof(Product) ? new ProductIdFilter(id)
            : type == typeof(Content) ? new ContentIdFilter(id)
            : type == typeof(Brand) ? new BrandIdFilter(id)
            : type == typeof(ProductCategory) ? new ProductCategoryIdFilter(id, CategoryScope.ImmediateParent)
            : new ContentCategoryIdFilter(id, CategoryScope.ImmediateParent);
    }

    public static Trackable Administrative(
        Type type,
        FilterCollection filters,
        bool delete,
        bool enable)
    {
        return type == typeof(Product) ? new ProductAdministrativeAction(
                null,
                null,
                filters,
                enable ? ProductAdministrativeAction.UpdateKind.Enable :
                delete ? ProductAdministrativeAction.UpdateKind.Delete : ProductAdministrativeAction.UpdateKind.Disable)
            : type == typeof(Content) ? new ContentAdministrativeAction(
                null,
                null,
                filters,
                enable ? ContentAdministrativeAction.UpdateKind.Enable :
                delete ? ContentAdministrativeAction.UpdateKind.Delete : ContentAdministrativeAction.UpdateKind.Disable)
            : type == typeof(Brand) ? new BrandAdministrativeAction(
                null,
                null,
                filters,
                enable ? BrandAdministrativeAction.UpdateKind.Enable :
                delete ? BrandAdministrativeAction.UpdateKind.Delete : BrandAdministrativeAction.UpdateKind.Disable)
            : type == typeof(ProductCategory) ? new ProductCategoryAdministrativeAction(
                null,
                null,
                filters,
                enable ? CategoryAdministrativeAction.UpdateKind.Enable :
                delete ? CategoryAdministrativeAction.UpdateKind.Delete :
                CategoryAdministrativeAction.UpdateKind.Disable)
            : new ContentCategoryAdministrativeAction(
                null,
                null,
                filters,
                enable ? CategoryAdministrativeAction.UpdateKind.Enable :
                delete ? CategoryAdministrativeAction.UpdateKind.Delete :
                CategoryAdministrativeAction.UpdateKind.Disable);
    }
}
