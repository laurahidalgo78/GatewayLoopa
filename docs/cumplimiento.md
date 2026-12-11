# Cumplimiento: qué controles cubre el software y qué queda fuera

> **Importante**: este documento es una guía técnica de diseño, no un concepto jurídico. Valide la vigencia y el alcance de cada norma con su área de cumplimiento, el oficial de protección de datos y, si aplica, el QSA de PCI.

Leyenda: ✅ control técnico implementado · 🔧 soportado, requiere configuración o integración · 📋 fuera del software (política, proceso, contrato, auditoría)

## Alcance del gateway

El gateway **no es la base de datos de negocio**: ventas, pagos, facturas, productos, clientes (Contacts) y casos viven en SuiteCRM. El gateway los transporta y valida. En su Redis (documento técnico §3.1) solo guarda:

- sesiones, con las credenciales de SuiteCRM cifradas;
- refresh tokens;
- reservas de idempotencia;
- numeración de facturas;
- bandeja y cola de webhooks.

Todo vence solo (sesiones al cerrarse, lo demás a los `Redis:RetentionDays`), salvo la numeración de facturas.

Por eso la mayoría de las obligaciones de conservación y supresión de datos recaen sobre SuiteCRM y su hosting.

## Ley 1581 de 2012 (protección de datos personales) y su reglamentación

Datos personales que cruzan el gateway:

- usuarios de los comercios (nombre de usuario y rol);
- adquirientes de facturas (identificación, nombre, correo y teléfono);
- datos públicos del micrositio del comercio.

| Principio o deber | Cobertura técnica | Fuera del software |
|---|---|---|
| Seguridad | ✅ TLS, cifrado de credenciales en la sesión, control de acceso por comercio (permisos de SuiteCRM con el token del usuario), logs sin cuerpos | 📋 Política de tratamiento de la información |
| Acceso y circulación restringida | ✅ Aislamiento por comercio (fail-closed), mínimo privilegio, secretos por integración | 📋 Contratos de transmisión con encargados (hosting de SuiteCRM, Openpay, proveedor DIAN) |
| Confidencialidad | ✅ Enmascaramiento (llave Bre-B); el micrositio solo expone lo que el comercio publica | 📋 Acuerdos de confidencialidad |
| Finalidad y autorización | — | 📋 Autorización del titular (la recogen la app o el comercio) |
| Derechos del titular (consulta, reclamo, supresión) | 🔧 Se atienden en SuiteCRM; el gateway no conserva datos de negocio | 📋 Procedimiento y tiempos de respuesta |
| Registro Nacional de Bases de Datos (SIC) | — | 📋 Inscripción y actualización |

## Facturación electrónica (DIAN)

| Requisito | Cobertura | Fuera del software |
|---|---|---|
| Numeración autorizada (prefijo, rango y vigencia de la resolución) | ✅ Validación de resolución vigente y rango; un número por factura sin duplicados ni huecos ante reintentos | 📋 Gestión de las resoluciones ante la DIAN |
| Datos del adquiriente | ✅ Validación de identificación y dígito de verificación del NIT | 📋 Calidad de los datos registrados por el comercio |
| Validación previa y CUFE | 🔧 Las hace el proveedor tecnológico (adaptador pendiente de contrato) | 📋 Contrato con el proveedor tecnológico habilitado |
| Conservación de XML y PDF | 🔧 URLs y respuesta del proveedor guardadas en `LP_FacturacionElectronica` | 📋 Conservación por el tiempo legal (proveedor y SuiteCRM) |
| Entrega al adquiriente | 📋 Pendiente (correo/WhatsApp, normalmente lo hace el proveedor) | |

## PCI-DSS v4.0.1 (solo si se procesan tarjetas)

**Decisión de diseño**: el gateway **no almacena, procesa ni transmite datos de tarjeta** (PAN, CVV o banda). Los cobros son QR Bre-B (Openpay) o manuales. Si se agregan tarjetas, deben integrarse con la tokenización de la pasarela (campos hospedados), de modo que la API solo maneje tokens y el alcance quede en el nivel mínimo.

## ISO/IEC 27001:2022 (controles del Anexo A)

| Control | Cobertura técnica |
|---|---|
| 5.15 Control de acceso · 8.3 Restricción de acceso a la información | ✅ Aislamiento por comercio en el gateway + roles y permisos de SuiteCRM aplicados con el token del usuario |
| 5.17 Información de autenticación · 8.5 Autenticación segura | ✅ Tokens cortos ES256, rotación de refresh tokens con detección de reutilización, bloqueo por intentos; 📋 política de contraseñas en SuiteCRM |
| 8.9 Gestión de la configuración | ✅ Configuración declarativa, validada al arrancar, `.env.example` documentado |
| 8.11 Enmascaramiento de datos · 8.12 Prevención de fuga de datos | ✅ DTOs mínimos, enmascaramiento, logs sin cuerpos |
| 8.15 Registro · 8.16 Actividades de monitoreo | ✅ Logs estructurados con correlationId, métricas OTel, reglas de alerta |
| 8.20/8.21 Seguridad de redes y servicios | ✅ TLS, pinning opcional, allowlist, anti-SSRF; 📋 red |
| 8.24 Uso de criptografía | ✅ AES-GCM, HMAC-SHA256, ECDSA, ECDH-ES, TLS 1.2+; 📋 política criptográfica y ciclo de vida de claves |
| 8.25 / 8.28 / 8.29 Desarrollo seguro y pruebas | ✅ Pipeline con SAST/SCA/secretos/imagen y pruebas de seguridad automatizadas |
| 8.31 Separación de entornos | ✅ Sandbox/Producción con secretos separados y bloqueo de mezcla |
| 8.32 Gestión de cambios | 🔧 PR + CI obligatorio + aprobación manual del entorno de producción |
| 8.8 Gestión de vulnerabilidades técnicas | ✅ Escaneo semanal programado, Dependabot |
| 5.24–5.28 Gestión de incidentes | ✅ Alertas; 📋 [plan de respuesta](respuesta-incidentes.md) operado y ensayado |
| 5.19–5.22 Proveedores · 5.23 Servicios en la nube | 📋 Contratos y evaluación de terceros (hosting de SuiteCRM, Openpay, proveedor DIAN, cloud) |
| 8.13 Copias de respaldo | 📋 Backups cifrados y probados de SuiteCRM y del Redis del gateway |

## Pagos y Bre-B

Los cobros QR los procesa Openpay, que es quien responde ante la regulación del sistema de pagos. El gateway aplica el tope por operación configurado (`Loopa:Sales:BrebMaxAmountMinor`), no confía en el webhook sin consultar a la pasarela y deja pendientes de conciliar los cobros QR hechos sin conexión. Valide con cumplimiento si Loopa, como comercio o agregador, tiene obligaciones propias.

## Resumen de lo que queda fuera del software

1. Políticas: seguridad de la información, tratamiento de datos, criptografía y retención.
2. Gestión de identidades en SuiteCRM (altas, bajas, revisiones de acceso, perfiles).
3. Custodia de claves en KMS, con separación de funciones.
4. Contratos con el hosting de SuiteCRM, Openpay, el proveedor DIAN y la nube (incluidos acuerdos de transmisión de datos).
5. Pruebas de penetración y auditorías.
6. Monitoreo 24/7, reporte de incidentes a las autoridades y plan de continuidad del negocio.
7. Inscripción en el RNBD (SIC) y atención de derechos de los titulares.
