using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Requests;
using Relewise.Integrations.Umbraco.Commerce;
using Relewise.Integrations.Umbraco.Commerce.Tracking;
using Relewise.Integrations.Umbraco.Services;
using Umbraco.Commerce.Common;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.Services;
using RelewiseOrder = Relewise.Client.DataTypes.Order;

namespace Relewise.Integrations.Umbraco.Tests.Commerce.Tracking;

public class CommerceTrackingTests
{
    private readonly Guid _storeId = Guid.NewGuid();
    private readonly Guid _orderId = Guid.NewGuid();
    private readonly Guid _currencyId = Guid.NewGuid();
    private readonly Mock<IOrderService> _orders = new();
    private readonly Mock<IRelewiseUserLocator> _locator = new();
    private readonly HttpContextAccessor _http = new();
    private readonly List<Trackable> _events = [];

    [Theory]
    [InlineData("guest", null)]
    [InlineData(null, "crm-42")]
    [InlineData("guest", "crm-42")]
    public async Task LocatorAloneDeterminesCartAndCallbackIdentity(string? temporary, string? authenticated)
    {
        _http.HttpContext = new DefaultHttpContext();
        User user = authenticated == null
            ? User.ByTemporaryId(temporary!)
            : temporary == null
                ? User.ByAuthenticatedId(authenticated)
                : User.ByAuthenticatedId(authenticated, temporary);
        _locator.Setup(locator => locator.GetUserAsync()).ReturnsAsync(user);
        CommerceTracking tracking = Tracking();
        OrderState state = BasketState(quantity: 1m, lineTotal: 42m, subtotal: 39m);
        CommerceTestEntities.Set(state, nameof(OrderState.CustomerReference), "commerce-customer");

        OrderReadOnly saved = await SaveIdentityAsync(tracking, state);
        Assert.True(Assert.Single(saved.Properties).Value.IsServerSideOnly);
        Assert.Equal(0, _http.HttpContext.Response.Headers.SetCookie.Count);
        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(saved);
        await tracking.SendCartAsync(_orderId, previous: null, CancellationToken.None);

        _http.HttpContext = null;
        Assert.Empty(await tracking.IdentityChangesAsync(saved));
        await tracking.FinalizedAsync(saved, CancellationToken.None);

        Assert.Collection(
            _events,
            item => CheckUser(Assert.IsType<Cart>(item).User!),
            item => CheckUser(Assert.IsType<RelewiseOrder>(item).User!));
        _locator.Verify(locator => locator.GetUserAsync(), Times.Once);

        void CheckUser(User actual)
        {
            Assert.Equal(authenticated, actual.AuthenticatedId);
            Assert.Equal(authenticated == null ? temporary : null, actual.TemporaryId);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LatestBasketSaveReplacesOrClearsPreviousIdentity(bool anonymous)
    {
        _http.HttpContext = new DefaultHttpContext();
        _locator.SetupSequence(locator => locator.GetUserAsync())
            .ReturnsAsync(User.ByTemporaryId("guest"))
            .ReturnsAsync(User.ByAuthenticatedId("account-1"))
            .ReturnsAsync(anonymous ? User.Anonymous() : User.ByTemporaryId("new-guest"));
        CommerceTracking tracking = Tracking();
        OrderState state = BasketState(quantity: 1m, lineTotal: 42m, subtotal: 39m);

        await SaveIdentityAsync(tracking, state);
        OrderReadOnly signedIn = await SaveIdentityAsync(tracking, state);
        Assert.Equal("account-1", signedIn.Properties["rwCommerceAuthenticatedId"].Value);
        Assert.Equal(string.Empty, signedIn.Properties["rwCommerceTemporaryId"].Value);
        OrderReadOnly saved = await SaveIdentityAsync(tracking, state);
        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(saved);

        _http.HttpContext = null;
        await tracking.SendCartAsync(_orderId, previous: null, CancellationToken.None);
        await tracking.FinalizedAsync(signedIn, CancellationToken.None);

        if (anonymous)
        {
            Assert.Empty(_events);
        }
        else
        {
            Assert.Collection(
                _events,
                item => Assert.Equal("new-guest", Assert.IsType<Cart>(item).User!.TemporaryId),
                item => Assert.Equal("new-guest", Assert.IsType<RelewiseOrder>(item).User!.TemporaryId));
        }
    }

    private static async Task<OrderReadOnly> SaveIdentityAsync(CommerceTracking tracking, OrderState state)
    {
        var order = CommerceTestEntities.Create<OrderReadOnly>(state);
        foreach ((string key, PropertyValue value) in await tracking.IdentityChangesAsync(order))
        {
            state.Properties[key] = value;
        }

        return CommerceTestEntities.Create<OrderReadOnly>(state);
    }

    [Fact]
    public async Task SendsDiscountedBasketWithExactIdsAndAnEmptySnapshotWhenLastItemIsRemoved()
    {
        _http.HttpContext = null;
        CommerceTracking tracking = Tracking();
        OrderReadOnly added = Basket(quantity: 1.5m, lineTotal: 42m, subtotal: 39m);
        OrderReadOnly changed = Basket(quantity: 2m, lineTotal: 56m, subtotal: 52m);
        OrderReadOnly empty = Basket(quantity: 0m, lineTotal: 0m, subtotal: 0m);
        var ids = new OrderLineIdResolverStub();

        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(added);
        await tracking.SendCartAsync(_orderId, previous: null, CancellationToken.None);
        await tracking.SendCartAsync(_orderId, BasketSnapshot.Read(added, ids), CancellationToken.None);

        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(changed);
        await tracking.SendCartAsync(_orderId, BasketSnapshot.Read(added, ids), CancellationToken.None);

        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(empty);
        await tracking.SendCartAsync(_orderId, BasketSnapshot.Read(changed, ids), CancellationToken.None);

        Cart[] carts = _events.Cast<Cart>().ToArray();
        Assert.Equal(3, carts.Length);
        LineItem line = Assert.Single(carts[0].LineItems!);
        Assert.Equal("catalog-product", line.Product.Id);
        Assert.Equal("catalog-variant", line.Variant!.Id);
        Assert.Equal(1.5f, line.Quantity);
        Assert.Equal(42m, line.LineTotal);
        Assert.Equal("GBP", carts[0].Subtotal!.Currency.Value);
        Assert.Equal(39m, carts[0].Subtotal!.Amount);
        Assert.Equal("guest", carts[0].User!.TemporaryId);
        Assert.Equal(2f, Assert.Single(carts[1].LineItems!).Quantity);
        Assert.Empty(carts[2].LineItems!);
        Assert.Equal(0m, carts[2].Subtotal!.Amount);
    }

    [Fact]
    public async Task PaymentCallbackUsesStoredIdentityAndDeduplicatesFinalizationInTheScope()
    {
        _http.HttpContext = null;
        OrderReadOnly saved = Basket(quantity: 1m, lineTotal: 42m, subtotal: 39m, signedIn: true);
        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(saved);
        CommerceTracking tracking = Tracking();

        await tracking.FinalizedAsync(saved, CancellationToken.None);
        await tracking.FinalizedAsync(saved, CancellationToken.None);

        var order = Assert.IsType<RelewiseOrder>(Assert.Single(_events));
        Assert.Equal("acceptance-order", order.OrderNumber);
        Assert.Equal("account-1", order.User!.AuthenticatedId);
        Assert.Equal(39m, order.Subtotal.Amount);
        Assert.Equal(42m, Assert.Single(order.LineItems).LineTotal);
        _locator.Verify(locator => locator.GetUserAsync(), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BasketDeliveryHonorsRequestAndNotificationCancellation(bool cancelRequest)
    {
        using var request = new CancellationTokenSource();
        using var notification = new CancellationTokenSource();
        _http.HttpContext = new DefaultHttpContext { RequestAborted = request.Token };
        _orders.Setup(service => service.GetOrderAsync(_orderId))
            .ReturnsAsync(Basket(quantity: 1m, lineTotal: 42m, subtotal: 39m));

        Action cancel = (cancelRequest ? request : notification).Cancel;
        var cancelled = false;
        CommerceTracking tracking = Tracking(token =>
        {
            cancel();
            cancelled = token.IsCancellationRequested;
            token.ThrowIfCancellationRequested();
        });

        await tracking.SendCartAsync(_orderId, previous: null, notification.Token);

        Assert.True(cancelled);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task PurchaseUsesNotificationTokenEvenWhenRequestIsAborted()
    {
        using var notification = new CancellationTokenSource();
        _http.HttpContext = new DefaultHttpContext { RequestAborted = new CancellationToken(canceled: true) };
        OrderReadOnly saved = Basket(quantity: 1m, lineTotal: 42m, subtotal: 39m);
        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(saved);

        CancellationToken received = default;
        CommerceTracking tracking = Tracking(token => received = token);
        await tracking.FinalizedAsync(saved, notification.Token);

        Assert.Equal(notification.Token, received);
        Assert.IsType<RelewiseOrder>(Assert.Single(_events));
    }

    private CommerceTracking Tracking(Action<CancellationToken>? onSend = null)
    {
        var currencies = new Mock<ICurrencyService>();
        currencies.Setup(service => service.GetCurrencyAsync(_currencyId))
            .ReturnsAsync(CommerceTestEntities.Currency(_currencyId, _storeId, "GBP"));
        var tracker = new Mock<ITracker>();
        tracker.Setup(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Trackable>, CancellationToken>((events, token) =>
            {
                onSend?.Invoke(token);
                _events.AddRange(events);
            })
            .Returns(Task.CompletedTask);
        var export = new Mock<IExportContentService>();
        export.Setup(value => value.GetTrackerOrNull()).Returns(tracker.Object);

        return new CommerceTracking(
            Mock.Of<IUnitOfWorkProvider>(),
            _orders.Object,
            currencies.Object,
            new OrderLineIdResolverStub(),
            _locator.Object,
            _http,
            export.Object,
            NullLogger<CommerceTracking>.Instance);
    }

    private OrderReadOnly Basket(
        decimal quantity,
        decimal lineTotal,
        decimal subtotal,
        bool signedIn = false)
    {
        OrderState state = BasketState(quantity, lineTotal, subtotal);
        state.Properties.Add(
            signedIn ? "rwCommerceAuthenticatedId" : "rwCommerceTemporaryId",
            new PropertyValue(signedIn ? "account-1" : "guest", isServerSideOnly: true));

        return CommerceTestEntities.Create<OrderReadOnly>(state);
    }

    private OrderState BasketState(decimal quantity, decimal lineTotal, decimal subtotal)
    {
        var state = CommerceTestEntities.Create<OrderState>(arguments: [_storeId, _orderId, _currencyId, false]);
        OrderSubtotalPrice subtotalPrice = OrderSubtotalPrice.ZeroValue(_currencyId);
        CommerceTestEntities.Set(
            subtotalPrice, nameof(OrderSubtotalPrice.Value), new Price(subtotal, 10m, _currencyId));
        CommerceTestEntities.Set(state, nameof(OrderState.SubtotalPrice), subtotalPrice.AsReadOnly());
        CommerceTestEntities.Set(state, nameof(OrderState.OrderNumber), "acceptance-order");

        if (quantity > 0m)
        {
            var line = CommerceTestEntities.Create<OrderLineState>(
                _storeId, _orderId, _currencyId, Guid.NewGuid());
            OrderLineTotalPrice totalPrice = OrderLineTotalPrice.ZeroValue(_currencyId);
            CommerceTestEntities.Set(
                totalPrice, nameof(OrderLineTotalPrice.Value), new Price(lineTotal, 11m, _currencyId));
            CommerceTestEntities.Set(line, nameof(OrderLineState.TotalPrice), totalPrice.AsReadOnly());
            CommerceTestEntities.Set(line, nameof(OrderLineState.Quantity), quantity);
            state.OrderLines.Add(line);
        }

        return state;
    }

    private sealed class OrderLineIdResolverStub : IRelewiseOrderLineIdResolver
    {
        public ProductAndVariantId Resolve(OrderLineReadOnly line)
        {
            return new ProductAndVariantId("catalog-product", "catalog-variant");
        }
    }
}
