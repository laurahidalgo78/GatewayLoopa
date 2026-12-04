# Plan de respuesta a incidentes y rotación de credenciales de emergencia

## Roles

| Rol | Responsabilidad |
|---|---|
| Líder del incidente | Decide, coordina y comunica; abre el registro del incidente |
| Operador de plataforma | Cambia la configuración del despliegue y ejecuta las rotaciones |
| Enlace con proveedores | Canal acordado con el hosting de SuiteCRM, Openpay y el proveedor DIAN |
| Cumplimiento / datos | Evalúa notificaciones (SIC, titulares) |

## Severidades

| Sev | Ejemplos | Acción inicial |
|---|---|---|
| **1** | Credenciales de SuiteCRM o clave de firma del gateway filtradas; ventas marcadas pagadas sin pago; acceso a datos de otro comercio | Contener de inmediato (sección 1) |
| 2 | Webhooks con firma inválida en masa; reutilización de refresh tokens; pagos que no se pueden aplicar | Evaluar contención; investigar |
| 3 | Circuit breaker abierto hacia SuiteCRM; certificado por vencer; ventas en revisión manual | Seguimiento en horario laboral |

## 1. Contener

Cada palanca es un cambio de configuración del despliegue y aplica al reiniciar las instancias:

| Situación | Palanca | Efecto |
|---|---|---|
| Webhooks de la pasarela sospechosos | `Features__Webhooks=false` | `POST /api/v1/webhooks/openpay` responde 503; la pasarela reintenta cuando se reactive |
| Problema con la pasarela | `Loopa__Payments__Adapter=None` | No se generan cobros QR; las ventas manuales siguen funcionando |
| Problema con el proveedor DIAN | `Loopa__Invoicing__Adapter=None` | No se emiten facturas; los números reservados no se pierden |
| Sesiones comprometidas | Rotar `auth/loopa-signing-key` | Invalida **todos** los access tokens; los usuarios deben volver a iniciar sesión |
| Credenciales de SuiteCRM comprometidas | Rotar los secretos de los clientes OAuth2 en SuiteCRM (sección 3) | El gateway deja de poder hablar con SuiteCRM hasta actualizar los secretos |

## 2. Investigar

1. Logs del SIEM por correlationId, usuario (`sub`), comercio (`tid`) e IP.
2. Métricas `agp_auth_failures_total`, `agp_webhooks_rejected_total` y `agp_alerts_total{code=...}`.
3. Bandeja de webhooks (se conserva `Redis__RetentionDays`): `redis-cli --scan --pattern "agp:webhook:*"` y `HGETALL` de cada clave. Revisar las que no tienen `result` (sin procesar) o tienen uno distinto de `sale_paid` y `already_paid` (no aplicados).
4. Trabajos en dead-letter: `redis-cli ZRANGE agp:jobs:dead 0 -1` y `HGETALL agp:job:<id>` (tipo, intentos y `lastError`).
5. Historial de auditoría de SuiteCRM de los registros afectados (quién y cuándo).

## 3. Rotación de credenciales de emergencia

Los secretos se cachean un máximo de `Secrets__CacheSeconds` (300 s por defecto). Tras rotar en Vault, **reinicie las instancias** para que el cambio sea inmediato.

| Credencial comprometida | Pasos |
|---|---|
| **Secretos de los clientes OAuth2 de SuiteCRM** | Regenerar en SuiteCRM → actualizar `suitecrm/service-client-secret` y/o `suitecrm/user-client-secret` → reiniciar. Las sesiones de usuario existentes deben iniciar sesión de nuevo. |
| **Clave de firma del JWT** (`auth/loopa-signing-key`) | Generar una nueva clave EC P-256 → actualizar el secreto → reiniciar. Todos los tokens anteriores dejan de valer. |
| **Clave del paquete offline** (`loopa/offline-bundle-signing-key`) | Generar una nueva → actualizar el secreto → publicar versiones de la app con la nueva clave pública embebida. Coordinar con el equipo de las apps. |
| **Secreto del webhook** (`openpay/webhook-secret`) | Coordinar con Openpay → actualizar el secreto. Durante la ventana habrá rechazos (`agp_webhooks_rejected_total`); el polling de estado de la app sigue funcionando. |
| **Secreto de los avisos de facturación** (`invoicing/webhook-secret`) | Coordinar con el proveedor DIAN → actualizar el secreto. Durante la ventana las facturas que tarden quedan en `Procesando`; un nuevo `POST .../facturar-electronica` las consulta con el mismo número. |
| **Clave de cifrado de campos** | Crear `crypto/field-key-v{n+1}` → `Crypto__ActiveKeyVersion=n+1`. Las sesiones nuevas usan la clave nueva y las viejas expiran solas (máximo `Auth__Loopa__SessionHours`). |
| **Cuenta de un usuario** | Desactivarla o cambiar su contraseña en SuiteCRM. Su sesión en el gateway deja de renovarse cuando SuiteCRM rechace el token. |
| **Contraseña de Redis** | Rotar la contraseña del usuario ACL en Redis → actualizar `redis/connection-string` → reiniciar. |

## <a id="venta-incompleta"></a>4. Venta incompleta en SuiteCRM (`loopa_sale_needs_review`)

Una venta quedó a medias y su anulación automática también falló. La alerta indica el comercio y la venta.

1. Revisar en SuiteCRM la venta, sus ítems y su Ingreso en `LP_Pagos`.
2. Completarla o anularla a mano según lo que realmente pasó en caja.
3. Liberar la clave en Redis (`redis-cli DEL agp:sale-request:<comercio>:<Idempotency-Key>`) solo si la venta se anuló y la app debe reintentarla.

## <a id="pago-no-aplicado"></a>5. Pago no aplicado (`loopa_payment_*`)

| Código | Significado | Acción |
|---|---|---|
| `loopa_payment_without_sale` | Openpay confirmó un cobro que no corresponde a ninguna venta | Verificar con Openpay; posible reverso |
| `loopa_payment_on_voided_sale` | Llegó el pago de una venta anulada o fallida | Decidir con el comercio: reactivar la venta o reversar el cobro |
| `loopa_payment_amount_mismatch` | El monto pagado no coincide con el total | Revisar con Openpay y el comercio; no se aplicó el pago |
| `loopa_invoice_without_record` | El proveedor de facturación avisó sobre una transacción que no corresponde a ninguna factura (o a más de una) | Verificar con el proveedor el número y el comercio; no se cambió ninguna factura |

## 6. Recuperar y cerrar

1. Verificar que no queden webhooks sin procesar ni trabajos en dead-letter.
2. Revertir las palancas de contención y vigilar métricas durante 1 h.
3. Postmortem sin culpables en ≤ 5 días hábiles: causa raíz, cronología y acciones preventivas.
4. Notificaciones regulatorias o a titulares en los plazos que defina cumplimiento.
