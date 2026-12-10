# Documentación de Testing — Lavadero LavaFácil

> **Última actualización:** 2 de diciembre de 2026  
> **Rama de referencia:** `feat/estadisticas-reportes`  
> **Nota importante:** El benchmark de rendimiento `PagosReportesRendimientoMilLavados` está aislado mediante `[PagosBenchmarkFact]` y **solo** debe ejecutarse de forma explícita con la variable de entorno `RUN_PAGOS_BENCHMARK=1` (ver sección [3.6](#36-benchmark-aislado-de-rendimiento-1000-lavados)). En ejecuciones normales queda omitido automáticamente para no mezclar pruebas funcionales con mediciones de carga local.

---

## Índice

1. [Resumen ejecutivo](#1-resumen-ejecutivo)
2. [Requisitos previos (PC nueva sin copiar archivos)](#2-requisitos-previos-pc-nueva-sin-copiar-archivos)
3. [Cómo ejecutar cada tipo de prueba](#3-cómo-ejecutar-cada-tipo-de-prueba)
4. [Organización e inventario actual de pruebas](#4-organización-e-inventario-actual-de-pruebas)
5. [Evidencia de ejecución y cobertura](#5-evidencia-de-ejecución-y-cobertura)
6. [Límites conocidos del entorno de pruebas](#6-límites-conocidos-del-entorno-de-pruebas)
7. [Propuestas de mejora y nuevas pruebas de alto valor](#7-propuestas-de-mejora-y-nuevas-pruebas-de-alto-valor)

---

## 1. Resumen ejecutivo

La suite de **Lavadero LavaFácil** combina pruebas unitarias, pruebas de integración HTTP contra emuladores locales de Firebase (Firestore y Auth), pruebas unitarias de lógica JavaScript/UI, pruebas de navegador con Playwright y un flujo E2E autenticado en vivo.

### Inventario verificado en el repositorio (02/12/2026)

| Capa / Tecnología | Cantidad de archivos | Casos / Atributos contados | Propósito principal |
|---|---:|---:|---|
| **Backend C# (`.cs` en `Firebase.Tests`)** | 255 | 1.629 atributos de prueba | Lógica de negocio, seguridad, controladores e integración HTTP |
| — `[Fact]` (unitarias / rápidas) | — | 645 | Servicios, helpers, validaciones, URLs y lógica pura |
| — `[Theory]` (parametrizadas) | — | 185 | Casos múltiples de cálculo, formatos, permisos y validaciones |
| — `[LocalFirestoreFact]` (integración emulador) | — | 793 | Flujos completos con Firestore/Auth emulados y `WebApplicationFactory` |
| — `[LocalSeedFact]` (semillas locales) | — | 7 | Verificación de datos semilla en entorno local |
| — `[PagosBenchmarkFact]` (benchmark aislado) | — | 1 | Rendimiento con 1.000 lavados sobre emulador local |
| **JavaScript (`node:test`)** | 71 | 348+ casos | Regresiones UI, modales, paginación silenciosa, filtros y renderizado |
| — `Firebase.Tests/*.test.cjs` | 69 | 336 `test(...)` | Lógica cliente, vistas Razor, botones, modales y accesibilidad |
| — `tests/lavado-finalizacion.test.js` | 1 | 12 `test(...)` | Reglas de finalización de lavado y consumo de insumos |
| — `tests/browser/reportes-ui.test.cjs` | 1 | 12 combinaciones | Renderizado de reportes en 3 vistas, 2 anchos y 2 temas |
| **Navegador Playwright (`tests/browser/*.spec.cjs`)** | 18 | 58 `test(...)` | Navegación, paginación silenciosa, solicitudes, notificaciones y UI |
| **E2E autenticado en vivo (`scripts/`)** | 1 flujo | 1 script PowerShell + CJS | Smoke autenticado real contra la app y notificaciones en vivo |

> **Nota sobre archivos secretos excluidos de Git:** Para ejecutar pruebas automatizadas (unitarias, integración con emuladores, `node:test` y Playwright) **no** se necesitan `appsettings.json` ni `Utils/loginmvc.json`. Esos dos archivos solo hacen falta para levantar el sistema completo contra el proyecto real de Firebase en la nube.

---

## 2. Requisitos previos (PC nueva sin copiar archivos)

Si necesitas correr las pruebas en otra computadora Windows que solo tiene **Visual Studio Code** (sin copiar archivos secretos ni carpetas pesadas desde otra PC), sigue estos pasos en orden:

### Checklist rápido de instalación

| Herramienta | Para qué sirve | Cómo instalarla en Windows (PowerShell / web) |
|---|---|---|
| **Git** | Clonar el repositorio | `winget install Git.Git` |
| **.NET 9 SDK** | Compilar y correr las pruebas C# (`Firebase.Tests`) | `winget install Microsoft.DotNet.SDK.9` |
| **Node.js LTS (v20 o v22)** | Correr pruebas `node:test`, CSS Tailwind y Playwright | `winget install OpenJS.NodeJS.LTS` |
| **Java 21 JDK** | Ejecutar el emulador local de Firestore/Auth (`cloud-firestore-emulator`) | `winget install EclipseAdoptium.Temurin.21.JDK` |

> Luego de instalar estas herramientas, **cierra y vuelve a abrir la terminal** para que Windows reconozca `git`, `dotnet`, `node`, `npm` y `java`.

### Preparación única del repositorio en la PC nueva

1. **Clonar el proyecto y entrar a la carpeta:**
   ```powershell
   git clone <URL_DEL_REPOSITORIO> Aplicacion-Lavadero
   cd Aplicacion-Lavadero
   ```

2. **Restaurar paquetes .NET:**
   ```powershell
   dotnet restore
   ```

3. **Instalar dependencias Node de la raíz (Playwright y Tailwind):**
   > `playwright.config.cjs` configura `PLAYWRIGHT_BROWSERS_PATH` en `.local\playwright-browsers`. Define esa variable antes de instalar Chromium para que Playwright encuentre el binario en la ruta esperada:
   ```powershell
   npm install
   $env:PLAYWRIGHT_BROWSERS_PATH = '.local\playwright-browsers'
   npx playwright install chromium
   ```

4. **Preparar el emulador local de Firebase (si la carpeta `.local/firebase-emulator` no existe todavía):**
   El script `Firebase.Tests/run-isolated.ps1` usa una instalación local aislada en `.local\firebase-emulator\` (puerto Firestore `8190` y puerto Auth `9199`, Java 21 y `cloud-firestore-emulator-v1.22.0.jar`). Como `.local` está ignorado por Git, en una PC nueva debes crear esa estructura desde cero:
   - **Crear las carpetas e instalar `firebase-tools`:**
     ```powershell
     New-Item -ItemType Directory -Force .local\firebase-emulator\npm, .local\firebase-emulator\home, .local\firebase-emulator\jdk | Out-Null
     npm --prefix .local\firebase-emulator\npm install firebase-tools
     ```
   - **Descargar el emulador de Firestore dentro de `.local\firebase-emulator\home` y verificar el `.jar` descargado:**
     ```powershell
     $oldUserProfile = $env:USERPROFILE
     $oldHome = $env:HOME
     $env:USERPROFILE = (Resolve-Path .local\firebase-emulator\home).Path
     $env:HOME = $env:USERPROFILE
     .\.local\firebase-emulator\npm\node_modules\.bin\firebase.cmd setup:emulators:firestore
     $env:USERPROFILE = $oldUserProfile
     $env:HOME = $oldHome
     Get-ChildItem .local\firebase-emulator\home\.cache\firebase\emulators
     ```
   - **Vincular tu Java 21 del sistema para que `run-isolated.ps1` lo encuentre automáticamente** (no requiere permisos de administrador):
     ```powershell
     $javaExe = (Get-Command java.exe).Source
     $jdkRoot = Split-Path (Split-Path $javaExe -Parent) -Parent
     cmd /c mklink /J ".local\firebase-emulator\jdk\jdk-21.0.13.0.2+1" "$jdkRoot"
     ```
   - **Nota sobre la versión del `.jar`:** Si `firebase setup:emulators:firestore` descargó un archivo distinto a `cloud-firestore-emulator-v1.22.0.jar`, pasa su ruta al ejecutar las pruebas con `-EmulatorJar`:
     ```powershell
     powershell -ExecutionPolicy Bypass -File Firebase.Tests\run-isolated.ps1 -EmulatorJar ".local/firebase-emulator/home/.cache/firebase/emulators/<NOMBRE_DEL_JAR>" -TestFilter "FullyQualifiedName~TurnoNoShowInicioIntegrationTests"
     ```

---

## 3. Cómo ejecutar cada tipo de prueba

Esta guía está pensada para ejecutar cada grupo de pruebas de forma directa, sin necesidad de conocer detalles internos del framework.

### 3.1. Pruebas rápidas de C# (sin emulador)

Sirven para validar reglas de negocio, cálculos, seguridad, validaciones de fechas y controladores sin levantar base de datos.

- **Ejecutar todas las pruebas unitarias rápidas:**
  ```powershell
  dotnet test Firebase.Tests\Firebase.Tests.csproj --filter "Category!=LocalFirestore&Category!=LocalSeed&Category!=PagosBenchmark"
  ```
- **Ejecutar una clase o archivo específico (ejemplo: `ConfiguracionServiceTests`):**
  ```powershell
  dotnet test Firebase.Tests\Firebase.Tests.csproj --filter "FullyQualifiedName~ConfiguracionServiceTests"
  ```
- **Ejecutar un único método de prueba:**
  ```powershell
  dotnet test Firebase.Tests\Firebase.Tests.csproj --filter "FullyQualifiedName~NombreDelMetodo"
  ```

### 3.2. Pruebas de integración con emuladores locales (`run-isolated.ps1`)

Es la forma recomendada y segura de probar flujos reales (HTTP, controladores, Firestore, Auth, Turnos, Kardex, Insumos, Reportes y Pagos). El script levanta sus propios emuladores en puertos aislados (`8190` y `9199`) y los apaga al terminar.

- **Ejecutar una suite completa de integración (ejemplo: Estadísticas y Pagos):**
  ```powershell
  powershell -ExecutionPolicy Bypass -File Firebase.Tests\run-isolated.ps1 -TestFilter "Estadisticas|ReportesDashboard|PagosReportes|HistorialPagos|Informes|ExportacionInformesServiceTests"
  ```
- **Ejecutar pruebas de Turnos (No-Show / Scheduler / Adelanto):**
  ```powershell
  powershell -ExecutionPolicy Bypass -File Firebase.Tests\run-isolated.ps1 -TestFilter "TurnoNoShowIntegrationTests|TurnoNoShowInicioIntegrationTests|TurnoNoShowSchedulerIntegrationTests|TurnoAdelantoLavadoFlowIntegrationTests"
  ```
- **Ejecutar pruebas de Insumos, Kardex, Compras y Órdenes:**
  ```powershell
  powershell -ExecutionPolicy Bypass -File Firebase.Tests\run-isolated.ps1 -TestFilter "OrdenesHttpIntegrationTests|ComprasWorkflowIntegrationTests|InsumoCatalogIntegrationTests|InsumosStockIntegrationTests|ReabastecimientoIntegrationTests|KardexHttpIntegrationTests"
  ```
- **Ejecutar toda la suite de integración (tarda varios minutos):**
  ```powershell
  powershell -ExecutionPolicy Bypass -File Firebase.Tests\run-isolated.ps1
  ```

### 3.3. Pruebas JavaScript de interfaz y lógica cliente (`node:test`)

Verifican rápidamente vistas Razor, modales, botones, paginación sin toast falso, validación de formularios y scripts cliente sin levantar servidor.

- **Ejecutar una prueba puntual (ejemplo: regresiones UI y modales de vehículos):**
  ```powershell
  node --test Firebase.Tests\UiFixesRegression.test.cjs Firebase.Tests\VehiculoCatalogueReviewModalRegression.test.cjs Firebase.Tests\FormButtons.test.cjs
  ```
- **Ejecutar pruebas de finalización de lavado:**
  ```powershell
  node --test tests\lavado-finalizacion.test.js
  ```
- **Ejecutar todas las pruebas `.test.cjs` de `Firebase.Tests`:**
  ```powershell
  node --test Firebase.Tests\*.test.cjs
  ```
- **Ejecutar chequeo visual de reportes en 3 vistas, 2 anchos y 2 temas:**
  ```powershell
  node tests\browser\reportes-ui.test.cjs
  ```

### 3.4. Pruebas E2E / de navegador con Playwright

Simulan un usuario real navegando en Chromium (escritorio/móvil, solicitudes HTTP, notificaciones y catálogos).

- **Ejecutar toda la suite de Playwright (definida en `package.json`):**
  ```powershell
  npm run test:e2e
  ```
- **Ejecutar Playwright viendo el navegador en pantalla:**
  ```powershell
  npm run test:e2e:headed
  ```
- **Ejecutar archivos `.spec.cjs` específicos:**
  ```powershell
  .\node_modules\.bin\playwright test tests\browser\requests.spec.cjs tests\browser\notifications-catalogue.spec.cjs tests\browser\notifications-operations.spec.cjs
  ```
- **Ejecutar pruebas en modo teléfono móvil:**
  ```powershell
  npm run test:e2e:mobile
  ```

### 3.5. Prueba E2E autenticada en vivo (`scripts/test-authenticated-notifications.ps1`)

Prueba el sistema levantado con autenticación y entrega de notificaciones en tiempo real.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\test-authenticated-notifications.ps1
```

### 3.6. Benchmark aislado de rendimiento (1.000 lavados)

Solo debe ejecutarse cuando se quiera medir el tiempo de procesamiento de `PagosReportes` con 1.000 lavados sobre el emulador local:

```powershell
$env:RUN_PAGOS_BENCHMARK = '1'
powershell -ExecutionPolicy Bypass -File Firebase.Tests\run-isolated.ps1 -TestFilter "FullyQualifiedName~PagosReportesRendimientoMilLavados"
Remove-Item Env:RUN_PAGOS_BENCHMARK -ErrorAction SilentlyContinue
```

### 3.7. Problemas comunes y solución rápida

| Síntoma | Causa probable | Solución |
|---|---|---|
| El emulador no inicia o falla por puerto ocupado | Quedó un proceso `java` o `firebase` abierto en `8190` o `9199` | Cerrar procesos huérfanos de `java.exe` y reintentar `run-isolated.ps1` |
| Error `dotnet` o falta de SDK | Se instaló .NET pero no se reinició la terminal, o falta .NET 9 | Ejecutar `dotnet --info`; reiniciar VS Code / PowerShell |
| Error de Playwright al abrir Chromium | Faltan los binarios del navegador | Ejecutar `npx playwright install chromium` |
| Error `EPERM` al ejecutar comandos Node en Windows | Bloqueo temporal de directorio o antivirus | Reintentar el mismo comando o cerrar procesos que usen `node_modules` |

---

## 4. Organización e inventario actual de pruebas

### 4.1. Distribución en `Firebase.Tests` (255 archivos `.cs`)

| Carpeta / Área | Archivos `.cs` | Qué cubre actualmente |
|---|---:|---|
| `Firebase.Tests/Services/` | 87 | Cálculos de estadísticas, rotación de stock, fronteras horarias, configuración, clientes, vehículos, turnos, lavados, insumos, cotizaciones, órdenes, exportación PDF/Excel |
| `Firebase.Tests/Integration/` | 135 | Endpoints HTTP, flujos completos de Turnos (No-Show, adelanto por WhatsApp → lavado), Compras, Kardex, Proveedores, Cotizaciones, Órdenes, Reportes y Pagos |
| `Firebase.Tests/Security/` | 19 | Claims, permisos por rol, refresco en tiempo real HTTP sin re-login (`PermissionLiveRefreshHttpTests`), protección de endpoints |
| `Firebase.Tests/Controllers/` | 11 | Respuestas MVC, redirecciones, validación de modelos y códigos de estado |
| Raíz `Firebase.Tests/` | 3 | `PasswordResetSecurityTests.cs`, utilidades y fixtures compartidos |

### 4.2. Cobertura funcional clave agregada o reforzada recientemente

- **Estadísticas, Reportes, Pagos e Informes (`/Reportes`, `/PagosReportes`, `/Informes`):**
  - Inferencia del saldo inicial de stock para el cálculo de **Rotación estimada de stock en el período** (`EstadisticasCalculoTests`, `EstadisticasPanelTests`).
  - Validación preventiva de rangos de fechas (`Desde` / `Hasta`), filtro por medio de pago, botón `Limpiar filtros` y exportación PDF en A4 horizontal.
  - Pruebas de historial y reportes de pagos (`PagosReportesTests`, `HistorialPagos*`) y exportación de informes (`ExportacionInformesServiceTests`).
- **Turnos (`/Turnos` y `/Turnos/Detalle/{id}`):**
  - Gestión de reservas, cálculo y acreditación de adelantos, transición automática/manual a `No-Show` (`TurnoNoShowIntegrationTests`, `TurnoNoShowSchedulerIntegrationTests`).
- **Insumos, Kardex, Proveedores, Cotizaciones y Órdenes:**
  - Agrupación e historial de movimientos en Kardex (`KardexHttpIntegrationTests`).
  - Flujos de proveedores, bloqueo de CUIT tras creación, validación de email y modal en cotizaciones, motivos de cancelación y selección concurrente en órdenes de compra.
  - Permisos granulares de acceso en el módulo de Insumos (`InsumosPermisosHttpIntegrationTests`).
- **Clientes, Vehículos y Navegación UI:**
  - Paginación y búsqueda silenciosas (sin disparar toast de *"Filtros aplicados."* al paginar).
  - Edición de vehículos con campos de solo lectura salvo `Color` (incluyendo color personalizado), flujo de agregar vehículo y modal de revisión de aprobaciones (`UiFixesRegression.test.cjs`, `VehiculoCatalogueReviewModalRegression.test.cjs`).
- **Seguridad y Autenticación:**
  - Refresco en tiempo real de roles y permisos sin requerir cierre de sesión manual, redirección a `/login` tras verificación de cuenta y seguridad de restablecimiento de contraseña (`PermissionClaimsTests`, `PasswordResetSecurityTests`).

---

## 5. Evidencia de ejecución y cobertura

### 5.1. Corridas verificadas directamente (02/12/2026 — rama `feat/estadisticas-reportes`)

| Alcance ejecutado | Comando / Runner | Resultado observado |
|---|---|---|
| Compilación del proyecto principal | `dotnet build Firebase.csproj --no-restore` | **0 errores** |
| Configuración del sistema | `dotnet test` (`ConfiguracionServiceTests`) | **78 pasadas**, 0 fallidas |
| Estadísticas, cálculo de rotación y pagos | `run-isolated.ps1` (`EstadisticasPanelTests\|EstadisticasCalculoTests\|PagosReportesTests`) | **22 pasadas**, 0 fallidas, 1 omitida (`[PagosBenchmarkFact]`) |
| Kardex y Pagos | `run-isolated.ps1` (`KardexHttpIntegrationTests\|PagosReportesTests`) | **13 pasadas**, 0 fallidas, 1 omitida (`[PagosBenchmarkFact]`) |
| Suite completa de Reportes, Pagos e Informes | `run-isolated.ps1` (`Estadisticas\|ReportesDashboard\|PagosReportes\|HistorialPagos\|Informes\|ExportacionInformesServiceTests`) | **79 pasadas**, 0 fallidas, 1 omitida (`[PagosBenchmarkFact]`) |
| Compras, Órdenes, Insumos y Reabastecimiento | `run-isolated.ps1` (`OrdenesHttpIntegrationTests\|ComprasWorkflowIntegrationTests\|InsumoCatalogIntegrationTests\|InsumosStockIntegrationTests\|ReabastecimientoIntegrationTests`) | **133 pasadas**, 0 fallidas |
| Permisos de Insumos | `run-isolated.ps1` (`InsumosPermisosHttpIntegrationTests`) | **5 pasadas**, 0 fallidas |
| Autenticación, claims y contraseñas | `dotnet test` (suites de Auth/Roles) | **123 pasadas**, 0 fallidas |
| Cotizaciones, Proveedores y links/URLs | `run-isolated.ps1` (5 suites) + unitarias de URL | **30 pasadas** (emulador) + **53 pasadas** (unitarias) |
| Lavados (4 suites) | `run-isolated.ps1` | **43 pasadas**, 0 fallidas |
| Turnos No-Show, Inicio y Scheduler | `run-isolated.ps1` (`TurnoNoShowIntegrationTests\|TurnoNoShowInicioIntegrationTests\|TurnoNoShowSchedulerIntegrationTests`) | **13 pasadas**, 0 fallidas *(las 3 fallas previas de `TurnoNoShowInicioIntegrationTests` fueron corregidas)* |
| Flujo Turno + Adelanto WhatsApp → Lavado y Refresco de Permisos en Vivo | `run-isolated.ps1` (`TurnoAdelantoLavadoFlowIntegrationTests\|PermissionLiveRefreshHttpTests`) | **2 pasadas**, 0 fallidas |
| Estadísticas (fronteras horarias ART/UTC e inferencia de saldo inicial) | `dotnet test` (`EstadisticasCalculoTests\|EstadisticasPanelTests` unitarias) | **19 pasadas**, 0 fallidas, 1 omitida (`[LocalFirestoreFact]`) |
| Regresiones UI, formularios y finalización (`node:test`) | `node --test` (`lavado-finalizacion`, `UiFixesRegression`, `VehiculoCatalogueReviewModalRegression`, `FormButtons`) | **43 pasadas**, 0 fallidas |
| Renderizado visual de reportes | `node tests/browser/reportes-ui.test.cjs` | **Pasó** (3 vistas, 2 anchos, 2 temas) |
| Playwright navegador (paginación silenciosa, solicitudes y notificaciones) | `playwright test` (`pagination-silent`, `requests`, `notifications-catalogue`, `notifications-operations`) | **23 pasadas**, 0 fallidas *(8 nuevas de paginación silenciosa)* |

### 5.2. Línea base histórica de cobertura (25/11/2026)

La última medición global completa con Coverlet se registró el **25/11/2026** (no se volvió a medir cobertura porcentual global el 02/12/2026):

- **Cobertura de líneas:** `70,54 %`
- **Cobertura de ramas:** `62,33 %`
- **Corrida completa de referencia en esa fecha:** 1.887 pasadas / 216 fallidas (principalmente suites antiguas o sensibles al entorno completo).

---

## 6. Límites conocidos del entorno de pruebas

1. **Login real con cookie de Firebase en producción:** La prueba de inicio de sesión real con cookie contra Firebase fue diferida por decisión de alcance; la cobertura actual valida claims, filtros y flujos autenticados mediante emulador y cookies de prueba.
2. **Benchmark de rendimiento local:** `PagosReportesRendimientoMilLavados` corre sobre el emulador local en memoria/disco y **no** equivale a latencias de Firestore en producción bajo red real.
3. **Costos y márgenes de insumos:** No forman parte del alcance actual del sistema ni tienen pruebas asociadas.

---

## 7. Propuestas de mejora y nuevas pruebas de alto valor

### 7.1. Mejoras implementadas y verificadas (02/12/2026)

| Prioridad | Mejora | Qué cubre | Ubicación |
|---|---|---|---|
| **P1** | **Corrección de `TurnoNoShowInicioIntegrationTests`** | Alinea las aserciones con la tolerancia mínima/fallback de 5 minutos y pasa `4/4` en emulador | `Firebase.Tests/Integration/TurnoNoShowInicioIntegrationTests.cs` |
| **P1** | **Flujo Turno + Oferta de Adelanto (WhatsApp) → Lavado** | Prueba transaccional de oferta aceptada por WhatsApp y conversión posterior a lavado activo | `Firebase.Tests/Integration/TurnoAdelantoLavadoFlowIntegrationTests.cs` |
| **P1** | **Fronteras horarias UTC vs Argentina e inferencia de saldo inicial** | Valida cortes de medianoche `America/Argentina/Buenos_Aires` e inferencia sin snapshot previo | `Firebase.Tests/Services/EstadisticasCalculoTests.cs` |
| **P2** | **Suite Playwright de paginación silenciosa** | Verifica en 8 vistas (`Auditoria`, `Cliente`, `Vehiculo`, `Personal`, `Servicio`, `PaqueteServicio`, `Lavados`, `Turnos`) que paginar no dispara toast y filtrar sí | `tests/browser/pagination-silent.spec.cjs` |
| **P2** | **Concurrencia en órdenes de compra y stock** *(ya cubierta)* | Validada mediante `Task.WhenAll` en aprobaciones y recepciones concurrentes | `Firebase.Tests/Integration/OrdenesHttpIntegrationTests.cs` |
| **P2** | **Refresco en vivo de permisos HTTP sin re-login** | Prueba `CookieAuthenticationEvents.OnValidatePrincipal` + `RolService` revocando y restaurando permisos con la misma cookie | `Firebase.Tests/Security/PermissionLiveRefreshHttpTests.cs` |
| **P3** | **Pipeline CI por capas en GitHub Actions** | Ejecuta compilación `.NET`, unitarias rápidas, regresiones `node:test` vigentes y Playwright Chromium | `.github/workflows/ci.yml` |

### 7.2. Pendientes futuros recomendados

| Prioridad | Pendiente | Qué problema previene | Dónde actuar |
|---|---|---|---|
| **P2** | **Limpiar/actualizar tests JS históricos desfasados** | `VehiculoClienteModalsRegression.test.cjs` y `filter-success.spec.cjs` mantienen aserciones anteriores a cambios de UI recientes | `Firebase.Tests/*.test.cjs`, `tests/browser/filter-success.spec.cjs` |
| **P3** | **Job de integración con emulador Firestore/Auth en CI** | Automatiza la ejecución de `[LocalFirestoreFact]` en Linux dentro de GitHub Actions | `.github/workflows/ci.yml` |
