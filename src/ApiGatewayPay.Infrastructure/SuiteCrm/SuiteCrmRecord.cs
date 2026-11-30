using System.Text.Json;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Recurso JSON:API ya validado (tipo e id). Los atributos se leen con conversión explícita: un valor ilegible es una
/// violación del contrato, no un null silencioso. Un atributo ausente sí se lee como null.
/// </summary>
public sealed record SuiteCrmRecord(string Type, string Id, IReadOnlyDictionary<string, JsonElement> Attributes)
{
    public string? GetString(string field) => Read(field, SuiteCrmValues.ReadString);

    public bool? GetBool(string field) => Read(field, SuiteCrmValues.ReadBool);

    public decimal? GetDecimal(string field) => Read(field, SuiteCrmValues.ReadDecimal);

    public long? GetInteger(string field) => Read(field, SuiteCrmValues.ReadInteger);

    public DateTime? GetDateTime(string field) => Read(field, SuiteCrmValues.ReadDateTime);

    public DateOnly? GetDate(string field) => Read(field, SuiteCrmValues.ReadDate);

    public string? GetKey(string field) => Read(field, SuiteCrmValues.ReadKey);

    public IReadOnlyList<string> GetKeys(string field) => Read(field, SuiteCrmValues.ReadKeys) ?? [];

    public long? GetMinorUnits(string field) => Read(field, SuiteCrmValues.ReadMinorUnits);

    private T? Read<T>(string field, Func<JsonElement, T?> read)
    {
        if (!Attributes.TryGetValue(field, out var value)) return default;
        try
        {
            return read(value);
        }
        catch (FormatException ex)
        {
            throw new SuiteCrmContractException($"{Type}.{field}: {ex.Message}.");
        }
    }
}

/// <param name="TotalPages">Total informado por SuiteCRM (meta.total-pages), si lo incluye.</param>
public sealed record SuiteCrmPage(IReadOnlyList<SuiteCrmRecord> Items, int PageNumber, int? TotalPages, bool HasNext);
