# Cerrar una respuesta de WhatsApp sin reenvío

Un Administrador debe revisar la evidencia antes de cerrar una respuesta `Unknown` o `Failed`. El cierre registra la decisión y libera la conversación; no marca la respuesta como `Accepted`, no envía mensajes y no repite el negocio. Un eventual reenvío requiere autorización explícita por separado; este procedimiento no lo realiza.

## Procedimiento

1. Autenticarse con una cuenta de rol `Administrador`. Identificar la cuenta, remitente, evento, generación actual de la outbox y referencia de la evidencia revisada. No incluir contenido personal ni credenciales en la referencia.
2. En una sesión autenticada, obtener un token antifalsificación válido para esa sesión y conservar su cookie asociada. La aplicación debe proporcionar ese token mediante un formulario antifalsificación existente; este procedimiento no añade una interfaz.
3. Enviar `POST /WhatsAppOutboxResolution/Resolve` como formulario con `account`, `sender`, `eventId`, `expectedGeneration`, `evidenceReference` y `__RequestVerificationToken`. Los identificadores y la referencia admiten 1–512 caracteres ASCII alfanuméricos, `-`, `_`, `.` o `=`; la generación debe ser un entero positivo. La identidad del actor proviene exclusivamente de la sesión.
4. Confirmar `200`: se creó la auditoría `ClosedWithoutResend` y se liberó la barrera. La outbox conserva su estado y contenido. No interpretar el cierre como prueba de entrega.

## Respuestas

- `401` o redirección de autenticación: iniciar sesión; `403`: rol o identidad insuficiente.
- `400`: formulario o token antifalsificación inválido; corregirlos antes de volver a intentar.
- `409`: la barrera, estado o generación ya no permite la resolución, o esta ya existe; revisar el estado y la evidencia, sin reenviar.
- Otros errores: no asumir que se aplicó el cierre; verificar la auditoría antes de cualquier nuevo intento.

La integración y activación de WhatsApp permanecen pendientes; este procedimiento no habilita el webhook ni un worker.
