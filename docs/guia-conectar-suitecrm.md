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
| Identidad | `Infrastructure/SuiteCrm/SuiteCrmIdentityGateway.cs` | Grant password + grupos de seguridad, roles ACL y comercio del usuario |
| Login | `Core/UseCases/Loopa/LoopaLoginService.cs` | Perfil por rol ACL, comercio activo y sesión |
| Tokens del gateway | `Api/Security/LoopaTokenService.cs` | JWT ES256 propio + refresh token con rotación |
| Token por sesión | `Infrastructure/SuiteCrm/Auth/UserSessionTokenSource.cs` | Token de SuiteCRM del usuario, renovado con su refresh token |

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

```powershell
$env:Loopa__Adapter = "SuiteCrm"
$env:Loopa__SuiteCrm__BaseUrl = "https://crm.tu-dominio.com"
$env:Loopa__SuiteCrm__ServiceClient__ClientId = "<client_id client_credentials>"
$env:Loopa__SuiteCrm__UserClient__ClientId = "<client_id password grant>"
```

Opcional:

- `Loopa__SuiteCrm__FilterStyle`: `OperatorValue` (sintaxis de `loopav1.json`, por defecto) u `OperatorKey` (sintaxis de la documentación de SuiteCRM V8). Ver la prueba de humo.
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
2. **Sintaxis de filtros:** lista `Accounts` con un filtro por `name`. Si el log muestra *"SuiteCRM devolvió N registros … que no cumplen el filtro"*, cambia `FilterStyle` a `OperatorKey`.
3. **Formato de respuesta:** confirma si los atributos llegan como texto (`"1"`, `"41300.000000"`) y en qué formato llegan las fechas. El cliente acepta ambas variantes, pero conviene documentar la real.
4. **Listado de relaciones:** prueba `GET /Api/V8/module/Accounts/{id}/relationships/accounts_lp_lp_parametrizacion_1`. No está en el contrato y lo necesitan las siguientes fases.
5. **Inicio de sesión:** con `Auth:Mode=Loopa`, haz `POST /api/v1/auth/login` con un usuario de prueba de cada perfil y revisa `role` y `comercio_id` en la respuesta.

## 6. Inicio de sesión de usuarios (`Auth:Mode=Loopa`)

El gateway emite su propio JWT y es el único punto de entrada para la App Móvil y el Portal Angular (documento técnico §3.2 y §6).

```
App/Angular ──POST /api/v1/auth/login {username, password[, comercio_id]}──▶ Gateway
  Gateway ── grant password (UserClient) ──────────────────────────────────▶ SuiteCRM  → access token (sub = id del usuario)
  Gateway ── cuenta de servicio: Users/{id}/relationships/SecurityGroups ──▶ SuiteCRM  → grupos (SG_COMERCIO_<NIT>)
  Gateway ── cuenta de servicio: Users/{id}/relationships/aclroles ────────▶ SuiteCRM  → roles ACL → perfil y scopes
  Gateway ── cuenta de servicio: Accounts?filter[security_group_id_c]=… ───▶ SuiteCRM  → comercio activo (account_id)
App/Angular ◀── {access_token (JWT: sub, tid=account_id, sgid, role, scope, sid), refresh_token, role, comercio_id}
```

- **Los tokens de SuiteCRM nunca llegan al cliente.** Quedan cifrados (AES-GCM) en la sesión (`loopa_sessions`). Cada petición de negocio usa el token del usuario, así que SuiteCRM también aplica sus roles y grupos (defensa en profundidad). Se renueva solo con su refresh token.
- **Comercio activo:**
  - Se cruza el id del grupo con `Accounts.security_group_id_c`, o su nombre si ahí se guarda el nombre.
  - Si el usuario pertenece a varios comercios, debe enviar `comercio_id` (`409 commerce_required`).
  - El perfil SuperAdmin puede operar cualquier comercio indicando `comercio_id`.
  - Un grupo asignado a dos comercios se ignora, porque el aislamiento sería ambiguo.
- **Respuestas de error:**
  - `400 invalid_grant`: credenciales inválidas o bloqueo temporal (sin distinguir cuál).
  - `403 loopa_profile_required`: el usuario no tiene un rol ACL de Loopa.
  - `403 commerce_not_assigned`: el usuario no está asociado a ningún comercio.
  - `403 commerce_not_allowed`: el `comercio_id` pedido no es del usuario.
- **Sesión:** `POST /api/v1/auth/refresh` rota el refresh token; si se reutiliza uno ya usado, se revoca toda la sesión. `POST /api/v1/auth/logout` revoca la sesión y descarta los tokens de SuiteCRM.

### Requisitos en SuiteCRM

- **Cliente `client_credentials` (cuenta de servicio):** su usuario asignado debe poder leer `Users`, `SecurityGroups`, `ACLRoles` y `Accounts`.
- **Cliente `password`:** lo usan los usuarios de los comercios.
- **Roles ACL:** deben llamarse como en `Loopa:Access:Roles:*:AclRoleName`. Por defecto son los del documento técnico: `SuperAdmin Loopa`, `Administrador de Comercio`, `Cajero / Vendedor POS` y `Contador / Auxiliar Facturación`.
- **Grupos de seguridad:** cada comercio necesita su grupo, y `Accounts.security_group_id_c` debe guardar su id (o su nombre).

### Perfiles y scopes por defecto (`Loopa:Access:Roles`, editable)

| Perfil (`role`) | Scopes |
|---|---|
| `super_admin`, `admin_comercio` | Todos los de Loopa |
| `contador` | `comercio:read`, `ventas:read`, `pagos:read`, `facturacion:emitir`, `clientes:*`, `casos:*` |
| `cajero` | `comercio:read`, `productos:read`, `ventas:*`, `facturacion:emitir`, `clientes:*`, `casos:*`, `sync:offline` |

Si un usuario tiene varios roles, sus scopes se suman y `role` es el de mayor precedencia (el orden de la lista).

### Configuración

```powershell
$env:Auth__Mode = "Loopa"
$env:Loopa__SuiteCrm__UserClient__ClientId = "<client_id password grant>"
$env:Auth__Loopa__Issuer = "https://api.tu-dominio.com"          # producción: https
$env:Auth__Loopa__SigningKeySecretName = "auth/loopa-signing-key" # producción: obligatorio (PEM EC P-256)
```

- **Desarrollo:** sin `SigningKeySecretName` se usa una clave efímera, y los tokens dejan de valer al reiniciar.
- **Producción:** `EnvironmentGuard` exige clave persistente, `Issuer` https y `Loopa:Adapter=SuiteCrm`.
- **Base de datos:**
  - SQL Server: ejecuta `db/sqlserver/003 - Sesiones Loopa.sql`.
  - SQLite de desarrollo: si `apigatewaypay-dev.db` ya existía, bórrala para que se cree la tabla `loopa_sessions`.
