using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Backend;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.Invoicing;
using ApiGatewayPay.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ApiGatewayPay.Tests.Unit;

public class NitTests
{
    [Theory]
    [InlineData("800197268", "4")] // DIAN
    [InlineData("890903938", "8")] // Bancolombia
    public void The_check_digit_follows_the_dian_algorithm(string nit, string expected) => Assert.Equal(expected, Nit.CheckDigit(nit));

    [Fact]
    public void A_nit_with_the_wrong_check_digit_is_rejected()
    {
        var customer = new InvoiceCustomer(IdentificationType.Nit, "800197268", "5", "DIAN", "a@b.co", TaxRegime.VatResponsible, null);
        Assert.Equal("invalid_check_digit", Assert.Throws<AppException>(customer.EnsureValid).Code);
        (customer with { CheckDigit = "4" }).EnsureValid();
        (customer with { IdType = IdentificationType.Cc, CheckDigit = null }).EnsureValid(); // CC no lleva DV
    }
}

public class LoopaInvoiceServiceTests
{
    private static readonly LoopaContext Context = new(Guid.NewGuid(), "u-cajero", "acc-1", "sg-1", "cajero");
    private static readonly InvoiceCustomer Customer = new(IdentificationType.Nit, "800197268", "4", "Cliente SAS", "c@cliente.co", TaxRegime.VatResponsible, null);

    private readonly FakeTime _time = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));
    private readonly InvoicingSales _sales = new();
    private readonly InvoiceBackend _invoices = new();
    private readonly InvoiceProvider _provider = new();
    private readonly MemoryInvoiceStore _store = new();
    private InvoicingSettings _invoicing = new(true, "proveedor", "FE", "18760000099", 1, 5000, new DateOnly(2027, 12, 31));

    [Fact]
    public async Task A_paid_sale_is_invoiced_with_the_next_number_and_marked()
    {
        var (invoice, replayed) = await Issue();
        Assert.False(replayed);
        Assert.Equal((InvoiceStatus.Accepted, "FE-1"), (invoice.Status, invoice.FullNumber));
        Assert.Equal(new[] { "customer", "create:FE-1", "record:Accepted" }, _invoices.Calls);
        Assert.Equal(new[] { "invoiced" }, _sales.Calls);
        Assert.Equal(1, _provider.Submissions);
        Assert.Equal(InvoiceReservationStatus.Accepted, _store.Status("venta-1"));
    }

    [Fact]
    public async Task An_invoiced_sale_returns_its_invoice_without_issuing_another()
    {
        await Issue();
        var (_, replayed) = await Issue();
        Assert.True(replayed);
        Assert.Equal(1, _provider.Submissions);
    }

    [Fact]
    public async Task An_invoice_being_issued_is_not_issued_twice()
    {
        await _store.ReserveAsync("acc-1", "venta-1", Resolution(), default);
        Assert.Equal("invoice_in_progress", (await Assert.ThrowsAsync<AppException>(Issue)).Code);
        Assert.Equal(0, _provider.Submissions);
    }

    [Fact]
    public async Task A_rejected_invoice_is_retried_with_the_same_number()
    {
        _provider.Reject = true;
        Assert.Equal("invoice_rejected", (await Assert.ThrowsAsync<AppException>(Issue)).Code);
        Assert.Equal(InvoiceReservationStatus.Rejected, _store.Status("venta-1"));

        _provider.Reject = false;
        var (invoice, _) = await Issue();
        Assert.Equal("FE-1", invoice.FullNumber);
        Assert.Contains("retry:factura-1", _invoices.Calls);
        Assert.Single(_invoices.Calls, c => c.StartsWith("create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_provider_outage_leaves_the_invoice_pending_and_the_number_reserved()
    {
        _provider.Fail = true;
        var ex = await Assert.ThrowsAsync<AppException>(Issue);
        Assert.Equal((ErrorKind.Unavailable, "invoicing_unavailable"), (ex.Kind, ex.Code));
        Assert.Contains("record:PendingSubmission", _invoices.Calls);
        Assert.Equal(InvoiceReservationStatus.Rejected, _store.Status("venta-1")); // retomable con el mismo número
    }

    [Theory]
    [InlineData("sale_not_paid")]
    [InlineData("invoicing_disabled")]
    [InlineData("resolution_missing")]
    [InlineData("resolution_expired")]
    [InlineData("invoicing_unavailable")]
    [InlineData("resolution_exhausted")]
    public async Task Preconditions_are_checked_before_issuing(string code)
    {
        switch (code)
        {
            case "sale_not_paid": _sales.Status = SaleStatus.Pending; break;
            case "invoicing_disabled": _invoicing = _invoicing with { Enabled = false }; break;
            case "resolution_missing": _invoicing = _invoicing with { Prefix = null }; break;
            case "resolution_expired": _invoicing = _invoicing with { ValidUntil = new DateOnly(2026, 11, 30) }; break;
            case "invoicing_unavailable": _provider.Available = false; break;
            default: _invoicing = _invoicing with { RangeEnd = 1 }; await _store.ReserveAsync("acc-1", "otra-venta", Resolution(), default); break; // el único número ya se usó
        }
        Assert.Equal(code, (await Assert.ThrowsAsync<AppException>(Issue)).Code);
        Assert.Equal(0, _provider.Submissions);
    }

    private Task<InvoiceResult> Issue() => new LoopaInvoiceService(new InvoicingCommerce(() => _invoicing), _sales, _invoices, _provider, _store, _time,
        NullLogger<LoopaInvoiceService>.Instance).IssueAsync(Context, "venta-1", Customer, default);

    private InvoiceResolution Resolution() => new(_invoicing.Prefix!, _invoicing.ResolutionNumber!, _invoicing.RangeStart!.Value, _invoicing.RangeEnd!.Value, _invoicing.ValidUntil!.Value);

    private sealed class InvoicingCommerce(Func<InvoicingSettings> invoicing) : ILoopaCommerceGateway
    {
        public Task<CommerceSettings?> GetSettingsAsync(LoopaContext context, CancellationToken ct) => Task.FromResult<CommerceSettings?>(new CommerceSettings("acc-1",
            new PaymentGatewaySettings(false, null, null, null, null), invoicing(), new SalesSettings(false, false, null, false, false),
            new AiSettings(false, null, null, false), new OfflineSettings(false, [], null), new PlanSettings(null, null, null)));

        public Task<string?> GetOfflineQrTemplateAsync(LoopaContext context, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class InvoicingSales : ILoopaSalesGateway
    {
        public SaleStatus Status { get; set; } = SaleStatus.Paid;
        public List<string> Calls { get; } = [];

        public Task<SaleDetails?> GetDetailsAsync(LoopaContext context, string saleId, CancellationToken ct) =>
            Task.FromResult<SaleDetails?>(new SaleDetails(saleId, "VTA-1", Status, false, new SaleTotals(100_000, 0, 19_000, 0, 119_000)));

        public Task MarkInvoicedAsync(LoopaContext context, string saleId, CancellationToken ct)
        {
            Calls.Add("invoiced");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SaleLine>> GetLinesAsync(LoopaContext context, string saleId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SaleLine>>([new SaleLine("p1", "Café", 1, 100_000, 19m, 100_000, 19_000)]);

        public Task<string?> FindSaleIdAsync(LoopaContext context, string idempotencyKey, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CreateSaleAsync(LoopaContext context, SaleDraft draft, CancellationToken ct) => throw new NotSupportedException();
        public Task AddLinesAsync(LoopaContext context, string saleId, SaleDraft draft, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordIncomeAsync(LoopaContext context, string saleId, IncomeRecord income, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasIncomeAsync(LoopaContext context, string saleId, string externalReference, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkPaidAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SaleReference?> FindByChargeAsync(string chargeId, CancellationToken ct) => throw new NotSupportedException();
        public Task AttachQrChargeAsync(LoopaContext context, string saleId, QrCharge charge, CancellationToken ct) => throw new NotSupportedException();
        public Task VoidAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();
        public Task DecrementStockAsync(LoopaContext context, IReadOnlyList<SaleLine> lines, CancellationToken ct) => throw new NotSupportedException();
        public Task<SaleState?> GetStateAsync(LoopaContext context, string saleId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class InvoiceBackend : ILoopaInvoiceGateway
    {
        private readonly Dictionary<string, InvoiceRecord> _records = [];
        public List<string> Calls { get; } = [];

        public Task<string> UpsertCustomerAsync(LoopaContext context, InvoiceCustomer customer, CancellationToken ct)
        {
            Calls.Add("customer");
            return Task.FromResult("contacto-1");
        }

        public Task<string> CreateAsync(LoopaContext context, string saleId, string customerId, ElectronicInvoice invoice, CancellationToken ct)
        {
            Calls.Add("create:" + invoice.FullNumber);
            var id = $"factura-{_records.Count + 1}";
            _records[id] = new InvoiceRecord(id, invoice.FullNumber, invoice.Resolution.Prefix, invoice.Number, InvoiceStatus.Processing, null, null, null, null, null, null);
            return Task.FromResult(id);
        }

        public Task RetryAsync(LoopaContext context, string invoiceId, string customerId, CancellationToken ct)
        {
            Calls.Add("retry:" + invoiceId);
            return Task.CompletedTask;
        }

        public Task RecordSubmissionAsync(LoopaContext context, string invoiceId, InvoiceSubmission submission, CancellationToken ct)
        {
            Calls.Add("record:" + submission.Status);
            _records[invoiceId] = _records[invoiceId] with { Status = submission.Status, Cufe = submission.Cufe };
            return Task.CompletedTask;
        }

        public Task<InvoiceRecord?> GetAsync(LoopaContext context, string invoiceId, CancellationToken ct) =>
            Task.FromResult(_records.TryGetValue(invoiceId, out var r) ? r : null);
    }

    private sealed class InvoiceProvider : ILoopaInvoicingProvider
    {
        public bool Available { get; set; } = true;
        public bool Reject { get; set; }
        public bool Fail { get; set; }
        public int Submissions { get; private set; }
        public bool IsAvailable => Available;

        public Task<InvoiceSubmission> SubmitAsync(LoopaContext context, ElectronicInvoice invoice, CancellationToken ct)
        {
            Submissions++;
            if (Fail) throw new BackendUnavailableException("proveedor caído");
            return Task.FromResult(Reject
                ? new InvoiceSubmission(InvoiceStatus.Rejected, null, null, null, null, ["FAD06: rechazo"], "{}")
                : new InvoiceSubmission(InvoiceStatus.Accepted, "cufe", "https://x/1.xml", "https://x/1.pdf", "tx", [], "{}"));
        }
    }

    private sealed class MemoryInvoiceStore : ILoopaInvoiceStore
    {
        private readonly Dictionary<string, InvoiceReservation> _reservations = [];

        public InvoiceReservationStatus? Status(string saleId) => _reservations.TryGetValue(saleId, out var r) ? r.Status : null;

        public Task<InvoiceReservation?> ReserveAsync(string commerceId, string saleId, InvoiceResolution resolution, CancellationToken ct)
        {
            if (_reservations.TryGetValue(saleId, out var existing)) return Task.FromResult<InvoiceReservation?>(existing with { Existing = true });
            var next = resolution.RangeStart + _reservations.Count;
            if (next > resolution.RangeEnd) return Task.FromResult<InvoiceReservation?>(null);
            _reservations[saleId] = new InvoiceReservation(next, null, InvoiceReservationStatus.Processing, new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc), false);
            return Task.FromResult<InvoiceReservation?>(_reservations[saleId]);
        }

        public Task<bool> TryResumeAsync(string commerceId, string saleId, InvoiceReservation current, CancellationToken ct)
        {
            _reservations[saleId] = _reservations[saleId] with { Status = InvoiceReservationStatus.Processing };
            return Task.FromResult(true);
        }

        public Task SetInvoiceIdAsync(string commerceId, string saleId, string invoiceId, CancellationToken ct)
        {
            _reservations[saleId] = _reservations[saleId] with { InvoiceId = invoiceId };
            return Task.CompletedTask;
        }

        public Task SetStatusAsync(string commerceId, string saleId, InvoiceReservationStatus status, CancellationToken ct)
        {
            _reservations[saleId] = _reservations[saleId] with { Status = status };
            return Task.CompletedTask;
        }
    }
}

public class SimulatedInvoicingProviderTests
{
    private static readonly ElectronicInvoice Invoice = new("acc-1", "VTA-1", new InvoiceResolution("FE", "18760000099", 1, 5000, new DateOnly(2027, 12, 31)), 7,
        new InvoiceCustomer(IdentificationType.Cc, "1018273645", null, "Carlos Gómez", "c@x.co", TaxRegime.NotVatResponsible, null),
        new SaleTotals(100_000, 0, 19_000, 0, 119_000), [], DateTime.UtcNow);

    [Fact]
    public async Task The_cufe_is_a_sha384_that_does_not_change_when_the_same_number_is_retried()
    {
        var first = await new SimulatedInvoicingProvider().SubmitAsync(null!, Invoice, default);
        var retry = await new SimulatedInvoicingProvider().SubmitAsync(null!, Invoice with { IssuedAt = DateTime.UtcNow.AddMinutes(5) }, default);
        Assert.Equal(InvoiceStatus.Accepted, first.Status);
        Assert.Matches("^[0-9a-f]{96}$", first.Cufe);
        Assert.Equal(first.Cufe, retry.Cufe);
        Assert.EndsWith("/FE-7.pdf", first.PdfUrl);
    }

    [Fact]
    public async Task A_customer_marked_rechazo_simulates_a_dian_rejection() =>
        Assert.Equal(InvoiceStatus.Rejected, (await new SimulatedInvoicingProvider().SubmitAsync(null!,
            Invoice with { Customer = Invoice.Customer with { Name = "RECHAZO SAS" } }, default)).Status);
}

public sealed class EfLoopaInvoiceStoreTests : IDisposable
{
    private static readonly InvoiceResolution Resolution = new("FE", "18760000099", 10, 11, new DateOnly(2027, 12, 31));
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;

    public EfLoopaInvoiceStoreTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    [Fact]
    public async Task Numbers_are_consecutive_within_the_range_one_per_sale()
    {
        var store = new EfLoopaInvoiceStore(_db, TimeProvider.System);
        var first = await store.ReserveAsync("acc-1", "venta-a", Resolution, default);
        var second = await store.ReserveAsync("acc-1", "venta-b", Resolution, default);
        var again = await store.ReserveAsync("acc-1", "venta-a", Resolution, default);
        var exhausted = await store.ReserveAsync("acc-1", "venta-c", Resolution, default);
        var otherCommerce = await store.ReserveAsync("acc-2", "venta-x", Resolution, default);

        Assert.Equal((10L, false), (first!.Number, first.Existing));
        Assert.Equal(11L, second!.Number);
        Assert.Equal((10L, true), (again!.Number, again.Existing));
        Assert.Null(exhausted);                 // rango 10-11 agotado
        Assert.Equal(10L, otherCommerce!.Number); // la numeración es por comercio
    }

    [Fact]
    public async Task Only_one_request_can_resume_a_reservation()
    {
        var store = new EfLoopaInvoiceStore(_db, TimeProvider.System);
        var reservation = (await store.ReserveAsync("acc-1", "venta-a", Resolution, default))!;
        await store.SetStatusAsync("acc-1", "venta-a", InvoiceReservationStatus.Rejected, default);
        var rejected = reservation with { Status = InvoiceReservationStatus.Rejected };

        Assert.True(await store.TryResumeAsync("acc-1", "venta-a", rejected, default));
        Assert.False(await store.TryResumeAsync("acc-1", "venta-a", rejected, default)); // ya la retomó otra petición
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
