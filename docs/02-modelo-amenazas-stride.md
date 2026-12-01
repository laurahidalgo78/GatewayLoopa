# 02 · Modelo de amenazas (STRIDE)

## Diagrama de flujo de datos y fronteras de confianza

```
 [App Móvil / PWA / Portal] ──TB1──▶ ( API ) ──TB3 HTTPS + OAuth2──▶ [SuiteCRM API V8]
 [Micrositio público]       ──TB1──▶ (     ) ◀──TB4 webhook firmado── [Openpay]
                                       │  │ ──TB5──▶ [Openpay · proveedor DIAN] (consultas y emisión)
                                       │  └──TB6──▶ [Gestor de secretos / KMS]
                                       └──TB2──▶ [(BD del gateway: sesiones, tokens, idempotencia, webhooks, cola)]
                                                                      [CI/CD] ──TB7──▶ imagen / despliegue
```

| Frontera | Qué la cruza | Activo crítico |
|---|---|---|
| TB1 Internet → API | Peticiones de usuarios de comercio y visitas al micrositio | Ventas, egresos, facturas, datos del comercio |
| TB2 API → BD del gateway | Sesiones, refresh tokens, reservas de idempotencia, numeración DIAN, bandeja de webhooks | Credenciales de SuiteCRM cifradas, no duplicar ventas ni números |
| TB3 API → SuiteCRM | Contraseñas en el login, tokens OAuth2, todas las lecturas y escrituras de negocio | Datos de negocio de todos los comercios |
| TB4 Openpay → API | Webhooks de cobros | Autenticidad de un pago |
| TB5 API → Openpay / DIAN | Órdenes de cobro QR, consulta de cargos, emisión de facturas | Que una venta se marque pagada o facturada |
| TB6 API → Secretos | Claves y secretos de clientes | Clave de firma del JWT, del paquete offline y de cifrado |
| TB7 Cadena de suministro | Dependencias, imagen, pipeline | Código que se ejecuta en producción |

## Amenazas y mitigaciones

Leyenda de estado: ✅ implementado en este código · 🔧 configurable · 📋 fuera del software (proceso, infraestructura o contrato)

### S — Suplantación (Spoofing)

| # | Amenaza | Mitigación | Estado |
|---|---|---|---|
| S1 | Atacante usa credenciales robadas de un usuario | Tokens de 5 min; sesión con duración máxima; bloqueo tras 5 intentos fallidos; rate limit en login. La política de contraseñas y MFA la gobierna SuiteCRM | ✅ `LoopaTokenService.cs`, 📋 SuiteCRM |
| S2 | Robo de un refresh token | Rotación en cada uso; si se reutiliza, se revoca toda la sesión y se alerta (`refresh_token_reuse`) | ✅ `RefreshTokenService.cs` |
| S3 | Token falsificado (`alg=none`, otro algoritmo, otro emisor) | Solo ES256 con la clave del gateway; validación de emisor, audiencia, expiración y firma | ✅ `Program.cs` |
| S4 | Un tercero se hace pasar por Openpay y envía webhooks | Firma sobre `ts.nonce.body`, ventana de ±5 min, nonce de un solo uso, allowlist de IP opcional; además **el webhook solo dispara una consulta autenticada del cargo** | ✅ `WebhookVerifier.cs`, `LoopaPaymentServices.cs` |
| S5 | DNS/MITM: la API habla con un falso SuiteCRM | TLS 1.2/1.3 con validación de cadena, *pinning* SPKI opcional, CA privada opcional; HTTPS obligatorio en producción | ✅🔧 `CertificateStore.cs`, `HardenedHttpClientExtensions.cs` |
| S6 | Un usuario usa un perfil o comercio que no le corresponde | Comercio y perfil se resuelven en SuiteCRM (SecurityGroups y ACLRoles nativos) al iniciar sesión, nunca desde el cliente | ✅ `SuiteCrmIdentityGateway.cs` |

### T — Manipulación (Tampering)

| # | Amenaza | Mitigación | Estado |
|---|---|---|---|
| T1 | Cambiar precios o IVA en una venta en línea | Precio, IVA y nombre salen del catálogo del comercio, nunca del cliente | ✅ `LoopaSaleService` |
| T2 | Ventas offline con precios alterados | Se registran con lo cobrado, pero lo que no cuadra con el catálogo queda en `Conflicto_Revision` con sus motivos | ✅ `LoopaOfflineSyncService` |
| T3 | Asignación masiva (`"estado":"pagado"` en el body) | DTOs explícitos, `UnmappedMemberHandling.Disallow`, sin claves duplicadas, números estrictos | ✅ `Program.cs`, `Contracts/*` |
| T4 | Paquete offline alterado en el dispositivo | Firmado (JWS ES256) y cifrado para el dispositivo (JWE ECDH-ES + A256GCM) | ✅ `OfflineBundleSealer.cs` |
| T5 | HTML inyectado en casos, productos o perfil (XSS almacenado en SuiteCRM o en el micrositio) | Texto sin `<`, `>` ni caracteres de control; URLs del micrositio validadas | ✅ `Contracts/*`, `SuiteCrmPublicProfileGateway` |
| T6 | Dependencia o imagen comprometida | Lock files + `--locked-mode`, NuGet audit, origen único con *source mapping*, CodeQL, Trivy, SBOM, firma cosign | ✅🔧 `ci.yml`, `nuget.config` |

### R — Repudio

| # | Amenaza | Mitigación | Estado |
|---|---|---|---|
| R1 | "Yo no registré esa venta" | Cada escritura viaja a SuiteCRM con el token del usuario: SuiteCRM registra quién la hizo (`created_by`, historial de auditoría) | ✅ / 📋 auditoría de SuiteCRM |
| R2 | Openpay o la DIAN niegan un evento | Bandeja de webhooks con id de evento y resultado; respuesta del proveedor DIAN guardada con la factura | ✅ |
| R3 | Retención legal de los registros | Respaldo y retención de SuiteCRM y de los logs según la normativa | 📋 |

### I — Divulgación de información

| # | Amenaza | Mitigación | Estado |
|---|---|---|---|
| I1 | BOLA/IDOR: leer datos de otro comercio | El comercio sale del token; cada consulta se filtra por comercio y se verifica localmente (un registro ajeno se descarta); respuesta 404 | ✅ `SuiteCrmQuery.Matches`, adaptadores |
| I2 | Exposición de las credenciales de SuiteCRM | Nunca llegan al cliente; cifradas con AES-256-GCM en la sesión y descartadas al cerrar sesión | ✅ `SuiteCrmUserCredential.cs` |
| I3 | Datos sensibles en logs y trazas | No se registran cuerpos; rutas con dígitos largos enmascaradas; llave Bre-B enmascarada; collector que elimina cabeceras de autenticación | ✅ |
| I4 | Errores que filtran detalles internos | problem+json uniforme con código y correlationId; detalles solo en logs | ✅ `GlobalExceptionHandler.cs` |
| I5 | Secretos en repo, imagen o variables | Gestor de secretos con prefijo por entorno y por integración; `appsettings.Development.json` excluido del publish; gitleaks en CI | ✅🔧 |
| I6 | SSRF hacia metadatos cloud o red interna | Allowlist de hosts + validación de IP en el socket (anti DNS rebinding) + sin redirecciones ni proxy; red privada solo por CIDR explícito | ✅ `SsrfGuard.cs` |
| I7 | Enumeración de usuarios | Mismo error para usuario inexistente y contraseña errada | ✅ |
| I8 | Barrido de SuiteCRM a través del micrositio público | Rate limit por IP, solo perfiles publicados, caché y campos limitados | ✅ |

### D — Denegación de servicio

| # | Amenaza | Mitigación | Estado |
|---|---|---|---|
| D1 | Inundación de peticiones | Rate limit global por identidad/IP, más estricto en login, operaciones de dinero, webhooks y endpoints públicos | ✅ |
| D2 | Payloads enormes o lentos | Límite de cuerpo (64 KB), límites de cabeceras y de profundidad JSON, lote offline acotado, timeouts de Kestrel | ✅ |
| D3 | SuiteCRM lento arrastra a toda la API | Timeouts por intento y totales, circuit breaker; el webhook se procesa de forma asíncrona | ✅ |
| D4 | Respuestas gigantes de SuiteCRM | `MaxResponseContentBufferSize`, descompresión desactivada, páginas con tope | ✅ |
| D5 | DDoS volumétrico | WAF / CDN / protección del proveedor cloud delante del ingress | 📋 |

### E — Elevación de privilegios

| # | Amenaza | Mitigación | Estado |
|---|---|---|---|
| E1 | Un cajero hace operaciones de administrador | Scopes por perfil (`Loopa:Access:Roles`) en cada endpoint, y SuiteCRM aplica además sus ACLRoles con el token del usuario | ✅ |
| E2 | Endpoint sin protección por olvido | Política *fallback* = autenticado (deny by default) y scope explícito por endpoint | ✅ |
| E3 | La cuenta de servicio de SuiteCRM se usa para operaciones de usuario | Solo se usa en flujos de sistema sin usuario (confirmación de pagos), acotados al comercio del registro | ✅ `LoopaContext.ForSystem` |
| E4 | Contenedor comprometido escala en el host | Imagen *chiseled* sin shell, usuario no root, `read_only`, `cap_drop: ALL`, `no-new-privileges` | ✅🔧 |
| E5 | Un despliegue de sandbox apunta a producción o lleva simuladores | `EnvironmentGuard`: la aplicación no arranca con pasarela o DIAN simuladas, claves efímeras, secretos de configuración, SQLite, HTTP o hosts de sandbox en producción | ✅ |

## Amenazas específicas del dinero

| # | Escenario | Defensa |
|---|---|---|
| M1 | **Venta duplicada** por reintento de la app | `Idempotency-Key` obligatoria, reserva local por `(comercio, clave)` y hash de la petición (misma clave con otro contenido → 422) |
| M2 | **Venta marcada pagada sin pago** | El webhook solo dispara la consulta autenticada del cargo; el monto debe coincidir con el total; ingreso único por transacción |
| M3 | **Pago aplicado dos veces** | Deduplicación por evento + id de transacción; *lease* atómico del trabajo |
| M4 | **Factura duplicada o con huecos** | Una factura por venta y un número por factura en la base del gateway; los reintentos reutilizan el número |
| M5 | Venta registrada a medias en SuiteCRM | Compensación (la venta se anula y la clave se libera); si falla, queda en revisión con alerta |

## Riesgos residuales que hay que gestionar fuera del código

1. **Identidades en SuiteCRM**: política de contraseñas, MFA si se habilita, altas y bajas de personal y asignación de grupos y roles.
2. **Permisos de la cuenta de servicio** de SuiteCRM: mínimos necesarios y revisados periódicamente.
3. **Custodia de claves**: KMS con políticas de acceso para las claves de firma del JWT y del paquete offline.
4. **Pruebas de penetración** independientes antes de producción y tras cambios mayores.
5. **Seguridad de red**: segmentación, *egress* restringido a SuiteCRM y a los proveedores, WAF y protección DDoS.
6. **Contratos con Openpay y el proveedor DIAN**: esquema real de firma de webhooks, rangos IP, SLA y rotación de secretos.
7. **Pagos con QR local sin conexión**: los verifica visualmente el cajero; quedan pendientes de conciliar contra el extracto.
