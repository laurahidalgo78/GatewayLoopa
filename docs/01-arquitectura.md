# 01 · Arquitectura

## Stack: ASP.NET Core sobre .NET 10 (LTS)

El documento técnico de Loopa propone Node.js para la API de integración. Se mantuvo .NET por decisión del equipo:

- **Soporte**: .NET 10 es LTS, con soporte hasta noviembre de 2028.
- **Seguridad incluida en el framework**: JWT Bearer, políticas de autorización, rate limiting y `System.Security.Cryptography` (AES-GCM, ECDSA, ECDH, X509), además de TLS con validación de cadena personalizada. Cuantas menos dependencias de terceros, menos superficie de ataque.
- **Resiliencia oficial**: `Microsoft.Extensions.Http.Resilience` (Polly v8) aporta timeouts, reintentos con jitter y circuit breaker por cliente HTTP.
- **Estado técnico en Redis** (documento técnico §3.1) con StackExchange.Redis. En desarrollo y pruebas, un Redis en memoria con la misma semántica, sin cambiar el núcleo.

## Arquitectura hexagonal (puertos y adaptadores)

```
                      ┌────────────────────── ApiGatewayPay.Api (adaptador de entrada) ──────────────────────┐
 App Móvil / PWA ───▶ │ Kestrel ▶ CorrelationId ▶ ExceptionHandler ▶ SecurityHeaders ▶ SizeLimit ▶ CORS       │
 Portal Angular       │ ▶ AuthN (JWT ES256 del gateway) ▶ RateLimiter ▶ AuthZ (sesión + comercio)  ▶ Validación│
 Micrositio público   │ ▶ Endpoints /api/v1/* y /api/public/v1/* (documento técnico §6) ── LoopaContext ──┐   │
                      └──────────────────────────────────────────────────────────────────────────────────┼───┘
 Openpay ──webhook──▶ /api/v1/webhooks/openpay (firma + timestamp + nonce + IP) ─────────────────────────┤
 Proveedor FE ─aviso─▶ /api/v1/webhooks/facturacion (firma + timestamp + nonce + IP) ────────────────────┤
                                                                                                         ▼
                      ┌────────────────────── ApiGatewayPay.Core (núcleo, sin dependencias) ──────────────────┐
                      │ Dominio Loopa: comercio, productos, ventas (SaleCalculator), tesorería, facturación,  │
                      │                soporte                                                                │
                      │ Casos de uso: login, comercio, productos y micrositio, ventas (LoopaSaleRegistrar),   │
                      │               webhook y confirmación de pagos, tesorería, facturación, sync, casos    │
                      │ PUERTOS: ILoopa*Gateway (SuiteCRM) · ILoopaQrPaymentProvider · ILoopaInvoicingProvider │
                      │          ILoopaSessionStore · ILoopaSaleRequestStore · ILoopaInvoiceStore              │
                      │          IWebhookInbox · IJobQueue · ILoopaEventPublisher · IAlertNotifier · ISecretProvider │
                      └──────────────▲──────────────────▲──────────────────▲──────────────────▲────────────────┘
                                     │                  │                  │                  │
                      ┌──────────────┴───── ApiGatewayPay.Infrastructure (adaptadores de salida) ┴─────────────┐
                      │ SuiteCrm:    cliente JSON:API V8, OAuth2 (servicio + usuario), un adaptador por puerto │
                      │ Openpay:     proveedor de cobro QR (no disponible | simulador de desarrollo)           │
                      │ Invoicing:   proveedor DIAN (no disponible | simulador de desarrollo)                  │
                      │ Redis:       sesiones, refresh tokens, idempotencia, numeración de facturas,          │
                      │              bandeja de webhooks y cola de trabajos (en desarrollo: en memoria)        │
                      │ Secretos: Config(dev) | Env | File | Vault  →  caché  →  ámbito por entorno           │
                      │ HTTP saliente endurecido: allowlist + anti-SSRF por socket + TLS 1.2/1.3 + resiliencia │
                      │ Workers: JobWorker (cola en Redis), CertificateMonitor                                 │
                      └────────────────────────────────────────────────────────────────────────────────────────┘
                                     │ HTTPS (OAuth2)
                                     ▼
                              SuiteCRM API V8  ← fuente de verdad de los datos de negocio
```

**Regla de dependencias**: `Api → Infrastructure → Core`. El núcleo no conoce ASP.NET, Redis, Polly ni SuiteCRM. Lo verifica el test `ArchitectureTests.Core_does_not_depend_on_adapters_or_frameworks`.

**Configuración**: el backend es siempre SuiteCRM y el gateway no arranca sin él. La pasarela (`Loopa:Payments:Adapter`), el proveedor DIAN (`Loopa:Invoicing:Adapter`), los secretos (`Secrets:Provider`), Redis (`Redis:Provider`: `Redis`, o `InMemory` solo en desarrollo) y los servicios externos (`ExternalServices:*`) se eligen por configuración. La composición vive en `InfrastructureServiceCollectionExtensions` y `CoreServiceCollectionExtensions`.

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
│   │   ├── Redis/                  Redis real y en memoria, almacenes (sesiones, idempotencia, facturas, webhooks)
│   │   ├── Messaging/              Cola de trabajos en Redis y JobWorker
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
├── deploy/                         otel-collector, prometheus, reglas de alerta
├── docs/                           arquitectura, STRIDE, seguridad, guías, cumplimiento, checklist, incidentes
├── Dockerfile · docker-compose.yml · .env.example · requests.http
└── .github/                        workflows/ci.yml · dependabot.yml
```

## Flujos principales

**Login.** El usuario envía su usuario y contraseña de SuiteCRM y el `comercio_id` con el que va a operar. El gateway obtiene un token de SuiteCRM con *password grant* y lee el comercio (`Accounts`) **con el token del propio usuario**: si SuiteCRM se lo muestra, emite su propio JWT (ES256) y un refresh token; si no, responde `403`. El gateway no consulta roles: **SuiteCRM gestiona los roles y permisos** y decide en cada operación, porque todas viajan con el token del usuario. Ese token nunca llega al cliente: queda cifrado (AES-GCM) en la sesión.

**Venta (§5.1 y §5.2).**

```
App ── POST /api/v1/ventas (Idempotency-Key) ──▶ reserva local de la clave (una venta por clave)
                                                 precios e IVA del catálogo (nunca del cliente)
                                                 ── LP_Ventas + LP_VentaItems ──▶ SuiteCRM
            manual: Ingreso en LP_Pagos (Pagado)  │  QR Bre-B: orden de cobro en Openpay (Pendiente)
            si un paso falla: la venta se anula (compensación) y la clave se libera para reintentar
Openpay ── webhook firmado ──▶ verificar → nonce → dedupe → bandeja + trabajo
JobWorker ── consulta autenticada del cargo a Openpay ──▶ si está pagado: Ingreso, venta Pagada, inventario
            ── Redis Pub/Sub ──▶ instancia con la conexión de la app ──▶ GET /api/v1/eventos: "venta.pagada"
```

**Facturación (§5.3).** Número reservado localmente por venta y resolución, sin huecos ante reintentos. El adquiriente va en Contacts y la factura en `LP_FacturacionElectronica`. Se envía al proveedor y, si la DIAN la acepta, se guardan el CUFE, el XML y el PDF. Si la DIAN tarda, la factura queda en `Procesando` y el proveedor avisa el resultado a `POST /api/v1/webhooks/facturacion`: el gateway lo confirma consultando al proveedor, actualiza la factura y avisa `factura.actualizada` en tiempo real.

**Sincronización offline (§5.4).** Lote de ventas hechas sin conexión, idempotente por `uuid_offline_c`. Lo que no cuadra con el comercio actual se registra igual, con estado `Conflicto_Revision`.

## Decisiones clave

| Decisión | Por qué |
|---|---|
| SuiteCRM es la fuente de verdad; el gateway solo guarda estado técnico | Ventas, pagos, facturas, productos y casos viven en SuiteCRM. El gateway guarda solo lo que SuiteCRM no puede garantizar: sesiones, idempotencia, numeración de facturas y bandeja de webhooks. |
| El comercio sale siempre del token (`tid`) y cada consulta se filtra por comercio (`account_id_c`; `account_id` en Cases; en ventas, la relación `accounts_lp_lp_ventas_1`) y se verifica localmente | Un filtro mal interpretado por SuiteCRM nunca expone datos de otro comercio (fail-closed). |
| Token del usuario para operaciones de usuario; cuenta de servicio solo para flujos de sistema | Los roles y permisos los gestiona SuiteCRM (ACLRoles y SecurityGroups) y se aplican a cada acción del usuario; el gateway no los replica. |
| Montos en unidades mínimas (`long ...Minor`) en la API | Sin errores de punto flotante; el JSON estricto rechaza `"100"` como número. Hacia SuiteCRM viajan en pesos. |
| Reserva local de la clave de idempotencia + compensación | SuiteCRM no tiene transacciones: consultar y luego crear no es atómico. Un paso fallido anula la venta en lugar de dejarla a medias. |
| Estado técnico en Redis, no en una base relacional | Lo pide el documento técnico (§3.1 y Fase 2). Todo vence solo, salvo la numeración DIAN: por eso Redis va con persistencia AOF y sin desalojo de claves. |
| Cola en Redis escrita en la misma transacción (MULTI/EXEC) que el evento | El evento recibido y su trabajo se guardan juntos. Con arrendamiento (lease) varias instancias consumen sin procesar dos veces un trabajo; los fallidos quedan en dead-letter para revisión. |
| Tiempo real con Server-Sent Events y Redis Pub/Sub; el polling de estado queda de respaldo | Solo hace falta avisar del gateway a la app. SSE es HTTP normal (pasa por proxies, usa el mismo JWT) y Pub/Sub entrega el aviso en la instancia que tiene la conexión. Lo que la app no recibe por estar desconectada lo recupera con `GET /api/v1/ventas/{id}/estado` (§6). |
| Webhook = disparador; la verdad viene de una consulta autenticada a la pasarela | Un webhook falsificado (p. ej. con un secreto filtrado) no puede marcar una venta como pagada por sí solo. |
| Pasarela y proveedor DIAN detrás de puertos, con simuladores prohibidos en producción | Se desarrolla y prueba de punta a punta mientras no hay contrato, sin riesgo de que un simulador llegue a producción (`EnvironmentGuard`). |
| Sandbox y Producción como "entorno de plataforma" separado del hosting | Los prefijos de secretos (`sandbox/`, `production/`) y `EnvironmentGuard` hacen imposible mezclar credenciales. |
