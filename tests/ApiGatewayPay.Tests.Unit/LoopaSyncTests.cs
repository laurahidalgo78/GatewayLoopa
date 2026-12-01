using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;
using Microsoft.Extensions.Logging.Abstractions;
using static ApiGatewayPay.Tests.Unit.LoopaSaleServiceTests;

namespace ApiGatewayPay.Tests.Unit;

public class LoopaOfflineSyncServiceTests
{
    private static readonly LoopaContext Context = new(Guid.NewGuid(), "u-cajero", "acc-1", "sg-1", "cajero");
    private static readonly DateTime SoldAt = new(2026, 12, 1, 14, 0, 0, DateTimeKind.Utc);
    private const string Uuid = "3f1c2b4a-5d6e-4f70-8a9b-0c1d2e3f4a5b";

    private readonly FakeSales _sales = new();
    private readonly InMemorySaleRequests _requests = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));
    private CommerceSettings _settings = Settings();

    /// <summary>2 × p1 (Café: $17.500 + IVA 19 % en el catálogo) = $41.650 si el dispositivo usó el precio vigente.</summary>
    private static OfflineSaleCommand Sale(
        SalePaymentMethod method = SalePaymentMethod.Cash, long price = 1_750_000, long charged = 4_165_000, bool qr = false, string uuid = Uuid) =>
        new(uuid, SoldAt, method, [new OfflineSaleItemCommand("p1", "Café", 2, price, 19m)], null, 0, 0, charged, qr, null);

    [Fact]
    public async Task A_clean_cash_sale_is_registered_paid_offline_with_its_confirmed_income()
    {
        var result = await Sync(Sale());

        Assert.Equal((OfflineSyncOutcome.Synced, "venta-1"), (result.Outcome, result.SaleId));
        Assert.Matches("^VTA-20261201-[0-9A-F]{8}$", result.Code);
        Assert.Empty(result.Reasons);
        var draft = Assert.Single(_sales.Drafts);
        Assert.Equal((SaleStatus.Paid, SoldAt, Uuid, 4_165_000L), (draft.Status, draft.SoldAt, draft.IdempotencyKey, draft.Totals.TotalMinor));
        Assert.Equal((SoldAt, false), (draft.Offline!.DeviceCreatedAt, draft.Offline.QrLocked));
        var income = Assert.Single(_sales.Incomes);
        Assert.Equal((4_165_000L, ReconciliationStatus.Confirmed), (income.GrossMinor, income.Reconciliation));
        Assert.Equal($"Venta {result.Code} (offline)", income.Notes);
        Assert.Equal(new[] { "create", "lines", "income", "stock" }, _sales.Calls);
        Assert.Equal(SaleRequestStatus.Completed, _requests.Status(Uuid));
    }

    [Fact]
    public async Task A_qr_sale_charged_with_an_old_price_is_registered_as_charged_in_conflict_and_pending_reconciliation()
    {
        // El dispositivo tenía el Café a $16.000: 2 × 16.000 + IVA 19 % = $38.080.
        var result = await Sync(Sale(SalePaymentMethod.Nequi, price: 1_600_000, charged: 3_808_000, qr: true));

        Assert.Equal(OfflineSyncOutcome.Conflict, result.Outcome);
        Assert.Equal(new[] { "price_changed" }, result.Reasons);
        var draft = Assert.Single(_sales.Drafts);
        Assert.Equal((1_600_000L, 3_808_000L, true), (draft.Lines[0].UnitPriceMinor, draft.Totals.TotalMinor, draft.Offline!.QrLocked));
        var income = Assert.Single(_sales.Incomes);
        Assert.Equal((3_808_000L, ReconciliationStatus.Pending), (income.GrossMinor, income.Reconciliation));
        Assert.EndsWith("Revisar: price_changed", income.Notes);
    }

    [Theory]
    [InlineData("offline_disabled")]
    [InlineData("qr_method_disabled")]
    [InlineData("offline_limit_exceeded")]
    [InlineData("discounts_disabled")]
    [InlineData("tips_disabled")]
    [InlineData("amount_mismatch")]
    [InlineData("device_date_future")]
    [InlineData("device_date_too_old")]
    [InlineData("product_unavailable")]
    public async Task What_does_not_match_the_commerce_today_is_registered_for_review_not_lost(string conflict)
    {
        var sale = Sale();
        switch (conflict)
        {
            case "offline_disabled": _settings = _settings with { Offline = _settings.Offline with { Enabled = false } }; break;
            case "qr_method_disabled": sale = Sale(SalePaymentMethod.Daviplata, qr: true); break; // solo Nequi habilitado
            case "offline_limit_exceeded": _settings = _settings with { Offline = _settings.Offline with { MaxAmountMinor = 4_000_000 } }; break;
            case "discounts_disabled": sale = sale with { DiscountMinor = 100_000, ChargedMinor = 4_046_000 }; break;
            case "tips_disabled": _settings = Settings(tips: false); sale = sale with { TipMinor = 50_000, ChargedMinor = 4_215_000 }; break;
            case "amount_mismatch": sale = sale with { ChargedMinor = 4_000_000 }; break;
            case "device_date_future": sale = sale with { DeviceCreatedAt = _time.Now.UtcDateTime.AddHours(1) }; break;
            case "device_date_too_old": sale = sale with { DeviceCreatedAt = _time.Now.UtcDateTime.AddDays(-31) }; break;
            default: sale = sale with { Items = [new OfflineSaleItemCommand("retirado", "Pan", 1, 3_500_000, 19m)], ChargedMinor = 4_165_000 }; break;
        }

        var result = await Sync(sale);

        Assert.Equal(OfflineSyncOutcome.Conflict, result.Outcome);
        Assert.Contains(conflict, result.Reasons);
        Assert.Equal(result.Reasons, Assert.Single(_sales.Drafts).Offline!.Conflicts);
    }

    [Fact]
    public async Task A_line_whose_product_is_not_in_the_catalog_keeps_the_device_description_without_linking_it()
    {
        await Sync(Sale() with { Items = [new OfflineSaleItemCommand("retirado", "Pan francés", 1, 3_500_000, 19m)] });
        var line = Assert.Single(Assert.Single(_sales.Drafts).Lines);
        Assert.Equal((null, "Pan francés"), (line.ProductId, line.Description));
    }

    [Fact]
    public async Task A_resent_sale_is_a_duplicate_and_is_registered_once()
    {
        var results = await Service().SyncAsync(Context, [Sale(), Sale()], default);
        var again = await Sync(Sale());

        Assert.Equal(new[] { OfflineSyncOutcome.Synced, OfflineSyncOutcome.Duplicate }, results.Select(r => r.Outcome));
        Assert.Equal((OfflineSyncOutcome.Duplicate, "venta-1", results[0].Code), (again.Outcome, again.SaleId, again.Code));
        Assert.Single(_sales.Drafts);
    }

    [Fact]
    public async Task A_sale_already_in_the_backend_is_a_duplicate_without_registering_it()
    {
        _sales.ExistingSaleId = "venta-previa";
        var result = await Sync(Sale());
        Assert.Equal((OfflineSyncOutcome.Duplicate, "venta-previa"), (result.Outcome, result.SaleId));
        Assert.Empty(_sales.Drafts);
        Assert.Null(_requests.Status(Uuid));
    }

    [Fact]
    public async Task The_same_uuid_with_different_content_is_rejected()
    {
        await Sync(Sale());
        var result = await Sync(Sale(charged: 4_000_000));
        Assert.Equal((OfflineSyncOutcome.Rejected, "uuid_reused"), (result.Outcome, Assert.Single(result.Reasons)));
    }

    [Fact]
    public async Task Impossible_amounts_are_rejected_and_the_uuid_released()
    {
        var result = await Sync(Sale() with { DiscountMinor = 9_000_000 });
        Assert.Equal((OfflineSyncOutcome.Rejected, "invalid_discount"), (result.Outcome, Assert.Single(result.Reasons)));
        Assert.Empty(_sales.Drafts);
        Assert.Null(_requests.Status(Uuid));
    }

    [Fact]
    public async Task A_backend_failure_is_compensated_and_the_sale_can_be_resent()
    {
        _sales.FailOn = "income";
        var failed = await Sync(Sale());
        Assert.Equal((OfflineSyncOutcome.Retry, "sale_not_registered"), (failed.Outcome, Assert.Single(failed.Reasons)));
        Assert.Contains("void:venta-1", _sales.Calls);

        _sales.FailOn = null;
        Assert.Equal(OfflineSyncOutcome.Synced, (await Sync(Sale())).Outcome);
    }

    [Fact]
    public async Task A_sale_being_registered_by_another_request_is_retried()
    {
        await _requests.TryBeginAsync("acc-1", Uuid, Sale().ComputeHash(), default);
        var result = await Sync(Sale());
        Assert.Equal((OfflineSyncOutcome.Retry, "sale_in_progress"), (result.Outcome, Assert.Single(result.Reasons)));
    }

    private async Task<OfflineSyncResult> Sync(OfflineSaleCommand sale) => Assert.Single(await Service().SyncAsync(Context, [sale], default));

    private LoopaOfflineSyncService Service()
    {
        var registrar = new LoopaSaleRegistrar(_sales, new FakeQr(), _requests, new FakeAlerts(),
            new StaticMonitor<LoopaSaleOptions>(new LoopaSaleOptions()), _time, NullLogger<LoopaSaleRegistrar>.Instance);
        return new(new FakeCommerce(() => _settings), new FakeProducts(), _sales, registrar,
            new StaticMonitor<LoopaSyncOptions>(new LoopaSyncOptions()), _time, NullLogger<LoopaOfflineSyncService>.Instance);
    }

    private static CommerceSettings Settings(bool tips = true) => new("acc-1",
        new PaymentGatewaySettings(true, "m", "pk", "sandbox", null), new InvoicingSettings(false, null, null, null, null, null, null),
        new SalesSettings(true, true, "hibrido", tips, DiscountsEnabled: false), new AiSettings(false, null, null, false),
        new OfflineSettings(true, ["nequi_qr"], 50_000_000), new PlanSettings(null, null, null));
}
