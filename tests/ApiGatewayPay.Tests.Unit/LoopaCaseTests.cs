using System.ComponentModel.DataAnnotations;
using ApiGatewayPay.Api.Contracts;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.SuiteCrm;

namespace ApiGatewayPay.Tests.Unit;

public class LoopaCaseTests
{
    private static readonly LoopaContext Context = new(Guid.NewGuid(), "u-cajero", "acc-1", "sg-1", "cajero");

    [Fact]
    public void Lists_can_be_sorted_newest_first()
    {
        var query = new SuiteCrmQuery().Where("account_id", SuiteCrmOperator.Eq, "acc-1").OrderBy("date_entered", descending: true).Page(2, 10);
        Assert.Equal("filter[account_id][operator]=eq&filter[account_id][value]=acc-1&sort=-date_entered&page[number]=2&page[size]=10",
            query.ToQueryString(SuiteCrmFilterStyle.OperatorValue, 100));
        Assert.Contains("sort=date_entered&", new SuiteCrmQuery().OrderBy("date_entered").ToQueryString(SuiteCrmFilterStyle.OperatorValue, 100));
        Assert.ThrowsAny<ArgumentException>(() => new SuiteCrmQuery().OrderBy("date_entered&page[size]=1000"));
    }

    [Theory]
    [InlineData("new", CaseStatus.New, true)]
    [InlineData("open_pending_input", CaseStatus.PendingInput, true)]
    [InlineData("closed_closed", CaseStatus.Closed, false)]
    [InlineData("duplicate", CaseStatus.Duplicate, false)]
    public void Both_suitecrm_status_variants_are_read(string key, CaseStatus status, bool open)
    {
        Assert.Equal(status, SuiteCrmCaseKeys.ReadStatus(key));
        Assert.Equal(open, new SupportCase("c", null, "x", null, status, null, null, null, null).IsOpen);
    }

    [Fact]
    public void Unknown_keys_are_not_guessed()
    {
        Assert.Null(SuiteCrmCaseKeys.ReadStatus("en_progreso"));
        Assert.Null(SuiteCrmCaseKeys.ReadPriority("urgente"));
        Assert.Null(new SupportCase("c", null, "x", null, null, null, null, null, null).IsOpen);
    }

    [Fact]
    public async Task A_case_is_created_trimmed_and_a_blank_one_is_rejected()
    {
        var gateway = new RecordingCases();
        var service = new LoopaCaseService(gateway);

        await service.CreateAsync(Context, new SupportCaseDraft("  Duda con dispersión  ", "  No llegó el abono \n", CasePriority.High), default);
        Assert.Equal(new SupportCaseDraft("Duda con dispersión", "No llegó el abono", CasePriority.High), gateway.Created);

        var blank = await Assert.ThrowsAsync<AppException>(() => service.CreateAsync(Context, new SupportCaseDraft("   ", "texto", CasePriority.Low), default));
        Assert.Equal("invalid_case", blank.Code);
    }

    [Theory]
    [InlineData("Duda con dispersión", "Línea 1\nLínea 2\tcon tabulador", "alta", true)]
    [InlineData("<script>alert(1)</script>", "texto", null, false)]
    [InlineData("Asunto", "<img src=x onerror=alert(1)>", null, false)]
    [InlineData("Asunto", "texto con campana \u0007", null, false)]
    [InlineData("Asunto", "texto", "urgente", false)]
    public void Case_text_rejects_html_and_control_characters(string asunto, string descripcion, string? prioridad, bool valid)
    {
        var request = new CasoRequest { Asunto = asunto, Descripcion = descripcion, Prioridad = prioridad };
        Assert.Equal(valid, Validator.TryValidateObject(request, new ValidationContext(request), [], validateAllProperties: true));
    }

    [Fact]
    public void The_default_priority_is_medium() =>
        Assert.Equal(CasePriority.Medium, new CasoRequest { Asunto = "Asunto", Descripcion = "texto" }.ToDraft().Priority);

    private sealed class RecordingCases : ILoopaCaseGateway
    {
        public SupportCaseDraft? Created { get; private set; }

        public Task<SupportCasePage> ListAsync(LoopaContext context, int page, int pageSize, CancellationToken ct) => throw new NotSupportedException();

        public Task<SupportCase> CreateAsync(LoopaContext context, SupportCaseDraft draft, CancellationToken ct)
        {
            Created = draft;
            return Task.FromResult(new SupportCase("caso-1", "1001", draft.Subject, draft.Description, CaseStatus.New, draft.Priority, null, null, null));
        }
    }
}
