# Manual de Usuario — Lavadero LavaFácil

> **Última actualización:** 2 de diciembre de 2026  
> Manual operativo para administradores, personal de recepción/operación y clientes del sistema **Lavadero LavaFácil**.

---

## Índice

1. [Primeros pasos y navegación general](#1-primeros-pasos-y-navegación-general)
2. [Roles y permisos](#2-roles-y-permisos)
3. [Clientes y vehículos](#3-clientes-y-vehículos)
4. [Servicios y paquetes](#4-servicios-y-paquetes)
5. [Lavados y operación diaria](#5-lavados-y-operación-diaria)
6. [Gestión de turnos](#6-gestión-de-turnos)
7. [Notificaciones del sistema](#7-notificaciones-del-sistema)
8. [Insumos, stock y compras](#8-insumos-stock-y-compras)
9. [Personal, configuración y auditoría](#9-personal-configuración-y-auditoría)
10. [Uso de WhatsApp para clientes](#10-uso-de-whatsapp-para-clientes)
11. [Estadísticas, pagos e informes](#11-estadísticas-pagos-e-informes)
12. [Problemas frecuentes y recomendaciones](#12-problemas-frecuentes-y-recomendaciones)
13. [Glosario de términos](#13-glosario-de-términos)

---

## 1. Primeros pasos y navegación general

### 1.1. Inicio de sesión y verificación de cuenta

1. Ingrese a la pantalla de acceso del sistema (`/login`).
2. Introduzca su correo electrónico y contraseña registrados.
3. Si acaba de crear su cuenta o verificar su correo mediante el enlace recibido, el sistema lo redirigirá automáticamente a `/login` para iniciar sesión de forma segura.
4. Si olvidó su contraseña, utilice la opción **¿Olvidó su contraseña?** en la pantalla de inicio de sesión para recibir un enlace de recuperación.

### 1.2. Barra superior y menú lateral

Al ingresar verá:

- **Barra superior:**
  - Acceso al panel de **Notificaciones** (icono de campana).
  - Indicador o aviso de **Stock crítico** cuando algún insumo alcanza su umbral mínimo.
  - Selector de **tema claro / oscuro**.
  - Menú de usuario y cierre de sesión.
- **Menú lateral (orden visible según sus permisos):**
  1. **Informes analíticos** (`/Informes`) — *solo Administrador*
  2. **Estadísticas y reportes** (`/Reportes`)
  3. **Historial de pagos** (`/PagosReportes`)
  4. **Lavados**
  5. **Turnos**
  6. **Clientes**
  7. **Vehículos**
  8. **Servicios**
  9. **Paquetes**
  10. **Personal**
  11. **Auditoría**
  12. **Configuración**
  13. **Roles y Permisos**
  14. **Insumos y Stock**

> **Nota de experiencia de uso:** Al cambiar de página en cualquier tabla del sistema (Clientes, Vehículos, Kardex, Personal, Pagos, etc.), la navegación es silenciosa: no se muestran notificaciones emergentes de *"Filtros aplicados."* por el simple cambio de página. Los avisos solo aparecen cuando usted aplica o limpia filtros explícitamente o guarda una acción.

---

## 2. Roles y permisos

El acceso a cada módulo se controla mediante roles y permisos granulares:

| Rol | Alcance habitual |
|---|---|
| **Administrador** | Acceso completo al sistema, incluyendo **Informes analíticos**, **Configuración**, **Roles y Permisos**, **Auditoría** y gestión de compras/stock. |
| **Personal / Empleado** | Acceso operativo a los módulos habilitados para su rol (por ejemplo: **Lavados**, **Turnos**, **Clientes**, **Vehículos**, **Insumos y Stock**, **Reportes**). |
| **Cliente** | Acceso a sus vehículos, reservas y seguimiento (según canal web o WhatsApp). |

### Actualización de permisos en tiempo real

Si un administrador modifica los permisos de un rol desde **Roles y Permisos**, los cambios se reflejan en tiempo real para los usuarios conectados sin necesidad de cerrar sesión y volver a ingresar. Si un usuario pierde acceso a una pantalla, el sistema restringe la acción de inmediato.

---

## 3. Clientes y vehículos

### 3.1. Gestión de clientes

En el módulo **Clientes** puede:
- Buscar clientes por nombre, documento, teléfono o correo.
- Navegar entre páginas con los controles inferiores (`< 1 2 >`).
- Registrar nuevos clientes mediante el botón **Agregar**.
- Consultar el detalle del cliente y sus vehículos asociados, o editar/desactivar registros según permisos.

### 3.2. Gestión de vehículos

En el módulo **Vehículos** puede:
- Listar todos los vehículos registrados, filtrarlos y paginar de forma silenciosa.
- Usar el botón **Agregar** para asociar un vehículo nuevo a un cliente (patente, marca, modelo, tipo, color).
- **Color personalizado:** Si el color del vehículo no figura en la lista predefinida, puede seleccionar la opción de color personalizado e ingresar el nombre exacto.
- **Regla de edición de vehículo:** Al editar un vehículo existente, los datos estructurales (como patente, marca y modelo) permanecen en **solo lectura** para preservar la integridad del historial; el campo habilitado para modificación directa es **Color**.
- **Aprobaciones de catálogo:** Cuando un vehículo o solicitud requiere validación, puede revisarla desde el **modal de aprobaciones** sin salir del listado, aprobando o rechazando con confirmación clara.

---

## 4. Servicios y paquetes

- **Servicios:** Permite crear, editar y activar/desactivar servicios individuales (por ejemplo, lavado simple, lavado completo, limpieza de tapizados), definiendo precio base, duración estimada y tipo de vehículo aplicable.
- **Paquetes:** Permite agrupar varios servicios bajo una tarifa promocional o combo operativo para agilizar la carga en recepción.

---

## 5. Lavados y operación diaria

Desde **Lavados** se gestiona el ciclo operativo completo de cada vehículo que ingresa al lavadero:

1. **Registro de ingreso:** Seleccione cliente, vehículo, servicios o paquete (o inicie el lavado directamente desde un turno confirmado).
2. **Seguimiento de estado:** Actualice el estado del lavado (en espera, en proceso, listo para retirar, finalizado/entregado).
3. **Finalización y consumo de insumos:** Al finalizar un lavado, el sistema descuenta automáticamente del stock los insumos configurados por fórmula/consumo y registra el movimiento correspondiente en el Kardex.
4. **Cobro y comprobante:** Registre el pago total o restante (efectivo, transferencia, tarjeta u otros medios configurados) y emita el comprobante correspondiente.

---

## 6. Gestión de turnos

El módulo **Turnos** (`/Turnos`) permite administrar reservas programadas antes de que el vehículo ingrese a pista.

### 6.1. Listado y detalle de turnos

- En `/Turnos` puede consultar los turnos por fecha, estado o cliente.
- Al abrir un turno específico (`/Turnos/Detalle/{id}`), accede a:
  - Datos del cliente, vehículo y servicios/paquetes reservados.
  - Horario programado y estado actual del turno.
  - Información financiera del **adelanto** (seña) requerido o acreditado.
  - Acciones disponibles según el estado (confirmar, iniciar lavado, registrar pago de adelanto, cancelar o marcar **No-Show**).

### 6.2. Adelantos y acreditación en el lavado

- Cuando un turno requiere **adelanto**, el sistema calcula el monto correspondiente y permite registrar su cobro.
- Al convertir el turno en un **lavado**, el adelanto ya abonado se acredita automáticamente para que en caja solo se cobre el saldo pendiente.

### 6.3. Control de inasistencias (`No-Show`)

- Si un cliente no se presenta dentro del margen de tolerancia configurado, el turno puede pasar a estado **No-Show**:
  - **Automático:** Un proceso programado revisa los turnos vencidos sin ingreso y los marca como `No-Show` según la tolerancia definida en **Configuración**.
  - **Manual:** El personal autorizado puede marcar el estado desde el detalle del turno cuando corresponda.

---

## 7. Notificaciones del sistema

El panel de notificaciones (campana en la barra superior) centraliza alertas operativas importantes:

- Avisos de **stock bajo o crítico** de insumos.
- Eventos vinculados a **lavados**, **turnos** o **solicitudes/aprobaciones** pendientes.
- Posibilidad de marcar notificaciones como leídas de forma individual o masiva y filtrar por categoría o estado.

---

## 8. Insumos, stock y compras

El módulo **Insumos y Stock** unifica la navegación del abastecimiento en pestañas/accesos integrados según sus permisos:

### 8.1. Catálogo de insumos y alertas

- Alta y edición de insumos (nombre, unidad de medida, stock actual, stock mínimo, categoría).
- Visualización inmediata en la barra superior cuando algún insumo entra en **stock crítico**.

### 8.2. Kardex (movimientos de stock)

- Registra cada entrada (compra/ajuste positivo) y salida (consumo de lavado/ajuste negativo).
- Los movimientos se muestran **agrupados** para facilitar la lectura por fecha/operación sin perder el detalle individual de cada ajuste o consumo.

### 8.3. Proveedores

- Alta, consulta y edición de proveedores (razón social, CUIT, contacto, email, insumos asociados).
- **Bloqueo de CUIT:** Una vez creado el proveedor, el campo **CUIT** queda bloqueado en modo edición para evitar inconsistencias fiscales e históricas.

### 8.4. Cotizaciones

- Permite solicitar y registrar presupuestos de proveedores mediante un **modal dedicado**.
- Valida el formato del **correo electrónico** del proveedor antes de enviar o guardar solicitudes para evitar fallos silenciosos de envío.

### 8.5. Órdenes de compra y recepción

- Generación de órdenes de compra a partir de insumos a reponer o cotizaciones aprobadas.
- Soporte para **selección concurrente** mediante casillas de verificación al operar múltiples ítems o recepciones.
- **Cancelación con motivo:** Al cancelar una orden de compra, el sistema solicita registrar el motivo de cancelación para dejar trazabilidad en auditoría.
- Al recibir una orden, el stock se incrementa automáticamente y genera el asiento correspondiente en el **Kardex**.

---

## 9. Personal, configuración y auditoría

- **Personal:** Alta y gestión de empleados, vinculación de usuario, estado activo/inactivo y rol asignado.
- **Roles y Permisos:** Creación y ajuste fino de permisos por módulo/acción con impacto en tiempo real.
- **Configuración:** Parámetros generales del lavadero (horarios de atención, tolerancias de turnos/No-Show, porcentajes de adelanto, umbrales de alertas).
- **Auditoría:** Registro cronológico de acciones críticas realizadas en el sistema (quién hizo qué cambio y cuándo).

---

## 10. Uso de WhatsApp para clientes

Los clientes pueden interactuar con el asistente de **WhatsApp** de Lavadero LavaFácil para consultar y gestionar su atención sin necesidad de llamar por teléfono:

- **Consultar el estado de su lavado:** Saber si el vehículo sigue en proceso o ya está listo para retirar.
- **Consultar y gestionar turnos:** Solicitar disponibilidad, reservar un turno o consultar una reserva existente directamente desde el chat.
- **Consultas frecuentes:** Horarios de atención, ubicación, servicios disponibles y precios orientativos.

---

## 11. Estadísticas, pagos e informes

El sistema divide la información gerencial y financiera en tres vistas complementarias:

### 11.1. Estadísticas y reportes (`/Reportes`)

- Permite analizar el rendimiento operativo por período mediante filtros **Desde** y **Hasta** o accesos rápidos de período.
- **Validación preventiva de fechas:** Si selecciona una fecha `Desde` posterior a `Hasta` (o un rango inválido), el sistema advierte antes de ejecutar consultas inconsistentes.
- **Consumo de insumos en el período:** Muestra el consumo total registrado por insumo dentro del rango seleccionado.
- **Rotación estimada de stock en el período:** Calcula `Consumo registrado / Stock promedio ponderado por tiempo`.
  - Cuando no existe un registro previo exacto al inicio del período, el sistema **infiere el saldo inicial** reconstruyendo hacia atrás desde el stock actual y los movimientos posteriores del Kardex.
  - Solo se muestra **`No disponible`** cuando no existe historia suficiente para reconstruir la cadena, el promedio ponderado es cero o el consumo neto resulta negativo.
- **Exportación PDF:** Puede exportar los reportes en formato **PDF A4 horizontal (Landscape)** para mejorar la legibilidad de tablas y gráficos.

> **Alcance actual:** Los costos de compra de insumos y los márgenes de ganancia neta no forman parte del alcance actual de este módulo.

### 11.2. Historial de pagos (`/PagosReportes`)

- Permite consultar todos los cobros registrados por fecha, estado o **Medio de pago** (mediante selector `<select>` dedicado).
- Incluye botón **Limpiar filtros** para restablecer rápidamente la vista completa y paginación silenciosa.
- Permite exportar los listados filtrados según los permisos del usuario.

### 11.3. Informes analíticos (`/Informes`)

- Vista exclusiva para el rol **Administrador**, orientada a análisis consolidado del negocio y exportación ejecutiva.

---

## 12. Problemas frecuentes y recomendaciones

| Situación | Qué verificar | Solución recomendada |
|---|---|---|
| No veo **Informes analíticos** en el menú | El módulo es exclusivo de **Administrador** | Verificar el rol asignado en **Personal / Roles y Permisos** |
| Me cambiaron un permiso y aún veo un error puntual | Caché visual del navegador en una pestaña abierta hace tiempo | Recargar la página (`F5`); los permisos del servidor ya se actualizan en tiempo real |
| En **Rotación estimada de stock** aparece `No disponible` | El insumo no tiene movimientos previos suficientes o tuvo stock promedio `0` en el rango | Ampliar el rango de fechas o verificar los movimientos del insumo en **Kardex** |
| No puedo editar la patente de un vehículo o el CUIT de un proveedor | Regla de integridad del sistema | Es el comportamiento esperado; si hubo un error de carga inicial, contacte al Administrador para dar de baja y recrear el registro |
| El filtro de fechas en Reportes no deja consultar | La fecha **Desde** es mayor que **Hasta** | Corregir el rango de fechas o usar **Limpiar filtros** |
| Un turno pasó a **No-Show** | Superó el tiempo de tolerancia configurado sin iniciar el lavado | Revisar la tolerancia en **Configuración** o reprogramar un nuevo turno |

---

## 13. Glosario de términos

- **Adelanto (seña):** Pago parcial o anticipado registrado sobre un turno para confirmar la reserva y descontado luego al cobrar el lavado.
- **Kardex:** Registro histórico y trazable de todas las entradas, salidas y ajustes de stock de insumos.
- **No-Show:** Estado asignado a un turno cuando el cliente no se presenta dentro de la tolerancia horaria configurada.
- **Rotación estimada de stock:** Indicador que relaciona el consumo registrado de un insumo durante un período con su stock promedio ponderado por tiempo.
- **Stock crítico:** Nivel mínimo definido para un insumo que dispara alertas visuales y notificaciones de reposición.
