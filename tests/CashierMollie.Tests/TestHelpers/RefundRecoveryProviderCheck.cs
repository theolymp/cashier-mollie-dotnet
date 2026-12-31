using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Exceptions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CashierMollie.Tests.TestHelpers;

/// <summary>A lost Mollie answer, resumed, against a real database provider.</summary>
internal static class RefundRecoveryProviderCheck
{
    public static async Task LostAnswer_IsRecordedOnce(Func<CashierDbContext<string>> newContext)
    {
        var fake = new FakeMollieClient();
        var customer = await fake.CreateCustomerAsync("u1");
        var made = await fake.CreateRecurringPaymentAsync(customer.Id, fake.AddMandate(customer.Id), 10m, "EUR",
            "x", "https://example.test/hook");
        fake.SetPaymentStatus(made.Id, "paid");

        var mollie = Substitute.For<IMollieClientService>();
        mollie.GetPaymentAsync(default!, default).ReturnsForAnyArgs(c => fake.GetPaymentAsync(c.ArgAt<string>(0)));
        mollie.ListRefundsAsync(default!, default).ReturnsForAnyArgs(c => fake.ListRefundsAsync(c.ArgAt<string>(0)));
        mollie.CreateRefundAsync(default!, default, default!, default, default, default).ReturnsForAnyArgs(async c =>
        {
            await fake.CreateRefundAsync(c.ArgAt<string>(0), c.ArgAt<decimal>(1), c.ArgAt<string>(2),
                c.ArgAt<string?>(3), c.ArgAt<IReadOnlyDictionary<string, string>?>(4));
            return await Task.FromException<Mollie.Api.Models.Refund.Response.RefundResponse>(
                new HttpRequestException("the answer is lost"));
        });
        RefundService<string> Service(CashierDbContext<string> db) => new(db, mollie,
            Substitute.For<ICashierEventDispatcher>(), Options.Create(new CashierMollieOptions { Currency = "EUR" }),
            NullLogger<RefundService<string>>.Instance);

        await using (var db = newContext())
        {
            var payment = new Payment<string>
            {
                OwnerId = "u1", MolliePaymentId = made.Id, Status = "paid", Amount = 10m, Currency = "EUR",
            };
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<RefundPendingException>(() => Service(db).RefundAsync(payment, "order-1", 4m));
        }

        await using (var db = newContext())
        {
            var request = await db.RefundRequests.SingleAsync();
            request.CreatedAt -= TimeSpan.FromMinutes(6);
            request.SentAt -= TimeSpan.FromMinutes(6);
            await db.SaveChangesAsync();
        }

        await using (var db = newContext())
            Assert.Equal(1, await Service(db).ResumePendingAsync());

        await using var read = newContext();
        var atMollie = Assert.Single(await fake.ListRefundsAsync(made.Id));
        Assert.Equal(atMollie.Id, (await read.Refunds.SingleAsync()).MollieRefundId);
        Assert.Equal(4m, (await read.Payments.SingleAsync()).AmountRefunded);

        var stored = await read.RefundRequests.AsNoTracking().SingleAsync();
        read.RefundRequests.Add(new RefundRequest<string>
        {
            OwnerId = "u1", PaymentId = stored.PaymentId, IdempotencyKey = "order-1", KeyHash = stored.KeyHash,
            Reference = "other", Amount = 1m, Currency = "EUR",
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => read.SaveChangesAsync());
    }
}
