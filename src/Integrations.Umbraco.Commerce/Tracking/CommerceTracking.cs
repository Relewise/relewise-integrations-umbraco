using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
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
    IRelewiseCustomerIdResolver customerIds,
    VisitorIdentity visitor,
    IExportContentService export,
    ILogger<CommerceTracking> logger)
{
    private const string TemporaryId = "rwCommerceTemporaryId";
    private const string AuthenticatedId = "rwCommerceAuthenticatedId";
    private const string BoundTemporaryId = "rwCommerceBoundTemporaryId";
    private const string BoundCustomerId = "rwCommerceBoundCustomerId";
    private const string AssignmentReference = "rwCommerceAssignmentReference";
    private const string AssignmentLink = "rwCommerceAssignmentLink";
    private const string CartEvent = "cart";
    private const string OrderEvent = "order";
    private const string AssignmentEvent = "checkout identity";
    private const string LoginEvent = "member identity";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private readonly HashSet<Guid> _purchases = [];
    private readonly HashSet<(Guid Order, string Reference, string Temporary)> _assignments = [];

    public Task SavingAsync(CommerceOrder order, CancellationToken token)
    {
        return SafelyAsync(CartEvent, order.Id, async bounded =>
        {
            IUnitOfWork? unit = units.Current;
            if (unit == null)
            {
                return;
            }

            while (unit.Outer is { } outer)
            {
                unit = outer;
            }

            bool isFinalizing = order.IsFinalizing || order.IsProcessing || order.IsFinalized;
            await CaptureIdentityAsync(order, isFinalizing, bounded);

            var key = $"Relewise.Commerce.Cart.{order.Id}";
            if (isFinalizing || unit.Items.ContainsKey(key))
            {
                return;
            }

            OrderReadOnly? previous = order.IsNew ? null : await orders.GetOrderAsync(order.Id).WaitAsync(bounded);
            var committed = new BasketCommittedNotification(
                order.Id, previous == null ? null : BasketSnapshot.Read(previous, lineIds));
            unit.Items[key] = committed;
            unit.QueueNotification(committed);
        }, token);
    }

    public Task FinalizedAsync(OrderReadOnly order, CancellationToken token)
    {
        return SafelyAsync(OrderEvent, order.Id, async bounded =>
        {
            if (!_purchases.Add(order.Id))
            {
                return;
            }

            // Commerce publishes this notification after the outer unit commits. Its order snapshot can
            // predate OrderSaving, so read the committed identity and totals for a server-side callback.
            OrderReadOnly saved = await orders.GetOrderAsync(order.Id).WaitAsync(bounded) ?? order;
            if (OrderUser(saved) is not { } user)
            {
                return;
            }

            BasketSnapshot basket = BasketSnapshot.Read(saved, lineIds);
            Money subtotal = await SubtotalAsync(basket, bounded);
            await SendAsync(new RelewiseOrder(user, subtotal, saved.OrderNumber, basket.Items()), bounded);
        }, token);
    }

    public Task AssignedAsync(Guid orderId, string? reference, CancellationToken token)
    {
        return SafelyAsync(AssignmentEvent, orderId, async bounded =>
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                return;
            }

            // An earlier assignment in this unit of work can also generate a notification.
            OrderReadOnly? saved = await orders.GetOrderAsync(orderId).WaitAsync(bounded);
            if (saved == null || saved.CustomerInfo.CustomerReference != reference ||
                Property(saved, AssignmentLink) != reference ||
                Property(saved, TemporaryId) is not { } temporary ||
                Property(saved, AuthenticatedId) is not { } customer ||
                !_assignments.Add((orderId, reference, temporary)))
            {
                return;
            }

            await LinkAsync(temporary, customer, bounded);
        }, token);
    }

    public Task MemberLoginAsync(Guid? memberKey, CancellationToken token)
    {
        return SafelyAsync(LoginEvent, orderId: null, async bounded =>
        {
            if (memberKey == null || memberKey == Guid.Empty)
            {
                return;
            }

            User located = await visitor.GetUserAsync(bounded);
            if (Present(located.TemporaryId) is not { } temporary)
            {
                return;
            }

            string? customer = await ResolveCustomerAsync(memberKey.Value.ToString("D"), bounded);
            if (customer != null)
            {
                await LinkAsync(temporary, customer, bounded);
            }
        }, token);
    }

    private async Task CaptureIdentityAsync(CommerceOrder order, bool finalizing, CancellationToken token)
    {
        string? temporary = Property(order, TemporaryId);
        string? authenticated = Property(order, AuthenticatedId);
        string? storedReference = Property(order, AssignmentReference);
        string? reference = Present(order.CustomerInfo.CustomerReference);

        bool useLocator = !finalizing && visitor.HasRequest;
        if (useLocator)
        {
            User located = await visitor.GetUserAsync(token);
            temporary = Present(located.TemporaryId);
            authenticated = Present(located.AuthenticatedId);
        }

        string? boundCustomer = temporary == Property(order, BoundTemporaryId)
            ? Property(order, BoundCustomerId)
            : null;
        boundCustomer ??= visitor.BoundCustomer(temporary);

        var changes = new Dictionary<string, PropertyValue>();
        Change(AssignmentReference, reference);

        if (reference != storedReference)
        {
            string? customer = reference != null && (temporary != null || authenticated != null)
                ? await ResolveCustomerAsync(reference, token)
                : null;
            bool mayLink = customer != null && temporary != null && boundCustomer == null;
            Change(AssignmentLink, mayLink ? reference : null);

            if (mayLink)
            {
                boundCustomer = customer;
            }

            authenticated = reference != null ? customer : useLocator ? authenticated : null;
        }
        else if (reference != null && (authenticated != null || temporary != null))
        {
            // Keep the verified checkout identity across later basket edits and payment callbacks.
            authenticated = Property(order, AuthenticatedId) ?? await ResolveCustomerAsync(reference, token);
        }

        if (temporary != null && boundCustomer != null)
        {
            Change(BoundTemporaryId, temporary);
            Change(BoundCustomerId, boundCustomer);
            if (authenticated != null && authenticated != boundCustomer)
            {
                temporary = null;
            }
        }

        Change(TemporaryId, temporary);
        Change(AuthenticatedId, authenticated);

        if (changes.Count > 0)
        {
            await order.SetPropertiesAsync(changes);
        }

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
        return SafelyAsync(CartEvent, orderId, async bounded =>
        {
            OrderReadOnly? saved = await orders.GetOrderAsync(orderId).WaitAsync(bounded);
            if (saved == null || saved.IsFinalizing || saved.IsProcessing || saved.IsFinalized ||
                OrderUser(saved) is not { } user)
            {
                return;
            }

            BasketSnapshot basket = BasketSnapshot.Read(saved, lineIds);
            if (basket.ChangedFrom(previous))
            {
                Money subtotal = await SubtotalAsync(basket, bounded);
                await SendAsync(new Cart(user, subtotal, basket.Items()), bounded);
            }
        }, token);
    }

    private async Task<string?> ResolveCustomerAsync(string reference, CancellationToken token)
    {
        return Present(await customerIds.ResolveAsync(reference, token).WaitAsync(token));
    }

    private async Task LinkAsync(string temporary, string customer, CancellationToken token)
    {
        if (visitor.BoundCustomer(temporary) == null)
        {
            visitor.Remember(temporary, customer);
            await SendAsync(new UserUpdate(User.ByAuthenticatedId(customer, temporary)), token);
        }
    }

    private async Task<Money> SubtotalAsync(BasketSnapshot basket, CancellationToken token)
    {
        CurrencyReadOnly currency = await currencies.GetCurrencyAsync(basket.CurrencyId).WaitAsync(token)
            ?? throw new InvalidOperationException($"Currency '{basket.CurrencyId}' is unavailable.");

        return new Money(currency.Code, basket.Subtotal);
    }

    private Task SendAsync(Trackable request, CancellationToken token)
    {
        ITracker? tracker = export.GetTrackerOrNull();
        return tracker?.TrackAsync([request], token).WaitAsync(token) ?? Task.CompletedTask;
    }

    private async Task SafelyAsync(
        string eventType,
        Guid? orderId,
        Func<CancellationToken, Task> action,
        CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Timeout);
            await action(timeout.Token);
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
