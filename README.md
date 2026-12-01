# ApiGatewayPay

API Gateway de **Loopa**: punto único de entrada para la App Móvil y el Portal Angular, y fachada segura sobre **SuiteCRM API V8** (JSON:API + OAuth2), que es el backend y la fuente de verdad de los datos de negocio. Expone solo los endpoints del documento técnico de Loopa (§6). La pasarela de pagos (Openpay) y el proveedor de facturación DIAN se conectan mediante adaptadores; mientras no haya contrato, hay simuladores solo para desarrollo.

**Stack**: ASP.NET Core / .NET 10 (LTS) · EF Core (SQL Server / SQLite) · Polly (resiliencia) · OpenTelemetry · xUnit. Arquitectura hexagonal: `Api` → `Infrastructure` → `Core`.

## Arranque rápido (Windows, Visual Studio o CLI)

```powershell
# 1) Conexión a SuiteCRM en user secrets (se guardan en su perfil de Windows, fuera del repositorio)
$p = "src/ApiGatewayPay.Api"
dotnet user-secrets --project $p set "Loopa:SuiteCrm:BaseUrl" "http://<ip-o-host>:<puerto>"
dotnet user-secrets --project $p set "Loopa:SuiteCrm:ServiceClient:ClientId" "<client_id client_credentials>"
dotnet user-secrets --project $p set "Loopa:SuiteCrm:UserClient:ClientId" "<client_id password>"
dotnet user-secrets --project $p set "DevSecrets:sandbox/suitecrm/service-client-secret" "<secreto>"
dotnet user-secrets --project $p set "DevSecrets:sandbox/suitecrm/user-client-secret" "<secreto>"
dotnet user-secrets --project $p set "Loopa:SuiteCrm:Http:AllowedPrivateNetworks:0" "<ip>/32"   # solo si SuiteCRM está en una IP privada

# 2) Arranque y pruebas
dotnet run --project src/ApiGatewayPay.Api          # http://localhost:8080 (Development: SQLite + pasarela y DIAN simuladas)
dotnet test                                          # 322 tests unitarios + 104 de integración (SuiteCRM simulado)
```

El gateway **no arranca sin SuiteCRM configurado**: valida la URL y los clientes OAuth2 al iniciar y lista lo que falta. En Visual Studio: abre `ApiGatewayPay.sln`, ejecuta el perfil **ApiGatewayPay.Api** y recorre `requests.http` en orden (todas las peticiones, con el token y los ids encadenados). Con `docker compose`, la misma configuración va en `.env` (copia de `.env.example`).

Los usuarios son los de SuiteCRM: inician sesión con su cuenta y su perfil (rol ACL) define qué pueden hacer. Los perfiles y sus permisos están en `Loopa:Access:Roles`.

> `appsettings.Development.json` contiene **solo secretos aleatorios de sandbox** (cifrado de sesiones y pasarela simulada). No se publica en la imagen, y en producción la aplicación se niega a arrancar si esa sección tiene contenido.

## Endpoints

| Método y ruta | Permiso |
|---|---|
| `POST /api/v1/auth/login` · `/refresh` · `/logout` (usuarios de SuiteCRM) | público + límite de intentos |
| `GET /api/v1/comercio/parametrizacion` | `comercio:read` |
| `GET /api/v1/comercio/offline-bundle` (cabecera `X-Device-Key`) | `sync:offline` |
| `GET /api/v1/productos` · `POST` · `PUT /{id}` | `productos:read` / `productos:write` |
| `GET /api/public/v1/perfil/{slug}` (micrositio) | público + límite por IP |
| `POST /api/v1/ventas` (cabecera `Idempotency-Key`) · `GET /api/v1/ventas/{id}/estado` | `ventas:write` / `ventas:read` |
| `POST /api/v1/webhooks/openpay` | firma + timestamp + nonce + IP |
| `GET /api/v1/pagos` · `POST` (`Idempotency-Key`) | `pagos:read` / `pagos:write` |
| `POST /api/v1/ventas/{id}/facturar-electronica` | `facturacion:emitir` |
| `POST /api/v1/sync/offline-batch` (idempotente por `uuidOffline`) | `sync:offline` |
| `GET /api/v1/casos` · `POST` | `casos:read` / `casos:write` |
| `GET /health` · `GET /ready` | público (chequeos de infraestructura) |

Contrato completo: `contracts/openapi.v1.json`, y `/openapi/v1.json` en desarrollo.

## Documentación

| | |
|---|---|
| [Cómo conectar SuiteCRM (Loopa)](docs/guia-conectar-suitecrm.md) | Configuración, OAuth2, red interna, cada endpoint, supuestos y prueba de humo |
| [01 · Arquitectura](docs/01-arquitectura.md) | Capas, carpetas, flujos y decisiones |
| [02 · Modelo de amenazas STRIDE](docs/02-modelo-amenazas-stride.md) | |
| [03 · Seguridad y OWASP API Top 10](docs/03-seguridad.md) | Cobertura, decisiones y tabla de secretos |
| [Cómo añadir un servicio externo](docs/guia-anadir-servicio-externo.md) | Alertas, correo y otros servicios: un archivo + una entrada de configuración |
| [Cumplimiento](docs/cumplimiento.md) | Ley 1581, facturación electrónica, buenas prácticas |
| [Checklist de producción](docs/checklist-produccion.md) | |
| [Respuesta a incidentes](docs/respuesta-incidentes.md) | Rotación de emergencia y revisiones manuales |

## DevOps

- `Dockerfile`: multi-stage, runtime *chiseled* sin shell, usuario no root, restore con lock files.
- `docker-compose.yml`: API + SQL Server, con perfiles opcionales `observability` (OTel Collector + Prometheus con `deploy/alerts.yml`) y `vault`. Copia `.env.example` a `.env`.
- `.github/workflows/ci.yml`: build (warnings como errores), tests, NuGet audit / dependencias vulnerables, dependency review, CodeQL, gitleaks, Trivy (imagen y Dockerfile), SBOM y publicación firmada con cosign.
- `db/sqlserver/`: tablas técnicas del gateway (sesiones, tokens, idempotencia, numeración de facturas, webhooks) y permisos mínimos, cada script con su rollback. Los datos de negocio viven en SuiteCRM.
