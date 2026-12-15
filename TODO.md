# Mejoras futuras del sistema

Este archivo conserva mejoras de la integración del bot de WhatsApp y del mantenimiento técnico del sistema. `WA-01`, `WA-02`, `SEC-01`, `AUTH-01`, `AUTH-02` y `PAG-01` ya quedaron completados; `WA-03` permanece pospuesto. El WhatsApp actual funciona según la comprobación del usuario; los pendientes restantes no representan un incidente operativo.

## Estado de la iteración actual

- **WA-01: completado** en la rama `feature/todo-whatsapp-reliability`. `WhatsAppWebhookController` valida firma HMAC y persiste lotes en `whatsapp_inbox_scoped` antes de responder HTTP 200 (HTTP 500 si falla el guardado); `WhatsAppDurableHost` y `WhatsAppDurableWorker` procesan mensajes fuera de la petición con leases, recuperación tras expiración, cuarentena de corruptos/agotados, orden FIFO por conversación y diagnóstico sin PII.
- **WA-02: completado** en la rama `feature/todo-whatsapp-reliability`. Todas las rutas activas (registro inicial/asociado, edición de cliente/preferencias, vehículos, rotación de clave, desvinculación, cancelación, ofertas y reservas) operan mediante consumidores transaccionales atómicos (`WhatsAppFlowService.DurableDispatch` + parciales) y envío diferido mediante outbox tipada (`WhatsAppOutboxDispatcher` y `WhatsAppInteractiveOutboxDispatcher`), con resolución administrativa auditada (`WhatsAppOutboxResolutionController`) y política de retención documentada (**7 días contenido / 90 días marcadores**, sin purga automática). **Límite explícito:** una transacción local de Firestore no abarca la API de Meta y la outbox **no garantiza entrega exactamente una vez**; verificado con emuladores y HTTP simulado, sin Meta/Firebase reales ni despliegue.
- **PAG-01: completado** en la rama `feature/pag-01-cursor-pagination` (`5bb459d`, `2426d38`, `96196d6`, `6dd94a5`). Implementada la paginación por cursores Firestore `(fechaUtc, DocumentId)` con navegación relativa `← Anterior` / `Siguiente →` (sin texto de total ni `Count()`) en **Turnos**, **Auditoría** y **Lavados** mediante `Utils/FirestoreDateCursor.cs` y `Models/CursorPageResult.cs`, preservando los métodos legacy y sin afectar estadísticas (`EstadisticasPanel.cs` / `InformesService.cs`). Índices candidatos declarados en `firestore.indexes.json` (pendientes de deploy en Firebase antes de usar filtros combinados en producción). Análisis previo en [el documento comparativo](Documentacion/Analisis-Paginacion-Cursores.md).
- Evidencia y límites por unidad: [documento de trabajo](odd/tasks/todo-whatsapp-reliability.md) y [guía operativa](Documentacion/WhatsApp-Resolucion-Respuestas.md). No se desplegó ni se enviaron mensajes reales a clientes.

## Resumen de cierre de iteración

**Rama:** `feature/todo-whatsapp-reliability`. **Unidades cerradas:** sesión con snapshot/reloj congelado (`934858d`), desvinculación scoped (`40fd8bf`), consumidores durables y dispatcher completo (`cfc6353`), e integración webhook/worker/outbox/DI (`2a5e263`). **Pendientes pospuestos intactos:** PAG-01 (solo análisis preliminar), WA-03, AUTH-01, AUTH-02 y SEC-01.

## Contexto técnico

Meta envía mensajes y notificaciones a `POST /api/whatsapp/webhook`, implementado en `Controllers/WhatsAppWebhookController.cs`. El controlador llama a `WhatsAppFlowService` y sus archivos parciales en `Services/` para ejecutar las conversaciones de registro de clientes y gestión de vehículos. `WhatsAppSessionService` guarda el estado de conversación en Firestore y `MetaWhatsAppService` llama a la API de Meta para enviar respuestas.

Actualmente el mensaje se procesa dentro de la misma petición HTTP. Los errores detectados pueden producir una respuesta distinta de 200, y Meta puede volver a entregar el evento. Existen primitivas de bandeja durable y composiciones transaccionales internas, pero todavía no están integradas de forma general en el recorrido activo. Por eso el flujo productivo actual no cuenta aún con las garantías completas de WA-01 y WA-02.

Los resultados explícitos de los servicios y los logs correlacionados son mejoras de diagnóstico: **no sustituyen las garantías de persistencia y recuperación descritas abajo**.

## [x] WA-01 — Recepción durable y deduplicación de mensajes entrantes

**Problema que resuelve:** un reinicio puede interrumpir un mensaje en procesamiento. Una entrega repetida de Meta puede ejecutar dos veces la misma acción, enviar respuestas duplicadas o interpretar el mensaje desde un estado de conversación distinto.

**Componentes que revisar:** `WhatsAppWebhookController`, los modelos de eventos en `Models/WhatsApp/`, `WhatsAppFlowService`, `WhatsAppSessionService` y un futuro procesador de eventos pendientes. Evaluar el almacenamiento durable en Firestore antes de elegir otra infraestructura.

**Trabajo propuesto:**
- Validar el evento y guardarlo de forma durable antes de responder HTTP 200. Si no se pudo guardar, no confirmar su recepción como exitosa.
- Procesar los eventos guardados fuera de la petición del webhook. Una cola únicamente en memoria no alcanza: debe sobrevivir a reinicios.
- Para mensajes entrantes, usar `messages[].id` como clave de deduplicación, delimitada por la cuenta/número correspondiente. Otros eventos necesitan una política propia; no asumir que todos tienen ese identificador.
- Tomar el trabajo mediante una operación atómica: comprobar y luego guardar por separado permite que dos procesadores ejecuten el mismo mensaje.
- Registrar estados pendiente, en procesamiento, completado y fallido. Diseñar recuperación del trabajo abandonado por un proceso interrumpido y reintentos acotados según el tipo de falla.
- Mantener el orden necesario de las conversaciones: dos mensajes del mismo cliente no deben modificar simultáneamente el estado ni procesarse fuera de orden sin una política explícita.
- Definir retención y protección de los eventos almacenados, porque pueden contener datos personales. No copiarlos completos a los logs.

**Criterios de aceptación:**
- Entregar el mismo mensaje dos veces, incluso simultáneamente, no repite sus efectos de negocio.
- Reiniciar después del guardado y antes del procesamiento no pierde el mensaje.
- Un fallo al guardar no devuelve 200; una entrega repetida ya aceptada se reconoce sin ejecutarla otra vez.
- La recuperación de un procesamiento interrumpido y el orden por conversación tienen pruebas aisladas, sin mensajes a clientes reales.
- El diagnóstico permite distinguir recepción, procesamiento y fallo sin exponer contenido personal.

## [x] WA-02 — Cambios de negocio consistentes y respuestas pendientes mediante outbox

**Problema que resuelve:** el flujo puede guardar cambios del cliente, vehículo o sesión y luego fallar al enviar la respuesta. También puede ocurrir lo contrario: Meta acepta el envío, pero la aplicación pierde su respuesta y no sabe si repetirlo. Reintentar todo el flujo puede duplicar operaciones.

**Componentes que revisar:** manejadores de registro, edición y vehículos en `Services/WhatsAppFlowService*.cs`, `WhatsAppSessionService`, los servicios de negocio y escrituras Firestore que invoquen, `MetaWhatsAppService` y el futuro procesador de WA-01.

**Trabajo propuesto:**
- Identificar, por cada operación del bot, qué cambios deben ser atómicos. No envolver indiscriminadamente toda la conversación en una transacción.
- Cuando corresponda, guardar en una misma transacción Firestore los cambios de negocio, el avance de sesión, el resultado del evento y la intención de enviar la respuesta. Esa intención persistida es la **outbox** o bandeja de salida.
- Enviar las respuestas pendientes fuera de la transacción y registrar su resultado para recuperación y diagnóstico.
- No llamar a la API de WhatsApp dentro del callback de una transacción Firestore: Firestore puede ejecutar ese callback varias veces ante conflictos.
- Clasificar fallas permanentes, temporales y de resultado incierto. No reintentar indefinidamente errores de credenciales ni repetir a ciegas un envío cuya aceptación se desconoce.
- Definir cómo observar y resolver una salida pendiente o incierta sin volver a ejecutar la operación de negocio.

**Criterios de aceptación:**
- Un fallo de la transacción no deja cambios parciales ni respuestas pendientes que anuncien una operación no guardada.
- Si los cambios se guardaron pero el envío falló, puede retomarse la respuesta sin repetir la modificación del cliente, vehículo o sesión.
- Reiniciar después de guardar la outbox no pierde la intención de respuesta.
- Las pruebas cubren conflictos de transacción, fallos de envío y aceptación de resultado incierto, sin llamadas reales a Meta.
- El diseño documenta sus límites: una transacción local no incluye el servicio de Meta y la outbox **no garantiza por sí sola entrega exactamente una vez**.

**Relación entre las tareas:** diseñar WA-02 junto con los estados y la recuperación de WA-01. La deduplicación de entrada y la outbox resuelven problemas distintos; ninguna reemplaza a la otra.

## [ ] WA-03 — Mensajes entrantes sin número de teléfono

**Prioridad:** mejora futura, fuera del alcance prioritario actual.

**Pendiente:** evaluar cómo manejar mensajes de Meta que llegan sin número de teléfono y con otro identificador de usuario. Actualmente el acceso utiliza el teléfono del remitente; no sustituirlo por ese identificador ni asumir que estos mensajes ya están soportados.

## [x] AUTH-01 — Preservar los datos al migrar una cuenta existente a Google

**Estado:** completado en `feature/sec-01-auth-hardening` (`c61fbaf`). `AuthenticationService.AuthenticateWithGoogleAsync` copia todos los campos del documento origen dentro de `RunTransactionAsync` (preservando rol, `EmailVerificado` y `Nombre` si `displayName` llega vacío), rechaza cuentas inactivas y colisiones sin mutar el origen, valida `email_verified` en `VerifyGoogleTokenAsync` e invalida la caché de `PersonalService`. Verificado con pruebas aisladas en emulador y revisión independiente.

**Prioridad:** pospuesta por decisión del usuario; no implementar como parte del refactor de expiración de sesiones.

**Problema que resuelve:** en `Services/AuthenticationService.cs`, `AuthenticateWithGoogleAsync` elimina el documento anterior del empleado antes de guardar el documento con el UID de Google. Las operaciones no son atómicas: si falla el segundo guardado, el documento anterior ya fue eliminado. Es un riesgo observado en el código, no una pérdida reproducida ni una vulnerabilidad confirmada.

**Trabajo propuesto:**
- Definir qué campos y referencias deben conservarse al cambiar el identificador; no asumir que basta con copiar los campos actualmente seleccionados.
- Diseñar una transición atómica o recuperable dentro de Firestore, con validaciones de identidad y tratamiento explícito de documentos de destino existentes, conflictos y reintentos.
- No ejecutar llamadas a Firebase Authentication, Google ni emisión de auditoría dentro de un callback de transacción que pueda repetirse.
- Mantener permisos y estado del empleado, el rechazo de cuentas inactivas y los contratos públicos de autenticación. Revisar por separado la coherencia de auditoría ante resultados inciertos.

**Criterios de aceptación:**
- Pruebas aisladas con datos sintéticos cubren éxito, fallo antes del guardado, conflicto de destino y repetición/interrupción: nunca se pierden los datos originales ni se mezclan identidades.
- Se demuestra la conservación de los campos y referencias definidos, sin autenticación real ni eliminación de cuentas reales.
- La corrección tiene verificación independiente por afectar identidad y persistencia; su revisión y entrega se mantienen separadas de los refactors mecánicos.

## [x] AUTH-02 — Investigar posible duplicación concurrente de empleados con Google

**Estado:** completado en `feature/sec-01-auth-hardening` (`ec54b9a`). Resuelto mediante reserva determinística por email normalizado (`empleados_emails/{sha256(email_lower)}`) dentro de las transacciones de creación, migración y `RegisterUserAsync`, manteniendo compatibilidad retroactiva con legados sin documento de bloqueo. Verificado con pruebas de carrera simultánea y variantes de capitalización en emulador + revisión independiente.

**Prioridad:** pospuesta por decisión del usuario; continuar primero con Turnos. No hay corrección entregada ni autorización para desplegar cambios de seguridad sin verificar.

**Pendiente:** investigar si escrituras solapadas de identidades autenticadas, con UID distintos y el mismo correo exacto verificado, pueden aprovisionar empleados duplicados. Se observó una búsqueda fuera de la transacción, pero no se confirmó la causa raíz, prevalencia ni comportamiento de referencia. La revisión independiente agotó el tiempo; la regresión en emulador falló dos veces: primero por tiempo de espera de bloqueo y luego sin detalle suficiente de la aserción.

Preservar la migración, los roles y la auditoría existentes; investigar por separado diferencias de mayúsculas y minúsculas. Verificar la eventual corrección con un emulador descartable, sin autenticación real, y revisión independiente.

## [x] SEC-01 — Reemplazar las APIs obsoletas de carga de credenciales de Google

**Estado:** completado en `feature/sec-01-auth-hardening` (`cca256b`). Extraído `Security/GoogleCredentialLoader.cs` con `CredentialFactory.FromJson<ServiceAccountCredential>` / `CredentialFactory.FromFile<ServiceAccountCredential>`, validación explícita de tipo `service_account`, preservación de prioridad de fuentes y bypass de emuladores; 0 advertencias `CS0618` en `Program.cs`. Verificado con pruebas sintéticas (`GoogleCredentialLoaderTests`) y revisión independiente.

**Prioridad:** pospuesta por decisión del usuario; terminar primero las refactorizaciones.

**Problema que resuelve:** cuatro llamadas a `GoogleCredential.FromJson` y `GoogleCredential.FromFile` en `Program.cs` generan advertencias `CS0618`. La biblioteca las depreca por un posible riesgo de seguridad al aceptar tipos de credencial inesperados; esto no demuestra por sí solo una vulnerabilidad en la aplicación.

**Componentes que revisar:** inicialización de `FirestoreDb` y `FirebaseApp` en `Program.cs`. La versión resuelta `Google.Apis.Auth` 1.72.0 ya dispone de `CredentialFactory`; no se propone actualizar dependencias.

**Decisión pendiente antes de implementar:** confirmar si el JSON explícito de `FIREBASE_CREDENTIALS` y el archivo de desarrollo `Utils/loginmvc.json` son de tipo `service_account`. Confirmar únicamente el tipo, sin copiar claves ni contenido secreto. Si se usa otro tipo, definir su compatibilidad antes de restringirlo.

**Trabajo propuesto:**
- Reemplazar las cuatro llamadas obsoletas por `CredentialFactory.FromJson` / `CredentialFactory.FromFile` con un tipo esperado explícito y previamente confirmado.
- No tomar el tipo del propio JSON como política de aceptación: eso puede silenciar la advertencia sin resolver el motivo de seguridad.
- Preservar la selección actual: JSON configurado; en su ausencia, archivo existente en desarrollo; en los demás casos, `GoogleCredential.GetApplicationDefault()`.
- Mantener intactos el bypass de emuladores, las credenciales predeterminadas de Google y las diferencias de inicialización y manejo de errores entre ambos consumidores.
- No modificar rutas, permisos ni formatos de configuración, ni registrar credenciales o tokens.

**Criterios de aceptación:**
- Desaparecen las cuatro advertencias de estas llamadas sin suprimir `CS0618`.
- Pruebas aisladas con credenciales sintéticas válidas cubren la carga desde JSON y archivo, el rechazo de tipos incompatibles y entradas inválidas; no usan secretos ni realizan llamadas reales a Google.
- Se verifica la prioridad de fuentes, el fallback a credenciales predeterminadas y el bypass de emuladores sin autenticar contra servicios reales.
- La corrección recibe verificación independiente por afectar la carga de credenciales; cualquier revisión RDD aplicable se limita a su propia unidad de cambio.

## [x] PAG-01 — Paginación por cursores en Turnos, Auditoría y Lavados

**Prioridad:** pospuesta para evaluación tras concluir el módulo actual; constituye una tarea de análisis y diseño preliminar que **no autoriza la implementación ni migración futura automática**.

**Alcance y delimitación:**
- **Kardex:** no forma parte de este pendiente futuro porque pertenece al trabajo en curso del módulo actual de insumos, donde la paginación por cursores se adopta de entrada.
- **Auditoría y Lavados:** módulos existentes en el sistema que se evaluarán para una eventual migración de paginación hacia cursores en Firestore.
- **Turnos:** módulo futuro aún no implementado; se contempla únicamente como pauta de diseño anticipado para cuando se desarrolle, acorde a sus consultas concretas (previsiblemente ordenadas por fecha y hora).

**Problema que aborda:**
Los historiales y registros operativos crecen continuamente. La paginación tradicional mediante desplazamiento (offset) o la recuperación de listas completas degrada el rendimiento, eleva el consumo de lecturas en Firestore y genera inconsistencias ante inserciones o modificaciones en tiempo real. No obstante, migrar o diseñar con cursores exige adaptar la navegación, las consultas y los índices compuestos.

**Aspectos técnicos que analizar:**
- **Filtros y consultas reales:** relevar los filtros vigentes en las vistas de Auditoría y Lavados (estados, rangos de fechas, clientes, usuarios) y su compatibilidad con las reglas de Firestore (desigualdades limitadas a un campo y necesidad de ordenar por dicho campo primero).
- **Orden estable y desempates:** definir criterios deterministas de ordenamiento (ej. marca temporal descendente combinada con el ID del documento como desempate) para que la navegación no salte ni duplique registros ante marcas de tiempo idénticas.
- **Conteo total frente a navegación relativa:** evaluar si la interfaz realmente requiere conocer el total absoluto de registros/páginas o si es suficiente una navegación relativa (siguiente/anterior con cursor), sopesando el costo y latencia de consultas de agregación (`Count()`) en Firestore.
- **Costos e índices compuestos:** proyectar los índices requeridos para cada combinación prevista de filtro y orden, evitando combinaciones excesivas que encarezcan el almacenamiento o superen límites de Firestore.
- **Cambios concurrentes:** documentar la tolerancia y el comportamiento observado ante inserciones, actualizaciones o bajas ocurridas mientras un usuario recorre páginas.
- **Sin predefinir detalles no resueltos:** no fijar de antemano contratos de API, tokens opacos o formatos definitivos de respuesta sin haber validado las consultas concretas y las necesidades de cada vista.

**Criterios de aceptación:**
- El análisis genera un documento técnico comparativo para Auditoría y Lavados que define la viabilidad, índices requeridos, costos operativos y la estrategia de cursores (fecha + ID).
- Se documenta la decisión sobre conteo total y su impacto en la experiencia de usuario y cuota.
- Se establecen directrices de diseño para el futuro módulo de Turnos según sus consultas previstas.
- El alcance se restringe estrictamente a la investigación y diseño técnico; cualquier implementación o migración requerirá aprobación y especificación independiente previa.
