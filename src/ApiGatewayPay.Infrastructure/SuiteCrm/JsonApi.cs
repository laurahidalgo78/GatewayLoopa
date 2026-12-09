using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>Lectura y escritura de documentos JSON:API de SuiteCRM V8, con validación estricta de lo que se recibe.</summary>
public static partial class JsonApi
{
    public const string MediaType = "application/vnd.api+json";

    public static byte[] WriteResource(string type, string? id, IReadOnlyDictionary<string, object?>? attributes)
    {
        var data = new JsonObject { ["type"] = type };
        if (id is not null) data["id"] = id;
        if (attributes is not null)
        {
            var attrs = new JsonObject();
            foreach (var (field, value) in attributes)
            {
                EnsureFieldName(field);
                attrs[field] = SuiteCrmValues.ToWire(value);
            }
            data["attributes"] = attrs;
        }
        return JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["data"] = data });
    }

    public static SuiteCrmRecord ReadResource(JsonElement root, string expectedType)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data))
            throw new SuiteCrmContractException("La respuesta no contiene 'data'.");
        return ReadRecord(data, expectedType);
    }

    public static SuiteCrmPage ReadPage(JsonElement root, string expectedType, int pageNumber)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new SuiteCrmContractException("La respuesta de un listado no contiene un arreglo 'data'.");
        var items = data.EnumerateArray().Select(item => ReadRecord(item, expectedType)).ToList();

        int? totalPages = null;
        if (root.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("total-pages", out var total))
        {
            try
            {
                totalPages = (int?)SuiteCrmValues.ReadInteger(total);
            }
            catch (FormatException)
            {
                throw new SuiteCrmContractException("meta.total-pages inválido.");
            }
        }
        var hasNextLink = root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Object &&
                          links.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String;
        return new SuiteCrmPage(items, pageNumber, totalPages, totalPages is { } t ? pageNumber < t : hasNextLink);
    }

    /// <summary>Registros de una relación: un arreglo, o un objeto (o null) si el otro extremo es uno solo.</summary>
    public static IReadOnlyList<SuiteCrmRecord> ReadRelated(JsonElement root, string expectedType)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data))
            throw new SuiteCrmContractException("La respuesta de una relación no contiene 'data'.");
        return data.ValueKind switch
        {
            JsonValueKind.Array => [.. data.EnumerateArray().Select(item => ReadRecord(item, expectedType))],
            JsonValueKind.Object => [ReadRecord(data, expectedType)],
            JsonValueKind.Null => [],
            _ => throw new SuiteCrmContractException("La respuesta de una relación tiene un 'data' inválido."),
        };
    }

    /// <summary>Título del primer error ("errors" como arreglo JSON:API u objeto, según versión). Solo para el log.</summary>
    /// <summary>
    /// "title: detail" del primer error, solo para el log. El título suele ser genérico ("Bad Request"); el motivo (campo u
    /// operador de filtro desconocido, valor de lista inválido…) viene en detail.
    /// </summary>
    public static string? TryReadError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("errors", out var errors)) return null;
        var first = errors.ValueKind == JsonValueKind.Array ? errors.EnumerateArray().FirstOrDefault() : errors;
        if (first.ValueKind != JsonValueKind.Object) return null;
        var title = first.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var detail = first.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        var text = string.Join(": ", new[] { title, detail }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (text.Length == 0) return null;
        return text.Length > 300 ? text[..300] : text;
    }

    public static bool IsValidId(string? id) => id is not null && Id().IsMatch(id);

    /// <summary>
    /// "id" nunca es un atributo (es el del recurso). "type" sí puede serlo: AOS_Products lo usa (Good/Service) en el contrato,
    /// aunque JSON:API lo desaconseje.
    /// </summary>
    public static void EnsureFieldName(string field)
    {
        if (!FieldName().IsMatch(field) || field is "id")
            throw new ArgumentException($"Nombre de campo de SuiteCRM inválido: {field}", nameof(field));
    }

    /// <summary>
    /// SuiteCRM V8 responde con el nombre del objeto, que en los módulos nativos es el del módulo en singular
    /// (Accounts → Account, Contacts → Contact, Cases → Case); en los módulos de Loopa coincide con el del módulo.
    /// </summary>
    internal static bool IsExpectedType(string actual, string module) =>
        actual == module || (module.Length > 1 && module.EndsWith('s') && actual == module[..^1]);

    private static SuiteCrmRecord ReadRecord(JsonElement item, string expectedType)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new SuiteCrmContractException("Recurso JSON:API inválido.");
        if (!item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !IsExpectedType(type.GetString()!, expectedType))
            throw new SuiteCrmContractException($"Se esperaba un recurso de tipo {expectedType}.");
        if (!item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || !IsValidId(id.GetString()))
            throw new SuiteCrmContractException($"Recurso {expectedType} sin id válido.");

        var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (item.TryGetProperty("attributes", out var attrs))
        {
            if (attrs.ValueKind != JsonValueKind.Object) throw new SuiteCrmContractException($"Atributos de {expectedType} inválidos.");
            foreach (var property in attrs.EnumerateObject()) attributes[property.Name] = property.Value.Clone();
        }
        return new SuiteCrmRecord(expectedType, id.GetString()!, attributes);
    }

    /// <summary>Ids de SuiteCRM (UUID, o ids heredados como "1"): nunca caracteres que alteren una ruta.</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex Id();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,63}$")]
    private static partial Regex FieldName();
}
