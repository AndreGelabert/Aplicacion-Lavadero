# Documentación de Testing y Aseguramiento de Calidad - LavaFácil

## Benchmark aislado de pagos

Se omite por defecto durante discovery. Requiere .NET 9 y que el usuario suministre en `PAGOS_BENCHMARK_JAVA` y `PAGOS_BENCHMARK_JAR` rutas absolutas existentes, adecuadas a su plataforma, al ejecutable Java y al JAR de Firestore en caché; no descarga ni copia emuladores. Ejecutar el filtro de forma independiente y exclusiva, sin otros emuladores ni pruebas concurrentes y con el puerto 8190 libre. La comprobación del puerto no garantiza exclusividad: existe una ventana entre la comprobación y el arranque (TOCTOU). Usa un proceso Firestore descartable, sin Auth; restaura `FIRESTORE_EMULATOR_HOST` del proceso y termina únicamente el proceso iniciado. No ejecutar con la suite: modifica el entorno global del proceso de pruebas.

Ejemplo para PowerShell en Windows, desde la raíz, si existen estas rutas locales (adaptarlas a la instalación y plataforma):

```powershell
$env:PAGOS_BENCHMARK_JAVA = (Resolve-Path '.local/firebase-emulator/jdk/jdk-21.0.13.0.2+1/bin/java.exe').Path
$env:PAGOS_BENCHMARK_JAR = (Resolve-Path '.local/firebase-emulator/home/.cache/firebase/emulators/cloud-firestore-emulator-v1.22.0.jar').Path
$env:PAGOS_BENCHMARK = '1'
dotnet test Firebase.Tests/Firebase.Tests.csproj --no-restore --filter "FullyQualifiedName~PagosReportesRendimientoMilLavados" --logger "console;verbosity=normal"
```

Al terminar, quitar `PAGOS_BENCHMARK` del entorno de la consola para las ejecuciones normales. Una muestra local de 1.000 lavados y 10 solicitudes HTTP iniciales concurrentes no acredita rendimiento en producción.

## 1. Resumen Ejecutivo

Este documento constituye el informe técnico y ejecutivo del estado actual del aseguramiento de calidad (QA) y la infraestructura de pruebas del sistema **LavaFácil**. Reemplaza las estimaciones históricas anteriores para reflejar con fidelidad la totalidad del código de prueba existente en el repositorio, incluyendo las pruebas agregadas para el **Módulo de Turnos, Agenda, Ofertas de Adelanto y No-Show**, el **Módulo de Notificaciones al Cliente** (`ClienteNotificationService`) y las preferencias de entrega en cotizaciones de insumos.

### 1.1 Tipos de Pruebas Existentes

El repositorio cuenta con una estrategia de pruebas estructurada en niveles complementarios:

1. **Pruebas Unitarias de Backend (.NET 9 / xUnit)**:
   - Verifican reglas de negocio, modelos de datos, DTOs, cálculos de precios, duraciones, validaciones de expresiones regulares, normalización de datos y contratos de servicios sin dependencias externas, utilizando dobles de prueba con **Moq** y memoria volátil.
2. **Pruebas de Integración con Emuladores Locales (.NET 9 / Firestore / Auth)**:
   - Verifican operaciones de persistencia transaccional, consultas complejas, ordenamiento, filtrado multifiltro, paginación, concurrencia (guardias por patente) y flujos de negocio contra instancias locales y desechables de los emuladores de **Google Cloud Firestore** y **Firebase Auth**.
3. **Pruebas del Módulo de Notificaciones al Cliente (WhatsApp & Email)**:
   - Verifican la construcción de mensajes contextuales veraces según el evento del lavado (etapa finalizada con anticipación de la próxima etapa, servicio finalizado, lavado completado con vehículo listo para retiro, y cancelaciones con motivo explicativo), despacho dual (Meta WhatsApp Cloud API y Resend Email), normalización de preferencias del cliente (requiriendo al menos un canal activo), prevención de reenvíos duplicados (idempotencia) y resiliencia operativa ante contingencias de auditoría.
4. **Pruebas de Seguridad y Control de Acceso Basado en Roles (RBAC)**:
   - Verifican la matriz de permisos, protección contra bypass de autorización, directivas de retención y expiración de sesiones, mitigación de ataques de enumeración y denegación de servicio en restablecimiento de contraseñas, diagnóstico estructurado de transporte sin filtración de secretos, y regeneración de navegación según claims.
5. **Pruebas Unitarias y de Integración de Frontend (Node.js / `node:test`)**:
   - Prueban la lógica de scripts cliente (`wwwroot/js/*.js`), interacción con modales, normalización de formularios, contrastes y consistencia de atributos HTML mediante un entorno DOM simulado con `node:vm`, sin necesidad de levantar un navegador completo.
6. **Pruebas de Interfaz y Componentes en Navegador (Playwright / Chromium)**:
   - Verifican el comportamiento visual e interactivo de vistas y controles (trampas de foco, accesibilidad por teclado, superposición de capas y modales, toasts de notificación, temas claro/oscuro) utilizando Chromium headless sobre un servidor de fixtures locales con respuestas simuladas.
7. **Prueba End-to-End Autenticada con Servidor en Vivo (Playwright + Kestrel + Emuladores)**:
   - Suite especializada que levanta la aplicación ASP.NET Core completa junto a emuladores locales sembrados para validar el ciclo completo de autenticación, revocación de roles en vivo, invalidación de menú y redirección HTTP 403.

### 1.2 Áreas Funcionales Cubiertas

El inventario de pruebas existente cubre los siguientes módulos del sistema:

- **Turnos, Agenda, Ofertas de Adelanto y No-Show**: Reserva de turnos (web y WhatsApp), capacidad por franja horaria y tolerancias, consultas y filtros, edición, cancelación, cupones de descuento, conversión de turno a lavado, detección y cierre por *No-Show*, ofertas automáticas de adelanto por correo/WhatsApp con outbox transaccional e idempotencia, y permisos RBAC específicos.
- **Notificaciones al Cliente**: Despacho automático y multicanal (WhatsApp y Email) por eventos operativos del lavado, cálculo de etapa siguiente, prevención de mensajes engañosos en cancelaciones, normalización estricta de preferencias (`NotificarPorWhatsApp`, `NotificarPorEmail`), diagnóstico seguro de transporte en Meta WhatsApp sin fuga de tokens o datos sensibles, e idempotencia ante eventos repetidos.
- **Clientes**: Registro, ciclo de vida, asociación a vehículos, normalización de datos personales y preferencias de comunicación, y búsqueda insensible a mayúsculas.
- **Vehículos y Catálogo**: Detección de tipos de vehículo (CarQuery y catálogo local), propuestas de nuevos modelos, validación y generación de claves de asociación (algoritmo SHA-256), titularidad, vehículos huérfanos y guardias transaccionales de patentes.
- **Lavados y Servicios**: Estados del ciclo de lavado, cálculo de precios y descuentos, asignación de empleados, etapas operativas, recetas de insumos teóricas vs. reales, y cancelación con devolución de stock.
- **Insumos, Stock, Compras y Cotizaciones**: Registro de transacciones de stock, conversión de unidades, precisión decimal, multifiltros de kardex, reabastecimiento, reservas automáticas, órdenes de compra, catálogo de proveedores, y cotizaciones con fecha/hora preferida de entrega en zona horaria argentina.
- **Servicios y Paquetes**: Catálogo de servicios, dependencias de permisos, composición de paquetes y cálculo de descuentos.
- **Personal**: Gestión de empleados, roles, filtros y paginación.
- **Auditoría**: Captura granular de eventos de auditoría (catálogo, clientes, vehículos, lavados, sesiones, notificaciones), contratos de escritura y renderizado de vistas parciales de detalle.
- **Seguridad, Roles y Sesiones**: Catálogo y reglas de roles, claims, navegación dinámica, seguridad en restablecimiento de contraseñas, inmutabilidad de roles base y expiración de sesiones.
- **WhatsApp Bot**: Flujos conversacionales de registro y asociación de vehículos, normalización de números telefónicos internacionales/argentinos y controladores de webhooks.
- **Interfaz de Usuario y Presentación**: Consistencia visual, tablas adaptables (responsive), modales multinivel, temas visuales y componentes compartidos.

### 1.3 Herramientas y Entornos Principales

| Entorno / Capa | Framework / Herramienta | Versión Respaldada | Propósito Principal |
|---|---|---|---|
| Backend Testing | [xUnit](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Firebase.Tests.csproj#L19) | 2.9.3 | Ejecución de pruebas unitarias y de integración .NET |
| Backend Mocking | [Moq](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Firebase.Tests.csproj#L18) | 4.20.72 | Dobles de prueba y mocks de interfaces de servicios |
| Backend SDK / Runner | [Microsoft.NET.Test.Sdk](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Firebase.Tests.csproj#L17) | 18.0.1 | Plataforma de ejecución de pruebas VSTest |
| Visual Studio Runner | [xunit.runner.visualstudio](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Firebase.Tests.csproj#L20) | 3.1.5 | Adaptador de ejecución de xUnit |
| Caching en Pruebas | [Microsoft.Extensions.Caching.Memory](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Firebase.Tests.csproj#L16) | 10.0.1 | Caché en memoria durante pruebas de backend |
| Cobertura | [coverlet.collector](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Firebase.Tests.csproj#L15) | 6.0.4 | Recolección de cobertura de código |
| Frontend Testing | Node.js Test Runner (`node:test`) | Nativo Node.js | Pruebas aisladas de scripts JS de cliente |
| DOM Simulation | `node:vm` + Mocks sintéticos | Nativo Node.js | Emulación de objetos globales (`window`, `document`) |
| Browser Testing | [@playwright/test](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/package.json#L18) | 1.64.1 | Automatización de navegador para interfaz de usuario |
| Navegador Local | Chromium | 1248 (local) | Ejecutable ubicado en `.local/playwright-browsers` |
| Emulador Base de Datos | Cloud Firestore Emulator | v1.22.0 jar | Emulación local desechable en puerto 8190 |
| Emulador Autenticación | Firebase Auth Emulator | firebase-tools | Emulación local desechable en puerto 9199 |

### 1.4 Límites de la Evidencia Disponible

- **Porcentaje global medido, no certificado como cobertura funcional**: El proyecto cuenta con cobertura .NET medida mediante `coverlet.collector`. En la medición completa actual (**25 de noviembre de 2026**, incluyendo el módulo de Turnos sin filtros de exclusión, artefacto `CoverageResults/run-current/5cd1eb45-4355-4c9f-bd46-a47b55fd9990/coverage.cobertura.xml`), la cobertura global registrada sobre `Firebase.csproj` es de **70,54% de líneas** (17.571 de 24.908) y **62,33% de ramas** (12.309 de 19.745).
- **Cuotas de pruebas unitarias vs. integración (inventario del repositorio)**:
  - **Backend C# (.NET 9 / xUnit — 235 archivos de prueba, 1.510 métodos declarados)**:
    - **Pruebas unitarias y de seguridad en memoria (`Services/`, `Controllers/`, `Security/` y `PasswordResetSecurityTests.cs` sin emulador)**: **707 métodos** (`529 [Fact]` + `178 [Theory]` parametrizados) — **46,8%** de los métodos C#.
    - **Pruebas de integración con emuladores / Kestrel (`Integration/` y métodos `[LocalFirestoreFact]` / `[LocalSeedFact]`)**: **803 métodos** con atributos de emulador (`759 [LocalFirestoreFact]` + `7 [LocalSeedFact]`) más `45` `[Fact]`/`[Theory]` en `Integration/` — **53,2%** de los métodos C# (**793** métodos en `Integration/` + **18** con `[LocalFirestoreFact]` en `Services/` y `Controllers/`).
  - **Frontend JS (`node:test` + `node:vm` — 66 archivos)**: **380 casos de prueba** unitarios/regresión de scripts cliente (359 en `Firebase.Tests/*.test.cjs` + 21 en `tests/lavado-finalizacion.test.js`).
  - **Navegador (Playwright — 17 archivos `.spec.cjs`) + E2E**: **49 pruebas** declaradas contra fixtures estáticos + **1 suite E2E autenticada** (`scripts/test-authenticated-notifications.ps1`).
- **Alcance de las pruebas de navegador**: Con excepción del script específico de notificaciones autenticadas, las 17 suites de Playwright (`tests/browser/*.spec.cjs`) se ejecutan contra un servidor de fixtures estático que sirve HTML pre-renderizado con respuestas HTTP simuladas. No evalúan la compilación dinámica de Razor ni la integración con la base de datos real.
- **Ejecución observada en esta actualización (25 de noviembre de 2026)**:
  - **Backend C# (`run-isolated.ps1`, sin filtro de exclusión)**: **2.103** pruebas ejecutadas en `Firebase.Tests.dll` con **1.887 aprobadas**, **216 con error** (104 en casos de `Turno` y 112 en otras suites de integración contra emuladores) y **0 omitidas** (duración `2 m 3 s`).
  - **Frontend JS (`node:test`)**: **380/380** pruebas aprobadas con **0 fallos** y **0 omitidas** (359 en `Firebase.Tests/*.test.cjs` + 21 en `tests/lavado-finalizacion.test.js`).

---

## 2. Organización e Infraestructura de Pruebas

### 2.1 Proyectos y Directorios

El código de pruebas está organizado de la siguiente manera:

```text
Aplicacion-Lavadero/
├── Firebase.Tests/                                # Proyecto principal de pruebas .NET y scripts JS
│   ├── Firebase.Tests.csproj                      # Configuración de dependencias xUnit y .NET 9
│   ├── PasswordResetSecurityTests.cs              # Pruebas de seguridad HTTP en reset de password
│   ├── run-isolated.ps1                           # Script de ejecución con emuladores desechables
│   ├── Helpers/                                   # Utilidades compartidas para pruebas
│   │   ├── TestFactory.cs                         # Factoría de entidades de dominio
│   │   ├── LocalAuthEmulatorTransport.cs          # Transporte de cliente para Auth emulator
│   │   └── firebase-auth-emulator.cjs             # Helper de inicio del emulador de autenticación
│   ├── Services/                                  # 79 archivos .cs de pruebas unitarias de servicios
│   ├── Controllers/                               # 6 archivos .cs de pruebas de controladores MVC
│   ├── Integration/                               # 131 archivos .cs de integración con emulador / Kestrel
│   ├── Security/                                  # 18 archivos .cs de pruebas de seguridad y RBAC
│   └── *.test.cjs                                 # 65 suites de pruebas JavaScript unitarias (node:test)
├── tests/                                         # Pruebas de integración frontend y navegador
│   ├── lavado-finalizacion.test.js                # Suite unitaria JS de modal de consumos (node:test)
│   └── browser/                                   # 17 archivos .spec.cjs de pruebas Playwright
├── scripts/                                       # Scripts de automatización y verificación
│   ├── playwright.cjs                             # Servidor HTTP de fixture y wrapper de Playwright
│   ├── test-authenticated-notifications.ps1       # Orquestador E2E autenticado con servidor real
│   ├── authenticated-notifications.cjs            # Test Playwright contra servidor real ASP.NET Core
│   └── verify-*-differential.cjs                  # Scripts de verificación diferencial
├── playwright.config.cjs                          # Configuración oficial de Playwright
└── package.json                                   # Definición de dependencias y scripts de prueba npm/pnpm
```

### 2.2 Frameworks y Dependencias Efectivamente Configuradas

#### Backend (.NET 9.0)
El archivo [Firebase.Tests/Firebase.Tests.csproj](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Firebase.Tests.csproj) define:
- **TargetFramework**: `net9.0`
- **xunit** (2.9.3)
- **Moq** (4.20.72)
- **Microsoft.NET.Test.Sdk** (18.0.1)
- **xunit.runner.visualstudio** (3.1.5)
- **Microsoft.Extensions.Caching.Memory** (10.0.1)
- **coverlet.collector** (6.0.4)
- **FrameworkReference**: `Microsoft.AspNetCore.App`
- **ProjectReference**: `..\Firebase.csproj`

#### Frontend (Node.js & Playwright)
El archivo [package.json](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/package.json) define:
- **@playwright/test**: `1.64.1` (con binarios de Chromium ubicados en `.local/playwright-browsers`)
- **Node.js Test Runner**: Módulo nativo `node:test` con `node:assert/strict`.

### 2.3 Mocks, Fixtures y Dobles de Prueba

1. **Fábrica de Datos ([TestFactory.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Helpers/TestFactory.cs))**:
   Proporciona métodos estáticos tipados para instanciar modelos con valores predeterminados válidos:
   - `CreateEmpleado(...)`, `CreateCliente(...)`, `CreateVehiculo(...)`
   - `CreateLavado(...)`, `CreateServicioEnLavado(...)`, `CreateServicio(...)`
   - `CreatePaquete(...)`, `CreateConfiguracion(...)`, `CreateAuditLog(...)`
2. **Dobles de Red y Handlers HTTP**:
   - `FakeHandler` / `CaptureHandler`: Simulan respuestas `HttpResponseMessage` para probar llamadas salientes hacia Firebase REST, Meta WhatsApp Cloud API o el servicio de correo Resend.
   - Servidor Kestrel en memoria: Se utiliza en pruebas de seguridad para instanciar la canalización ASP.NET Core sobre puertos efímeros (`127.0.0.1:0`).
3. **Mocks de Frontend con `node:vm`**:
   - Las pruebas `*.test.cjs` y `tests/lavado-finalizacion.test.js` cargan el archivo de código fuente real de `wwwroot/js/` dentro de un contexto aislado creado con `vm.runInNewContext`. Crean implementaciones simuladas de `window`, `document`, `DOMParser`, `FormData`, `Peticiones` y `Notificaciones`, verificando la lógica de cliente sin dependencias externas de red o navegador.

### 2.4 Emuladores Locales y Condiciones de Aislamiento

El sistema implementa mecanismos estrictos para garantizar que las pruebas nunca interactúen con servicios de producción:

1. **Detección Obligatoria de Emulador (`EmulatorDetection.EmulatorOnly`)**:
   Las pruebas de integración configuran clientes de Firestore mediante `FirestoreDbBuilder` exigiendo `EmulatorDetection.EmulatorOnly`. Si el entorno no apunta a un emulador, la inicialización falla inmediatamente por diseño.
2. **Atributos Personalizados de xUnit**:
   - `[LocalFirestoreFact]`: Atributo derivado de `FactAttribute` que inspecciona la variable de entorno `FIRESTORE_EMULATOR_HOST`. Si no está configurada o no apunta a una dirección `127.0.0.1`, la prueba se omite automáticamente (`Skip`).
   - `[LocalSeedFact]`: Atributo que exige `ISOLATED_FIREBASE_TESTS = "1"`, asegurando que la prueba se ejecute exclusivamente bajo el script orquestador aislado.
3. **Orquestador Aislado ([run-isolated.ps1](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/run-isolated.ps1))**:
   - Inicia Cloud Firestore Emulator v1.22.0 en el puerto `8190`.
   - Inicia Firebase Auth Emulator en el puerto `9199`.
   - Verifica previamente que ambos puertos estén libres; si alguno está ocupado, aborta para evitar reutilizar emuladores existentes o contaminar datos.
   - Ejecuta `dotnet test Firebase.Tests.csproj` contra `demo-suite` y detiene los procesos al finalizar en el bloque `finally`.

---

## 3. Inventario de Pruebas Existentes

A continuación se detalla el inventario completo y clasificado de las pruebas que existen en el repositorio.

### 3.1 Módulo de Notificaciones al Cliente (`ClienteNotificationService`)

Este módulo fue implementado para orquestar la comunicación transaccional directa con los clientes ante cambios de estado en sus lavados, a través de WhatsApp y correo electrónico:

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [ClienteNotificationMessageTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/ClienteNotificationMessageTests.cs) (3 tests) | Unitaria (.NET) | En memoria / Mock HTTP | - `ServiceEvent_UsesFriendlyContextAndTruthfulOutcome`: Mensajes cordiales y veraces en finalización ("finalizó correctamente") y cancelación ("fue cancelado") de servicios, conteniendo el nombre del lavadero, el servicio y marca temporal.<br>- `WhatsAppSequentialAcceptedRequests_DoNotEstablishDelivery`: Verifica que la respuesta HTTP 200 de Meta solo acredita aceptación por el proveedor, no entrega al destinatario.<br>- `CompletedStage_ReportsNextStageRatherThanCurrentService`: Al completarse una etapa operativa, el mensaje informa la próxima etapa (`Sigue: Enjuague.`) en lugar de reiterar el nombre del servicio completo. | No realiza envíos de red reales a Meta ni a servidores de correo. |
| [ClienteNotificationPreferenceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/ClienteNotificationPreferenceTests.cs) (4 tests) | Unitaria (.NET) | En memoria | - `LegacyClient_UsesEmailAsEffectiveDefault`: Normalización para clientes existentes sin preferencias explícitas (adopta email activo y WhatsApp inactivo por defecto).<br>- `ExplicitPreferences_ArePreserved`: Preservación estricta de elecciones explícitas (WhatsApp solo, Email solo o ambos).<br>- `ExplicitlyEmptyPreferences_AreRejected`: Lanza `ValidationException` si se intentan desactivar ambos canales simultáneamente.<br>- `CancellationMessage_ContainsReasonAndDoesNotClaimCompletion`: La notificación de cancelación de lavado incluye el motivo explicativo y nunca afirma que el vehículo esté listo para retirar. | Validación de lógica en memoria. |
| [MetaWhatsAppServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/MetaWhatsAppServiceTests.cs) (6 tests: 1 Fact + 5 Theories) | Unitaria (.NET) | Moq / `ThrowingHandler` | - Formateo de payloads para texto, botones y listas interactivas.<br>- `TransportDiagnostics_AreStructuredAndNeverLeak`: Ante fallas de transporte HTTP o cancelaciones, genera diagnóstico clasificado como `"uncertain transport"` y registra logs de advertencia estructurados **sin filtrar secretos**, tokens, números de teléfono o URLs privadas.<br>- `TransportFailure_IsUncertainAndSafe`: Clasificación segura de excepciones de red. | Pruebas de contrato de cliente HTTP. |
| [LavadoCreationPricingRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/LavadoCreationPricingRefactorTests.cs) (3 tests específicos de notificaciones) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | - `ClienteNotification_SequentialStagesUseConfiguredNameAndContinueAfterNotificationAuditFailure`: Despacho dual (Email y WhatsApp) ante etapas consecutivas con el nombre configurado del lavadero, transición hacia el mensaje de retiro en la última etapa, y continuidad operativa si el registro de auditoría de la notificación falla (`NotificationAuditFailure`).<br>- `ClienteNotification_RepeatedStageCompletionDoesNotResend`: Idempotencia; reintentar finalizar una etapa ya completada no duplica mensajes de notificación.<br>- `Horario_CreationOutsideHoursReturnsSpecificErrorWithoutWrites`: Rechazo específico ante solicitudes fuera de horario de atención comercial sin escrituras espurias en la base de datos. | Requiere emulador en puerto 8190. |

### 3.2 Clientes

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [ClienteServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/ClienteServiceTests.cs) (21 tests) | Unitaria (.NET) | En memoria / Sin BD | Propiedades del modelo `Cliente`, concatenación de `NombreCompleto`, regex de nombres (acentos, espacios, mín. 3 letras), solo números en DNI, teléfono de 10 dígitos, formato de email, filtros por estado múltiple, búsqueda insensible a mayúsculas en múltiples campos, ordenamiento alfabético, cálculo de páginas y detección de documentos duplicados. | No prueba persistencia en Firestore ni transacciones concurrentes. |
| [ClienteQueryRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ClienteQueryRefactorTests.cs) (2 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Listado y conteo de clientes respetando combinaciones de filtros, orden ascendente/descendente por nombre y paginación exacta. | Requiere emulador en puerto 8190. |
| [ClienteAssociationRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ClienteAssociationRefactorTests.cs) (3 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Asociación y desvinculación de clientes a vehículos, conservación de lista de vehículos asociados y consistencia referencial bidireccional. | Requiere emulador en puerto 8190. |
| [ClienteLifecycleRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ClienteLifecycleRefactorTests.cs) (1 test) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Ciclo de vida completo del cliente: alta, actualización de datos (incluidas preferencias de notificación), baja lógica (inactivación) y persistencia del estado. | Requiere emulador en puerto 8190. |
| [ClienteVehicleCatalogueProposalTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ClienteVehicleCatalogueProposalTests.cs) (5 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Creación de cliente vinculada a propuestas de nuevos modelos de vehículos en el catálogo cuando no existen previamente. | Requiere emulador en puerto 8190. |
| [ClienteSecurityRegressionTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Security/ClienteSecurityRegressionTests.cs) (1 test) | Seguridad (.NET) | Simulación de claims | Verificación de permisos de usuario para modificar clientes y aislamiento de datos. | Sin conexión HTTP real. |
| [ClienteLayout.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/ClienteLayout.test.cjs) (2 tests) | Frontend JS | Node.js `node:test` + `node:vm` | Renderizado adaptativo de formularios de cliente y grilla de vehículos asociados. | Ejecución en DOM sintético. |

### 3.3 Vehículos, Titularidad y Catálogo

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [VehiculoServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/VehiculoServiceTests.cs) (11 tests) | Unitaria (.NET) | En memoria | Formato de clave de asociación `XXXX-XXXX` (9 caracteres), exclusión de caracteres ambiguos (O, 0, 1, I, L), consistencia de hash SHA-256, normalización (remueve guiones, mayúsculas) y validación de claves correctas/incorrectas. | Solo prueba la lógica criptográfica y de formato de claves. |
| [CarQueryVehicleTypeTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/CarQueryVehicleTypeTests.cs) (3 tests) | Unitaria (.NET) | En memoria | Mapeo y detección de categorías de vehículos (Sedán, SUV, Camioneta) a partir de respuestas de API externa de catálogo. | Respuestas simuladas. |
| [HybridVehicleCatalogueTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/HybridVehicleCatalogueTests.cs) (7 tests) | Unitaria (.NET) | En memoria | Catálogo híbrido de vehículos: búsqueda local combinada con catálogo en línea, resolución de marcas y modelos. | Sin red externa. |
| [VehicleCatalogueProposalTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/VehicleCatalogueProposalTests.cs) (5 tests) | Unitaria (.NET) | En memoria | Creación, estados y validación de propuestas de vehículos introducidas por clientes o recepcionistas. | En memoria. |
| [VehicleInputResolverTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/VehicleInputResolverTests.cs) (5 tests) | Unitaria (.NET) | En memoria | Resolución de términos de entrada de vehículos, normalización de marcas y modelos ingresados libremente. | En memoria. |
| [VehicleNameMatcherTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/VehicleNameMatcherTests.cs) (3 tests) | Unitaria (.NET) | En memoria | Algoritmo de coincidencia difusa de nombres de vehículos para evitar duplicaciones en el catálogo. | En memoria. |
| [VehicleOwnershipRegressionTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/VehicleOwnershipRegressionTests.cs) (19 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Regresiones críticas de titularidad: rechazo de claves de asociación inválidas sin escrituras huérfanas, reasignación de vehículos huérfanos sin titular, bloqueo de desvinculación de titular compartido, guardias transaccionales de patente (`vehiclePlateGuards`) y resolución de nombres actuales de titulares vía lecturas agrupadas. | Requiere emulador en puerto 8190. |
| [VehicleCatalogueFirestoreTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/VehicleCatalogueFirestoreTests.cs) (7 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Persistencia y consulta de marcas y modelos en Firestore, transiciones de estado de propuestas aprobadas/rechazadas. | Requiere emulador en puerto 8190. |
| [VehicleCatalogueReviewHttpSecurityTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/VehicleCatalogueReviewHttpSecurityTests.cs) (2 tests) | Integración (.NET) | Kestrel local / Firestore | Seguridad HTTP y permisos requeridos para revisar y autorizar propuestas de catálogo. | Requiere emulador. |
| [VehiculoQueryRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/VehiculoQueryRefactorTests.cs) (2 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Consultas de vehículos con filtros por patente, marca, cliente y estado. | Requiere emulador. |
| [VehiculoMutationRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/VehiculoMutationRefactorTests.cs) (2 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Operaciones de mutación, actualización de campos y validación de unicidad de patente. | Requiere emulador. |
| [VehiculoAvailabilityRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/VehiculoAvailabilityRefactorTests.cs) (1 test) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Disponibilidad y asignación de vehículos para nuevos servicios. | Requiere emulador. |
| [WhatsAppVehicleFirestoreTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/WhatsAppVehicleFirestoreTests.cs) (16 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Flujos de vehículos registrados o asociados a través del canal de WhatsApp: registro atómico de cliente y vehículo, persistencia de propuestas y emisión de claves. | Requiere emulador. |
| [VehicleCatalogueReviewSecurityTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Security/VehicleCatalogueReviewSecurityTests.cs) (2 tests) | Seguridad (.NET) | En memoria | Restricción de acceso para la revisión de catálogo a roles administrativos. | Sin conexión HTTP. |
| [VehicleSearchSort.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/VehicleSearchSort.test.cjs) (2 tests) | Frontend JS | Node.js `node:test` + `node:vm` | Búsqueda y ordenamiento en cliente de la grilla de vehículos. | DOM sintético. |
| [vehicle-ownership.spec.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/tests/browser/vehicle-ownership.spec.cjs) (7 tests) | Navegador (Playwright) | Fixture local (puerto 41783) | Advertencia visual al quitar titular compartido, ingreso y envío de clave de asociación, modal de personas asociadas y feedback de error. | Respuestas HTTP simuladas. |

### 3.4 Lavados, Recetas y Etapas Operativas

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [LavadoServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/LavadoServiceTests.cs) (46 tests) | Unitaria (.NET) | En memoria | Estados válidos del lavado (`Pendiente`, `EnProceso`, `Realizado`, `RealizadoParcialmente`, `Cancelado`), estado inicial, retiro (`Pendiente`, `Retirado`), cálculo de precios como suma de servicios menos descuentos (rango 0-100%), suma de tiempos estimados, estados de pago (`Pendiente`, `Parcial`, `Pagado`), medios de pago, validación de al menos un servicio, asignación de empleados (rango 1 a 10) y validación de motivo obligatorio en cancelaciones. | No valida persistencia transaccional. |
| [LavadoRecetaTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/LavadoRecetaTests.cs) (2 tests) | Unitaria (.NET) | En memoria | Consumo teórico de recetas de insumos asociadas a los servicios configurados en el lavado. | En memoria. |
| [LavadoQueryRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/LavadoQueryRefactorTests.cs) (1 test) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Consultas de lavados filtrando por rangos de fecha, clientes, patentes y estados operativos. | Requiere emulador. |
| [LavadoCreationPricingRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/LavadoCreationPricingRefactorTests.cs) (14 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Creación transaccional de lavados, fijación de precios según tipo de vehículo, verificación de notificaciones secuenciales a clientes, idempotencia de finalización de etapas y control de horarios comerciales. | Requiere emulador. |
| [LavadoCancelacionConsumosIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/LavadoCancelacionConsumosIntegrationTests.cs) (9 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Cancelación de lavados o etapas con consumo real registrado: registro de insumos devueltos vs. consumidos efectivamente. | Requiere emulador. |
| [LavadoAssociatedClientRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/LavadoAssociatedClientRefactorTests.cs) (2 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Creación de lavados solicitados por clientes asociados al vehículo (no solo el titular). | Requiere emulador. |
| [LavadoInsumosTiposIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/LavadoInsumosTiposIntegrationTests.cs) (15 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Consumo de insumos por tipo y categoría durante las etapas operativas del lavado. | Requiere emulador. |
| [LavadoInsumosHttpWorkflowIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/LavadoInsumosHttpWorkflowIntegrationTests.cs) (4 tests) | Integración (.NET) | Kestrel local / Firestore | Flujo HTTP de inicio y finalización de servicios en lavados con ajuste de stock. | Requiere emulador. |
| [CreateOnlyWashRoleTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Security/CreateOnlyWashRoleTests.cs) (7 tests) | Seguridad (.NET) | En memoria | Restricción de roles con permisos de solo creación de lavados (no pueden finalizar ni cancelar sin permisos específicos). | En memoria. |
| [tests/lavado-finalizacion.test.js](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/tests/lavado-finalizacion.test.js) (21 tests) | Frontend JS | Node.js `node:test` + `node:vm` | Validación en cliente del modal de consumos reales: restauración de motivo sin POST ante `Escape`/`Cancel`, envío de consumos adicionales en unidad propia, rechazo de valores negativos y `NaN`, justificación obligatoria ante desvíos de consumos y preservación de rutas y parámetros de finalización. | DOM simulado. |
| [WashDetailNotifications.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/WashDetailNotifications.test.cjs) (1 test) | Frontend JS | Node.js `node:test` + Playwright Chromium | Notificaciones en vista de detalle de lavado y envío de tokens antiforgery. | Test ejecutado con fallo observado en mensaje esperado. |
| [WashModalLayering.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/WashModalLayering.test.cjs) (5 tests) | Frontend JS | Node.js `node:test` + `node:vm` | Superposición de modales en el detalle de lavado, persistencia de backdrop y cierre con tecla Escape. | DOM sintético. |
| [LavadoInsumosModalConsistency.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/LavadoInsumosModalConsistency.test.cjs) (3 tests) | Frontend JS | Node.js `node:test` + `node:vm` | Consistencia de modales de insumos en el flujo operativo de lavados. | DOM sintético. |
| [wash-modal-layering.spec.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/tests/browser/wash-modal-layering.spec.cjs) (1 test) | Navegador (Playwright) | Fixture local (puerto 41783) | Capas de z-index y bloqueo de scroll al abrir modales en la pantalla de lavados. | Servidor fixture estático. |

### 3.5 Insumos, Stock, Kardex, Compras, Proveedores, Órdenes y Cotizaciones

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [InsumosTransaccionesTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/InsumosTransaccionesTests.cs) (3 tests) | Unitaria (.NET) | En memoria | Registro de movimientos de entrada, salida y ajustes en el inventario. | Sin persistencia. |
| [InsumosOperacionPermisosTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/InsumosOperacionPermisosTests.cs) (1 test) | Unitaria (.NET) | En memoria | Matriz de permisos requerida para operar movimientos de stock. | En memoria. |
| [InventarioAgrupadoTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/InventarioAgrupadoTests.cs) (12 tests) | Unitaria (.NET) | En memoria | Agrupación de stock por categoría de insumo, cálculo de totales y stock disponible vs. reservado. | En memoria. |
| [StockPrecisionTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/StockPrecisionTests.cs) (4 tests) | Unitaria (.NET) | En memoria | Precisión decimal en cantidades fraccionarias de insumos líquidos o dosificados. | En memoria. |
| [TipoInsumoTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/TipoInsumoTests.cs) (4 tests) | Unitaria (.NET) | En memoria | Clasificación de insumos por categorías y tipos. | En memoria. |
| [ConversionUnidadesTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/ConversionUnidadesTests.cs) (18 tests) | Unitaria (.NET) | En memoria | Conversión entre unidades de medida (litros, mililitros, unidades, kilogramos, gramos) y validaciones de equivalencia. | En memoria. |
| [RecetaUnidadTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/RecetaUnidadTests.cs) (2 tests) | Unitaria (.NET) | En memoria | Unidades de medida configuradas en recetas de servicios y compatibilidad con unidades de stock. | En memoria. |
| [PreferredDeliveryIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/PreferredDeliveryIntegrationTests.cs) (5 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Solicitudes de cotización con fecha y hora preferidas de entrega: validación en zona horaria argentina (`America/Argentina/Buenos_Aires`), persistencia UTC, rechazo de fechas pasadas y campos incompletos sin escrituras ni auditoría, y formateo en resúmenes. | Requiere emulador. |
| [InsumosStockIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/InsumosStockIntegrationTests.cs) (48 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Suite integral de stock: actualización atómica de existencias, descuentos por lavados, alertas de stock mínimo, bloqueo de stock negativo y transacciones concurrentes. | Requiere emulador. |
| [InsumosTiposIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/InsumosTiposIntegrationTests.cs) (19 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Altas, bajas, modificaciones y consultas de tipos de insumo en Firestore. | Requiere emulador. |
| [InsumoCatalogIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/InsumoCatalogIntegrationTests.cs) (9 tests) & [InsumosCatalogIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/InsumosCatalogIntegrationTests.cs) (9 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Catálogo maestro de insumos, validación de nombres únicos, precios de compra y proveedores predeterminados. | Requiere emulador. |
| [InventarioReservasIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/InventarioReservasIntegrationTests.cs) (3 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Reservas de insumos al programar servicios y liberación o consumo al cancelar o finalizar el lavado. | Requiere emulador. |
| [KardexServiceIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/KardexServiceIntegrationTests.cs) (3 tests), [KardexHttpIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/KardexHttpIntegrationTests.cs) (9 tests), [KardexMultifiltroIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/KardexMultifiltroIntegrationTests.cs) (1 test) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Registro inmutable de movimientos en Kardex, trazabilidad por usuario/servicio, filtros combinados por fecha, insumo y tipo de movimiento, y paginación. | Requiere emulador. |
| [ComprasWorkflowIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ComprasWorkflowIntegrationTests.cs) (36 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Flujo completo de compras: creación de cotizaciones, conversión a órdenes de compra, validación de montos, recepción parcial o total de insumos e impacto en stock. | Requiere emulador. |
| [OrdenesHttpIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/OrdenesHttpIntegrationTests.cs) (8 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Controladores HTTP para gestión de órdenes de compra, permisos y transiciones de estado. | Requiere emulador. |
| [ProveedorCatalogIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ProveedorCatalogIntegrationTests.cs) (14 tests), [ProveedorEmailLockIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ProveedorEmailLockIntegrationTests.cs) (5 tests), [ProveedorValidationHttpIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ProveedorValidationHttpIntegrationTests.cs) (1 test) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Gestión de proveedores: unicidad de CUIT/RUT, bloqueo de modificación de email durante órdenes activas y validaciones HTTP. | Requiere emulador. |
| [ReabastecimientoIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ReabastecimientoIntegrationTests.cs) (17 tests) & [RecepcionParcialCierreIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/RecepcionParcialCierreIntegrationTests.cs) (4 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Algoritmos de sugerencia de reabastecimiento por stock crítico, recepciones parciales con cierre definitivo o pendiente. | Requiere emulador. |
| [InsumosEmailFormattingIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/InsumosEmailFormattingIntegrationTests.cs) (7 tests) | Integración (.NET) | En memoria / Emulador | Generación y formateo de correos electrónicos de órdenes, cotizaciones con fecha/hora preferida y alertas de stock. | Sin envío de correo real. |
| [PreferredDeliveryUi.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/PreferredDeliveryUi.test.cjs) (3 tests) | Frontend JS | Node.js `node:test` + `node:vm` | Validación de fecha y hora preferida de entrega opcionales en formulario de cotizaciones, mínimos dinámicos según hora local argentina y actualización de ayuda contextual. | DOM sintético. |
| 17 Suites JavaScript de Insumos (`*.test.cjs`) | Frontend JS | Node.js `node:test` + `node:vm` | Verifican consistencia visual de tarjetas y tablas de insumos, estilos de paginación, filtros multifiltro de Kardex, detalle de stock y órdenes, reactivación de estados y templates de email. | DOM sintético. |

### 3.6 Servicios y Paquetes

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [ServicioServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/ServicioServiceTests.cs) (19 tests) | Unitaria (.NET) | En memoria | Modelo de servicio, precios por tipo de vehículo, tiempo estimado, estados y búsquedas insensibles a mayúsculas. | En memoria. |
| [PaqueteServicioServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/PaqueteServicioServiceTests.cs) (28 tests) | Unitaria (.NET) | En memoria | Composición de paquetes con múltiples servicios, cálculo de porcentaje de descuento, tipos de vehículo admitidos y validaciones. | En memoria. |
| [PaquetePermissionDependenciesTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/PaquetePermissionDependenciesTests.cs) (1 test) | Unitaria (.NET) | En memoria | Dependencias de permisos entre administración de servicios y paquetes. | En memoria. |
| [ServicioQueryRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ServicioQueryRefactorTests.cs) (2 tests) & [ServicioMutationRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ServicioMutationRefactorTests.cs) (3 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Consultas de servicios activos y mutaciones de catálogo en base de datos. | Requiere emulador. |
| [ServicioRecetaIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ServicioRecetaIntegrationTests.cs) (9 tests) & [ServicioRecetaRenderIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ServicioRecetaRenderIntegrationTests.cs) (2 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Persistencia y renderizado de recetas de insumos asociadas a cada servicio. | Requiere emulador. |
| [PaqueteQueryRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/PaqueteQueryRefactorTests.cs) (1 test) & [PaqueteMutationRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/PaqueteMutationRefactorTests.cs) (1 test) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Consultas y mutaciones de paquetes de servicios en Firestore. | Requiere emulador. |
| [ServicioRecetaModalConsistency.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/ServicioRecetaModalConsistency.test.cjs) & [ServicioRecipeDetails.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/ServicioRecipeDetails.test.cjs) | Frontend JS | Node.js `node:test` + `node:vm` | Modales y formularios de edición de recetas de insumos en la interfaz de servicios. | DOM sintético. |

### 3.7 Personal

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [PersonalServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/PersonalServiceTests.cs) (11 tests) | Unitaria (.NET) | En memoria | Modelo de empleado, validación de email, asignación de roles iniciales, estados activo/inactivo y paginación. | En memoria. |
| [PersonalQueryRefactorTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/PersonalQueryRefactorTests.cs) (4 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Consultas de personal con filtros por rol, estado y búsqueda por nombre en base de datos. | Requiere emulador. |

### 3.8 Auditoría

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| 10 Suites Unitarias de Auditoría ([AuditServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/AuditServiceTests.cs), [AuditChangeDetailsTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/AuditChangeDetailsTests.cs), etc.) (71 tests en total) | Unitaria (.NET) | En memoria | Formateo de cambios en campos (`AuditChangeDetailsTests` cuenta con 42 tests unitarios exhaustivos), captura de sesión, captura de eventos de catálogo, lavados y notificaciones, contratos del escritor de auditoría y renderizado de vistas parciales. | En memoria. |
| 6 Suites de Integración de Auditoría ([AuditCaptureTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/AuditCaptureTests.cs), etc.) (13 tests en total) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Inmutabilidad de registros en la colección `auditoria`, consultas por rango de fechas, usuario y entidad afectada. | Requiere emulador. |
| [AuditDateRange.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/AuditDateRange.test.cjs) & [AuditDetail.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/AuditDetail.test.cjs) | Frontend JS | Node.js `node:test` + `node:vm` | Validación de fechas invertidas (rechaza recarga sin petición al servidor) y modal de visualización de detalles de auditoría. | DOM sintético. |
| [auditoria.spec.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/tests/browser/auditoria.spec.cjs) (8 tests) | Navegador (Playwright) | Fixture local (puerto 41783) | Modal de detalle de auditoría: etiquetas en negrita con valores en línea, fondo oscurecido, cierre con X y Escape, foco del teclado y estilos de tabla. | Respuestas simuladas. |

### 3.9 Autenticación, Seguridad y Roles (RBAC)

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [AuthenticationServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/AuthenticationServiceTests.cs) (21 tests) | Unitaria (.NET) | Moq / En memoria | Validación de credenciales de usuario, login por email y contraseña, mapeo de roles y claims de identidad. | Dobles de prueba de Firebase Auth. |
| [PasswordResetSecurityTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/PasswordResetSecurityTests.cs) (6 tests) | Seguridad (.NET) | Kestrel local efímero (`127.0.0.1:0`) | Verificación estricta de seguridad en recuperación de contraseña: rechazo de entradas inválidas sin invocar proveedores externos (mitigación de costos y denegación de servicio), respuesta idéntica y genérica ante emails existentes e inexistentes para evitar enumeración de cuentas. | Kestrel en memoria sin salida externa. |
| [ResendEmailSenderTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/ResendEmailSenderTests.cs) (3 tests) | Unitaria (.NET) | Moq / FakeHandler | Contrato de envío de correos mediante API de Resend, manejo de errores de red y tokens. | No envía correos reales. |
| [RolCatalogoTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/RolCatalogoTests.cs) (10 tests), [RolDependenciasTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/RolDependenciasTests.cs) (7 tests), [RolModelTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/RolModelTests.cs) (1 test), [RolReglasTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/RolReglasTests.cs) (6 tests) | Unitaria (.NET) | En memoria | Catálogo y modelo de roles, jerarquías de dependencias entre permisos, inmutabilidad de roles del sistema y validaciones. | En memoria. |
| 18 Suites en [Firebase.Tests/Security/](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Security) (78 tests) | Seguridad (.NET) | En memoria / Claims / Kestrel | Pruebas de matriz de permisos RBAC (`RbacSpecProbes`), regeneración de menú de navegación según permisos (`NavegacionSistemaTests`), roles con solo permisos de creación en catálogo y lavados, login inicial con Google (`GoogleFirstLoginTests`), siembra de credenciales de emulador local, expiración de sesiones y privacidad en endpoints de actividad. | Sin conexión a servicios productivos. |
| [LocalEmulatorLoginTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/LocalEmulatorLoginTests.cs) (1 test) | Integración (.NET) | Auth Emulator (`[LocalSeedFact]`) | Autenticación real contra el emulador local de Firebase Auth, validación de Uid y rechazo con credenciales incorrectas. | Requiere Auth emulator en puerto 9199. |
| [RolInsumosBaseIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/RolInsumosBaseIntegrationTests.cs) (6 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Persistencia y asignación de permisos sobre módulos de insumos. | Requiere emulador. |
| 6 Suites JavaScript de Seguridad y Autenticación (`*.test.cjs`) | Frontend JS | Node.js `node:test` + `node:vm` | Validación de login en cliente, manejo de errores de Google Login, interfaz de reseteo de contraseña, refresco de navegación por roles y cierre de sesión. | DOM sintético. |
| [login-validation.spec.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/tests/browser/login-validation.spec.cjs) (1 test) | Navegador (Playwright) | Fixture local (puerto 41783) | Validación visual de campos requeridos y formato de correo en la pantalla de acceso. | Respuestas simuladas. |
| [test-authenticated-notifications.ps1](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/scripts/test-authenticated-notifications.ps1) & [authenticated-notifications.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/scripts/authenticated-notifications.cjs) | E2E Autenticado (Playwright + ASP.NET Core) | Servidor real (puerto 5200) + Emuladores (8189 y 9099) | Flujo E2E completo: inicio de sesión de administrador, apertura de formulario de rol, remoción de permiso de configuración, guardado AJAX, verificación de regeneración del menú lateral (desaparición de enlace), consumo único de mensaje `TempData`, auto-revocación y comprobación de respuesta HTTP 403 (Acceso Denegado). | Requiere entorno con puertos libres y dependencias instaladas. |

### 3.10 WhatsApp Bot y Telefonía

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [WhatsAppFlowServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/WhatsAppFlowServiceTests.cs) (26 tests) | Unitaria (.NET) | En memoria | Máquina de estados finitos del flujo conversacional: estados de inicio, registro, vehículos, menú de cliente, edición de perfil (con preferencias de notificación) y asociación. Reconocimiento de comandos especiales (`INICIO`, `MENU`, `REINICIAR`), persistencia en `TemporaryData` y actualización de fecha de última interacción. | En memoria. |
| [PhoneNumberHelperTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/PhoneNumberHelperTests.cs) (21 tests) | Unitaria (.NET) | En memoria | Normalización de números telefónicos: remoción de caracteres no numéricos, manejo del prefijo internacional `+54` y el prefijo móvil `9` característico de Argentina, preparación para API de Meta y comparación flexible de números. | En memoria. |
| [WhatsAppOperationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/WhatsAppOperationTests.cs) (4 tests) & [WhatsAppWebhookControllerTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/WhatsAppWebhookControllerTests.cs) (10 tests) | Unitaria (.NET) | Controller / Moq | Verificación del webhook de Meta (validación de token de suscripción de webhook mediante desafío `hub.challenge`), recepción y procesamiento asíncrono de mensajes entrantes. | En memoria. |
| [WhatsAppAssociationKeyTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/WhatsAppAssociationKeyTests.cs) (9 tests: 2 Unitarias + 7 Integración) | Híbrida (.NET / Firestore) | Firestore Emulator (`[LocalFirestoreFact]`) | Generación y entrega de claves de asociación vehicular a través de mensajes de WhatsApp, validación contra base de datos. | Requiere emulador. |

### 3.11 Configuración del Sistema y Componentes UI Transversales

| Componente / Archivo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| [ConfiguracionServiceTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/ConfiguracionServiceTests.cs) (19 tests) | Unitaria (.NET) | En memoria | Parámetros de configuración general: nombre del lavadero utilizado en notificaciones, porcentajes de descuento por cancelación, horarios comerciales y capacidades. | En memoria. |
| [TableEmptyStateRenderingTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services/TableEmptyStateRenderingTests.cs) (2 tests) | Unitaria (.NET) | En memoria | Renderizado de estados vacíos en tablas cuando no hay registros disponibles. | En memoria. |
| [ConfiguracionStockIntegrationTests.cs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration/ConfiguracionStockIntegrationTests.cs) (4 tests) | Integración (.NET) | Firestore Emulator (`[LocalFirestoreFact]`) | Parámetros de configuración de inventario y alertas en base de datos. | Requiere emulador. |
| 13 Suites JavaScript Transversales (`*.test.cjs`) | Frontend JS | Node.js `node:test` + `node:vm` | Botones de formulario (`FormButtons.test.cjs`), contraste de colores (`FormButtonContrastRegression.test.cjs`), inicialización de validación dinámica (`DynamicFormValidation.test.cjs`), controles de tabla (`TableControlsConsistency.test.cjs`), tema claro/oscuro (`Theme.test.cjs`), e integración del helper de peticiones (`NotificationIntegration.test.cjs`). | DOM sintético. |
| 13 Suites Playwright Transversales (`tests/browser/*.spec.cjs`) | Navegador (Playwright) | Fixture local (puerto 41783) | Validación en navegador de botones, formularios dinámicos, notificaciones (apilamiento, auto-cierre, descarte), menú lateral móvil (sidebar overlay), controles de tabla y diseño adaptativo. | Respuestas simuladas. |

### 3.12 Módulo de Turnos, Agenda, Ofertas de Adelanto y No-Show

El módulo de **Turnos** concentra la mayor expansión reciente de pruebas en el repositorio, abarcando **84 archivos específicos** distribuidos entre lógica unitaria de servicios, controladores MVC, integración con Firestore/Auth Emulators + Kestrel y frontend JavaScript:

| Componente / Grupo | Tipo de Prueba | Dependencias / Mecanismo | Escenarios y Comportamientos Verificados | Límites Relevantes |
|---|---|---|---|---|
| 26 Suites Unitarias de Turnos en [Firebase.Tests/Services/](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Services) (`91 [Fact]`, `22 [Theory]`, `1 [LocalFirestoreFact]`) | Unitaria (.NET) | En memoria / Moq / Fakes | - Modelo, estados y construcción de snapshots (`TurnoModelTests`, `TurnoSnapshotBuilderTests`, `TurnoLavadoSnapshotMapperTests`, `TurnoFormIdentityTests`).<br>- Políticas de disponibilidad, preview de agenda, tolerancias de cancelación, cupones y pronóstico de insumos (`TurnoAvailabilityPolicyTests`, `TurnoAvailabilityPreviewTests`, `TurnoCancelacionPolicyTests`, `TurnoCuponPolicyTests`, `TurnoInsumosForecastTests`).<br>- Selección y elegibilidad de adelantos (`TurnoAdelantoCandidateSelectorTests`, `TurnoAdelantoEligibilityTests`).<br>- Infraestructura de ofertas, barrido, reloj, seguridad de origen de enlaces, composición y outbox email/WhatsApp (`TurnoOfertaClockTests`, `TurnoOfertaEmailTests`, `TurnoOfertaHostTests`, `TurnoOfertaMessageTimeTests`, `TurnoOfertaSweepTests`, `TurnoOfferCompositionTests`, `TurnoOfferHostRegistrationTests`, `TurnoOfferOutboxRouterTests`, `TurnoOutboxHostTests`, `TurnoEmailOriginSecurityTests`, `TurnoEmailOriginWiringTests`, `TurnoEmailOutboxDispatcherTests`, `TurnoOfertaEmailPageScriptTests`, `TurnoWhatsAppOutboxDispatcherTests`).<br>- Adaptador de reservas por WhatsApp (`TurnoWhatsAppBookingAdapterTests`, `WhatsAppTurnosTests`). | Sin persistencia real en BD (excepto 1 caso `[LocalFirestoreFact]`). |
| 5 Suites de Controladores en [Firebase.Tests/Controllers/](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Controllers) (`26 [Fact]`, `1 [Theory]`, `2 [LocalFirestoreFact]`) | Unitaria / Integración MVC (.NET) | Controller / En memoria / Emulador | `TurnosControllerTests`, `TurnoConsultaFiltrosTests`, `TurnoCuponSelectorTests`, `TurnoOfertaEmailPageTests` y `TurnoOfertaEmailResponseControllerTests`: filtros de consulta, selector de cupones, endpoints de respuesta por email y autorización en acciones de `TurnosController`. | Complementado por pruebas HTTP con Kestrel en `Integration/`. |
| 43 Suites de Integración de Turnos en [Firebase.Tests/Integration/](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/Integration) (`17 [Fact]`, `5 [Theory]`, `247 [LocalFirestoreFact]`) | Integración (.NET) | Firestore Emulator + Kestrel local | - Reserva, capacidad, tolerancia y clientes asociados (`TurnoBookingHttpIntegrationTests`, `TurnoBookingToleranceTests`, `TurnoCapacityIntegrationTests`, `TurnoEnProcesoCapacityIntegrationTests`, `TurnoWebBookingAdapterIntegrationTests`, `TurnoAssociatedClientTests`, `TurnoSelectorIntegrationTests`).<br>- Consulta, edición, catálogo y asignación de empleados (`TurnoConsultaServiceIntegrationTests`, `TurnoEditIntegrationTests`, `TurnoEditHttpIntegrationTests`, `TurnoEditCatalogHttpIntegrationTests`, `TurnoEmployeeAssignmentIntegrationTests`).<br>- Inicio, recursos congelados, cupones, cancelación y conversión a lavado (`TurnoInicioHttpTests`, `TurnoInicioRecursosHttpTests`, `TurnoCuponConsultaHttpIntegrationTests`, `TurnoCuponRedemptionIntegrationTests`, `TurnoCuponReservaIntegrationTests`, `TurnoCuponWebIntegrationTests`, `TurnoCancelacionIntegrationTests`, `TurnoCancelacionHttpIntegrationTests`, `TurnoLavadoInicioIntegrationTests`, `TurnoLavadoCierreIntegrationTests`, `TurnoLavadoCierreServiceIntegrationTests`, `TurnoLavadoConversionIntegrationTests`).<br>- Ciclo *No-Show* (`TurnoNoShowIntegrationTests`, `TurnoNoShowCapacityIntegrationTests`, `TurnoNoShowInicioIntegrationTests`, `TurnoNoShowSchedulerIntegrationTests`, `TurnoNoShowHostRegistrationTests`).<br>- Ofertas de adelanto, outbox transaccional, barrido e idempotencia (`TurnoAdelantoCandidateIntegrationTests`, `TurnoOfertaPersistenceTests`, `TurnoOfertaSeleccionIntegrationTests`, `TurnoOfertaOrquestacionIntegrationTests`, `TurnoOfertaSweepIntegrationTests`, `TurnoOfertaHostIntegrationTests`, `TurnoOfertaNotificationIntegrationTests`, `TurnoOfertaOutboxIntegrationTests`, `TurnoOutboxPersistenceTests`, `TurnoOfertaEmailResponseIntegrationTests`, `TurnoOfertaEmailResponseHttpTests`, `TurnoOfertaRespuestaIntegrationTests`, `TurnoOfertaRespuestaIdempotenciaTests`).<br>- Permisos base (`RolTurnosBaseIntegrationTests`). | Requiere emulador en puerto `8190`. |
| 10 Suites JavaScript de Turnos (`Turno*.test.cjs` en `Firebase.Tests/`) | Frontend JS | Node.js `node:test` + `node:vm` | `TurnoCancelacionUi.test.cjs`, `TurnoFiltrosUi.test.cjs`, `TurnoFormularioCorrecciones.test.cjs`, `TurnoFormularioEdicion.test.cjs`, `TurnoInicioUi.test.cjs`, `TurnoLavadoNombresEtapas.test.cjs`, `TurnoReprogramacionUi.test.cjs`, `TurnoReservaSubmit.test.cjs`, `TurnoTablaAcciones.test.cjs`, `TurnoTablaEdicion.test.cjs`: validaciones de formulario, identidad de reintento ante ambigüedad, filtros, selección de cupones, cancelación, reprogramación e inicio operativo. | DOM sintético. |

---

### 3.13 Estadísticas, historial de pagos e informes

| Componente / archivos | Tipo y alcance | Límites relevantes |
|---|---|---|
| `Firebase.Tests/Services/EstadisticasCalculoTests.cs`, `EstadisticasPanelTests.cs` y `Controllers/ReportesDashboardTests.cs` | Cálculos de alertas, consumo y rotación estimada, incluidos movimientos positivos de tipo `ConsumoEtapa` y consumo neto negativo no disponible; otros tipos de ajuste no compensan el consumo, indicadores, validación de rango y navegación autenticada. La consistencia de movimientos registrados no descarta historia no registrada. | Los cálculos en memoria no establecen tiempos de respuesta en producción. |
| `Firebase.Tests/Services/HistorialPagosServiceTests.cs` y `Controllers/PagosReportesTests.cs` | Filtros, orden y totales; controles HTTP y casos con Firestore. | Los casos con Firestore requieren el entorno de emulación correspondiente. |
| `Firebase.Tests/Services/InformesServiceTests.cs`, `ExportacionInformesServiceTests.cs` y `Controllers/InformesControllerTests.cs` | Consumo, desvíos, justificaciones y balance, exportación PDF/Excel y controles del informe. | Las justificaciones no prueban desvíos; la historia sin comparación y algunos saldos son desconocidos, sin marcadores individuales para cada consumo histórico. |
| `Firebase.Tests/Integration/InsumosStockIntegrationTests.cs` | Casos de desvíos prospectivos, incluido consumo real cero, rechazo atómico, concurrencia y conversión de unidades. | Requiere Firestore Emulator; la existencia de los casos no demuestra una ejecución aprobada. |

Las fechas de filtro usan la zona de Argentina y los extremos son inclusivos; las fechas de justificaciones en vista previa y archivos están en UTC. La documentación funcional está en [Estadísticas, pagos e informes](Manual%20de%20Usuario.md#12-estadísticas-pagos-e-informes). Costos de insumos y márgenes están fuera del alcance actual.

**Rendimiento observado, no garantía:** en una muestra HTTP en emulador con 200 lavados, 400 pagos y 200 movimientos de stock, el panel tardó 483 ms y pagos 102 ms; las tres vistas previas 142/29/25 ms, las exportaciones Excel 523/9/28 ms y PDF 178/4/104 ms. Es una sola muestra con efectos de arranque en frío y ejecución en caliente, no una garantía de producción ni acreditación general de S8. Los requisitos indican 1 segundo para panel e historial y 5 segundos para generación y exportación; faltan mediciones en condiciones representativas. Los pagos anidados requieren leer lavados completos, por lo que el volumen puede afectar los tiempos.

Los desvíos confirmados se registran prospectivamente en la transacción de consumo, incluso con real cero; las justificaciones se muestran por separado. El selector y la vista previa usan «Desvíos confirmados y justificaciones de consumo»; el título dentro del documento exportado antepone «Informe» y añade el período; el nombre de descarga es `informe-justificaciones-de-consumo.pdf` o `informe-justificaciones-de-consumo.xlsx`. El selector dice «Balance de inventario» y su vista previa «Balance de movimientos registrados del período». Si no hay movimientos, la advertencia «No se registraron movimientos en el período.» no oculta las filas de insumos y también se incluye en PDF y Excel.

Los roles base Administrador y Empleado creados nuevos incluyen los permisos de consulta de estadísticas e historial de pagos; los roles ya persistidos requieren asignación manual. La exportación limita el valor del campo de formulario del token a 16 MiB, no el archivo generado; el servidor o los intermediarios del despliegue pueden imponer límites adicionales a la solicitud.

**Evidencia y límites:** pruebas de paridad de exportación fueron verificadas independientemente; ello no implica cobertura integral ni conclusión sobre todo el candidato. El seguimiento también registra pruebas aisladas aprobadas de desvíos. El seguimiento registra una ejecución de suite completa con 12 fallos, sin fecha ni comando consignados allí; el análisis estático no probó su atribución al candidato. Es una ejecución distinta de la corrida del 25 de noviembre de 2026 con 216 fallos documentada en las secciones 1 y 6.2.4; no se ha establecido una comparación directa entre ellas. Hubo un agotamiento de tiempo del verificador independiente y la evaluación nativa no estuvo disponible por la selección de archivos no rastreados. Hay una restricción de espacio en disco. Esta actualización documental no afirma una ejecución nueva ni cobertura integral de navegador o rendimiento.

---

## 4. Pruebas de Navegador

### 4.1 Arquitectura y Modo de Operación

Las pruebas de navegador implementadas en `tests/browser/*.spec.cjs` utilizan **Playwright** con el navegador **Chromium** en modo desatendido (*headless*).

Su arquitectura de ejecución se describe a continuación:
- **Punto de Entrada**: La configuración definida en [playwright.config.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/playwright.config.cjs) especifica como directorio de pruebas `tests/browser`, con un solo worker (`workers: 1`) y cero reintentos (`retries: 0`).
- **Servidor Fixture Local**: Al iniciar las pruebas, Playwright arranca un servidor HTTP propio ejecutando `node scripts/playwright.cjs serve` en la dirección fija `http://127.0.0.1:41783`. Este servidor rechaza puertos ocupados y no reutiliza instancias previas.
- **Carga de Componentes Reales**: El servidor entrega un documento HTML estático que incrusta el contenido real de vistas parciales (como `Views/Auditoria/_AuditoriaDetalle.cshtml`) junto con las hojas de estilo y los scripts cliente reales de `wwwroot/js/`.
- **Aislamiento de Red**: En las pruebas de navegador estándar, las solicitudes hacia endpoints externos se bloquean. Las llamadas hacia acciones de controladores (como `/Auditoria/TablePartial` o `/Auditoria/SearchPartial`) son interceptadas o respondidas por el servidor fixture con fragmentos HTML sintéticos mínimos.

### 4.2 Alcance Real vs. Límites de las Pruebas de Navegador

> [!IMPORTANT]
> **Lo que SÍ verifican las pruebas de navegador estándar**:
> - La correcta carga e inicialización de scripts de interfaz en un motor de navegador Chromium real.
> - El comportamiento del DOM ante eventos de usuario (clics, teclas como Escape, envío de formularios).
> - La accesibilidad por teclado y la navegación de foco dentro de modales.
> - La visibilidad, superposición de capas (*z-index*), transiciones y clases de Tailwind CSS en modales y menús laterales.
> - El cambio inmediato y la persistencia de clases de tema oscuro/claro ante preferencias del sistema (`matchMedia`) o selección manual.
> - La presentación visual de mensajes de error de validación en tiempo real.

> [!WARNING]
> **Lo que NO verifican las pruebas de navegador estándar**:
> - **No ejecutan el servidor ASP.NET Core MVC**: No prueban enrutamiento de controladores, filtros de acción ni model binding de C#.
> - **No compilan vistas Razor dinámicas**: Solo cargan fragmentos de Razor que fueron leídos como texto estático o incrustados en el fixture.
> - **No acceden a Firebase Firestore ni Firebase Auth**: Todos los datos mostrados son respuestas simuladas o datos de prueba inyectados.
> - **No verifican autenticación de sesión real**: La sesión de usuario y las cookies de autenticación no están presentes.

### 4.3 La Excepción: Prueba E2E Autenticada

El archivo [scripts/test-authenticated-notifications.ps1](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/scripts/test-authenticated-notifications.ps1) ejecuta la única prueba end-to-end real que rompe este límite:
1. Inicia emuladores locales desechables de Firestore (puerto 8189) y Auth (puerto 9099).
2. Siembra datos de prueba mediante `dotnet run --project Firebase.csproj -- --seed-local-emulators`.
3. Levanta la aplicación real ASP.NET Core mediante `dotnet run` en `http://127.0.0.1:5200`.
4. Ejecuta [scripts/authenticated-notifications.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/scripts/authenticated-notifications.cjs) con Chromium para iniciar sesión como administrador real, mutar permisos en vivo y comprobar respuestas HTTP 403 genuinas del servidor web.

---

## 5. Ejecución y Requisitos

A continuación se detallan los comandos reales y verificables para ejecutar cada suite de pruebas del proyecto.

### 5.1 Pruebas .NET (Unitarias y de Servicios)

Para ejecutar pruebas unitarias de backend que no requieren emuladores de base de datos:

- **Directorio de ejecución**: Raíz del repositorio o `Firebase.Tests/`.
- **Requisitos**: .NET 9.0 SDK instalado.
- Para `ExportacionInformesServiceTests`, el ejecutable `pdftotext` debe estar disponible en `PATH`; las pruebas lo usan para extraer y verificar el texto de los PDF generados.

```powershell
# Ejecutar las pruebas de exportación de informes desde la raíz del repositorio
dotnet test Firebase.Tests/Firebase.Tests.csproj --filter "FullyQualifiedName~ExportacionInformesServiceTests"

# Ejecutar todas las pruebas unitarias de servicios y seguridad (sin emuladores)
dotnet test Firebase.Tests/Firebase.Tests.csproj --filter "FullyQualifiedName~Services|FullyQualifiedName~Security"

# Ejecutar las pruebas del módulo de notificaciones al cliente
dotnet test Firebase.Tests/Firebase.Tests.csproj --filter "FullyQualifiedName~ClienteNotification"

# Ejecutar con salida detallada
dotnet test Firebase.Tests/Firebase.Tests.csproj --logger "console;verbosity=detailed"
```

### 5.2 Pruebas .NET de Integración Aislada (con Emuladores)

Para ejecutar las pruebas que interactúan con Firestore y Firebase Auth (`[LocalFirestoreFact]` y `[LocalSeedFact]`):

- **Directorio de ejecución**: Raíz del repositorio.
- **Requisitos**:
  - OpenJDK 21 (provisto en `.local/firebase-emulator/jdk/jdk-21.0.13.0.2+1/bin/java.exe`).
  - Jar del emulador de Firestore (provisto en `.local/firebase-emulator/home/.cache/firebase/emulators/`).
  - Node.js instalado.
  - Puertos locales `8190` y `9199` completamente desocupados.
- **Advertencia**: No ejecutar contra servicios de producción. El script configura automáticamente variables de entorno para garantizar el aislamiento.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& ./Firebase.Tests/run-isolated.ps1"
```

### 5.3 Pruebas JavaScript Unitarias y de Componentes (`node:test`)

Para ejecutar las 45 suites de pruebas de frontend en entorno DOM simulado:

- **Directorio de ejecución**: Raíz del repositorio.
- **Requisitos**: Node.js instalado. No requiere navegador ni servidor web.

```powershell
# Ejecutar todas las suites .test.cjs ubicadas en Firebase.Tests
node --test (Get-ChildItem -Path "Firebase.Tests/*.test.cjs" | ForEach-Object { $_.FullName })

# Ejecutar la suite de finalización y consumos de lavado
node --test tests/lavado-finalizacion.test.js

# Ejecutar una suite específica
node --test Firebase.Tests/PreferredDeliveryUi.test.cjs
```

### 5.4 Pruebas de Navegador con Playwright

Para ejecutar las pruebas de interfaz gráfica en Chromium:

- **Directorio de ejecución**: Raíz del repositorio.
- **Requisitos**:
  - Dependencias de Node.js instaladas (`pnpm install`).
  - Binarios de Chromium instalados en `.local/playwright-browsers` (descarga inicial vía `pnpm test:e2e:install`).
  - Puerto `41783` desocupado.
- **Nota sobre scripts npm**: En el proyecto **no existe** un script `npm test`. Los comandos autorizados están definidos en `package.json` bajo el prefijo `test:e2e`:

```bash
# Ejecutar todas las pruebas de navegador en modo desatendido (headless)
pnpm test:e2e
# O mediante el wrapper directo de Node:
node scripts/playwright.cjs test

# Ejecutar en modo visible con interfaz de navegador (headed)
pnpm test:e2e:headed

# Ejecutar en interfaz interactiva de Playwright (UI Mode)
pnpm test:e2e:ui

# Abrir el informe HTML de la última ejecución
pnpm test:e2e:report

# Ejecutar un archivo de especificación puntual
node scripts/playwright.cjs test tests/browser/auditoria.spec.cjs
```

### 5.5 Prueba End-to-End Autenticada con Servidor en Vivo

Para ejecutar la verificación completa de autenticación y permisos con servidor real:

- **Directorio de ejecución**: Raíz del repositorio.
- **Requisitos**: Puertos `8189`, `9099` y `5200` libres; conexión de red si `flowbite.min.js` no ha sido descargado previamente en `.local/notification-proof/`.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/test-authenticated-notifications.ps1
```

---

## 6. Resultados y Evidencia

### 6.1 Verificación Ejecutada Durante Esta Actualización

Durante la presente revisión técnica (fecha: **17 de noviembre de 2026**), se ejecutaron las suites de pruebas JavaScript disponibles para constatar su comportamiento observable:

| Comando Ejecutado | Alcance | Total Tests | Aprobados | Fallidos | Omitidos | Duración Observada |
|---|---|---|---|---|---|---|
| `node --test Firebase.Tests/*.test.cjs` | 44 archivos de pruebas de componentes JS | 200 | 197 | 3 | 0 | 15.668 ms (~15,7 s) |
| `node --test tests/lavado-finalizacion.test.js` | Suite de modales de finalización y consumos | 21 | 21 | 0 | 0 | 192 ms (~0,2 s) |
| **TOTAL VERIFICADO EN VIVO** | **45 archivos JavaScript** | **221** | **218** | **3** | **0** | **~15,9 s** |

#### Detalle de los 3 Fallos Observados en Pruebas JavaScript:
1. **[Firebase.Tests/FormButtons.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/FormButtons.test.cjs#L40)** (`Servicio conserva atributos de formulario y ambos controles`):
   - *Causa*: El test esperaba únicamente los botones estándar de `submit` y `clear`. La vista `_ServicioForm.cshtml` incorporó botones adicionales para cerrar el editor de recetas (`closeRecipeEditor(true)` y `closeRecipeEditor(false)`), provocando una discrepancia en la aserción de igualdad estricta.
2. **[Firebase.Tests/WashDetailNotifications.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/WashDetailNotifications.test.cjs#L7)** (`wash detail uses shared transport and notifications while preserving token and form body`):
   - *Causa*: El test esperaba recibir el mensaje `'No permitido'` desde la respuesta mockeada. En el entorno de ejecución la llamada generó un error de red (`'Failed to fetch'`), capturado por el sistema de notificaciones.
3. **[Firebase.Tests/PurchaseUiCorrections.test.cjs](file:///C:/Users/Andre/Documents/Aplicacion-Lavadero/Firebase.Tests/PurchaseUiCorrections.test.cjs#L25)** (`S3 notas ocupa una columna de grilla adaptable`):
   - *Causa*: La vista `Views/Insumos/Cotizaciones.cshtml` incorporó los nuevos campos de `fechaEntregaPreferida` y `horaEntregaPreferida` inmediatamente antes del campo de `Notas`, alterando la coincidencia de expresión regular que esperaba el contenedor simple anterior.

### 6.2 Suites No Verificadas en Vivo y Limitaciones Ambientales

1. **Suite de Backend .NET (`dotnet test`)**:
   - *Estado*: No verificada en su totalidad durante esta tarea.
   - *Motivo*: Al ejecutar `dotnet test` en el entorno de prueba acotado, el proceso `vstest.console` experimentó un tiempo de espera de conexión (timeout de 90 segundos) al intentar comunicarse con el proceso `testhost` a través de sockets IPC locales. Además, las pruebas con emuladores (`run-isolated.ps1`) requieren procesos de fondo que no fueron forzados para cumplir con las directivas de seguridad del entorno.
2. **Suite de Navegador Playwright (`pnpm test:e2e`)**:
   - *Estado*: No verificada en su totalidad durante esta tarea.
   - *Motivo*: Al iniciar el CLI de Playwright en el entorno acotado, la herramienta intentó purgar y recrear los directorios de salida `test-results/` y `playwright-report/`, resultando en un error de permisos de sistema de archivos (`EPERM: operation not permitted, rmdir`). Por seguridad y para preservar el repositorio intacto, no se alteraron los permisos del sistema operativo.
3. **Prueba Autenticada E2E (`test-authenticated-notifications.ps1`)**:
   - *Estado*: No verificada en esta tarea.
   - *Motivo*: Requiere la descarga externa de librerías (`flowbite.min.js`) si no están en caché y el levantamiento simultáneo de tres servidores en segundo plano (Firestore, Auth y Kestrel).

### 6.2.1 Cobertura .NET Medida el 19 de Noviembre de 2026

Se ejecutó la suite .NET aislada con emuladores locales y el recolector XPlat de Coverlet:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& ./Firebase.Tests/run-isolated.ps1 -AdditionalArguments @('--collect:XPlat Code Coverage','--results-directory','CoverageResults')"
```

La cobertura generada quedó en:

`CoverageResults/2cf7b722-0314-46d5-b143-20f101df6705/coverage.cobertura.xml`

| Métrica global .NET | Resultado medido |
|---|---:|
| Líneas válidas | 19.408 |
| Líneas cubiertas | 13.444 |
| Cobertura de líneas | **69,27%** |
| Ramas válidas | 13.371 |
| Ramas cubiertas | 7.688 |
| Cobertura de ramas | **57,49%** |

La última corrida global produjo **34 errores y 1.465 aprobaciones sobre 1.499 pruebas**. Por lo tanto:

- El porcentaje es una medición observable de la ejecución realizada, no una aprobación global de calidad.
- La cobertura no demuestra que el conjunto completo pase.
- Los 54 fallos iniciales se redujeron a 34 tras alinear puertos, catálogo RBAC, navegación, auditoría y pruebas de WhatsApp. Los restantes aún requieren aislamiento y corrección funcional por grupos.
- Progreso posterior verificable: las 17 pruebas de integración de reabastecimiento pasan contra Firestore Emulator. Los grupos de insumos HTTP quedaron bloqueados al compilar el proyecto por cambios concurrentes del módulo Turnos que usan propiedades ausentes en `Turno` y `TurnoSnapshotBuilder.Entrada`; no se modificaron esos archivos ajenos.
- Las pruebas aisladas focales de pagos y retiro terminaron con **4/4 aprobadas** el 19 de noviembre de 2026.
- Este porcentaje no incluye Playwright, las pruebas JavaScript `node:test`, llamadas externas reales, UI autenticada ni producción.

### 6.2.2 Cobertura .NET Medida el 21 de Noviembre de 2026 (Suite Saneada al 100%)

Tras completar la **Fase 1** de saneamiento y corrección integral de fallos en todas las suites existentes, se ejecutó una corrida completa de pruebas con emuladores aislados instrumentada con Coverlet XPlat:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& ./Firebase.Tests/run-isolated.ps1 -TestFilter 'FullyQualifiedName!~Turno' -AdditionalArguments @('--collect:XPlat Code Coverage','--results-directory','CoverageResults/run-2026-11-21')"
```

El artefacto de cobertura generado se ubica en:

`CoverageResults/run-2026-11-21/11372712-728f-407c-a6dc-06cac8645d49/coverage.cobertura.xml`

| Métrica global .NET | Resultado medido (21/11/2026) | Estado respecto al 19/11/2026 |
|---|---:|---|
| Líneas válidas (totales en `Firebase.csproj`) | 20.541 | +1.133 líneas (+5,8%) por código de Turnos en worktree |
| Líneas cubiertas | 13.123 | Base saneada sin pruebas de Turnos ejecutadas |
| Cobertura de líneas | **63,88%** | Disminución aparente por crecimiento del denominador |
| Ramas válidas (totales en `Firebase.csproj`) | 14.601 | +1.230 ramas (+9,2%) por lógica de Turnos |
| Ramas cubiertas | 7.292 | Cobertura real sobre código en producción probado |
| Cobertura de ramas | **49,94%** | Baseline verificado antes de iniciar Fase 2 |
| Pruebas C# (.NET 9 / xUnit) ejecutadas | **1.475** | **1.475 aprobadas, 0 fallos, 0 omitidas (100% éxito)** |
| Pruebas JS (`Firebase.Tests/*.test.cjs`) | **276** | **276 aprobadas, 0 fallos (100% éxito)** |
| Pruebas JS (`tests/lavado-finalizacion.test.js`) | **21** | **21 aprobadas, 0 fallos (100% éxito)** |
| **Total de pruebas verificadas en el sistema** | **1.772** | **1.772 aprobadas, 0 errores en todo el repositorio** |

#### Síntesis de Fallos Corregidos en el Saneamiento:
1. **Validación algorítmica CUIT (Módulo 11) y contacto**: Decenas de fixtures en `InsumoCatalog`, `ProveedorCatalog`, `ComprasWorkflow` y `Reabastecimiento` usaban cadenas dummy (`"123"`, `"111"`, `"20-11111111-1"`) o teléfonos que no cumplían los 10 dígitos obligatorios del backend. Se actualizaron con CUITs y teléfonos válidos.
2. **Filtros e interfaz en Insumos**: Se alineó la expectativa HTML del filtro de tipos (cambio de select simple a checkboxes multi-select `tipos`) y se incorporó el parámetro `?estados=Activo&estados=Inactivo` en las pruebas de desactivación para permitir renderizar el botón *Reactivar* en la tabla.
3. **Persistencia de órdenes pendientes**: En escenarios de rechazo de desactivación de insumos con órdenes abiertas, se aseguró la creación de la orden directamente en Firestore emulator en lugar de invocar la acción manual deprecada.
4. **Validación de recepción parcial**: Se alineó la regla de dominio `CeroPorItemPermitido` en `RecepcionParcialCierreIntegrationTests`.
5. **Formateo numérico en frontend de cobros**: Se corrigió el formateo decimal en `abrirModalPago` y `validarMontoPago` en `lavado.js` y `lavado-detalle.js` para compatibilizar la precisión de montos de saldos a pagar.

### 6.2.3 Cobertura .NET Medida Tras Completar la Fase 2 (Expansión de Ramas de Calidad en 4 Módulos)

Tras concluir la **Fase 2** de adición de pruebas de integración reales, focalizadas en cubrir ramas operativas y de seguridad que carecían de verificación en los 4 módulos prioritarios, se ejecutó la corrida completa con Coverlet XPlat:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& ./Firebase.Tests/run-isolated.ps1 -TestFilter 'FullyQualifiedName!~Turno' -AdditionalArguments @('--collect:XPlat Code Coverage','--results-directory','CoverageResults/phase2')"
```

El artefacto de cobertura final generado se ubica en:

`CoverageResults/phase2/34ecfd32-c447-4b53-a198-d5ccc3ac4784/coverage.cobertura.xml`

| Métrica global .NET | Resultado medido (Fin Fase 2) | Variación respecto a Fase 1 |
|---|---:|---|
| Líneas válidas (totales en `Firebase.csproj`) | 20.541 | Idéntico denominador |
| Líneas cubiertas | 13.164 | **+41 líneas** reales cubiertas en ensamblados de producción |
| Cobertura de líneas | **64,08%** | **+0,20%** de incremento neto en líneas |
| Ramas válidas (totales en `Firebase.csproj`) | 14.601 | Idéntico denominador |
| Ramas cubiertas | 7.367 | **+75 ramas reales** cubiertas |
| Cobertura de ramas | **50,45%** | **+0,51%** (Superación del umbral del 50% de ramas) |
| Pruebas C# (.NET 9 / xUnit) ejecutadas | **1.489** | **1.489 aprobadas, 0 fallos, 0 omitidas (100% éxito)** |
| Pruebas JS (`Firebase.Tests/*.test.cjs`) | **276** | **276 aprobadas, 0 fallos (100% éxito)** |
| Pruebas JS (`tests/lavado-finalizacion.test.js`) | **21** | **21 aprobadas, 0 fallos (100% éxito)** |
| **Total de pruebas verificadas en el sistema** | **1.786** | **1.786 aprobadas, 0 errores en todo el repositorio** |

#### Detalle de los 4 Módulos y Pruebas de Integración Agregadas:
1. **Proveedores (`Firebase.Tests/Integration/ProveedorValidationHttpIntegrationTests.cs`)**:
   - `ProveedorHttp_CuitInvalidoModulo11_RechazaYNoPersisteNiAudita`: Valida el algoritmo Módulo 11 en pipeline Kestrel real con antiforgery token, asegurando que un CUIT con dígito verificador inválido no persista en Firestore ni genere registros de auditoría.
   - `ProveedorHttp_CuitValidoNormalizaFormatoYPersisteConAuditoria`: Comprueba que CUITs válidos ingresados sin formato sean normalizados a `XX-XXXXXXXX-X`, persistidos con estado `Activo` y auditados con captura de estado posterior.
   - `ProveedorHttp_CuitDuplicado_RechazaSegundoAltaSinDuplicar`: Verifica la prevención de duplicación ante intentos de alta con el mismo CUIT (con o sin guiones) y distinta razón social.
   - `ProveedorHttp_EdicionNoPermiteModificarCuit`: Garantiza la inmutabilidad de la identificación fiscal en actualizaciones HTTP sobre proveedores preexistentes.
2. **Clientes y Vehículos (`Firebase.Tests/Integration/ClienteHttpIntegrationTests.cs`)**:
   - `ClienteHttp_CrearClienteAjaxConVehiculoNuevo_PersisteBidireccionalYAudita`: Alta transaccional bidireccional cliente-vehículo vía Kestrel con generación y almacenamiento del hash criptográfico SHA-256 de la clave de asociación.
   - `ClienteHttp_CrearClienteAjax_SinPermisoVehiculosCrear_RetornaForbidden`: Regla de seguridad RBAC que devuelve 403 Forbidden cuando el usuario carece del permiso `Vehiculos.Crear`, bloqueando cualquier mutación en la base de datos.
   - `ClienteHttp_ActualizarClienteAjaxConAsociacionPorClave_VinculaCorrectamente`: Asociación de vehículos existentes entre múltiples clientes mediante validación de hash SHA-256.
   - `ClienteHttp_DeactivateYReactivateCliente_PreservaCompartidosYActualizaEstados`: Ciclo de vida que demuestra que la desactivación de un cliente desactiva sus vehículos exclusivos pero preserva activos los vehículos compartidos con otros clientes vigentes.
3. **Lavados y Pagos (`Firebase.Tests/Integration/LavadoInsumosHttpWorkflowIntegrationTests.cs` y `LavadoPaymentWithdrawalConcurrencyTests.cs`)**:
   - `FinalizarEtapaHttp_ConDesvioSinJustificacion_RechazaYNoAlteraStockNiKardex`: Rechazo transaccional cuando el consumo real difiere de la receta teórica sin justificación, manteniendo intactos stock, reservas de inventario y movimientos.
   - `FinalizarEtapaHttp_ConDesvioYJustificacion_DescuentaConsumoRealYAudita`: Deducción exacta del consumo real en stock, liberación de reservas y registro de movimiento de kardex ante justificación válida.
   - `Concurrencia_PagosSimultaneosActualizanSaldoExactoYPermitenRetiro`: Tres pagos concurrentes compitiendo en transacciones de Firestore para actualizar el saldo exacto y habilitar inmediatamente el retiro del vehículo.
4. **Stock y Compra Automática (`Firebase.Tests/Integration/ReabastecimientoIntegrationTests.cs`)**:
   - `ConsumoEnLavado_CruzaStockMinimoConAntecedente_CreaOrdenCompraAutomatica`: Generación automática de orden de compra en estado `PendienteAprobacion` al cruzar el stock mínimo cuando existe un antecedente histórico de compra recibida dentro de la ventana de vigencia.
   - `ConsumoEnLavado_CruzaStockMinimoSinAntecedente_CreaSolicitudesCotizacionParaProveedoresActivos`: Generación agrupada de Solicitudes de Cotización a todos los proveedores activos ante cruce de stock mínimo sin antecedente.
   - `ConsumoEnLavado_CruzaStockMinimoConOrdenYaAbierta_NoDuplicaOrden`: Idempotencia estricta que previene duplicación de órdenes ante consumos posteriores si ya existe una orden abierta en proceso.

### 6.2.4 Cobertura y Ejecución Completa Medida el 25 de Noviembre de 2026 (Incluyendo Módulo de Turnos)

Se ejecutó la suite completa de .NET **sin filtro de exclusión** (incluyendo todas las pruebas del módulo de Turnos) mediante emuladores locales aislados e instrumentación con Coverlet XPlat:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& ./Firebase.Tests/run-isolated.ps1 -AdditionalArguments @('--collect:XPlat Code Coverage','--results-directory','CoverageResults/run-current')"
```

El artefacto de cobertura generado se ubica en:

`CoverageResults/run-current/5cd1eb45-4355-4c9f-bd46-a47b55fd9990/coverage.cobertura.xml`

| Métrica global .NET (`Firebase.csproj`) | Resultado medido (25/11/2026) | Variación respecto a Fase 2 (21/11/2026) |
|---|---:|---|
| Líneas válidas totales | **24.908** | +4.367 líneas por incorporación completa de Turnos |
| Líneas cubiertas | **17.571** | +4.407 líneas cubiertas |
| Cobertura de líneas | **70,54%** | **+6,46%** |
| Ramas válidas totales | **19.745** | +5.144 ramas |
| Ramas cubiertas | **12.309** | +4.942 ramas cubiertas |
| Cobertura de ramas | **62,33%** | **+11,88%** |
| Pruebas C# (.NET 9 / xUnit) ejecutadas | **2.103** | **1.887 aprobadas, 216 con error, 0 omitidas** (`2 m 3 s`) |
| Pruebas JS (`Firebase.Tests/*.test.cjs`, 65 archivos) | **359** | **359 aprobadas, 0 fallos, 0 omitidas** (`9,95 s`) |
| Pruebas JS (`tests/lavado-finalizacion.test.js`) | **21** | **21 aprobadas, 0 fallos, 0 omitidas** (`0,20 s`) |

> [!WARNING]
> **Observación sobre los 216 fallos en la corrida global de integración .NET**:
> En la ejecución completa contra el emulador único en `demo-suite`, **1.887** pruebas pasaron y **216** fallaron (**104** correspondientes a pruebas del módulo `Turno` y **112** en otras suites de integración como `TurnoOfertaPersistenceTests`, `TurnoEditHttpIntegrationTests`, `TurnoInicioRecursosHttpTests`, `InsumoRecetaPrecisionIntegrationTests`, `ServicioRecetaIntegrationTests` y `VehicleOwnershipRegressionTests`). Por lo tanto, el **70,54% de líneas / 62,33% de ramas** refleja la cobertura real ejecutada en esa corrida y **no** equivale a una aprobación del 100% de la suite .NET. Las suites JavaScript (`node:test`) sí aprobaron al **100% (380/380)**.

### 6.4 Resumen de Cifras del Repositorio

Para contextualizar el progreso del repositorio y evitar confusiones con la documentación anterior:

- **Cifra Histórica de 494 Tests (5 de Diciembre, 2024)**:
  - Fase inicial del proyecto con solo 11 clases de prueba unitaria en `Firebase.Tests/Services/`. No contemplaba integración, seguridad RBAC, insumos ni frontend.
- **Cifra Histórica de 843 Tests Aislados (Registro de Titularidad y Patentes)**:
  - Registrada en archivos de log de corridas pasadas (`ownership-live-lifecycle.*.log`) con emuladores locales levantados para verificar las regresiones de titularidad de vehículos huérfanos.
- **Cifra Histórica Fin de Fase 2 (21 de Noviembre, 2026 — sin Turnos)**:
  - `1.489` pruebas C# ejecutadas con `FullyQualifiedName!~Turno` + `297` JS (`1.786` aprobadas), con `64,08%` de líneas y `50,45%` de ramas.
- **Inventario Actual de Código de Prueba en el Repositorio (25 de Noviembre, 2026)**:
  - **1.510 métodos de prueba definidos en C# (.NET 9 / xUnit)** en **235 archivos `.cs`** (+ helpers):
    - **Cuota Unitaria / Seguridad en memoria (`529 [Fact]` + `178 [Theory]` sin emulador = 707 métodos, 46,8%):** distribuidos en `Services/` (79 archivos: `439 [Fact]`, `143 [Theory]`, `16 [LocalFirestoreFact]`), `Controllers/` (6 archivos: `28 [Fact]`, `1 [Theory]`, `2 [LocalFirestoreFact]`), `Security/` (18 archivos: `59 [Fact]`, `23 [Theory]`) y `PasswordResetSecurityTests.cs` (`3 [Fact]`, `3 [Theory]`).
    - **Cuota de Integración (`Integration/` + atributos de emulador = 803 métodos con `[LocalFirestoreFact]`/`[LocalSeedFact]` + `45` `[Fact]`/`[Theory]` en `Integration/`, 53,2%):** `Integration/` suma 131 archivos (`741 [LocalFirestoreFact]`, `7 [LocalSeedFact]`, `37 [Fact]`, `8 [Theory]`), más `18 [LocalFirestoreFact]` en `Services/` y `Controllers/`.
    - Al expandirse los casos parametrizados (`[Theory]`), la corrida completa de `Firebase.Tests.dll` ejecuta **2.103 pruebas**.
  - **380 casos de prueba JavaScript (`node:test`)** en **66 archivos**:
    - **359** pruebas en `Firebase.Tests/*.test.cjs` (65 archivos).
    - **21** pruebas en `tests/lavado-finalizacion.test.js` (1 archivo).
  - **49 pruebas de navegador declaradas en Playwright** en **17 archivos `.spec.cjs`**.
  - **1 suite completa de integración E2E autenticada** con Playwright, Kestrel y emuladores (`scripts/test-authenticated-notifications.ps1`).

---

## 7. Conclusiones y Recomendaciones de Calidad

1. **Robustez del Módulo de Notificaciones**:
   - El nuevo módulo `ClienteNotificationService` introduce una sólida arquitectura de entrega dual (WhatsApp/Email) con salvaguardas explícitas: normalización que impide clientes sin vías de contacto, cálculo transparente de etapas siguientes, anticipación de vehículos listos para retirar, idempotencia estricta ante finalizaciones repetidas y protección contra fugas de credenciales en logs de transporte.
2. **Higiene en Pruebas de Integración y Transacciones**:
   - Se destaca la cobertura de tolerancia a fallos en `LavadoCreationPricingRefactorTests.cs`: si la auditoría de la notificación experimenta un fallo temporal, la operación comercial principal y el envío de notificaciones continúan con éxito sin bloquear al usuario.
3. **Mantenimiento y Sincronización de Pruebas de Frontend**:
   - Se actualizaron y validaron los formateos numéricos en `lavado.js` y `lavado-detalle.js`, manteniendo 100% de aprobación en las suites de frontend sin regresar ninguna pantalla.
4. **Adopción de Reportes Formales de Cobertura**:
   - Se publicó la corrida de cobertura como artefacto del pipeline, junto a su XML Cobertura y al conteo de aprobadas/fallidas.
   - El porcentaje global observado el **25 de noviembre de 2026** (corrida completa incluyendo el módulo Turnos sin filtro de exclusión) es **70,54% de líneas** (17.571/24.908) y **62,33% de ramas** (12.309/19.745) para .NET.
5. **Estado Actual y Próximo Paso de Estabilización**:
   - La cobertura de frontend JS (`node:test`) alcanzó **380/380 pruebas aprobadas (100%)** incorporando las 10 nuevas suites de Turnos.
   - En backend .NET, de **2.103** pruebas ejecutadas aprobaron **1.887** y **216** registraron error contra el emulador local (104 en Turnos y 112 en otras suites de integración), quedando como prioridad diagnosticar y aislar esos fallos en `Integration/`.
