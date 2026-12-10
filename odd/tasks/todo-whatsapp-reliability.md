# Confiabilidad de WhatsApp y análisis de paginación
Objetivo: relevar la situación, analizar PAG-01 y diseñar e implementar WA-01 y WA-02 sin ampliar el alcance aprobado.
Rama: feature/todo-whatsapp-reliability. Entrega: ask-on-risk; commits locales separados por unidad de trabajo, sin publicación. Runner: Firebase.Tests/run-isolated.ps1 validado por el padre desde directorio de trabajo aislado en temp del sistema; ver L6.

## Specs

### S1 — Solicitud y aprobación
Solicitud original: "armame un plan de trabajo, proponmelo y despues de mi aurorizacion, comenza a trabajar. me gustaria llevar a cabo las cosas del @TODO.md .Como lo ves?"

Aprobación: "Etapas 1 a 5 — recomendado"; descripción: "Relevar, analizar paginación y diseñar/completar WA-01 y WA-02. Mantener los otros cuatro pendientes pospuestos."

Las etapas aprobadas son inventario y línea de base; análisis de PAG-01; diseño conjunto de WA-01 y WA-02; implementación completa de WA-01; implementación completa de WA-02. PAG-01 no autoriza implementación ni migración. AUTH-01, AUTH-02, SEC-01 y WA-03 quedan pospuestos. No agregar funcionalidades no solicitadas.

Las afirmaciones históricas de TODO.md deben validarse: ya existe una inbox parcial y una outbox de Turnos; Turnos podría no ser un módulo futuro. No interpretar esas afirmaciones como estado actual comprobado sin inventario.

### S2 — WA-01 (texto literal de TODO.md)

## [ ] WA-01 — Recepción durable y deduplicación de mensajes entrantes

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

### S3 — WA-02 (texto literal de TODO.md)

## [ ] WA-02 — Cambios de negocio consistentes y respuestas pendientes mediante outbox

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

### S4 — PAG-01 (texto literal de TODO.md)

## [ ] PAG-01 — Análisis de paginación por cursores en Auditoría, Lavados y diseño para Turnos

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

### S5 — Políticas aprobadas para WA-01 y WA-02

- Retención: "Contenido 7 días; marcadores 90 días". Descripción: "Recomendado: minimizar contenido personal y conservar identificadores mínimos para deduplicar. Pendientes o inciertos se revisan antes de purgar."
- Orden: "Pausar hasta resolver — recomendado". Descripción: "No reenviar automáticamente ni procesar más mensajes de esa conversación; las demás siguen funcionando."
- Resolución: "Administrador mediante procedimiento documentado". Descripción: "Recomendado: revisar evidencia y registrar la resolución; cualquier reenvío requiere autorización explícita y no repite el negocio."

Esta aprobación define la política de diseño; **no autoriza eliminar datos existentes**. Reintentos acotados, backoff y guía operativa son decisiones técnicas del agente.

## Tasks

| ID | Specs | Ruta | Estado | Trabajo | Commit |
|---|---|---|---|---|---|
| T1 | S1–S4 | writer | done | Inventario de brechas y línea de base; validar supuestos históricos y configuración del emulador. | pending |
| T2 | S1, S4 | writer | done | Analizar PAG-01 únicamente; sin implementación ni migración. | pending |
| T3 | S1–S3, S5 | writer | done | Diseño preliminar conjunto; políticas aprobadas. | pending |
| T4 | S1–S3, S5 | writer | in_progress | Implementar WA-01 por unidades; activación tras T5. | pending |
| T5 | S1–S3, S5 | writer | pending | Implementar WA-02 por familias antes de activación. | pending |
| T6 | S1–S4 | writer | pending | Verificación final y conciliación del backlog, manteniendo los pendientes pospuestos. | pending |

**Secuencia de unidades:** cada una incluye comportamiento, pruebas deterministas y documentación pertinente; superficies y verificaciones requieren autorización específica del padre.

1. **T4.1 — almacén y cola interna:** registro durable por cuenta/mensaje, secuencia, claim/fencing y recuperación; pruebas de emulador para duplicados, concurrencia, orden y reinicio. Sin conectar webhook, host ni flujo legado. Superficies candidatas exactas: `Services/WhatsAppWebhookInbox.cs`, `Services/WhatsAppSenderLease.cs`, `Firebase.Tests/Integration/WhatsAppWebhookInboxIntegrationTests.cs`, `Firebase.Tests/Integration/WhatsAppSenderLeaseIntegrationTests.cs`, `odd/tasks/todo-whatsapp-reliability.md`; requieren autorización separada. Sin imponer abstracciones nuevas.
2. **T4.2 — procesamiento interno seguro:** cabeza/lease y resultado durable, recuperación y pausa por conversación; pruebas de workers concurrentes, vencimiento y errores, sin activar handler legado.
3. **T5.1 — outbox y sesión:** intención transaccional, estado incierto, reintentos acotados y transición de sesión compatible; pruebas de conflictos, reinicio e incertidumbre y procedimiento de administrador conforme S5.
4. **T5.2 — registro y edición de cliente:** composición negocio/sesión/evento/outbox, pruebas de emulador y contratos previos.
5. **T5.3 — vehículos:** alta, vínculo/reclamo, desvínculo, edición y rotación con identidad, concurrencia y regresiones.
6. **T5.4 — Turnos y demás rutas soportadas:** reserva, cancelación, oferta y demás rutas del bot con invariantes y pruebas por familia; inventariar cobertura antes de activar.
7. **T4.3 — integración y activación:** solo tras T4.1–T4.2 y T5.1–T5.4, conectar webhook y worker seguros; probar HTTP firmado, fallo de guardado, duplicados, reinicios, aislamiento entre conversaciones y transporte controlado sin Meta real; documentar operación y retención S5.

T4 y T5 se intercalan: T4.3 depende de implementación completa de T5, pero T5 no se declara cumplido hasta integración final. Ninguna unidad aislada certifica WA-01/WA-02; cerrar T4/T5 solo tras integración y criterios S2/S3 completos. S5 no autoriza purgas actuales ni efectos productivos.

Estimación provisional: más de 400 líneas entre diseño, implementación y pruebas; siete unidades revisables, tamaño real por determinar. Commits locales por unidad sujetos al padre; sin publicación.

## Log

L1. Solicitud original: "armame un plan de trabajo, proponmelo y despues de mi aurorizacion, comenza a trabajar. me gustaria llevar a cabo las cosas del @TODO.md .Como lo ves?"

L2. Aprobación: "Etapas 1 a 5 — recomendado"; "Relevar, analizar paginación y diseñar/completar WA-01 y WA-02. Mantener los otros cuatro pendientes pospuestos."

L3. Evidencia inicial aportada: main limpio y adelantado por 2 commits, preservado en la rama; existe una inbox parcial; todavía no se ejecutaron pruebas para esta iniciativa. El estado actual de la rama se comprobó limpio; los demás datos requieren validación durante el inventario.

L4. Inventario inicial T1 **incompleto; no validar aún** (S1–S4): el documento era preexistente y no rastreado; no se modificó código. No se verificaron todas las escrituras ni las pruebas de integración; los siguientes estados son hallazgos provisionales, no certificación de criterios.

| Criterio | Estado | Evidencia y brecha |
|---|---|---|
| WA-01 duplicados simultáneos y efectos | Parcial | `WhatsAppWebhookInbox.Register/Claim/Complete` usa transacciones y fencing, pero `Controllers/WhatsAppWebhookController.cs` ejecuta el flujo directamente en la petición; no integra inbox. La clave actual es solo ID, sin delimitación por cuenta. |
| WA-01 reinicio tras guardar; fallo de guardado no 200 | Parcial | `WhatsAppInboxBatchAdapter` registra antes de retornar en un adaptador aislado, no conectado al controlador; el lote no es atómico y su identidad de payload es JSON exacto. No hay prueba de extremo a extremo del webhook durable. |
| WA-01 recuperación y orden por conversación | Parcial | `WhatsAppInboxProcessor` recupera reclamos vencidos con token/generación, pero declara expresamente no serializar por teléfono ni garantizar efectos únicos; no está registrado en producción. Falta política de orden, fallo y reintentos acotados. |
| WA-01 diagnóstico privado | Parcial | Controlador correlaciona con hash de ID y registra tipos/clasificaciones; el historial `odd/tasks/whatsapp-error-observability.md` registra verificación anterior sin Meta real. No hay diagnóstico integrado de recepción y procesamiento durable ni política de retención del payload personal. |
| WA-02 atomicidad negocio/sesión/evento/outbox | Faltante | Los flujos invocan escrituras y envíos separados; no se identificó transacción conjunta general para WhatsApp. |
| WA-02 reanudar envío sin repetir negocio y reinicio | Parcial | Existe outbox de Turnos (`Services/TurnoOutboxPersistence.cs`, `Services/TurnoWhatsAppOutboxDispatcher.cs`), no demostrada como outbox general del bot. |
| WA-02 conflictos, envío y aceptación incierta; límite exactamente una vez | Parcial | `WhatsAppOperationException` y pruebas de servicio previas clasifican errores; falta prueba integrada de transacción/outbox y resultado incierto. Una outbox local no incluye Meta ni garantiza entrega exactamente una vez. |

**Supuestos PAG:** Turnos ya existe: `Controllers/TurnosController.cs` y `Services/TurnoConsultaService.cs`; la consulta de próximos usa `InicioUtc` y `Limit(11)`, mientras la consulta general obtiene la colección ordenada. `Services/AuditQueryService.cs` unifica, filtra y ordena en memoria con varios órdenes, no solamente fecha; `Services/LavadoService.cs:1583` aplica algunos filtros Firestore y otros en memoria. Kardex sigue fuera de PAG; T2 debe validar consultas, índices, conteos y necesidades reales sin migrar. El carácter futuro de Turnos en S4 es histórico, no un prerrequisito actual.

**Componentes y límites candidatos:** reutilizar tras revisión `WhatsAppWebhookInbox`, `WhatsAppInboxBatchAdapter`, `WhatsAppInboxProcessor`, `WhatsAppSenderLease`, transiciones versionadas de `WhatsAppSessionService`, y patrones de outbox de Turnos; ninguno demuestra por sí solo el contrato completo. En registro existen `GuardarClienteConVehiculos` y `CrearClienteYVincular` (`WhatsAppFlowService.Registro.cs:366,453`); edición escribe `ActualizarCliente` (`EdicionCliente.cs:87,322`); vehículos escriben alta/vínculo/reclamo/rotación (`Vehiculo.cs:686,997-998,1101`) y desvinculación/edición (`GestionVehiculos.cs:408,472,522`). Cada operación y su avance de sesión, resultado de evento e intención de respuesta requiere delimitarse conjuntamente cuando corresponda, respetando invariantes transaccionales existentes. Turnos y escrituras indirectas aún requieren inventario completo.

**Superficies candidatas, no autorización:** T3: este documento y diseño a definir por el padre; T4: controlador, `Services/WhatsAppWebhookInbox.cs`, `Services/WhatsAppInboxBatchAdapter.cs`, `Services/WhatsAppInboxProcessor.cs`, `Services/WhatsAppSenderLease.cs`, registro en `Program.cs` y pruebas correspondientes; T5: parciales `Services/WhatsAppFlowService*.cs`, `Services/WhatsAppSessionService.cs`, servicios de cliente/vehículo/Turnos afectados, persistencia/dispatcher outbox y pruebas correspondientes. La lista es provisional hasta completar call sites y diseño. Descomponer T4/T5 por recepción/reclamo/orden y por familias de operaciones/outbox si el diseño confirma unidades revisables, sin entregar garantías parciales como completas.

**Línea de base limitada:** `dotnet test Firebase.Tests/Firebase.Tests.csproj --no-build --no-restore --filter FullyQualifiedName~WhatsAppInboxProcessorTests`: 5 aprobadas, 0 fallidas, 0 omitidas, duración de prueba 130 ms, salida correcta; `dotnet test Firebase.Tests/Firebase.Tests.csproj --no-build --no-restore --filter FullyQualifiedName~WhatsAppInboxBatchAdapterTests`: 5/5, 0 omitidas, 33 ms, salida correcta. Ambas salidas son de binarios existentes: no prueban correspondencia con el código actual. Las pruebas inspeccionadas usan dobles: ejercitan reclamo/duplicado/fallo ambiguo y validación del lote, no Firestore real ni integración de producción. No se ejecutó emulador: `Firebase.Tests/run-isolated.ps1` requiere Java/JAR y módulo Auth locales y puertos 8190/9199 libres, inicia procesos y puede producir archivos en el árbol; falta verificar aislamiento de artefactos antes de ejecutarlo. Sin pruebas de integración ni comprobación de frescura de binarios, la línea de base permanece incompleta. No se accedió a credenciales ni servicios remotos.

**Decisiones para diseño:** retención/protección de eventos, orden y recuperación por conversación, límites de reintento y resolución operativa de aceptación incierta; no se fijan políticas por inventario. Siguiente paso: completar T1 y validar el runner aislado antes de T2/T3.

L5. Diagnóstico acotado T1 (S1–S4; sigue `in_progress`, sujeto a aceptación): se leyó el runner y `Firebase.Tests/Helpers/firebase-auth-emulator.cjs`. El runner acepta `-Port` (solo 8190), `-JavaPath`, `-EmulatorJar`, `-TestFilter` y `-AdditionalArguments`; fuerza Auth 9199, loopback y proyectos demo, restaura variables y detiene solo los procesos que inició. Java, JAR, módulo Auth y Node existen; 8190/9199 estaban libres. `powershell` existe, `pwsh` no. No se ejecutó: el JAR puede escribir `firestore-debug.log` en el directorio de trabajo y ya existe un `firestore-debug.log` ignorado anterior a esta sesión; no es seguro asumir que se puede sobrescribir. `firebase-debug.log` también está ignorado, pero no se observó preexistente; no se verificó qué otros archivos generaría el JAR. El script no permite configurar su directorio de trabajo, por lo que no se acreditó aislamiento completo de artefactos. Prueba propuesta, no ejecutada: aislar el directorio de trabajo y variables temporales en temp del sistema sin modificar el runner, verificar antes su comportamiento y usar `-TestFilter FullyQualifiedName~WhatsAppWebhookInboxIntegrationTests -AdditionalArguments @('--no-build','--no-restore')`; confirmar que ningún proceso escriba archivos ajenos antes de ejecutarla. No hubo integración Firestore ni llamadas a Firebase/Meta reales.

**Código actual:** `dotnet build Firebase.Tests/Firebase.Tests.csproj --no-restore --verbosity minimal` — exit 0, 477 advertencias, 0 errores, 26.84 s; salida completa truncada por herramienta (log temporal `C:\Users\Andre\AppData\Local\Temp\gpsGTfOV\gaLvyWmI\pi-bash-d55e9745aac42a07.log`). `dotnet test Firebase.Tests/Firebase.Tests.csproj --no-build --no-restore --filter "FullyQualifiedName~WhatsAppInboxProcessorTests|FullyQualifiedName~WhatsAppInboxBatchAdapterTests"` — exit 0, 10 aprobadas, 0 fallidas, 0 omitidas, 80 ms duración informada por pruebas; tiempo de proceso no registrado. Estos dobles ahora usan el binario recién compilado, pero no prueban integración. La primera comprobación de prerrequisitos PowerShell falló por expansión incorrecta de variables (exit 1); se corrigió y la segunda mostró los resultados anteriores. No se agregaron pruebas: inventario documental, sin cambio de comportamiento.

**Mapa adicional de escrituras indirectas:** registro y alta de vehículo (`WhatsAppFlowService.Registro.cs:366,453`, `WhatsAppFlowService.Vehiculo.cs:686`) → `ClienteService.cs:189-218,240-390`: cliente, vehículo, guardas de patente y propuestas de catálogo, en transacción; listas de auditoría se generan en memoria. Edición de cliente → `ClienteService.cs:394` sobrescribe cliente; vínculo/reclamo y desvínculo → `VehiculoService.cs:407-483` transaccionan vehículo y lista de cliente; edición modelo/color → `:537` actualización directa; rotación → `:546` transacción de hash con validación de titular. Avance y datos temporales de sesión se escriben aparte salvo transacciones específicas de Turnos; mensajes siguen separados.

Turnos: `WhatsAppFlowService.Turnos.cs:406-440,492-501` → `TurnoWhatsAppBookingAdapter.cs` → `TurnoService.cs:308-428`: reserva transaccional, cupón consumido si aplica, sesión autorizada, turno, marcador idempotente y lock; respuesta posterior por Meta fuera de transacción. Cancelación `WhatsAppFlowService.Menu.cs:172` → `TurnoService.cs:616-693`: sesión, cupón condicionado, cascada, turno y lock en transacción. Respuesta a oferta `WhatsAppFlowService.Turnos.cs:83-94` → `TurnoOfertaPersistence.cs:493-741`: consume capacidad de sesión, modifica oferta/cascada, claim y ledger; aceptación también modifica turno, receipt y lock. Respuesta Meta posterior; oferta saliente tiene outbox específica (`TurnoOfertaPersistence.cs:375-383`), no una outbox general de respuestas. Las transiciones y recuperación posteriores requieren examen de invariantes al diseñar: este mapa no demuestra atomicidad evento/outbox ni cubre comportamiento dinámico de integración.

**Decisiones:** corresponde al dueño humano fijar plazos y acceso/retención de datos personales y el procedimiento operativo ante aceptación incierta, así como tolerancias de negocio para demora/orden y comunicación; el agente debe proponer e implementar mecanismos técnicos compatibles (fencing, clasificación, límites y pruebas), sin pedir decisiones de implementación rutinarias. S4 permanece análisis T2 sin migración; S2/S3 no están satisfechos por estos hallazgos. Próxima unidad estrecha propuesta: solo documentación de T1 y prueba aislada del runner sobre `Firebase.Tests/run-isolated.ps1`, `Firebase.Tests/Helpers/firebase-auth-emulator.cjs` y `Firebase.Tests/Integration/WhatsAppWebhookInboxIntegrationTests.cs` en lectura, con salida runtime exclusivamente en temp; luego T2 documento de análisis y T3 documento de diseño, superficies exactas sujetas a autorización del padre.

L6. Cierre T1 aceptado por el padre **solo como inventario y línea de base**, con límites de L4–L5; no significa cumplimiento de WA-01/WA-02 (S2/S3). Código actual: build exit 0, 477 advertencias y 0 errores en 26.84 s; pruebas unitarias enfocadas 10/10 y ejecución adicional del padre de Processor 5/5. El padre resolvió el aislamiento invocando `run-isolated.ps1` por ruta absoluta desde un directorio único en temp del sistema, con `Set-Location` y `[Environment]::CurrentDirectory` allí. Trabajo en segundo plano exit 0 tras 41 s: `WhatsAppWebhookInboxIntegrationTests` 6/6 aprobadas, 0 fallidas, 0 omitidas, 13 s de pruebas. El log contiene advertencias de múltiples proyectos demo pese a `single_project_mode=false` y una advertencia de conexión restablecida; no fueron fallas. No se afirma limpieza silenciosa. Log completo: `C:/Users/Andre/AppData/Local/Temp/gpsGTfOV/gentle-jobs-PYkZL8/job-1.log`. Estas pruebas no demuestran las garantías completas de WA ni integración durable de producción.

T2 (S1, S4) en curso hasta lectura y aceptación del padre: `Documentacion/Analisis-Paginacion-Cursores.md` compara consultas reales, índices, costos y navegación; no autoriza implementación ni migración. Turnos ya existe y Firestore admite múltiples campos de rango: las afirmaciones históricas contrarias de S4 no describen el estado actual. T3 sigue pendiente.


L7. El padre acepta T2 (S1, S4) como análisis preliminar: costos y concurrencia no medidos; índices candidatos, no comprobados como desplegados. No autoriza migración. T3 pasa a `in_progress`; permanece abierto por las decisiones de producto de L8.

L8. Diseño conjunto preliminar T3 (S1–S3; políticas resueltas posteriormente en S5 y L9). **No activar una cola durable que invoque y reintente el flujo legado:** sus escrituras y envíos separados pueden haber ocurrido antes de una caída. Los cortes siguientes son etapas de implementación futuras, no garantías parciales que puedan declararse WA completo. No se autorizan cambios de código ni despliegue por esta propuesta.

**Recepción y orden.** Conservar HMAC sobre bytes originales, límite de cuerpo y validación completa del sobre del controlador. Derivar cuenta/número receptor validado del sobre más `messages[].id` para identidad estable; normalizar emisor de forma compatible con sesión y delimitarlo por cuenta. Guardar los datos mínimos necesarios para procesar, identidad de evento, estado y posición por conversación antes del 200. Un duplicado idéntico no agrega posición ni efecto; conflicto de contenido o registro corrupto se rechaza y alerta sin exponer datos. La identidad JSON exacta actual del adaptador depende de espacios: definir y probar comparación semántica segura, preservando detección de colisiones y sin aceptar alteraciones relevantes. Otros eventos no tienen necesariamente ID de mensaje: conservar el tratamiento actual de estados sin efectos de negocio y definir explícitamente su política, no deduplicarlos con ese ID.

El registro de cada mensaje y asignación de secuencia de aceptación por conversación deben ser una transacción única: contador de conversación + creación de inbox, con deduplicación comprobada dentro de la misma transacción. El lote actual no es atómico: validar todo primero; si falla una escritura, responder no 200 y permitir reentrega segura de los ya guardados, sin afirmar atomicidad del lote. El orden propuesto es el de aceptación serializada por Firestore, no el orden real de envío de Meta: mensajes que llegan tarde pueden quedar después. La política de pausa y continuidad de otras conversaciones se resolvió en S5; el orden de aceptación no prueba el orden real de envío. Procesador alojado fuera de HTTP reclama únicamente la cabeza pendiente y el lease de conversación en una transacción, con token y generación; no avanzar a la siguiente hasta resolver la cabeza según política. Una caída antes del efecto permite reclamar tras vencimiento; un worker anterior no puede confirmar efectos porque la transacción de negocio vuelve a leer y verificar cabeza, token y generación. Los relojes de aplicación y expiración actuales no garantizan exclusividad temporal ni cercan efectos externos: usar conflicto transaccional/generación para seguridad y reloj solo para recuperación, con límites de skew y pruebas. No procesar mensajes posteriores mientras el resultado de negocio de la cabeza sea incierto: consultar el resultado durable, no repetir a ciegas.

**Unidad transaccional de negocio.** Separar preparación/lecturas de la decisión y la mutación; en el commit Firestore leer primero evento, cabeza/lease, sesión y documentos requeridos; comprobar identidad, revisión/incarnación y estado; escribir una sola vez negocio, sesión, resultado terminal del evento, avance de cola e intención(es) de respuesta deterministas vinculadas al evento. Si falla el commit ninguno queda aplicado; tras respuesta de commit incierta releer resultado por ID antes de decidir si reintentar. La transacción puede reejecutarse: IDs estables generados antes, sin Meta ni efectos externos ni publicar resultados mutables hasta commit. Respuestas de solo conversación también requieren sesión/evento/outbox atómicos. Flujos no migrados deben permanecer deshabilitados para procesamiento durable, no caer al handler legado; asegurar una transición segura de despliegue antes de declarar completitud.

| Familia actual | Límite propuesto y condiciones que no se pueden debilitar |
|---|---|
| Registro / alta de vehículo: `WhatsAppFlowService.Registro.cs`, `.Vehiculo.cs` → `ClienteService.GuardarClienteConVehiculos` / `CrearClienteYVincular` | Enlistar en la transacción existente cliente, vehículos, guardas de patente, propuestas, sesión/evento/outbox. Reusar validación, normalización, unicidad, relectura transaccional, reclamación de huérfano y clave de asociación; preservar publicación de IDs y auditorías tras commit. No envolver una transacción ya comprometida en otra. |
| Edición de cliente: `WhatsAppFlowService.EdicionCliente.cs` → `ClienteService.ActualizarCliente` | Sustituir el overwrite independiente del camino durable por mutación transaccional que relea cliente y sesión, preserve validación/preferencias y evite sobrescribir cambios concurrentes; incluir evento y respuesta. Mantener contrato del resto de llamadores. |
| Propiedad de vehículo: `.Vehiculo.cs`, `.GestionVehiculos.cs` → `VehiculoService` | Enlistar vínculo/reclamo/desvínculo y rotación junto con sesión/evento/outbox; releer ambas partes, validar hash, estado, huérfano y titular, prohibición de desvincular titular con asociados, y mantener relaciones recíprocas. Edición de modelo/color actualmente directa: releer y verificar autorización en commit, no confiar en objeto leído antes. |
| Turnos: `.Turnos.cs`, `.Menu.cs` → `TurnoWhatsAppBookingAdapter`, `TurnoService`, `TurnoOfertaPersistence` | Extender las transacciones de reserva, cancelación y respuesta de oferta para incluir resultado inbox/outbox sin perder sesión autorizada, marcador idempotente, lock, capacidad, cupón, claim/ledger y receipt correspondientes. Reusar outbox de oferta solo para su finalidad; la respuesta al mensaje es intención distinta. Revisar todas las rutas y límites Firestore antes de prometer composición. |

Estrategia compartida: extraer de cada servicio el núcleo que recibe la transacción del llamador, con las mismas validaciones y orden de lecturas/escrituras; los métodos públicos actuales siguen abriendo su transacción y reutilizan ese núcleo. Las transiciones aisladas de `WhatsAppSessionService` también abren transacciones propias: necesitan variante participativa con todas sus comprobaciones de teléfono, cliente, estado, selección, incarnación y revisión; no sustituirlas por un `Set` genérico. Verificar call sites y preservar comportamiento de web/otros llamadores con pruebas diferenciales. Si límites de tamaño/lecturas o invariantes impiden una sola transacción, detener esa familia y rediseñar antes de habilitarla; no fingir atomicidad mediante transacciones anidadas.

**Salida y operación.** Reusar el patrón de `TurnoOutboxPersistence`/`TurnoWhatsAppOutboxDispatcher`, no su contrato estrecho `Offer/Booking` ni suponer que ya es una outbox general: clave estable por evento y respuesta, destinatario/contenido protegidos, claim con generación y transición durable a incierto antes de llamar Meta fuera de la transacción. Al confirmar aceptación marcar completada; aceptación no equivale a entrega. Antes de envío, falla inequívocamente temporal puede reintentarse con backoff y límite; error permanente, credenciales o agotamiento pasa a fallido y alerta. Tras inicio de envío, timeout, desconexión, caída o resultado que no pruebe no aceptación queda desconocido, sin reenvío automático ni fallback de botones a texto que pueda duplicar. En particular el dispatcher de oferta actual tiene fallback botones→texto y no debe reutilizarse sin evaluar esa semántica. Una caída tras marcar incierto pero antes de enviar también queda incierta conservadoramente. Si `BeginSend` o finalización tienen resultado incierto, releer estado; nunca liberar por suposición.

Registrar métricas/diagnóstico de pendiente, reclamado, fallido e incierto con correlación no sensible, tipo/clasificación y edad, sin payload, teléfono, claves ni contenido en logs. Usar mecanismos operativos existentes y acceso restringido, sin diseñar panel amplio ni infraestructura nueva. Resolución humana propuesta: identificar intención y estado, comprobar evidencia de Meta disponible y situación de negocio por canal autorizado; registrar decisión trazable de marcar resuelta, reintentar solo salida bajo autorización explícita con riesgo de duplicado, o contactar manualmente. Nunca repetir transacción de negocio; si no hay evidencia, no afirmar entrega. Si una respuesta incierta bloquea conversación, alertar por antigüedad y escalar; la resolución corresponde al administrador conforme S5. Una outbox local no garantiza exactamente una vez con Meta.

**Decisiones planteadas en el diseño inicial (histórico; resueltas por S5 y L9).**
1. ¿Qué retención y acceso se autorizan para payload personal, contenido saliente y marcadores de deduplicación? Recomendar minimizar/cifrar o proteger según mecanismos disponibles, acceso por mínimo privilegio y purgar contenido antes que marcadores, conservando estos al menos durante la ventana acordada de reentrega; opciones: plazos cortos con menor recuperación, plazos más largos con mayor exposición. El responsable debe fijar días concretos, ventana y roles; no se inventan cifras.
2. ¿Qué orden y disponibilidad se toleran cuando hay mensajes retrasados o una salida desconocida? Recomendar FIFO por aceptación y bloquear respuestas posteriores de la misma conversación hasta resolución; opciones: desbloqueo manual tras revisión o continuar aceptando riesgo explícito de mensajes fuera de orden. Acordar además tolerancia de demora y comunicación al cliente; no prometer orden de envío Meta no observado.
3. ¿Quién resuelve una salida incierta y qué puede hacer? Recomendar responsable designado con evidencia y registro, sin reenvío automático; opciones: marcar resuelta tras comprobación, reenvío de salida autorizado con posible duplicado, o contacto manual. Definir responsables, plazo de escalamiento y autorización concreta. Estas opciones no cambian ni reejecutan negocio.

Los detalles técnicos de fencing, selección de backoff y límites acotados, claves internas, transacciones, métricas y pruebas corresponden al agente dentro de los límites aprobados; no son decisiones de producto. Retención, secuencia ante incertidumbre y operación quedaron resueltas en S5 y L9.

**Cortes y superficies candidatas exactas, sujetos a autorización separada.**
- Recepción y cola: `Controllers/WhatsAppWebhookController.cs`, `Services/WhatsAppWebhookInbox.cs`, `Services/WhatsAppInboxBatchAdapter.cs`, `Services/WhatsAppInboxProcessor.cs`, `Services/WhatsAppSenderLease.cs`, `Program.cs`; pruebas `Firebase.Tests/Integration/WhatsAppWebhookHttpTests.cs`, `Firebase.Tests/Integration/WhatsAppWebhookInboxIntegrationTests.cs`, `Firebase.Tests/Integration/WhatsAppInboxProcessorIntegrationTests.cs`, `Firebase.Tests/Integration/WhatsAppSenderLeaseIntegrationTests.cs`, `Firebase.Tests/Services/WhatsAppInboxBatchAdapterTests.cs`, `Firebase.Tests/Services/WhatsAppInboxProcessorTests.cs`.
- Commit por familia: `Services/WhatsAppFlowService.cs`, `Services/WhatsAppFlowService.Registro.cs`, `Services/WhatsAppFlowService.EdicionCliente.cs`, `Services/WhatsAppFlowService.Vehiculo.cs`, `Services/WhatsAppFlowService.GestionVehiculos.cs`, `Services/WhatsAppFlowService.Turnos.cs`, `Services/WhatsAppFlowService.Menu.cs`, `Services/WhatsAppSessionService.cs`, `Services/ClienteService.cs`, `Services/VehiculoService.cs`, `Services/TurnoWhatsAppBookingAdapter.cs`, `Services/TurnoService.cs`, `Services/TurnoOfertaPersistence.cs`; pruebas `Firebase.Tests/Integration/WhatsAppVehicleFirestoreTests.cs`, `Firebase.Tests/Integration/WhatsAppSessionTransitionIntegrationTests.cs`, `Firebase.Tests/Integration/WhatsAppBookingFlowIntegrationTests.cs`, `Firebase.Tests/Integration/WhatsAppCancellationFlowIntegrationTests.cs`, `Firebase.Tests/Integration/TurnoOfertaRespuestaWhatsAppIntegrationTests.cs`, `Firebase.Tests/Services/WhatsAppFlowServiceTests.cs`.
- Salida: `Services/TurnoOutboxPersistence.cs`, `Services/TurnoWhatsAppOutboxDispatcher.cs`, `Services/MetaWhatsAppService.cs` como referencias candidatas a adaptar solo tras revisar contratos; pruebas `Firebase.Tests/Integration/TurnoOutboxPersistenceTests.cs`, `Firebase.Tests/Services/TurnoWhatsAppOutboxDispatcherTests.cs`, `Firebase.Tests/Services/MetaWhatsAppServiceTests.cs`. Nuevas superficies, modelos, índices o pruebas adicionales aún no están determinados ni autorizados; definirlos al descomponer y revisar todos los llamadores. No se prescribe alterar la outbox de Turnos si un componente específico resulta necesario.

**Pruebas de aceptación futuras, acotadas y sin Meta real.** Además de unitarias de clasificación, usar HTTP firmado y Firestore emulado aislado con dos workers y transporte Meta controlado; verificar documentos y efectos por interfaces de negocio, no solo mocks. (1) Dos entregas simultáneas de misma cuenta/ID, reenvío tras lote parcial, conflicto y cuentas distintas: una sola mutación y respuesta por evento, sin 200 cuando falla persistencia. (2) Matar/recrear worker tras recepción, tras claim y antes de commit: evento recuperable; reclamar vencido y correr worker viejo demuestra que generación impide commit obsoleto; dos mensajes del mismo emisor mantienen orden aceptado y no concurren. (3) Para registro, edición, cada operación de propiedad y reserva/cancelación/oferta, inducir conflicto y fallo transaccional, validar negocio/sesión/evento/outbox todos o ninguno, repetir entrega y preservar identidad/guardas/capacidad; cubrir rutas compartidas web previas. (4) Caída inmediatamente después de commit antes de enviar: intención sobrevive y se envía sin repetir negocio; fallos temporales conocidos se acotan y permanentes se detienen. (5) Transporte simula aceptación seguida de pérdida de respuesta, caída después de `BeginSend`, y caída después de aceptación antes de completar: estado incierto sin reenvío ciego, resolución operativa no reejecuta negocio. (6) Diagnóstico distingue estados sin payload ni datos personales; probar retención/acceso una vez decididos. Ninguna prueba con transporte simulado demuestra entrega real de Meta ni exactamente una vez.

**Riesgos altos 1/2/3/4.** 1: sí, pérdida o integridad de datos almacenados en cliente/vehículo/Turnos y recuperación; 2: sí, seguridad e identidad y protección de datos personales; 3: sí, contratos compartidos consumidos por web y otros servicios; 4: sí, concurrencia de workers, fencing y durabilidad, además de resultados de envío inciertos. T3 se cierra como diseño preliminar, no como implementación.

L9. Decisión humana S5, literal: Retención "Contenido 7 días; marcadores 90 días"; descripción "Recomendado: minimizar contenido personal y conservar identificadores mínimos para deduplicar. Pendientes o inciertos se revisan antes de purgar." Orden "Pausar hasta resolver — recomendado"; descripción "No reenviar automáticamente ni procesar más mensajes de esa conversación; las demás siguen funcionando." Resolución "Administrador mediante procedimiento documentado"; descripción "Recomendado: revisar evidencia y registrar la resolución; cualquier reenvío requiere autorización explícita y no repite el negocio." Aprobación de política, no eliminación de datos existentes. T3 pasa a `done` como diseño preliminar y T4 a `in_progress`; activación solo después de la integración completa. Reintentos, backoff y guía operativa son decisiones técnicas del agente.

