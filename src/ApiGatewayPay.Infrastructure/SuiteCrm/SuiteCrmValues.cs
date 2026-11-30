using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Conversión entre tipos .NET y el formato de SuiteCRM (contrato loopav1.json): booleanos como 1/0, montos como número
/// decimal, fechas "yyyy-MM-dd HH:mm:ss" en UTC. La escritura es estricta (sin double ni fechas locales); la lectura es
/// tolerante porque SuiteCRM suele devolver los atributos como texto ("1", "41300.000000").
/// </summary>
public static class SuiteCrmValues
{
    public const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss";
    public const string DateFormat = "yyyy-MM-dd";

    public static JsonNode? ToWire(object? value) => value switch
    {
        null => null,
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b ? 1 : 0),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        decimal d => JsonValue.Create(d),
        DateTime dt => JsonValue.Create(FormatDateTime(dt)),
        DateTimeOffset dto => JsonValue.Create(dto.UtcDateTime.ToString(DateTimeFormat, CultureInfo.InvariantCulture)),
        DateOnly d => JsonValue.Create(d.ToString(DateFormat, CultureInfo.InvariantCulture)),
        _ => throw new ArgumentException($"Tipo no soportado hacia SuiteCRM: {value.GetType().Name} (use decimal para montos).", nameof(value)),
    };

    /// <summary>Representación textual del valor para filtros en la query string.</summary>
    public static string ToQueryValue(object value) => ToWire(value) switch
    {
        null => throw new ArgumentNullException(nameof(value)),
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var node => node.ToJsonString(),
    };

    public static string? ReadString(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() is { Length: > 0 } s ? s : null,
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => e.GetRawText(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => throw new FormatException("se esperaba texto"),
    };

    public static bool? ReadBool(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when e.TryGetInt32(out var n) && n is 0 or 1 => n == 1,
        JsonValueKind.String => e.GetString() switch
        {
            "1" or "true" => true,
            "0" or "false" => false,
            "" => null,
            _ => throw new FormatException("se esperaba un booleano"),
        },
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => throw new FormatException("se esperaba un booleano"),
    };

    public static decimal? ReadDecimal(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number when e.TryGetDecimal(out var d) => d,
        JsonValueKind.String when e.GetString() is "" => null,
        JsonValueKind.String when decimal.TryParse(e.GetString(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var d) => d,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => throw new FormatException("se esperaba un número decimal"),
    };

    public static long? ReadInteger(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number when e.TryGetInt64(out var n) => n,
        JsonValueKind.String when e.GetString() is "" => null,
        JsonValueKind.String when long.TryParse(e.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => throw new FormatException("se esperaba un número entero"),
    };

    /// <summary>Acepta el formato de base de datos (se asume UTC) o ISO 8601 con zona horaria. Devuelve siempre UTC.</summary>
    public static DateTime? ReadDateTime(JsonElement e)
    {
        if (e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (e.ValueKind != JsonValueKind.String) throw new FormatException("se esperaba una fecha y hora");
        var s = e.GetString();
        if (string.IsNullOrEmpty(s)) return null;
        if (DateTime.TryParseExact(s, DateTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var db))
            return db;
        if (s.Contains('T', StringComparison.Ordinal) &&
            DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var iso))
            return iso.UtcDateTime;
        throw new FormatException("se esperaba una fecha y hora");
    }

    public static DateOnly? ReadDate(JsonElement e)
    {
        if (e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (e.ValueKind == JsonValueKind.String && e.GetString() is { } s)
        {
            if (s.Length == 0) return null;
            if (DateOnly.TryParseExact(s, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return date;
        }
        throw new FormatException("se esperaba una fecha");
    }

    /// <summary>Igualdad semántica entre un atributo devuelto por SuiteCRM y el valor de un filtro.</summary>
    public static bool AreEqual(JsonElement actual, object expected)
    {
        try
        {
            return expected switch
            {
                bool b => ReadBool(actual) == b,
                int or long or decimal => ReadDecimal(actual) == Convert.ToDecimal(expected, CultureInfo.InvariantCulture),
                // MySQL compara texto sin distinguir mayúsculas con la colación por defecto de SuiteCRM.
                string s => string.Equals(ReadString(actual) ?? "", s, StringComparison.OrdinalIgnoreCase),
                _ => string.Equals(ReadString(actual), ToQueryValue(expected), StringComparison.Ordinal),
            };
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string FormatDateTime(DateTime value) => value.Kind == DateTimeKind.Utc
        ? value.ToString(DateTimeFormat, CultureInfo.InvariantCulture)
        : throw new ArgumentException("Las fechas hacia SuiteCRM deben estar en UTC (DateTimeKind.Utc).", nameof(value));
}
