using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CashierMollie.Services;

/// <summary>
/// Fluent builder for creating one-off charges (non-subscription payments).
/// If the owner has a valid mandate, a direct recurring payment is created.
/// Otherwise a first-payment checkout flow is initiated.
/// </summary>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public partial class ChargeBuilder<TKey> : IChargeBuilder<TKey> where TKey : IEquatable<TKey>
{
    private readonly CashierDbContext<TKey> _db;
    private readonly IMollieClientService _mollieClient;
    private readonly ICashierEventDispatcher _eventDispatcher;
    private readonly CashierMollieOptions _options;
    private readonly IBillable<TKey> _owner;
    private readonly decimal _amount;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    private string _description = "One-off charge";
    private Dictionary<string, string>? _metadata;
    private string? _idempotencyKey;

    /// <summary>
    /// Creates a new <see cref="ChargeBuilder{TKey}"/>.
    /// </summary>
    /// <param name="db">The CashierMollie database context.</param>
    /// <param name="mollieClient">The Mollie API client facade.</param>
    /// <param name="eventDispatcher">The event dispatcher for lifecycle events.</param>
    /// <param name="options">CashierMollie configuration options.</param>
    /// <param name="owner">The billable entity being charged.</param>
    /// <param name="amount">The charge amount (must be positive).</param>
    public ChargeBuilder(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        CashierMollieOptions options,
        IBillable<TKey> owner,
        decimal amount)
        : this(db, mollieClient, eventDispatcher, options, owner, amount, NullLogger.Instance, TimeProvider.System)
    {
    }

    internal ChargeBuilder(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        CashierMollieOptions options,
        IBillable<TKey> owner,
        decimal amount,
        ILogger logger,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        _db = db;
        _mollieClient = mollieClient;
        _eventDispatcher = eventDispatcher;
        _options = options;
        _owner = owner;
        _amount = amount;
        _logger = logger;
        _time = time;
    }

    /// <inheritdoc />
    public IChargeBuilder<TKey> WithDescription(string description)
    {
        _description = description;
        return this;
    }

    /// <inheritdoc />
    public IChargeBuilder<TKey> WithMetadata(Dictionary<string, string> metadata)
    {
        MetadataJson.RejectReservedKeys(metadata);
        _metadata = new Dictionary<string, string>(metadata); // a later change by the caller cannot add the key
        return this;
    }

    /// <inheritdoc />
    public IChargeBuilder<TKey> WithIdempotencyKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _idempotencyKey = key;
        return this;
    }

    /// <inheritdoc />
    public async Task<ChargeResult<TKey>> CreateAsync(CancellationToken ct = default)
    {
        // Ensure Mollie customer exists
        if (string.IsNullOrEmpty(_owner.MollieCustomerId))
        {
            var customer = await _mollieClient.CreateCustomerAsync(
                _owner.Name ?? "", _owner.Email, ct);
            _owner.MollieCustomerId = customer.Id;
        }

        // Create payment via Mollie. With a key, Mollie answers a repeat within one hour with the
        // first payment instead of charging again.
        string? checkoutUrl = null;
        bool requiresAction = false;
        Mollie.Api.Models.Payment.Response.PaymentResponse molliePayment;
        using var keyScope = _idempotencyKey is null ? null : MollieIdempotency.Use(MollieKey(_idempotencyKey));

        if (!string.IsNullOrEmpty(_owner.MollieMandateId))
        {
            // Has mandate — direct charge (recurring)
            molliePayment = await _mollieClient.CreateRecurringPaymentAsync(
                _owner.MollieCustomerId!, _owner.MollieMandateId,
                _amount, _options.Currency, _description, _options.EffectiveWebhookUrl,
                _metadata, ct);
        }
        else
        {
            // No mandate — checkout flow (first payment)
            molliePayment = await _mollieClient.CreateFirstPaymentAsync(
                _owner.MollieCustomerId!, _amount, _options.Currency,
                _description, _options.FirstPaymentRedirectUrl, _options.EffectiveWebhookUrl,
                _metadata, ct);
            checkoutUrl = molliePayment.Links?.Checkout?.Href;
            requiresAction = true;
        }

        keyScope?.Dispose();

        // A repeat of a charge already recorded: return that one, record nothing twice.
        if (_idempotencyKey is not null && await RecordedAsync(molliePayment.Id, ct) is { } earlier)
            return new ChargeResult<TKey>(earlier.Payment, earlier.Order, checkoutUrl, requiresAction);

        // The order is created after the call, so a repeat that Mollie answered with the first
        // payment leaves no second order behind.
        var order = new Order<TKey>
        {
            OwnerId = _owner.Id,
            Currency = _options.Currency,
            Subtotal = _amount,
            Total = _amount,
            TotalDue = _amount,
        };
        _db.Orders.Add(order);

        // Create local payment record
        var localPayment = new Payment<TKey>
        {
            OwnerId = _owner.Id,
            MolliePaymentId = molliePayment.Id,
            Status = molliePayment.Status ?? "open",
            Amount = _amount,
            Currency = _options.Currency,
        };
        _db.Payments.Add(localPayment);

        order.MolliePaymentId = molliePayment.Id;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (_idempotencyKey is not null)
        {
            // A concurrent repeat recorded the same Mollie payment first (the id is unique).
            _db.Entry(localPayment).State = EntityState.Detached;
            _db.Entry(order).State = EntityState.Detached;
            if (await RecordedAsync(molliePayment.Id, ct) is not { } concurrent)
                throw;
            return new ChargeResult<TKey>(concurrent.Payment, concurrent.Order, checkoutUrl, requiresAction);
        }

        // Through the outbox: the customer is charged now, so a throwing handler must not make
        // this call throw (a caller would charge again). Its event is dispatched again later.
        var outbox = new OutboxService<TKey>(_db, _eventDispatcher, _options.Outbox, _logger, _time);
        await outbox.RecordAsync(new OrderCreated<TKey>(order.Id, _owner.Id), $"OrderCreated:{order.Id}", ct);
        await PaymentEvents.RecordIfFinalAsync(outbox, localPayment, null, ct);
        try
        {
            await outbox.DispatchRecordedAsync(ct, afterCharge: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The charge and its records are saved; throwing now would invite a second charge.
            // Reached with the outbox off or its table missing (a handler's exception, not
            // dispatched again), or when the webhook stored the same event first.
            LogEventsAfterChargeFailed(_logger, molliePayment.Id, ex);
        }

        return new ChargeResult<TKey>(localPayment, order, checkoutUrl, requiresAction);
    }

    private async Task<(Payment<TKey> Payment, Order<TKey> Order)?> RecordedAsync(string molliePaymentId,
        CancellationToken ct)
    {
        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.MolliePaymentId == molliePaymentId, ct);
        var order = payment is null ? null
            : await _db.Orders.FirstOrDefaultAsync(o => o.MolliePaymentId == molliePaymentId, ct);
        return payment is null || order is null ? null : (payment, order);
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Charge {MolliePaymentId} is recorded, but dispatching its events failed")]
    private static partial void LogEventsAfterChargeFailed(ILogger logger, string molliePaymentId, Exception ex);

    /// <summary>
    /// The caller's key, bound to what is charged: the same key with another amount, currency or
    /// payer is a different charge, not a repeat.
    /// </summary>
    private string MollieKey(string key)
    {
        var request = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{key}|{_owner.MollieCustomerId}|{_owner.MollieMandateId}|{_options.Currency}|{_amount:0.00}");
        return "cashier-charge-" + Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request)), 0, 16);
    }
}
