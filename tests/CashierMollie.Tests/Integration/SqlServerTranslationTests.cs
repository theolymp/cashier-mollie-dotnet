using CashierMollie.Data;
using CashierMollie.Models;
using CashierMollie.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;

namespace CashierMollie.Tests.Integration;

/// <summary>
/// Translation and storage against SQL Server, the provider where <c>decimal</c> loses digits.
/// </summary>
/// <remarks>
/// <para>
/// No consumer deploys on SQL Server, which is why this was the gap rather than despite it: the
/// provider nobody runs is the provider nobody notices. These tests exist so that the explicit
/// precision about to be put on the money columns can be shown to change something, on the
/// provider where it matters, instead of being asserted against a model that never reaches a
/// server.
/// </para>
/// <para>
/// See <see cref="SqlServerTestDatabase{TKey}"/> for why a fourth harness exists at all.
/// </para>
/// </remarks>
public class SqlServerTranslationTests
{
    /// <summary>
    /// The harness really reached SQL Server. Without this, a silent fallback to another provider
    /// would leave every other test in this class green while measuring the wrong engine -- the
    /// known-positive for the harness itself, not for the library.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Harness_ReallyUsesSqlServer()
    {
        await using var db = await SqlServerTestServer.CreateAsync<string>();
        await using var ctx = db.NewContext();

        Assert.Equal("Microsoft.EntityFrameworkCore.SqlServer", ctx.Database.ProviderName);
    }

    /// <summary>
    /// The model is expressible as a real SQL Server schema. InMemory accepts models no relational
    /// schema can express, so this is not implied by a green unit suite.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Schema_IsCreatedWithAllSevenCashierTables()
    {
        await using var db = await SqlServerTestServer.CreateAsync<string>();
        await using var ctx = db.NewContext();

        var expected = new[]
        {
            "cashier_subscriptions", "cashier_order_items", "cashier_payments",
            "cashier_orders", "cashier_credits", "cashier_refunds", "cashier_redeemed_coupons",
            "cashier_outbox_events",
        };

        var conn = ctx.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE'";
        var found = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) found.Add(reader.GetString(0));
        }

        // Known-positive for the query itself: an empty result would make the assertion below
        // vacuous for any expectation, so prove rows came back before trusting the membership.
        Assert.NotEmpty(found);
        foreach (var table in expected)
        {
            Assert.Contains(table, found);
        }
    }

    /// <summary>
    /// Every money column carries the precision the model sets, not one the provider chose.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This test asserted the defect until 0.5.0, and flipping it is the record of the fix.</b>
    /// Before, the thirteen mapped <c>decimal</c> properties had no <c>HasPrecision</c> and each
    /// provider picked: unconstrained <c>numeric</c> on PostgreSQL, <c>TEXT</c> on SQLite,
    /// <c>decimal(18,2)</c> here. It asserted <c>(18, 2)</c> and passed. Setting explicit precision
    /// turned it red on the scale, which is exactly what it was written for -- the schema change
    /// had to be visible as a change, on the provider that shows it.
    /// </para>
    /// <para>
    /// The columns are read from the catalog rather than listed here. A list of names is an
    /// enumeration of members: it goes stale when someone adds a decimal property, and silently,
    /// because the new column would simply not be checked. The count is therefore part of the
    /// assertion. <see cref="Architecture.DecimalPrecisionTests"/> makes the same assertion against
    /// the model, so it also holds where no server is configured.
    /// </para>
    /// </remarks>
    [RequiresSqlServerFact]
    public async Task DecimalColumns_CarryTheModelsPrecision_NotTheProvidersDefault()
    {
        await using var db = await SqlServerTestServer.CreateAsync<string>();

        var columns = await db.DecimalColumnsAsync();

        // 21 mapped decimal properties across the models that have them (13 until 0.6.0).
        // Three further decimal members (OrderItem.Total, TaxAmount, TotalWithTax) are computed
        // and not mapped, so a count of 24 here would mean EF had started persisting them.
        Assert.Equal(21, columns.Count);
        foreach (var (table, column, dataType, precision, scale) in columns)
        {
            Assert.Equal("decimal", dataType);
            Assert.Equal(CashierModelBuilderExtensions.MoneyPrecision, precision);
            Assert.Equal(CashierModelBuilderExtensions.MoneyScale, scale);
            Assert.StartsWith("cashier_", table, StringComparison.Ordinal);
            Assert.NotEmpty(column);
        }
    }

    /// <summary>
    /// A <c>decimal</c> with four places survives a round trip here, and comes back the same value
    /// PostgreSQL returns. The same code, the same amount, on both.
    /// </summary>
    /// <remarks>
    /// This is the consequence of the column type above, stated as money rather than as metadata.
    /// It asserted <c>11.39</c> until 0.5.0 -- the provider's default scale rounded the stored
    /// value -- and the mirror of it in <see cref="PostgresTranslationTests"/> asserted the same
    /// input coming back whole. That contrast was the finding; its absence now is the fix, and the
    /// reason precision had to be set before any computation lands rather than after.
    /// </remarks>
    [RequiresSqlServerFact]
    public async Task Decimal_RoundTripsWithFourPlaces_TheSameValuePostgresReturns()
    {
        await using var db = await SqlServerTestServer.CreateAsync<string>();

        // 11 days of a 29.99 month -- the shape a proration intermediate actually has.
        const decimal awkward = 11.3862m;

        await using (var write = db.NewContext())
        {
            write.Set<Credit<string>>().Add(new Credit<string>
            {
                OwnerId = "user-1", Currency = "EUR", Balance = awkward,
            });
            await write.SaveChangesAsync();
        }

        await using var read = db.NewContext();
        var stored = await read.Set<Credit<string>>().SingleAsync();

        Assert.Equal(awkward, stored.Balance);
    }

    /// <summary>
    /// A fifth decimal place is still lost, because four is the declared scale and not an
    /// accident.
    /// </summary>
    /// <remarks>
    /// The known-negative for the test above: without it, "the value came back" would also be
    /// satisfied by an unconstrained column, and the assertion would stop being about the
    /// precision the model sets. Four places is a decision -- two for the amounts Mollie exchanges
    /// and two beneath them for intermediates -- so the boundary is asserted, not just the inside.
    /// </remarks>
    [RequiresSqlServerFact]
    public async Task AFifthDecimalPlace_IsStillRoundedAway_WhichIsTheDeclaredLimit()
    {
        await using var db = await SqlServerTestServer.CreateAsync<string>();

        await using (var write = db.NewContext())
        {
            write.Set<Credit<string>>().Add(new Credit<string>
            {
                OwnerId = "user-1", Currency = "EUR", Balance = 1.23456m,
            });
            await write.SaveChangesAsync();
        }

        await using var read = db.NewContext();
        var stored = await read.Set<Credit<string>>().SingleAsync();

        Assert.Equal(1.2346m, stored.Balance);
    }

    /// <summary>
    /// The one decimal comparison the library performs <i>in SQL</i> (<c>Balance &gt; 0</c>, from
    /// the credit lookup) translates and answers correctly on SQL Server too.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task DecimalComparison_InSql_IsCorrectForNegativeZeroAndPositive()
    {
        await using var db = await SqlServerTestServer.CreateAsync<string>();

        await using (var write = db.NewContext())
        {
            write.Set<Credit<string>>().AddRange(
                new Credit<string> { OwnerId = "neg", Currency = "EUR", Balance = -5.00m },
                new Credit<string> { OwnerId = "pos", Currency = "EUR", Balance = 5.00m },
                new Credit<string> { OwnerId = "zero", Currency = "EUR", Balance = 0.00m });
            await write.SaveChangesAsync();
        }

        await using var read = db.NewContext();
        async Task<bool> HasCreditInSql(string owner) =>
            await read.Set<Credit<string>>()
                .AnyAsync(c => c.OwnerId == owner && c.Currency == "EUR" && c.Balance > 0);

        Assert.False(await HasCreditInSql("neg"));
        Assert.True(await HasCreditInSql("pos"));
        Assert.False(await HasCreditInSql("zero"));
    }

    /// <summary>
    /// Optimistic concurrency holds on SQL Server. The library sets <c>RowVersion</c> in its
    /// <c>SaveChangesAsync</c> override rather than relying on the provider-native
    /// <c>rowversion</c> type, so whether that produces a real conflict is a per-provider question
    /// -- and this is the provider that has a native mechanism the library is not using.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task ConcurrencyToken_DetectsAConflictBetweenTwoWriters()
    {
        await using var db = await SqlServerTestServer.CreateAsync<string>();

        await using (var seed = db.NewContext())
        {
            seed.Subscriptions.Add(new Subscription<string>
            {
                OwnerId = "user-1", Name = "default", Plan = "pro",
                Status = SubscriptionStatus.Active,
            });
            await seed.SaveChangesAsync();
        }

        await using var first = db.NewContext();
        await using var second = db.NewContext();
        var a = await first.Subscriptions.SingleAsync();
        var b = await second.Subscriptions.SingleAsync();

        a.Plan = "team";
        await first.SaveChangesAsync();

        b.Plan = "enterprise";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    [RequiresSqlServerFact]
    public async Task Refund_WithALostAnswer_IsRecordedOnce()
    {
        await using var db = await SqlServerTestServer.CreateAsync<string>();
        await RefundRecoveryProviderCheck.LostAnswer_IsRecordedOnce(db.NewContext);
    }
}
