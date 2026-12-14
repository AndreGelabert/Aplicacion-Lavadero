# Operación y resolución de respuestas de WhatsApp

## Arquitectura durable integrada

El flujo de WhatsApp opera de forma durable y desacoplada de la petición HTTP del webhook:

1. **Recepción (`POST /api/whatsapp/webhook` en `WhatsAppWebhookController`):** verifica la firma HMAC `X-Hub-Signature-256`, el límite de cuerpo (1 MiB) y el esquema completo del lote antes de escribir. Persiste cada mensaje entrante en `whatsapp_inbox_scoped` (deduplicado por cuenta y `messages[].id`, con secuencia por conversación en `whatsapp_inbox_conversations`) **antes de devolver HTTP 200**. Si falla el almacenamiento, responde **HTTP 500** sin confirmar recepción. No ejecuta lógica de negocio ni llamadas a Meta durante el request.
2. **Procesamiento fuera del request (`WhatsAppDurableHost` + `WhatsAppDurableWorker`):** reclama el mensaje cabeza (`Head`) de cada conversación con lease acotado y generación monótona, ejecuta `WhatsAppFlowService.ProcessClaimedScopedMessage` y aplica en una misma transacción Firestore los cambios de negocio, el avance de sesión, el cierre del mensaje entrante (`Completed` + incremento de `Head`) y la intención de respuesta en `whatsapp_outbox` (texto o interactivo tipado) más la barrera conversacional (`Barrier`).
3. **Recuperación y cuarentena:** si un worker se interrumpe, el lease expira y otro ciclo puede reclamar y completar el mensaje de forma segura. Un payload corrupto se marca `Failed` (`Failure = "Permanent"`) sin avanzar `Head`; los errores transitorios repetidos hasta agotar intentos se marcan `Failed` (`Failure = "Exhausted"`).
4. **Envío por outbox (`WhatsAppOutboxDispatcher` / `WhatsAppInteractiveOutboxDispatcher`):** reclama la intención pendiente fuera de la transacción de negocio, transiciona a `Unknown` antes de llamar a Meta, marca `Accepted` si Meta responde 2xx, `Failed` (`Permanent`) ante rechazo 401/403 o 4xx no-429, y conserva `Unknown` ante errores 5xx, 429, timeouts o cancelación. Mientras la barrera esté en `Pending`, `Claimed`, `Unknown` o `Failed`, **solo esa conversación queda pausada**; las demás continúan normalmente.
5. **Diagnóstico sin PII:** los logs correlacionan `WhatsAppRequestId` y `WhatsAppMessageId` (hash SHA-256) junto con tipo de excepción o clasificación HTTP, sin registrar teléfonos, cuerpos de mensajes ni credenciales.

## Cerrar una respuesta `Unknown` o `Failed` sin reenvío

Un Administrador debe revisar la evidencia antes de cerrar una respuesta `Unknown` o `Failed`. El cierre registra la decisión y libera la conversación; no marca la respuesta como `Accepted`, no envía mensajes y no repite el negocio. Un eventual reenvío requiere autorización explícita por separado; este procedimiento no lo realiza.

### Procedimiento

1. Autenticarse con una cuenta de rol `Administrador`. Identificar la cuenta, remitente, evento, generación actual de la outbox y referencia de la evidencia revisada. No incluir contenido personal ni credenciales en la referencia.
2. En una sesión autenticada, obtener un token antifalsificación válido para esa sesión y conservar su cookie asociada mediante un formulario antifalsificación existente.
3. Enviar `POST /WhatsAppOutboxResolution/Resolve` como formulario con `account`, `sender`, `eventId`, `expectedGeneration`, `evidenceReference` y `__RequestVerificationToken`. Los identificadores y la referencia admiten 1–512 caracteres ASCII alfanuméricos, `-`, `_`, `.` o `=`; la generación debe ser un entero positivo. La identidad del actor proviene exclusivamente de la sesión.
4. Confirmar `200`: se creó la auditoría `ClosedWithoutResend` en `whatsapp_outbox_resolutions` y se liberó la barrera. La outbox conserva su estado y contenido. No interpretar el cierre como prueba de entrega.

### Respuestas

- `401` o redirección de autenticación: iniciar sesión; `403`: rol o identidad insuficiente.
- `400`: formulario o token antifalsificación inválido; corregirlos antes de volver a intentar.
- `409`: la barrera, estado o generación ya no permite la resolución, o esta ya existe; revisar el estado y la evidencia, sin reenviar.
- Otros errores: no asumir que se aplicó el cierre; verificar la auditoría antes de cualquier nuevo intento.

## Política de retención aprobada (sin purga automática)

- **Contenido personal (`Payload`, textos y payloads interactivos):** retención objetivo de **7 días**.
- **Marcadores de deduplicación y auditoría (`Id`, `Account`, `Sender`, `Sequence`, `whatsapp_outbox_resolutions`):** retención objetivo de **90 días**.
- **Revisión previa obligatoria:** todo registro en estado `Pending`, `Claimed`, `Unknown` o `Failed` debe revisarse manualmente antes de cualquier depuración. **No hay purga automática habilitada ni se eliminaron datos existentes.**

## Límites explícitos

- Una transacción local de Firestore no incluye a la API de Meta: la outbox **no garantiza por sí sola entrega exactamente una vez** (un envío aceptado por Meta cuyo ack se pierde queda en `Unknown` y requiere resolución administrativa).
- La verificación en esta iteración se ejecutó con emuladores locales y transportes HTTP simulados; no se enviaron mensajes reales a clientes ni se invocó Meta/Firebase productivo.
