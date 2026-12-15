using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Requests;
using Relewise.Integrations.Umbraco.Services;
using Umbraco.Commerce.Common;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.Services;
using CommerceOrder = Umbraco.Commerce.Core.Models.Order;
using RelewiseOrder = Relewise.Client.DataTypes.Order;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class CommerceTracking(
    IUnitOfWorkProvider units,
    IOrderService orders,
    ICurrencyService currencies,
    IRelewiseOrderLineIdResolver lineIds,
    IRelewiseUserLocator locator,
    IHttpContextAccessor http,
    IExportContentService export,
    ILogger<CommerceTracking> logger)
{
    private const string TemporaryId = "rwCommerceTemporaryId";
    private const string AuthenticatedId = "rwCommerceAuthenticatedId";
    private const string CartEvent = "cart";
    private const string OrderEvent = "order";
    private readonly HashSet<Guid> _purchases = [];

    public Task SavingAsync(CommerceOrder order, CancellationToken token)
    {
        return SafelyAsync(CartEvent, order.Id, async () =>
        {
            token.ThrowIfCancellationRequested();

            IUnitOfWork? unit = units.Current;
            if (unit == null || order.IsFinalizing || order.IsProcessing || order.IsFinalized)
            {
                return;
            }

            Dictionary<string, PropertyValue> changes = await IdentityChangesAsync(order);
            if (changes.Count > 0)
            {
                await order.SetPropertiesAsync(changes);
            }

            while (unit.Outer is { } outer)
            {
                unit = outer;
            }

            var key = $"Relewise.Commerce.Cart.{order.Id}";
            if (unit.Items.ContainsKey(key))
            {
                return;
            }

            OrderReadOnly? previous = order.IsNew ? null : await orders.GetOrderAsync(order.Id);
            var committed = new BasketCommittedNotification(
                order.Id, previous == null ? null : BasketSnapshot.Read(previous, lineIds));
            unit.Items[key] = committed;
            unit.QueueNotification(committed);
        });
    }

    public Task FinalizedAsync(OrderReadOnly order, CancellationToken token)
    {
        return SafelyAsync(OrderEvent, order.Id, async () =>
        {
            token.ThrowIfCancellationRequested();

            if (!_purchases.Add(order.Id))
            {
                return;
            }

            // Commerce publishes this notification after the outer unit commits. Its order snapshot can
            // predate OrderSaving, so read the committed identity and totals for a server-side callback.
            OrderReadOnly saved = await orders.GetOrderAsync(order.Id) ?? order;
            if (OrderUser(saved) is not { } user)
            {
                return;
            }

            BasketSnapshot basket = BasketSnapshot.Read(saved, lineIds);
            Money subtotal = await SubtotalAsync(basket);
            await SendAsync(new RelewiseOrder(user, subtotal, saved.OrderNumber, basket.Items()), token);
        });
    }

    public async Task<Dictionary<string, PropertyValue>> IdentityChangesAsync(OrderReadOnly order)
    {
        var changes = new Dictionary<string, PropertyValue>();
        if (http.HttpContext == null)
        {
            return changes;
        }

        User user = await locator.GetUserAsync();
        string? authenticated = Present(user.AuthenticatedId);
        Change(AuthenticatedId, authenticated);
        Change(TemporaryId, authenticated == null ? Present(user.TemporaryId) : null);

        return changes;

        void Change(string key, string? value)
        {
            if (Property(order, key) != value)
            {
                changes.Add(key, new PropertyValue(value ?? string.Empty, isServerSideOnly: true));
            }
        }
    }

    public Task SendCartAsync(Guid orderId, BasketSnapshot? previous, CancellationToken token)
    {
        return SafelyAsync(CartEvent, orderId, async () =>
        {
            CancellationToken request = http.HttpContext?.RequestAborted ?? CancellationToken.None;
            using CancellationTokenSource? linked = request.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(token, request)
                : null;
            CancellationToken delivery = linked?.Token ?? token;
            delivery.ThrowIfCancellationRequested();

            OrderReadOnly? saved = await orders.GetOrderAsync(orderId);
            if (saved == null || saved.IsFinalizing || saved.IsProcessing || saved.IsFinalized ||
                OrderUser(saved) is not { } user)
            {
                return;
            }

            BasketSnapshot basket = BasketSnapshot.Read(saved, lineIds);
            if (basket.ChangedFrom(previous))
            {
                Money subtotal = await SubtotalAsync(basket);
                await SendAsync(new Cart(user, subtotal, basket.Items()), delivery);
            }
        });
    }

    private async Task<Money> SubtotalAsync(BasketSnapshot basket)
    {
        CurrencyReadOnly currency = await currencies.GetCurrencyAsync(basket.CurrencyId)
            ?? throw new InvalidOperationException($"Currency '{basket.CurrencyId}' is unavailable.");

        return new Money(currency.Code, basket.Subtotal);
    }

    private Task SendAsync(Trackable request, CancellationToken token)
    {
        ITracker? tracker = export.GetTrackerOrNull();
        return tracker?.TrackAsync([request], token) ?? Task.CompletedTask;
    }

    private async Task SafelyAsync(string eventType, Guid orderId, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Relewise Commerce {EventType} failed for order {OrderId}.", eventType, orderId);
        }
    }

    private static User? OrderUser(OrderReadOnly order)
    {
        if (Property(order, AuthenticatedId) is { } authenticated)
        {
            return User.ByAuthenticatedId(authenticated);
        }

        return Property(order, TemporaryId) is { } temporary ? User.ByTemporaryId(temporary) : null;
    }

    private static string? Property(OrderReadOnly order, string key)
    {
        return order.Properties.TryGetValue(key, out PropertyValue? value) ? Present(value.Value) : null;
    }

    private static string? Present(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
