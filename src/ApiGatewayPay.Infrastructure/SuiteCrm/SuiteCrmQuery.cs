namespace ApiGatewayPay.Infrastructure.SuiteCrm;

public enum SuiteCrmOperator
{
    Eq,
    Neq,
    Gt,
    Gte,
    Lt,
    Lte,
    Like,
}

/// <summary>
/// Sintaxis de filtros en la query string (Loopa:SuiteCrm:FilterStyle). <see cref="OperatorKey"/> es la de la documentación
/// de la API V8 y la que acepta el SuiteCRM de Loopa (confirmado en la prueba de humo). <see cref="OperatorValue"/>, la del
/// ejemplo "Filtrar Accounts" de loopav1.json, lo rechaza con 400 "Filter operator operator is invalid".
/// </summary>
public enum SuiteCrmFilterStyle
{
    /// <summary><c>filter[campo][operator]=eq&amp;filter[campo][value]=valor</c></summary>
    OperatorValue,
    /// <summary><c>filter[campo][eq]=valor</c>, con <c>filter[operator]=and</c> si hay varios filtros.</summary>
    OperatorKey,
}

public sealed record SuiteCrmFilter(string Field, SuiteCrmOperator Operator, object Value);

/// <summary>Consulta de listado: filtros (un filtro por campo, combinados con AND), orden y paginación.</summary>
public sealed class SuiteCrmQuery
{
    private readonly List<SuiteCrmFilter> _filters = [];

    public IReadOnlyList<SuiteCrmFilter> Filters => _filters;
    public int PageNumber { get; private set; } = 1;
    public int PageSize { get; private set; } = 20;
    public string? SortField { get; private set; }
    public bool SortDescending { get; private set; }

    public SuiteCrmQuery Where(string field, SuiteCrmOperator op, object value)
    {
        JsonApi.EnsureFieldName(field);
        ArgumentNullException.ThrowIfNull(value);
        _ = SuiteCrmValues.ToQueryValue(value); // tipos no soportados fallan al construir la consulta, no al enviarla
        if (_filters.Any(f => f.Field == field))
            throw new ArgumentException($"Ya existe un filtro sobre {field}.", nameof(field));
        _filters.Add(new SuiteCrmFilter(field, op, value));
        return this;
    }

    /// <summary>Orden del listado: sort=campo o sort=-campo (API V8).</summary>
    public SuiteCrmQuery OrderBy(string field, bool descending = false)
    {
        JsonApi.EnsureFieldName(field);
        SortField = field;
        SortDescending = descending;
        return this;
    }

    public SuiteCrmQuery Page(int number, int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        PageNumber = number;
        PageSize = size;
        return this;
    }

    public string ToQueryString(SuiteCrmFilterStyle style, int maxPageSize)
    {
        var parts = new List<string>();
        if (style == SuiteCrmFilterStyle.OperatorKey && _filters.Count > 1) parts.Add("filter[operator]=and");
        foreach (var filter in _filters)
        {
            var op = filter.Operator.ToString().ToLowerInvariant();
            var value = Uri.EscapeDataString(SuiteCrmValues.ToQueryValue(filter.Value));
            if (style == SuiteCrmFilterStyle.OperatorValue)
            {
                parts.Add($"filter[{filter.Field}][operator]={op}");
                parts.Add($"filter[{filter.Field}][value]={value}");
            }
            else
            {
                parts.Add($"filter[{filter.Field}][{op}]={value}");
            }
        }
        if (SortField is not null) parts.Add($"sort={(SortDescending ? "-" : "")}{SortField}");
        parts.Add($"page[number]={PageNumber}");
        parts.Add($"page[size]={Math.Min(PageSize, maxPageSize)}");
        return string.Join('&', parts);
    }

    /// <summary>
    /// Verificación local de los filtros de igualdad. Si SuiteCRM ignorara un filtro (sintaxis no soportada) devolvería
    /// registros de más; aquí se descartan, de modo que un filtro mal interpretado nunca expone datos ajenos.
    /// Un registro sin el atributo filtrado se descarta (fail-closed).
    /// </summary>
    public bool Matches(SuiteCrmRecord record) =>
        _filters.Where(f => f.Operator == SuiteCrmOperator.Eq)
            .All(f => record.Attributes.TryGetValue(f.Field, out var actual) && SuiteCrmValues.AreEqual(actual, f.Value));
}
