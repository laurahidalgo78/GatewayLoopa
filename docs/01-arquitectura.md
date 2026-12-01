# 01 · Arquitectura

## Stack: ASP.NET Core sobre .NET 10 (LTS)

El documento técnico de Loopa propone Node.js para la API de integración. Se mantuvo .NET por decisión del equipo:

- **Soporte**: .NET 10 es LTS, con soporte hasta noviembre de 2028.
- **Seguridad incluida en el framework**: JWT Bearer, políticas de autorización, rate limiting y `System.Security.Cryptography` (AES-GCM, ECDSA, ECDH, X509), además de TLS con validación de cadena personalizada. Cuantas menos dependencias de terceros, menos superficie de ataque.
- **Resiliencia oficial**: `Microsoft.Extensions.Http.Resilience` (Polly v8) aporta timeouts, reintentos con jitter y circuit breaker por cliente HTTP.
- **Persistencia**: EF Core con SQL Server (producción) y SQLite (desarrollo y tests), sin cambiar el núcleo.

## Arquitectura hexagonal (puertos y adaptadores)

```
                      ┌────────────────────── ApiGatewayPay.Api (adaptador de entrada) ──────────────────────┐
 App Móvil / PWA ───▶ │ Kestrel ▶ CorrelationId ▶ ExceptionHandler ▶ SecurityHeaders ▶ SizeLimit ▶ CORS       │
 Portal Angular       │ ▶ AuthN (JWT ES256 del gateway) ▶ RateLimiter ▶ AuthZ (scopes por perfil) ▶ Validación│
 Micrositio público   │ ▶ Endpoints /api/v1/* y /api/public/v1/* (documento técnico §6) ── LoopaContext ──┐   │
                      └──────────────────────────────────────────────────────────────────────────────────┼───┘
 Openpay ──webhook──▶ /api/v1/webhooks/openpay (firma + timestamp + nonce + IP) ─────────────────────────┤
                                                                                                         ▼
                      ┌────────────────────── ApiGatewayPay.Core (núcleo, sin dependencias) ──────────────────┐
                      │ Dominio Loopa: comercio, productos, ventas (SaleCalculator), tesorería, facturación,  │
                      │                soporte                                                                │
                      │ Casos de uso: login, comercio, productos y micrositio, ventas (LoopaSaleRegistrar),   │
                      │               webhook y confirmación de pagos, tesorería, facturación, sync, casos    │
                      │ PUERTOS: ILoopa*Gateway (SuiteCRM) · ILoopaQrPaymentProvider · ILoopaInvoicingProvider │
                      │          ILoopaSessionStore · ILoopaSaleRequestStore · ILoopaInvoiceStore              │
                      │          IWebhookInbox · IJobQueue · IAlertNotifier · ISecretProvider · IFieldProtector│
                      └──────────────▲──────────────────▲──────────────────▲──────────────────▲────────────────┘
                                     │                  │                  │                  │
                      ┌──────────────┴───── ApiGatewayPay.Infrastructure (adaptadores de salida) ┴─────────────┐
                      │ SuiteCrm:    cliente JSON:API V8, OAuth2 (servicio + usuario), un adaptador por puerto │
                      │ Openpay:     proveedor de cobro QR (no disponible | simulador de desarrollo)           │
                      │ Invoicing:   proveedor DIAN (no disponible | simulador de desarrollo)                  │
                      │ Persistencia: EF Core (SQL Server / SQLite): sesiones, tokens, idempotencia,          │
                      │               numeración de facturas, bandeja de webhooks, outbox de trabajos          │
                      │ Secretos: Config(dev) | Env | File | Vault  →  caché  →  ámbito por entorno           │
                      │ HTTP saliente endurecido: allowlist + anti-SSRF por socket + TLS 1.2/1.3 + resiliencia │
                      │ Workers: JobWorker (cola), CertificateMonitor, Housekeeping                            │
                      └────────────────────────────────────────────────────────────────────────────────────────┘
                                     │ HTTPS (OAuth2)
                                     ▼
                              SuiteCRM API V8  ← fuente de verdad de los datos de negocio
```

**Regla de dependencias**: `Api → Infrastructure → Core`. El núcleo no conoce ASP.NET, EF Core, Polly ni SuiteCRM. Lo verifica el test `ArchitectureTests.Core_does_not_depend_on_adapters_or_frameworks`.

**Configuración**: el backend es siempre SuiteCRM y el gateway no arranca sin él. La pasarela (`Loopa:Payments:Adapter`), el proveedor DIAN (`Loopa:Invoicing:Adapter`), los secretos (`Secrets:Provider`), la base (`Persistence:Provider`) y los servicios externos (`ExternalServices:*`) se eligen por configuración. La composición vive en `InfrastructureServiceCollectionExtensions` y `CoreServiceCollectionExtensions`.

## Estructura de carpetas

```
ApiGatewayPay/
├── ApiGatewayPay.sln               global.json · Directory.Build.props · Directory.Packages.props · nuget.config
├── src/
│   ├── ApiGatewayPay.Core/         Dominio, puertos y casos de uso (sin infraestructura)
│   │   ├── Common/                 AppException, BackendUnavailableException, Masking, FeatureFlags
│   │   ├── Domain/Loopa/           Comercio, productos, ventas, tesorería, facturación, soporte
│   │   ├── Ports/                  Loopa, Webhooks, Persistence, Messaging, External, Security
│   │   └── UseCases/Loopa/         Un servicio por grupo de endpoints
│   ├── ApiGatewayPay.Infrastructure/
│   │   ├── SuiteCrm/               Cliente JSON:API, catálogo de módulos, tokens OAuth2 y un adaptador por puerto
│   │   ├── Openpay/                Proveedores de cobro QR (no disponible / simulado), webhooks y QR EMVCo
│   │   ├── Invoicing/              Proveedores de facturación DIAN (no disponible / simulado)
│   │   ├── Webhooks/               WebhookVerifier (HMAC/RSA/ECDSA + timestamp + nonce)
│   │   ├── Tls/                    CertificateStore (mTLS, CA privada, pinning), CertificateMonitor
│   │   ├── External/               Registry, AlertNotifier, Services/ (email-console, signed-webhook, sms-gateway)
│   │   ├── Http/                   Cliente endurecido, SsrfGuard, allowlist, auth saliente (OAuth2/API key)
│   │   ├── Persistence/            AppDbContext, almacenes (sesiones, idempotencia, facturas, webhooks), SchemaInitializer
│   │   ├── Messaging/              Outbox (cola durable), JobWorker, Housekeeping
│   │   ├── Secrets/                Proveedores de secretos + aislamiento por entorno/integración
│   │   ├── Crypto/                 AES-256-GCM por campo, HMAC
│   │   ├── Security/               RefreshTokenService (rotación y detección de reutilización)
│   │   ├── Platform/               EnvironmentGuard (fail-fast), health checks, correlación
│   │   └── Telemetry/              Métricas OpenTelemetry
│   └── ApiGatewayPay.Api/          Program.cs, Endpoints/, Security/ (JWT del gateway, scopes, paquete offline),
│                                   Middleware/, Contracts/ (DTOs + validación), appsettings*.json
├── tests/
│   ├── ApiGatewayPay.Tests.Unit/        dominio, casos de uso, cliente de SuiteCRM, SSRF, cripto, guard
│   └── ApiGatewayPay.Tests.Integration/ API completa en memoria contra un SuiteCRM simulado a nivel HTTP
├── contracts/                      openapi.v1.json (generado desde la API)
├── db/sqlserver/                   001-005 + Rollback (tablas técnicas del gateway y permisos mínimos)
├── deploy/                         otel-collector, prometheus, reglas de alerta
├── docs/                           arquitectura, STRIDE, seguridad, guías, cumplimiento, checklist, incidentes
├── Dockerfile · docker-compose.yml · .env.example · requests.http
└── .github/                        workflows/ci.yml · dependabot.yml
```

## Flujos principales

**Login (§3.2).** El usuario envía su usuario y contraseña de SuiteCRM. El gateway obtiene un token de SuiteCRM con *password grant* y consulta los SecurityGroups y ACLRoles nativos del usuario para resolver su comercio y su perfil. Luego emite su propio JWT (ES256) y un refresh token. El token de SuiteCRM nunca llega al cliente: queda cifrado (AES-GCM) en la sesión.

**Venta (§5.1 y §5.2).**

```
App ── POST /api/v1/ventas (Idempotency-Key) ──▶ reserva local de la clave (una venta por clave)
                                                 precios e IVA del catálogo (nunca del cliente)
                                                 ── LP_Ventas + LP_VentaItems ──▶ SuiteCRM
            manual: Ingreso en LP_Pagos (Pagado)  │  QR Bre-B: orden de cobro en Openpay (Pendiente)
            si un paso falla: la venta se anula (compensación) y la clave se libera para reintentar
Openpay ── webhook firmado ──▶ verificar → nonce → dedupe → bandeja + trabajo
JobWorker ── consulta autenticada del cargo a Openpay ──▶ si está pagado: Ingreso, venta Pagada, inventario
```

**Facturación (§5.3).** Número reservado localmente por venta y resolución, sin huecos ante reintentos. El adquiriente va en Contacts y la factura en `LP_FacturacionElectronica`. Se envía al proveedor y, si la DIAN la acepta, se guardan el CUFE, el XML y el PDF.

**Sincronización offline (§5.4).** Lote de ventas hechas sin conexión, idempotente por `uuid_offline_c`. Lo que no cuadra con el comercio actual se registra igual, con estado `Conflicto_Revision`.

## Decisiones clave

| Decisión | Por qué |
|---|---|
| SuiteCRM es la fuente de verdad; el gateway solo guarda estado técnico | Ventas, pagos, facturas, productos y casos viven en SuiteCRM. El gateway guarda solo lo que SuiteCRM no puede garantizar: sesiones, idempotencia, numeración de facturas y bandeja de webhooks. |
| El comercio sale siempre del token (`tid`) y cada consulta se filtra por comercio (`account_id_c`; `account_id` en Cases) y se verifica localmente | Un filtro mal interpretado por SuiteCRM nunca expone datos de otro comercio (fail-closed). |
| Token del usuario para operaciones de usuario; cuenta de servicio solo para flujos de sistema | SuiteCRM aplica sus propios permisos (SecurityGroups y ACLRoles) a cada acción del usuario. |
| Montos en unidades mínimas (`long ...Minor`) en la API | Sin errores de punto flotante; el JSON estricto rechaza `"100"` como número. Hacia SuiteCRM viajan en pesos. |
| Reserva local de la clave de idempotencia + compensación | SuiteCRM no tiene transacciones: consultar y luego crear no es atómico. Un paso fallido anula la venta en lugar de dejarla a medias. |
| Outbox transaccional en BD como cola | El evento recibido y su trabajo se confirman juntos. Escala con un relay a RabbitMQ o Service Bus sin tocar el núcleo. |
| Webhook = disparador; la verdad viene de una consulta autenticada a la pasarela | Un webhook falsificado (p. ej. con un secreto filtrado) no puede marcar una venta como pagada por sí solo. |
| Pasarela y proveedor DIAN detrás de puertos, con simuladores prohibidos en producción | Se desarrolla y prueba de punta a punta mientras no hay contrato, sin riesgo de que un simulador llegue a producción (`EnvironmentGuard`). |
| Sandbox y Producción como "entorno de plataforma" separado del hosting | Los prefijos de secretos (`sandbox/`, `production/`) y `EnvironmentGuard` hacen imposible mezclar credenciales. |
