# Guía · Cómo conectar SuiteCRM (backend de Loopa)

La API Gateway consume **SuiteCRM API V8** (JSON:API + OAuth2) como núcleo de datos de Loopa. Esta guía cubre la conexión base: configuración, secretos, red y una prueba de humo. El contrato de referencia es la colección Postman `loopav1.json` (no se versiona en este repositorio).

## Qué hay implementado

| Pieza | Archivo | Qué hace |
|---|---|---|
| Configuración | `Infrastructure/SuiteCrm/SuiteCrmOptions.cs` | Sección `Loopa`, validada al arrancar |
| Catálogo de nombres | `Infrastructure/SuiteCrm/SuiteCrmCatalog.cs` | Entidades de Loopa → módulos `LP_LP_*` y relaciones reales |
| Cliente JSON:API | `Infrastructure/SuiteCrm/SuiteCrmClient.cs` | Obtener, listar, crear, actualizar, eliminar, vincular y listar relacionados |
| Valores | `Infrastructure/SuiteCrm/SuiteCrmValues.cs` | Booleanos 1/0, montos `decimal`, fechas UTC `yyyy-MM-dd HH:mm:ss` |
| Filtros y paginación | `Infrastructure/SuiteCrm/SuiteCrmQuery.cs` | `filter[...]`, `page[number]`, `page[size]` |
| Token de servicio | `Infrastructure/SuiteCrm/Auth/` | `client_credentials` con caché, renovación anticipada y una sola solicitud concurrente |
| Salud | `Infrastructure/SuiteCrm/SuiteCrmHealthCheck.cs` | `suitecrm` en `GET /ready` (degradado si falla) |
| Identidad | `Infrastructure/SuiteCrm/SuiteCrmIdentityGateway.cs` | Grant password y comercio leído con el token del usuario |
| Login | `Core/UseCases/Loopa/LoopaLoginService.cs` | Comercio visible para el usuario y sesión (los permisos y el estado del comercio los decide SuiteCRM) |
| Tokens del gateway | `Api/Security/LoopaTokenService.cs` | JWT ES256 propio + refresh token con rotación |
| Token por sesión | `Infrastructure/SuiteCrm/Auth/UserSessionTokenSource.cs` | Token de SuiteCRM del usuario, renovado con su refresh token |
| Comercio | `Infrastructure/SuiteCrm/SuiteCrmCommerceGateway.cs`, `SuiteCrmCatalogGateway.cs` | Parametrización (lista blanca de campos) y catálogo filtrado por comercio |
| Paquete offline | `Api/Security/OfflineBundleSealer.cs` | JWS ES256 dentro de un JWE ECDH-ES + A256GCM para el dispositivo |
| Productos | `Infrastructure/SuiteCrm/SuiteCrmProductGateway.cs`, `SuiteCrmProducts.cs` | Catálogo filtrado y asignado al comercio del token |
| Micrositio | `Infrastructure/SuiteCrm/SuiteCrmPublicProfileGateway.cs` | Perfil público con lista blanca de campos, URLs https y caché |
| Ventas | `Core/UseCases/Loopa/LoopaSaleService.cs`, `Core/UseCases/Loopa/LoopaSaleRegistrar.cs`, `Infrastructure/SuiteCrm/SuiteCrmSalesGateway.cs` | Venta, ítems, ingreso, idempotencia y compensación |
| Cobro QR | `Infrastructure/Openpay/QrPaymentProviders.cs` | Interfaz de Openpay; simulador EMVCo para desarrollo; formato del webhook |
| Confirmación de pago | `Core/UseCases/Loopa/LoopaPaymentServices.cs` | Webhook → bandeja → cola → consulta a la pasarela → venta pagada → aviso en tiempo real |
| Tesorería | `Infrastructure/SuiteCrm/SuiteCrmTreasuryGateway.cs` | Movimientos de LP_Pagos del comercio |
| Facturación | `Core/UseCases/Loopa/LoopaInvoiceService.cs`, `Infrastructure/SuiteCrm/SuiteCrmInvoiceGateway.cs` | Adquiriente, numeración y emisión DIAN |
| Proveedor DIAN | `Infrastructure/Invoicing/InvoicingProviders.cs` | Interfaz del proveedor tecnológico; simulador para desarrollo |
| Avisos de facturación | `Core/UseCases/Loopa/LoopaInvoiceWebhookServices.cs` | Aviso del proveedor → bandeja → cola → consulta al proveedor → factura aceptada o rechazada |
| Tiempo real | `Infrastructure/Events/LoopaEventHub.cs`, `Api/Endpoints/LoopaEventEndpoints.cs` | `GET /api/v1/eventos` (Server-Sent Events) repartido entre instancias con Redis Pub/Sub |
| Sincronización offline | `Core/UseCases/Loopa/LoopaOfflineSyncService.cs` | Ventas sin conexión por lote, conflictos y conciliación |
| Soporte | `Core/UseCases/Loopa/LoopaCaseService.cs`, `Infrastructure/SuiteCrm/SuiteCrmCaseGateway.cs` | Casos (Cases) del comercio |

Reglas del cliente:

- **Solo se reintentan las lecturas (GET).** Crear, actualizar o vincular nunca se reintenta automáticamente.
- **Ante un 401 se renueva el token y se repite la petición una sola vez.** Es seguro porque SuiteCRM no la procesó.
- **Toda respuesta se valida:** tipo JSON:API esperado, `id` seguro, mismo registro pedido y valores legibles. Lo que no cumple el contrato se trata como backend no disponible (`503 backend_unavailable`).
- **Errores de SuiteCRM:** se traducen a códigos estables (`forbidden`, `not_found`, `backend_rejected`). El detalle del backend solo va al log.
- **Filtros de igualdad:** se verifican también localmente. Si SuiteCRM ignorara un filtro, los registros sobrantes se descartan y se registra una advertencia; un filtro mal interpretado nunca expone datos de otro comercio.

## 1. Clientes OAuth2 en SuiteCRM

El contrato usa dos clientes OAuth2 distintos:

| Uso | Grant | Configuración |
|---|---|---|
| API Gateway (flujos de sistema: webhooks, micrositio público, reintentos) | `client_credentials` | `Loopa:SuiteCrm:ServiceClient` |
| Usuarios de comercio (login) | `password` | `Loopa:SuiteCrm:UserClient` |

Si un `client_secret` llegó a compartirse en texto plano (por ejemplo, dentro de una colección Postman), rótalo en SuiteCRM antes de usarlo.

## 2. Secretos (nunca en appsettings)

| Nombre lógico | Contenido |
|---|---|
| `suitecrm/service-client-secret` | Secreto del cliente `client_credentials` |
| `suitecrm/user-client-secret` | Secreto del cliente `password` |

En desarrollo (`Secrets:Provider=Config`) usa user-secrets, que no se versionan:

```powershell
dotnet user-secrets --project src/ApiGatewayPay.Api set "DevSecrets:sandbox/suitecrm/service-client-secret" "<secreto>"
dotnet user-secrets --project src/ApiGatewayPay.Api set "DevSecrets:sandbox/suitecrm/user-client-secret" "<secreto>"
```

Con `Secrets:Provider=Environment`: `SECRET_SANDBOX_SUITECRM_SERVICE_CLIENT_SECRET`, `SECRET_SANDBOX_SUITECRM_USER_CLIENT_SECRET`.

## 3. Configuración

El gateway no arranca sin estos valores: los valida al iniciar y lista lo que falta.

```powershell
$env:Loopa__SuiteCrm__BaseUrl = "https://crm.tu-dominio.com"
$env:Loopa__SuiteCrm__ServiceClient__ClientId = "<client_id client_credentials>"
$env:Loopa__SuiteCrm__UserClient__ClientId = "<client_id password grant>"
```

Opcional:

- `Loopa__SuiteCrm__FilterStyle`: `OperatorKey` (por defecto, `filter[campo][eq]=valor`, la sintaxis de la documentación de SuiteCRM V8) u `OperatorValue` (`filter[campo][operator]=eq&filter[campo][value]=valor`, la del ejemplo "Filtrar Accounts" de `loopav1.json`). El SuiteCRM de Loopa solo acepta `OperatorKey`: con la otra responde `400 "Filter operator operator is invalid"` (confirmado en la prueba de humo).
- `Loopa__SuiteCrm__Modules__<Entidad>` y `Loopa__SuiteCrm__Relationships__<Relación>`: sobrescriben los nombres por defecto, por ejemplo `Loopa__SuiteCrm__Modules__Ventas=LP_Ventas`. Las claves válidas son las de los enums `LoopaModule` y `LoopaRelationship`. Una clave o nombre inválido impide el arranque.

## 4. Red

El cliente saliente bloquea por diseño HTTP sin TLS y las redes privadas (anti-SSRF). Si SuiteCRM vive en la red interna:

- **Desarrollo / sandbox:** `appsettings.Development.json` ya permite HTTP para esta integración. Abre solo la IP del servidor:
  ```powershell
  $env:Loopa__SuiteCrm__BaseUrl = "http://<ip-interna>:<puerto>"
  $env:Loopa__SuiteCrm__Http__AllowedPrivateNetworks__0 = "<ip-interna>/32"
  ```
- **Producción:** HTTPS obligatorio. Por esta conexión viajan contraseñas de usuarios y tokens. Usa un nombre DNS interno con certificado, y abre la IP interna con `AllowedPrivateNetworks` (CIDR acotado). `EnvironmentGuard` rechaza HTTP, hosts con marcas de sandbox y `AllowPrivateNetworks=true`.

`AllowedPrivateNetworks` solo acepta rangos privados (RFC 1918 / ULA). Loopback, link-local y metadatos cloud no se pueden abrir.

## 5. Prueba de humo (antes de las fases de negocio)

1. `GET /ready` debe mostrar `suitecrm: Healthy`. Si dice `suitecrm_credentials_rejected`, revisa `ClientId` y el secreto. Si dice `suitecrm_unreachable`, revisa la red o la URL.
2. **Sintaxis de filtros:** confirmada, `OperatorKey` (`filter[account_id_c][eq]=…`). Si el log muestra *"SuiteCRM rechazó la petición: 400 … Filter operator … is invalid"* o *"SuiteCRM devolvió N registros … que no cumplen el filtro"*, revisa `FilterStyle`.
3. **Tipo de los registros:** SuiteCRM responde el nombre del objeto, que en los módulos nativos es singular (`Account`, `Contact`, `Case`) aunque se pida el módulo en plural; el gateway acepta ambas formas (confirmado en la prueba de humo).
4. **Formato de respuesta:** confirmado, los atributos llegan como texto (`"1"`, `"17500.000000"`) y las fechas en ISO 8601 con zona (`2026-12-03T17:11:00+00:00`). El cliente acepta también números y fechas `yyyy-MM-dd HH:mm:ss`.
5. **Listado de relaciones:** prueba `GET /Api/V8/module/Accounts/{id}/relationships/accounts_lp_lp_parametrizacion_1`. No está en el contrato y lo necesitan las siguientes fases.
6. **Inicio de sesión:** haz `POST /api/v1/auth/login` con un usuario de prueba y el `comercio_id` de su comercio, y revisa `comercio_id` en la respuesta. Prueba también con un comercio ajeno: debe responder `403 commerce_not_allowed`.

### Campos que el gateway necesita en SuiteCRM

SuiteCRM rechaza (`400 Property … is invalid`) cualquier alta o edición con un campo que el módulo no tiene, y el gateway lo informa como `422 backend_rejected` (el motivo exacto queda en el log: *"SuiteCRM rechazó la petición: …"*). Estos son los campos que usa el gateway y que **no aparecen en los ejemplos de `loopav1.json`**, así que hay que confirmarlos en la instancia (por ejemplo con `GET /Api/V8/meta/fields/{módulo}`):

| Módulo | Campos a confirmar | Estado en la prueba de humo |
|---|---|---|
| `AOS_Products` | `account_id_c` · impuesto (`tax`) | `account_id_c` ✅ · impuesto ❌ (decisión: por ahora sin impuesto) |
| `LP_LP_Ventas` | `uuid_offline_c`, `qr_expiracion_c`, `comprobante_manual_url_c`, `qr_offline_bloqueado_c`, `fecha_creacion_dispositivo_c` · relación `accounts_lp_lp_ventas_1` | Sin `account_id_c`, y no se agregará (decisión definitiva del equipo, 2026-12-09): el comercio es el de la relación |
| `LP_LP_VentaItems` | Solo los del contrato · producto opcional en `Loopa:SuiteCrm:SaleItemProductField` | Sin `venta_id_c` (*Property venta_id_c in LP_LP_VentaItems module is invalid*): el ítem se vincula a la venta por `lp_lp_ventas_lp_lp_ventaitems`. `product_id_c` tampoco está en el contrato: la opción queda vacía |
| `LP_LP_Pagos` | Solo los del contrato · `account_id_c` solo para `GET`/`POST /api/v1/pagos` | Sin `account_id_c` (*Filter field account_id_c in LP_LP_Pagos module is not found*) ni `venta_id_c` (no está en el contrato): los ingresos de las ventas no los envían y se vinculan a la venta por `lp_lp_ventas_lp_lp_pagos` |
| `LP_LP_FacturacionElectronica` | `account_id_c`, `venta_id_c`, `contact_id_c` | Sin probar |
| `Contacts` | `account_id_c`, `tipo_identificacion_c`, `numero_identificacion_c`, `digito_verificacion_c`, `regimen_tributario_c` | Sin probar |
| `LP_LP_PerfilEmpresa` | `account_id_c` | Sin probar |
| `Cases` | `account_id` (nativo) | ✅ |

**`account_id_c` es el que más importa:** el gateway filtra cada consulta por el comercio del token con ese campo (aislamiento entre comercios, fail-closed). **Excepción, ventas:** el equipo decidió que `LP_LP_Ventas` y `LP_LP_Pagos` no lo tengan, así que el comercio de una venta es el de la relación `accounts_lp_lp_ventas_1` (ver §9, *Aislamiento sin `account_id_c`*). La API V8 no permite filtrar por relaciones: listar ventas obliga a leer todas las del comercio, y cada lectura o edición cuesta una llamada más para verificar el vínculo.

## 6. Inicio de sesión de usuarios

El gateway emite su propio JWT y es el único punto de entrada para la App Móvil y el Portal Angular (documento técnico §6). **Los roles y permisos los gestiona SuiteCRM**: el gateway no consulta roles ni grupos.

```
App/Angular ──POST /api/v1/auth/login {username, password, comercio_id}──▶ Gateway
  Gateway ── grant password (UserClient) ──────────────────────────────▶ SuiteCRM  → access token (sub = id del usuario)
  Gateway ── token del USUARIO: GET Accounts/{comercio_id} ─────────────▶ SuiteCRM  → ¿se lo muestra? (sus roles y grupos deciden)
App/Angular ◀── {access_token (JWT: sub, tid=comercio_id, sgid, scope, sid), refresh_token, comercio_id}
```

- **`comercio_id` es obligatorio:** es el id del comercio en `Accounts`.
- **Acceso al comercio:** el gateway lo pide a SuiteCRM con el token del propio usuario. Si SuiteCRM se lo muestra, el usuario entra. Si no existe, o SuiteCRM responde que no tiene permiso, el login responde `403 commerce_not_allowed`.
- **Permisos en cada operación:** toda sesión recibe todos los scopes del gateway. Cada petición de negocio viaja a SuiteCRM con el token del usuario, así que **SuiteCRM decide** qué puede hacer: si lo niega, el gateway responde `403 forbidden`.
- **Grupo de seguridad (`sgid`):** si el comercio tiene `security_group_id_c`, va en el JWT, como pide el documento técnico. No se usa para decidir permisos.
- **Los tokens de SuiteCRM nunca llegan al cliente.** Quedan cifrados (AES-GCM) en la sesión, en Redis, y se renuevan solos con su refresh token.
- **Respuestas de error:**
  - `400 invalid_grant`: credenciales inválidas o bloqueo temporal (sin distinguir cuál).
  - `400 validation_failed`: falta `comercio_id` u otro campo.
  - `403 commerce_not_allowed`: el comercio no existe o SuiteCRM no le permite verlo al usuario.
- **Sesión:** `POST /api/v1/auth/refresh` rota el refresh token; si se reutiliza uno ya usado, se revoca toda la sesión. `POST /api/v1/auth/logout` revoca la sesión y descarta los tokens de SuiteCRM.

### Requisitos en SuiteCRM

- **Cliente `password`:** lo usan los usuarios de los comercios para iniciar sesión.
- **Cliente `client_credentials` (cuenta de servicio):** solo para flujos sin usuario (confirmación de pagos, micrositio público).
- **Aislamiento entre comercios (responsabilidad de SuiteCRM):** los roles y grupos de seguridad deben hacer que cada usuario **solo vea su comercio** en `Accounts` y sus registros. Si un usuario puede ver todos los `Accounts`, podrá iniciar sesión en cualquier comercio.

### Configuración

```powershell
$env:Loopa__SuiteCrm__UserClient__ClientId = "<client_id password grant>"
$env:Auth__Loopa__Issuer = "https://api.tu-dominio.com/loopa"    # producción: https
$env:Auth__Loopa__SigningKeySecretName = "auth/loopa-signing-key" # producción: obligatorio (PEM EC P-256)
```

- **Desarrollo:** sin `SigningKeySecretName` se usa una clave efímera, y los tokens dejan de valer al reiniciar.
- **Producción:** `EnvironmentGuard` exige clave persistente e `Issuer` https.
- **Sesiones:** se guardan en Redis y vencen solas. En desarrollo (Redis en memoria) se pierden al reiniciar el gateway: vuelve a hacer login.

## 7. Contexto del comercio (`/api/v1/comercio/*`)

Todo parte del comercio del token (`tid`): el cliente nunca envía el id del comercio. Las lecturas usan el token de SuiteCRM del usuario.

### `GET /api/v1/comercio/parametrizacion` (scope `comercio:read`)

- **Qué devuelve:**
  - Feature flags: catálogo activo, inventario, propinas, descuentos e IA.
  - Modo de ventas (`cobro_rapido | catalogo_pos | hibrido`).
  - Credenciales públicas de Openpay (merchant id, llave pública, ambiente) y la llave Bre-B **enmascarada**.
  - Datos de la resolución DIAN.
  - Límites offline, en centavos de COP.
  - Plan.
- **Qué nunca devuelve:** `openpay_private_key_c`, `fe_credenciales_api_c` ni `qr_offline_plantilla_emvco_c`. El modelo de dominio no tiene dónde guardarlos.
- **Cómo la encuentra:** con la relación 1:1 `accounts_lp_lp_parametrizacion_1` desde el comercio del token.
- **Valores de lista:** se normalizan (`Cobro Rápido` o `Cobro_Rapido` → `cobro_rapido`), así funcionan con las claves de SuiteCRM o con sus etiquetas.

### `GET /api/v1/comercio/offline-bundle` (scope `sync:offline`)

Paquete para el modo contingencia (§5.4): parametrización, plantilla EMVCo y catálogo activo. Va **firmado por el gateway y cifrado para un solo dispositivo**.

1. **Clave del dispositivo:** la app genera un par de claves EC P-256 en almacenamiento seguro y sin exportar la privada (Android Keystore, iOS Keychain/Secure Enclave, WebCrypto con `extractable: false`). Envía la pública en la cabecera `X-Device-Key`: SubjectPublicKeyInfo en base64url.
2. **Respuesta:** `{ "bundle": "<JWE>", "expiraEn": "...", "kid": "..." }`.
   - `bundle` es un **JWE compacto** (`alg: ECDH-ES`, `enc: A256GCM`, `cty: JWT`), que contiene un **JWS** (`alg: ES256`, `typ: loopa-offline-bundle+jwt`).
   - El claim `contenido` lleva `parametrizacion`, `qrOffline` (`plantillaEmvco`, `medios`, `limiteMontoMinor`) y `catalogo` (`completo`, `productos` con `precioMinor` y `porcentajeIva`).
3. **Verificación en la app** (por ejemplo, con `jose`: `compactDecrypt` y luego `compactVerify`):
   - Descifra con su clave privada.
   - Verifica la firma con la **clave pública del gateway embebida en la app** y `aud = loopa-offline-bundle`.
   - Guarda el JWE tal como llegó y lo vuelve a abrir al usarlo.
   - Con conexión, descarga de nuevo antes de `exp` (24 h por defecto, `Loopa:OfflineBundle:ValidityHours`).

**Clave de firma:**
- Secreto `loopa/offline-bundle-signing-key` (PEM EC P-256), configurado en `Loopa:OfflineBundle:SigningKeySecretName`. Es obligatorio en producción.
- Su clave pública se distribuye con las apps; `openssl ec -in clave.pem -pubout` la extrae.
- Rotación: publica primero la nueva pública en las apps y después cambia el secreto. El `kid` identifica cuál se usó.
- En desarrollo, sin secreto, la clave es efímera y cambia en cada reinicio. Para probar la verificación desde un frontend, configura una fija con user-secrets.

**Catálogo:**
- Se filtra por `account_id_c` del comercio y `activo_c = 1` (§4.2.6). Todo producto sin esos campos, o de otro comercio, se descarta (fail-closed).
- Por eso los productos de SuiteCRM deben tener `account_id_c`.
- Máximo `Loopa:OfflineBundle:MaxProducts` (2000). Si hay más, `catalogo.completo = false`.
- Si `visual_productos_activa_c = 0` (datáfono de monto directo), el paquete no incluye productos.

**Prueba de humo adicional:**
- El filtro por `account_id_c` en `AOS_Products` funciona (confirmado en la prueba de humo). Si el log advierte registros descartados, revisa `FilterStyle`.
- **Impuesto del producto:** `AOS_Products` no tiene campo nativo de impuesto (`vat` solo existe en `AOS_Products_Quotes`).
  - Se lee del campo configurado en `Loopa:SuiteCrm:ProductTaxField` (un campo extendido de `aos_products_cstm`) y viaja en el paquete como `porcentajeIva`.
  - Si el atributo no viene, viaja 0 (exento); un valor fuera de 0-100 se rechaza.
  - Confirma el campo en el diccionario de `aos_products_cstm`, y que todo producto gravado lo tenga diligenciado, para no vender sin IVA por un dato faltante.
  - **Decisión del equipo (2026-12-03): por ahora los productos no llevan impuesto.** El documento técnico (§4.2, punto 6) define en `AOS_Products` el campo `tax (IVA/INC)`, pero no se creará por el momento. Por eso `Loopa:SuiteCrm:ProductTaxField` está vacío por defecto: los productos se leen con impuesto 0, `porcentajeIva` es opcional al crear o editar y solo se acepta 0 (otro valor → `422 product_tax_unavailable`, para no perder un impuesto en silencio). Las ventas y las facturas salen sin impuesto.
  - **Para activarlo más adelante:** crear el campo en `AOS_Products` (decimal, 0-100, por defecto 0; desde Studio quedará con sufijo `_c`, p. ej. `tax_c`) y poner su nombre en `ProductTaxField`. No hay que cambiar código.
  - **IVA o INC:** el documento dice "IVA/INC". Restaurantes y cafés suelen cobrar impuesto al consumo (INC, 8 %), que ante la DIAN es un impuesto distinto del IVA. Hoy el gateway trata el porcentaje como IVA en ventas y facturas; confirmar con el contador antes del proveedor DIAN real.
  - **Vínculo con el comercio:** `account_id_c (Relate → Accounts)`, como define el documento y como usa el gateway. La relación `accounts_aos_products_loopa_1` que también existe en la instancia es adicional.

## 8. Catálogo y micrositio público

### `GET / POST / PUT /api/v1/productos`

| Método | Scope | Qué hace |
|---|---|---|
| `GET /api/v1/productos?pagina=1&limite=50&activo=true` | `productos:read` | Productos del comercio del token, paginados |
| `POST /api/v1/productos` | `productos:write` | Crea un producto |
| `PUT /api/v1/productos/{id}` | `productos:write` | Reemplaza un producto; para retirarlo, `activo: false` (no hay borrado) |

- **Aislamiento:**
  - Siempre con el token del usuario y filtrando por `account_id_c` del comercio del token.
  - Al crear, `account_id_c` lo asigna el gateway. El cuerpo no acepta campos de comercio: cualquier campo desconocido da 400.
  - Un `PUT` sobre un producto de otro comercio responde 404, igual que uno inexistente, y nunca llega a SuiteCRM.
- **Cuerpo:** `nombre`, `sku`, `tipo` (`bien | servicio`), `precioMinor`, `costoMinor`, `porcentajeIva` (0-100, hasta 2 decimales), `stock`, `controlaStock`, `activo`.
  - Montos en centavos de COP.
  - Con `controlaStock: true`, `stock` es obligatorio.
  - Los textos no admiten `<` `>` ni caracteres de control, porque se muestran en el micrositio.
- **Costo (`costoMinor`):** solo se devuelve a quien tiene `productos:write`, porque revela el margen.
- **Imágenes:** la "subida de imágenes" del documento necesita el almacenamiento S3/CDN, que no tiene contrato todavía. Queda pendiente.

### `GET /api/public/v1/perfil/{slug}` (sin autenticación)

Datos del micrositio `loopa.co/t/{slug}`. La respuesta se arma con:
- **LP_PerfilEmpresa:** enlace, QR, pago QR web, si se muestran productos.
- **Accounts:** nombre y WhatsApp comercial.
- **Bloque de perfil de LP_Parametrizacion:** descripción, servicios, ubicación, logo, banner y galería.
- **Productos activos**, si `mostrar_productos_c = 1`.

**Seguridad:**
- **Cuenta de servicio:** es anónimo, así que no hay token de usuario. Todo el filtrado lo hace el gateway: slug exacto, solo `publicado_c = 1` y lista blanca de campos.
- **Datos que nunca salen:** identificadores internos, grupo de seguridad, credenciales, plantilla EMVCo, llave Bre-B, stock y costo.
- **URLs:** solo pasan las https absolutas. Un `javascript:`, `data:` o `http:` guardado en SuiteCRM se descarta. La galería admite el JSON con entidades HTML (`&quot;`) que guarda SuiteCRM.
- **Respuestas iguales:** un slug inválido, inexistente o no publicado responde 404, sin distinguir entre ellos.
- **Límite de peticiones:** `RateLimiting:PublicPerMinute` (120 por IP y minuto).
- **Caché:** los perfiles publicados se guardan en memoria `Loopa:PublicProfile:CacheSeconds` (60 s); los slugs inexistentes no se guardan.
- **Horarios:** el documento los menciona (§3.1), pero no define el campo. Quedan pendientes.
- **CORS:** el dominio del micrositio debe estar en `Cors:AllowedOrigins`.

## 9. Ventas (`/api/v1/ventas`)

### Registrar una venta (scope `ventas:write`, cabecera `Idempotency-Key` obligatoria)

```json
{ "tipoPago": "efectivo", "items": [{ "productoId": "…", "cantidad": 2 }], "propinaMinor": 350000, "efectivoRecibidoMinor": 5000000 }
{ "tipoPago": "qr_breb", "montoMinor": 2000000 }
```

- **`tipoPago`:** `qr_breb | nequi | daviplata | efectivo | transferencia`. Tarjeta y Mixto aún no se registran por el gateway.
- **Venta con catálogo o cobro rápido:** se envían `items` (con catálogo) **o** `montoMinor` (datáfono de monto directo, sin IVA), uno de los dos.
- **Precios:** el precio, el IVA y el nombre salen del catálogo del comercio, nunca del cliente.
- **Totales:** como en el contrato, Total = Subtotal - Descuento + Impuestos + Propina. Los precios no incluyen IVA, el descuento reduce la base gravable de cada línea en proporción y se redondea al centavo.
- **Otros campos:**
  - `efectivoRecibidoMinor`: solo en efectivo; la respuesta trae `cambioMinor`.
  - `comprobanteUrl`: https, solo en Nequi, Daviplata o transferencia.
- **Reglas del documento técnico:**
  - Propinas y descuentos solo si la parametrización los habilita.
  - QR Bre-B solo con Openpay habilitado y hasta el tope de 1.000 UVB por operación (`Loopa:Sales:BrebMaxAmountMinor`).
  - Con control de inventario, no se vende más stock del disponible.

**Qué se registra en SuiteCRM** (con el token del usuario):

| Venta | LP_Ventas | LP_VentaItems | LP_Pagos | Inventario |
|---|---|---|---|---|
| Manual (Nequi, Daviplata, efectivo, transferencia) | `Pagado` | Un ítem por línea, vinculado | Ingreso `Confirmado`, vinculado | Se descuenta |
| QR Bre-B | `Pendiente` + `openpay_charge_id_c`, `qr_breb_payload_c`, `qr_expiracion_c` | Un ítem por línea, vinculado | Lo crea el webhook de pago (siguiente fase) | Al pagarse |

**Idempotencia y fallos:**
- **Clave:** la `Idempotency-Key` (se recomienda un UUID del dispositivo) se guarda en `uuid_offline_c`. Una reserva en Redis (`agp:sale-request:<comercio>:<clave>`, por `Redis:RetentionDays`) garantiza una sola venta por clave.
- **Reintentos:** la misma clave con el mismo contenido repite la respuesta (`Idempotent-Replayed: true`). Con otro contenido responde `422 idempotency_key_reused`, y mientras la primera petición sigue en curso, `409 sale_in_progress`.
- **Compensación:** SuiteCRM no tiene transacciones. Si un paso falla, la venta se **anula** (no se borra), se cancela la orden de cobro si existía y la clave se libera: `503 sale_not_registered`, y el cliente reintenta con la misma clave.
- **Revisión:** si la compensación también falla, la clave queda en revisión (`409 sale_needs_review`) y se emite la alerta `loopa_sale_needs_review`.
- **Desconexión:** una vez empiezan las escrituras, una desconexión del cliente no las interrumpe.
- **Inventario:** es un contador de apoyo. Si falla su descuento, la venta pagada sigue siendo válida y queda una advertencia en el log. Dos ventas simultáneas del mismo producto pueden pisarse el descuento, porque SuiteCRM no tiene incremento atómico.

### Estado de pago (scope `ventas:read`)

`GET /api/v1/ventas/{id}/estado` → `pendiente | pagado | fallido | expirado | anulado`, con el QR mientras está pendiente.
- Un QR vencido sin pago se informa como `expirado`.
- Una venta de otro comercio responde 404.

### Consultar, editar y eliminar (carpeta 04 de `loopa_postman_collection.json`)

| Método y ruta | Scope | Qué hace |
|---|---|---|
| `GET /api/v1/ventas?estado=&tipoPago=&codigo=&pagina=&limite=` | `ventas:read` | Ventas del comercio, las más recientes primero (`fecha_venta_c`). `codigo` busca texto en el `name`; `limite` de 1 a 100 (50 por defecto) |
| `GET /api/v1/ventas/{id}` | `ventas:read` | Detalle con totales, origen, si está facturada, el QR mientras está pendiente y sus ítems |
| `PATCH /api/v1/ventas/{id}` | `ventas:write` | `{"codigo": "…", "estado": "pendiente\|pagado\|fallido\|expirado\|anulado"}` (uno o ambos) |
| `DELETE /api/v1/ventas/{id}` | `ventas:write` | Cualquier venta del comercio: SuiteCRM la marca como eliminada (`204`) |

- **PATCH, reglas (decisión del 2026-12-09):**
  - Solo se editan el código (`name`) y el estado de pago. Montos, medio de pago y facturada no: un campo desconocido responde `400`.
  - Una venta QR Bre-B no pasa a `pagado` a mano (`422 qr_payment_not_confirmed`): la confirma la pasarela (webhook + consulta).
  - Cambiar el estado no crea ni reversa el Ingreso en `LP_Pagos`, ni cancela la orden de cobro.
- **DELETE:** se permite en cualquier estado, también en ventas pagadas o facturadas (decisión del 2026-12-09). Los ítems, el Ingreso y la factura quedan en SuiteCRM.
- **Venta eliminada o inexistente:** responde `404 sale_not_found`. SuiteCRM contesta a un registro eliminado con un **400** (*"… with id … is not found"*), no con un 404; el gateway lo trata como "no existe" solo si el motivo nombra el id pedido. Cualquier otro 400 sigue siendo `422 backend_rejected`.
- **Estados desconocidos:** si SuiteCRM tiene un `estado_pago_c` que el gateway no conoce (por ejemplo, de ventas creadas por otro flujo), el listado y el detalle lo muestran como `"estado": null`.

### Aislamiento sin `account_id_c`

`LP_LP_Ventas` no tiene `account_id_c`; el comercio de una venta es el de la relación `accounts_lp_lp_ventas_1`:
- **Crear:** la venta se crea sin `account_id_c` y luego se vincula al comercio. Si el vínculo falla, la venta se anula (compensación).
- **Leer, editar, eliminar, estado y facturar:** antes se lee `GET LP_LP_Ventas/{id}/relationships/accounts_lp_lp_ventas_1`. Si la venta no tiene exactamente un comercio, y es el del token, responde 404 (fail-closed).
- **Listar:** `GET Accounts/{comercio}/relationships/accounts_lp_lp_ventas_1` y, si la relación solo trae ids, una lectura por venta (4 en paralelo). El filtro, el orden y la paginación los hace el gateway. **Sirve para pruebas; en producción, con miles de ventas, hace falta un listado de ventas por comercio del lado de SuiteCRM** (por ejemplo, un endpoint *custom*), porque `LP_LP_Ventas` no tendrá `account_id_c`.
- **Idempotencia:** la búsqueda por `uuid_offline_c` acepta la venta del comercio o una aún sin vincular (la creación no respondió o el proceso murió antes del vínculo).
- **Webhook de Openpay:** la venta se busca por `openpay_charge_id_c` y su comercio se toma del vínculo, con la cuenta de servicio.
- **Ingreso:** se crea sin `account_id_c` ni `venta_id_c` y se vincula a la venta (`lp_lp_ventas_lp_lp_pagos`). Para no duplicarlo al confirmar un pago QR se busca un Ingreso con esa `referencia_externa_c` (la transacción de la pasarela, única por cobro).
- **Ítems:** solo con los campos del contrato y vinculados a la venta. El producto vendido se guarda solo si la instancia tiene el campo y se configura `Loopa:SuiteCrm:SaleItemProductField` (por ejemplo `product_id_c`). Sin él, el detalle muestra `productoId: null` y una venta QR que se paga después **no descuenta inventario** (las ventas manuales sí, porque descuentan al registrarse).

### Cobro QR Bre-B (Openpay)

- **Adaptador (`Loopa:Payments:Adapter`):**
  - `None` (por defecto): los cobros QR responden `422 qr_payments_unavailable`; las ventas manuales siguen funcionando.
  - `Mock` (solo desarrollo; prohibido en producción): simulador que genera un QR EMVCo dinámico válido (monto bloqueado, referencia, CRC16). Su GUI `CO.LOOPA.SIMULADO` impide que una app bancaria lo tome como real.
- **Adaptador real de Openpay:** se conecta cuando haya contrato. Debe crear el cargo con la referencia de la venta y la llave Bre-B del comercio, y cancelar el cargo en la compensación.

### Pendientes y supuestos a confirmar

- **Claves de lista:** las no confirmadas por el contrato son `Nequi`, `Daviplata`, `Efectivo`, `Transferencia_Bancaria`, `Fallido`, `Expirado` y `Anulado`.
- **Código de venta:** es `VTA-<fecha>-<8 hex>`, derivado de la clave. Un consecutivo `VTA-2026-000145` requiere un generador en SuiteCRM (logic hook).
- **Reglas fiscales:** confirmar con facturación electrónica el cálculo del IVA con descuento y el redondeo.

## 10. Webhook de la pasarela y tesorería

### `POST /api/v1/webhooks/openpay` (sin usuario)

```
Openpay ── webhook firmado ──▶ verificar firma, timestamp y nonce (+ IP) ─▶ deduplicar (evento + transaction.id) ─▶ bandeja ─▶ cola
cola ─▶ venta por openpay_charge_id_c ─▶ CONSULTA a la pasarela (¿pagado? ¿monto?) ─▶ ingreso Openpay_BreB ─▶ venta Pagado ─▶ inventario
```

- **El webhook solo dispara el proceso:** el estado se toma de una consulta autenticada a la pasarela. Un webhook falsificado no puede marcar una venta como pagada, aunque se filtre el secreto.
- **Respuesta:** `202` (aceptado) o `200 duplicate` (reenvío del mismo evento con otro nonce). Una firma inválida o un nonce repetido responden `401 webhook_rejected`.
- **Deduplicación:** por **evento + `transaction.id`**, porque `charge.created` y `charge.succeeded` comparten la transacción.
- **`charge.succeeded`:**
  - Venta `Pendiente` (o con QR vencido): se crea el ingreso con la comisión de la pasarela y `referencia_externa_c` = transacción, la venta pasa a `Pagado` y se descuenta el inventario.
  - Es idempotente: un reintento no duplica el ingreso.
  - Se escribe con la cuenta de servicio, en nombre del comercio de la venta.
- **Alertas sin aplicar el pago:**

  | Alerta | Cuándo |
  |---|---|
  | `loopa_payment_without_sale` | Pago sin venta asociada |
  | `loopa_payment_on_voided_sale` | Pago sobre una venta anulada o fallida (hay que devolverlo) |
  | `loopa_payment_amount_mismatch` | El monto pagado no coincide con el total de la venta |

- **Eventos registrados sin acción:** `charge.created`, `charge.refunded` y `payout.succeeded` quedan en la bandeja de webhooks (Redis), hasta definir cómo se tratan devoluciones y liquidaciones.
- **Verificación (`Loopa:Payments:Webhooks`):** HMAC-SHA256 sobre `{timestamp}.{nonce}.{cuerpo}` en `X-Loopa-Signature`/`-Timestamp`/`-Nonce`, secreto `openpay/webhook-secret` y, opcionalmente, `AllowedCidrs`. Con el contrato de Openpay se ajusta su esquema real en el adaptador; el resto del flujo no cambia.
- **Simulador (`Mock`):** toda orden que creó la instancia se considera pagada cuando llega su webhook firmado (sin comisión).
- **Tiempo real (§5.1, paso 7):** al quedar pagada, la venta se avisa con `venta.pagada` por `GET /api/v1/eventos` (sección 14). `GET /api/v1/ventas/{id}/estado` queda como polling de respaldo.

### `GET / POST /api/v1/pagos` (tesorería)

| Método | Scope | Qué hace |
|---|---|---|
| `GET /api/v1/pagos?tipo=&desde=&hasta=&pagina=&limite=` | `pagos:read` (administrador, contador) | Movimientos del comercio: `ingreso`, `egreso`, `transferencia_pasarela` |
| `POST /api/v1/pagos` + `Idempotency-Key` | `pagos:write` (administrador) | Registra un **egreso** o una **transferencia de pasarela** |

- **Ingresos:** nunca se registran a mano; nacen de las ventas. Así nadie puede inflar la caja.
- **Egresos:** sin comisión, quedan `Confirmado`.
- **Transferencias de pasarela:** con comisión opcional, quedan `Dispersado`, con neto = monto - comisión.
- **Idempotencia:** el `name` del movimiento (`EGR-`/`TRF-` + huella de la clave) permite que un reintento devuelva el mismo movimiento (`Idempotent-Replayed: true`). Dos peticiones simultáneas con la misma clave pueden, en un margen mínimo, crear dos.
- **Fechas:** no se admiten fechas futuras. `desde` se filtra en SuiteCRM y `hasta` en el gateway, porque la sintaxis de filtros admite un operador por campo.
- **Aislamiento:** siempre filtrado por `account_id_c` del comercio. Un movimiento ajeno que devuelva SuiteCRM se descarta.
- **Sin `account_id_c` en `LP_LP_Pagos`:** la instancia no lo tiene, así que `GET` y `POST /api/v1/pagos` fallan contra ella (`422 backend_rejected`), y los ingresos de las ventas, que ya no lo llevan, no aparecen en este listado. Pendiente: decidir cómo se asocia la tesorería al comercio (por ejemplo, con una relación `accounts_lp_lp_pagos`).
- **Claves no confirmadas en el contrato:** `Egreso`, `Transferencia_Pasarela`, `Rechazado`.

## 11. Facturación electrónica (`POST /api/v1/ventas/{id}/facturar-electronica`)

Scope `facturacion:emitir`; quién puede emitir lo decide SuiteCRM con el token del usuario. Cuerpo con los datos fiscales del adquiriente (§5.3):

```json
{ "tipoIdentificacion": "NIT", "numeroIdentificacion": "800197268", "digitoVerificacion": "4",
  "nombre": "Comercializadora Ejemplo SAS", "correo": "facturas@ejemplo.co", "regimen": "responsable_iva", "telefono": "573001234567" }
```

- **Datos del adquiriente:**
  - `tipoIdentificacion`: `NIT | CC | CE | PEP | PPT`.
  - `regimen`: `no_responsable_iva | responsable_iva | regimen_simple | gran_contribuyente`.
  - Identificación, correo y régimen son obligatorios (§4.2.5).
  - Con NIT, el **dígito de verificación** se valida con el algoritmo de la DIAN.
- **Precondiciones:**
  - La venta debe ser del comercio y estar **pagada**.
  - `fe_habilitada_c = 1`.
  - Resolución completa (prefijo, número, rango y vigencia), **vigente** según la fecha de Colombia.
  - Proveedor configurado.
- **Flujo (§5.3):**
  1. Adquiriente en `Contacts` del comercio: se busca por tipo y número de identificación y `account_id_c`; si existe se actualizan sus datos fiscales y si no, se crea.
  2. `LP_FacturacionElectronica` en `Procesando`: `name` = `FE-<consecutivo>`, prefijo, consecutivo y totales de la venta, vinculada a la venta y al adquiriente.
  3. Envío al proveedor tecnológico.
  4. Si la DIAN acepta: `Aceptada_DIAN` con CUFE, XML, PDF, id de transacción y respuesta del proveedor. La venta queda `facturada_electronicamente_c = 1` y responde `201`.
  5. Si rechaza: `Rechazada_DIAN` con sus mensajes y `422 invoice_rejected`. Si el proveedor no responde: `Pendiente_Envio` y `503 invoicing_unavailable`.
- **Numeración:** en Redis, un contador por comercio y prefijo (`agp:invoice-seq:*`) y una reserva por venta (`agp:invoice:*`), sin vencimiento.
  - **Una factura por venta y un número por factura**, aun con peticiones simultáneas.
  - Los números son consecutivos dentro del rango, por comercio y prefijo.
  - Un **reintento** tras un rechazo o una caída reutiliza el mismo número y el mismo registro, sin huecos. El proveedor debe ser idempotente por número.
  - Una venta ya facturada devuelve su factura (`200`, `Idempotent-Replayed: true`).
  - Una emisión en curso responde `409 invoice_in_progress`; se puede retomar pasados 2 minutos.
  - **Supuesto:** el gateway es el único emisor de esa resolución. Si se emitieron facturas por otro medio, hay que fijar el último número en `agp:invoice-seq:<comercio>:<prefijo>` antes de activar el gateway.
- **Proveedor (`Loopa:Invoicing:Adapter`):**
  - `None` (por defecto): `422 invoicing_unavailable`.
  - `Mock` (solo desarrollo, prohibido en producción): acepta con un CUFE SHA-384 determinista por número y URL ficticias `.example`. Un adquiriente cuyo nombre contenga `RECHAZO` simula un rechazo, y uno con `PENDIENTE` deja la factura en `Procesando` (`202`) hasta que llegue su aviso.
  - El adaptador real llegará con el contrato del proveedor (usa `fe_credenciales_api_c` con la cuenta de servicio).

### Avisos del proveedor: `POST /api/v1/webhooks/facturacion` (sin usuario)

Si la DIAN tarda, `POST .../facturar-electronica` responde `202` con la factura en `Procesando`, y el proveedor avisa el resultado después (§3.1: el gestor de webhooks "recibe notificaciones de Openpay y del proveedor de Facturación Electrónica").

```
Proveedor ── aviso firmado ──▶ verificar firma, timestamp y nonce (+ IP) ─▶ deduplicar (evento + transacción) ─▶ bandeja ─▶ cola
cola ─▶ factura por proveedor_tx_id_c ─▶ CONSULTA al proveedor ─▶ Aceptada_DIAN o Rechazada_DIAN ─▶ aviso factura.actualizada
```

- **El aviso solo dispara el proceso:** el resultado se toma de una consulta autenticada al proveedor, como con Openpay. Un aviso falsificado no puede cambiar una factura.
- **Respuesta:** `202` (aceptado), `200 duplicate` (mismo evento otra vez) o `401 webhook_rejected` (firma inválida o nonce repetido).
- **Aceptada:** se guardan CUFE, XML y PDF; la venta queda `facturada_electronicamente_c = 1` y se avisa `factura.actualizada` con estado `aceptada`. Un aviso repetido no la procesa dos veces. Para el detalle, la app repite el `POST .../facturar-electronica`, que devuelve la factura emitida (`200`, `Idempotent-Replayed: true`).
- **Rechazada:** `Rechazada_DIAN` con los mensajes, aviso con estado `rechazada` y `mensajes`. El número queda reservado: el siguiente `POST` lo reutiliza con los datos corregidos.
- **Sin factura** con esa transacción (o con dos): alerta `loopa_invoice_without_record` y no se cambia nada.
- **Verificación (`Loopa:Invoicing:Webhooks`):** el mismo esquema que Openpay, con su propio secreto `invoicing/webhook-secret` y, opcionalmente, `AllowedCidrs`. El cuerpo provisional es `{"type":"invoice.accepted","transaction":{"id":"<proveedor_tx_id_c>"}}`; se ajusta al formato real con el contrato del proveedor.
- **Supuesto:** el proveedor identifica la factura con el id de transacción que devolvió al recibirla (`proveedor_tx_id_c`). Si el envío falló sin respuesta (`Pendiente_Envio`) no hay id; el siguiente `POST` reintenta con el mismo número.
- **Cuenta de servicio:** necesita leer y editar `LP_FacturacionElectronica` y marcar la venta como facturada.

**Pendientes y supuestos a confirmar:**
- **Envío al comprador:** el envío de la factura por correo y WhatsApp (§5.3, paso 4) no está implementado. Normalmente lo hace el proveedor tecnológico; con WhatsApp se requiere su contrato.
- **Campos de `Contacts`:** no aparecen en el contrato `digito_verificacion_c`, `regimen_tributario_c` ni `account_id_c`; se usan los mismos nombres que en Accounts. El nombre o la razón social se guarda en `last_name`.
- **Totales de la factura:** se toman de la venta como en el ejemplo del contrato, donde el total incluye la propina. Confirmar con el proveedor y el contador si la propina debe ir fuera del total facturado.
- **Claves de lista no confirmadas:** `Pendiente_Envio`, `Procesando`, `Rechazada_DIAN`, `Nota_Credito_Aplicada`, `Regimen_Simple_RST`, `Gran_Contribuyente`. Las notas crédito no se emiten por el gateway.

## 12. Sincronización offline (`POST /api/v1/sync/offline-batch`)

Permiso `sync:offline` (cajero y administrador). Al recuperar la conexión, la app envía las ventas que hizo sin conexión (§5.4 paso 7). Montos en centavos y precios del paquete offline que usó el dispositivo:

```json
{ "ventas": [
  { "uuidOffline": "3f1c2b4a-5d6e-4f70-8a9b-0c1d2e3f4a5b", "fechaCreacionDispositivo": "2026-12-01T09:30:00-05:00",
    "tipoPago": "nequi", "qrBloqueado": true, "comprobanteUrl": "https://…",
    "items": [ { "productoId": "…", "descripcion": "Café Huila 300g", "cantidad": 2, "precioUnitarioMinor": 1750000, "porcentajeIva": 19 } ],
    "descuentoMinor": 0, "propinaMinor": 0, "montoCobradoMinor": 4165000 } ] }
```

- **Lote:** hasta `Loopa:Sync:MaxBatchSize` ventas (25 por defecto); se registran una por una en la misma petición.
- **Cada venta:**
  - `uuidOffline` (UUIDv4) es la clave de idempotencia: se guarda en `uuid_offline_c` y usa la misma reserva y compensación que las ventas en línea.
  - Lleva `items` (con precio e IVA del paquete offline) o `montoMinor` (cobro rápido).
  - `tipoPago`: `efectivo | nequi | daviplata | transferencia`. El QR de Openpay requiere conexión y no se acepta.
  - Comprobante solo como URL https; la subida de fotos sigue pendiente.
- **Registro en SuiteCRM:**
  - `LP_Ventas` en `Pagado`, `origen_registro_c = Offline_Contingencia`, `fecha_venta_c` y `fecha_creacion_dispositivo_c` con la hora del dispositivo (UTC) y `qr_offline_bloqueado_c`.
  - Sus ítems y su Ingreso en `LP_Pagos` por el **monto cobrado**. La conciliación queda `Confirmado` en efectivo y `Pendiente` en QR local (nadie verificó el pago con la entidad).
  - Inventario descontado si `control_inventario_c`; puede quedar negativo si se vendió de más sin conexión.
- **Conflictos:** la venta se registra igual, con `estado_sincronizacion_c = Conflicto_Revision`, y los motivos van en la respuesta y en `observaciones_c` del Ingreso:

  | Motivo | Cuándo |
  |---|---|
  | `price_changed` | El precio o el IVA del dispositivo no es el del catálogo actual |
  | `product_unavailable` | El producto no existe, no es del comercio o está inactivo (la línea no se vincula) |
  | `amount_mismatch` | El monto cobrado no es el total calculado |
  | `offline_limit_exceeded` | El cobro supera `limite_monto_offline_c` |
  | `offline_disabled` / `qr_method_disabled` | El modo offline o el medio QR no están habilitados |
  | `discounts_disabled` / `tips_disabled` | Descuento o propina no habilitados |
  | `device_date_future` / `device_date_too_old` | Fecha del dispositivo más de 5 min en el futuro o de más de 30 días |

- **Respuesta `200`:** un resultado por venta, en el mismo orden (`indice`), y los totales por estado:

  | Estado | Significado | Qué hace la app |
  |---|---|---|
  | `sincronizada` | Registrada sin problemas | La quita de la cola |
  | `conflicto` | Registrada en `Conflicto_Revision` | La quita de la cola |
  | `duplicada` | Ya estaba registrada (devuelve su id) | La quita de la cola |
  | `rechazada` | Datos inválidos (`invalid_sale` y `campo:…`), montos imposibles, `uuid_reused` o `sale_needs_review` | No la reenvía igual |
  | `reintentar` | Falla del backend o la venta se está registrando en otra petición | La reenvía en el siguiente lote |

  Una venta mal formada se rechaza sola, sin impedir las demás. Un lote vacío o de más de 25 ventas responde `400`.

**Supuestos a confirmar:**
- **Claves de lista:** `Offline_Contingencia` y `Conflicto_Revision` siguen la convención de `Online` y `Sincronizado`, que sí están en el contrato.
- **Medios QR:** se reconocen por el prefijo de su clave en `qr_offline_medios_habilitados_c`: `nequi…`, `daviplata…`, y cualquier otro cuenta como banco para `transferencia`.
- **Egresos sin conexión:** no se sincronizan en esta versión.

## 13. Casos de soporte (`GET` / `POST /api/v1/casos`)

Módulo nativo `Cases`: tickets de soporte y reclamos del comercio, atendidos por el equipo de Loopa (§4.2 punto 10). Se usa el token del usuario: SuiteCRM decide quién puede ver y crear casos.

- **`POST`:** cuerpo `{ "asunto", "descripcion", "prioridad" }`.
  - `prioridad` es `alta | media | baja` (por defecto `media`) y se guarda como `P1 | P2 | P3`.
  - El caso se crea en `New` con `account_id` del comercio y responde `201` con el número de caso (`case_number`).
  - El texto no admite `<`, `>` ni caracteres de control; la descripción sí admite saltos de línea. Así no se inyecta HTML en la interfaz de SuiteCRM donde se atienden los casos.
- **`GET`:** `?pagina=&limite=` (1 a 100, por defecto 20), los más recientes primero (`sort=-date_entered`).
  - Cada usuario ve todos los casos de su comercio, no solo los que creó.
  - Devuelve número, asunto, descripción, estado (`nuevo | asignado | pendiente_informacion | cerrado | rechazado | duplicado`), `abierto`, prioridad, `resolucion` (respuesta del equipo de Loopa) y fechas.
  - Los registros de otro comercio se descartan aunque SuiteCRM los devuelva.
- **Fuera de alcance:** el documento solo nombra `GET/POST /casos`, así que no hay detalle por caso ni hilo de comentarios (`AOP_Case_Updates`).

**Prueba de humo (2026-12-04, usuario admin):** ✅ crear y listar funcionan contra el SuiteCRM de Loopa.
- **Vínculo con el comercio:** el campo nativo `account_id` de `Cases` crea y filtra bien (confirmado). Los módulos de Loopa usan `account_id_c`.
- **Claves de estado:** `New` y `P1/P2/P3` confirmadas (el caso nace `nuevo` y la prioridad `alta` se guarda como `P1`). Los demás estados se leen en las dos variantes de SuiteCRM: la clásica (`Assigned`, `Closed`…) y la de AOP (`Open_Assigned`, `Closed_Closed`…).
- **Orden:** la API V8 acepta `sort=-date_entered` (confirmado).
- **Permisos:** confirmado con el administrador; falta probar con un usuario de rol cajero.

## 14. Tiempo real (`GET /api/v1/eventos`)

Canal de notificaciones hacia las apps (§3.1: "notifica al frontend en tiempo real"; §5.1, paso 7: pantalla verde de "Pago Exitoso"; Fase 2: "canal de notificaciones en tiempo real hacia clientes"). Usa **Server-Sent Events**: la app abre una conexión y el gateway le escribe cada aviso de su comercio. Solo va del gateway a la app, que es lo que se necesita; WebSocket o notificaciones push (Firebase) no aportan aquí y requieren más infraestructura.

- **Conexión:** `GET /api/v1/eventos` con `Authorization: Bearer <access_token>` (scope `ventas:read`). En el navegador, `EventSource` no envía cabeceras: use un cliente SSE basado en `fetch` (p. ej. `@microsoft/fetch-event-source` en Angular). En la app móvil, una petición HTTP que lea la respuesta por líneas.
- **Formato de cada aviso:**

  ```
  id: 0193a7c2e4f17c3a9b0e5d1f2a3b4c5d
  event: venta.pagada
  data: {"id":"…","tipo":"venta.pagada","fecha":"2026-12-02T15:04:05Z","ventaId":"…","codigo":"VTA-20261202-1A2B3C4D","estado":"pagado","totalMinor":3000000}
  ```

  | Evento | Cuándo | Datos |
  |---|---|---|
  | `venta.pagada` | Openpay confirmó un cobro QR (después de consultar la pasarela) | `ventaId`, `codigo`, `estado` = `pagado`, `totalMinor` |
  | `factura.actualizada` | El proveedor avisó el resultado de la DIAN | `ventaId`, `facturaId`, `numero`, `estado` = `aceptada` \| `rechazada`, `mensajes` (si se rechazó) |

- **Solo lo mínimo:** los avisos llevan identificadores y estado. El detalle se consulta con los endpoints de siempre, con el token del usuario, así SuiteCRM sigue decidiendo qué ve cada uno.
- **Aislamiento:** cada conexión recibe solo los avisos del comercio de su token (`tid`).
- **Duración:** la conexión se cierra al vencer el access token (5 min) o a los `Loopa:Events:MaxStreamSeconds`. La app reconecta con un token vigente; un token revocado deja de recibir avisos. Las líneas `: keepalive` (cada `KeepAliveSeconds`, 20 s) solo mantienen viva la conexión.
- **Si la app no estaba conectada:** el aviso se pierde (Redis Pub/Sub no guarda mensajes). Por eso `GET /api/v1/ventas/{id}/estado` sigue siendo el polling de respaldo (§6): la app lo consulta al reconectar o si no recibe el aviso a tiempo.
- **Límites:** 3 conexiones por sesión (`429 too_many_connections`) y `MaxConnections` por instancia.
- **Varias instancias:** los avisos se publican en Redis Pub/Sub (`agp:events`) y cada instancia los entrega a sus conexiones, aunque el webhook se haya procesado en otra.
- **Proxies e ingress:** no deben acumular la respuesta (el gateway envía `X-Accel-Buffering: no`) y su timeout de lectura debe superar `KeepAliveSeconds`.

### Probar los avisos en desarrollo

Con los simuladores (`Mock`), los avisos los envía quien prueba, firmados con el secreto de sandbox de `appsettings.Development.json` (`DevSecrets`). En PowerShell:

```powershell
function Send-LoopaWebhook($url, $secreto, $tipo, $transaccion) {
  $body = '{"type":"' + $tipo + '","transaction":{"id":"' + $transaccion + '"}}'
  $ts = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
  $nonce = [guid]::NewGuid().ToString('N')
  $hmac = [System.Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($secreto))
  $firma = -join ($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes("$ts.$nonce.$body")) | ForEach-Object { $_.ToString('x2') })
  Invoke-RestMethod -Method Post -Uri $url -ContentType 'application/json' -Body $body `
    -Headers @{ 'X-Loopa-Timestamp' = "$ts"; 'X-Loopa-Nonce' = $nonce; 'X-Loopa-Signature' = "v1=$firma" }
}

# Pago QR: openpay_charge_id_c de la venta (LP_Ventas) y el secreto sandbox/openpay/webhook-secret
Send-LoopaWebhook 'http://localhost:8080/api/v1/webhooks/openpay' '<secreto>' 'charge.succeeded' '<openpay_charge_id_c>'
# Factura en Procesando (adquiriente con PENDIENTE): proveedor_tx_id_c de LP_FacturacionElectronica y sandbox/invoicing/webhook-secret
Send-LoopaWebhook 'http://localhost:8080/api/v1/webhooks/facturacion' '<secreto>' 'invoice.accepted' '<proveedor_tx_id_c>'
```

Para ver los avisos, abra antes `GET /api/v1/eventos` en otra ventana, por ejemplo con `curl.exe -N -H "Authorization: Bearer <access_token>" http://localhost:8080/api/v1/eventos`. Postman también muestra la respuesta a medida que llega.
