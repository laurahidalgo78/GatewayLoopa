# Checklist de seguridad y cumplimiento antes de producción

Marque cada punto con evidencia (enlace a ticket, captura o reporte). Un punto sin evidencia se considera no cumplido.

## Configuración y entornos
- [ ] `Platform__Environment=Production` y la aplicación **arranca** (el `EnvironmentGuard` no reporta violaciones).
- [ ] `Auth__Loopa__Issuer` con URL https propia; `Auth__Loopa__SigningKeySecretName` y `Loopa__OfflineBundle__SigningKeySecretName` apuntan a claves persistentes del gestor de secretos.
- [ ] `Loopa__Payments__Adapter` y `Loopa__Invoicing__Adapter` **no** son `Mock`.
- [ ] `OpenApi__Enabled=false`; `Cors__AllowedOrigins` vacío o solo con los orígenes del Portal y la PWA.
- [ ] `AllowedHosts` con el hostname público; `Network__TrustedProxyNetworks` solo con el ingress/LB.
- [ ] `Security__RequireHttps=true`; TLS terminado con certificado válido; HSTS activo.
- [ ] Ningún secreto en appsettings, variables de la imagen, `docker-compose` ni repositorio (gitleaks en verde sobre **todo** el historial).

## SuiteCRM
- [ ] `Loopa__SuiteCrm__BaseUrl` https (con nombre DNS interno si está en la red privada, y `AllowedPrivateNetworks` acotado al CIDR exacto).
- [ ] Clientes OAuth2 productivos: client_credentials (cuenta de servicio) y password (usuarios), con secretos en el gestor de secretos.
- [ ] La cuenta de servicio tiene **solo** los permisos que necesita: leer ventas por cargo, escribir pagos y marcar ventas pagadas (confirmación de pagos); leer y editar `LP_FacturacionElectronica` y marcar ventas facturadas (avisos de facturación).
- [ ] Prueba de humo completa de [la guía de SuiteCRM](guia-conectar-suitecrm.md), con los supuestos de cada sección confirmados.
- [ ] Roles y grupos de seguridad de SuiteCRM configurados para que cada usuario **solo vea su comercio** (`Accounts` y sus registros) y solo haga lo que su rol permite; aprobados por negocio.

## Pasarela y facturación
- [ ] Adaptador real de Openpay con su contrato: esquema de firma del webhook, `AllowedCidrs` con sus rangos y secreto productivo.
- [ ] Adaptador real del proveedor DIAN, idempotente por número; resolución y rango vigentes en la parametrización de cada comercio.
- [ ] Avisos del proveedor DIAN (`POST /api/v1/webhooks/facturacion`): esquema de firma y formato reales en el adaptador, `Loopa:Invoicing:Webhooks:AllowedCidrs` con sus rangos y secreto productivo `invoicing/webhook-secret`.
- [ ] Pruebas en el sandbox de cada proveedor: cobro pagado, expirado, webhook inválido o repetido; factura aceptada, rechazada y reintentada sin duplicar número.

## Datos
- [ ] Claves `crypto/field-key-v1` y `crypto/fingerprint-key` generadas en KMS/Vault, **distintas** de las de sandbox, con respaldo seguro (perderlas = cerrar todas las sesiones).
- [ ] Redis dedicado al gateway, sin modo clúster, accesible solo desde el gateway, con TLS y usuario ACL con contraseña; cadena en `redis/connection-string`.
- [ ] Redis con persistencia AOF (`appendonly yes`, `appendfsync always`) y `maxmemory-policy noeviction`, memoria suficiente y alerta de uso de memoria.
- [ ] Backups cifrados de Redis (AOF/RDB) con restauración probada: las claves `agp:invoice-seq:*` y `agp:invoice:*` son críticas (sin ellas se repetirían números DIAN).

## Plataforma y cadena de suministro
- [ ] Pipeline en verde: build con warnings como errores, tests, NuGet audit, dependency review, CodeQL, gitleaks, Trivy (sin HIGH/CRITICAL), SBOM.
- [ ] Imagen firmada (cosign) y verificación de firma en el despliegue (admission controller).
- [ ] Actions fijadas por SHA; *branch protection* que exija los jobs y la revisión de un segundo desarrollador.
- [ ] Contenedor no root, sistema de archivos de solo lectura, `cap_drop: ALL`, límites de CPU y memoria.
- [ ] Egress de red restringido a SuiteCRM, Openpay, el proveedor DIAN, Vault y los servicios externos.
- [ ] Sondas: liveness `/health`, readiness `/ready`.
- [ ] Ingress/proxy compatible con Server-Sent Events en `/api/v1/eventos`: sin buffering de la respuesta y timeout de lectura mayor que `Loopa:Events:KeepAliveSeconds` (20 s).

## Observabilidad y respuesta
- [ ] `Telemetry__OtlpEndpoint` configurado; métricas `agp_*` visibles; reglas de `deploy/alerts.yml` cargadas y enrutadas a guardia.
- [ ] Logs JSON enviados al SIEM; verificado que no contienen tokens, contraseñas ni cuerpos.
- [ ] Servicio de alertas (`ExternalServices` de tipo `Alerting`) habilitado y probado.
- [ ] [Plan de respuesta a incidentes](respuesta-incidentes.md) revisado, con responsables y ensayado (simulacro de rotación de credenciales).

## Cumplimiento
- [ ] Matriz de [cumplimiento](cumplimiento.md) revisada por cumplimiento, el oficial de datos y seguridad.
- [ ] Pentest externo sin hallazgos críticos o altos abiertos.
- [ ] Contratos con Openpay, el proveedor DIAN y el hosting de SuiteCRM (transmisión de datos, SLA, incidentes) firmados.
- [ ] Bases de datos inscritas en el RNBD; política de tratamiento publicada.
- [ ] Si hay tarjetas: alcance PCI definido y validado por un QSA.
