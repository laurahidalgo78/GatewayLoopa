# 03 · Decisiones de seguridad y cobertura de OWASP API Security Top 10 (2023)

## Cobertura de OWASP API Top 10

| Riesgo | Cómo se cubre | Dónde | Test |
|---|---|---|---|
| **API1 BOLA** | El comercio sale siempre del token (`tid`). Cada consulta a SuiteCRM se filtra por comercio y además se verifica localmente: un registro ajeno se descarta aunque SuiteCRM lo devuelva (fail-closed). Un recurso de otro comercio responde 404 | `SuiteCrmQuery.Matches`, adaptadores `SuiteCrm*Gateway` | `List_discards_records_that_do_not_match_an_equality_filter`, `A_product_of_another_commerce_cannot_be_updated`, `The_state_of_a_sale_of_another_commerce_is_not_found`, `A_case_is_created_for_the_commerce_and_listed_without_foreign_cases` |
| **API2 Autenticación rota** | JWT de 5 min firmado con ES256 (único algoritmo aceptado); refresh rotativo con detección de reutilización; sesión con duración máxima; bloqueo y rate limit en login; el mismo error para usuario inexistente y contraseña errada | `Program.cs`, `Security/*`, `RefreshTokenService.cs` | `Refresh_rotates_the_token_and_detects_reuse`, `Forged_or_tampered_tokens_are_rejected`, `Wrong_password_and_unknown_user_get_the_same_answer`, `LockoutTests` |
| **API3 BOPLA** | DTOs explícitos de entrada y salida; campos desconocidos y duplicados rechazados; precios e IVA de las ventas salen del catálogo, nunca del cliente; costos y llave Bre-B ocultos o enmascarados | `Contracts/*` | `Payloads_are_validated_strictly` |
| **API4 Consumo de recursos** | Rate limiting por identidad, por IP en endpoints públicos y en login; límite de cuerpo independiente del servidor; límites de Kestrel, de profundidad JSON, de paginación (máx. 100) y de lote offline (25); conexiones en tiempo real limitadas por sesión e instancia | `Program.cs`, `RequestSizeLimitMiddleware.cs`, `LoopaEventHub.cs` | `Oversized_payload_is_rejected`, `RateLimitTests`, `A_session_cannot_open_unlimited_streams` |
| **API5 BFLA** | Política por scope en cada endpoint y *fallback* autenticado; los roles y permisos los decide SuiteCRM con el token del propio usuario (el gateway transmite su `403`) | `Endpoints/*`, `Policies`, `SuiteCrmClient` | `Suitecrm_decides_what_each_user_can_do_with_the_users_own_token`, `Cashiers_cannot_create_products` |
| **API6 Flujos de negocio sensibles** | Idempotencia en ventas, egresos y facturación; el webhook nunca paga por sí solo (se consulta la pasarela); numeración DIAN sin duplicados; tope Bre-B; ventas offline en conflicto quedan para revisión, no se descartan | `LoopaSaleRegistrar`, `LoopaPaymentServices`, `LoopaInvoiceService` | `The_webhook_alone_never_pays_a_sale`, `A_retry_with_the_same_key_replays_the_result` |
| **API7 SSRF** | Allowlist de hosts por integración; validación de la IP resuelta en el socket (bloquea RFC1918, loopback, link-local, metadatos cloud, IPv6 ULA y NAT64); red privada solo por CIDR explícito; sin redirecciones ni proxy | `SsrfGuard.cs`, `HostAllowlistHandler` | `SsrfGuardTests` |
| **API8 Mala configuración** | Cabeceras de seguridad, CORS cerrado por defecto, OpenAPI desactivado en producción, errores uniformes, arranque bloqueado ante configuración insegura o simuladores en producción | `SecurityHeadersMiddleware.cs`, `EnvironmentGuard.cs` | `Responses_carry_security_headers_and_uniform_errors`, `EnvironmentGuardTests` |
| **API9 Inventario** | Solo los endpoints del documento técnico; contrato OpenAPI versionado en el repo; entornos separados | `contracts/openapi.v1.json` | `Endpoints_outside_the_technical_document_do_not_exist` |
| **API10 Consumo inseguro de APIs** | Respuestas de SuiteCRM y de la pasarela tratadas como no confiables: validación de tipos, ids y claves de lista; webhooks con firma, timestamp y nonce de un solo uso; registros ajenos descartados | `JsonApi.cs`, `SuiteCrmValues.cs`, `WebhookVerifier.cs` | `Unsigned_or_forged_notifications_are_rejected`, `A_replayed_nonce_is_rejected` |

## Por qué se tomó cada decisión

**Autenticación**
- **Los usuarios son los de SuiteCRM.** El gateway no guarda contraseñas: las valida contra SuiteCRM (*password grant*) y emite su propio JWT. El token de SuiteCRM nunca llega al cliente; queda cifrado en la sesión del gateway.
- **Tokens cortos con refresh rotativo.** Si se reutiliza un refresh token, se revoca toda la sesión. Es el indicio de que alguien lo robó.
- **La sesión dura como máximo un turno de caja** (`Auth:Loopa:SessionHours`), aunque se siga refrescando.

**Autorización**
- **Deny by default.** Un endpoint nuevo sin política queda protegido, no abierto.
- **Los permisos los decide SuiteCRM.** El gateway no consulta roles: cada operación de usuario viaja a SuiteCRM con el token del propio usuario, y SuiteCRM aplica sus roles (ACLRoles) y grupos de seguridad. En el login, el comercio se lee con ese mismo token: si SuiteCRM no se lo muestra al usuario, no entra.
- **404 en lugar de 403 para recursos ajenos.** Así no se revela que el recurso existe.

**Validación**
- **JSON estricto:** sin campos desconocidos, sin duplicados (evita diferencias entre parsers), sin números como texto, profundidad máxima 16.
- **Texto restringido** en nombres, asuntos y descripciones (sin `<`, `>` ni caracteres de control): evita HTML inyectado en la interfaz de SuiteCRM y en los logs.

**Salida a terceros**
- **Un HttpClient por integración**, cada uno con su allowlist, su certificado y su política de reintentos: comprometer una integración no da acceso a otra.
- **Reintentos solo en operaciones idempotentes.** Un POST nunca se reintenta automáticamente en la capa HTTP.
- **Circuit breaker.** Protege a SuiteCRM y a la API durante caídas parciales.

**Datos**
- **Los datos de negocio no se copian al gateway**: viven en SuiteCRM.
- **Avisos en tiempo real mínimos** (`GET /api/v1/eventos`): solo identificadores y estado, y solo del comercio del token. El detalle se pide con el token del usuario, así SuiteCRM sigue decidiendo qué ve cada uno. La conexión se cierra al vencer el access token.
- **AES-256-GCM** (cifrado autenticado) para las credenciales de SuiteCRM de cada sesión, con un propósito como dato asociado.
- **Versión de clave en el texto cifrado** (`v1.`): la rotación no requiere migración inmediata.
- **Paquete offline firmado y cifrado para el dispositivo** (JWS ES256 dentro de JWE ECDH-ES + A256GCM). Solo el dispositivo que presentó su clave pública puede leerlo.
- **No se almacenan datos de tarjeta.** Si en el futuro se integran tarjetas, use la tokenización de la pasarela (alcance PCI mínimo); nunca guarde CVV.

**Operación**
- **Fail-fast**: es preferible que un despliegue mal configurado no arranque a que arranque inseguro. Sin SuiteCRM configurado, con un simulador en producción o con claves efímeras, el gateway no inicia.

## Tabla de secretos

| Nombre lógico (relativo al entorno) | Contenido | Usado por |
|---|---|---|
| `suitecrm/service-client-secret`, `suitecrm/user-client-secret` | Secretos de los clientes OAuth2 de SuiteCRM (client_credentials y password) | `SuiteCrmTokenClient` |
| `auth/loopa-signing-key` | PEM EC P-256 (`Auth:Loopa:SigningKeySecretName`) | Tokens de la App y el Portal |
| `loopa/offline-bundle-signing-key` | PEM EC P-256 (`Loopa:OfflineBundle:SigningKeySecretName`); su pública va embebida en las apps | Firma del paquete offline |
| `openpay/webhook-secret` | Secreto HMAC del webhook de la pasarela (`Loopa:Payments:Webhooks`) | `POST /api/v1/webhooks/openpay` |
| `invoicing/webhook-secret` | Secreto HMAC (o clave pública) de los avisos del proveedor de facturación (`Loopa:Invoicing:Webhooks`) | `POST /api/v1/webhooks/facturacion` |
| `crypto/field-key-v{n}` | 32 bytes en base64 | Cifrado de las credenciales de SuiteCRM en la sesión |
| `crypto/fingerprint-key` | 32 bytes en base64 | Huellas HMAC |
| `services/{nombre}/…` | Credenciales de cada servicio externo | Solo esa instancia |
| `redis/connection-string` | Cadena de conexión de Redis con TLS y contraseña, p. ej. `redis.interno:6380,ssl=true,password=…` | Estado técnico del gateway |

Con `Secrets:Provider=Environment`, `production/openpay/webhook-secret` se lee de `SECRET_PRODUCTION_OPENPAY_WEBHOOK_SECRET`. Con `File`, de `/run/secrets/production__openpay__webhook-secret`. Con `Vault` (KV v2), de `secret/data/production/openpay/webhook-secret`, campo `value`.
