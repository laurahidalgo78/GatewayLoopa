using System.Text.RegularExpressions;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>Entidades de Loopa (nombres funcionales del documento técnico).</summary>
public enum LoopaModule
{
    Comercios,
    Parametrizacion,
    Ventas,
    VentaItems,
    Pagos,
    FacturacionElectronica,
    Productos,
    ImagenesProducto,
    PerfilEmpresa,
    Clientes,
    Cotizaciones,
    FacturasPlan,
    Tareas,
    Casos,
    Usuarios,
}

public enum LoopaRelationship
{
    ComercioVentas,
    ComercioParametrizacion,
    ComercioPerfil,
    VentaItems,
    VentaPagos,
    VentaFacturas,
    VentaCliente,
}

public sealed record SuiteCrmRelationshipInfo(LoopaModule From, LoopaModule To, string Name);

/// <summary>
/// Traduce las entidades de Loopa a los nombres reales de SuiteCRM. Los nombres por defecto son los del contrato
/// (loopav1.json: módulos LP_LP_*, relaciones con o sin sufijo _1) y, para usuarios, grupos y roles, los módulos y
/// enlaces nativos de SuiteCRM. Se pueden sobrescribir en Loopa:SuiteCrm:Modules / :Relationships sin tocar código.
/// Los nombres validados son los únicos que llegan a una URL.
/// </summary>
public sealed partial class SuiteCrmCatalog
{
    private static readonly Dictionary<LoopaModule, string> DefaultModules = new()
    {
        [LoopaModule.Comercios] = "Accounts",
        [LoopaModule.Parametrizacion] = "LP_LP_Parametrizacion",
        [LoopaModule.Ventas] = "LP_LP_Ventas",
        [LoopaModule.VentaItems] = "LP_LP_VentaItems",
        [LoopaModule.Pagos] = "LP_LP_Pagos",
        [LoopaModule.FacturacionElectronica] = "LP_LP_FacturacionElectronica",
        [LoopaModule.Productos] = "AOS_Products",
        [LoopaModule.ImagenesProducto] = "LP_LP_ImagenesProducto",
        [LoopaModule.PerfilEmpresa] = "LP_LP_PerfilEmpresa",
        [LoopaModule.Clientes] = "Contacts",
        [LoopaModule.Cotizaciones] = "AOS_Quotes",
        [LoopaModule.FacturasPlan] = "AOS_Invoices",
        [LoopaModule.Tareas] = "Tasks",
        [LoopaModule.Casos] = "Cases",
        [LoopaModule.Usuarios] = "Users",
    };

    private static readonly Dictionary<LoopaRelationship, SuiteCrmRelationshipInfo> DefaultRelationships = new()
    {
        [LoopaRelationship.ComercioVentas] = new(LoopaModule.Comercios, LoopaModule.Ventas, "accounts_lp_lp_ventas_1"),
        [LoopaRelationship.ComercioParametrizacion] = new(LoopaModule.Comercios, LoopaModule.Parametrizacion, "accounts_lp_lp_parametrizacion_1"),
        [LoopaRelationship.ComercioPerfil] = new(LoopaModule.Comercios, LoopaModule.PerfilEmpresa, "accounts_lp_lp_perfilempresa_1"),
        [LoopaRelationship.VentaItems] = new(LoopaModule.Ventas, LoopaModule.VentaItems, "lp_lp_ventas_lp_lp_ventaitems"),
        [LoopaRelationship.VentaPagos] = new(LoopaModule.Ventas, LoopaModule.Pagos, "lp_lp_ventas_lp_lp_pagos"),
        [LoopaRelationship.VentaFacturas] = new(LoopaModule.Ventas, LoopaModule.FacturacionElectronica, "lp_lp_ventas_lp_lp_facturacionelectronica"),
        [LoopaRelationship.VentaCliente] = new(LoopaModule.Ventas, LoopaModule.Clientes, "contacts_lp_lp_ventas"),
        // Enlaces nativos del módulo Users (relaciones securitygroups_users y acl_roles_users).
    };

    private readonly Dictionary<LoopaModule, string> _modules;
    private readonly Dictionary<LoopaRelationship, SuiteCrmRelationshipInfo> _relationships;

    public SuiteCrmCatalog(SuiteCrmOptions options)
    {
        _modules = new(DefaultModules);
        foreach (var (key, name) in options.Modules)
        {
            if (!Enum.TryParse<LoopaModule>(key, ignoreCase: false, out var module))
                throw new InvalidOperationException($"Loopa:SuiteCrm:Modules:{key} no es un módulo de Loopa conocido.");
            _modules[module] = ModuleName().IsMatch(name) ? name
                : throw new InvalidOperationException($"Loopa:SuiteCrm:Modules:{key} tiene un nombre de módulo inválido.");
        }

        _relationships = new(DefaultRelationships);
        foreach (var (key, name) in options.Relationships)
        {
            if (!Enum.TryParse<LoopaRelationship>(key, ignoreCase: false, out var relationship))
                throw new InvalidOperationException($"Loopa:SuiteCrm:Relationships:{key} no es una relación de Loopa conocida.");
            _relationships[relationship] = RelationshipName().IsMatch(name) ? _relationships[relationship] with { Name = name }
                : throw new InvalidOperationException($"Loopa:SuiteCrm:Relationships:{key} tiene un nombre de relación inválido.");
        }

        ProductTaxField = OptionalField(options.ProductTaxField, nameof(options.ProductTaxField));
        SaleItemProductField = OptionalField(options.SaleItemProductField, nameof(options.SaleItemProductField));
    }

    /// <summary>Campo de impuesto de AOS_Products, o null si la instancia aún no lo tiene (Loopa:SuiteCrm:ProductTaxField vacío).</summary>
    public string? ProductTaxField { get; }

    /// <summary>Campo de LP_VentaItems con el producto, o null si la instancia no lo tiene (Loopa:SuiteCrm:SaleItemProductField vacío).</summary>
    public string? SaleItemProductField { get; }

    private static string? OptionalField(string value, string option) =>
        string.IsNullOrWhiteSpace(value) ? null
            : FieldName().IsMatch(value) ? value
            : throw new InvalidOperationException($"Loopa:SuiteCrm:{option} tiene un nombre de campo inválido.");

    public string Module(LoopaModule module) => _modules[module];

    public SuiteCrmRelationshipInfo Relationship(LoopaRelationship relationship) => _relationships[relationship];

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ModuleName();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,127}$")]
    private static partial Regex RelationshipName();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,63}$")]
    private static partial Regex FieldName();
}
