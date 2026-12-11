using System.Text;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.External;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Webhooks;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.Openpay;
using Microsoft.Extensions.Logging.Abstractions;

namespace ApiGatewayPay.Tests.Unit;

public class SaleCalculatorTests
{
    [Fact]
    public void Totals_follow_the_contract_arithmetic()
    {
        // Como en loopav1.json: precios sin impuestos; total = subtotal - descuento + impuestos + propina.
        var (_, t) = SaleCalculator.Calculate([SaleCalculator.Line("p1", "Café", 2, 1_750_000, 19m)], 0, 350_000);
        Assert.Equal(new SaleTotals(3_500_000, 0, 665_000, 350_000, 4_515_000), t);
    }

    [Fact]
    public void The_discount_reduces_the_taxable_base_in_proportion()
    {
        var (lines, t) = SaleCalculator.Calculate(
            [SaleCalculator.Line("a", "Gravado", 1, 10_000, 19m), SaleCalculator.Line("b", "Exento", 1, 10_000, 0m)], 5_000, 0);
        Assert.Equal(1_425, lines[0].TaxMinor); // 10.000 × 0,75 × 19 %
        Assert.Equal(new SaleTotals(20_000, 5_000, 1_425, 0, 16_425), t);
    }

    [Fact]
    public void Line_amounts_round_half_up_to_the_cent() =>
        Assert.Equal(500, SaleCalculator.Line("p", "Granel", 1.5m, 333, 0m).SubtotalMinor);

    [Fact]
    public void Invalid_discounts_and_totals_are_rejected()
    {
        Assert.Equal("invalid_discount", Assert.Throws<AppException>(() => SaleCalculator.Calculate([SaleCalculator.QuickCharge(1_000)], 1_001, 0)).Code);
        Assert.Equal("invalid_total", Assert.Throws<AppException>(() => SaleCalculator.Calculate([SaleCalculator.QuickCharge(1_000)], 1_000, 0)).Code);
    }
}

public class EmvQrTests
{
    [Fact]
    public void Crc_is_the_ccitt_false_variant_required_by_emvco() =>
        Assert.Equal(0x29B1, EmvQr.Crc16Ccitt("123456789"u8)); // valor de verificación estándar

    [Fact]
    public async Task The_simulated_charge_is_a_dynamic_emvco_qr_with_amount_reference_and_crc()
    {
        var charge = await new SimulatedQrPaymentProvider(null!, null!).CreateChargeAsync(null!,
            new QrChargeRequest("acc-1", "venta-1", "VTA-20261201-ABCD1234", 4_515_000, "Venta", DateTime.UtcNow.AddMinutes(10)), default);
        var payload = charge.Payload;
        Assert.StartsWith("000201010212", payload);                  // versión + QR dinámico
        Assert.Contains("540845150.00", payload, StringComparison.Ordinal); // monto bloqueado
        Assert.Contains("VTA-20261201-ABCD1234", payload, StringComparison.Ordinal);
        Assert.Equal(EmvQr.Crc16Ccitt(Encoding.ASCII.GetBytes(payload[..^4])).ToString("X4"), payload[^4..]);
        Assert.StartsWith("sim_", charge.ChargeId);
    }

    [Fact]
    public void Fields_longer_than_99_characters_are_rejected() =>
        Assert.Throws<ArgumentException>(() => EmvQr.Field("59", new string('x', 100)));
}

public class LoopaSaleServiceTests
{
    private static readonly LoopaContext Context = new(Guid.NewGuid(), "u-cajero", "acc-1");
    private const string Key = "0123456789abcdef0123";

    private readonly FakeSales _sales = new();
    private readonly FakeQr _qr = new();
    private readonly InMemorySaleRequests _requests = new();
    private readonly FakeAlerts _alerts = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));
    private CommerceSettings _settings = Settings();

    private static SaleCommand Cash(long amount = 100_000, string key = Key, long? received = null) =>
        new(SalePaymentMethod.Cash, [], amount, 0, 0, received, null, key);

    private static SaleCommand Items(params SaleItemCommand[] items) => new(SalePaymentMethod.Cash, items, null, 0, 0, null, null, Key);

    [Fact]
    public async Task A_manual_sale_is_registered_paid_with_its_income_and_inventory()
    {
        var (result, replayed) = await Service().CreateAsync(Context, Items(new SaleItemCommand("p1", 2)) with { CashReceivedMinor = 5_000_000 }, default);

        Assert.False(replayed);
        Assert.Equal((SaleStatus.Paid, 4_165_000L, 835_000L), (result.Status, result.Totals.TotalMinor, result.ChangeMinor!.Value));
        Assert.Equal(new[] { "create", "lines", "income", "stock" }, _sales.Calls);
        Assert.Equal(SaleRequestStatus.Completed, _requests.Status(Key));
    }

    [Fact]
    public async Task A_qr_sale_is_pending_with_its_charge_and_no_income()
    {
        var (result, _) = await Service().CreateAsync(Context, Cash() with { Method = SalePaymentMethod.QrBreB }, default);
        Assert.Equal(SaleStatus.Pending, result.Status);
        Assert.NotNull(result.Qr);
        Assert.Equal(new[] { "create", "lines", "qr" }, _sales.Calls); // sin ingreso ni inventario hasta que se pague
    }

    [Fact]
    public async Task A_retry_with_the_same_key_replays_the_result()
    {
        var first = await Service().CreateAsync(Context, Cash(), default);
        var second = await Service().CreateAsync(Context, Cash(), default);
        Assert.True(second.Replayed);
        Assert.Equal(first.Result, second.Result);
        Assert.Equal(1, _sales.Calls.Count(c => c == "create"));
    }

    [Fact]
    public async Task The_same_key_with_other_content_is_rejected()
    {
        await Service().CreateAsync(Context, Cash(), default);
        var ex = await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, Cash(amount: 200_000), default));
        Assert.Equal((ErrorKind.IdempotencyMismatch, "idempotency_key_reused"), (ex.Kind, ex.Code));
    }

    [Fact]
    public async Task A_sale_in_progress_with_the_same_key_is_not_duplicated()
    {
        await _requests.TryBeginAsync(Context.CommerceId, Key, Cash().ComputeHash(), default);
        var ex = await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, Cash(), default));
        Assert.Equal("sale_in_progress", ex.Code);
        Assert.Empty(_sales.Calls);
    }

    [Fact]
    public async Task A_failure_midway_voids_the_sale_and_frees_the_key()
    {
        _sales.FailOn = "income";
        var ex = await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, Cash(), default));
        Assert.Equal((ErrorKind.Unavailable, "sale_not_registered"), (ex.Kind, ex.Code));
        Assert.Equal(new[] { "create", "lines", "income", "void:venta-1" }, _sales.Calls);
        Assert.Null(_requests.Status(Key));

        _sales.FailOn = null;
        Assert.Equal("venta-2", (await Service().CreateAsync(Context, Cash(), default)).Result.SaleId); // la misma clave sirve
    }

    [Fact]
    public async Task A_creation_without_answer_is_found_by_its_key_and_voided()
    {
        _sales.FailOn = "create";
        _sales.ExistingSaleId = "venta-sin-respuesta";
        await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, Cash(), default));
        Assert.Contains("void:venta-sin-respuesta", _sales.Calls);
    }

    [Fact]
    public async Task A_creation_rejected_by_suitecrm_frees_the_key_without_looking_for_the_sale()
    {
        _sales.FailOn = "create";
        _sales.Reject = true;
        _sales.FailFind = true; // como en la prueba de humo: la búsqueda por clave también la rechazaba SuiteCRM
        var ex = await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, Cash(), default));

        Assert.Equal("backend_rejected", ex.Code);
        Assert.Null(_requests.Status(Key)); // liberada: no queda en revisión una venta que nunca existió
        Assert.Empty(_alerts.Sent);
    }

    [Fact]
    public async Task A_qr_charge_of_an_unregistered_sale_is_cancelled()
    {
        _sales.FailOn = "qr";
        await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, Cash() with { Method = SalePaymentMethod.QrBreB }, default));
        Assert.Single(_qr.Cancelled);
        Assert.Contains("void:venta-1", _sales.Calls);
    }

    [Fact]
    public async Task If_compensation_fails_the_key_stays_in_review_with_an_alert()
    {
        _sales.FailOn = "income";
        _sales.FailVoid = true;
        await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, Cash(), default));
        Assert.Equal(SaleRequestStatus.NeedsReview, _requests.Status(Key));
        Assert.Equal("loopa_sale_needs_review", Assert.Single(_alerts.Sent).Code);

        _sales.FailOn = null;
        Assert.Equal("sale_needs_review", (await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, Cash(), default))).Code);
    }

    [Fact]
    public async Task An_abandoned_reservation_is_taken_over_when_the_sale_never_reached_the_backend()
    {
        await _requests.TryBeginAsync(Context.CommerceId, Key, Cash().ComputeHash(), default);
        _requests.Age(Key, TimeSpan.FromMinutes(10));
        Assert.Equal("venta-1", (await Service().CreateAsync(Context, Cash(), default)).Result.SaleId);
    }

    [Fact]
    public async Task An_abandoned_reservation_whose_sale_exists_goes_to_review()
    {
        await _requests.TryBeginAsync(Context.CommerceId, Key, Cash().ComputeHash(), default);
        _requests.Age(Key, TimeSpan.FromMinutes(10));
        _sales.ExistingSaleId = "venta-a-medias";
        Assert.Equal("sale_needs_review", (await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, Cash(), default))).Code);
        Assert.Single(_alerts.Sent);
    }

    [Theory]
    [InlineData("tips_disabled")]
    [InlineData("discounts_disabled")]
    [InlineData("qr_payments_unavailable")]
    [InlineData("breb_limit_exceeded")]
    [InlineData("insufficient_cash")]
    [InlineData("insufficient_stock")]
    [InlineData("product_unavailable")]
    public async Task Business_rules_are_checked_before_writing_and_free_the_key(string code)
    {
        var command = code switch
        {
            "tips_disabled" => Cash() with { TipMinor = 1_000 },
            "discounts_disabled" => Cash() with { DiscountMinor = 1_000 },
            "qr_payments_unavailable" => Cash() with { Method = SalePaymentMethod.QrBreB },
            "breb_limit_exceeded" => Cash(amount: 1_300_000_000) with { Method = SalePaymentMethod.QrBreB },
            "insufficient_cash" => Cash(received: 50_000),
            "insufficient_stock" => Items(new SaleItemCommand("p1", 11)),
            _ => Items(new SaleItemCommand("inactivo", 1)),
        };
        _settings = Settings(tips: false, discounts: false);
        if (code == "qr_payments_unavailable") _qr.Available = false;

        var ex = await Assert.ThrowsAsync<AppException>(() => Service().CreateAsync(Context, command, default));
        Assert.Equal(code, ex.Code);
        Assert.Empty(_sales.Calls);
        Assert.Null(_requests.Status(Key));
    }

    [Fact]
    public async Task An_inventory_failure_does_not_undo_a_paid_sale()
    {
        _sales.FailOn = "stock";
        var (result, _) = await Service().CreateAsync(Context, Items(new SaleItemCommand("p1", 1)), default);
        Assert.Equal(SaleStatus.Paid, result.Status);
        Assert.Equal(SaleRequestStatus.Completed, _requests.Status(Key));
    }

    [Fact]
    public async Task A_pending_sale_with_an_expired_qr_reports_expired()
    {
        _sales.State = new SaleState("venta-1", "VTA-1", SaleStatus.Pending, SalePaymentMethod.QrBreB, 100_000,
            new QrCharge("ch", "000201", _time.Now.UtcDateTime.AddMinutes(-1)), null);
        Assert.Equal(SaleStatus.Expired, (await Service().GetStateAsync(Context, "venta-1", default)).Status);
    }

    [Fact]
    public async Task Sales_are_listed_newest_first_filtered_after_applying_the_qr_expiry_and_paged()
    {
        var now = _time.Now.UtcDateTime;
        _sales.Summaries.AddRange([
            Summary("v-old", SaleStatus.Paid, SalePaymentMethod.Cash, now.AddDays(-2)),
            Summary("v-new", SaleStatus.Pending, SalePaymentMethod.QrBreB, now, new QrCharge("ch", "000201", now.AddMinutes(5))),
            Summary("v-expired", SaleStatus.Pending, SalePaymentMethod.QrBreB, now.AddDays(-1), new QrCharge("ch2", "000201", now.AddMinutes(-1))),
        ]);
        var service = Service();

        var all = await service.ListAsync(Context, new SaleFilter(null, null, null), 1, 50, default);
        Assert.Equal(new[] { "v-new", "v-expired", "v-old" }, all.Items.Select(s => s.SaleId));
        Assert.Equal(SaleStatus.Expired, all.Items[1].Status);

        var pending = await service.ListAsync(Context, new SaleFilter(SaleStatus.Pending, null, null), 1, 50, default);
        Assert.Equal("v-new", Assert.Single(pending.Items).SaleId); // el QR vencido ya no cuenta como pendiente

        var page2 = await service.ListAsync(Context, new SaleFilter(null, null, "vta-"), 2, 2, default);
        Assert.Equal(("v-old", 2, false, 2), (Assert.Single(page2.Items).SaleId, page2.Page, page2.HasNext, page2.TotalPages));
    }

    [Fact]
    public async Task A_qr_sale_is_not_marked_paid_by_hand_but_its_code_and_other_states_change()
    {
        _sales.Summaries.Add(Summary("v-qr", SaleStatus.Pending, SalePaymentMethod.QrBreB, _time.Now.UtcDateTime));
        var service = Service();

        var ex = await Assert.ThrowsAsync<AppException>(() => service.UpdateAsync(Context, "v-qr", new SaleChanges(null, SaleStatus.Paid), default));
        Assert.Equal((ErrorKind.BusinessRule, "qr_payment_not_confirmed"), (ex.Kind, ex.Code));
        Assert.Empty(_sales.Changes);

        await service.UpdateAsync(Context, "v-qr", new SaleChanges("VTA-MESA-1", SaleStatus.Voided), default);
        Assert.Equal(new SaleChanges("VTA-MESA-1", SaleStatus.Voided), Assert.Single(_sales.Changes));
    }

    [Fact]
    public async Task Editing_or_deleting_a_sale_that_is_not_of_the_commerce_is_not_found()
    {
        var service = Service();
        Assert.Equal("sale_not_found", (await Assert.ThrowsAsync<AppException>(() => service.UpdateAsync(Context, "venta-ajena", new SaleChanges("X", null), default))).Code);
        Assert.Equal("sale_not_found", (await Assert.ThrowsAsync<AppException>(() => service.DeleteAsync(Context, "venta-ajena", default))).Code);
        Assert.Empty(_sales.Changes);
        Assert.DoesNotContain(_sales.Calls, c => c.StartsWith("delete:", StringComparison.Ordinal));
    }

    private static SaleSummary Summary(string id, SaleStatus status, SalePaymentMethod method, DateTime soldAt, QrCharge? qr = null) =>
        new(id, $"VTA-{id}", status, method, new SaleTotals(10_000, 0, 0, 0, 10_000), false, "online", soldAt, qr, soldAt);

    private LoopaSaleService Service()
    {
        var options = new StaticMonitor<LoopaSaleOptions>(new LoopaSaleOptions());
        return new(new FakeCommerce(() => _settings), new FakeProducts(), _sales, _qr,
            new LoopaSaleRegistrar(_sales, _qr, _requests, _alerts, options, _time, NullLogger<LoopaSaleRegistrar>.Instance), options, _time);
    }

    private static CommerceSettings Settings(bool tips = true, bool discounts = true) => new("acc-1",
        new PaymentGatewaySettings(true, "m", "pk", "sandbox", null), new InvoicingSettings(false, null, null, null, null, null, null),
        new SalesSettings(true, true, "hibrido", tips, discounts), new AiSettings(false, null, null, false),
        new OfflineSettings(true, [], null), new PlanSettings(null, null, null));

    internal sealed class FakeCommerce(Func<CommerceSettings> settings) : ILoopaCommerceGateway
    {
        public Task<CommerceSettings?> GetSettingsAsync(LoopaContext context, CancellationToken ct) => Task.FromResult<CommerceSettings?>(settings());

        public Task<string?> GetOfflineQrTemplateAsync(LoopaContext context, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    internal sealed class FakeProducts : ILoopaProductGateway
    {
        public Task<Product?> GetAsync(LoopaContext context, string productId, CancellationToken ct) => Task.FromResult(productId switch
        {
            "p1" => new Product("p1", "Café", null, ProductType.Good, 1_750_000, null, 19m, 10, TracksStock: true, Active: true),
            "inactivo" => new Product("inactivo", "Retirado", null, ProductType.Good, 1_000, null, 0m, null, false, Active: false),
            _ => null,
        });

        public Task<ProductPage> ListAsync(LoopaContext context, int page, int pageSize, bool? active, CancellationToken ct) => throw new NotSupportedException();
        public Task<Product> CreateAsync(LoopaContext context, ProductDraft draft, CancellationToken ct) => throw new NotSupportedException();
        public Task UpdateAsync(LoopaContext context, string productId, ProductDraft draft, CancellationToken ct) => throw new NotSupportedException();
    }

    internal sealed class FakeSales : ILoopaSalesGateway
    {
        private int _ids;
        public List<string> Calls { get; } = [];
        public List<SaleDraft> Drafts { get; } = [];
        public List<IncomeRecord> Incomes { get; } = [];
        public string? FailOn { get; set; }
        public bool FailVoid { get; set; }
        public string? ExistingSaleId { get; set; }
        public SaleState? State { get; set; }
        /// <summary>El paso que falla lo rechaza el backend (respondió) en lugar de quedar sin respuesta.</summary>
        public bool Reject { get; set; }
        public bool FailFind { get; set; }

        public Task<string?> FindSaleIdAsync(LoopaContext context, string idempotencyKey, CancellationToken ct) =>
            FailFind ? throw AppException.BusinessRule("backend_rejected", "Filtro rechazado.") : Task.FromResult(ExistingSaleId);

        public async Task<string> CreateSaleAsync(LoopaContext context, SaleDraft draft, CancellationToken ct)
        {
            Drafts.Add(draft);
            await Step("create");
            return $"venta-{++_ids}";
        }

        public Task AddLinesAsync(LoopaContext context, string saleId, SaleDraft draft, CancellationToken ct) => Step("lines");
        public Task RecordIncomeAsync(LoopaContext context, string saleId, IncomeRecord income, CancellationToken ct)
        {
            Incomes.Add(income);
            return Step("income");
        }
        public Task<bool> HasIncomeAsync(LoopaContext context, string saleId, string externalReference, CancellationToken ct) => Task.FromResult(false);
        public Task MarkPaidAsync(LoopaContext context, string saleId, CancellationToken ct) => Step("paid");
        public Task<IReadOnlyList<SaleLine>> GetLinesAsync(LoopaContext context, string saleId, CancellationToken ct) => Task.FromResult<IReadOnlyList<SaleLine>>([]);
        public Task<SaleReference?> FindByChargeAsync(string chargeId, CancellationToken ct) => Task.FromResult<SaleReference?>(null);
        public Task<SaleDetails?> GetDetailsAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkInvoicedAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();
        public Task AttachQrChargeAsync(LoopaContext context, string saleId, QrCharge charge, CancellationToken ct) => Step("qr");
        public Task DecrementStockAsync(LoopaContext context, IReadOnlyList<SaleLine> lines, CancellationToken ct) => Step("stock");
        public Task<SaleState?> GetStateAsync(LoopaContext context, string saleId, CancellationToken ct) => Task.FromResult(State);

        /// <summary>Ventas del comercio en el backend (las de otros comercios ya no llegan: el adaptador las descarta).</summary>
        public List<SaleSummary> Summaries { get; } = [];
        public List<SaleChanges> Changes { get; } = [];

        public Task<IReadOnlyList<SaleSummary>> ListAllAsync(LoopaContext context, CancellationToken ct) => Task.FromResult<IReadOnlyList<SaleSummary>>(Summaries);
        public Task<SaleSummary?> GetAsync(LoopaContext context, string saleId, CancellationToken ct) => Task.FromResult(Summaries.FirstOrDefault(s => s.SaleId == saleId));

        public Task UpdateAsync(LoopaContext context, string saleId, SaleChanges changes, CancellationToken ct)
        {
            Changes.Add(changes);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(LoopaContext context, string saleId, CancellationToken ct)
        {
            Calls.Add($"delete:{saleId}");
            return Task.FromResult(Summaries.RemoveAll(s => s.SaleId == saleId) > 0);
        }

        public Task VoidAsync(LoopaContext context, string saleId, CancellationToken ct)
        {
            Calls.Add($"void:{saleId}");
            return FailVoid ? throw new BackendUnavailableException("anulación falló") : Task.CompletedTask;
        }

        private Task Step(string name)
        {
            Calls.Add(name);
            if (FailOn != name) return Task.CompletedTask;
            throw Reject ? AppException.BusinessRule("backend_rejected", $"{name} rechazado.") : new BackendUnavailableException($"{name} falló");
        }
    }

    internal sealed class FakeQr : ILoopaQrPaymentProvider
    {
        public bool Available { get; set; } = true;
        public List<string> Cancelled { get; } = [];
        public bool IsAvailable => Available;

        public Task<QrCharge> CreateChargeAsync(LoopaContext context, QrChargeRequest request, CancellationToken ct) =>
            Task.FromResult(new QrCharge("ch-" + request.SaleId, "000201010212", request.ExpiresAt));

        public Task CancelChargeAsync(LoopaContext context, string chargeId, CancellationToken ct)
        {
            Cancelled.Add(chargeId);
            return Task.CompletedTask;
        }

        public Task<ChargeInfo> GetChargeAsync(string commerceId, string chargeId, CancellationToken ct) => throw new NotSupportedException();

        public Task<PaymentNotification> VerifyAndParseWebhookAsync(WebhookEnvelope envelope, CancellationToken ct) => throw new NotSupportedException();
    }

    internal sealed class FakeAlerts : IAlertNotifier
    {
        public List<Alert> Sent { get; } = [];

        public Task NotifyAsync(Alert alert, CancellationToken ct)
        {
            Sent.Add(alert);
            return Task.CompletedTask;
        }
    }

    internal sealed class InMemorySaleRequests : ILoopaSaleRequestStore
    {
        private readonly Dictionary<string, SaleRequestRecord> _records = [];

        public SaleRequestStatus? Status(string key) => _records.TryGetValue(key, out var r) ? r.Status : null;

        public void Age(string key, TimeSpan by) => _records[key] = _records[key] with { StartedAt = _records[key].StartedAt - by };

        public Task<SaleRequestRecord?> TryBeginAsync(string commerceId, string idempotencyKey, string requestHash, CancellationToken ct)
        {
            if (_records.TryGetValue(idempotencyKey, out var existing)) return Task.FromResult<SaleRequestRecord?>(existing);
            _records[idempotencyKey] = new SaleRequestRecord(requestHash, SaleRequestStatus.Processing, null, null, new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc));
            return Task.FromResult<SaleRequestRecord?>(null);
        }

        public Task<bool> TryTakeOverAsync(string commerceId, string idempotencyKey, DateTime startedBefore, CancellationToken ct)
        {
            var r = _records[idempotencyKey];
            if (r.Status != SaleRequestStatus.Processing || r.StartedAt >= startedBefore) return Task.FromResult(false);
            _records[idempotencyKey] = r with { StartedAt = startedBefore.AddMinutes(10) };
            return Task.FromResult(true);
        }

        public Task CompleteAsync(string commerceId, string idempotencyKey, SaleResult result, CancellationToken ct)
        {
            _records[idempotencyKey] = _records[idempotencyKey] with { Status = SaleRequestStatus.Completed, SaleId = result.SaleId, Result = result };
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string commerceId, string idempotencyKey, CancellationToken ct)
        {
            if (_records.TryGetValue(idempotencyKey, out var r) && r.Status != SaleRequestStatus.Completed) _records.Remove(idempotencyKey);
            return Task.CompletedTask;
        }

        public Task MarkForReviewAsync(string commerceId, string idempotencyKey, string? saleId, CancellationToken ct)
        {
            _records[idempotencyKey] = _records[idempotencyKey] with { Status = SaleRequestStatus.NeedsReview, SaleId = saleId };
            return Task.CompletedTask;
        }
    }
}
