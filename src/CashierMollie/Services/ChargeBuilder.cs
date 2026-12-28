using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Exceptions;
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
    private readonly string _idempotencyKey;

    /// <summary>
    /// How long after a request was sent it may still be running. Before that, a payment Mollie
    /// does not show yet is not sent again.
    /// </summary>
    internal static readonly TimeSpan ResendAfter = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A request is sent this long after its claim (<c>AttemptedAt</c>) at most. A process held up
    /// for longer gives up, so it cannot send after a repeat took the charge over. Well below
    /// <see cref="ResendAfter"/>, which leaves room for clocks that differ between instances.
    /// </summary>
    internal static readonly TimeSpan SendWithin = TimeSpan.FromMinutes(1);

    /// <summary>The longest key accepted.</summary>
    private const int MaxKeyLength = 255;

    /// <summary>
    /// Creates a new <see cref="ChargeBuilder{TKey}"/>.
    /// </summary>
    /// <param name="db">The CashierMollie database context.</param>
    /// <param name="mollieClient">The Mollie API client facade.</param>
    /// <param name="eventDispatcher">The event dispatcher for lifecycle events.</param>
    /// <param name="options">CashierMollie configuration options.</param>
    /// <param name="owner">The billable entity being charged.</param>
    /// <param name="amount">The charge amount (must be positive).</param>
    /// <param name="idempotencyKey">Your identifier for this intended charge, e.g. an order id.</param>
    public ChargeBuilder(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        CashierMollieOptions options,
        IBillable<TKey> owner,
        decimal amount,
        string idempotencyKey)
        : this(db, mollieClient, eventDispatcher, options, owner, amount, idempotencyKey, NullLogger.Instance, TimeProvider.System)
    {
    }

    internal ChargeBuilder(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        CashierMollieOptions options,
        IBillable<TKey> owner,
        decimal amount,
        string idempotencyKey,
        ILogger logger,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        // Mollie takes two decimals at most; a rounded payment would not match the stored charge.
        if (decimal.Round(amount, 2) != amount)
            throw new ArgumentException("The amount can have two decimal places at most.", nameof(amount));
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(idempotencyKey.Length, MaxKeyLength, nameof(idempotencyKey));
        _idempotencyKey = idempotencyKey;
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
    public async Task<ChargeResult<TKey>> CreateAsync(CancellationToken ct = default)
    {
        RefuseTransaction();
        var keyHash = Hash(_idempotencyKey);
        var fingerprint = Fingerprint();

        if (await FindAsync(keyHash, ct) is { } known)
            return await RepeatAsync(known, fingerprint, ct);

        var createdCustomer = string.IsNullOrEmpty(_owner.MollieCustomerId);
        if (createdCustomer)
        {
            var customer = await _mollieClient.CreateCustomerAsync(
                _owner.Name ?? "", _owner.Email, ct);
            _owner.MollieCustomerId = customer.Id;
        }

        // Stored before Mollie is asked: whatever happens next, a repeat finds this row.
        var charge = new Charge<TKey>
        {
            OwnerId = _owner.Id,
            IdempotencyKey = _idempotencyKey,
            KeyHash = keyHash,
            Fingerprint = fingerprint,
            Reference = Guid.NewGuid().ToString("N"),
            MollieCustomerId = _owner.MollieCustomerId!,
            MollieMandateId = string.IsNullOrEmpty(_owner.MollieMandateId) ? null : _owner.MollieMandateId,
            Amount = _amount,
            Currency = _options.Currency,
            AttemptedAt = _time.GetUtcNow(),
            CreatedAt = _time.GetUtcNow(),
        };
        _db.Charges.Add(charge);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The unique index: a concurrent call with this key stored its row first.
            _db.Entry(charge).State = EntityState.Detached;
            if (await FindAsync(keyHash, ct) is not { } winner)
                throw;
            if (createdCustomer)
                _owner.MollieCustomerId = winner.MollieCustomerId; // the charge runs on theirs, not ours
            return await RepeatAsync(winner, fingerprint, ct);
        }

        return await SendAsync(charge, ct);
    }

    // Inside a transaction the stored intent would roll back with it, while the charge would not.
    private void RefuseTransaction()
    {
        if (_db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
        {
            throw new InvalidOperationException(
                "A charge cannot be created inside a database transaction: its record must be saved before Mollie is called.");
        }
    }

    private async Task<Charge<TKey>?> FindAsync(string keyHash, CancellationToken ct)
    {
        var ownerId = _owner.Id;
        var charge = await _db.Charges.FirstOrDefaultAsync(c => c.OwnerId.Equals(ownerId) && c.KeyHash == keyHash, ct);
        if (charge is not null)
            await _db.Entry(charge).ReloadAsync(ct);
        return charge;
    }

    private async Task<ChargeResult<TKey>> RepeatAsync(Charge<TKey> charge, string fingerprint, CancellationToken ct)
    {
        if (charge.Fingerprint != fingerprint)
        {
            throw new ChargeConflictException(
                $"The key '{_idempotencyKey}' was used for another amount, currency, description or metadata.");
        }

        if (string.IsNullOrEmpty(_owner.MollieCustomerId))
            _owner.MollieCustomerId = charge.MollieCustomerId;

        if (charge.MolliePaymentId is { } recordedId)
        {
            var checkout = charge.MollieMandateId is null
                ? (await _mollieClient.GetPaymentAsync(recordedId, ct)).Links?.Checkout?.Href
                : null;
            return await RecordAsync(charge, recordedId, "open", checkout);
        }

        // Never charge again on a guess: ask Mollie first.
        Mollie.Api.Models.Payment.Response.PaymentResponse? found;
        try
        {
            found = await _mollieClient.FindCustomerPaymentAsync(charge.MollieCustomerId,
                ChargeRecords.MetadataKey, charge.Reference, charge.CreatedAt.AddDays(-1), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !MollieCredentialsRejectedException.IsRejection(ex))
        {
            await ReportUnresolvedAsync(charge, ex, ct);
            throw new ChargeUnresolvedException(
                $"Mollie could not be asked about the charge '{_idempotencyKey}'; repeat later with the same key.", ex);
        }

        if (found is not null)
            return await RecordAsync(charge, found.Id, found.Status ?? "open", found.Links?.Checkout?.Href);

        if (_time.GetUtcNow() - charge.AttemptedAt < ResendAfter)
            throw StillRunning();

        charge.AttemptedAt = _time.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(charge).State = EntityState.Detached;
            throw StillRunning();
        }

        return await SendAsync(charge, ct);
    }

    private ChargeUnresolvedException StillRunning() => new(
        $"The charge '{_idempotencyKey}' may still be in progress; repeat later with the same key.");

    private async Task<ChargeResult<TKey>> SendAsync(Charge<TKey> charge, CancellationToken ct)
    {
        var metadata = new Dictionary<string, string>(_metadata ?? [])
        {
            [ChargeRecords.MetadataKey] = charge.Reference,
        };
        Mollie.Api.Models.Payment.Response.PaymentResponse payment;
        // Last thing before the call: whoever was held up since the claim must not send.
        if (_time.GetUtcNow() - charge.AttemptedAt >= SendWithin)
            throw StillRunning();
        try
        {
            using var keyScope = MollieIdempotency.Use("cashier-charge-" + charge.Reference);
            payment = charge.MollieMandateId is { } mandateId
                ? await _mollieClient.CreateRecurringPaymentAsync(charge.MollieCustomerId, mandateId,
                    charge.Amount, charge.Currency, _description, _options.EffectiveWebhookUrl, metadata, ct)
                : await _mollieClient.CreateFirstPaymentAsync(charge.MollieCustomerId, charge.Amount,
                    charge.Currency, _description, _options.FirstPaymentRedirectUrl,
                    _options.EffectiveWebhookUrl, metadata, ct);
        }
        catch (Exception ex) when (ManagedBillingEngine<TKey>.IsRefusal(ex) || MollieCredentialsRejectedException.IsRejection(ex))
        {
            // Mollie said no, so nothing was charged and the key is free again.
            _db.Charges.Remove(charge);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateException)
            {
                _db.Entry(charge).State = EntityState.Detached;
            }

            if (MollieCredentialsRejectedException.IsRejection(ex))
                throw new MollieCredentialsRejectedException(ex);
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogChargeNoAnswer(_logger, _idempotencyKey, charge.Reference, ex);
            throw new ChargeUnresolvedException(
                $"No answer from Mollie for the charge '{_idempotencyKey}'; repeat later with the same key.", ex);
        }

        return await RecordAsync(charge, payment.Id, payment.Status ?? "open",
            charge.MollieMandateId is null ? payment.Links?.Checkout?.Href : null);
    }

    private async Task<ChargeResult<TKey>> RecordAsync(Charge<TKey> charge, string molliePaymentId, string status,
        string? checkoutUrl)
    {
        var (payment, order, outbox) = await ChargeRecords.RecordAsync(_db, charge, molliePaymentId, status,
            _time.GetUtcNow(), Outbox, _logger);
        var result = new ChargeResult<TKey>(payment, order, checkoutUrl, checkoutUrl is not null);

        // Through the outbox: the customer is charged now, so a throwing handler must not make
        // this call throw. Its event is dispatched again later.
        try
        {
            await outbox.DispatchRecordedAsync(CancellationToken.None, afterCharge: true);
        }
        catch (Exception ex)
        {
            LogEventsAfterChargeFailed(_logger, molliePaymentId, ex);
        }

        return result;
    }

    private async Task ReportUnresolvedAsync(Charge<TKey> charge, Exception error, CancellationToken ct)
    {
        LogChargeUnresolved(_logger, _idempotencyKey, charge.Reference, error);
        try
        {
            charge.UnresolvedSince ??= _time.GetUtcNow();
            var outbox = Outbox();
            await outbox.RecordAsync(ChargeRecords.Unresolved(charge, error.Message),
                $"ChargeUnresolved:{charge.Id}", ct);
            await _db.SaveChangesAsync(ct);
            await outbox.DispatchRecordedAsync(ct, afterCharge: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogReportFailed(_logger, _idempotencyKey, ex);
        }
    }

    private OutboxService<TKey> Outbox() => new(_db, _eventDispatcher, _options.Outbox, _logger, _time);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Charge {MolliePaymentId} is recorded, but dispatching its events failed")]
    private static partial void LogEventsAfterChargeFailed(ILogger logger, string molliePaymentId, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Charge '{Key}' (cashier_charge {Reference}): the outcome is unknown and Mollie could not be asked. "
            + "Do not charge again under a new key. Repeat with the same key once Mollie answers, "
            + "or look for the reference in the Mollie dashboard")]
    private static partial void LogChargeUnresolved(ILogger logger, string key, string reference, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Charge '{Key}' (cashier_charge {Reference}): no answer from Mollie, the customer may have been charged. "
            + "Do not charge again under a new key; repeat with the same key")]
    private static partial void LogChargeNoAnswer(ILogger logger, string key, string reference, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Charge '{Key}': reporting it as unresolved failed")]
    private static partial void LogReportFailed(ILogger logger, string key, Exception ex);

    private static string Hash(string value) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    // JSON, so that no separator inside a description can shift one field into the next.
    private string Fingerprint() => Hash(System.Text.Json.JsonSerializer.Serialize(new object?[]
    {
        _amount.ToString("0.00##########", System.Globalization.CultureInfo.InvariantCulture),
        _options.Currency,
        _description,
        _metadata?.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new[] { p.Key, p.Value }).ToArray(),
    }));
}
