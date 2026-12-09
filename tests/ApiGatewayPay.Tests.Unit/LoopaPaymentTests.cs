using System.Globalization;
using System.Text;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.External;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Messaging;
using ApiGatewayPay.Core.Ports.Persistence;
using ApiGatewayPay.Core.Ports.Webhooks;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.Crypto;
using ApiGatewayPay.Infrastructure.Openpay;
using ApiGatewayPay.Infrastructure.Webhooks;
using Microsoft.Extensions.Logging.Abstractions;

namespace ApiGatewayPay.Tests.Unit;

public class LoopaPaymentConfirmationTests
{
    private const string Charge = "ch_1";
    private readonly ConfirmationSales _sales = new();
    private readonly ConfirmationProvider _provider = new();
    private readonly RecordingAlerts _alerts = new();
    private readonly RecordingEvents _events = new();
    private bool _inventoryControl = true;

    [Fact]
    public async Task A_confirmed_charge_pays_the_sale_with_its_income_and_inventory()
    {
        Assert.Equal("sale_paid", await Process());
        Assert.Equal(new[] { "income", "paid", "lines", "stock" }, _sales.Calls);
        Assert.Equal(new IncomeRecord("VTA-1", SalePaymentMethod.QrBreB, 2_000_000, 53_200, "tr_1", _sales.Income!.Date), _sales.Income);
        Assert.All(_sales.Contexts, c => Assert.Equal((true, "acc-1"), (c.IsSystem, c.CommerceId))); // cuenta de servicio, en nombre del comercio
    }

    [Fact]
    public async Task The_commerce_apps_are_notified_once_the_sale_is_paid()
    {
        Assert.Equal("sale_paid", await Process());
        var notice = Assert.Single(_events.Published);
        Assert.Equal((LoopaEventTypes.SalePaid, "acc-1"), (notice.Type, notice.CommerceId));
        Assert.Equal(("venta-1", "VTA-1", "pagado", (object?)2_000_000L), (notice.Data["ventaId"], notice.Data["codigo"], notice.Data["estado"], notice.Data["totalMinor"]));

        _sales.State = _sales.State with { Status = SaleStatus.Paid };
        Assert.Equal("already_paid", await Process()); // un reintento no repite el aviso
        Assert.Single(_events.Published);
    }

    [Fact]
    public async Task The_webhook_alone_never_pays_a_sale()
    {
        _provider.Info = _provider.Info with { Status = ChargeStatus.Pending };
        Assert.Equal("not_paid_in_provider_pending", await Process());
        Assert.Empty(_sales.Calls);
    }

    [Fact]
    public async Task A_retry_does_not_duplicate_the_income()
    {
        _sales.IncomeExists = true;
        Assert.Equal("sale_paid", await Process());
        Assert.DoesNotContain("income", _sales.Calls);
    }

    [Fact]
    public async Task An_already_paid_sale_is_left_untouched()
    {
        _sales.State = _sales.State with { Status = SaleStatus.Paid };
        Assert.Equal("already_paid", await Process());
        Assert.Empty(_sales.Calls);
    }

    [Theory]
    [InlineData(SaleStatus.Voided)]
    [InlineData(SaleStatus.Failed)]
    public async Task A_payment_for_a_voided_sale_raises_an_alert(SaleStatus status)
    {
        _sales.State = _sales.State with { Status = status };
        Assert.Equal("paid_on_voided_sale", await Process());
        Assert.Equal("loopa_payment_on_voided_sale", Assert.Single(_alerts.Sent).Code);
        Assert.Empty(_sales.Calls);
    }

    [Fact]
    public async Task A_payment_for_another_amount_raises_an_alert()
    {
        _provider.Info = _provider.Info with { AmountMinor = 1_000 };
        Assert.Equal("amount_mismatch", await Process());
        Assert.Equal("loopa_payment_amount_mismatch", Assert.Single(_alerts.Sent).Code);
        Assert.Empty(_sales.Calls);
    }

    [Fact]
    public async Task A_payment_without_a_sale_raises_an_alert()
    {
        _sales.Reference = null;
        Assert.Equal("no_matching_sale", await Process());
        Assert.Equal("loopa_payment_without_sale", Assert.Single(_alerts.Sent).Code);
    }

    [Theory]
    [InlineData("charge.created")]
    [InlineData("charge.refunded")]
    [InlineData("payout.succeeded")]
    public async Task Other_events_are_recorded_without_changes(string eventType)
    {
        Assert.Equal("ignored_" + eventType, await Process(eventType));
        Assert.False(_sales.Looked);
    }

    [Fact]
    public async Task Inventory_is_left_alone_without_inventory_control_and_its_failure_does_not_undo_the_payment()
    {
        _inventoryControl = false;
        Assert.Equal("sale_paid", await Process());
        Assert.DoesNotContain("stock", _sales.Calls);

        _inventoryControl = true;
        _sales.State = _sales.State with { Status = SaleStatus.Pending };
        _sales.FailStock = true;
        Assert.Equal("sale_paid", await Process());
    }

    private Task<string> Process(string eventType = LoopaPaymentConfirmationService.ChargeSucceeded) =>
        new LoopaPaymentConfirmationService(_sales, _provider, new SettingsGateway(() => _inventoryControl), _alerts, _events, TimeProvider.System,
            NullLogger<LoopaPaymentConfirmationService>.Instance).ProcessAsync(eventType, Charge, default);

    private sealed class ConfirmationSales : ILoopaSalesGateway
    {
        public List<string> Calls { get; } = [];
        public List<LoopaContext> Contexts { get; } = [];
        public SaleReference? Reference { get; set; } = new("venta-1", "acc-1");
        public SaleState State { get; set; } = new("venta-1", "VTA-1", SaleStatus.Pending, SalePaymentMethod.QrBreB, 2_000_000, null, null);
        public bool IncomeExists { get; set; }
        public bool FailStock { get; set; }
        public bool Looked { get; private set; }
        public IncomeRecord? Income { get; private set; }

        public Task<SaleReference?> FindByChargeAsync(string chargeId, CancellationToken ct)
        {
            Looked = true;
            return Task.FromResult(Reference);
        }

        public Task<SaleState?> GetStateAsync(LoopaContext context, string saleId, CancellationToken ct) => Track(context, Task.FromResult<SaleState?>(State));
        public Task<bool> HasIncomeAsync(LoopaContext context, string saleId, string externalReference, CancellationToken ct) => Track(context, Task.FromResult(IncomeExists));

        public Task RecordIncomeAsync(LoopaContext context, string saleId, IncomeRecord income, CancellationToken ct)
        {
            Income = income;
            return Step(context, "income");
        }

        public Task MarkPaidAsync(LoopaContext context, string saleId, CancellationToken ct) => Step(context, "paid");

        public async Task<IReadOnlyList<SaleLine>> GetLinesAsync(LoopaContext context, string saleId, CancellationToken ct)
        {
            await Step(context, "lines");
            return [new SaleLine("p1", "Café", 1, 2_000_000, 0, 2_000_000, 0)];
        }

        public Task DecrementStockAsync(LoopaContext context, IReadOnlyList<SaleLine> lines, CancellationToken ct) =>
            FailStock ? throw new BackendUnavailableException("inventario caído") : Step(context, "stock");

        public Task<string?> FindSaleIdAsync(LoopaContext context, string idempotencyKey, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CreateSaleAsync(LoopaContext context, SaleDraft draft, CancellationToken ct) => throw new NotSupportedException();
        public Task AddLinesAsync(LoopaContext context, string saleId, SaleDraft draft, CancellationToken ct) => throw new NotSupportedException();
        public Task AttachQrChargeAsync(LoopaContext context, string saleId, QrCharge charge, CancellationToken ct) => throw new NotSupportedException();
        public Task VoidAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SaleDetails?> GetDetailsAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkInvoicedAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SaleSummary>> ListAllAsync(LoopaContext context, CancellationToken ct) => throw new NotSupportedException();
        public Task<SaleSummary?> GetAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();
        public Task UpdateAsync(LoopaContext context, string saleId, SaleChanges changes, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();

        private Task Step(LoopaContext context, string name)
        {
            Calls.Add(name);
            return Track(context, Task.CompletedTask);
        }

        private T Track<T>(LoopaContext context, T result)
        {
            Contexts.Add(context);
            return result;
        }
    }

    private sealed class ConfirmationProvider : ILoopaQrPaymentProvider
    {
        public ChargeInfo Info { get; set; } = new(Charge, ChargeStatus.Paid, 2_000_000, 53_200, "tr_1");
        public bool IsAvailable => true;
        public Task<ChargeInfo> GetChargeAsync(string commerceId, string chargeId, CancellationToken ct) => Task.FromResult(Info);
        public Task<QrCharge> CreateChargeAsync(LoopaContext context, QrChargeRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task CancelChargeAsync(LoopaContext context, string chargeId, CancellationToken ct) => throw new NotSupportedException();
        public Task<PaymentNotification> VerifyAndParseWebhookAsync(WebhookEnvelope envelope, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class SettingsGateway(Func<bool> inventoryControl) : ILoopaCommerceGateway
    {
        public Task<CommerceSettings?> GetSettingsAsync(LoopaContext context, CancellationToken ct) => Task.FromResult<CommerceSettings?>(new CommerceSettings("acc-1",
            new PaymentGatewaySettings(true, null, null, null, null), new InvoicingSettings(false, null, null, null, null, null, null),
            new SalesSettings(true, inventoryControl(), "hibrido", false, false), new AiSettings(false, null, null, false),
            new OfflineSettings(false, [], null), new PlanSettings(null, null, null)));

        public Task<string?> GetOfflineQrTemplateAsync(LoopaContext context, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}

public class LoopaPaymentWebhookServiceTests
{
    private static readonly PaymentNotification Notification = new("charge.succeeded:tr_1", "charge.succeeded", "nonce-0123456789abcdef", "tr_1");
    private readonly MemoryInbox _inbox = new();
    private readonly RecordingJobs _jobs = new();

    [Fact]
    public async Task A_verified_notification_is_stored_and_queued()
    {
        Assert.Equal(WebhookIngestResult.Accepted, await Service().IngestAsync(Envelope(), default));
        var item = Assert.Single(_inbox.Items);
        Assert.Equal(("openpay", "charge.succeeded:tr_1", "tr_1"), (item.Provider, item.EventId, item.Reference));
        Assert.Equal(JobTypes.ProcessLoopaPaymentWebhook, Assert.Single(_jobs.Queued));
    }

    [Fact]
    public async Task A_resent_event_is_accepted_without_reprocessing()
    {
        _inbox.ExistingEvents.Add("charge.succeeded:tr_1");
        Assert.Equal(WebhookIngestResult.Duplicate, await Service().IngestAsync(Envelope(), default));
        Assert.Empty(_jobs.Queued);
    }

    [Fact]
    public async Task A_replayed_nonce_is_rejected()
    {
        _inbox.UsedNonces.Add(Notification.Nonce);
        Assert.Equal("replayed_nonce", (await Assert.ThrowsAsync<WebhookVerificationException>(() => Service().IngestAsync(Envelope(), default))).Reason);
    }

    [Fact]
    public async Task Without_a_payment_gateway_notifications_are_refused()
    {
        var ex = await Assert.ThrowsAsync<AppException>(() => Service(available: false).IngestAsync(Envelope(), default));
        Assert.Equal((ErrorKind.Unavailable, "payments_unavailable"), (ex.Kind, ex.Code));
    }

    private LoopaPaymentWebhookService Service(bool available = true) => new(new NotifyingProvider(available),
        new WebhookIngestion(_inbox, _jobs, new NoopUnitOfWork(), TimeProvider.System), new StaticMonitor<FeatureFlags>(new FeatureFlags()));

    private static WebhookEnvelope Envelope() => new(new Dictionary<string, string>(), "{}"u8.ToArray());

    private sealed class NotifyingProvider(bool available) : ILoopaQrPaymentProvider
    {
        public bool IsAvailable => available;
        public Task<PaymentNotification> VerifyAndParseWebhookAsync(WebhookEnvelope envelope, CancellationToken ct) => Task.FromResult(Notification);
        public Task<ChargeInfo> GetChargeAsync(string commerceId, string chargeId, CancellationToken ct) => throw new NotSupportedException();
        public Task<QrCharge> CreateChargeAsync(LoopaContext context, QrChargeRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task CancelChargeAsync(LoopaContext context, string chargeId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class MemoryInbox : IWebhookInbox
    {
        public List<WebhookInboxItem> Items { get; } = [];
        public HashSet<string> ExistingEvents { get; } = [];
        public HashSet<string> UsedNonces { get; } = [];

        public Task<bool> TryRegisterNonceAsync(string provider, string nonce, DateTime expiresAt, CancellationToken ct) => Task.FromResult(UsedNonces.Add(nonce));
        public Task<bool> ExistsAsync(string provider, string eventId, CancellationToken ct) => Task.FromResult(ExistingEvents.Contains(eventId));
        public void Add(WebhookInboxItem item) => Items.Add(item);
        public Task<WebhookInboxItem?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Items.FirstOrDefault(i => i.Id == id));
        public Task MarkProcessedAsync(Guid id, string result, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class RecordingJobs : IJobQueue
    {
        public List<string> Queued { get; } = [];
        public void Enqueue<TPayload>(string jobType, TPayload payload, TimeSpan? delay = null) => Queued.Add(jobType);
    }

    private sealed class NoopUnitOfWork : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
    }
}

public class LoopaTreasuryServiceTests
{
    private static readonly LoopaContext Context = new(Guid.NewGuid(), "u-admin", "acc-1");
    private static readonly TreasuryCommand Expense = new(TreasuryType.Expense, SalePaymentMethod.Cash, 1_500_000, 0, "Harina", null, null, "clave-egreso-0001");

    [Theory]
    [InlineData("income_from_sales_only")]
    [InlineData("invalid_fee")]
    [InlineData("future_date")]
    public async Task Treasury_rules_are_checked_before_writing(string code)
    {
        var command = code switch
        {
            "income_from_sales_only" => Expense with { Type = TreasuryType.Income },
            "invalid_fee" => Expense with { FeeMinor = 1 },
            _ => Expense with { Date = DateTime.UtcNow.AddDays(1) },
        };
        var treasury = new MemoryTreasury();
        Assert.Equal(code, (await Assert.ThrowsAsync<AppException>(() => new LoopaTreasuryService(treasury, TimeProvider.System).RegisterAsync(Context, command, default))).Code);
        Assert.Empty(treasury.Created);
    }

    [Fact]
    public async Task The_same_key_returns_the_movement_already_registered()
    {
        var treasury = new MemoryTreasury();
        var service = new LoopaTreasuryService(treasury, TimeProvider.System);
        var (first, replayedFirst) = await service.RegisterAsync(Context, Expense, default);
        var (second, replayedSecond) = await service.RegisterAsync(Context, Expense, default);

        Assert.Equal((false, true, first.Id), (replayedFirst, replayedSecond, second.Id));
        Assert.Single(treasury.Created);
        Assert.Matches("^EGR-[0-9A-F]{12}$", first.Reference);
    }

    [Fact]
    public async Task A_range_must_go_forward() =>
        Assert.Equal("invalid_range", (await Assert.ThrowsAsync<AppException>(() => new LoopaTreasuryService(new MemoryTreasury(), TimeProvider.System)
            .ListAsync(Context, new TreasuryFilter(null, DateTime.UtcNow, DateTime.UtcNow.AddDays(-1)), 1, 10, default))).Code);

    private sealed class MemoryTreasury : ILoopaTreasuryGateway
    {
        public List<TreasuryMovement> Created { get; } = [];

        public Task<TreasuryMovement?> FindByReferenceAsync(LoopaContext context, string reference, CancellationToken ct) =>
            Task.FromResult(Created.FirstOrDefault(m => m.Reference == reference));

        public Task<TreasuryMovement> CreateAsync(LoopaContext context, TreasuryMovementDraft d, CancellationToken ct)
        {
            var movement = new TreasuryMovement($"pago-{Created.Count + 1}", d.Reference, d.Type, d.Method, d.GrossMinor, d.FeeMinor,
                d.GrossMinor - d.FeeMinor, d.ExternalReference, ReconciliationStatus.Confirmed, d.Date, d.Notes, null);
            Created.Add(movement);
            return Task.FromResult(movement);
        }

        public Task<TreasuryPage> ListAsync(LoopaContext context, TreasuryFilter filter, int page, int pageSize, CancellationToken ct) =>
            Task.FromResult(new TreasuryPage(Created, page, false, 1));
    }
}

public class OpenpayWebhookTests
{
    private const string Secret = "secreto-de-prueba";
    private static readonly WebhookSecurityOptions Options = new()
    {
        SignatureHeader = "X-Loopa-Signature", TimestampHeader = "X-Loopa-Timestamp", NonceHeader = "X-Loopa-Nonce", SecretName = "openpay/webhook-secret",
    };

    [Fact]
    public async Task A_signed_openpay_notification_is_identified_by_event_and_transaction()
    {
        var notification = await Parse("""{"type":"charge.succeeded","transaction":{"id":"tr_9","status":"completed"}}""");
        Assert.Equal(("charge.succeeded:tr_9", "charge.succeeded", "tr_9"), (notification.EventId, notification.EventType, notification.ChargeId));
    }

    [Theory]
    [InlineData("""{"type":"charge.succeeded"}""")]
    [InlineData("""{"type":"<script>","transaction":{"id":"tr_9"}}""")]
    [InlineData("""{"type":"charge.succeeded","transaction":{"id":"../x"}}""")]
    [InlineData("""no es json""")]
    public async Task Malformed_notifications_are_rejected(string body) =>
        Assert.Equal("invalid_payload", (await Assert.ThrowsAsync<WebhookVerificationException>(() => Parse(body))).Reason);

    [Fact]
    public async Task A_tampered_body_fails_the_signature() =>
        Assert.Equal("invalid_signature", (await Assert.ThrowsAsync<WebhookVerificationException>(() =>
            Parse("""{"type":"charge.succeeded","transaction":{"id":"tr_9"}}""", tamper: true))).Reason);

    private static Task<PaymentNotification> Parse(string body, bool tamper = false)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = HmacSignature.NewNonce();
        var signature = HmacSignature.Compute(Encoding.UTF8.GetBytes(Secret), timestamp, nonce, bytes);
        var headers = new Dictionary<string, string>
        {
            ["X-Loopa-Signature"] = "v1=" + signature,
            ["X-Loopa-Timestamp"] = timestamp.ToString(CultureInfo.InvariantCulture),
            ["X-Loopa-Nonce"] = nonce,
        };
        var verifier = new WebhookVerifier(new DictionarySecrets(new() { ["openpay/webhook-secret"] = Secret }), TimeProvider.System);
        return OpenpayWebhooks.VerifyAndParseAsync(verifier, Options,
            new WebhookEnvelope(headers, tamper ? Encoding.UTF8.GetBytes(body + " ") : bytes), default);
    }
}

internal sealed class RecordingEvents : ILoopaEventPublisher
{
    public List<LoopaEvent> Published { get; } = [];

    public Task PublishAsync(LoopaEvent loopaEvent, CancellationToken ct)
    {
        Published.Add(loopaEvent);
        return Task.CompletedTask;
    }
}

internal sealed class RecordingAlerts : IAlertNotifier
{
    public List<Alert> Sent { get; } = [];

    public Task NotifyAsync(Alert alert, CancellationToken ct)
    {
        Sent.Add(alert);
        return Task.CompletedTask;
    }
}
